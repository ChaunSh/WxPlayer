using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace NewPlayer.Controls;

internal static class Motion
{
    private static readonly UISettings Preferences = new();
    public static bool Enabled => Preferences.AnimationsEnabled;

    public static void FadeIn(UIElement element, int duration = 220, float rise = 0)
    {
        if (!Enabled) return;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1), new(0.30f, 1));
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0);
        fade.InsertKeyFrame(1, 1, ease);
        fade.Duration = TimeSpan.FromMilliseconds(duration);
        visual.StartAnimation("Opacity", fade);
        if (rise == 0) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var move = compositor.CreateVector3KeyFrameAnimation();
        move.InsertKeyFrame(0, new Vector3(0, rise, 0));
        move.InsertKeyFrame(1, Vector3.Zero, ease);
        move.Duration = fade.Duration;
        visual.StartAnimation("Translation", move);
    }

    public static void SlideFrom(UIElement element, Vector2 offset, int duration)
    {
        if (!Enabled) return;
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.InsertKeyFrame(0, new Vector3(offset, 0));
        slide.InsertKeyFrame(1, Vector3.Zero, compositor.CreateCubicBezierEasingFunction(new(0.18f, 0.85f), new(0.25f, 1)));
        slide.Duration = TimeSpan.FromMilliseconds(duration);
        visual.StartAnimation("Translation", slide);
    }

    public static void Scale(FrameworkElement element, float target, int duration, float? from = null)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        var end = new Vector3(target, target, 1);
        if (!Enabled)
        {
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
        if (from.HasValue) animation.InsertKeyFrame(0, new Vector3(from.Value, from.Value, 1));
        animation.InsertKeyFrame(1, end, visual.Compositor.CreateCubicBezierEasingFunction(new(0.18f, 0.85f), new(0.25f, 1)));
        animation.Duration = TimeSpan.FromMilliseconds(duration);
        visual.StartAnimation("Scale", animation);
    }
}
