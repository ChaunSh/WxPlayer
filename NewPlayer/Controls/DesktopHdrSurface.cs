using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Windows.Foundation;

namespace NewPlayer.Controls;

// CanvasAnimatedControl supplies the existing frame clock but its back buffer is SDR.
// Attach one FP16 surface to the small lyric host only while this output is HDR.
internal sealed class DesktopHdrSurface : IDisposable
{
    private readonly Grid _host;
    private readonly object _gate = new();
    private CompositionGraphicsDevice? _graphics;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceBrush? _brush;
    private SpriteVisual? _visual;
    private Rect _pixels;
    private float _dpi;
    public LyricLuminance Light { get; }

    public DesktopHdrSurface(Grid host, LyricLuminance light)
    {
        _host = host;
        Light = light;
        try
        {
            double scale = host.XamlRoot.RasterizationScale;
            _dpi = (float)(96 * scale);
            var size = new Size(Math.Ceiling(host.ActualWidth * scale), Math.Ceiling(host.ActualHeight * scale));
            _pixels = new(0, 0, size.Width, size.Height);
            var compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            _graphics = CanvasComposition.CreateCompositionGraphicsDevice(compositor, CanvasDevice.GetSharedDevice());
            _surface = _graphics.CreateDrawingSurface(size, DirectXPixelFormat.R16G16B16A16Float,
                DirectXAlphaMode.Premultiplied);
            _brush = compositor.CreateSurfaceBrush(_surface);
            _brush.Stretch = CompositionStretch.Fill;
            _visual = compositor.CreateSpriteVisual();
            _visual.Size = new Vector2((float)host.ActualWidth, (float)host.ActualHeight);
            _visual.Brush = _brush;
            ElementCompositionPreview.SetElementChildVisual(host, _visual);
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
            if (_surface == null) return false;
            using var ds = CanvasComposition.CreateDrawingSession(_surface, _pixels, _dpi);
            ds.Clear(Microsoft.UI.Colors.Transparent);
            draw(ds, Light);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            ElementCompositionPreview.SetElementChildVisual(_host, null);
            _visual?.Dispose();
            _brush?.Dispose();
            _surface?.Dispose();
            _surface = null;
            _graphics?.Dispose();
        }
    }
}
