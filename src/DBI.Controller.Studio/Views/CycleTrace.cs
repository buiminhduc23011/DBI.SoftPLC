using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DBI.Controller.Protocol;
using System.Windows.Input;

namespace DBI.Controller.Studio.Views;

/// <summary>Vẽ lịch sử từng chu kỳ trong một lớp hiển thị.</summary>
public sealed class CycleTrace : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<CycleSample>), typeof(CycleTrace),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<CycleSample>? Samples
    {
        get => (IReadOnlyList<CycleSample>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(CycleTrace),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush? LineBrush
    {
        get => (Brush?)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    private double? _cursor;
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _cursor = e.GetPosition(this).X;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _cursor = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double left = 48, top = 10, bottom = ActualHeight - 24, width = ActualWidth - left - 12, height = bottom - top;
        if (width < 50 || height < 24) return;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var points = Samples ?? [];
        var grid = new Pen((Brush)FindResource("BorderColor"), 0.65);
        var textColor = (Brush)FindResource("TextSecondary");
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var font = new Typeface("Consolas");
        FormattedText Label(string value) => new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, 11, textColor, dpi);
        double peak = points.Count == 0 ? 1 : points.Max(p => Math.Max(p.Scan, Math.Abs(p.Jitter)));
        double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(0.01, peak))));
        double max = Math.Ceiling(Math.Max(0.01, peak) / step * 2) * step / 2;
        for (int index = 0; index <= 4; index++)
        {
            double y = bottom - index * height / 4;
            dc.DrawLine(grid, new(left, y), new(left + width, y));
            var label = Label((max * index / 4).ToString("0.###", CultureInfo.InvariantCulture));
            dc.DrawText(label, new(left - label.Width - 7, y - label.Height / 2));
        }
        if (points.Count == 0)
        {
            var label = Label("Chưa có dữ liệu RUN");
            dc.DrawText(label, new(left + (width - label.Width) / 2, top + (height - label.Height) / 2));
            return;
        }
        var end = points[^1].Time;
        var begin = points[0].Time;
        double span = Math.Max(0.001, (end - begin).TotalSeconds);
        for (int i = 0; i <= 4; i++)
        {
            double x = left + width * i / 4;
            var label = Label(begin.AddSeconds(span * i / 4).ToLocalTime().ToString(span < 5 ? "HH:mm:ss.fff" : "HH:mm:ss"));
            if (begin.AddSeconds(span * i / 4) <= end)
                dc.DrawText(label, new(Math.Clamp(x - label.Width / 2, left, ActualWidth - label.Width), bottom + 6));
        }
        void Plot(Func<CycleSample, double> select, Brush brush)
        {
            var line = new Pen(brush, 1.7) { LineJoin = PenLineJoin.Round };
            var geometry = new StreamGeometry();
            Point Position(CycleSample sample) => new(left + Math.Clamp((sample.Time - begin).TotalSeconds / span, 0, 1) * width,
                bottom - Math.Min(1, select(sample) / max) * height);
            using (var context = geometry.Open())
            {
                context.BeginFigure(Position(points[0]), false, false);
                for (int i = 1; i < points.Count; i++) context.LineTo(Position(points[i]), true, true);
            }
            geometry.Freeze();
            dc.DrawGeometry(null, line, geometry);
            dc.DrawEllipse(brush, null, Position(points[^1]), 3, 3);
        }
        Plot(p => Math.Abs(p.Jitter), (Brush)FindResource("SignalTeal"));
        Plot(p => p.Scan, LineBrush ?? (Brush)FindResource("SignalBlue"));
        if (_cursor is not { } cursor || cursor < left || cursor > left + width) return;
        double seconds = span * (cursor - left) / width;
        var nearest = points.MinBy(p => Math.Abs((p.Time - begin).TotalSeconds - seconds));
        double at = left + (nearest.Time - begin).TotalSeconds * width / span;
        dc.DrawLine(new Pen(textColor, 0.9), new(at, top), new(at, bottom));
        var value = Label($"#{nearest.Cycle} · {nearest.Time.ToLocalTime():HH:mm:ss.fff} · Scan {nearest.Scan:F3} · Jitter {nearest.Jitter:F3} ms");
        double xPos = Math.Max(left, Math.Min(at + 8, left + width - value.Width - 16));
        dc.DrawRoundedRectangle((Brush)FindResource("WindowBg"), grid,
            new Rect(xPos, top, value.Width + 16, value.Height + 10), 4, 4);
        dc.DrawText(value, new Point(xPos + 8, top + 5));
    }
}
