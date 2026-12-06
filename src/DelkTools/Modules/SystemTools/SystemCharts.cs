using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DelkTools.Modules.SystemTools;

public sealed class UsageRing : FrameworkElement
{
    private double? percent;
    public string Title { get; set; } = "";
    public string BrushKey { get; set; } = "AccentBrush";

    internal void Update(double? value)
    {
        percent = value;
        ToolTip = Title + " · " + SystemDisplay.Percent(value);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth < 30 || ActualHeight < 30)
            return;
        var center = new Point(ActualWidth / 2, (ActualHeight - 13) / 2);
        var radius = Math.Min(29, Math.Min((ActualWidth - 8) / 2, (ActualHeight - 17) / 2));
        context.DrawEllipse(null, new Pen(ChartDrawing.Brush(this, "GridBrush"), 4), center, radius, radius);
        var color = ChartDrawing.Brush(this, BrushKey);
        if (percent is > 0 and < 100)
        {
            var angle = percent.Value / 100 * 2 * Math.PI;
            var arc = new StreamGeometry();
            using (var points = arc.Open())
            {
                points.BeginFigure(new Point(center.X, center.Y - radius), false, false);
                points.ArcTo(new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)),
                    new Size(radius, radius), 0, percent.Value > 50, SweepDirection.Clockwise, true, false);
            }
            context.DrawGeometry(null, new Pen(color, 4), arc);
        }
        else if (percent >= 100)
            context.DrawEllipse(null, new Pen(color, 4), center, radius, radius);
        var value = ChartDrawing.Label(this, percent is { } actual ? $"{actual:F0}%" : "—", 14, color);
        context.DrawText(value, new Point(center.X - value.Width / 2, center.Y - value.Height / 2));
        var label = ChartDrawing.Label(this, Title, 11, ChartDrawing.Brush(this, "MutedBrush"));
        context.DrawText(label, new Point(center.X - label.Width / 2, ActualHeight - label.Height));
    }
}

public sealed class SystemChart : FrameworkElement
{
    private ChartSample[] samples = [];
    private DateTimeOffset last = DateTimeOffset.Now;
    private TimeSpan duration = TimeSpan.FromMinutes(1);
    private TimeSpan maxGap = TimeSpan.FromSeconds(12);
    private bool percentage = true;
    private string firstLegend = "CPU";
    private string secondLegend = "内存";
    private Point? hover;

    internal void Update(ChartSample[] points, TimeSpan visibleDuration, TimeSpan gap, bool usePercentage, string first, string second)
    {
        samples = points;
        duration = visibleDuration;
        maxGap = gap;
        percentage = usePercentage;
        firstLegend = first;
        secondLegend = second;
        last = points.Length > 0 ? points[^1].At : DateTimeOffset.Now;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        hover = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        hover = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth < 100 || ActualHeight < 65)
            return;
        var plot = new Rect(89, 8, ActualWidth - 98, ActualHeight - 29);
        var start = last - duration;
        var shown = samples.Where(point => point.At >= start && point.At <= last).ToArray();
        var scale = percentage ? 100d : ChartMaximum(shown);
        var grid = new Pen(ChartDrawing.Brush(this, "GridBrush"), 1);
        var muted = ChartDrawing.Brush(this, "MutedBrush");
        var amber = ChartDrawing.Brush(this, "AccentBrush");
        var cyan = ChartDrawing.Brush(this, "CyanBrush");
        context.DrawRectangle(ChartDrawing.Brush(this, "BackgroundBrush"), grid, plot);
        for (var tick = 0; tick <= 4; tick++)
        {
            var y = plot.Top + plot.Height * tick / 4;
            var value = scale * (1 - tick / 4.0);
            var label = ChartDrawing.Label(this, percentage ? $"{value:F0}%" : SystemDisplay.Rate(value, 0), 10, muted);
            context.DrawText(label, new Point(plot.Left - label.Width - 6, y - label.Height / 2));
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
        }
        for (var tick = 0; tick <= 4; tick++)
        {
            var x = plot.Left + plot.Width * tick / 4;
            var label = ChartDrawing.Label(this, start.AddSeconds(duration.TotalSeconds * tick / 4).ToString("HH:mm:ss"), 10, muted);
            context.DrawText(label, new Point(Math.Clamp(x - label.Width / 2, 0, ActualWidth - label.Width), plot.Bottom + 4));
            context.DrawLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
        }
        double X(DateTimeOffset at) => plot.Left + plot.Width * (at - start).TotalSeconds / duration.TotalSeconds;
        double Y(double value) => plot.Bottom - plot.Height * Math.Clamp(value / scale, 0, 1);
        context.PushClip(new RectangleGeometry(plot));
        DrawCurve(context, plot, shown, sample => sample.First, X, Y, amber);
        DrawCurve(context, plot, shown, sample => sample.Second, X, Y, cyan);
        context.Pop();

        if (shown.All(point => point.First is null && point.Second is null))
        {
            var label = ChartDrawing.Label(this, "等待有效采样", 12, muted);
            context.DrawText(label, new Point(plot.Left + (plot.Width - label.Width) / 2, plot.Top + (plot.Height - label.Height) / 2));
            return;
        }
        if (hover is not { } cursor || !plot.Contains(cursor))
            return;
        var nearest = shown.Where(point => point.First.HasValue || point.Second.HasValue).MinBy(point => Math.Abs(X(point.At) - cursor.X));
        var position = X(nearest.At);
        context.DrawLine(new Pen(muted, 1), new Point(position, plot.Top), new Point(position, plot.Bottom));
        if (nearest.First is { } first)
            context.DrawEllipse(amber, null, new Point(position, Y(first)), 3, 3);
        if (nearest.Second is { } second)
            context.DrawEllipse(cyan, null, new Point(position, Y(second)), 3, 3);
        var detail = $"{nearest.At:HH:mm:ss}\n{firstLegend}  {Reading(nearest.First)}\n{secondLegend}  {Reading(nearest.Second)}";
        var tooltip = ChartDrawing.Label(this, detail, 11, ChartDrawing.Brush(this, "TextBrush"));
        var boxX = Math.Clamp(position + 8, 2, Math.Max(2, ActualWidth - tooltip.Width - 16));
        var box = new Rect(boxX, plot.Top + 5, tooltip.Width + 12, tooltip.Height + 9);
        context.DrawRoundedRectangle(ChartDrawing.Brush(this, "RaisedBrush"), grid, box, 3, 3);
        context.DrawText(tooltip, new Point(box.X + 6, box.Y + 4));
    }

    private string Reading(double? value) => percentage ? SystemDisplay.Percent(value) : SystemDisplay.Rate(value);

    private void DrawCurve(DrawingContext context, Rect plot, ChartSample[] source, Func<ChartSample, double?> valueOf,
        Func<DateTimeOffset, double> x, Func<double, double> y, Brush color)
    {
        var segment = new List<Point>();
        var previous = DateTimeOffset.MinValue;
        foreach (var sample in source)
        {
            if (sample.At - previous > maxGap || valueOf(sample) is null)
            {
                DrawSegment(context, plot.Bottom, segment, color);
                segment.Clear();
            }
            if (valueOf(sample) is { } value)
                segment.Add(new Point(x(sample.At), y(value)));
            previous = sample.At;
        }
        DrawSegment(context, plot.Bottom, segment, color);
    }

    private static void DrawSegment(DrawingContext context, double bottom, List<Point> points, Brush color)
    {
        if (points.Count == 0)
            return;
        if (points.Count == 1)
        {
            context.DrawEllipse(color, null, points[0], 2, 2);
            return;
        }
        var shape = new StreamGeometry();
        using (var figure = shape.Open())
        {
            figure.BeginFigure(new Point(points[0].X, bottom), true, true);
            figure.PolyLineTo(points, false, false);
            figure.LineTo(new Point(points[^1].X, bottom), false, false);
            figure.BeginFigure(points[0], false, false);
            figure.PolyLineTo(points.Skip(1).ToArray(), true, false);
        }
        var fill = color.CloneCurrentValue();
        fill.Opacity = .15;
        context.DrawGeometry(fill, new Pen(color, 1.45), shape);
    }

    private static double ChartMaximum(ChartSample[] shown)
    {
        var maximum = shown.Select(point => Math.Max(point.First ?? 0, point.Second ?? 0)).DefaultIfEmpty(0).Max();
        var nominal = Math.Max(1024, maximum);
        var power = Math.Pow(2, Math.Ceiling(Math.Log2(nominal)));
        return power;
    }
}

internal static class ChartDrawing
{
    internal static Brush Brush(FrameworkElement element, string key) => element.TryFindResource(key) as Brush ?? Brushes.Transparent;

    internal static FormattedText Label(FrameworkElement element, string value, double size, Brush brush)
    {
        var face = element.TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas");
        var typeface = new Typeface(face, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        return new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface,
            size, brush, VisualTreeHelper.GetDpi(element).PixelsPerDip);
    }
}

internal static class SystemDisplay
{
    internal static string Percent(double? value) => value.HasValue ? $"{value:F1}%" : "不可用";
    internal static string Temperature(double? value) => value.HasValue ? $"{value:F0} °C" : "不可用";
    internal static string Rate(double? value, int digits = 1) => value is { } rate ? Size(rate, digits) + "/s" : "不可用";

    internal static string Size(double value, int digits = 1)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var unit = 0;
        while (value >= 1024 && unit + 1 < units.Length)
        {
            value /= 1024;
            unit++;
        }
        return $"{value.ToString(unit == 0 ? "F0" : $"F{digits}")} {units[unit]}";
    }
}

internal readonly record struct ChartSample(DateTimeOffset At, double? First, double? Second);
