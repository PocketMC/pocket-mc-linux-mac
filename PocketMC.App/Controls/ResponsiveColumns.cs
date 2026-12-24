using Avalonia;
using Avalonia.Controls;

namespace PocketMC.App.Controls;

/// <summary>Two equal columns when each field fits; single-column reading order otherwise.</summary>
public sealed class ResponsiveColumns : Panel
{
    public static readonly StyledProperty<double> MinimumColumnWidthProperty =
        AvaloniaProperty.Register<ResponsiveColumns, double>(nameof(MinimumColumnWidth), 260);
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<ResponsiveColumns, double>(nameof(Spacing), 12);

    static ResponsiveColumns() =>
        AffectsMeasure<ResponsiveColumns>(MinimumColumnWidthProperty, SpacingProperty);

    public double MinimumColumnWidth
    {
        get => GetValue(MinimumColumnWidthProperty);
        set => SetValue(MinimumColumnWidthProperty, value);
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, true);
        return finalSize;
    }

    private Size Layout(double width, bool arrange)
    {
        var gap = Math.Max(0, Spacing);
        int columns = double.IsFinite(width) && width >= MinimumColumnWidth * 2 + gap ? 2 : 1;
        double cell = columns == 2 ? (width - gap) / 2 : width;
        int index = 0;
        double y = 0, row = 0, desiredWidth = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            if (index > 0 && index % columns == 0)
            {
                y += row + gap;
                row = 0;
            }
            if (!arrange) child.Measure(new Size(cell, double.PositiveInfinity));
            var size = child.DesiredSize;
            double x = index % columns == 0 ? 0 : cell + gap;
            if (arrange) child.Arrange(new Rect(x, y, cell, size.Height));
            desiredWidth = Math.Max(desiredWidth, x + size.Width);
            row = Math.Max(row, size.Height);
            index++;
        }
        return new Size(double.IsFinite(width) ? width : desiredWidth, y + row);
    }
}
