using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;

namespace NewPlayer.Controls;

/// <summary>Centered, expanding timeline. One rounded clip covers both sides of the playhead.</summary>
internal sealed class ImmersiveRail
{
    private readonly Grid _surface;
    private readonly Slider _range;
    private readonly Action _begin, _commit, _cancel;
    private readonly SpriteVisual _track, _fill;
    private readonly CompositionRoundedRectangleGeometry _clip;
    private uint? _pointer;
    private double _dragOffset;
    private bool _inside, _expanded;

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

        surface.SizeChanged += (_, _) => Layout(false);
        surface.PointerEntered += (_, _) => { _inside = true; Expand(); };
        surface.PointerExited += (_, _) => { _inside = false; Expand(); };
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

    public void SetPosition(double ratio)
    {
        var size = new Vector2((float)Math.Clamp(ratio, 0, 1), 1);
        if (_fill.RelativeSizeAdjustment != size) _fill.RelativeSizeAdjustment = size;
    }

    private void Expand()
    {
        bool expanded = _inside || _pointer.HasValue || _range.FocusState == FocusState.Keyboard;
        if (expanded == _expanded) return;
        _expanded = expanded;
        Layout(Motion.Enabled);
    }

    private void Layout(bool animate)
    {
        float height = _expanded ? 20 : 10;
        float inset = _expanded ? 0 : 5;
        var size = new Vector2(Math.Max(0, (float)_surface.ActualWidth - 2 * inset), height);
        var offset = new Vector3(inset, (30 - height) / 2, 0);
        var radius = new Vector2(height / 2);
        float opacity = _expanded ? 1 : 0.5f;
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

    private double Ratio(PointerRoutedEventArgs e) =>
        e.GetCurrentPoint(_surface).Position.X / Math.Max(1, _surface.ActualWidth);

    private void Press(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer.HasValue || !_range.IsEnabled || !e.GetCurrentPoint(_surface).Properties.IsLeftButtonPressed ||
            !_surface.CapturePointer(e.Pointer)) return;
        _pointer = e.Pointer.PointerId;
        _dragOffset = e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch
            ? _range.Value / _range.Maximum - Ratio(e) : 0;
        _begin();
        Expand();
        Move(sender, e);
    }

    private void Move(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        _range.Value = Math.Clamp(Ratio(e) + _dragOffset, 0, 1) * _range.Maximum;
        e.Handled = true;
    }

    private void Release(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId) return;
        Move(sender, e);
        _pointer = null;
        _surface.ReleasePointerCapture(e.Pointer);
        _commit();
        Expand();
    }

    private void Cancel(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer == e.Pointer.PointerId) Reset();
    }

    private void Reset()
    {
        _inside = false;
        if (_pointer.HasValue)
        {
            _pointer = null;
            _surface.ReleasePointerCaptures();
            _cancel();
        }
        Expand();
    }
}
