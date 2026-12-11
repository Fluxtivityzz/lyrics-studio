using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace LyricsStudio;

internal sealed class FlowPanel : Panel
{
    private const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, arrange: false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        double x = 0, y = 0, lineHeight = 0, usedWidth = 0;
        var line = arrange ? new List<(UIElement Element, double X, Size Size)>() : null;
        void ArrangeLine()
        {
            if (line is null) return;
            foreach (var item in line)
                item.Element.Arrange(new Rect(item.X, y + (lineHeight - item.Size.Height) / 2,
                    item.Size.Width, item.Size.Height));
            line.Clear();
        }

        foreach (var child in Children)
        {
            if (!arrange) child.Measure(new Size(width, double.PositiveInfinity));
            if (child.Visibility == Visibility.Collapsed || child.DesiredSize.Width == 0) continue;
            double childWidth = Math.Min(width, child.DesiredSize.Width);
            double childHeight = child.DesiredSize.Height;
            if (x > 0 && x + Gap + childWidth > width)
            {
                ArrangeLine();
                x = 0;
                y += lineHeight + Gap;
                lineHeight = 0;
            }
            if (x > 0) x += Gap;
            line?.Add((child, x, new Size(childWidth, childHeight)));
            x += childWidth;
            lineHeight = Math.Max(lineHeight, childHeight);
            usedWidth = Math.Max(usedWidth, x);
        }
        ArrangeLine();
        return new Size(usedWidth, y + lineHeight);
    }
}
