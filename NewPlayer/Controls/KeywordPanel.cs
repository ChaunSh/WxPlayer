using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace NewPlayer.Controls;

// A small wrapping panel for variable-width search terms.
public sealed class KeywordPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize) => LayoutTerms(availableSize, false);
    protected override Size ArrangeOverride(Size finalSize) => LayoutTerms(finalSize, true);

    private Size LayoutTerms(Size size, bool arrange)
    {
        double x = 0, y = 0, line = 0, width = 0;
        foreach (var item in Children)
        {
            if (!arrange) item.Measure(size);
            Size desired = item.DesiredSize;
            if (x > 0 && x + desired.Width > size.Width)
            {
                x = 0;
                y += line + 8;
                line = 0;
            }
            if (arrange) item.Arrange(new Rect(x, y, desired.Width, desired.Height));
            width = Math.Max(width, x + desired.Width);
            x += desired.Width + 8;
            line = Math.Max(line, desired.Height);
        }
        return arrange ? size : new Size(width, y + line);
    }
}
