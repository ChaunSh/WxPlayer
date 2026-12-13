using Microsoft.Graphics.Display;
using Microsoft.UI;
using Microsoft.UI.Dispatching;

namespace NewPlayer.Controls;

// Each window can be on a different monitor. Listen only while its HDR lyrics are in use.
internal sealed class LyricDisplay : IDisposable
{
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private DisplayInformation? _display;
    private int _target;
    public LyricLuminance Light { get; private set; }
    public event Action? Changed;

    public void Configure(WindowId id, bool enabled, int target)
    {
        if (!enabled)
        {
            Dispose();
            return;
        }
        if (_display != null && _target == target) return;
        _target = target;
        try
        {
            if (_display is null)
            {
                _display = DisplayInformation.CreateForWindowId(id);
                _display.AdvancedColorInfoChanged += OnColorChanged;
            }
            Refresh();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Dispose(); }
    }

    private void OnColorChanged(DisplayInformation sender, object args) =>
        _dispatcher.TryEnqueue(() => { if (_display == sender) Refresh(); });

    private void Refresh()
    {
        LyricLuminance light = default;
        try
        {
            if (_display?.GetAdvancedColorInfo() is { } info)
                light = LyricLuminance.Resolve(info.CurrentAdvancedColorKind == DisplayAdvancedColorKind.HighDynamicRange,
                    _target, info.SdrWhiteLevelInNits, info.MaxLuminanceInNits);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        if (Light == light) return;
        Light = light;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (_display is null) return;
        var display = _display;
        _display = null;
        try { display.AdvancedColorInfoChanged -= OnColorChanged; } catch { }
        try { display.Dispose(); } catch { }
        Refresh();
    }
}
