using System.Numerics;
using System.Runtime.InteropServices;
using BlueFire.Toolkit.WinUI3;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Xaml;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
using WinCompositor = Windows.UI.Composition.Compositor;
using WinDispatcherQueue = Windows.System.DispatcherQueue;
using WinDispatcherQueueController = Windows.System.DispatcherQueueController;

namespace NewPlayer.Controls;

/// <summary>
/// Thread-safe port of cnbluefire/HotLyric's WindowAcrylicContext + AcrylicHelper:
/// Runs ALL Windows.UI.Composition calls strictly on its dedicated DispatcherQueue thread,
/// rendering genuine Windows 11 HostBackdrop Acrylic blur + rounded geometric clip + outer drop shadow
/// + pixel-snapped 1px border + 0.27s Opacity/Scale implicit animation behind the transparent XAML tree,
/// without ever conflicting with BlueFire.Toolkit.WinUI3's TransparentBackdrop.
/// </summary>
internal sealed class HotLyricAcrylicHost : IDisposable
{
    private const uint WM_SIZE = 0x0005;
    private const uint WM_SHOWWINDOW = 0x0018;
    private const uint WM_WINDOWPOSCHANGED = 0x0047;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint SWP_NOSIZE = 0x0001;
    private const float MaxBlurRadius = 72f;
    private const string ScaleAnimationSize = "12f";

    private static readonly TimeSpan OpacityAnimationDuration = TimeSpan.FromSeconds(0.27);
    private static readonly bool IsHostBackdropSupported = Environment.OSVersion.Version >= new Version(10, 0, 22000, 0);
    private static readonly bool IsPixelSnappingSupported = Environment.OSVersion.Version >= new Version(10, 0, 20384, 0);

    private static WinCompositor? _sharedCompositor;
    private static WinDispatcherQueueController? _sharedDqc;
    private static readonly object _compositorLock = new();

    private Window? _window;
    private nint _hwnd;
    private WindowManager? _windowManager;
    private Thickness _margin = new(10);
    private float _cornerRadius = 8f;
    private volatile bool _disposed;

    // All Composition objects below are accessed EXCLUSIVELY on _sharedDqc.DispatcherQueue
    private DesktopWindowTarget? _desktopTarget;
    private ContainerVisual? _rootVisual;
    private ContainerVisual? _blurAndShadowContainer;
    private SpriteVisual? _shadowHostVisual;
    private CompositionPathGeometry? _shadowClipGeom;
    private CompositionPathGeometry? _shadowHostGeom;
    private ShapeVisual? _shadowHostShapeVisual;
    private CompositionVisualSurface? _shadowHostSurface;
    private SpriteVisual? _hostBackdropVisual;
    private CompositionPathGeometry? _hostBackdropGeom;
    private CompositionEffectBrush? _acrylicEffectBrush;
    private CompositionBackdropBrush? _backdropBrush;
    private CompositionColorBrush? _flushBrush;
    private CompositionSpriteShape? _borderShape;
    private CompositionColorBrush? _borderBrush;
    private CompositionPathGeometry? _borderGeom;

    private static (WinCompositor Compositor, WinDispatcherQueue Queue) EnsureCompositor()
    {
        if (_sharedCompositor is not null && _sharedDqc is not null)
            return (_sharedCompositor, _sharedDqc.DispatcherQueue);

        lock (_compositorLock)
        {
            if (_sharedCompositor is null)
            {
                using var ev = new ManualResetEventSlim(false);
                _sharedDqc = WinDispatcherQueueController.CreateOnDedicatedThread();
                _sharedDqc.DispatcherQueue.TryEnqueue(Windows.System.DispatcherQueuePriority.High, () =>
                {
                    _sharedCompositor = new WinCompositor();
                    ev.Set();
                });
                ev.Wait();
            }
        }
        return (_sharedCompositor!, _sharedDqc!.DispatcherQueue);
    }

    public void Attach(Window window, nint hwnd, Thickness margin, float cornerRadius = 8f)
    {
        _window = window;
        _hwnd = hwnd;
        _margin = margin;
        _cornerRadius = cornerRadius;

        var (compositor, queue) = EnsureCompositor();

        _windowManager = WindowManager.Get(window);
        if (_windowManager is not null)
            _windowManager.WindowMessageReceived += WindowManager_WindowMessageReceived;

        int initW = window.AppWindow.Size.Width;
        int initH = window.AppWindow.Size.Height;
        uint initDpi = Math.Max(96u, GetDpiForWindow(hwnd));

        queue.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                BuildVisualTreeOnCompThread(compositor, hwnd);
                UpdateSizeOnCompThread(initW, initH, initDpi);
                if (_rootVisual is not null) _rootVisual.IsVisible = true;
            }
            catch { }
        });
    }

    public void SetOpacity(float opacity)
    {
        if (_disposed) return;
        var (_, queue) = EnsureCompositor();
        queue.TryEnqueue(() =>
        {
            if (_disposed || _blurAndShadowContainer is null) return;
            if (MathF.Abs(_blurAndShadowContainer.Opacity - opacity) < 0.001f) return;
            if (_blurAndShadowContainer.Opacity == 0f && opacity > 0f && _acrylicEffectBrush is not null && _flushBrush is not null && _backdropBrush is not null)
            {
                _acrylicEffectBrush.SetSourceParameter("source", _flushBrush);
                _acrylicEffectBrush.SetSourceParameter("source", _backdropBrush);
            }
            _blurAndShadowContainer.Opacity = opacity;
        });
    }

    public void UpdateThemeColors(Color backgroundColor, Color borderColor, double tintOpacity = 0.62)
    {
        if (_disposed) return;
        var (_, queue) = EnsureCompositor();
        queue.TryEnqueue(() =>
        {
            if (_disposed || _borderBrush is null || _acrylicEffectBrush is null) return;
            _borderBrush.Color = borderColor;

            var lumColor = Color.FromArgb((byte)(0.80 * 255), backgroundColor.R, backgroundColor.G, backgroundColor.B);
            var tintColor = Color.FromArgb((byte)Math.Round(backgroundColor.A * tintOpacity), backgroundColor.R, backgroundColor.G, backgroundColor.B);

            _acrylicEffectBrush.Properties.InsertColor("LuminosityColorEffect.Color", lumColor);
            _acrylicEffectBrush.Properties.InsertColor("TintColorEffect.Color", tintColor);
            _acrylicEffectBrush.Properties.InsertColor("TintColorEffectWithoutAlpha.Color", tintColor);
            _acrylicEffectBrush.Properties.InsertScalar("TintColorWithoutAlphaOpacityEffect.Opacity", tintColor.A == 255 ? 1f : 0f);
            _acrylicEffectBrush.Properties.InsertScalar("TintColorOpacityEffect.Opacity", tintColor.A == 255 ? 0f : 1f);
            _acrylicEffectBrush.Properties.InsertColor("FallbackColorEffect.Color", backgroundColor);
        });
    }

    public void SyncSize()
    {
        if (_disposed || _window is null) return;
        int w = _window.AppWindow.Size.Width;
        int h = _window.AppWindow.Size.Height;
        uint dpi = Math.Max(96u, GetDpiForWindow(_hwnd));
        var (_, queue) = EnsureCompositor();
        queue.TryEnqueue(() =>
        {
            if (!_disposed) UpdateSizeOnCompThread(w, h, dpi);
        });
    }

    private unsafe void WindowManager_WindowMessageReceived(WindowManager sender, WindowMessageReceivedEventArgs e)
    {
        if (_window is null || _disposed) return;
        if (e.MessageId is WM_DPICHANGED or WM_SHOWWINDOW or WM_SIZE)
        {
            _window.DispatcherQueue.TryEnqueue(SyncSize);
        }
        else if (e.MessageId == WM_WINDOWPOSCHANGED)
        {
            var wp = (WINDOWPOS*)e.LParam.ToPointer();
            if ((wp->flags & SWP_NOSIZE) == 0)
                _window.DispatcherQueue.TryEnqueue(SyncSize);
        }
    }

    private void BuildVisualTreeOnCompThread(WinCompositor compositor, nint hwnd)
    {
        _rootVisual = compositor.CreateContainerVisual();
        _rootVisual.RelativeSizeAdjustment = Vector2.One;
        _rootVisual.IsVisible = false;

        _blurAndShadowContainer = compositor.CreateContainerVisual();
        _blurAndShadowContainer.Opacity = 0f;

        // 1. Outer-only DropShadow
        var dropShadow = compositor.CreateDropShadow();
        dropShadow.Offset = new Vector3(0, 3, 0);
        dropShadow.BlurRadius = 12f;
        dropShadow.Color = Color.FromArgb(255, 0, 0, 0);
        dropShadow.Opacity = 0.78f;
        dropShadow.SourcePolicy = CompositionDropShadowSourcePolicy.InheritFromVisualContent;

        _shadowClipGeom = compositor.CreatePathGeometry();
        _shadowHostGeom = compositor.CreatePathGeometry();
        var shadowShape = compositor.CreateSpriteShape(_shadowHostGeom);
        shadowShape.FillBrush = compositor.CreateColorBrush(Color.FromArgb(255, 255, 255, 255));

        _shadowHostShapeVisual = compositor.CreateShapeVisual();
        _shadowHostShapeVisual.Shapes.Add(shadowShape);

        _shadowHostSurface = compositor.CreateVisualSurface();
        _shadowHostSurface.SourceVisual = _shadowHostShapeVisual;

        var shadowSurfaceBrush = compositor.CreateSurfaceBrush(_shadowHostSurface);
        shadowSurfaceBrush.Stretch = CompositionStretch.Uniform;

        _shadowHostVisual = compositor.CreateSpriteVisual();
        _shadowHostVisual.Brush = shadowSurfaceBrush;
        _shadowHostVisual.Shadow = dropShadow;
        _shadowHostVisual.Clip = compositor.CreateGeometricClip(_shadowClipGeom);

        // 2. Real HostBackdrop Acrylic Brush (Win11 HostBackdrop + Luminosity + Tint + Blur)
        (_acrylicEffectBrush, _backdropBrush, _flushBrush) = CreateAcrylicBrush(compositor);

        _hostBackdropVisual = compositor.CreateSpriteVisual();
        _hostBackdropVisual.RelativeSizeAdjustment = Vector2.One;

        var acrylicVisual = compositor.CreateSpriteVisual();
        acrylicVisual.Brush = _acrylicEffectBrush;
        acrylicVisual.RelativeSizeAdjustment = Vector2.One;
        _hostBackdropVisual.Children.InsertAtTop(acrylicVisual);

        if (IsHostBackdropSupported)
        {
            var fixVisual = compositor.CreateSpriteVisual();
            fixVisual.Brush = compositor.CreateColorBrush(Color.FromArgb(255, 0, 0, 0));
            fixVisual.RelativeSizeAdjustment = Vector2.One;
            _hostBackdropVisual.Children.InsertAtBottom(fixVisual);
        }

        _hostBackdropGeom = compositor.CreatePathGeometry();
        _hostBackdropVisual.Clip = compositor.CreateGeometricClip(_hostBackdropGeom);

        // 3. Pixel-snapped 1px Rounded Border
        _borderBrush = compositor.CreateColorBrush(Color.FromArgb(84, 143, 143, 143));
        _borderGeom = compositor.CreatePathGeometry();
        _borderShape = compositor.CreateSpriteShape(_borderGeom);
        _borderShape.StrokeBrush = _borderBrush;
        _borderShape.StrokeThickness = 1f;

        var borderVisual = compositor.CreateShapeVisual();
        borderVisual.RelativeSizeAdjustment = Vector2.One;
        borderVisual.Shapes.Add(_borderShape);
        if (IsPixelSnappingSupported)
            borderVisual.IsPixelSnappingEnabled = true;

        _blurAndShadowContainer.Children.InsertAtTop(_shadowHostVisual);
        _blurAndShadowContainer.Children.InsertAtTop(_hostBackdropVisual);
        _blurAndShadowContainer.Children.InsertAtTop(borderVisual);
        _rootVisual.Children.InsertAtTop(_blurAndShadowContainer);

        // 4. HotLyric signature 0.27s Opacity + Scale implicit animation
        var centerBind = compositor.CreateExpressionAnimation("Vector3(this.Target.Size.X / 2, this.Target.Size.Y / 2, 0)");
        _blurAndShadowContainer.StartAnimation("CenterPoint", centerBind);

        var scaleBind = compositor.CreateExpressionAnimation(
            $"Vector3(({ScaleAnimationSize} / max(this.Target.Size.X, 1f)) * (1 - this.Target.Opacity) + 1, ({ScaleAnimationSize} / max(this.Target.Size.Y, 1f)) * (1 - this.Target.Opacity) + 1, 1)");
        _blurAndShadowContainer.StartAnimation("Scale", scaleBind);

        var imp = compositor.CreateImplicitAnimationCollection();
        var opAnim = compositor.CreateScalarKeyFrameAnimation();
        opAnim.InsertExpressionKeyFrame(1, "this.FinalValue");
        opAnim.Duration = OpacityAnimationDuration;
        opAnim.Target = "Opacity";
        imp[opAnim.Target] = opAnim;
        _blurAndShadowContainer.ImplicitAnimations = imp;

        // Attach behind XAML content (isTopmost = false)
        var interop = compositor.As<ICompositorDesktopInterop>();
        interop.CreateDesktopWindowTarget(hwnd, false, out var rawTarget);
        _desktopTarget = DesktopWindowTarget.FromAbi(rawTarget);
        _desktopTarget.Root = _rootVisual;
    }

    private void UpdateSizeOnCompThread(int pixelW, int pixelH, uint dpi)
    {
        if (_rootVisual is null || _blurAndShadowContainer is null || _shadowHostVisual is null ||
            _shadowClipGeom is null || _shadowHostGeom is null || _shadowHostSurface is null ||
            _shadowHostShapeVisual is null || _hostBackdropGeom is null || _borderGeom is null || _borderShape is null)
            return;

        float scale = dpi / 96f;
        _rootVisual.Scale = new Vector3(scale, scale, 1f);

        float fullW = pixelW * 96f / dpi;
        float fullH = pixelH * 96f / dpi;
        _rootVisual.Size = new Vector2(fullW, fullH);

        float width = fullW - (float)_margin.Left - (float)_margin.Right;
        float height = fullH - (float)_margin.Top - (float)_margin.Bottom;
        if (width <= 2f || height <= 2f)
        {
            _shadowHostVisual.IsVisible = false;
            return;
        }

        var size = new Vector2(width, height);
        _blurAndShadowContainer.Offset = new Vector3((float)_margin.Left, (float)_margin.Top, 0f);
        _blurAndShadowContainer.Size = size;
        _shadowHostVisual.Size = size;
        _shadowHostVisual.IsVisible = true;
        _shadowHostSurface.SourceSize = size;
        _shadowHostShapeVisual.Size = size;

        float borderThickness = IsPixelSnappingSupported
            ? 1f
            : (float)(Math.Round(1.0 * dpi / 96.0) * 96.0 / dpi);
        _borderShape.StrokeThickness = borderThickness;

        using (var gOuter = CanvasGeometry.CreateRoundedRectangle(null, new Rect(-MaxBlurRadius, -MaxBlurRadius, width + MaxBlurRadius * 2, height + MaxBlurRadius * 2), MaxBlurRadius, MaxBlurRadius))
        using (var gInner = CanvasGeometry.CreateRoundedRectangle(null, new Rect(borderThickness, borderThickness, width - borderThickness * 2, height - borderThickness * 2), _cornerRadius, _cornerRadius))
        using (var gClip = gOuter.CombineWith(gInner, Matrix3x2.Identity, CanvasGeometryCombine.Exclude))
            _shadowClipGeom.Path = new CompositionPath(gClip);

        using (var gHost = CanvasGeometry.CreateRoundedRectangle(null, new Rect(borderThickness + 0.5f, borderThickness + 0.5f, width - 2 * (borderThickness + 0.5f), height - 2 * (borderThickness + 0.5f)), _cornerRadius, _cornerRadius))
            _shadowHostGeom.Path = new CompositionPath(gHost);

        using (var gBg = CanvasGeometry.CreateRoundedRectangle(null, new Rect(0, 0, width, height), _cornerRadius, _cornerRadius))
            _hostBackdropGeom.Path = new CompositionPath(gBg);

        using (var gBorder = CanvasGeometry.CreateRoundedRectangle(null, new Rect(borderThickness / 2f, borderThickness / 2f, width - borderThickness, height - borderThickness), _cornerRadius - borderThickness / 2f, _cornerRadius - borderThickness / 2f))
            _borderGeom.Path = new CompositionPath(gBorder);
    }

    private static (CompositionEffectBrush Brush, CompositionBackdropBrush Backdrop, CompositionColorBrush Flush) CreateAcrylicBrush(WinCompositor compositor)
    {
        var defaultTint = Color.FromArgb(255, 44, 44, 44);
        var acrylicCore = new CompositeEffect
        {
            Mode = CanvasComposite.SourceOver,
            Sources =
            {
                new OpacityEffect
                {
                    Name = "TintColorOpacityEffect",
                    Opacity = 1f,
                    Source = new BlendEffect
                    {
                        Mode = BlendEffectMode.Luminosity,
                        Foreground = new ColorSourceEffect { Name = "TintColorEffect", Color = defaultTint },
                        Background = new BlendEffect
                        {
                            Mode = BlendEffectMode.Color,
                            Foreground = new ColorSourceEffect { Name = "LuminosityColorEffect", Color = defaultTint },
                            Background = new GaussianBlurEffect
                            {
                                Name = "GaussianBlurEffect",
                                BlurAmount = 20f,
                                Source = new CompositionEffectSourceParameter("source"),
                                BorderMode = EffectBorderMode.Hard
                            }
                        }
                    }
                },
                new OpacityEffect
                {
                    Name = "TintColorWithoutAlphaOpacityEffect",
                    Opacity = 0f,
                    Source = new ColorSourceEffect { Name = "TintColorEffectWithoutAlpha", Color = defaultTint }
                }
            }
        };

        var effect = new CrossFadeEffect
        {
            Name = "CrossFadeEffect",
            Source1 = acrylicCore,
            Source2 = new ColorSourceEffect { Name = "FallbackColorEffect", Color = defaultTint },
            CrossFade = 1f
        };

        var factory = compositor.CreateEffectFactory(effect,
        [
            "CrossFadeEffect.CrossFade",
            "LuminosityColorEffect.Color",
            "TintColorEffect.Color",
            "FallbackColorEffect.Color",
            "TintColorEffectWithoutAlpha.Color",
            "TintColorOpacityEffect.Opacity",
            "TintColorWithoutAlphaOpacityEffect.Opacity",
            "GaussianBlurEffect.BlurAmount"
        ]);

        var flushBrush = compositor.CreateColorBrush(Color.FromArgb(0, 255, 255, 255));
        var brush = factory.CreateBrush();
        var backdrop = IsHostBackdropSupported ? compositor.CreateHostBackdropBrush() : compositor.CreateBackdropBrush();
        brush.Properties.InsertScalar("GaussianBlurEffect.BlurAmount", IsHostBackdropSupported ? 22f : 30f);
        brush.SetSourceParameter("source", backdrop);

        return (brush, backdrop, flushBrush);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_windowManager is not null)
        {
            _windowManager.WindowMessageReceived -= WindowManager_WindowMessageReceived;
            _windowManager = null;
        }
        _window = null;

        if (_sharedDqc is not null)
        {
            _sharedDqc.DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (_desktopTarget is not null)
                    {
                        _desktopTarget.Root = null;
                        _desktopTarget.Dispose();
                        _desktopTarget = null;
                    }
                    _acrylicEffectBrush?.Dispose();
                    _backdropBrush?.Dispose();
                    _flushBrush?.Dispose();
                    _rootVisual?.Dispose();
                }
                catch { }
            });
        }
    }

    [ComImport]
    [Guid("29E691FA-4567-4DCA-B319-D0F207EB6807")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        void CreateDesktopWindowTarget(nint hwndTarget, bool isTopmost, out nint result);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}
