using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Studio.Views;

public sealed class SignalPlot : FrameworkElement
{
    public static readonly DependencyProperty CaptureProperty = DependencyProperty.Register(
        nameof(Capture), typeof(TraceCapture), typeof(SignalPlot), new FrameworkPropertyMetadata(null,
            FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure,
            (view, e) => ((SignalPlot)view).OnCaptureChanged((TraceCapture?)e.OldValue, (TraceCapture?)e.NewValue)));
    public TraceCapture? Capture
    {
        get => (TraceCapture?)GetValue(CaptureProperty);
        set => SetValue(CaptureProperty, value);
    }

    private static readonly Typeface Normal = new("Segoe UI");
    private static readonly Typeface Mono = new("Consolas");
    private static readonly string[] Colors = ["SignalBlue", "SignalTeal", "WarningColor", "DangerColor"];
    private const double Left = 12, Right = 13, Top = 32, Bottom = 29;
    private Point? _hover;
    private long? _pinned;

    // Invalidate khi thay bảng màu ngay cả khi bản ghi đã hoàn tất.
    private static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        "GridBrush", typeof(Brush), typeof(SignalPlot), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public SignalPlot() => SetResourceReference(GridBrushProperty, "SubtleGrid");

    private void OnCaptureChanged(TraceCapture? old, TraceCapture? current)
    {
        if (old?.TraceId != current?.TraceId ||
            current is { Samples.Count: > 0 } && _pinned < current.Samples[0].Cycle) _pinned = null;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(160, Math.Max(168, Top + Bottom + (Capture?.Channels.Count ?? 1) * 71));

    private static double Span(TraceCapture data) =>
        Math.Max(0.000001, (data.Samples[^1].Time - data.Samples[0].Time).TotalSeconds);
    private double WidthOfPlot => Math.Max(1, ActualWidth - Left - Right);

    private int IndexAt(TraceCapture data, double x)
    {
        var samples = data.Samples;
        double seconds = Math.Clamp((x - Left) / WidthOfPlot, 0, 1) * Span(data);
        int low = 0, high = samples.Count - 1;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if ((samples[mid].Time - samples[0].Time).TotalSeconds < seconds) low = mid + 1;
            else high = mid;
        }
        if (low > 0 && (samples[low].Time - samples[0].Time).TotalSeconds - seconds >
            seconds - (samples[low - 1].Time - samples[0].Time).TotalSeconds) low--;
        return low;
    }

    private int CursorIndex(TraceCapture data) => _pinned is { } cycle ?
        (int)Math.Clamp(cycle - data.Samples[0].Cycle, 0, data.Samples.Count - 1) :
        _hover is { } point ? IndexAt(data, point.X) : data.Samples.Count - 1;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hover = e.GetPosition(this);
        if (!_pinned.HasValue) InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        if (!_pinned.HasValue) InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Capture is not { Samples.Count: > 0 } data) return;
        Focus();
        _pinned = data.Samples[IndexAt(data, e.GetPosition(this).X)].Cycle;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Capture is not { Samples.Count: > 0 } data) return;
        if (e.Key == Key.Escape) _pinned = null;
        else if (e.Key is Key.Left or Key.Right)
            _pinned = data.Samples[Math.Clamp(CursorIndex(data) + (e.Key == Key.Left ? -1 : 1), 0, data.Samples.Count - 1)].Cycle;
        else return;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 100 || ActualHeight < 90) return;
        Brush BrushFor(string key) => (Brush)FindResource(key);
        var secondary = BrushFor("TextSecondary");
        var primary = BrushFor("TextPrimary");
        var grid = new Pen(BrushFor("SubtleGrid"), 1);
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Label(string value, Brush brush, bool mono = false, double size = 12) =>
            new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, mono ? Mono : Normal, size, brush, dpi);
        void Text(string value, double x, double y, Brush brush, double max, bool mono = false)
        {
            var text = Label(value, brush, mono);
            text.Trimming = TextTrimming.CharacterEllipsis;
            text.MaxLineCount = 1;
            text.MaxTextWidth = Math.Max(1, max);
            dc.DrawText(text, new Point(x, y));
        }
        dc.DrawRectangle(BrushFor("WindowBg"), null, new Rect(RenderSize));
        if (Capture is not { Samples.Count: > 0 } capture)
        {
            string hint = Capture?.State == TraceState.Waiting ? "Đang chờ điều kiện kích hoạt" : "Chưa có mẫu tín hiệu";
            var label = Label(hint, secondary);
            dc.DrawText(label, new(Math.Max(0, (ActualWidth - label.Width) / 2), (ActualHeight - label.Height) / 2));
            return;
        }

        var samples = capture.Samples;
        int current = CursorIndex(capture);
        var cursor = samples[current];
        var begin = samples[0].Time;
        double span = Span(capture);
        double width = WidthOfPlot;
        double X(int i) => Left + (samples[i].Time - begin).TotalSeconds / span * width;
        double bottom = ActualHeight - Bottom;
        double lane = (bottom - Top) / capture.Channels.Count;
        string stamp = $"#{cursor.Cycle:N0}   {cursor.Time.LocalDateTime:HH:mm:ss.fff}";
        int marker = capture.TriggerCycle is { } hit ? (int)(hit - samples[0].Cycle) : -1;
        if (marker >= 0 && marker < samples.Count && width > 290)
            stamp += $"    Δt {(cursor.Time - samples[marker].Time).TotalMilliseconds:+0.###;-0.###;0} ms";
        Text(stamp, Left, 4, primary, width, true);
        int divisions = Math.Clamp((int)(width / 100), 1, 6);
        for (int i = 0; i <= divisions; i++)
        {
            double x = Left + i * width / divisions;
            dc.DrawLine(grid, new(x, Top), new(x, bottom));
            double ms = span * 1000 * i / divisions;
            string time = span >= 10 ? $"{ms / 1000:0.##} s" : $"{ms:0.#} ms";
            var label = Label(time, secondary, true, 11.5);
            dc.DrawText(label, new(Math.Clamp(x - label.Width / 2, 0, Math.Max(0, ActualWidth - label.Width)), bottom + 8));
        }

        for (int c = 0; c < capture.Channels.Count; c++)
        {
            var channel = capture.Channels[c];
            var color = BrushFor(Colors[c % Colors.Length]);
            bool boolean = channel.Type == TagDataType.Bool;
            double min = boolean ? 0 : samples.Min(s => s.Values[c]);
            double max = boolean ? 1 : samples.Max(s => s.Values[c]);
            double top = Top + lane * c, y0 = top + lane - 10, y1 = top + 30;
            double Y(int index) => min == max ? (y0 + y1) * .5 :
                y0 - (samples[index].Values[c] - min) / (max - min) * (y0 - y1);
            string Value(double v) => boolean ? (v == 1 ? "TRUE" : "FALSE") : channel.Type == TagDataType.Real
                ? ((float)v).ToString("G", CultureInfo.CurrentCulture) : v.ToString("G", CultureInfo.CurrentCulture);
            bool forced = (cursor.Forced & 1 << c) != 0;
            string number = (forced ? "FORCE  " : "") + Value(cursor.Values[c]);
            var value = Label(number, forced ? BrushFor("DangerColor") : primary, true, 13);
            dc.DrawLine(grid, new(Left, top), new(Left + width, top));
            dc.DrawLine(grid, new(Left, y0), new(Left + width, y0));
            double extra = 0;
            if (!boolean && width > 400)
            {
                string range = min == max ? "Hằng" : $"{min:G4} … {max:G4}";
                var label = Label(range, secondary, true, 11.5);
                extra = label.Width + 17;
                dc.DrawText(label, new(Left + width - value.Width - extra, top + 7));
            }
            double room = width - value.Width - extra - 12;
            if (room > 20) Text(channel.Name, Left + 5, top + 5, color, room);
            dc.DrawText(value, new(Left + width - value.Width, top + 6));
            var path = new StreamGeometry();
            using (var writer = path.Open())
            {
                writer.BeginFigure(new(Left, Y(0)), false, false);
                for (int i = 1; i < samples.Count; i++)
                {
                    double x = X(i);
                    if (boolean && samples[i - 1].Values[c] != samples[i].Values[c])
                        writer.LineTo(new(x, Y(i - 1)), true, false);
                    writer.LineTo(new(x, Y(i)), true, true);
                }
            }
            path.Freeze();
            dc.DrawGeometry(null, new Pen(color, 1.65) { LineJoin = PenLineJoin.Round }, path);
            dc.DrawEllipse(color, null, new(X(current), Y(current)), 3.5, 3.5);
        }
        if (marker >= 0 && marker < samples.Count && capture.Settings.Trigger != TraceTrigger.Immediate)
            dc.DrawLine(new Pen(BrushFor("WarningColor"), 1.5) { DashStyle = DashStyles.Dash },
                new(X(marker), Top), new(X(marker), bottom));
        if (_hover != null || _pinned != null)
            dc.DrawLine(new Pen(secondary, 1), new(X(current), Top), new(X(current), bottom));
    }
}
