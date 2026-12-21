using System.Text.Json.Serialization;

namespace NewPlayer.Models;

public enum PlaybackMode
{
    Sequence = 0,
    RepeatAll = 1,
    RepeatOne = 2,
    Shuffle = 3
}

public static class AudioQualityHelper
{
    public sealed record QualityOption(string Key, string DisplayName, string ShortBadge);

    public static IReadOnlyList<QualityOption> AllOptions { get; } =
    [
        new("standard", "标准音质", "标准"),
        new("higher", "较高音质", "较高"),
        new("exhigh", "极高音质", "极高"),
        new("lossless", "无损音质", "无损"),
        new("hires", "Hi-Res 无损", "Hi-Res"),
        new("jyeffect", "高清环绕声", "环绕声"),
        new("sky", "沉浸环绕声", "沉浸声"),
        new("jymaster", "超清母带", "母带")
    ];

    internal static int IndexOf(string? level)
    {
        if (string.IsNullOrWhiteSpace(level)) return -1;
        for (int i = 0; i < AllOptions.Count; i++)
            if (string.Equals(AllOptions[i].Key, level.Trim(), StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    public static string ToChineseName(string? key) => key?.ToLowerInvariant() switch
    {
        "standard" => "标准音质",
        "higher" => "较高音质",
        "exhigh" => "极高音质",
        "lossless" => "无损音质",
        "hires" => "Hi-Res 无损",
        "jyeffect" => "高清环绕声",
        "sky" => "沉浸环绕声",
        "jymaster" => "超清母带",
        _ => string.IsNullOrWhiteSpace(key) ? "极高音质" : key
    };

    public static string ToShortBadge(string? key, bool isTrial = false)
    {
        var label = key?.ToLowerInvariant() switch
        {
            "standard" => "标准",
            "higher" => "较高",
            "exhigh" => "极高",
            "lossless" => "无损",
            "hires" => "Hi-Res",
            "jyeffect" => "环绕声",
            "sky" => "沉浸声",
            "jymaster" => "母带",
            _ => "标准"
        };
        return isTrial ? $"{label}·试听" : label;
    }
}

// A request and its preload share one immutable snapshot, including the ignore list.
internal readonly record struct AudioQualityPreference
{
    public string Preferred { get; }
    private readonly int _ignored;
    public bool HasIgnoredLevels => _ignored != 0;

    public AudioQualityPreference(string? preferred, IEnumerable<string>? ignored, string fallback)
    {
        int index = AudioQualityHelper.IndexOf(preferred);
        Preferred = index >= 0 ? AudioQualityHelper.AllOptions[index].Key : fallback;
        if (ignored is null) return;
        foreach (var level in ignored)
        {
            int i = AudioQualityHelper.IndexOf(level);
            if (i >= 0) _ignored |= 1 << i;
        }
    }

    public bool IsIgnored(string? level)
    {
        int i = AudioQualityHelper.IndexOf(level);
        return i >= 0 && (_ignored & (1 << i)) != 0;
    }

    public string? NextLower(string requested, string? returned)
    {
        // The service may already have fallen several levels. Always move down,
        // even when several consecutive requests return the same ignored format.
        int from = AudioQualityHelper.IndexOf(requested);
        int actual = AudioQualityHelper.IndexOf(returned);
        if (actual >= 0) from = Math.Min(from, actual);
        for (int i = from - 1; i >= 0; i--)
            if ((_ignored & (1 << i)) == 0)
                return AudioQualityHelper.AllOptions[i].Key;
        return null;
    }
}

public static class ImageUrlHelper
{
    public const string PlaceholderUri = "ms-appx:///Assets/Placeholders/AlbumCoverPlaceholder.png";

    public static string Resize(string? url, int size)
    {
        if (string.IsNullOrWhiteSpace(url)) return PlaceholderUri;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return url;
        if (url.Contains("param=", StringComparison.OrdinalIgnoreCase)) return url;
        return url.Contains('?') ? $"{url}&param={size}y{size}" : $"{url}?param={size}y{size}";
    }
}

public sealed record ArtistCredit(string Id, string Name)
{
    public static bool HasId(string? id) => long.TryParse(id, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out long value) && value > 0;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasName => !string.IsNullOrWhiteSpace(Name) && Name.Trim() is not ("未知歌手" or "未知艺人" or "未知艺术家");

    // Cloud tags sometimes contain just a list of names. Never split a catalogue credit with an ID.
    public static ArtistCredit[] FromCloudTags(string? tags)
    {
        if (string.IsNullOrWhiteSpace(tags)) return [];
        return tags.Split([" / ", "、", "，", ";", "；"], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(name => name.Contains(", ", StringComparison.Ordinal)
                ? [name] : name.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(name => new ArtistCredit("", name)).ToArray();
    }
}

public sealed class TrackItem
{
    public int DisplayIndex { get; set; }
    public string IndexText => DisplayIndex > 0 ? DisplayIndex.ToString() : string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    // Older queue/history snapshots stored only a formatted name and the first ID.
    private string? _artists, _primaryArtistId;
    private ArtistCredit[] _credits = [];
    internal event Action? CreditsChanged;
    public ArtistCredit[] Credits
    {
        get => _credits;
        set
        {
            _credits = value ?? [];
            if (_credits.Length != 0)
            {
                _artists = _credits.Length == 1 ? _credits[0].Name : string.Join(" / ", _credits.Select(a => a.Name));
                _primaryArtistId = _credits[0].Id;
            }
            CreditsChanged?.Invoke();
        }
    }
    internal ArtistCredit[] GetCredits()
    {
        if (_credits.Length > 0 || string.IsNullOrWhiteSpace(Artists)) return _credits;
        // Older history entries may have only the first artist's ID.
        return IsCloudTrack && !ArtistCredit.HasId(PrimaryArtistId)
            ? ArtistCredit.FromCloudTags(Artists)
            : Artists.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select((name, i) => new ArtistCredit(i == 0 ? PrimaryArtistId : "", name)).ToArray();
    }

    public string Artists { get => _artists ?? ""; set => _artists = value; }
    public string PrimaryArtistId { get => _primaryArtistId ?? ""; set => _primaryArtistId = value; }
    public string AlbumName { get; set; } = string.Empty;
    public string AlbumId { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public string CoverThumb => ImageUrlHelper.Resize(CoverUrl, 100);
    public long DurationMs { get; set; }
    public bool IsVip { get; set; }
    public bool IsCloudTrack { get; set; }
    public bool IsCloudUnmatched { get; set; }
    [JsonIgnore] public bool CanShare => !string.IsNullOrWhiteSpace(Id) && !IsCloudUnmatched;
    public PlaybackSourceInfo? Source { get; set; }
    public string? RecommendReason { get; set; }

    public string DurationText
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, DurationMs));
            return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
        }
    }

    public string Subtitle => string.IsNullOrWhiteSpace(AlbumName) ? Artists : $"{Artists} · {AlbumName}";
}

// Scoped to one playlist load. Only identical immutable metadata is shared.
internal sealed class TrackMetadataPool
{
    private readonly Dictionary<string, ArtistCredit> _artists = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackItem> _albums = new(StringComparer.Ordinal);

    public ArtistCredit Artist(string id, string name)
    {
        if (_artists.TryGetValue(id, out var existing) && existing.Name == name) return existing;
        var credit = new ArtistCredit(id, name);
        if (id.Length != 0 && id != "0") _artists[id] = credit;
        return credit;
    }

    public void ShareAlbum(TrackItem item)
    {
        if (item.AlbumId.Length == 0 || item.AlbumId == "0" || _albums.TryAdd(item.AlbumId, item)) return;
        var first = _albums[item.AlbumId];
        item.AlbumId = first.AlbumId;
        if (item.AlbumName == first.AlbumName) item.AlbumName = first.AlbumName;
        if (item.CoverUrl == first.CoverUrl) item.CoverUrl = first.CoverUrl;
    }
}

public sealed class PlaylistSummary
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public string CoverThumb => ImageUrlHelper.Resize(CoverUrl, 240);
    public long TrackCount { get; set; }
    public long PlayCount { get; set; }
    public string CreatorName { get; set; } = string.Empty;
    public string CreatorId { get; set; } = "";
    public long UpdateTime { get; set; }
    public string? UpdateFrequency { get; set; }
    public string? TitleImageUrl { get; set; }
    public bool IsChart { get; set; }
    public UserProfileInfo[] SharedUsers { get; set; } = [];
    public bool Subscribed { get; set; }
    public string Description { get; set; } = string.Empty;
    public bool IsOwned { get; set; }
    public bool IsLikedSongs { get; set; }
    public bool IsPrivate { get; set; }
    public string TrackCountText => TrackCount > 0 ? $"{TrackCount} 首歌曲" : string.Empty;

    public string PlayCountText => PlayCount switch
    {
        >= 1_000_000_000 => $"{PlayCount / 1_000_000_000.0:F1}b",
        >= 1_000_000 => $"{PlayCount / 1_000_000.0:F1}m",
        >= 10_000 => $"{PlayCount / 10_000.0:F1}万",
        > 0 => PlayCount.ToString(),
        _ => string.Empty
    };
}

public sealed class BannerItem
{
    public string ImageUrl { get; set; } = string.Empty;
    public string TypeTitle { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public int TargetType { get; set; } // 1=Song, 10=Album, 1000=Playlist
}

public sealed class AlbumSummary
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public string CoverThumb => ImageUrlHelper.Resize(CoverUrl, 240);
    public string ArtistName { get; set; } = string.Empty;
    public string ArtistId { get; set; } = string.Empty;
    public ArtistCredit[] Credits { get; set; } = [];
    public long PublishTimeMs { get; set; }
    public int TrackCount { get; set; }
    public string Description { get; set; } = string.Empty;

    public TrackItem ArtistLinks => new() { Artists = ArtistName, PrimaryArtistId = ArtistId, Credits = Credits };
    public string PublishYear => PublishTimeMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(PublishTimeMs).ToLocalTime().ToString("yyyy-MM-dd")
        : string.Empty;
}

public sealed class ArtistSummary
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
    public string AvatarThumb => ImageUrlHelper.Resize(AvatarUrl, 240);
    public int MusicCount { get; set; }
    public int AlbumCount { get; set; }
    public string BriefDesc { get; set; } = string.Empty;
}

public sealed class UserProfileInfo
{
    public string UserId { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public int VipType { get; set; }
    public string VipLabel { get; set; } = string.Empty; // "", "VIP", "SVIP"
    public int Follows { get; set; }
    public int Followeds { get; set; }
    public long ListenSongs { get; set; }
    public bool IsAnonymous { get; set; }
}

public sealed class AudioDeviceOption
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public override string ToString() => Name;
}

public sealed class SearchResultsBundle
{
    public List<TrackItem> Songs { get; set; } = [];
    public List<PlaylistSummary> Playlists { get; set; } = [];
    public List<AlbumSummary> Albums { get; set; } = [];
    public List<ArtistSummary> Artists { get; set; } = [];
}

public sealed class PlaybackSourceInfo
{
    // "playlist", "album", "artist-hot", "artist-all", "daily", "liked", "cloud", "fm", "intelligence", "none"
    public string Kind { get; set; } = "none";
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;

    [JsonIgnore]
    public bool CanJump => Kind is "playlist" or "album" or "artist-hot" or "artist-all" or "daily" or "liked" or "cloud";
}

public sealed class ArtistNavigationArgs
{
    public required string ArtistId { get; init; }
    public string? InitialTab { get; init; } // "hot-songs", "hot-albums", "all-songs", "all-albums"
    public string? FocusTrackId { get; init; }
}

public sealed class DetailNavigationArgs
{
    public required string Kind { get; init; } // "playlist", "album", "daily", "liked"
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string CoverUrl { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string? FocusTrackId { get; set; }

    // Only keep the view state on the frame's back stack, never the list or visuals.
    internal double ScrollOffset { get; set; }
    internal int SortIndex { get; set; }
    internal bool FilterExpanded { get; set; }
    internal string Filter { get; set; } = "";
}

public sealed class TrackColumnGroup
{
    public List<TrackItem> Tracks { get; init; } = [];
}
