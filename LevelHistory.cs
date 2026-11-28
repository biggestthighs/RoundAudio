using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace RoundAudio;

public sealed class LevelHistory : FrameworkElement
{
    // One sample per 50 ms UI refresh, spanning six seconds.
    private readonly double[] levels = new double[120];
    private int next;
    private int filled;
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(65, 66, 68)), 1);
    private static readonly Pen TracePen = new(new SolidColorBrush(Color.FromRgb(255, 146, 102)), 1.7);
    private static readonly Brush Fill = new LinearGradientBrush(
        Color.FromArgb(100, 255, 124, 73), Color.FromArgb(4, 255, 124, 73), 90);
    private static readonly Brush Label = new SolidColorBrush(Color.FromRgb(188, 183, 177));

    public void Push(double decibels)
    {
        levels[next] = Math.Clamp(decibels, -60, 0);
        next = (next + 1) % levels.Length;
        filled = Math.Min(levels.Length, filled + 1);
        InvalidateVisual();
    }

    public void Clear()
    {
        filled = 0;
        next = 0;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth - 31, height = ActualHeight - 10;
        if (width < 1 || height < 1) return;
        for (int i = 0; i <= 3; i++)
        {
            double y = 5 + i * height / 3;
            dc.DrawLine(GridPen, new Point(0, y), new Point(width, y));
            var text = new FormattedText((-20 * i).ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Consolas"),
                10, Label, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(text, new Point(width + 6, Math.Clamp(y - 6, 0, ActualHeight - 13)));
        }
        for (int i = 0; i <= 6; i++)
        {
            double x = i * width / 6;
            dc.DrawLine(GridPen, new Point(x, 5), new Point(x, height + 5));
        }
        if (filled < 2) return;
        var trace = new StreamGeometry();
        var area = new StreamGeometry();
        using (var stroke = trace.Open())
        using (var shade = area.Open())
        {
            for (int i = 0; i < filled; i++)
            {
                var value = levels[(next - filled + i + levels.Length) % levels.Length];
                double x = (levels.Length - filled + i) * width / (levels.Length - 1);
                var point = new Point(x, 5 - value * height / 60);
                if (i == 0)
                {
                    stroke.BeginFigure(point, false, false);
                    shade.BeginFigure(new Point(x, height + 5), true, true);
                }
                else stroke.LineTo(point, true, false);
                shade.LineTo(point, true, false);
            }
            shade.LineTo(new Point(width, height + 5), true, false);
        }
        dc.DrawGeometry(Fill, null, area);
        dc.DrawGeometry(null, TracePen, trace);
    }
}
