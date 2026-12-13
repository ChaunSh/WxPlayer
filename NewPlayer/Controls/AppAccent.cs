using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;
using Windows.UI;

namespace NewPlayer.Controls;

internal static class AppAccent
{
    private static readonly Dictionary<(string Theme, string Key), Color> Originals = [];
    private static AccentRgb? _applied;

    public static Color ColorOf(AccentRgb value, byte alpha = 255) =>
        Color.FromArgb(alpha, value.R, value.G, value.B);

    public static void Apply(string? hex)
    {
        var selected = AccentRgb.Parse(hex);
        if (selected == _applied) return;
        var themes = Application.Current.Resources.ThemeDictionaries;
        foreach (var name in new[] { "Default", "Light", "Dark" })
        {
            if (!themes.TryGetValue(name, out var item) || item is not ResourceDictionary resources) continue;
            bool dark = name == "Dark";
            var raw = selected.GetValueOrDefault();
            var accent = raw.ForTheme(dark);

            // Mutate the shared brushes so even the current page and cached frame update in place.
            void Set(string key, AccentRgb rgb, byte alpha = 255)
            {
                if (!resources.TryGetValue(key, out var value)) return;
                var brush = value as SolidColorBrush;
                if (brush is null && value is not Color) return;
                Originals.TryAdd((name, key), brush?.Color ?? (Color)value);
                var color = selected.HasValue ? ColorOf(rgb, alpha) : Originals[(name, key)];
                if (brush is not null) brush.Color = color;
                else resources[key] = color;
            }

            Set("SystemAccentColor", raw);
            for (int i = 1; i <= 3; i++)
            {
                Set($"SystemAccentColorLight{i}", raw.Blend(true, i * 0.14));
                Set($"SystemAccentColorDark{i}", raw.Blend(false, i * 0.14));
            }
            Set("AccentFillColorDefaultBrush", accent);
            Set("AccentFillColorSecondaryBrush", accent.Blend(dark, 0.09));
            Set("AccentFillColorTertiaryBrush", accent.Blend(dark, 0.17));
            Set("AccentTextFillColorPrimaryBrush", accent);
            Set("AccentTextFillColorSecondaryBrush", accent.Blend(dark, 0.14));
            Set("BrandAccentBrush", accent);
            Set("BrandAccentSoftBrush", raw, dark ? (byte)36 : (byte)26);
            Set("BrandAccentHoverBrush", raw, 55);
            Set("BrandAccentPressedBrush", raw, 80);
            Set("PlaybackProgressBrush", accent.Blend(true, 0.14));
        }
        _applied = selected;
    }
}
