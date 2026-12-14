using Microsoft.Graphics.Display;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;

namespace NewPlayer.Controls;

// Each window can be on a different monitor. Listen only while its HDR lyrics are in use.
internal sealed class LyricDisplay : IDisposable
{
    private static readonly Dictionary<DisplayId, DisplayInformation> SharedDisplays = [];
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private DisplayInformation? _display;
    private AppWindow? _window;
    private DisplayId? _monitor;
    private bool _pending;
    private int _target;
    public LyricLuminance Light { get; private set; }
    public string Status { get; private set; } = "";
    public event Action? Changed;

    public void Refresh()
    {
        if (_window is not null) SelectMonitor(true);
    }

    public void Configure(WindowId id, bool enabled, int target)
    {
        if (!enabled)
        {
            Dispose();
            return;
        }
        if (_window?.Id == id && _display != null && _target == target) return;
        _target = target;
        try
        {
            if (_window?.Id != id)
            {
                Detach();
                _window = AppWindow.GetFromWindowId(id);
                if (_window != null) _window.Changed += WindowChanged;
            }
            SelectMonitor(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportFailure(ex); }
    }

    private void WindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_pending || !(args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange)) return;
        _pending = true;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _pending = false;
            if (_window == sender) SelectMonitor(false);
        });
    }

    private void OnColorChanged(DisplayInformation sender, object args) =>
        _dispatcher.TryEnqueue(() => { if (_display == sender) SelectMonitor(true); });

    private void SelectMonitor(bool refresh)
    {
        try
        {
            if (_window == null) throw new InvalidOperationException();
            var monitor = DisplayArea.GetFromWindowId(_window.Id, DisplayAreaFallback.Nearest).DisplayId;
            if (_display == null || _monitor != monitor)
            {
                CloseDisplay();
                if (!SharedDisplays.TryGetValue(monitor, out var shared))
                {
                    shared = DisplayInformation.CreateForDisplayId(monitor);
                    SharedDisplays[monitor] = shared;
                }
                _display = shared;
                _monitor = monitor;
                _display.AdvancedColorInfoChanged += OnColorChanged;
            }
            else if (!refresh) return;

            var info = _display.GetAdvancedColorInfo();
            bool hdr = info.CurrentAdvancedColorKind == DisplayAdvancedColorKind.HighDynamicRange;
            double white = info.SdrWhiteLevelInNits, peak = info.MaxLuminanceInNits;
            var light = LyricLuminance.Resolve(hdr, _target, white, peak);
            string status = !hdr ? "当前屏幕处于 SDR 模式。请开启 Windows HDR 或移到 HDR 屏幕。"
                : !double.IsFinite(white) || white <= 0 ? "无法读取屏幕的 SDR 白色亮度，已使用普通显示。"
                : !light.IsHdr ? $"当前 SDR 白色亮度为 {white:0} 尼特，目标或屏幕峰值过低。"
                : $"当前屏幕已开启 HDR · SDR 白色 {white:0} 尼特 · 高亮目标 {light.Highlight * 80:0} 尼特";
            SetState(light, status);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportFailure(ex); }
    }

    private void ReportFailure(Exception ex) =>
        SetState(default, $"未能检测当前屏幕，已使用普通显示（0x{ex.HResult:X8}）。");

    private void SetState(LyricLuminance light, string status)
    {
        if (Light == light && Status == status) return;
        Light = light;
        Status = status;
        Changed?.Invoke();
    }

    private void CloseDisplay()
    {
        if (_display is null) return;
        var display = _display;
        _display = null;
        _monitor = null;
        // Unsubscribe only; never call DisplayInformation.Dispose() in WinAppSDK 1.7 as it
        // races with CoreMessagingXP's internal notification sink and triggers 0xc000027b FailFast.
        try { display.AdvancedColorInfoChanged -= OnColorChanged; } catch { }
    }

    private void Detach()
    {
        if (_window != null) _window.Changed -= WindowChanged;
        _window = null;
        CloseDisplay();
    }

    public void Dispose()
    {
        Detach();
        SetState(default, "");
    }
}
