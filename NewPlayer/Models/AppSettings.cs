namespace NewPlayer.Models;

public sealed class AppSettings
{
    // Appearance & general (strictly follow system WinUI 3 Light/Dark by default)
    public string Theme { get; set; } = "Default"; // "Default" | "Dark" | "Light"
    public string? AccentColor { get; set; } // #RRGGBB, null restores the original theme palette
    public string PreferredQuality { get; set; } = "exhigh";
    public double Volume { get; set; } = 0.75;
    public PlaybackMode PlaybackMode { get; set; } = PlaybackMode.RepeatAll;
    public string AudioDeviceId { get; set; } = string.Empty;
    public int AudioBufferSeconds { get; set; } = 3; // 0 ~ 10 seconds pre-buffer for poor networks
    public bool PreloadNextTrack { get; set; } = true;
    public bool SkipVipTracks { get; set; } = false;
    public bool EnableLoudnessNormalization { get; set; } = false;
    public bool EnableExclusiveAudio { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool EnableGlobalHotkeys { get; set; } = true;
    public bool ShowTranslationInPlayer { get; set; } = true;
    public bool ShowRomajiInPlayer { get; set; } = false;
    public string PlayerLyricScaleMode { get; set; } = "Auto"; // "Auto" | "Custom"
    public int PlayerLyricScalePercent { get; set; } = 100;    // 60 ~ 180 (%)
    public bool EnableFluidBackground { get; set; } = true;
    public bool EnableHdrLyrics { get; set; }
    public int HdrLyricNits { get; set; } = 600;
    public int DiskCacheLimitMb { get; set; } = 256;

    // Song download preferences
    public string DownloadFolder { get; set; } = string.Empty;
    public string DownloadQuality { get; set; } = "lossless";
    public string DownloadFileNamePattern { get; set; } = "{artist} - {title}";
    public bool DownloadLyricsWithSong { get; set; } = true;
    // Duplicate file handling: "Skip" | "Overwrite" | "Rename" | "UpgradeQuality"
    public string DownloadDuplicatePolicy { get; set; } = "Skip";
    public bool EmbedMetadataAndCover { get; set; } = true;

    // HyPlayer-compatible network & anti-risk-control settings
    public string? XRealIP { get; set; } = null;
    public string? ProxyUrl { get; set; } = null;
    public bool DegradeHttp { get; set; } = false;
    public bool AutoRegisterAnonymous { get; set; } = true;
    public bool BypassCheckTokenApi { get; set; } = false;
    public string AdditionalParametersJson { get; set; } = "{}";

    // HotLyric-exact desktop lyric settings
    public DesktopLyricSettings DesktopLyric { get; set; } = new();
}

public sealed record HotLyricThemePreset(
    string Name,
    string BorderColor,
    string BackgroundColor,
    string LyricColor,
    string KaraokeColor,
    string LyricStrokeColor,
    string KaraokeStrokeColor);

/// <summary>
/// Strictly aligned with cnbluefire/HotLyric (Assets/defaultTheme.json, CommonSettingsPage, ThemeSettingsPage, MiscSettingsPage).
/// </summary>
public sealed class DesktopLyricSettings
{
    public static IReadOnlyList<HotLyricThemePreset> OfficialPresets { get; } =
    [
        new("默认",   "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FFFFA04D", "#FF000000", "#FF000000"),
        new("黑红",   "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FFFFD5D7", "#FF000000", "#FFEF0B08"),
        new("粉紫",   "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FFFFD2E9", "#FFFB71D1", "#FFE03AAE"),
        new("绿色",   "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FFE5FFBF", "#FF2F4321", "#FF429F25"),
        new("橘蓝",   "#548F8F8F", "#FF2C2C2C", "#FF14A0FE", "#FFEF8044", "#FF000000", "#FF000000"),
        new("黄色",   "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FFF1E8A9", "#FF323232", "#FFDBA714"),
        new("经典蓝", "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FF3835F8", "#FF000000", "#FFFFFFFF"),
        new("经典绿", "#548F8F8F", "#FF2C2C2C", "#FFFFFFFF", "#FF189958", "#FF000000", "#FFFFFFFF")
    ];

    public bool Enabled { get; set; } = false;
    public bool IsLocked { get; set; } = false;
    public bool KeepLocked { get; set; } = false;
    public bool DoubleClickToUnlock { get; set; } = true;
    public bool ExcludeFromScreenCapture { get; set; } = false;
    public bool AutoResetWindowPos { get; set; } = true;
    public int LyricOffsetMs { get; set; } = 0;

    // HotLyric CommonSettings
    // "TranslationOrNext" | "NextLineOnly" | "TranslationOnly" | "SingleLine"
    public string SecondRowType { get; set; } = "TranslationOrNext";
    public bool KaraokeEnabled { get; set; } = true;
    public string Alignment { get; set; } = "Center"; // "Left" | "Center" | "Right"
    public bool HideOnPaused { get; set; } = false;

    // HotLyric ThemeSettings (Performance + Text + Font + Style)
    public bool TextOpacityMask { get; set; } = true;
    public string LowPowerMode { get; set; } = "Auto"; // "Auto" | "On" | "Off"
    public string ScrollAnimationMode { get; set; } = "Fast"; // "Fast" | "Slow" | "Disabled"
    public bool AlwaysShowBackground { get; set; } = false;
    public bool HideOnFullscreen { get; set; } = false;

    // TextStrokeType: "Auto" | "Enabled" | "Disabled"
    public string TextStrokeType { get; set; } = "Auto";
    public bool TextShadowEnabled { get; set; } = true;
    public double LyricOpacity { get; set; } = 1.0;

    public string FontFamily { get; set; } = "Microsoft YaHei UI";
    public string WesternFontFamily { get; set; } = string.Empty;
    public string JapaneseFontFamily { get; set; } = string.Empty;
    public string KoreanFontFamily { get; set; } = string.Empty;
    public bool IsBold { get; set; } = true;
    public bool IsItalic { get; set; } = false;

    public string GetCompositeFontFamily()
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(FontFamily)) list.Add(FontFamily.Trim());
        if (!string.IsNullOrWhiteSpace(WesternFontFamily)) list.Add(WesternFontFamily.Trim());
        if (!string.IsNullOrWhiteSpace(JapaneseFontFamily)) list.Add(JapaneseFontFamily.Trim());
        if (!string.IsNullOrWhiteSpace(KoreanFontFamily)) list.Add(KoreanFontFamily.Trim());
        return list.Count > 0 ? string.Join(", ", list) : "Microsoft YaHei UI";
    }

    // Exact 6 HotLyric theme colors
    public string ThemePreset { get; set; } = "默认";
    public string BorderColor { get; set; } = "#548F8F8F";
    public string BackgroundColor { get; set; } = "#FF2C2C2C";
    public string LyricColor { get; set; } = "#FFFFFFFF";
    public string KaraokeColor { get; set; } = "#FFFFA04D";
    public string LyricStrokeColor { get; set; } = "#FF000000";
    public string KaraokeStrokeColor { get; set; } = "#FF000000";

    // Window geometry (HotLyric default: 620 x 140)
    public int WindowX { get; set; } = -1;
    public int WindowY { get; set; } = -1;
    public int WindowWidth { get; set; } = 680;
    public int WindowHeight { get; set; } = 148;

    public void ApplyPreset(string presetName)
    {
        var preset = OfficialPresets.FirstOrDefault(p => p.Name == presetName);
        if (preset is null)
        {
            ThemePreset = "自定义";
            return;
        }
        ThemePreset = preset.Name;
        BorderColor = preset.BorderColor;
        BackgroundColor = preset.BackgroundColor;
        LyricColor = preset.LyricColor;
        KaraokeColor = preset.KaraokeColor;
        LyricStrokeColor = preset.LyricStrokeColor;
        KaraokeStrokeColor = preset.KaraokeStrokeColor;
    }
}

public sealed class QueueSnapshot
{
    public List<TrackItem> Tracks { get; set; } = [];
    public int CurrentIndex { get; set; } = -1;
}
