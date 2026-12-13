using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Controls;

namespace NewPlayer.Controls;

// CanvasAnimatedControl supplies the existing frame clock but its back buffer is SDR.
// Attach one FP16 surface to the small lyric host only while this output is HDR.
internal sealed class DesktopHdrSurface : IDisposable
{
    private readonly Grid _host;
    private readonly object _gate = new();
    private readonly object _stateGate = new();
    private LyricSwapChain? _output;
    private LyricLuminance _light;
    private (float Width, float Height, float Dpi)? _pendingResize;
    private (float Width, float Height, float Dpi) _currentSize;
    private volatile bool _closing;

    public DesktopHdrSurface(Grid host, LyricLuminance light)
    {
        _host = host;
        _light = light;
        float width = MathF.Max(1, (float)host.ActualWidth);
        float height = MathF.Max(1, (float)host.ActualHeight);
        float dpi = (float)(96 * host.XamlRoot.RasterizationScale);
        _currentSize = (width, height, dpi);
        try
        {
            _output = new(width, height, dpi);
            _host.Children.Add(_output.Panel);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void UpdateLight(LyricLuminance light)
    {
        lock (_stateGate) _light = light;
    }

    public void Resize(float width, float height, float dpi)
    {
        if (_closing || width < 1 || height < 1 || dpi <= 0) return;
        LyricSwapChain? output;
        lock (_stateGate)
        {
            if (MathF.Abs(_currentSize.Width - width) < 0.5f &&
                MathF.Abs(_currentSize.Height - height) < 0.5f &&
                MathF.Abs(_currentSize.Dpi - dpi) < 0.5f)
            {
                return;
            }
            _currentSize = (width, height, dpi);
            _pendingResize = (width, height, dpi);
            output = _output;
        }
        output?.ResizePanel(width, height);
    }

    public bool Draw(Action<CanvasDrawingSession, LyricLuminance> draw)
    {
        if (_closing) return false;
        if (!Monitor.TryEnter(_gate)) return false;
        try
        {
            if (_closing || _output is not { } output) return false;
            LyricLuminance light;
            (float Width, float Height, float Dpi)? resize;
            lock (_stateGate)
            {
                light = _light;
                resize = _pendingResize;
                _pendingResize = null;
            }
            if (resize is { } r)
                output.ResizeBuffers(r.Width, r.Height, r.Dpi);
            using (var ds = output.Begin()) draw(ds, light);
            output.Present();
            return true;
        }
        finally
        {
            Monitor.Exit(_gate);
        }
    }

    public void Dispose()
    {
        _closing = true;
        LyricSwapChain? output;
        lock (_gate)
        {
            lock (_stateGate)
            {
                output = _output;
                _output = null;
                _pendingResize = null;
            }
        }
        if (output is null) return;
        _host.Children.Remove(output.Panel);
        output.Dispose();
    }
}
