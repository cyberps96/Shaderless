using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Shaderless.App.Controls;

/// <summary>
/// Precision hardware meter bar showing Recorded PSOs + Static Archive PSOs (or live compile progress)
/// with 1px architectural segment gaps and subtle quarter-scale ticks.
/// </summary>
public sealed class SegmentedCoverageBar : Control
{
    public static readonly StyledProperty<double> PrimaryFractionProperty =
        AvaloniaProperty.Register<SegmentedCoverageBar, double>(nameof(PrimaryFraction), 0.0);

    public static readonly StyledProperty<double> SecondaryFractionProperty =
        AvaloniaProperty.Register<SegmentedCoverageBar, double>(nameof(SecondaryFraction), 0.0);

    public static readonly StyledProperty<IBrush?> PrimaryBrushProperty =
        AvaloniaProperty.Register<SegmentedCoverageBar, IBrush?>(nameof(PrimaryBrush), ThemePalette.ActiveCyanFg);

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<SegmentedCoverageBar, IBrush?>(nameof(SecondaryBrush), ThemePalette.EmeraldFg);

    static SegmentedCoverageBar()
    {
        AffectsRender<SegmentedCoverageBar>(
            PrimaryFractionProperty,
            SecondaryFractionProperty,
            PrimaryBrushProperty,
            SecondaryBrushProperty);
    }

    public double PrimaryFraction
    {
        get => GetValue(PrimaryFractionProperty);
        set => SetValue(PrimaryFractionProperty, value);
    }

    public double SecondaryFraction
    {
        get => GetValue(SecondaryFractionProperty);
        set => SetValue(SecondaryFractionProperty, value);
    }

    public IBrush? PrimaryBrush
    {
        get => GetValue(PrimaryBrushProperty);
        set => SetValue(PrimaryBrushProperty, value);
    }

    public IBrush? SecondaryBrush
    {
        get => GetValue(SecondaryBrushProperty);
        set => SetValue(SecondaryBrushProperty, value);
    }

    private static readonly IBrush TrackBrush = Brush.Parse("#191C22");
    private static readonly IPen TickPen = new Pen(Brush.Parse("#262A33"), 1);

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 2 || h <= 1)
            return;

        // Track background
        context.FillRectangle(TrackBrush, new Rect(0, 0, w, h));

        // Subtle 25 / 50 / 75% instrument ticks on empty track
        for (int i = 1; i <= 3; i++)
        {
            double tx = Math.Floor(w * (i * 0.25)) + 0.5;
            context.DrawLine(TickPen, new Point(tx, 0), new Point(tx, h));
        }

        double p1 = Math.Clamp(PrimaryFraction, 0.0, 1.0);
        double p2 = Math.Clamp(SecondaryFraction, 0.0, 1.0 - p1);

        double w1 = Math.Round(w * p1);
        double w2 = Math.Round(w * p2);
        const double gap = 2.0;

        if (w1 > 0 && PrimaryBrush != null)
        {
            double drawW1 = (w2 > gap && w1 > gap) ? w1 - gap : w1;
            context.FillRectangle(PrimaryBrush, new Rect(0, 0, Math.Max(1, drawW1), h));
        }

        if (w2 > 0 && SecondaryBrush != null)
        {
            double x2 = w1;
            double drawW2 = Math.Max(0, Math.Min(w2, w - x2));
            if (drawW2 > 0)
            {
                context.FillRectangle(SecondaryBrush, new Rect(x2, 0, drawW2, h));
            }
        }
    }
}
