namespace NewPlayer.Services;

/// <summary>
/// Lightweight application service container.
/// </summary>
public static class AppServices
{
    public static SettingsService Settings { get; } = new();
    public static DiskCacheService Cache { get; } = new(Settings);
    public static NeteaseService Netease { get; } = new(Settings, Cache);
    internal static ArtistLinks Artists { get; } = new(
        async id => (await Netease.GetSongsByIdsAsync([id])).FirstOrDefault(t => t.Id == id),
        Netease.MatchCloudArtistAsync, async id =>
        {
            var (info, songs, albums) = await Netease.GetArtistDetailAsync(id);
            return !string.IsNullOrWhiteSpace(info?.Name) || songs.Count > 0 || albums.Count > 0;
        }, () => Environment.TickCount64);
    public static AudioPlaybackService Playback { get; } = new(Netease, Settings, Cache);
    public static DownloadService Download { get; } = new(Netease, Settings, Cache);
    public static CloudUploadService Uploads { get; } = new(Netease);
    public static TrayAndHotkeyService Tray { get; } = new();
    public static AppBadgeService Badge { get; } = new();
}
