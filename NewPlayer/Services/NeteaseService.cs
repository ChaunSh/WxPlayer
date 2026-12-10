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
    private readonly SemaphoreSlim _anonGate = new(1, 1);

    public UserProfileInfo? CurrentUser { get; private set; }
    public HashSet<string> LikedSongIds { get; } = new(StringComparer.Ordinal);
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

        var handler = new HttpClientHandler
        {
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        if (!string.IsNullOrWhiteSpace(s.ProxyUrl))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(s.ProxyUrl.Trim());
        }
        _api.HttpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    private void PersistCookies() => _settings.SaveSessionCookies(_api.Option.Cookies);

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
            var deviceId = Guid.NewGuid().ToString("N")[..16];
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

    public async Task<(bool Ok, string? Unikey, string? Error)> CreateQrKeyAsync()
    {
        var res = await _api.RequestAsync(NeteaseApis.LoginQrCodeUnikeyApi, new LoginQrCodeUnikeyRequest());
        PersistCookies();
        return res.Match(
            ok => (true, ok.Unikey, (string?)null),
            err => (false, (string?)null, err.Message));
    }

    public async Task<(int Code, string? Message)> CheckQrStatusAsync(string unikey)
    {
        var res = await _api.RequestAsync(NeteaseApis.LoginQrCodeCheckApi, new LoginQrCodeCheckRequest { Unikey = unikey });
        PersistCookies();
        return res.Match(
            ok => (ok.Code, ok.Message),
            err => (err.ErrorCode, err.Message));
    }

    public async Task<(bool Ok, string? Error)> LoginWithCellphoneAsync(string phone, string password, string countryCode = "86")
    {
        var res = await _api.RequestAsync(NeteaseApis.LoginCellphoneApi, new LoginCellphoneRequest
        {
            Cellphone = phone.Trim(),
            Password = password,
            CountryCode = string.IsNullOrWhiteSpace(countryCode) ? "86" : countryCode.Trim()
        });
        PersistCookies();
        if (res.IsError)
            return (false, res.Error?.Message ?? "登录失败");

        await RefreshLoginStatusAsync();
        return (IsLoggedIn, IsLoggedIn ? null : "未获取到有效账号信息");
    }

    public async Task<bool> RefreshLoginStatusAsync()
    {
        var res = await _api.RequestAsync(NeteaseApis.LoginStatusApi, new LoginStatusRequest());
        PersistCookies();
        if (res.IsSuccess && res.Value?.Profile is { UserId: not null } profile)
        {
            CurrentUser = new UserProfileInfo
            {
                UserId = profile.UserId,
                Nickname = profile.Nickname ?? "网易云用户",
                AvatarUrl = profile.AvatarUrl ?? string.Empty,
                Signature = profile.Signature ?? string.Empty,
                VipType = profile.VipType,
                IsAnonymous = res.Value.Account?.AnonymousUser == true
            };
            _ = LoadLikedSongsAsync();
            AuthStateChanged?.Invoke();
            return !CurrentUser.IsAnonymous;
        }

        CurrentUser = null;
        AuthStateChanged?.Invoke();
        return false;
    }

    public void Logout()
    {
        _api.Option.Cookies.Clear();
        PersistCookies();
        CurrentUser = null;
        LikedSongIds.Clear();
        LikedSongsPlaylistId = null;
        AuthStateChanged?.Invoke();
        LikedSongsChanged?.Invoke();
        if (_settings.Settings.AutoRegisterAnonymous)
            _ = RegisterAnonymousAsync();
    }

    public async Task LoadLikedSongsAsync()
    {
        if (!IsLoggedIn || CurrentUser is null) return;
        var res = await _api.RequestAsync(NeteaseApis.LikelistApi, new LikelistRequest { Uid = CurrentUser.UserId });
        if (res.IsSuccess && res.Value?.TrackIds is not null)
        {
            LikedSongIds.Clear();
            foreach (var id in res.Value.TrackIds) LikedSongIds.Add(id);
            LikedSongsChanged?.Invoke();
        }
    }

    public async Task<bool> ToggleLikeSongAsync(string songId)
    {
        if (!IsLoggedIn || CurrentUser is null) return false;
        bool willLike = !LikedSongIds.Contains(songId);
        var res = await _api.RequestAsync(NeteaseApis.LikeApi, new LikeRequest
        {
            TrackId = songId,
            UserId = CurrentUser.UserId,
            Like = willLike
        });
        if (res.IsSuccess)
        {
            if (willLike) LikedSongIds.Add(songId);
            else LikedSongIds.Remove(songId);
            LikedSongsChanged?.Invoke();
            return true;
        }
        return false;
    }

    public async Task<List<TrackItem>> GetDailyRecommendSongsAsync()
    {
        var res = await _api.RequestAsync(NeteaseApis.RecommendSongsApi, new RecommendSongsRequest());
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

                        var artists = new List<string>();
                        string primaryArtistId = string.Empty;
                        if (song.TryGetProperty("artists", out var arArr) && arArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var a in arArr.EnumerateArray())
                            {
                                var an = a.TryGetProperty("name", out var ane) ? ane.GetString() : null;
                                if (!string.IsNullOrEmpty(an)) artists.Add(an);
                                if (string.IsNullOrEmpty(primaryArtistId) && a.TryGetProperty("id", out var aide))
                                    primaryArtistId = aide.ToString();
                            }
                        }

                        if (!string.IsNullOrEmpty(id))
                        {
                            list.Add(new TrackItem
                            {
                                Id = id,
                                Name = name,
                                Artists = string.Join(" / ", artists),
                                PrimaryArtistId = primaryArtistId,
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

    public async Task<UserProfileInfo?> GetUserDetailAsync(string userId)
    {
        var res = await _api.RequestAsync(NeteaseApis.UserDetailApi, new UserDetailRequest { UserId = userId });
        if (res.IsSuccess && res.Value?.Profile is { } p)
        {
            return new UserProfileInfo
            {
                UserId = p.UserId ?? userId,
                Nickname = p.Nickname ?? CurrentUser?.Nickname ?? "网易云用户",
                AvatarUrl = p.AvatarUrl ?? CurrentUser?.AvatarUrl ?? string.Empty,
                Signature = p.Signature ?? string.Empty,
                VipType = p.VipType,
                ListenSongs = res.Value.ListenSongs,
                IsAnonymous = false
            };
        }
        return CurrentUser;
    }

    public async Task<(bool Ok, string? Error)> CreatePlaylistAsync(string name, bool isPrivate)
    {
        if (!IsLoggedIn || string.IsNullOrWhiteSpace(name))
            return (false, "请先登录并输入歌单名称");
        var res = await _api.RequestAsync(NeteaseApis.PlaylistCreateApi, new PlaylistCreateRequest
        {
            Name = name.Trim(),
            Privacy = isPrivate ? 10 : 0
        });
        if (res.IsSuccess)
        {
            UserPlaylistsChanged?.Invoke();
            return (true, null);
        }
        return (false, res.Error?.Message ?? "创建歌单失败");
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
        var res = await _api.RequestAsync(NeteaseApis.UserPlaylistApi, new UserPlaylistRequest
        {
            Uid = CurrentUser.UserId,
            Limit = 200,
            Offset = 0
        });
        if (res.IsSuccess && res.Value?.Playlists is { Length: > 0 } list)
        {
            var result = list.Select((p, idx) =>
            {
                var item = MapPlaylist(p);
                item.IsOwned = p.Creator?.UserId == CurrentUser.UserId;
                item.IsLikedSongs = idx == 0 && item.IsOwned;
                return item;
            }).ToList();

            var liked = result.FirstOrDefault(x => x.IsLikedSongs);
            if (liked is not null) LikedSongsPlaylistId = liked.Id;
            return result;
        }
        return [];
    }

    public async Task<(PlaylistSummary? Info, List<TrackItem> Tracks)> GetPlaylistDetailAsync(string playlistId)
    {
        var res = await _api.RequestAsync(NeteaseApis.PlaylistTracksGetApi, new PlaylistTracksGetRequest { Id = playlistId });
        if (!res.IsSuccess || res.Value?.Playlist is null)
            return (null, []);

        var pl = res.Value.Playlist;
        var summary = MapPlaylist(pl);
        var ids = pl.TrackIds?.Select(t => t.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList() ?? [];
        if (ids.Count == 0) return (summary, []);

        var tracks = AssignIndices(await GetSongsByIdsAsync(ids));
        return (summary, tracks);
    }

    public async Task<List<TrackItem>> GetSongsByIdsAsync(IReadOnlyList<string> ids)
    {
        var all = new List<TrackItem>(ids.Count);
        const int batchSize = 350;
        for (int i = 0; i < ids.Count; i += batchSize)
        {
            var chunk = ids.Skip(i).Take(batchSize).ToList();
            var res = await _api.RequestAsync(NeteaseApis.SongDetailApi, new SongDetailRequest { IdList = chunk });
            if (res.IsSuccess && res.Value?.Songs is { Length: > 0 } songs)
            {
                all.AddRange(songs.Select(MapSong));
            }
        }
        return all;
    }

    public async Task<(AlbumSummary? Info, List<TrackItem> Tracks)> GetAlbumDetailAsync(string albumId)
    {
        var res = await _api.RequestAsync(NeteaseApis.AlbumApi, new AlbumRequest { Id = albumId });
        if (!res.IsSuccess || res.Value?.Album is null)
            return (null, []);

        var a = res.Value.Album;
        var summary = new AlbumSummary
        {
            Id = a.Id ?? albumId,
            Name = a.Name ?? string.Empty,
            CoverUrl = a.PictureUrl ?? string.Empty,
            ArtistName = string.Join(" / ", a.Artists?.Select(x => x.Name).Where(n => !string.IsNullOrEmpty(n)) ?? []),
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
        if (detailTask.Result.IsSuccess && detailTask.Result.Value?.Artist is { } art)
        {
            info = new ArtistSummary
            {
                Id = art.Id ?? artistId,
                Name = art.Name ?? string.Empty,
                AvatarUrl = art.PicUrl ?? art.Img1v1Url ?? string.Empty,
                MusicCount = art.MusicSize,
                AlbumCount = art.AlbumSize,
                BriefDesc = art.BriefDesc ?? string.Empty
            };
            if (detailTask.Result.Value.HotSongs is { Length: > 0 } hot)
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

    public async Task<SearchResultsBundle> SearchAsync(string keyword, int limit = 30)
    {
        var bundle = new SearchResultsBundle();
        if (string.IsNullOrWhiteSpace(keyword)) return bundle;

        var songTask = _api.RequestAsync<SearchSongResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Song, Limit = limit });
        var plTask = _api.RequestAsync<SearchPlaylistResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Playlist, Limit = 16 });
        var albTask = _api.RequestAsync<SearchAlbumResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Album, Limit = 16 });
        var artTask = _api.RequestAsync<SearchArtistResponse, SearchRequest, SearchResponse, HyPlayer.NeteaseApi.Bases.ErrorResultBase, SearchActualRequest>(
            NeteaseApis.SearchApi, new SearchRequest { Keyword = keyword, Type = NeteaseResourceType.Artist, Limit = 16 });

        await Task.WhenAll(songTask, plTask, albTask, artTask);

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
                ArtistName = string.Join(" / ", a.Artists?.Select(x => x.Name) ?? []),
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

    public async Task<List<TrackItem>> GetPersonalFmAsync(string mode = "DEFAULT")
    {
        var res = await _api.RequestAsync(NeteaseApis.PersonalFmApi, new PersonalFmRequest { Mode = mode, Limit = 5 });
        if (res.IsSuccess && res.Value?.Items is { Length: > 0 } items)
        {
            return items.Select(s => new TrackItem
            {
                Id = s.Id ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Artists = string.Join(" / ", s.Artists?.Select(a => a.Name).Where(n => !string.IsNullOrEmpty(n)) ?? []),
                PrimaryArtistId = s.Artists?.FirstOrDefault()?.Id ?? string.Empty,
                AlbumName = s.Album?.Name ?? string.Empty,
                AlbumId = s.Album?.Id ?? string.Empty,
                CoverUrl = s.Album?.PictureUrl ?? string.Empty,
                DurationMs = s.Duration,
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
                if (c.Song is not null)
                {
                    var t = MapSong(c.Song);
                    if (string.IsNullOrWhiteSpace(t.Name)) t.Name = c.SongName ?? c.FileName ?? "云盘歌曲";
                    if (string.IsNullOrWhiteSpace(t.Artists)) t.Artists = c.Artist ?? "未知歌手";
                    t.IsCloudTrack = true;
                    return t;
                }
                return new TrackItem
                {
                    Id = c.SongId ?? string.Empty,
                    Name = c.SongName ?? c.FileName ?? "云盘歌曲",
                    Artists = c.Artist ?? "未知歌手",
                    AlbumName = c.Album ?? string.Empty,
                    IsCloudTrack = true
                };
            }).ToList());
        }
        return [];
    }

    public async Task<(bool Ok, string Message)> UploadToCloudDiskAsync(string filePath, Action<string>? onProgress = null, CancellationToken ct = default)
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

            onProgress?.Invoke($"正在计算校验值：{fileName}");
            string md5Hex;
            await using (var md5Stream = File.OpenRead(filePath))
            {
                using var md5 = MD5.Create();
                var hashBytes = await md5.ComputeHashAsync(md5Stream, ct);
                md5Hex = Convert.ToHexString(hashBytes).ToLowerInvariant();
            }

            onProgress?.Invoke($"正在检查云端秒传：{songTitle}");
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

            onProgress?.Invoke($"正在申请云盘上传凭证：{songTitle}");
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
                onProgress?.Invoke($"正在上传音频流 ({fileSize / (1024.0 * 1024.0):F1} MB)：{songTitle}");
                var encodedKey = objectKey.Replace("/", "%2F");
                var candidateUrls = new List<string>();
                if (!string.IsNullOrWhiteSpace(tokenData.OuterUrl))
                    candidateUrls.Add(tokenData.OuterUrl);
                candidateUrls.Add($"http://45.127.129.8/{bucket}/{encodedKey}?offset=0&complete=true&version=1.0");
                candidateUrls.Add($"https://ymusic.nosdn.127.net/{bucket}/{encodedKey}?offset=0&complete=true&version=1.0");

                bool uploaded = false;
                string? lastErr = null;
                foreach (var uploadUrl in candidateUrls)
                {
                    try
                    {
                        await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                        using var content = new StreamContent(fileStream, 81920);
                        content.Headers.ContentType = new MediaTypeHeaderValue(ext == "flac" ? "audio/flac" : "audio/mpeg");
                        content.Headers.ContentLength = fileSize;
                        using var uploadReq = new HttpRequestMessage(HttpMethod.Post, uploadUrl) { Content = content };
                        if (!string.IsNullOrWhiteSpace(tokenData.Token))
                            uploadReq.Headers.TryAddWithoutValidation("x-nos-token", tokenData.Token);
                        uploadReq.Headers.TryAddWithoutValidation("Content-MD5", md5Hex);

                        using var uploadResp = await _api.HttpClient.SendAsync(uploadReq, ct);
                        if (uploadResp.IsSuccessStatusCode)
                        {
                            uploaded = true;
                            break;
                        }
                        lastErr = $"HTTP {(int)uploadResp.StatusCode}";
                    }
                    catch (Exception ex)
                    {
                        lastErr = ex.Message;
                    }
                }

                if (!uploaded)
                    return (false, $"音频上传至云盘节点失败（{lastErr}）");
            }

            onProgress?.Invoke($"正在写入云盘曲目信息：{songTitle}");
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

            onProgress?.Invoke($"正在发布至我的音乐云盘：{songTitle}");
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

    /// <summary>
    /// Lazily resolves a fresh playable stream URL right before playback (SongUrlApi v1).
    /// Falls back to standard quality if the preferred quality returns an empty URL.
    /// </summary>
    public async Task<(string? Url, string? ActualLevel, bool IsTrial, string? Error)> GetSongUrlAsync(string songId, string? qualityOverride = null)
    {
        var level = string.IsNullOrWhiteSpace(qualityOverride) ? _settings.Settings.PreferredQuality : qualityOverride;
        var (url, actualLevel, isTrial, err) = await RequestSongUrlOnceAsync(songId, level);
        if (!string.IsNullOrWhiteSpace(url))
            return (url, actualLevel, isTrial, null);

        if (!string.Equals(level, "standard", StringComparison.OrdinalIgnoreCase))
        {
            return await RequestSongUrlOnceAsync(songId, "standard");
        }
        return (null, null, false, err ?? "该歌曲暂无可用播放链接（可能需要 VIP 权限或受版权限制）");
    }

    private async Task<(string? Url, string? ActualLevel, bool IsTrial, string? Error)> RequestSongUrlOnceAsync(string songId, string level)
    {
        var res = await _api.RequestAsync(NeteaseApis.SongUrlApi, new SongUrlRequest
        {
            Id = songId,
            Level = level
        });
        if (!res.IsSuccess || res.Value?.SongUrls is null || res.Value.SongUrls.Length == 0)
            return (null, null, false, res.Error?.Message);

        var item = res.Value.SongUrls[0];
        var url = item.Url;
        if (_settings.Settings.DegradeHttp && !string.IsNullOrEmpty(url))
            url = url.Replace("https://", "http://", StringComparison.OrdinalIgnoreCase);

        return (url, item.Level, item.FreeTrialInfo is not null, null);
    }

    public async Task<ParsedLyrics> GetLyricsAsync(string songId)
    {
        var cachedJson = _cache.TryReadCachedLyricJson(songId);
        if (!string.IsNullOrWhiteSpace(cachedJson))
        {
            try
            {
                var cachedDto = JsonSerializer.Deserialize<CachedLyricDto>(cachedJson);
                if (cachedDto is not null)
                    return LyricParser.Parse(cachedDto.Lrc, cachedDto.Tlyric, cachedDto.Romalrc, cachedDto.Yrc, cachedDto.Ytlrc, cachedDto.Yromalrc);
            }
            catch { }
        }

        var res = await _api.RequestAsync(NeteaseApis.LyricApi, new LyricRequest { Id = songId });
        if (!res.IsSuccess || res.Value is null)
            return ParsedLyrics.Empty;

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
        _cache.SaveCachedLyricJson(songId, JsonSerializer.Serialize(dto));
        return LyricParser.Parse(dto.Lrc, dto.Tlyric, dto.Romalrc, dto.Yrc, dto.Ytlrc, dto.Yromalrc);
    }

    private static TrackItem MapSong(EmittedSongDto s) => new()
    {
        Id = s.Id ?? string.Empty,
        Name = s.Name ?? string.Empty,
        Artists = string.Join(" / ", s.Artists?.Select(a => a.Name).Where(n => !string.IsNullOrEmpty(n)) ?? []),
        PrimaryArtistId = s.Artists?.FirstOrDefault()?.Id ?? string.Empty,
        AlbumName = s.Album?.Name ?? string.Empty,
        AlbumId = s.Album?.Id ?? string.Empty,
        CoverUrl = s.Album?.PictureUrl ?? string.Empty,
        DurationMs = s.Duration,
        IsVip = s.Fee == 1
    };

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
