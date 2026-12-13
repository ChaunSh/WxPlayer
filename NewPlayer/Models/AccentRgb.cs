using System.Globalization;

namespace NewPlayer.Models;

internal readonly record struct AccentRgb(byte R, byte G, byte B)
{
    public static AccentRgb? Parse(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#' ||
            !int.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb))
            return null;
        return new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    public string Hex => $"#{R:X2}{G:X2}{B:X2}";

    public AccentRgb Blend(bool white, double amount)
    {
        byte Mix(byte value) => (byte)Math.Round(value + ((white ? 255 : 0) - value) * amount);
        return new(Mix(R), Mix(G), Mix(B));
    }

    private static double Linear(byte channel)
    {
        double c = channel / 255d;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    public double Luminance => 0.2126 * Linear(R) + 0.7152 * Linear(G) + 0.0722 * Linear(B);

    // Constrain very light/dark custom colors without changing the user's stored RGB.
    public AccentRgb ForTheme(bool dark)
    {
        var result = this;
        for (int step = 1; step <= 20; step++)
        {
            if (dark ? result.Luminance >= 0.32 : result.Luminance <= 0.17) break;
            result = Blend(dark, step / 20d);
        }
        return result;
    }
}
