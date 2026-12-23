using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Panel;

internal partial class OperatorWindow
{
    // Kiểm tra chỉ đọc trên kênh thử nghiệm. Bài nghiệm thu sở hữu Runtime mô phỏng.
    private async Task CheckWindowAsync()
    {
        if (_session.Boot.Program.Devices is not [{ } device] ||
            DeviceRules.CanonicalType(device.DriverType) != "Simulation")
            throw new InvalidOperationException("Chỉ kiểm tra cửa sổ bằng dự án Simulation.");
        using var diagnostics = new StringWriter();
        using var listener = new TextWriterTraceListener(diagnostics);
        var source = PresentationTraceSources.DataBindingSource;
        source.Listeners.Add(listener);
        source.Switch.Level = SourceLevels.Error;
        try
        {
            await _session.ConnectAsync(launch: false, noAutoStart: true);
            var timeout = Stopwatch.StartNew();
            while (true)
            {
                await PollAsync();
                if (_last is { State: RuntimeState.Running } && _last.Revision == _session.Boot.Revision &&
                    _history.Count > 0 && _signals.Count > 0 && _events.Count > 0 && DeviceTable.Items.Count == 1) break;
                if (timeout.Elapsed.TotalSeconds > 4) throw new InvalidOperationException("Thiếu dữ liệu vận hành.");
                await Task.Delay(100);
            }
            string[] names = ["overview", "signals", "devices", "events"];
            for (int i = 0; i < Pages.Items.Count; i++)
            {
                Pages.SelectedIndex = i;
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                UpdateLayout();
                Capture("panel-" + names[i]);
            }
            Pages.SelectedIndex = 1;
            Filter.Text = _session.Boot.Program.TagRoutes.First().TagName;
            timeout.Restart();
            do
            {
                await PollAsync();
                if (_signals.Count > 0) break;
                await Task.Delay(60);
            } while (timeout.Elapsed.TotalSeconds < 4);
            if (_signals.Count == 0 || _signals.Any(t => !t.Name.Contains(Filter.Text, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Bộ lọc tín hiệu không khớp.");
            Offline("Kiểm tra hiển thị khi không có dữ liệu.");
            if (StartButton.IsEnabled || StopButton.IsEnabled || ExitButton.IsEnabled || _signals.Count != 0 ||
                _history.Count != 0 || StateLabel.Text != "OFFLINE" || DeviceTable.Items.Count != 0 || EventTable.Items.Count != 0)
                throw new InvalidOperationException("Còn dữ liệu cũ sau khi mất kết nối.");
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            listener.Flush();
            if (diagnostics.ToString().Length > 0) throw new InvalidOperationException(diagnostics.ToString());
        }
        finally { source.Listeners.Remove(listener); }
    }

    private void Capture(string name)
    {
        string? directory = Environment.GetEnvironmentVariable("DBI_PANEL_CAPTURE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return;
        var view = (FrameworkElement)Content;
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        Directory.CreateDirectory(directory);
        using var stream = File.Create(Path.Combine(directory, name + ".png"));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }
}
