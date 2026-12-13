using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;

namespace NewPlayer.Controls;

/// <summary>One stationary, tiled layer over the dimmed artwork, independent of cover rotation.</summary>
public sealed class BackgroundDither : UserControl
{
    private CompositionGraphicsDevice? _graphics;
    private CompositionDrawingSurface? _surface;
    private CompositionSurfaceBrush? _tile;
    private CompositionEffectBrush? _wrap;
    private SpriteVisual? _visual;
    private XamlRoot? _root;

    public BackgroundDither()
    {
        IsHitTestVisible = false;
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) => Detach();
    }

    private void Attach()
    {
        if (_visual is not null) return;
        try
        {
            const int side = DitherTile.Side;
            var compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
            var device = CanvasDevice.GetSharedDevice();
            _graphics = CanvasComposition.CreateCompositionGraphicsDevice(compositor, device);
            _surface = _graphics.CreateDrawingSurface(new Windows.Foundation.Size(side, side),
                DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
            using (var bitmap = CanvasBitmap.CreateFromBytes(device, DitherTile.Create(), side, side,
                       Windows.Graphics.DirectX.DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied))
            using (var ds = CanvasComposition.CreateDrawingSession(_surface))
            {
                ds.Blend = CanvasBlend.Copy;
                ds.DrawImage(bitmap);
            }

            _tile = compositor.CreateSurfaceBrush(_surface);
            _tile.Stretch = CompositionStretch.None;
            _tile.HorizontalAlignmentRatio = _tile.VerticalAlignmentRatio = 0;
            using var border = new BorderEffect
            {
                ExtendX = CanvasEdgeBehavior.Wrap, ExtendY = CanvasEdgeBehavior.Wrap,
                Source = new CompositionEffectSourceParameter("tile")
            };
            using var factory = compositor.CreateEffectFactory(border);
            _wrap = factory.CreateBrush();
            _wrap.SetSourceParameter("tile", _tile);
            _visual = compositor.CreateSpriteVisual();
            _visual.Brush = _wrap;
            _root = XamlRoot;
            _root.Changed += OnRootChanged;
            SetDensity(_root.RasterizationScale);
            ElementCompositionPreview.SetElementChildVisual(this, _visual);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // An unsupported composition effect must not hide the cover or lyrics.
            System.Diagnostics.Debug.WriteLine(ex);
            Detach();
        }
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) =>
        SetDensity(sender.RasterizationScale);

    private void SetDensity(double scale)
    {
        if (_visual is null) return;
        // A texel stays one physical pixel on scaled displays, including after monitor changes.
        float density = (float)scale;
        _visual.RelativeSizeAdjustment = new Vector2(density);
        _visual.Scale = new Vector3(1 / density, 1 / density, 1);
    }

    private void Detach()
    {
        if (_root is not null) _root.Changed -= OnRootChanged;
        _root = null;
        ElementCompositionPreview.SetElementChildVisual(this, null);
        _visual?.Dispose();
        _wrap?.Dispose();
        _tile?.Dispose();
        _surface?.Dispose();
        _graphics?.Dispose();
        _visual = null;
        _wrap = null;
        _tile = null;
        _surface = null;
        _graphics = null;
    }
}
