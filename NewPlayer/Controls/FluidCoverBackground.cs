using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace NewPlayer.Controls;

/// <summary>
/// Ultra-low-memory Win2D GPU-accelerated fluid blurred album cover background:
/// downscales cover onto a 160x160 render target before Gaussian blur and pauses completely when overlay is hidden.
/// </summary>
public sealed class FluidCoverBackground : UserControl
{
    private readonly CanvasAnimatedControl _canvas;
    private CanvasRenderTarget? _smallCover;
    private string? _pendingCoverPath;
    private readonly object _bitmapLock = new();
    private float _phase;
    private bool _enabled = true;
    private bool _overlayVisible;

    public bool IsFluidEnabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            UpdatePausedState();
        }
    }

    public FluidCoverBackground()
    {
        _canvas = new CanvasAnimatedControl
        {
            TargetElapsedTime = TimeSpan.FromMilliseconds(40), // ~25fps fluid drift, minimal GPU/RAM cost
            ClearColor = Color.FromArgb(255, 16, 16, 22),
            Paused = true // Paused by default while ImmersiveOverlay is collapsed!
        };
        _canvas.CreateResources += Canvas_CreateResources;
        _canvas.Update += Canvas_Update;
        _canvas.Draw += Canvas_Draw;
        Content = _canvas;

        Unloaded += (_, _) =>
        {
            _canvas.Paused = true;
            _canvas.RemoveFromVisualTree();
            lock (_bitmapLock)
            {
                _smallCover?.Dispose();
                _smallCover = null;
            }
        };
    }

    public void SetOverlayVisible(bool visible)
    {
        _overlayVisible = visible;
        UpdatePausedState();
        if (visible && _canvas.ReadyToDraw && _smallCover is null && !string.IsNullOrWhiteSpace(_pendingCoverPath) && File.Exists(_pendingCoverPath))
        {
            _ = LoadCoverAsync(_canvas, _pendingCoverPath);
        }
    }

    private void UpdatePausedState()
    {
        _canvas.Paused = !_overlayVisible || !_enabled;
    }

    public void SetCoverImagePath(string? localFilePath)
    {
        _pendingCoverPath = localFilePath;
        if (_overlayVisible && _canvas.ReadyToDraw && !string.IsNullOrWhiteSpace(localFilePath) && File.Exists(localFilePath))
        {
            _ = LoadCoverAsync(_canvas, localFilePath);
        }
    }

    private void Canvas_CreateResources(CanvasAnimatedControl sender, CanvasCreateResourcesEventArgs args)
    {
        if (_overlayVisible && !string.IsNullOrWhiteSpace(_pendingCoverPath) && File.Exists(_pendingCoverPath))
        {
            args.TrackAsyncAction(LoadCoverAsync(sender, _pendingCoverPath).AsAsyncAction());
        }
    }

    private async Task LoadCoverAsync(ICanvasResourceCreator creator, string path)
    {
        try
        {
            using var full = await CanvasBitmap.LoadAsync(creator, path);
            // Downscale to a compact 160x160 GPU texture before blur (saves >150MB offscreen D2D memory!)
            var small = new CanvasRenderTarget(creator, 160, 160, 96f);
            using (var ds = small.CreateDrawingSession())
            {
                ds.DrawImage(full, new Rect(0, 0, 160, 160));
            }
            lock (_bitmapLock)
            {
                _smallCover?.Dispose();
                _smallCover = small;
            }
        }
        catch { }
    }

    private void Canvas_Update(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        if (!_overlayVisible || !_enabled) return;
        _phase += (float)args.Timing.ElapsedTime.TotalSeconds * 0.22f;
    }

    private void Canvas_Draw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        var w = (float)sender.Size.Width;
        var h = (float)sender.Size.Height;
        if (w <= 0 || h <= 0) return;

        CanvasRenderTarget? bmp;
        lock (_bitmapLock) { bmp = _smallCover; }

        if (bmp is null || !_enabled)
        {
            ds.FillRectangle(0, 0, w, h, Color.FromArgb(255, 18, 17, 24));
            return;
        }

        try
        {
            float bw = (float)bmp.SizeInPixels.Width;
            float bh = (float)bmp.SizeInPixels.Height;
            float baseScale = MathF.Max(w / bw, h / bh) * 1.42f;

            float dx1 = MathF.Sin(_phase) * w * 0.12f;
            float dy1 = MathF.Cos(_phase * 0.8f) * h * 0.12f;
            using var t1 = new Transform2DEffect
            {
                Source = bmp,
                TransformMatrix =
                    Matrix3x2.CreateTranslation(-bw / 2f, -bh / 2f) *
                    Matrix3x2.CreateRotation(_phase * 0.15f) *
                    Matrix3x2.CreateScale(baseScale) *
                    Matrix3x2.CreateTranslation(w / 2f + dx1, h / 2f + dy1)
            };

            float dx2 = MathF.Cos(_phase * 0.7f) * w * 0.16f;
            float dy2 = MathF.Sin(_phase * 1.1f) * h * 0.14f;
            using var t2 = new Transform2DEffect
            {
                Source = bmp,
                TransformMatrix =
                    Matrix3x2.CreateTranslation(-bw / 2f, -bh / 2f) *
                    Matrix3x2.CreateRotation(-_phase * 0.12f + 1.2f) *
                    Matrix3x2.CreateScale(baseScale * 1.15f) *
                    Matrix3x2.CreateTranslation(w / 2f + dx2, h / 2f + dy2)
            };

            using var sat = new SaturationEffect { Source = t1, Saturation = 1.35f };
            using var blend = new BlendEffect { Background = sat, Foreground = t2, Mode = BlendEffectMode.SoftLight };
            using var blur = new GaussianBlurEffect
            {
                Source = blend,
                BlurAmount = 32f,
                Optimization = EffectOptimization.Speed,
                BorderMode = EffectBorderMode.Hard
            };

            ds.DrawImage(blur);
            ds.FillRectangle(0, 0, w, h, Color.FromArgb(145, 10, 10, 16));
        }
        catch
        {
            ds.FillRectangle(0, 0, w, h, Color.FromArgb(255, 18, 17, 24));
        }
    }
}
