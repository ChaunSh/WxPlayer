using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using HyPlayer.NeteaseApi;
using HyPlayer.NeteaseApi.ApiContracts;
using HyPlayer.NeteaseApi.ApiContracts.Album;
using HyPlayer.NeteaseApi.ApiContracts.Artist;
using HyPlayer.NeteaseApi.ApiContracts.Cloud;
using HyPlayer.NeteaseApi.ApiContracts.Login;
using HyPlayer.NeteaseApi.ApiContracts.PersonalFM;
using HyPlayer.NeteaseApi.ApiContracts.Playlist;
using HyPlayer.NeteaseApi.ApiContracts.Recommend;
using HyPlayer.NeteaseApi.ApiContracts.Song;
using HyPlayer.NeteaseApi.ApiContracts.User;
using HyPlayer.NeteaseApi.ApiContracts.Utils;
using HyPlayer.NeteaseApi.Models;
using HyPlayer.NeteaseApi.Models.ResponseModels;
using NewPlayer.Models;

namespace NewPlayer.Services;

/// <summary>
/// Lightweight NetEase Cloud Music client powered directly by HyPlayer.NeteaseApi.
/// </summary>
public sealed class NeteaseService
{
    private readonly SettingsService _settings;
    private readonly DiskCacheService _cache;
    private readonly NeteaseCloudMusicApiHandler _api;
    private HttpClient _uploadClient = null!;
    private string? _currentProxy;
    private readonly SemaphoreSlim _anonGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<SongQualityReport>> _qualityReportCache = new(StringComparer.Ordinal);
    private int _sessionVersion;

    public UserProfileInfo? CurrentUser { get; private set; }
    private LikedSongsState? _likes;
    private LikedSongReader? _likeReader;
    private Task<List<PlaylistSummary>>? _ownPlaylists;
    public IReadOnlySet<string>? LikedSongIds => _likes?.Ids;
    public bool IsLikePending(string id) => _likes?.IsPending(id) == true;
    public string? LikedSongsPlaylistId { get; private set; }
    public bool IsLoggedIn => CurrentUser is { IsAnonymous: false } && !string.IsNullOrEmpty(CurrentUser.UserId);

    public event Action? AuthStateChanged;
    public event Action? LikedSongsChanged;
    public event Action? UserPlaylistsChanged;

    public NeteaseService(SettingsService settings, DiskCacheService cache)
    {
        _settings = settings;
        _cache = cache;
        _api = new NeteaseCloudMusicApiHandler();

        // Load persisted cookies
        foreach (var kv in _settings.LoadSessionCookies())
            _api.Option.Cookies[kv.Key] = kv.Value;

        ApplyNetworkSettings();
        _settings.SettingsChanged += ApplyNetworkSettings;
    }

    public void ApplyNetworkSettings()
    {
        var s = _settings.Settings;
        _api.Option.XRealIP = string.IsNullOrWhiteSpace(s.XRealIP) ? null : s.XRealIP.Trim();
        _api.Option.DegradeHttp = s.DegradeHttp;
        _api.Option.BypassCheckTokenApi = s.BypassCheckTokenApi;

        try
        {
            _api.Option.AdditionalParameters = string.IsNullOrWhiteSpace(s.AdditionalParametersJson)
                ? new AdditionalParameters()
                : JsonSerializer.Deserialize<AdditionalParameters>(s.AdditionalParametersJson, _api.Option.JsonSerializerOptions)
                  ?? new AdditionalParameters();
        }
        catch
        {
            _api.Option.AdditionalParameters = new AdditionalParameters();
        }

        // Reuse the connection pool when playback or appearance preferences change.
        string? proxy = s.ProxyUrl?.Trim();
        if (_uploadClient is not null && _currentProxy == proxy) return;
        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxy);
        }
        _currentProxy = proxy;
        var prevApiClient = _api.HttpClient;
        var prevUploadClient = _uploadClient;
        _api.HttpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        _uploadClient = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(30) };
        try { prevUploadClient?.Dispose(); } catch { }
        try { prevApiClient?.Dispose(); } catch { }
    }

    private void PersistCookies()
    {
        Dictionary<string, string> snapshot;
        lock (_api.Option.Cookies) snapshot = new(_api.Option.Cookies);
        _settings.SaveSessionCookies(snapshot);
    }

    public async Task InitializeAsync()
    {
        // Try restoring saved session first
        if (_api.Option.Cookies.ContainsKey("MUSIC_U"))
        {
            var ok = await RefreshLoginStatusAsync();
            if (ok) return;
        }

        // Otherwise register anonymous guest token if enabled
        if (_settings.Settings.AutoRegisterAnonymous && !_api.Option.Cookies.ContainsKey("MUSIC_A"))
        {
            await RegisterAnonymousAsync();
        }
    }

    public async Task<bool> RegisterAnonymousAsync()
    {
        await _anonGate.WaitAsync();
        try
        {
            var deviceId = QrLoginSession.EnsureDevice(_api.Option);
            var res = await _api.RequestAsync(NeteaseApis.RegisterAnonymousApi, new RegisterAnonymousRequest { DeviceId = deviceId });
            PersistCookies();
            return res.IsSuccess;
        }
        catch
        {
            return false;
        }
        finally
        {
            _anonGate.Release();
        }
    }

    public async Task<(bool Ok, string Message)> AnnounceDeviceAsync(string? deviceName = null)
    {
        try
        {
            var res = await _api.RequestAsync(NeteaseApis.LoginAnnounceDeviceApi, new LoginAnnounceDeviceRequest
            {
                DeviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName
            });
            PersistCookies();
            return res.Match(
                ok => (true, $"设备已注册，临时用户 ID: {ok.Data?.Id ?? "OK"}"),
                err => (false, err.Message ?? "设备注册失败"));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    internal async Task<QrLoginSession> StartQrLoginAsync(bool regenerate, CancellationToken ct)
    {
        await _anonGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var session = new QrLoginSession(_api, regenerate);
            PersistCookies();
            return session;
        }
        finally { _anonGate.Release(); }
    }

    internal async Task<bool> FinishQrLoginAsync(QrLoginSession session, CancellationToken ct)
    {
        session.Commit(_api.Option, ct);
        PersistCookies();
        return await RefreshLoginStatusAsync(ct);
    }

    public async Task<bool> RefreshLoginStatusAsync(CancellationToken ct = default)
    {
        int version = Volatile.Read(ref _sessionVersion);
        var res = await _api.RequestAsync(NeteaseApis.LoginStatusApi, new LoginStatusRequest(), ct);
        ct.ThrowIfCancellationRequested();
        if (version != Volatile.Read(ref _sessionVersion)) return false;
        PersistCookies();
        if (res.IsSuccess && res.Value?.Profile is { UserId: not null } profile)
        {
            int vipType = profile.VipType > 0 ? profile.VipType : (res.Value.Account?.VipType ?? 0);
            CurrentUser = new UserProfileInfo
            {
                UserId = profile.UserId,
                Nickname = profile.Nickname ?? "网易云用户",
                AvatarUrl = profile.AvatarUrl ?? string.Empty,
                Signature = profile.Signature ?? string.Empty,
                VipType = vipType,
                VipLabel = vipType > 0 ? "付费会员" : string.Empty,
                IsAnonymous = res.Value.Account?.AnonymousUser == true
            };
            Interlocked.Increment(ref _sessionVersion);
            _qualityReportCache.Clear();
            ResetLikedSongs();
            AuthStateChanged?.Invoke();
            return !CurrentUser.IsAnonymous;
        }

        CurrentUser = null;
        Interlocked.Increment(ref _sessionVersion);
        _qualityReportCache.Clear();
        ResetLikedSongs();
        AuthStateChanged?.Invoke();
        return false;
    }

    public void Logout()
    {
        lock (_api.Option.Cookies)
        {
            var device = _api.Option.Cookies.GetValueOrDefault("deviceId");
            _api.Option.Cookies.Clear();
            if (!string.IsNullOrEmpty(device)) _api.Option.Cookies["deviceId"] = device;
        }
        PersistCookies();
        CurrentUser = null;
        _vipLabelFetched = false;
        Interlocked.Increment(ref _sessionVersion);
        _qualityReportCache.Clear();
        ResetLikedSongs();
        AuthStateChanged?.Invoke();
        if (_settings.Settings.AutoRegisterAnonymous)
            _ = RegisterAnonymousAsync();
    }

    private void ResetLikedSongs()
    {
        _likes?.Close();
        _likes = null;
        _likeReader = null;
        _ownPlaylists = null;
        LikedSongsPlaylistId = null;
        if (IsLoggedIn && CurrentUser is { UserId: var uid })
        {
            int version = Volatile.Read(ref _sessionVersion);
            _likeReader = new LikedSongReader(_api, uid, async () =>
            {
                if (version != Volatile.Read(ref _sessionVersion)) return null;
                if (string.IsNullOrEmpty(LikedSongsPlaylistId)) await GetUserPlaylistsAsync();
                return version == Volatile.Read(ref _sessionVersion) ? LikedSongsPlaylistId : null;
            });
            _likes = new LikedSongsState(_likeReader.ReadAsync, () => LikedSongsChanged?.Invoke(), () => Environment.TickCount64);
            _ = _likes.RefreshAsync();
        }
        LikedSongsChanged?.Invoke();
    }

    public Task<bool> RefreshLikedSongsAsync(bool force = false) =>
        _likes?.RefreshAsync(force) ?? Task.FromResult(false);

    public Task<bool> ToggleLikeSongAsync(string songId)
    {
        if (_likes is not { Ids: { } ids } likes || CurrentUser is not { } user ||
            LikedSongsState.SongId(songId) is not { } id) return Task.FromResult(false);
        // Capture both the song and requested value before waiting for earlier edits.
        bool like = !ids.Contains(id);
        return likes.EditAsync([id], like, async () =>
        {
            var res = await _api.RequestAsync(NeteaseApis.LikeApi, new LikeRequest
            {
                TrackId = id,
                UserId = user.UserId,
                Like = like
            });
            return res.IsSuccess && res.Value?.Code == 200;
        }, retryTransient: true);
    }

    public async Task<List<TrackItem>> GetDailyRecommendSongsAsync(CancellationToken ct = default)
    {
        var res = await _api.RequestAsync(NeteaseApis.RecommendSongsApi, new RecommendSongsRequest(), ct);
        ct.ThrowIfCancellationRequested();
        if (res.IsSuccess && res.Value?.Data?.DailySongs is { Length: > 0 } songs)
        {
            return AssignIndices(songs.Select(s =>
            {
                var t = MapSong(s);
                t.RecommendReason = s.RecommendReason;
                return t;
            }).ToList());
        }
        return [];
    }

    public async Task<List<PlaylistSummary>> GetRecommendPlaylistsAsync()
    {
        if (IsLoggedIn)
        {
            var res = await _api.RequestAsync(NeteaseApis.RecommendResourceApi, new RecommendResourceRequest());
            if (res.IsSuccess && res.Value?.Recommends is { Length: > 0 } recs)
            {
                return recs.Select(r => new PlaylistSummary
                {
                    Id = r.Id ?? string.Empty,
                    Name = r.Name ?? string.Empty,
                    CoverUrl = !string.IsNullOrWhiteSpace(r.PicUrl) ? r.PicUrl : (r.CoverUrl ?? string.Empty),
                    TrackCount = r.TrackCount,
                    PlayCount = r.PlayCount,
                    CreatorName = r.Creator?.Nickname ?? string.Empty,
                    Description = r.Copywriter ?? r.Description ?? string.Empty
                }).ToList();
            }

            var alt = await _api.RequestAsync(NeteaseApis.RecommendPlaylistsApi, new RecommendPlaylistsRequest());
            if (alt.IsSuccess && alt.Value?.Recommends is { Length: > 0 } altRecs)
            {
                return altRecs.Select(r => new PlaylistSummary
                {
                    Id = r.Id ?? string.Empty,
                    Name = r.Name ?? string.Empty,
                    CoverUrl = r.CoverUrl ?? string.Empty,
                    TrackCount = r.TrackCount,
                    PlayCount = r.PlayCount,
                    CreatorName = r.Creator?.Nickname ?? string.Empty
                }).ToList();
            }
        }
        return await GetHotPlaylistsAsync(12);
    }

    public async Task<List<PlaylistSummary>> GetHotPlaylistsAsync(int limit = 20, string category = "全部")
    {
        try
        {
            var res = await _api.RequestAsync(NeteaseApis.PlaylistCategoryListApi, new PlaylistCategoryListRequest
            {
                Category = category,
                Limit = limit
            });
            if (res.IsSuccess && res.Value?.Playlists is { Length: > 0 } list)
                return list.Select(MapPlaylist).ToList();
        }
        catch { }
        return await GetToplistsAsync();
    }

    public async Task<List<BannerItem>> GetBannersAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://music.163.com/api/v2/banner/get?clientType=pc");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await _api.HttpClient.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("banners", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<BannerItem>();
            foreach (var el in arr.EnumerateArray())
            {
                var img = el.TryGetProperty("imageUrl", out var u) ? u.GetString() : null;
                if (string.IsNullOrWhiteSpace(img)) continue;
                list.Add(new BannerItem
                {
                    ImageUrl = img,
                    TypeTitle = el.TryGetProperty("typeTitle", out var tt) ? tt.GetString() ?? string.Empty : string.Empty,
                    TargetId = el.TryGetProperty("targetId", out var tid) ? tid.ToString() : string.Empty,
                    TargetType = el.TryGetProperty("targetType", out var ttype) && ttype.TryGetInt32(out var tv) ? tv : 0
                });
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    public async Task<List<TrackItem>> GetNewSongsAsync(int limit = 25)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://music.163.com/api/personalized/newsong?limit={limit}");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            using var resp = await _api.HttpClient.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var list = new List<TrackItem>();
                    foreach (var el in arr.EnumerateArray())
                    {
                        var song = el.TryGetProperty("song", out var sObj) ? sObj : el;
                        var id = song.TryGetProperty("id", out var idEl) ? idEl.ToString() : string.Empty;
                        var name = song.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                        var cover = el.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? string.Empty : string.Empty;
                        long dur = song.TryGetProperty("duration", out var dEl) && dEl.TryGetInt64(out var dv) ? dv : 0;

                        string albumName = string.Empty;
                        string albumId = string.Empty;
                        if (song.TryGetProperty("album", out var albEl) && albEl.ValueKind == JsonValueKind.Object)
                        {
                            albumName = albEl.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                            albumId = albEl.TryGetProperty("id", out var aid) ? aid.ToString() : string.Empty;
                            if (string.IsNullOrEmpty(cover) && albEl.TryGetProperty("picUrl", out var ap))
                                cover = ap.GetString() ?? string.Empty;
                        }

                        var artists = new List<ArtistCredit>();
                        if (song.TryGetProperty("artists", out var arArr) && arArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var a in arArr.EnumerateArray())
                            {
                                var an = a.TryGetProperty("name", out var ane) ? ane.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(an))
                                    artists.Add(new ArtistCredit(a.TryGetProperty("id", out var aid) ? aid.ToString() : "", an));
                            }
                        }

                        if (!string.IsNullOrEmpty(id))
                        {
                            list.Add(new TrackItem
                            {
                                Id = id,
                                Name = name,
                                Credits = artists.ToArray(),
                                AlbumName = albumName,
                                AlbumId = albumId,
                                CoverUrl = cover,
                                DurationMs = dur
                            });
                        }
                    }
                    if (list.Count > 0) return AssignIndices(list);
                }
            }
        }
        catch { }

        return await GetDailyRecommendSongsAsync();
    }

    public async Task<List<AlbumSummary>> GetSubscribedAlbumsAsync(int limit = 50)
    {
        if (!IsLoggedIn) return [];
        var res = await _api.RequestAsync(NeteaseApis.AlbumSublistApi, new AlbumSublistRequest { Limit = limit, Offset = 0 });
        if (res.IsSuccess && res.Value?.Data is { Length: > 0 } data)
        {
            return data.Select(a => new AlbumSummary
            {
                Id = a.Id ?? string.Empty,
                Name = a.Name ?? string.Empty,
                CoverUrl = a.PictureUrl ?? string.Empty,
                ArtistName = string.Join(" / ", a.Artists?.Select(x => x.Name).Where(n => !string.IsNullOrEmpty(n)) ?? []),
                Credits = a.Artists?.Where(x => !string.IsNullOrWhiteSpace(x.Name)).Select(x => new ArtistCredit(x.Id ?? "", x.Name!)).ToArray() ?? [],
                ArtistId = a.Artists?.FirstOrDefault()?.Id ?? string.Empty,
                PublishTimeMs = a.PublishTime,
                TrackCount = (int)a.Size
            }).ToList();
        }
        return [];
    }

    public async Task<List<ArtistSummary>> GetSubscribedArtistsAsync(int limit = 50)
    {
        if (!IsLoggedIn) return [];
        var res = await _api.RequestAsync(NeteaseApis.ArtistSublistApi, new ArtistSublistRequest { Limit = limit, Offset = 0 });
        if (res.IsSuccess && res.Value?.Artists is { Length: > 0 } list)
        {
            return list.Select(a => new ArtistSummary
            {
                Id = a.Id ?? string.Empty,
                Name = a.Name ?? string.Empty,
                AvatarUrl = a.PicUrl ?? a.Img1v1Url ?? string.Empty,
                MusicCount = a.MusicSize,
                AlbumCount = a.AlbumSize
            }).ToList();
        }
        return [];
    }

    private bool _vipLabelFetched;

    public void MarkCurrentUserSvip()
    {
        if (CurrentUser is null || CurrentUser.IsAnonymous) return;
        if (string.Equals(CurrentUser.VipLabel, "SVIP", StringComparison.OrdinalIgnoreCase)) return;
        CurrentUser.VipLabel = "SVIP";
        _vipLabelFetched = true;
        AuthStateChanged?.Invoke();
    }

    public async Task<string> EnsureCurrentUserVipLabelAsync(bool forceRefresh = false)
    {
        if (!IsLoggedIn || CurrentUser is null) return string.Empty;
        if (string.Equals(CurrentUser.VipLabel, "SVIP", StringComparison.OrdinalIgnoreCase) && !forceRefresh)
            return "SVIP";
        if (_vipLabelFetched && !forceRefresh) return CurrentUser.VipLabel;
        var label = await FetchVipLabelViaEApiAsync(CurrentUser.UserId);
        if (string.Equals(label, "SVIP", StringComparison.OrdinalIgnoreCase) ||
            (!string.Equals(CurrentUser.VipLabel, "SVIP", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(label)))
            CurrentUser.VipLabel = label;
        else if (CurrentUser.VipType > 0 && string.IsNullOrEmpty(CurrentUser.VipLabel))
            CurrentUser.VipLabel = "VIP";
        _vipLabelFetched = true;
        return CurrentUser.VipLabel;
    }

    public async Task<UserProfileInfo?> GetUserDetailAsync(string userId)
    {
        var res = await _api.RequestAsync(NeteaseApis.UserDetailApi, new UserDetailRequest { UserId = userId });
        if (res.IsSuccess && res.Value?.Profile is { } p)
        {
            // Follow HyPlayer membership logic: do not distinguish VIP vs SVIP; vipType > 0 => "付费会员".
            string vipLabel = p.VipType > 0 ? "付费会员" : string.Empty;
            return new UserProfileInfo
            {
                UserId = p.UserId ?? userId,
                Nickname = p.Nickname ?? CurrentUser?.Nickname ?? "网易云用户",
                AvatarUrl = p.AvatarUrl ?? CurrentUser?.AvatarUrl ?? string.Empty,
                Signature = p.Signature ?? string.Empty,
                VipType = p.VipType,
                VipLabel = vipLabel,
                ListenSongs = res.Value.ListenSongs,
                IsAnonymous = false
            };
        }
        return CurrentUser?.UserId == userId ? CurrentUser : null;
    }

    private static string ResolveVipLabel(int vipType, UserVipRightsDto? rights)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (rights?.Redplus is { } rp && (rp.Rights || rp.VipCode > 0) && (rp.ExpireTime == 0 || rp.ExpireTime > nowMs))
            return "SVIP";
        if (rights?.Associator is { } assoc && (assoc.Rights || assoc.VipCode > 0) && (assoc.ExpireTime == 0 || assoc.ExpireTime > nowMs))
            return "VIP";
        return vipType > 0 ? "VIP" : string.Empty;
    }

    private async Task<string> FetchVipLabelViaEApiAsync(string? userId)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        static bool IsActive(UserVipItemDto? item, long now) =>
            item is not null && (item.Rights || item.VipCode > 0) && (item.ExpireTime == 0 || item.ExpireTime > now);
        static bool LooksLikeSvip(UserVipItemDto? item) =>
            item is not null &&
            (item.VipCode >= 200 ||
             (item.IconUrl?.Contains("svip", StringComparison.OrdinalIgnoreCase) == true) ||
             (item.DynamicIconUrl?.Contains("svip", StringComparison.OrdinalIgnoreCase) == true));

        static string Evaluate(UserVipInfoDataDto? data, long now)
        {
            if (data is null) return string.Empty;
            if (IsActive(data.Redplus, now) || LooksLikeSvip(data.Redplus) || LooksLikeSvip(data.Associator))
                return "SVIP";
            if (IsActive(data.Associator, now) || IsActive(data.MusicPackage, now))
                return "VIP";
            return string.Empty;
        }

        try
        {
            var v2 = await _api.RequestAsync(NeteaseApis.UserVipInfoApi, new UserVipInfoRequest { UserId = userId });
            string label = v2.IsSuccess ? Evaluate(v2.Value?.Data, nowMs) : string.Empty;
            if (label == "SVIP") return "SVIP";

            var front = await _api.RequestAsync(NeteaseApis.UserVipFrontInfoApi, new UserVipInfoRequest { UserId = userId });
            if (front.IsSuccess)
            {
                var frontLabel = Evaluate(front.Value?.Data, nowMs);
                if (frontLabel == "SVIP") return "SVIP";
                if (!string.IsNullOrEmpty(frontLabel)) label = frontLabel;
            }

            // Direct /api POST fallback parsing raw JSON so any new NetEase SVIP field shape is detected.
            var rawLabel = await TryFetchVipLabelRawPostAsync(nowMs);
            if (rawLabel == "SVIP") return "SVIP";
            if (!string.IsNullOrEmpty(rawLabel) && string.IsNullOrEmpty(label)) label = rawLabel;

            if (!string.IsNullOrEmpty(label)) return label;
        }
        catch { }
        return string.Empty;
    }

    private async Task<string> TryFetchVipLabelRawPostAsync(long nowMs)
    {
        foreach (var endpoint in new[]
        {
            "https://music.163.com/api/music-vipmembership/client/vip/info",
            "https://music.163.com/api/music-vipmembership/front/vip/info"
        })
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>())
                };
                lock (_api.Option.Cookies)
                {
                    var parts = _api.Option.Cookies.Select(kv => $"{kv.Key}={kv.Value}").ToList();
                    if (!_api.Option.Cookies.ContainsKey("os")) parts.Add("os=pc");
                    req.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", parts));
                }
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
                req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
                using var resp = await _api.HttpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode) continue;
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    continue;

                static bool IsNodeActive(JsonElement parent, string name, long now)
                {
                    if (!parent.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Object) return false;
                    bool hasRights = el.TryGetProperty("rights", out var r) && r.ValueKind == JsonValueKind.True;
                    bool hasCode = el.TryGetProperty("vipCode", out var vc) && vc.TryGetInt32(out int code) && code > 0;
                    long exp = el.TryGetProperty("expireTime", out var ex) && ex.TryGetInt64(out long e) ? e : 0;
                    return (hasRights || hasCode) && (exp == 0 || exp > now);
                }

                if (IsNodeActive(data, "redplus", nowMs) || IsNodeActive(data, "svip", nowMs))
                    return "SVIP";
                if (data.TryGetProperty("associator", out var assoc) && assoc.ValueKind == JsonValueKind.Object &&
                    assoc.TryGetProperty("vipCode", out var avc) && avc.TryGetInt32(out int acode) && acode >= 200)
                    return "SVIP";
                if (json.Contains("svip", StringComparison.OrdinalIgnoreCase) && IsNodeActive(data, "associator", nowMs))
                    return "SVIP";
                if (IsNodeActive(data, "associator", nowMs) || IsNodeActive(data, "musicPackage", nowMs))
                    return "VIP";
            }
            catch { }
        }
        return string.Empty;
    }

    public async Task<(bool Ok, string? Error)> CreatePlaylistAsync(string name, bool isPrivate)
    {
        var (ok, _, err) = await CreatePlaylistWithIdAsync(name, isPrivate);
        return (ok, err);
    }

    public async Task<(bool Ok, string? PlaylistId, string? Error)> CreatePlaylistWithIdAsync(string name, bool isPrivate)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(name))
            return (false, null, "请先登录并输入歌单名称");
        var res = await _api.RequestAsync(NeteaseApis.PlaylistCreateApi, new PlaylistCreateRequest
        {
            Name = name.Trim(),
            Privacy = isPrivate ? 10 : 0
        });
        if (res.IsSuccess)
        {
            UserPlaylistsChanged?.Invoke();
            string? pid = res.Value is { Id: > 0 } ? res.Value.Id.ToString() : null;
            return (true, pid, null);
        }
        return (false, null, res.Error?.Message ?? "创建歌单失败");
    }

    public async Task<(bool Ok, string? Error)> SetPlaylistPublicAsync(string playlistId)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(playlistId))
            return (false, "请先登录");
        var res = await _api.RequestAsync(NeteaseApis.PlaylistPrivacyApi, new PlaylistPrivacyRequest { Id = playlistId });
        if (res.IsSuccess)
        {
            UserPlaylistsChanged?.Invoke();
            return (true, null);
        }
        return (false, res.Error?.Message ?? "修改歌单公开状态失败");
    }

    public async Task<(bool Ok, string? Error)> EditPlaylistTracksAsync(string playlistId, IReadOnlyList<string> trackIds, bool isAdd)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(playlistId))
            return (false, "请先登录");
        var likes = playlistId == LikedSongsPlaylistId ? _likes : null;
        var validIds = likes is null
            ? trackIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList()
            : trackIds.Select(LikedSongsState.SongId).OfType<string>().Distinct().ToList();
        if (validIds.Count == 0)
            return (false, "没有可操作的有效歌曲");

        int session = Volatile.Read(ref _sessionVersion);
        string? error = null;
        async Task<bool> SendAsync()
        {
            foreach (var chunk in validIds.Chunk(100))
            {
                if (session != Volatile.Read(ref _sessionVersion)) return false;
                var res = await _api.RequestAsync(NeteaseApis.PlaylistTracksEditApi, new PlaylistTracksEditRequest
                {
                    PlaylistId = playlistId,
                    IdList = chunk.ToList(),
                    IsAdd = isAdd
                });
                if (!res.IsSuccess || res.Value?.Code != 200)
                {
                    error = res.Error?.Message;
                    return false;
                }
            }
            return session == Volatile.Read(ref _sessionVersion);
        }
        bool ok = likes is not null
            ? await likes.EditAsync(validIds, isAdd, SendAsync)
            : await SendAsync();
        if (!ok) return (false, error ?? (isAdd ? "添加到歌单失败" : "从歌单移除失败"));
        UserPlaylistsChanged?.Invoke();
        return (true, null);
    }

    public async Task<bool> GetAlbumSubscribedAsync(string albumId)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(albumId)) return false;
        var res = await _api.RequestAsync(NeteaseApis.AlbumDetailDynamicApi, new AlbumDetailDynamicRequest { Id = albumId });
        return res.IsSuccess && res.Value?.IsSub == true;
    }

    public async Task<bool> SetAlbumSubscriptionAsync(string albumId, bool subscribe)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(albumId)) return false;
        var res = await _api.RequestAsync(NeteaseApis.AlbumSubscribeApi, new AlbumSubscribeRequest
        {
            Id = albumId,
            IsSubscribe = subscribe
        });
        return res.IsSuccess;
    }

    public async Task<bool> GetArtistSubscribedAsync(string artistId)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(artistId)) return false;
        var list = await GetSubscribedArtistsAsync(200);
        return list.Any(a => a.Id == artistId);
    }

    public async Task<bool> SetArtistSubscriptionAsync(string artistId, bool subscribe)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(artistId)) return false;
        if (subscribe)
        {
            var res = await _api.RequestAsync(NeteaseApis.ArtistSubscribeApi, new ArtistSubscribeRequest { ArtistId = artistId });
            return res.IsSuccess;
        }
        if (!long.TryParse(artistId, out var numericId)) return false;
        var unsub = await _api.RequestAsync(NeteaseApis.ArtistUnsubscribeApi, new ArtistUnsubscribeRequest { ArtistIds = [numericId] });
        return unsub.IsSuccess;
    }

    public async Task<(HashSet<string> ExistingLevels, string MaxPlayableLevel)> GetSongQualityAvailabilityAsync(string songId)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "standard" };
        string maxPlay = "standard";
        if (string.IsNullOrWhiteSpace(songId)) return (existing, maxPlay);

        var detailTask = _api.RequestAsync(NeteaseApis.SongDetailApi, new SongDetailRequest { Id = songId });
        var musicDetailTask = FetchMusicQualityDetailAsync(songId);
        await Task.WhenAll(detailTask, musicDetailTask);

        try
        {
            var res = detailTask.Result;
            var song = res.IsSuccess ? res.Value?.Songs?.FirstOrDefault() : null;
            var priv = res.IsSuccess ? res.Value?.Privileges?.FirstOrDefault() : null;

            if (song is not null)
            {
                if (song.LowQuality is not null) existing.Add("standard");
                if (song.MediumQuality is not null) existing.Add("higher");
                if (song.HighQuality is not null) existing.Add("exhigh");
                if (song.LosslessQuality is not null) existing.Add("lossless");
                if (song.HiResQuality is not null) existing.Add("hires");
            }

            if (priv is not null)
            {
                if (!string.IsNullOrWhiteSpace(priv.MaxBrLevel))
                    AddLevelsUpTo(existing, priv.MaxBrLevel);
                if (!string.IsNullOrWhiteSpace(priv.PlayMaxBrLevel))
                    AddLevelsUpTo(existing, priv.PlayMaxBrLevel);
                maxPlay = !string.IsNullOrWhiteSpace(priv.PlayLevel)
                    ? priv.PlayLevel
                    : (!string.IsNullOrWhiteSpace(priv.PlayMaxBrLevel) ? priv.PlayMaxBrLevel : (priv.MaxBrLevel ?? "exhigh"));
            }

            foreach (var lvl in musicDetailTask.Result)
                existing.Add(lvl);
        }
        catch { }

        return (existing, maxPlay);
    }

    public void PrefetchSongQualityReport(string songId, long durationMs)
    {
        if (string.IsNullOrWhiteSpace(songId)) return;
        _ = GetSongQualityReportAsync(songId, durationMs);
    }

    public void ClearTransientCaches(bool expiredOnly = false)
    {
        if (!expiredOnly)
        {
            _qualityReportCache.Clear();
            return;
        }
        foreach (var kv in _qualityReportCache)
        {
            if (kv.Value.IsFaulted || kv.Value.IsCanceled || (kv.Value.IsCompletedSuccessfully && kv.Value.Result.IsExpired))
                _qualityReportCache.TryRemove(kv);
        }
    }

    // Hover, keyboard focus and click share one set of tier probes per session and song.
    public Task<SongQualityReport> GetSongQualityReportAsync(string songId, long durationMs, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(songId))
            return Task.FromResult(new SongQualityReport(string.Empty, 0, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase)));

        int ver = Volatile.Read(ref _sessionVersion);
        string cacheKey = $"{ver}:{songId}";
        if (_qualityReportCache.Count > 24)
            ClearTransientCaches(expiredOnly: true);
        if (_qualityReportCache.Count > 64)
            _qualityReportCache.Clear();

        if (_qualityReportCache.TryGetValue(cacheKey, out var old) &&
            (old.IsFaulted || old.IsCanceled || (old.IsCompletedSuccessfully && old.Result.IsExpired)))
            _qualityReportCache.TryRemove(new KeyValuePair<string, Task<SongQualityReport>>(cacheKey, old));

        var task = _qualityReportCache.GetOrAdd(cacheKey, _ => BuildSongQualityReportCoreAsync(songId, durationMs, ver));
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<SongQualityReport> BuildSongQualityReportCoreAsync(string songId, long durationMs, int sessionVer)
    {
        var catalog = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long resolvedDurationMs = durationMs;

        // Step 1: Build catalog candidates from /api/song/music/detail/get (and /song/detail for dt & fallback).
        var musicDetailTask = FetchMusicQualityDetailAsync(songId);
        var detailTask = resolvedDurationMs <= 0
            ? _api.RequestAsync(NeteaseApis.SongDetailApi, new SongDetailRequest { Id = songId })
            : null;

        var musicLevels = await musicDetailTask.ConfigureAwait(false);
        foreach (var lvl in musicLevels)
            catalog.Add(lvl);

        if (detailTask is not null || catalog.Count == 0)
        {
            try
            {
                var res = detailTask is not null
                    ? await detailTask.ConfigureAwait(false)
                    : await _api.RequestAsync(NeteaseApis.SongDetailApi, new SongDetailRequest { Id = songId }).ConfigureAwait(false);
                if (res.IsSuccess && res.Value?.Songs?.FirstOrDefault() is { } song)
                {
                    if (resolvedDurationMs <= 0 && song.Duration > 0)
                        resolvedDurationMs = song.Duration;
                    if (catalog.Count == 0)
                    {
                        if (song.LowQuality is not null) catalog.Add("standard");
                        if (song.MediumQuality is not null) catalog.Add("higher");
                        if (song.HighQuality is not null) catalog.Add("exhigh");
                        if (song.LosslessQuality is not null) catalog.Add("lossless");
                        if (song.HiResQuality is not null) catalog.Add("hires");
                    }
                }
            }
            catch { }
        }

        if (catalog.Count == 0)
            catalog.Add("standard");

        // Step 2: Probe each existing catalog tier concurrently using the current logged-in session.
        var tierResults = new Dictionary<string, QualityResult>(StringComparer.OrdinalIgnoreCase);
        bool isNumericId = songId.Length > 0 && songId.All(c => c is >= '0' and <= '9');
        if (isNumericId)
        {
            using var slots = new SemaphoreSlim(2);
            var probeTasks = catalog.Select(async level =>
            {
                await slots.WaitAsync().ConfigureAwait(false);
                try
                {
                    var (eval, _) = await RequestTierAsync(songId, resolvedDurationMs, level, sessionVer, CancellationToken.None)
                        .ConfigureAwait(false);
                    return (level, eval);
                }
                finally { slots.Release(); }
            }).ToArray();

            var evaluated = await Task.WhenAll(probeTasks).ConfigureAwait(false);
            foreach (var (level, eval) in evaluated)
                tierResults[level] = eval;
        }

        var report = new SongQualityReport(songId, resolvedDurationMs, catalog, tierResults);
        if (Volatile.Read(ref _sessionVersion) != sessionVer)
            _qualityReportCache.TryRemove($"{sessionVer}:{songId}", out _);
        return report;
    }

    // Manual switches never use an old verdict or the normal player's standard-quality fallback.
    internal async Task<(QualityResult Check, SongStream? Stream)> RequestQualitySwitchAsync(
        string songId, long durationMs, string level, CancellationToken ct)
    {
        int ver = Volatile.Read(ref _sessionVersion);
        var result = await RequestTierAsync(songId, durationMs, level, ver, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (ver != Volatile.Read(ref _sessionVersion))
            return (new QualityResult(songId, level, QualityState.Unknown), null);

        string key = $"{ver}:{songId}";
        if (_qualityReportCache.TryGetValue(key, out var cached) && cached.IsCompletedSuccessfully)
        {
            var previous = cached.Result;
            var results = new Dictionary<string, QualityResult>(previous.TierResults, StringComparer.OrdinalIgnoreCase)
            {
                [level] = result.Check
            };
            var next = previous with { TierResults = results };
            _qualityReportCache.TryUpdate(key, Task.FromResult(next), cached);
        }
        return result;
    }

    private async Task<(QualityResult Check, SongStream? Stream)> RequestTierAsync(
        string songId, long durationMs, string level, int sessionVer, CancellationToken ct)
    {
        var unknown = new QualityResult(songId, level, QualityState.Unknown);
        if (sessionVer != Volatile.Read(ref _sessionVersion)) return (unknown, null);
        try
        {
            var res = await _api.RequestAsync(NeteaseApis.SongUrlApi,
                new SongUrlRequest { Id = songId, Level = level }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (sessionVer != Volatile.Read(ref _sessionVersion)) return (unknown, null);
            var response = res.IsSuccess ? res.Value : null;
            var check = SongQualityCheck.Evaluate(response, songId, durationMs, level);
            if (!check.CanSwitch) return (check, null);
            // Evaluate validated the unique matching ID, URL, level and trial flag.
            var item = response!.SongUrls!.Single(x => x?.Id == songId);
            return (check, CreateSongStream(item, check.Returned));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return (unknown, null); }
    }

    private static void AddLevelsUpTo(HashSet<string> set, string maxLevel)
    {
        var order = AudioQualityHelper.AllOptions;
        int idx = AudioQualityHelper.IndexOf(maxLevel);
        if (idx < 0) return;
        // Standard..lossless are cumulative bitrate tiers; hires/jyeffect/sky/jymaster are specific formats.
        int baseMax = Math.Min(idx, 3);
        for (int i = 0; i <= baseMax; i++) set.Add(order[i].Key);
        set.Add(order[idx].Key);
    }

    private async Task<List<string>> FetchMusicQualityDetailAsync(string songId)
    {
        var result = new List<string>();
        try
        {
            var res = await _api.RequestAsync(NeteaseApis.SongMusicDetailApi, new SongMusicDetailRequest { SongId = songId });
            if (!res.IsSuccess || res.Value?.Data is not { } data) return result;
            if (data.Low is not null) result.Add("standard");
            if (data.Medium is not null) result.Add("higher");
            if (data.High is not null) result.Add("exhigh");
            if (data.Lossless is not null) result.Add("lossless");
            if (data.HiRes is not null) result.Add("hires");
            if (data.JyEffect is not null) result.Add("jyeffect");
            if (SongQualityCheck.HasSky(data)) result.Add("sky");
            if (data.JyMaster is not null) result.Add("jymaster");
        }
        catch { }
        return result;
    }

    public async Task<bool> SetPlaylistSubscriptionAsync(string id, bool subscribe)
    {
        if (!IsLoggedIn) return false;
        var result = await _api.RequestAsync(NeteaseApis.PlaylistSubscribeApi,
            new PlaylistSubscribeRequest { PlaylistId = id, IsSubscribe = subscribe });
        if (result.IsSuccess) UserPlaylistsChanged?.Invoke();
        return result.IsSuccess;
    }

    public async Task<List<PlaylistSummary>> GetToplistsAsync()
    {
        var res = await _api.RequestAsync(NeteaseApis.ToplistApi, new ToplistRequest());
        if (res.IsSuccess && res.Value?.List is { Length: > 0 } list)
            return list.Select(MapPlaylist).ToList();
        return [];
    }

    public async Task<List<PlaylistSummary>> GetUserPlaylistsAsync()
    {
        if (!IsLoggedIn || CurrentUser is null) return [];
        if (_ownPlaylists is not null) return await _ownPlaylists;
        var request = _ownPlaylists = GetPlaylistsForUserAsync(CurrentUser.UserId);
        try { return await request; }
        finally { if (request == _ownPlaylists) _ownPlaylists = null; }
    }

    public async Task<List<PlaylistSummary>> GetPlaylistsForUserAsync(string userId)
    {
        int version = Volatile.Read(ref _sessionVersion);
        var res = await _api.RequestAsync(NeteaseApis.UserPlaylistApi, new UserPlaylistRequest
        {
            Uid = userId,
            Limit = 200,
            Offset = 0
        });
        if (version != Volatile.Read(ref _sessionVersion)) return [];
        if (res.IsSuccess && res.Value?.Playlists is { } list)
        {
            var result = list.Select(MapPlaylist).ToList();
            var liked = LikedSongsState.MarkUserPlaylists(result, userId);
            if (userId == CurrentUser?.UserId) LikedSongsPlaylistId = liked?.Id;
            return result;
        }
        return [];
    }

    public async Task<(PlaylistSummary? Info, List<TrackItem> Tracks)> GetPlaylistDetailAsync(string playlistId, CancellationToken ct = default)
    {
        var likes = playlistId == LikedSongsPlaylistId ? _likes : null;
        var reader = _likeReader;
        var refresh = likes?.RefreshAsync(force: true);
        var pl = likes is not null && reader is not null
            ? await reader.GetPlaylistAsync(playlistId).WaitAsync(ct)
            : await LikedSongReader.FetchPlaylistAsync(_api, playlistId, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (pl is null || (likes is not null && likes != _likes)) return (null, []);
        var summary = MapPlaylist(pl);
        summary.IsChart = !string.IsNullOrWhiteSpace(pl.ToplistType) || pl.SpecialType == 10;
        summary.TitleImageUrl = pl.TitleImageUrl;
        summary.SharedUsers = pl.SharedUsers?.Where(u => !string.IsNullOrWhiteSpace(u?.UserId) &&
                !string.IsNullOrWhiteSpace(u.Nickname) && u.UserId != summary.CreatorId)
            .Select(u => new UserProfileInfo { UserId = u.UserId!, Nickname = u.Nickname! }).ToArray() ?? [];
        var ids = pl.TrackIds?.Select(t => t.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList() ?? [];
        if (likes is not null && refresh is not null && summary.Id == playlistId && summary.CreatorId == CurrentUser?.UserId)
        {
            bool synced = await refresh.WaitAsync(ct);
            if (likes != _likes) return (null, []);
            if (synced) ids = likes.OrderFavorites(ids);
        }
        if (ids.Count == 0) return (summary, []);

        var tracks = AssignIndices(await GetSongsByIdsAsync(ids, ct).ConfigureAwait(likes is not null));
        if (likes is not null && likes != _likes) return (null, []);
        return (summary, tracks);
    }

    public async Task<List<TrackItem>> GetSongsByIdsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        var all = new List<TrackItem>(ids.Count);
        var pool = ids.Count >= 32 ? new TrackMetadataPool() : null;
        const int batchSize = 350;
        for (int i = 0; i < ids.Count; i += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var chunk = ids.Skip(i).Take(batchSize).ToList();
            var res = await _api.RequestAsync(NeteaseApis.SongDetailApi, new SongDetailRequest { IdList = chunk }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (res.IsSuccess && res.Value?.Songs is { Length: > 0 } songs)
            {
                foreach (var song in songs) all.Add(MapSong(song, pool));
            }
        }
        return all;
    }

    public async Task<(AlbumSummary? Info, List<TrackItem> Tracks)> GetAlbumDetailAsync(string albumId, CancellationToken ct = default)
    {
        var res = await _api.RequestAsync(NeteaseApis.AlbumApi, new AlbumRequest { Id = albumId }, ct);
        ct.ThrowIfCancellationRequested();
        if (!res.IsSuccess || res.Value?.Album is null)
            return (null, []);

        var a = res.Value.Album;
        var summary = new AlbumSummary
        {
            Id = a.Id ?? albumId,
            Name = a.Name ?? string.Empty,
            CoverUrl = a.PictureUrl ?? string.Empty,
            ArtistName = string.Join(" / ", a.Artists?.Select(x => x.Name).Where(n => !string.IsNullOrEmpty(n)) ?? []),
            Credits = a.Artists?.Where(x => !string.IsNullOrWhiteSpace(x.Name)).Select(x => new ArtistCredit(x.Id ?? "", x.Name!)).ToArray() ?? [],
            ArtistId = a.Artists?.FirstOrDefault()?.Id ?? string.Empty,
            PublishTimeMs = a.PublishTime,
            TrackCount = (int)a.Size,
            Description = a.Description ?? a.BriefDescription ?? string.Empty
        };

        var tracks = AssignIndices(res.Value.Songs?.Select(s =>
        {
            var t = MapSong(s);
            if (string.IsNullOrEmpty(t.CoverUrl)) t.CoverUrl = summary.CoverUrl;
            if (string.IsNullOrEmpty(t.AlbumName)) t.AlbumName = summary.Name;
            if (string.IsNullOrEmpty(t.AlbumId)) t.AlbumId = summary.Id;
            return t;
        }).ToList() ?? []);

        return (summary, tracks);
    }

    public async Task<(ArtistSummary? Info, List<TrackItem> HotSongs, List<AlbumSummary> Albums)> GetArtistDetailAsync(string artistId)
    {
        var detailTask = _api.RequestAsync(NeteaseApis.ArtistDetailApi, new ArtistDetailRequest { ArtistId = artistId, TopSong = 50 });
        var albumsTask = _api.RequestAsync(NeteaseApis.ArtistAlbumsApi, new ArtistAlbumsRequest { ArtistId = artistId, Limit = 30, Start = 0 });
        await Task.WhenAll(detailTask, albumsTask);

        ArtistSummary? info = null;
        var songs = new List<TrackItem>();
        if (detailTask.Result.IsSuccess && (detailTask.Result.Value?.Artist ?? detailTask.Result.Value?.Data?.Artist) is { } art)
        {
            info = new ArtistSummary
            {
                Id = art.Id ?? artistId,
                Name = art.Name ?? string.Empty,
                AvatarUrl = art.PicUrl ?? art.Img1v1Url ?? art.Cover ?? string.Empty,
                MusicCount = art.MusicSize,
                AlbumCount = art.AlbumSize,
                BriefDesc = art.BriefDesc ?? string.Empty
            };
            if (detailTask.Result.Value?.HotSongs is { Length: > 0 } hot)
                songs = AssignIndices(hot.Select(MapSong).ToList());
        }

        var albums = new List<AlbumSummary>();
        if (albumsTask.Result.IsSuccess && albumsTask.Result.Value?.Albums is { Length: > 0 } albs)
        {
            albums = albs.Select(a => new AlbumSummary
            {
                Id = a.Id ?? string.Empty,
                Name = a.Name ?? string.Empty,
                CoverUrl = a.PictureUrl ?? string.Empty,
                ArtistName = info?.Name ?? string.Empty,
                ArtistId = artistId,
                PublishTimeMs = a.PublishTime,
                TrackCount = (int)a.Size
            }).ToList();
        }

        return (info, songs, albums);
    }

    public async Task<(List<TrackItem> Songs, bool HasMore, int Total)> GetArtistAllSongsAsync(string artistId, int offset = 0, int limit = 100)
    {
        var res = await _api.RequestAsync(NeteaseApis.ArtistSongsApi, new ArtistSongsRequest
        {
            ArtistId = artistId,
            Offset = offset,
            Limit = limit
        });
        if (!res.IsSuccess || res.Value?.Songs is not { Length: > 0 } raw)
            return ([], false, 0);

        var list = new List<TrackItem>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            var s = raw[i];
            var credits = s.Artists?.Where(a => !string.IsNullOrWhiteSpace(a.Name))
                .Select(a => new ArtistCredit(a.Id ?? "", a.Name!)).ToArray() ?? [];
            list.Add(new TrackItem
            {
                DisplayIndex = offset + i + 1,
                Id = s.Id ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Credits = credits,
                AlbumName = s.Album?.Name ?? string.Empty,
                AlbumId = s.Album?.Id ?? string.Empty,
                CoverUrl = s.Album?.PictureUrl ?? string.Empty,
                DurationMs = s.Duration,
                IsVip = s.Privilege?.Fee == 1
            });
        }
        return (list, res.Value.HasMore, res.Value.Total);
    }

    public async Task<(List<AlbumSummary> Albums, bool HasMore)> GetArtistAlbumsAsync(string artistId, string artistName, int offset = 0, int limit = 30)
    {
        var res = await _api.RequestAsync(NeteaseApis.ArtistAlbumsApi, new ArtistAlbumsRequest
        {
            ArtistId = artistId,
            Start = offset,
            Limit = limit
        });
        if (!res.IsSuccess || res.Value?.Albums is not { Length: > 0 } albs)
            return ([], false);

        var list = albs.Select(a => new AlbumSummary
        {
            Id = a.Id ?? string.Empty,
            Name = a.Name ?? string.Empty,
            CoverUrl = a.PictureUrl ?? string.Empty,
            ArtistName = artistName,
            ArtistId = artistId,
            PublishTimeMs = a.PublishTime,
            TrackCount = (int)a.Size
        }).ToList();
        return (list, res.Value.HasMore);
    }

    public async Task<string[]> GetSearchSuggestionsAsync(string keyword, CancellationToken ct)
    {
        var response = await _api.RequestAsync(NeteaseApis.SearchSuggestionApi,
            new SearchSuggestionRequest { Keyword = keyword }, ct);
        return response.Value?.Result?.AllMatch?.Select(s => s.Keyword).OfType<string>()
            .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(8).ToArray() ?? [];
    }

    public async Task<string[]> GetTrendingSearchesAsync()
    {
        try
        {
            using var response = await _api.HttpClient.GetAsync("https://music.163.com/api/search/hot?type=1111");
            if (!response.IsSuccessStatusCode) return [];
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("result", out var result) ||
                !result.TryGetProperty("hots", out var entries) || entries.ValueKind != JsonValueKind.Array) return [];
            return entries.EnumerateArray().Select(item => item.TryGetProperty("first", out var word) ? word.GetString() : null)
                .OfType<string>().Where(word => !string.IsNullOrWhiteSpace(word)).Distinct().Take(12).ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return [];
        }
    }

    public async Task<SearchResultsBundle> SearchAsync(string keyword, int limit = 30, CancellationToken ct = default)
    {
        var bundle = new SearchResultsBundle();
        if (string.IsNullOrWhiteSpace(keyword)) return bundle;

        var songTask = _api.RequestAsync<SearchSongResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Song, Limit = limit }, ct);
        var plTask = _api.RequestAsync<SearchPlaylistResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Playlist, Limit = 16 }, ct);
        var albTask = _api.RequestAsync<SearchAlbumResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Album, Limit = 16 }, ct);
        var artTask = _api.RequestAsync<SearchArtistResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Artist, Limit = 16 }, ct);

        await Task.WhenAll(songTask, plTask, albTask, artTask);

        ct.ThrowIfCancellationRequested();
        if (!songTask.Result.IsSuccess && !plTask.Result.IsSuccess && !albTask.Result.IsSuccess && !artTask.Result.IsSuccess)
            throw new HttpRequestException("搜索服务暂不可用");
        if (songTask.Result.IsSuccess && songTask.Result.Value?.Result?.Items is { } songs)
            bundle.Songs = AssignIndices(songs.Select(MapSong).ToList());
        if (plTask.Result.IsSuccess && plTask.Result.Value?.Result?.Items is { } pls)
            bundle.Playlists = pls.Select(MapPlaylist).ToList();
        if (albTask.Result.IsSuccess && albTask.Result.Value?.Result?.Items is { } albs)
            bundle.Albums = albs.Select(a => new AlbumSummary
            {
                Id = a.Id ?? string.Empty,
                Name = a.Name ?? string.Empty,
                CoverUrl = a.PictureUrl ?? string.Empty,
                ArtistName = string.Join(" / ", a.Artists?.Select(x => x.Name).Where(n => !string.IsNullOrEmpty(n)) ?? []),
                Credits = a.Artists?.Where(x => !string.IsNullOrWhiteSpace(x.Name)).Select(x => new ArtistCredit(x.Id ?? "", x.Name!)).ToArray() ?? [],
                PublishTimeMs = a.PublishTime,
                TrackCount = (int)a.Size
            }).ToList();
        if (artTask.Result.IsSuccess && artTask.Result.Value?.Result?.Items is { } arts)
            bundle.Artists = arts.Select(a => new ArtistSummary
            {
                Id = a.Id ?? string.Empty,
                Name = a.Name ?? string.Empty,
                AvatarUrl = a.PicUrl ?? a.Img1v1Url ?? string.Empty,
                MusicCount = a.MusicSize,
                AlbumCount = a.AlbumSize
            }).ToList();

        return bundle;
    }

    public async Task<List<TrackItem>> GetPersonalFmAsync(string mode = "DEFAULT", CancellationToken ct = default)
    {
        var res = await _api.RequestAsync(NeteaseApis.PersonalFmApi, new PersonalFmRequest { Mode = mode, Limit = 5 }, ct);
        ct.ThrowIfCancellationRequested();
        if (res.IsSuccess && res.Value?.Items is { Length: > 0 } items)
        {
            return items.Where(s => !string.IsNullOrWhiteSpace(s?.Id)).Select(s => new TrackItem
            {
                Id = s.Id ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Credits = s.Artists?.Where(a => !string.IsNullOrWhiteSpace(a.Name))
                    .Select(a => new ArtistCredit(a.Id ?? "", a.Name!)).ToArray() ?? [],
                AlbumName = s.Album?.Name ?? string.Empty,
                AlbumId = s.Album?.Id ?? string.Empty,
                CoverUrl = s.Album?.PictureUrl ?? string.Empty,
                DurationMs = s.Duration,
                IsVip = s.Fee == 1,
                RecommendReason = s.RecommendedReason
            }).ToList();
        }
        return [];
    }

    public async Task<bool> TrashPersonalFmAsync(string songId)
    {
        var res = await _api.RequestAsync(NeteaseApis.PersonalFmTrashApi, new FmTrashRequest { Id = songId });
        return res.IsSuccess;
    }

    public async Task<List<TrackItem>> GetIntelligencePlaylistAsync(string playlistId, string seedSongId)
    {
        var res = await _api.RequestAsync(NeteaseApis.PlaymodeIntelligenceListApi, new PlaymodeIntelligenceListRequest
        {
            PlaylistId = playlistId,
            SongId = seedSongId,
            StartMusicId = seedSongId,
            Count = 50
        });
        if (res.IsSuccess && res.Value?.Data is { Length: > 0 } items)
        {
            return items
                .Where(x => x.SongInfo is not null)
                .Select(x => MapSong(x.SongInfo!))
                .ToList();
        }
        return [];
    }

    public async Task<List<TrackItem>> GetCloudDiskSongsAsync(int limit = 200, int offset = 0)
    {
        if (!IsLoggedIn) return [];
        var res = await _api.RequestAsync(NeteaseApis.CloudGetApi, new CloudGetRequest { Limit = limit, Offset = offset });
        if (res.IsSuccess && res.Value?.Songs is { Length: > 0 } list)
        {
            return AssignIndices(list.Select(c =>
            {
                var track = c.Song is null ? new TrackItem() : MapSong(c.Song);
                if (string.IsNullOrWhiteSpace(track.Id)) track.Id = c.SongId ?? string.Empty;
                if (string.IsNullOrWhiteSpace(track.Name)) track.Name = c.SongName ?? c.FileName ?? "云盘歌曲";
                if (string.IsNullOrWhiteSpace(track.AlbumName)) track.AlbumName = c.Album ?? string.Empty;
                if (track.Credits.Length == 0 || track.Credits is [{ Id: "" or "0" }])
                    track.Credits = ArtistCredit.FromCloudTags(string.IsNullOrWhiteSpace(track.Artists) ? c.Artist : track.Artists);
                if (track.Credits.Length == 0) track.Artists = "未知歌手";
                track.IsCloudTrack = true;
                bool matched = c.Song is not null &&
                    ((!string.IsNullOrEmpty(c.Song.Album?.Id) && c.Song.Album.Id != "0") ||
                     (c.Song.Artists?.Any(a => !string.IsNullOrEmpty(a.Id) && a.Id != "0") == true));
                track.IsCloudUnmatched = !matched;
                return track;
            }).ToList());
        }
        return [];
    }

    // Resolve a cloud tag only when there is a single exact catalogue match.
    public async Task<string?> MatchCloudArtistAsync(string name)
    {
        var result = await _api.RequestAsync<SearchArtistResponse, SearchRequest, SearchResponse,
            HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(NeteaseApis.SearchApi,
            new SearchRequest { Keyword = name, Type = NeteaseResourceType.Artist, Limit = 15 });
        if (!result.IsSuccess || result.Value?.Result?.Items is not { } artists) return null;
        var ids = artists.Where(a => string.Equals(a.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Id).Where(id => !string.IsNullOrWhiteSpace(id) && id != "0").Distinct().Take(2).ToArray();
        return ids.Length == 1 ? ids[0] : null;
    }

    public async Task<string?> MatchCloudAlbumAsync(TrackItem track)
    {
        var credits = track.Credits.Length > 0 ? track.Credits : ArtistCredit.FromCloudTags(track.Artists);
        if (credits.Length == 0) return null;
        var result = await _api.RequestAsync<SearchAlbumResponse, SearchRequest, SearchResponse,
            HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(NeteaseApis.SearchApi,
            new SearchRequest { Keyword = $"{track.AlbumName} {credits[0].Name}", Type = NeteaseResourceType.Album, Limit = 15 });
        if (!result.IsSuccess || result.Value?.Result?.Items is not { } albums) return null;
        var ids = albums.Where(a => string.Equals(a.Name?.Trim(), track.AlbumName.Trim(), StringComparison.OrdinalIgnoreCase)
            && a.Artists?.Any(artist => credits.Any(c => c.Id is not ("" or "0") ? c.Id == artist.Id :
                string.Equals(c.Name, artist.Name, StringComparison.OrdinalIgnoreCase))) == true)
            .Select(a => a.Id).Where(id => !string.IsNullOrWhiteSpace(id) && id != "0").Distinct().Take(2).ToArray();
        return ids.Length == 1 ? ids[0] : null;
    }

    public async Task<(bool Ok, string Message)> UploadToCloudDiskAsync(
        string filePath, Action<string, bool> onStage, IProgress<(long Sent, long Total)> progress, CancellationToken ct)
    {
        if (!IsLoggedIn)
            return (false, "请先登录网易云账号后再上传云盘歌曲。");
        if (!File.Exists(filePath))
            return (false, "所选音频文件不存在。");

        try
        {
            var fi = new FileInfo(filePath);
            string fileName = fi.Name;
            string ext = fi.Extension.TrimStart('.').ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(ext)) ext = "mp3";
            long fileSize = fi.Length;

            var baseName = Path.GetFileNameWithoutExtension(fileName);
            string songTitle = baseName;
            string artistName = "未知歌手";
            int dashIdx = baseName.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0 && dashIdx + 3 < baseName.Length)
            {
                artistName = baseName[..dashIdx].Trim();
                songTitle = baseName[(dashIdx + 3)..].Trim();
            }
            int estBitrate = ext is "flac" or "wav" or "ape" ? 999000 : 320000;

            ct.ThrowIfCancellationRequested();
            onStage("正在计算校验值", false);
            string md5Hex;
            await using (var md5Stream = File.OpenRead(filePath))
            {
                using var md5 = MD5.Create();
                var hashBytes = await md5.ComputeHashAsync(md5Stream, ct);
                md5Hex = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            ct.ThrowIfCancellationRequested();
            onStage("正在检查云端秒传", false);
            var checkRes = await _api.RequestAsync(NeteaseApis.CloudUploadCheckApi, new CloudUploadCheckRequest
            {
                Bitrate = estBitrate,
                Ext = ext,
                Length = fileSize,
                Md5 = md5Hex,
                SongId = "0"
            }, ct);

            if (!checkRes.IsSuccess || checkRes.Value is null)
                return (false, $"云盘预检失败：{checkRes.Error?.Message ?? "接口返回异常"}");

            string songId = checkRes.Value.SongId ?? "0";
            bool needUpload = checkRes.Value.NeedUpload;

            ct.ThrowIfCancellationRequested();
            onStage("正在申请云盘上传凭证", false);
            var tokenRes = await _api.RequestAsync(NeteaseApis.CloudUploadTokenAllocApi, new CloudUploadTokenAllocRequest
            {
                FileName = fileName,
                Md5 = md5Hex,
                Channel = 3,
                Type = "audio"
            }, ct);

            if (!tokenRes.IsSuccess || tokenRes.Value?.Data is null)
                return (false, $"申请云盘上传凭证失败：{tokenRes.Error?.Message ?? "token 为空"}");

            var tokenData = tokenRes.Value.Data;
            string bucket = string.IsNullOrWhiteSpace(tokenData.Bucket) ? "jd-musicrep-privatecloud-audio-public" : tokenData.Bucket;
            string objectKey = tokenData.ObjectKey ?? tokenData.Key ?? string.Empty;
            string resourceId = tokenData.ResourceId ?? string.Empty;

            if (needUpload)
            {
                ct.ThrowIfCancellationRequested();
                onStage("正在上传音频流", false);
                var encodedKey = Uri.EscapeDataString(objectKey);
                var candidateUrls = new List<string>();
                if (Uri.TryCreate(tokenData.OuterUrl, UriKind.Absolute, out var outer) && outer.Scheme == Uri.UriSchemeHttps)
                    candidateUrls.Add(outer.AbsoluteUri);
                candidateUrls.Add($"https://nosup-jd1.127.net/{bucket}/{encodedKey}?offset=0&complete=true&version=1.0");

                bool uploaded = false;
                string? lastErr = null;
                foreach (var uploadUrl in candidateUrls)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        using var content = new UploadFileContent(filePath, fileSize, progress);
                        content.Headers.ContentType = new MediaTypeHeaderValue(ext switch
                        {
                            "flac" => "audio/flac", "wav" => "audio/wav", "m4a" => "audio/mp4",
                            "ogg" => "audio/ogg", "aac" => "audio/aac", "mp3" => "audio/mpeg",
                            "wma" => "audio/x-ms-wma", _ => "application/octet-stream"
                        });
                        content.Headers.ContentLength = fileSize;
                        using var uploadReq = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = content };
                        if (!string.IsNullOrWhiteSpace(tokenData.Token))
                            uploadReq.Headers.TryAddWithoutValidation("x-nos-token", tokenData.Token);
                        content.Headers.TryAddWithoutValidation("Content-MD5", md5Hex);

                        using var uploadResp = await _uploadClient.SendAsync(uploadReq, ct);
                        if (uploadResp.IsSuccessStatusCode)
                        {
                            uploaded = true;
                            break;
                        }
                        lastErr = $"HTTP {(int)uploadResp.StatusCode}";
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        lastErr = ex.Message;
                    }
                }

                if (!uploaded)
                    return (false, $"音频上传至云盘节点失败（{lastErr}）");
            }

            ct.ThrowIfCancellationRequested();
            onStage("正在写入云盘曲目信息", true);
            var infoRes = await _api.RequestAsync(NeteaseApis.CloudUploadInfoApi, new CloudUploadInfoRequest
            {
                Md5 = md5Hex,
                SongId = songId,
                FileName = fileName,
                Song = songTitle,
                Artist = artistName,
                Album = "未知专辑",
                Bitrate = estBitrate,
                ObjectKey = objectKey,
                ResourceId = resourceId
            }, ct);

            if (!infoRes.IsSuccess || infoRes.Value is null)
                return (false, $"保存云盘曲目信息失败：{infoRes.Error?.Message ?? "接口返回异常"}");

            string finalSongId = !string.IsNullOrWhiteSpace(infoRes.Value.SongId) ? infoRes.Value.SongId : songId;

            ct.ThrowIfCancellationRequested();
            onStage("正在发布至我的音乐云盘", true);
            var pubRes = await _api.RequestAsync(NeteaseApis.CloudPubApi, new CloudPubRequest
            {
                SongId = finalSongId
            }, ct);

            if (!pubRes.IsSuccess)
                return (false, $"发布到云盘失败：{pubRes.Error?.Message ?? "接口返回异常"}");

            return (true, needUpload ? $"已上传《{songTitle}》到音乐云盘" : $"已秒传《{songTitle}》到音乐云盘");
        }
        catch (Exception ex)
        {
            return (false, $"云盘上传异常：{ex.Message}");
        }
    }

    public async Task<bool> DeleteCloudDiskSongAsync(string songId)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(songId)) return false;
        var res = await _api.RequestAsync(NeteaseApis.CloudDeleteApi, new CloudDeleteRequest { Id = songId });
        return res.IsSuccess;
    }

    internal const string NoAllowedQuality = "首选音质及以下没有可用的未忽略音质，请调整音质设置。";
    internal const string NoPlayableQuality = "该歌曲暂无可用播放链接（可能需要 VIP 权限或受版权限制）";

    private SongStream CreateSongStream(SongUrlResponse.SongUrlItem item, string? actualLevel)
    {
        var url = item.Url!;
        if (_settings.Settings.DegradeHttp)
            url = url.Replace("https://", "http://", StringComparison.OrdinalIgnoreCase);
        return new SongStream(url, actualLevel, item.FreeTrialInfo is not null, item.Gain, item.Peak);
    }

    internal async Task<(SongStream? Stream, string? Error)> GetSongUrlAsync(
        string songId, AudioQualityPreference preference, CancellationToken ct)
    {
        int version = Volatile.Read(ref _sessionVersion);
        string? requested = preference.Preferred;
        while (requested != null)
        {
            ct.ThrowIfCancellationRequested();
            var res = await _api.RequestAsync(NeteaseApis.SongUrlApi,
                new SongUrlRequest { Id = songId, Level = requested }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (version != Volatile.Read(ref _sessionVersion))
                return (null, "登录状态已变化，请重试。");
            // A transport failure gives no information about availability at other levels.
            if (!res.IsSuccess && res.Error is { ErrorCode: -500 or 429 or >= 500 } error)
                return (null, error.Message);

            var matches = res.IsSuccess
                ? res.Value?.SongUrls?.Where(x => x is not null && x.Id == songId).Take(2).ToArray()
                : null;
            var item = matches is { Length: 1 } ? matches[0] : null;
            string? actual = null;
            if (item is { Code: 0 or (>= 200 and < 300) } && Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                actual = string.IsNullOrWhiteSpace(item.Level) ? null : item.Level.Trim();
                if (!preference.IsIgnored(actual ?? requested))
                    return (CreateSongStream(item, actual), null);
            }
            requested = preference.NextLower(requested, actual);
        }
        return (null, preference.HasIgnoredLevels ? NoAllowedQuality : NoPlayableQuality);
    }

    public async Task<ParsedLyrics> GetLyricsAsync(string songId, bool cachedOnly = false, CancellationToken ct = default)
    {
        var (lyrics, _) = await TryGetLyricsAsync(songId, cachedOnly, ct);
        return lyrics;
    }

    public async Task<(ParsedLyrics Lyrics, bool Success)> TryGetLyricsAsync(string songId, bool cachedOnly = false, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_cache.TryReadCachedLyrics<CachedLyricDto>(songId) is { } cachedDto)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return (LyricParser.Parse(cachedDto.Lrc, cachedDto.Tlyric, cachedDto.Romalrc, cachedDto.Yrc, cachedDto.Ytlrc, cachedDto.Yromalrc), true);
            }
            catch { }
        }

        if (cachedOnly) return (ParsedLyrics.Empty, true);
        var dto = await FetchAndCacheLyricsAsync(songId, ct);
        if (dto is null) return (ParsedLyrics.Empty, false);
        ct.ThrowIfCancellationRequested();
        return (LyricParser.Parse(dto.Lrc, dto.Tlyric, dto.Romalrc, dto.Yrc, dto.Ytlrc, dto.Yromalrc), true);
    }

    internal async Task PrefetchLyricsAsync(string songId, CancellationToken ct)
    {
        // Parsing builds all timed words and translations. Defer it until playback.
        if (!ct.IsCancellationRequested && _cache.GetFreshLyricPath(songId) is null)
            await FetchAndCacheLyricsAsync(songId, ct).ConfigureAwait(false);
    }

    private async Task<CachedLyricDto?> FetchAndCacheLyricsAsync(string songId, CancellationToken ct)
    {
        var res = await _api.RequestAsync(NeteaseApis.LyricApi, new LyricRequest { Id = songId }, ct);
        ct.ThrowIfCancellationRequested();
        if (!res.IsSuccess || res.Value is null) return null;

        var v = res.Value;
        var dto = new CachedLyricDto
        {
            Lrc = v.Lyric?.Lyric,
            Tlyric = v.TranslationLyric?.Lyric,
            Romalrc = v.RomajiLyric?.Lyric,
            Yrc = v.YunLyric?.Lyric,
            Ytlrc = v.YunTranslationLyric?.Lyric,
            Yromalrc = v.YunRomajiLyric?.Lyric
        };
        _cache.SaveCachedLyrics(songId, dto);
        return dto;
    }

    private static TrackItem MapSong(EmittedSongDto s) => MapSong(s, null);

    private static TrackItem MapSong(EmittedSongDto s, TrackMetadataPool? pool)
    {
        var artists = s.Artists ?? [];
        var credits = new ArtistCredit[artists.Length];
        int count = 0;
        foreach (var a in artists)
        {
            if (string.IsNullOrWhiteSpace(a.Name)) continue;
            credits[count++] = pool?.Artist(a.Id ?? "", a.Name) ?? new ArtistCredit(a.Id ?? "", a.Name);
        }
        if (count != credits.Length) Array.Resize(ref credits, count);
        var item = new TrackItem
        {
            Id = s.Id ?? string.Empty,
            Name = s.Name ?? string.Empty,
            Credits = credits,
            AlbumName = s.Album?.Name ?? string.Empty,
            AlbumId = s.Album?.Id ?? string.Empty,
            CoverUrl = s.Album?.PictureUrl ?? string.Empty,
            DurationMs = s.Duration,
            IsVip = s.Fee == 1
        };
        pool?.ShareAlbum(item);
        return item;
    }

    private static List<TrackItem> AssignIndices(List<TrackItem> items)
    {
        for (int i = 0; i < items.Count; i++)
            items[i].DisplayIndex = i + 1;
        return items;
    }

    private static PlaylistSummary MapPlaylist(PlaylistDto p) => new()
    {
        Id = p.Id ?? string.Empty,
        Name = p.Name ?? string.Empty,
        CoverUrl = p.CoverUrl ?? string.Empty,
        TrackCount = p.TrackCount,
        PlayCount = p.PlayCount,
        CreatorName = p.Creator?.Nickname ?? string.Empty,
        CreatorId = p.Creator?.UserId ?? p.UserId ?? "",
        UpdateTime = p.UpdateTime,
        UpdateFrequency = p.UpdateFrequency,
        Subscribed = p.Subscribed,
        Description = p.Description ?? string.Empty,
        IsPrivate = p.Privacy == 10
    };

    private sealed class CachedLyricDto
    {
        public string? Lrc { get; set; }
        public string? Tlyric { get; set; }
        public string? Romalrc { get; set; }
        public string? Yrc { get; set; }
        public string? Ytlrc { get; set; }
        public string? Yromalrc { get; set; }
    }
}
