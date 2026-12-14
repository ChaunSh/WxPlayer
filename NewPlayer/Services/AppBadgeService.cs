using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace NewPlayer.Services;

public enum AppBadgePlaybackState
{
    None,
    Playing,
    Paused,
    Buffering
}

/// <summary>
/// Updates the native Windows taskbar application badge (Playing / Paused / Buffering)
/// using MSIX BadgeUpdateManager. If Sparse Package Identity is not active or disabled by user,
/// no badge is displayed.
/// </summary>
public sealed class AppBadgeService : IDisposable
{
    private AppBadgePlaybackState _current = AppBadgePlaybackState.None;
    private bool _enabled = true;
    private bool _disposed;

    public bool IsEnabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (!_enabled)
                ApplyWinRtBadge(AppBadgePlaybackState.None);
            else
                ApplyWinRtBadge(_current);
        }
    }

    public void UpdateState(AppBadgePlaybackState state)
    {
        if (_disposed) return;
        if (_current == state && _enabled) return;
        _current = state;
        ApplyWinRtBadge(_enabled ? state : AppBadgePlaybackState.None);
    }

    public void Clear() => UpdateState(AppBadgePlaybackState.None);

    private static void ApplyWinRtBadge(AppBadgePlaybackState state)
    {
        if (!SparsePackageService.HasPackageIdentity) return;
        try
        {
            var updater = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
            if (state == AppBadgePlaybackState.None)
            {
                updater.Clear();
                return;
            }
            string glyph = state switch
            {
                AppBadgePlaybackState.Playing => "playing",
                AppBadgePlaybackState.Paused => "paused",
                AppBadgePlaybackState.Buffering => "activity",
                _ => "none"
            };
            var xml = BadgeUpdateManager.GetTemplateContent(BadgeTemplateType.BadgeGlyph);
            if (xml.SelectSingleNode("/badge") is XmlElement el)
                el.SetAttribute("value", glyph);
            updater.Update(new BadgeNotification(xml));
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        ApplyWinRtBadge(AppBadgePlaybackState.None);
        _disposed = true;
    }
}
