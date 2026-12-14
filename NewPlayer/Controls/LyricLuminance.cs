using System.Numerics;

namespace NewPlayer.Controls;

// Windows scRGB uses 1.0 for a reference white of 80 nits. Zero denotes the SDR path.
internal readonly record struct LyricLuminance(float PaperWhite, float Highlight, float MaxHighlight = 0f)
{
    public bool IsHdr => Highlight > PaperWhite;
    public Vector4? HighlightColor => IsHdr ? new Vector4(Highlight, Highlight, Highlight, 1f) : null;

    public static LyricLuminance Resolve(bool hdrActive, int requested, double white, double peak)
    {
        if (!hdrActive || !double.IsFinite(white) || white <= 0 || white > 10000) return default;
        double maxPeak = double.IsFinite(peak) && peak > 0 ? Math.Min(2000, peak) : 2000;
        double target = Math.Min(Math.Clamp(requested, 100, 2000), maxPeak);
        if (target <= white) return default;
        return new((float)(white / 80), (float)(target / 80), (float)(maxPeak / 80));
    }

    public float ResolveTarget(int requestedNits)
    {
        if (PaperWhite <= 0) return 0;
        float cap = MaxHighlight > 0 ? MaxHighlight : MathF.Max(Highlight, 25f);
        float target = MathF.Min(Math.Clamp(requestedNits, 100, 2000) / 80f, cap);
        return MathF.Max(PaperWhite, target);
    }

    public static Vector4 LinearColor(byte r, byte g, byte b, byte alpha, float white)
    {
        static float Linear(byte c)
        {
            float s = c / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return new(Linear(r) * white, Linear(g) * white, Linear(b) * white, alpha / 255f);
    }
}
