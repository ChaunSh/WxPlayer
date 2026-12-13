using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml.Controls;

namespace NewPlayer.Controls;

// CanvasAnimatedControl supplies the existing frame clock but its back buffer is SDR.
// Attach one FP16 surface to the small lyric host only while this output is HDR.
internal sealed class DesktopHdrSurface : IDisposable
{
    private readonly Grid _host;
    private readonly object _gate = new();
    private LyricSwapChain? _output;
    public LyricLuminance Light { get; }

    public DesktopHdrSurface(Grid host, LyricLuminance light)
    {
        _host = host;
        Light = light;
        try
        {
            _output = new((float)host.ActualWidth, (float)host.ActualHeight, (float)(96 * host.XamlRoot.RasterizationScale));
            _host.Children.Add(_output.Panel);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public bool Draw(Action<CanvasDrawingSession, LyricLuminance> draw)
    {
        lock (_gate)
        {
            if (_output == null) return false;
            using (var ds = _output.Begin()) draw(ds, Light);
            _output.Present();
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_output is null) return;
            _host.Children.Remove(_output.Panel);
            _output.Dispose();
            _output = null;
        }
    }
}
