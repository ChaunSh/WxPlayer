using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using Windows.UI;

namespace NewPlayer.Controls;

// Only the main text contributes to the halo. Its soft edges need no more than one
// texel per DIP, even on a high-DPI display. The sharp text keeps its native scale.
internal readonly record struct LyricGlow(float Width, float Height, float Pad, float Font)
{
    public const float Unplayed = 0.30f;
    public const double FadeIn = 0.28, FadeOut = 0.22;
    // Taper both ends of the gradient so it meets the constant areas smoothly.
    internal static readonly CanvasGradientStop[] FadeStops =
    [
        new(0, Color.FromArgb(255, 255, 255, 255)),
        new(0.20f, Color.FromArgb(234, 255, 255, 255)),
        new(0.40f, Color.FromArgb(172, 255, 255, 255)),
        new(0.60f, Color.FromArgb(83, 255, 255, 255)),
        new(0.80f, Color.FromArgb(21, 255, 255, 255)),
        new(1, Color.FromArgb(0, 255, 255, 255))
    ];

    public static LyricGlow Measure(float width, float height, float font)
    {
        // Leave more than three standard deviations for the wider blur.
        float pad = MathF.Ceiling(font * 0.80f) + 1;
        return new(MathF.Ceiling(width) + 2 * pad, MathF.Ceiling(height) + 2 * pad, pad, font);
    }

    public float Feather => Font * 0.52f;
    public float TextureHeight(List<LyricSweep>? bands) => Height + 2 * Pad * Math.Max(0, (bands?.Count ?? 0) - 1);
    public bool CanDraw(List<LyricSweep>? bands) => Width > 2 * Pad && Height > 2 * Pad &&
        Width * TextureHeight(bands) <= 1024 * 1024;

    // Each baseline owns a padded tile in one texture. The tiles overlap in
    // display space so the soft edges can extend across the line breaks.
    public (Rect Source, Rect Destination) Tile(List<LyricSweep>? bands, int i)
    {
        float top = i == 0 ? 0 : MathF.Round(bands![i].Top);
        float bottom = bands is not null && i + 1 < bands.Count
            ? MathF.Round(bands[i + 1].Top) : Height - 2 * Pad;
        float height = bottom - top + 2 * Pad;
        return (new Rect(0, top + i * 2 * Pad, Width, height), new Rect(-Pad, top - Pad, Width, height));
    }

    public void Draw(CanvasDrawingSession target, CanvasCommandList glyphs, List<LyricSweep>? bands, bool hdr)
    {
        target.Clear(default(Windows.UI.Color));
        if (hdr) target.EffectBufferPrecision = CanvasBufferPrecision.Precision16Float;
        // Separate the sharp glyphs *before* either blur. Cutting a blurred
        // paragraph at its baselines produced a visible horizontal seam.
        using var spaced = bands is { Count: > 1 } ? new CanvasCommandList(target.Device) : null;
        if (spaced is not null)
        {
            using var ds = spaced.CreateDrawingSession();
            for (int i = 0; i < bands!.Count; i++)
            {
                var (tile, dest) = Tile(bands, i);
                double h = tile.Height - 2 * Pad;
                if (h <= 0) continue;
                ds.DrawImage(glyphs, new Rect(0, tile.Y + Pad, Width, h),
                    new Rect(0, dest.Y + 2 * Pad, Width, h));
            }
        }
        var bounds = new Rect(0, 0, Width, TextureHeight(bands));
        using var halo = new GaussianBlurEffect
        {
            Source = spaced ?? glyphs, BlurAmount = Font * 0.245f, Optimization = EffectOptimization.Balanced
        };
        using var core = new GaussianBlurEffect
        {
            Source = spaced ?? glyphs, BlurAmount = Font * 0.085f, Optimization = EffectOptimization.Balanced
        };
        target.DrawImage(halo, bounds, bounds, 0.62f);
        target.DrawImage(core, bounds, bounds, 0.48f);
    }

    // Centre the fade near the sung glyph. Move it into the transparent
    // margins at either end so the first and last letters get a full halo.
    public float EdgeSpan(float end) => Math.Min(Font * 0.65f, end * 0.5f);

    public float SweepCenter(float x, float end)
    {
        if (x <= 0 || end <= 0) return -Feather;
        float edge = EdgeSpan(end);
        float lead = Font * 0.12f;
        float startPad = (Pad + Feather + lead) * Math.Min(1, x / edge);
        float endPad = (Pad + Feather - lead) * Math.Clamp(1 - (end - x) / edge, 0, 1);
        return Math.Min(Width + Feather, x - Feather + startPad + endPad);
    }
}
