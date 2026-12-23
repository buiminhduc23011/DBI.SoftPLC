using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Panel;

internal partial class OperatorWindow : Window
{
    private readonly PanelSession _session;
    private readonly bool _checkOnly;
    private readonly bool _noAutoStart;
    private readonly Dictionary<string, TagRoute> _routes;
    private readonly HashSet<string> _simulated;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly List<CycleSample> _history = [];
    private readonly List<SignalRow> _signals = [];
    private StatusResponse? _last;
    private Guid _traceId;
    private int _page, _request;
    private bool _polling, _connecting, _busy, _stopping, _shutdown, _closed, _canClose;
    private string? _directory;
    private long _lastEvents;
    private IReadOnlyList<LogRow> _events = [];
    private long _lastResponse, _lastSignalResponse;
    private bool _online;

    public OperatorWindow(PanelSession session, bool checkOnly, bool noAutoStart)
    {
        _session = session;
        _checkOnly = checkOnly;
        _noAutoStart = noAutoStart;
        _routes = session.Boot.Program.TagRoutes.ToDictionary(t => t.TagName, StringComparer.OrdinalIgnoreCase);
        _simulated = session.Boot.Program.Devices
            .Where(d => DeviceRules.CanonicalType(d.DriverType) == "Simulation")
            .Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        InitializeComponent();
        Title = $"{session.Boot.Program.ProjectName}   •   DBI.SoftPLC";
        ProjectName.Text = session.Boot.Program.ProjectName;
        TagTable.ItemsSource = _signals;
        Identity.Text = $"{session.Pipe}     •     Package {session.Boot.Revision[..12]}";
        UpdateButtons();
        _timer.Tick += Tick;
        Loaded += LoadedWindow;
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
        };
    }

    private async void LoadedWindow(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadedWindow;
        if (_checkOnly)
        {
            try
            {
                await CheckWindowAsync();
                await _session.DisposeAsync();
                _canClose = true;
                Application.Current.Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                _canClose = true;
                Application.Current.Shutdown(1);
            }
            return;
        }
        await ConnectAsync(true);
    }

    private async Task ConnectAsync(bool launch)
    {
        if (_connecting || _closed) return;
        _connecting = true;
        Connection.Text = "Connecting";
        ReconnectButton.Visibility = Visibility.Collapsed;
        UpdateButtons();
        try
        {
            await _session.ConnectAsync(launch, _noAutoStart);
            if (_closed) return;
            _lastResponse = Stopwatch.GetTimestamp();
            _lastEvents = 0;
            _timer.Start();
            await PollAsync();
        }
        catch (Exception ex) { Offline(ex.Message); }
        finally { _connecting = false; UpdateButtons(); }
    }

    private async void Tick(object? sender, EventArgs e)
    {
        if (_closed || _shutdown) return;
        Clock.Text = DateTime.Now.ToString("HH:mm:ss");
        if (Stopwatch.GetElapsedTime(_lastResponse).TotalSeconds > 2 && _last != null)
        {
            ShowAlert("No fresh data received. Check Runtime on this machine.");
            _last = null;
            Connection.Text = "Stale Data";
            ConnectionDot.Fill = (Brush)FindResource("Warning");
            StateLabel.Text = "WAIT";
            StateBadge.Background = (Brush)FindResource("BorderColor");
            InvalidateValues();
            UpdateButtons();
        }
        try { await PollAsync(); }
        catch (Exception ex) { Offline(ex.Message); }
    }

    private async Task PollAsync()
    {
        if (_polling || _closed || _shutdown) return;
        _polling = true;
        try
        {
            int ticket = _request;
            bool events = _lastEvents == 0 || Stopwatch.GetElapsedTime(_lastEvents).TotalSeconds >= 2;
            var snapshot = await _session.QueryAsync(new(_traceId, _history.LastOrDefault().Cycle, _page, Filter.Text, events));
            if (_closed || _shutdown || ticket != _request) return;
            _online = true;
            _lastResponse = Stopwatch.GetTimestamp();
            _directory = snapshot.DataDirectory;
            Connection.Text = "Connected";
            ConnectionDot.Fill = (Brush)FindResource("SignalTeal");
            ReconnectButton.Visibility = Visibility.Collapsed;
            Clock.Text = DateTime.Now.ToString("HH:mm:ss");
            var status = snapshot.Status;
            bool same = status.Revision == _session.Boot.Revision;
            if (_last?.Revision != status.Revision || _last?.RunId != status.RunId)
            {
                ClearSignals();
                _lastEvents = 0;
            }
            _last = status;
            var settings = status.Settings!;
            (StateLabel.Text, string background) = status.State switch
            {
                RuntimeState.Running => ("RUN", "#15604E"),
                RuntimeState.Faulted => ("FAULT", "#922D43"),
                RuntimeState.NoProgram => ("NO PROG", "#455368"),
                _ => ("STOP", "#695023")
            };
            if (status.Transition != null) StateLabel.Text = status.Transition switch
            {
                "Starting" => "STARTING", "Stopping" => "STOPPING", "Deploying" => "DEPLOYING",
                "Resetting" => "RESETTING", _ => "WAIT"
            };
            StateBadge.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(background));
            ProjectName.Text = status.ProjectName ?? "No program loaded";
            Identity.Text = $"{_session.Pipe}     •     Revision {Short(status.Revision)}";
            Footer.Text = $"DBI.SoftPLC {typeof(App).Assembly.GetName().Version?.ToString(3)}     •     Package {_session.Boot.Program.ProjectName}     •     {Short(_session.Boot.Revision)}";
            Watchdog.Text = $"{settings.WatchdogMs} ms   ×   {settings.WatchdogSensitivity}";
            IoLimit.Text = $"{settings.IoTimeoutMs} ms";
            Health.Text = $"{snapshot.Devices.Count(d => d.State == "Connected")} / {snapshot.Devices.Count}";
            bool canAutoStart = settings.AutoStart && status.Retain == null;
            AutoRun.Text = canAutoStart ? "On" : "Off";
            AutoRun.Foreground = (Brush)FindResource(canAutoStart ? "Warning" : "TextSecondary");
            Period.Text = $"{settings.ScanIntervalMs} ms";
            Scan.Text = status.CycleCount == 0 ? "—" : $"{status.LastScanMs:F3}";
            Jitter.Text = status.CycleCount == 0 ? "—" : $"{status.JitterMs:F3}";
            Cycles.Text = $"{status.CycleCount:N0}";
            Forces.Text = status.ForceCount.ToString();
            Forces.Foreground = (Brush)FindResource(status.ForceCount != 0 ? "Error" : "TextSecondary");
            Peaks.Text = $"Max Scan  {status.MaxScanMs:F3} ms     •     Max Jitter  {status.MaxJitterMs:F3} ms";
            Late.Text = $"Overruns  {status.OverrunCount}     •     Missed Cycles  {status.MissedCycles}";
            Late.Foreground = (Brush)FindResource(status.OverrunCount > 0 || status.MissedCycles > 0 ? "Warning" : "TextSecondary");

            var warnings = new List<string>();
            if (status.FaultMessage != null) warnings.Add("FAULT  " + status.FaultMessage);
            if (status.StorageError != null) warnings.Add(status.StorageError);
            if (status.Retain?.Warning is { } review) warnings.Add(review);
            if (!same) warnings.Add("Runtime revision differs from the bundled package. Inspect in Studio before running.");
            if (status.Maintenance) warnings.Add("Maintenance lock (.norun) is active.");
            if (status.ForceCount > 0) warnings.Add($"{status.ForceCount} Force(s) active. Check Force Table in Studio.");
            ShowAlert(string.Join("\n", warnings));
            UpdateTrace(snapshot.Cycles);
            if (snapshot.Signals != null && same)
            {
                _lastSignalResponse = _lastResponse;
                UpdateSignals(snapshot);
            }
            else if (!same || status.State == RuntimeState.Faulted || status.Transition != null ||
                     Stopwatch.GetElapsedTime(_lastSignalResponse).TotalSeconds > 2)
            {
                ClearSignals();
                if (same && status.State == RuntimeState.Running && status.Transition == null) PageLabel.Text = "Waiting for fresh data";
            }
            if (DeviceTable.ItemsSource is not IReadOnlyList<DeviceStateInfo> previous || !previous.SequenceEqual(snapshot.Devices))
                DeviceTable.ItemsSource = snapshot.Devices;
            if (snapshot.Events != null)
            {
                _lastEvents = Stopwatch.GetTimestamp();
                var rows = snapshot.Events.Select(item => new LogRow(item)).ToList();
                if (!_events.SequenceEqual(rows))
                {
                    _events = rows;
                    EventTable.ItemsSource = rows;
                    Recent.ItemsSource = rows.Take(5);
                }
            }
            UpdateButtons();
        }
        finally { _polling = false; }
    }

    private void UpdateTrace(CycleBatch batch)
    {
        if (_traceId != batch.RunId)
        {
            _traceId = batch.RunId;
            _history.Clear();
            Chart.Samples = [];
        }
        if (batch.Samples.Count == 0) return;
        if (batch.Samples[0].Cycle > _history.LastOrDefault().Cycle + 1) _history.Clear();
        _history.AddRange(batch.Samples);
        if (_history.Count > CycleBatch.Capacity) _history.RemoveRange(0, _history.Count - CycleBatch.Capacity);
        Chart.Samples = _history.ToArray();
    }

    private void ClearSignals()
    {
        _signals.Clear();
        TagTable.Items.Refresh();
        NextButton.IsEnabled = PreviousButton.IsEnabled = false;
        PageLabel.Text = "—";
    }

    private void UpdateSignals(PanelSnapshot snapshot)
    {
        var current = snapshot.Signals!;
        bool rebuild = !_signals.Select(row => row.Name).SequenceEqual(current.Select(tag => tag.Name));
        if (rebuild) _signals.Clear();
        for (int i = 0; i < current.Count; i++)
        {
            var sample = current[i];
            if (rebuild)
            {
                var tag = _routes[sample.Name];
                _signals.Add(new SignalRow(tag, _simulated.Contains(tag.Device)));
            }
            _signals[i].Update(sample);
        }
        if (rebuild) TagTable.Items.Refresh();
        PageLabel.Text = snapshot.TotalSignals == 0 ? "No tags" :
            $"{_page * PanelProtocol.PageSize + 1}–{_page * PanelProtocol.PageSize + current.Count} / {snapshot.TotalSignals} tags";
        NextButton.IsEnabled = (_page + 1) * PanelProtocol.PageSize < snapshot.TotalSignals;
        PreviousButton.IsEnabled = _page > 0;
    }

    private void UpdateButtons()
    {
        bool connected = _online && !_closed && !_shutdown && !_connecting && _session.IsConnected;
        bool valid = connected && _last != null && !_busy && !_stopping && _last.Transition == null &&
            _last.Revision == _session.Boot.Revision;
        StartButton.IsEnabled = valid && _last is { State: RuntimeState.Stopped, Maintenance: false, ForceCount: 0 };
        StopButton.IsEnabled = connected && !_stopping && _last?.Transition != "Stopping" &&
            (_last == null || _last.State == RuntimeState.Running || _last.Transition is "Starting" or "Deploying" || _busy);
        ResetButton.IsEnabled = valid && _last?.State == RuntimeState.Faulted;
        ExitButton.IsEnabled = connected && !_busy && !_stopping && _last is
            { State: RuntimeState.Stopped or RuntimeState.NoProgram, Transition: null };
        FolderButton.IsEnabled = _directory != null;
        foreach (var row in _signals) row.AllowSimulation(valid && _last?.State == RuntimeState.Running);
    }

    private void InvalidateValues()
    {
        Scan.Text = Jitter.Text = Cycles.Text = Forces.Text = Period.Text = "—";
        Watchdog.Text = IoLimit.Text = AutoRun.Text = Health.Text = "—";
        Peaks.Text = Late.Text = "";
        _history.Clear();
        _traceId = Guid.Empty;
        Chart.Samples = [];
        DeviceTable.ItemsSource = null;
        _events = [];
        _lastEvents = 0;
        Recent.ItemsSource = EventTable.ItemsSource = null;
        _directory = null;
        ClearSignals();
    }

    private void Offline(string message)
    {
        if (_closed || _shutdown) return;
        _timer.Stop();
        _online = false;
        _last = null;
        StateLabel.Text = "OFFLINE";
        StateBadge.Background = ConnectionDot.Fill = (Brush)FindResource("BorderColor");
        Connection.Text = "Disconnected";
        Footer.Text = "Machine state unconfirmed";
        ReconnectButton.Visibility = Visibility.Visible;
        ShowAlert(message + "\nRuntime may still be running. Reconnect only attaches to a running process.");
        InvalidateValues();
        UpdateButtons();
    }

    private void ShowAlert(string text)
    {
        Alert.Text = text;
        Alert.ToolTip = text;
        WarningBox.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string Short(string? value) => string.IsNullOrEmpty(value) ? "—" : value[..Math.Min(12, value.Length)];

    private bool Confirm(string text) => MessageBox.Show(this, text, "DBI.SoftPLC",
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private void Report(Exception error)
    {
        if (!_closed && !_checkOnly) MessageBox.Show(this, error.Message, "DBI.SoftPLC", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async Task SendAsync(CommandType type, SignalRow? signal = null)
    {
        bool stop = type == CommandType.Stop;
        if (_closed || _shutdown || _checkOnly || _stopping || (_busy && !stop)) return;
        var seen = _last;
        if (!stop && (seen == null || seen.Revision != _session.Boot.Revision || seen.Transition != null)) return;
        if (type == CommandType.Start && !Confirm($"Start {seen!.ProjectName} · {Short(seen.Revision)} on {_session.Pipe}?\n" +
            (seen.Retain is { } info ? (info.Warning ?? info.Description) + "\n" : "") +
            "Verify the machine, interlocks, and motion zones before confirming.")) return;
        if (type == CommandType.Reset && !Confirm("Have you resolved the fault cause and inspected the equipment? Reset keeps the program in STOP.")) return;
        if (!stop && (_last?.RunId != seen!.RunId || _last.Revision != seen.Revision || _last.State != seen.State)) return;
        if (stop) _stopping = true;
        else _busy = true;
        UpdateButtons();
        try
        {
            var action = stop ? null : new PanelAction(seen!.Revision!, seen.RunId, signal?.Name, signal?.Display != "TRUE");
            await _session.CommandAsync(type, action);
            _request++;
            _lastEvents = 0;
            await PollAsync();
        }
        catch (Exception ex) { Report(ex); }
        finally
        {
            if (stop) _stopping = false;
            else _busy = false;
            UpdateButtons();
        }
    }

    private async void Run(object sender, RoutedEventArgs e) => await SendAsync(CommandType.Start);
    private async void Stop(object sender, RoutedEventArgs e) => await SendAsync(CommandType.Stop);
    private async void Reset(object sender, RoutedEventArgs e) => await SendAsync(CommandType.Reset);
    private async void Reconnect(object sender, RoutedEventArgs e) => await ConnectAsync(false);
    private async void ToggleSignal(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SignalRow { Enabled: true } row } && _signals.Contains(row))
            await SendAsync(CommandType.SetSimulationInput, row);
    }

    private async void ShutdownRuntime(object sender, RoutedEventArgs e)
    {
        if (!ExitButton.IsEnabled || _last is not { } stopped ||
            !Confirm("Exit the stopped Runtime process and close the Operator Panel?")) return;
        if (!ExitButton.IsEnabled || !CommandTarget.From(stopped).Matches(_last)) return;
        _shutdown = true;
        UpdateButtons();
        try
        {
            await _session.ShutdownAsync(stopped);
            await ClosePanelAsync();
        }
        catch (Exception ex) { _shutdown = false; UpdateButtons(); Report(ex); }
    }

    private async void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (_canClose || _checkOnly || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        if (_closed || _connecting || _shutdown) return;
        if (_busy || _stopping)
        {
            MessageBox.Show(this, "Waiting for response from Runtime.", "DBI.SoftPLC");
            return;
        }
        if (!Confirm("Close the Operator Panel only? Runtime continues running independently. If in RUN, the machine keeps running.\n" +
            "To exit both, choose No, click STOP, then click Exit Runtime.")) return;
        await Dispatcher.Yield(DispatcherPriority.Background);
        await ClosePanelAsync();
    }

    private async Task ClosePanelAsync()
    {
        _closed = true;
        _timer.Stop();
        try { await _session.DisposeAsync(); }
        finally { _canClose = true; Application.Current.Shutdown(); }
    }

    private void ShowFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_directory != null && Directory.Exists(_directory))
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { _directory } })?.Dispose();
        }
        catch (Exception ex) { Report(ex); }
    }

    private void ChangedPage(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == Pages) _lastEvents = 0;
    }
    private void FilterChanged(object sender, TextChangedEventArgs e) => MoveToPage(0);
    private void NextPage(object sender, RoutedEventArgs e) => MoveToPage(_page + 1);
    private void PreviousPage(object sender, RoutedEventArgs e) => MoveToPage(Math.Max(0, _page - 1));
    private void MoveToPage(int page)
    {
        _request++;
        _page = page;
        ClearSignals();
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) SetKiosk(WindowStyle != WindowStyle.None);
        else if (e.Key == Key.Escape && WindowStyle == WindowStyle.None) SetKiosk(false);
        else return;
        e.Handled = true;
    }

    private void ToggleKiosk(object sender, RoutedEventArgs e) => SetKiosk(WindowStyle != WindowStyle.None);
    internal void SetKiosk(bool enabled)
    {
        WindowState = WindowState.Normal;
        WindowStyle = enabled ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = enabled ? ResizeMode.NoResize : ResizeMode.CanResize;
        if (enabled) WindowState = WindowState.Maximized;
    }

    private sealed record LogRow(RuntimeEvent Entry)
    {
        public string Label => $"{Entry.Time.LocalDateTime:HH:mm:ss}   •   {Entry.Action}";
        public string Stamp => Entry.Time.LocalDateTime.ToString("dd/MM HH:mm:ss.fff");
        public string Level => Entry.Level;
        public string Action => Entry.Action;
        public string Message => Entry.Message;
    }

    private sealed class SignalRow(TagRoute tag, bool simulated) : INotifyPropertyChanged
    {
        public string Name => tag.TagName;
        public string Device => string.IsNullOrEmpty(tag.Device) ? "—" : tag.Device;
        public string Address => string.IsNullOrEmpty(tag.Address) ? "—" : tag.Address;
        public string Kind => tag.DataType.ToString();
        public string Direction => tag.Direction.ToString();
        public bool CanSimulate => simulated && tag.Direction == TagDirection.Input && tag.DataType == TagDataType.Bool;
        public bool Enabled { get; private set; }
        public string Display { get; private set; } = "—";
        public string Force { get; private set; } = "";
        public event PropertyChangedEventHandler? PropertyChanged;
        public void AllowSimulation(bool allow)
        {
            bool enabled = allow && CanSimulate && Force.Length == 0 && Display is "TRUE" or "FALSE";
            if (Enabled == enabled) return;
            Enabled = enabled;
            PropertyChanged?.Invoke(this, new(nameof(Enabled)));
        }
        public void Update(PanelSignal sample)
        {
            string value = sample.Value switch { "true" => "TRUE", "false" => "FALSE", _ => sample.Value };
            string force = sample.Forced ? "ON" : "";
            if (Display == value && Force == force) return;
            Display = value;
            Force = force;
            PropertyChanged?.Invoke(this, new(string.Empty));
        }
    }
}
