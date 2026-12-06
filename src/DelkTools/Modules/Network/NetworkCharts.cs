using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DelkTools.Modules.Network;

public sealed class TrafficChart : FrameworkElement
{
    private RateSample[] _samples = [];
    private RateSample[] _visible = [];
    private string _unit = "B";
    private int _seconds = 30;
    private RateSample? _hover;
    private Rect _plot;
    private DateTime _chartStart;
    private readonly Typeface _typeface = new(new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    internal void SetData(RateSample[] samples, int seconds, string unit)
    {
        _samples = samples;
        _seconds = seconds;
        _unit = unit;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 140 || h < 65) return;
        _plot = new Rect(67, 10, w - 80, h - 35);
        dc.DrawRectangle(Brush("PanelBrush"), null, new Rect(0, 0, w, h));
        var last = _samples.LastOrDefault();
        var end = last.Time == default ? DateTime.Now : last.Time;
        _chartStart = end.AddSeconds(-_seconds);
        _visible = _samples.Where(sample => sample.Time >= _chartStart).ToArray();
        var maximum = _visible.Select(s => Math.Max(Inbound(s), Outbound(s))).DefaultIfEmpty().Max();
        var scale = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(2, maximum))));
        var ceiling = Math.Ceiling(maximum / scale * 1.08) * scale;
        ceiling = Math.Max(_unit == "包" ? 2 : 128, ceiling);
        var grid = new Pen(Brush("GridBrush"), 1);
        var center = _plot.Top + _plot.Height / 2;
        for (var i = 0; i <= 4; i++)
        {
            var y = _plot.Top + _plot.Height / 4 * i;
            dc.DrawLine(i == 2 ? new Pen(Brush("MutedBrush"), .7) : grid, new Point(_plot.Left, y), new Point(_plot.Right, y));
            var label = Format(NetworkFormat.Quantity(Math.Abs(i - 2) * ceiling / 2, _unit), 10, "MutedBrush");
            dc.DrawText(label, new Point(_plot.Left - 8 - label.Width, y - label.Height / 2));
        }
        for (var i = 0; i <= 6; i++)
        {
            var x = _plot.Left + _plot.Width / 6 * i;
            dc.DrawLine(grid, new Point(x, _plot.Top), new Point(x, _plot.Bottom));
            var tick = Format(_chartStart.AddSeconds(_seconds * i / 6d).ToString("HH:mm:ss"), 10, "MutedBrush");
            dc.DrawText(tick, new Point(Math.Min(w - tick.Width, x - tick.Width / 2), _plot.Bottom + 8));
        }
        dc.PushClip(new RectangleGeometry(_plot));
        foreach (var segment in _visible.GroupBy(x => x.Segment))
        {
            DrawSeries(dc, segment, Inbound, center, +1, ceiling, "AccentBrush");
            DrawSeries(dc, segment, Outbound, center, -1, ceiling, "CyanBrush");
        }
        if (_hover is { } hovering && hovering.Time >= _chartStart)
        {
            var x = X(hovering);
            dc.DrawLine(new Pen(Brush("MutedBrush"), 1), new Point(x, _plot.Top), new Point(x, _plot.Bottom));
            dc.DrawEllipse(Brush("AccentBrush"), null, new Point(x, center - Inbound(hovering) / ceiling * _plot.Height / 2), 3.5, 3.5);
            dc.DrawEllipse(Brush("CyanBrush"), null, new Point(x, center + Outbound(hovering) / ceiling * _plot.Height / 2), 3.5, 3.5);
        }
        dc.Pop();
        if (_visible.Length == 0)
        {
            var noSamples = Format("等待网卡采样", 13, "MutedBrush");
            dc.DrawText(noSamples, new Point(_plot.Left + (_plot.Width - noSamples.Width) / 2, center - 25));
        }
    }

    private void DrawSeries(DrawingContext dc, IEnumerable<RateSample> samples, Func<RateSample, double> select, double center, int sign, double max, string key)
    {
        var points = samples.Select(sample => new Point(X(sample), center - sign * select(sample) / max * _plot.Height / 2)).ToArray();
        if (points.Length < 2) return;
        var line = new StreamGeometry();
        var area = new StreamGeometry();
        using (var path = line.Open())
        {
            path.BeginFigure(points[0], false, false);
            path.PolyLineTo(points[1..], true, false);
        }
        using (var path = area.Open())
        {
            path.BeginFigure(new Point(points[0].X, center), true, true);
            path.PolyLineTo(points, false, false);
            path.LineTo(new Point(points[^1].X, center), false, false);
        }
        var color = Brush(key);
        var fill = color.Clone();
        fill.Opacity = .27;
        dc.DrawGeometry(fill, null, area);
        dc.DrawGeometry(null, new Pen(color, 1.55), line);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_visible.Length == 0 || !_plot.Contains(e.GetPosition(this))) return;
        var timestamp = _chartStart.AddSeconds((e.GetPosition(this).X - _plot.Left) / _plot.Width * _seconds);
        _hover = _visible.MinBy(sample => Math.Abs((sample.Time - timestamp).Ticks));
        var value = _hover.Value;
        ToolTip = $"{value.Time:HH:mm:ss}\n接收  {NetworkFormat.Quantity(Inbound(value), _unit)}/s\n发送  {NetworkFormat.Quantity(Outbound(value), _unit)}/s";
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e) { _hover = null; InvalidateVisual(); }
    private double X(RateSample sample) => _plot.Left + (sample.Time - _chartStart).TotalSeconds / _seconds * _plot.Width;
    private double Inbound(RateSample sample) => _unit == "包" ? sample.ReceivedPackets : _unit == "bit" ? sample.Received * 8 : sample.Received;
    private double Outbound(RateSample sample) => _unit == "包" ? sample.SentPackets : _unit == "bit" ? sample.Sent * 8 : sample.Sent;
    private Brush Brush(string key) => (Brush)FindResource(key);
    private FormattedText Format(string text, double size, string key) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, _typeface, size, Brush(key), VisualTreeHelper.GetDpi(this).PixelsPerDip);
}

public sealed class TrafficRing : FrameworkElement
{
    private double _received;
    private double _sent;
    private string _unit = "B";

    internal void SetData(double received, double sent, string unit)
    {
        _received = received;
        _sent = sent;
        _unit = unit;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size < 22) return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = size / 2 - 6;
        var total = _received + _sent;
        dc.DrawEllipse(null, new Pen((Brush)FindResource("GridBrush"), 7), center, radius, radius);
        if (total > 0)
        {
            DrawArc(dc, center, radius, -90, 360 * _received / total, "AccentBrush");
            DrawArc(dc, center, radius, -90 + 360 * _received / total, 360 * _sent / total, "CyanBrush");
        }
        var label = new FormattedText(NetworkFormat.Quantity(total, _unit), CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, new Typeface((FontFamily)FindResource("MonoFont"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            size < 82 ? 10 : 15, (Brush)FindResource("TextBrush"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label, new Point(center.X - label.Width / 2, center.Y - label.Height / 2));
    }

    private void DrawArc(DrawingContext dc, Point center, double radius, double start, double sweep, string key)
    {
        if (sweep <= 0) return;
        var pen = new Pen((Brush)FindResource(key), 7);
        if (sweep >= 359.99)
        {
            dc.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        Point Polar(double angle) => new(center.X + radius * Math.Cos(angle * Math.PI / 180), center.Y + radius * Math.Sin(angle * Math.PI / 180));
        var track = new StreamGeometry();
        using (var context = track.Open())
        {
            context.BeginFigure(Polar(start), false, false);
            context.ArcTo(Polar(start + sweep), new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, pen, track);
    }
}
