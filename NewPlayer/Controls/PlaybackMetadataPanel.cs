using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace NewPlayer.Controls;

/// <summary>Keep time next to the album. Short names give their unused space to the other link.</summary>
public sealed class PlaybackMetadataPanel : Panel
{
    private const double Gap = 5;
    private readonly double[] _widths = new double[4];

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count != 4) return default;
        double width = availableSize.Width;
        double Measure(int index, double limit)
        {
            var child = Children[index];
            limit = Math.Max(0, limit);
            child.Measure(new Size(limit, availableSize.Height));
            return Math.Min(limit, child.DesiredSize.Width);
        }

        double time = Measure(3, double.PositiveInfinity);
        _widths[3] = width >= time + 68 ? time : 0;
        double remaining = width - (_widths[3] > 0 ? _widths[3] + Gap * 2 : 0);
        double separator = Measure(1, remaining);
        double artist = Measure(0, remaining);
        double album = Measure(2, remaining);
        bool both = artist > 0 && album > 0 && remaining > separator + 2 * Gap + 32;
        _widths[1] = both ? separator : 0;
        if (both)
        {
            double space = remaining - separator - 2 * Gap;
            if (artist + album > space)
            {
                artist = Measure(0, Math.Max(space / 2, space - album));
                album = Measure(2, space - artist);
            }
        }
        else if (artist > 0) album = 0;

        _widths[0] = artist;
        _widths[2] = album;
        double used = artist + album + (both ? separator + Gap * 2 : 0)
            + (_widths[3] > 0 ? time + Gap * 2 : 0);
        return new Size(Math.Min(width, used), Math.Max(Children[0].DesiredSize.Height, Children[3].DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 4) return finalSize;
        double x = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            double width = _widths[i];
            if (width > 0 && x > 0) x += i == 3 ? Gap * 2 : Gap;
            Children[i].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }
        return finalSize;
    }
}
