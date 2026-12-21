using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace NewPlayer.Controls;

/// <summary>Blur once per cover. Only the compositor moves the two tinted layers.</summary>
public sealed class FluidCoverBackground : UserControl, ILyricBackdrop
{
    private readonly Grid _host = new();
    private readonly Image _base = new() { Stretch = Stretch.Fill };
    private readonly Image _drift = new() { Stretch = Stretch.Fill, Opacity = 0.48 };
    private CanvasRenderTarget? _hdrBitmap;
    private string? _requestedPath;
    private string? _displayedPath;
    private string? _loadingPath;
    private bool _visible;
    private bool _enabled = true;
    private bool _playing;
    private bool _running;
    private bool _externalRender;
    private int _generation;

    CanvasBitmap? ILyricBackdrop.BlurredBitmap => _enabled ? _hdrBitmap : null;
    event Action? ILyricBackdrop.BackdropChanged
    {
        add => _backdropChanged += value;
        remove => _backdropChanged -= value;
    }
    private event Action? _backdropChanged;

    public FluidCoverBackground()
    {
        IsHitTestVisible = false;
        _host.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0), EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop { Color = Color.FromArgb(255, 46, 65, 71), Offset = 0 },
                new GradientStop { Color = Color.FromArgb(255, 25, 28, 40), Offset = 0.65 },
                new GradientStop { Color = Color.FromArgb(255, 41, 35, 48), Offset = 1 }
            }
        };
        _host.Children.Add(_base);
        _host.Children.Add(_drift);
        Content = _host;
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) =>
        {
            SetOverlayVisible(false);
            ReleaseSurfaces();
        };
        SizeChanged += (_, e) =>
        {
            _host.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
            var center = new Vector3((float)e.NewSize.Width / 2, (float)e.NewSize.Height / 2, 0);
            var baseVisual = ElementCompositionPreview.GetElementVisual(_base);
            var driftVisual = ElementCompositionPreview.GetElementVisual(_drift);
            baseVisual.CenterPoint = driftVisual.CenterPoint = center;
            // A square large enough for every angle, even on ultrawide monitors.
            float scale = 1.10f * MathF.Sqrt(center.X * center.X + center.Y * center.Y)
                          / Math.Max(1, Math.Min(center.X, center.Y));
            baseVisual.Scale = driftVisual.Scale = new Vector3(scale, scale, 1);
        };
        ElementCompositionPreview.GetElementVisual(_drift).RotationAngleInDegrees = 113;
    }

    public bool IsFluidEnabled
    {
        get => _enabled;
        set { if (_enabled != value) { _enabled = value; Refresh(); _backdropChanged?.Invoke(); } }
    }

    void ILyricBackdrop.SetExternalRender(bool external)
    {
        if (_externalRender == external) return;
        _externalRender = external;
        Refresh();
    }

    public void SetPlaying(bool playing)
    {
        _playing = playing;
        Refresh();
    }

    public void SetOverlayVisible(bool visible)
    {
        _visible = visible;
        Refresh();
    }

    public void SetCoverImagePath(string? path)
    {
        if (path == _requestedPath) return;
        _requestedPath = path;
        _generation++;
        _loadingPath = null;
        Refresh();
    }

    public void ReleaseSurfaces()
    {
        _generation++;
        _loadingPath = null;
        _displayedPath = null;
        _base.Source = _drift.Source = null;
        if (_hdrBitmap is not null)
        {
            _hdrBitmap.Dispose();
            _hdrBitmap = null;
            _backdropChanged?.Invoke();
        }
        if (_running)
        {
            _running = false;
            Rotate(_base, false, 0, 360, 56);
            Rotate(_drift, false, 113, -360, 39);
        }
    }

    private void Refresh()
    {
        if (!_enabled || _requestedPath is null)
        {
            _base.Source = _drift.Source = null;
            _displayedPath = null;
            if (_hdrBitmap is not null)
            {
                _hdrBitmap.Dispose();
                _hdrBitmap = null;
                _backdropChanged?.Invoke();
            }
        }
        if (!_visible || !_enabled || !IsLoaded)
        {
            _generation++;
            _loadingPath = null;
        }
        else if (_requestedPath is { } path && _loadingPath != path &&
                 (_displayedPath != path || (_externalRender && _hdrBitmap is null)))
        {
            _loadingPath = path;
            _ = PrepareAsync(path, ++_generation);
        }

        bool run = !_externalRender && _visible && _enabled && IsLoaded && _playing && _displayedPath is not null && Motion.Enabled;
        if (_running == run) return;
        _running = run;
        Rotate(_base, run, 0, 360, 56);
        Rotate(_drift, run, 113, -360, 39);
    }

    private static void Rotate(Image image, bool run, float start, float turn, double seconds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(image);
        const string property = "RotationAngleInDegrees";
        var controller = visual.TryGetAnimationController(property);
        if (!run) { controller?.Pause(); return; }
        if (controller is not null) { controller.Resume(); return; }
        // Only the slow background rotation is stepped. Lyrics use the display cadence.
        using var steps = visual.Compositor.CreateStepEasingFunction((int)(seconds * 18));
        using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(0, start);
        animation.InsertKeyFrame(1, start + turn, steps);
        animation.Duration = TimeSpan.FromSeconds(seconds);
        animation.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation(property, animation);
    }

    private async Task PrepareAsync(string path, int generation)
    {
        const int size = 256;
        CanvasRenderTarget? hdrTarget = null;
        try
        {
            var device = CanvasDevice.GetSharedDevice();
            using var bitmap = await CanvasBitmap.LoadAsync(device, path);
            if (generation != _generation) return;
            var area = new Rect(0, 0, size, size);
            using var small = new CanvasRenderTarget(device, size, size, 96);
            using (var ds = small.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                ds.DrawImage(bitmap, area, bitmap.Bounds, 1, CanvasImageInterpolation.HighQualityCubic);
            }

            using var saturation = new SaturationEffect { Source = small, Saturation = 1.65f };
            using var blur = new GaussianBlurEffect
            {
                Source = saturation, BlurAmount = size * (13f / 144),
                BorderMode = EffectBorderMode.Hard, Optimization = EffectOptimization.Quality
            };
            // Only the HDR swap chain consumes a floating-point copy. When present,
            // also use it as the source for the XAML layer instead of blurring twice.
            if (_externalRender)
            {
                hdrTarget = new CanvasRenderTarget(device, size, size, 96,
                    Windows.Graphics.DirectX.DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
                using var ds = hdrTarget.CreateDrawingSession();
                ds.Clear(Colors.Transparent);
                ds.DrawImage(blur, area, area);
            }
            var texture = new CanvasImageSource(device, size, size, 96);
            using (var ds = texture.CreateDrawingSession(Colors.Transparent))
            {
                // Avoid rounding intermediate passes before the final 8-bit surface.
                if (device.IsBufferPrecisionSupported(CanvasBufferPrecision.Precision16Float))
                    ds.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
                if (hdrTarget is null) ds.DrawImage(blur, area, area);
                else ds.DrawImage(hdrTarget, area, area);
            }
            if (generation != _generation) return;
            _hdrBitmap?.Dispose();
            _hdrBitmap = hdrTarget;
            hdrTarget = null;
            _base.Source = _drift.Source = texture;
            _displayedPath = path;
            if (!_externalRender) Motion.FadeIn(_base, 520);
            Refresh();
            _backdropChanged?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation == _generation)
            {
                ReleaseSurfaces();
            }
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            hdrTarget?.Dispose();
            if (generation == _generation) _loadingPath = null;
        }
    }
}
