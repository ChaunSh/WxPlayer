using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using NewPlayer.Services;
using Windows.Foundation;

namespace NewPlayer.Controls;

/// <summary>Centered, expanding timeline. One rounded clip covers both sides of the playhead.</summary>
internal sealed class ImmersiveRail : IDisposable
{
    private readonly Grid _surface;
    private readonly Slider _range;
    private readonly Action _begin, _commit, _cancel;
    private readonly SpriteVisual _track, _fill;
    private readonly CompositionRoundedRectangleGeometry _clip;
    private FrameworkElement? _glowCoordHost;
    private Action<bool, Rect, float, float, bool>? _glowCallback;
    private Func<bool>? _hdrActiveProvider;
    private uint? _pointer;
    private double _dragOffset;
    private double _ratio;
    private float _hoverX = -1f;
    private bool _inside, _expanded, _glowSent;

    public ImmersiveRail(Grid surface, Slider range, Action begin, Action commit, Action cancel)
    {
        _surface = surface;
        _range = range;
        _begin = begin;
        _commit = commit;
        _cancel = cancel;

        var compositor = ElementCompositionPreview.GetElementVisual(surface).Compositor;
        _clip = compositor.CreateRoundedRectangleGeometry();
        _track = compositor.CreateSpriteVisual();
        _track.Clip = compositor.CreateGeometricClip(_clip);
        _track.Brush = compositor.CreateColorBrush(ColorHelper.FromArgb(0x3F, 0xC0, 0xC0, 0xC0));
        _fill = compositor.CreateSpriteVisual();
        _fill.Brush = compositor.CreateColorBrush(Colors.White);
        _track.Children.InsertAtTop(_fill);
        ElementCompositionPreview.SetElementChildVisual(surface, _track);

        surface.SizeChanged += (_, _) => { Layout(false); UpdateGlow(); };
        surface.PointerEntered += (_, e) =>
        {
            _inside = true;
            _hoverX = (float)e.GetCurrentPoint(_surface).Position.X;
            Expand();
            UpdateGlow();
        };
        surface.PointerExited += (_, _) =>
        {
            _inside = false;
            _hoverX = -1f;
            Expand();
            UpdateGlow();
        };
        surface.PointerPressed += Press;
        surface.PointerMoved += Move;
        surface.PointerReleased += Release;
        surface.PointerCanceled += Cancel;
        surface.PointerCaptureLost += Cancel;
        surface.Unloaded += (_, _) => Reset();
        range.GotFocus += (_, _) => Expand();
        range.LostFocus += (_, _) => Expand();
        Layout(false);
    }

    public bool IsEnabled
    {
        set
        {
            if (_surface.IsHitTestVisible == value) return;
            _surface.IsHitTestVisible = value;
            if (!value) Reset();
        }
    }

    public void AttachHdrGlow(FrameworkElement coordHost, Func<bool> hdrActiveProvider, Action<bool, Rect, float, float, bool> callback)
    {
        _glowCoordHost = coordHost;
        _hdrActiveProvider = hdrActiveProvider;
        _glowCallback = callback;
    }

    public void RefreshGlow() => UpdateGlow();

    public void SetPosition(double ratio)
    {
        _ratio = Math.Clamp(ratio, 0, 1);
        var size = new Vector2((float)_ratio, 1);
        if (_fill.RelativeSizeAdjustment != size) _fill.RelativeSizeAdjustment = size;
        if (_inside || _pointer.HasValue) UpdateGlow();
    }

    private void Expand()
    {
        bool expanded = _inside || _pointer.HasValue || _range.FocusState == FocusState.Keyboard;
        if (expanded == _expanded) return;
        _expanded = expanded;
        Layout(Motion.Enabled);
    }

    private bool IsHdrGlowWanted()
    {
        var st = AppServices.Settings.Settings;
        return (_inside || _pointer.HasValue) && _hoverX >= 0 &&
               st.EnableHdrLyrics && st.EnableHdrSeekGlow &&
               _hdrActiveProvider?.Invoke() == true &&
               _glowCoordHost is not null && _surface.IsLoaded && _surface.ActualWidth > 4;
    }

    private void Layout(bool animate)
    {
        float height = _expanded ? 20 : 10;
        float inset = _expanded ? 0 : 5;
        var size = new Vector2(Math.Max(0, (float)_surface.ActualWidth - 2 * inset), height);
        var offset = new Vector3(inset, (30 - height) / 2, 0);
        var radius = new Vector2(height / 2);
        // When HDR glow is active, LyricHdrView renders the bar + full-brightness HDR beam unobstructed.
        bool hdrGlow = _expanded && IsHdrGlowWanted();
        float opacity = _expanded ? 1f : 0.5f;
        _track.Opacity = hdrGlow ? 0f : 1f;
        if (!animate)
        {
            _track.Size = _clip.Size = size;
            _track.Offset = offset;
            _clip.CornerRadius = radius;
            _fill.Opacity = opacity;
            return;
        }

        var compositor = _track.Compositor;
        var duration = TimeSpan.FromMilliseconds(180);
        var easing = compositor.CreateCubicBezierEasingFunction(new(0.2f, 0.8f), new(0.3f, 1));
        var resize = compositor.CreateVector2KeyFrameAnimation();
        resize.Duration = duration;
        resize.InsertKeyFrame(1, size, easing);
        _track.StartAnimation("Size", resize);
        _clip.StartAnimation("Size", resize);
        var round = compositor.CreateVector2KeyFrameAnimation();
        round.Duration = duration;
        round.InsertKeyFrame(1, radius, easing);
        _clip.StartAnimation("CornerRadius", round);
        var move = compositor.CreateVector3KeyFrameAnimation();
        move.Duration = duration;
        move.InsertKeyFrame(1, offset, easing);
        _track.StartAnimation("Offset", move);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = duration;
        fade.InsertKeyFrame(1, opacity, easing);
        _fill.StartAnimation("Opacity", fade);
    }

    private void UpdateGlow()
    {
        if (_glowCallback is null) return;
        if (!IsHdrGlowWanted())
        {
            if (_glowSent)
            {
                _glowSent = false;
                _glowCallback(false, default, 0f, 0f, false);
                _track.Opacity = 1f;
                _fill.Opacity = _expanded ? 1f : 0.5f;
            }
            return;
        }

        try
        {
            // Expanded bar is height=20 centered vertically inside the 30px rail (y=5..25).
            var topLeft = _surface.TransformToVisual(_glowCoordHost!).TransformPoint(new Point(0, 5));
            double width = _surface.ActualWidth;
            float clampedX = Math.Clamp(_hoverX, 0f, (float)width);
            bool onPlayed = clampedX <= (float)(_ratio * width) + 4f;
            var railRect = new Rect(topLeft.X, topLeft.Y, width, 20);
            _glowSent = true;
            _track.Opacity = 0f;
            _glowCallback(true, railRect, (float)topLeft.X + clampedX, (float)_ratio, onPlayed);
        }
        catch
        {
            if (_glowSent)
            {
                _glowSent = false;
                _track.Opacity = 1f;
                _glowCallback(false, default, 0f, 0f, false);
            }
        }
    }

    private double Ratio(PointerRoutedEventArgs e) =>
        e.GetCurrentPoint(_surface).Position.X / Math.Max(1, _surface.ActualWidth);

    private void Press(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer.HasValue || !_range.IsEnabled || !e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed ||
            !_surface.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        _hoverX = (float)e.GetCurrentPoint(_surface).Position.X;
        _dragOffset = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch
            ? _range.Value / _range.Maximum - Ratio(e) : 0;
        _begin();
        Expand();
        Move(sender, e);
        UpdateGlow();
    }

    private void Move(object sender, PointerRoutedEventArgs e)
    {
        _hoverX = (float)e.GetCurrentPoint(_surface).Position.X;
        if (_pointer == e.Pointer.PointerId)
        {
            _range.Value = Math.Clamp(Ratio(e) + _dragOffset, 0, 1) * _range.Maximum;
            e.Handled = true;
        }
        if (_inside || _pointer.HasValue) UpdateGlow();
    }

    private void Release(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        Move(sender, e);
        _pointer = null;
        _surface.ReleasePointerCapture(e.Pointer);
        _commit();
        Expand();
        UpdateGlow();
    }

    private void Cancel(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer == e.Pointer.PointerId) Reset();
    }

    private void Reset()
    {
        _inside = false;
        _hoverX = -1f;
        if (_pointer.HasValue)
        {
            _pointer = null;
            _surface.ReleasePointerCaptures();
            _cancel();
        }
        Expand();
        UpdateGlow();
    }

    public void Dispose()
    {
        if (_glowSent)
        {
            _glowSent = false;
            _track.Opacity = 1f;
            _glowCallback?.Invoke(false, default, 0f, 0f, false);
        }
        _glowCallback = null;
        _glowCoordHost = null;
    }
}
