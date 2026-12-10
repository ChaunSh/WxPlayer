namespace NewPlayer.Services;

/// <summary>
/// Lightweight application service container.
/// </summary>
public static class AppServices
{
    public static SettingsService Settings { get; } = new();
    public static DiskCacheService Cache { get; } = new(Settings);
    public static NeteaseService Netease { get; } = new(Settings, Cache);
    public static AudioPlaybackService Playback { get; } = new(Netease, Settings, Cache);
    public static DownloadService Download { get; } = new(Netease, Settings, Cache);
    public static TrayAndHotkeyService Tray { get; } = new();
}
