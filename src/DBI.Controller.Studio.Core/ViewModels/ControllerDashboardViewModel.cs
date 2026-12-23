using System.ComponentModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Devices;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

public sealed partial class SimulationSignal(Tag tag, bool editable) : ObservableObject
{
    public Tag Tag { get; } = tag;
    public bool Editable { get; } = editable;
    public bool CanToggle => Editable && Tag.DataType == TagDataType.Bool;
    public bool CanEnter => Editable && Tag.DataType != TagDataType.Bool;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Ready))]
    private string _display = "—";
    public bool Ready => Editable && (CanToggle ? Display is "TRUE" or "FALSE" : Display != "—");
    [ObservableProperty] private string _entry = "";
}

public sealed partial class ControllerDashboardViewModel : DocumentViewModelBase, IDisposable
{
    public const string Id = "ControllerDiagnostics";
    public const int MaxSamples = CycleBatch.Capacity;
    private Guid _traceRun;
    private bool _fetchingTrace;
    private int _traceSession;
    [ObservableProperty] private bool _tracePaused;
    public string PauseLabel => TracePaused ? "Resume" : "Pause Trace";
    public string TraceSummary => Samples.Count switch
    {
        0 => "Waiting for data",
        _ => $"{Samples.Count:N0} cycles  ·  P95 {Percentile(0.95):F3} ms"
    };
    private double Percentile(double p)
    {
        var sorted = Samples.Select(x => x.Scan).Order().ToArray();
        return sorted[(int)Math.Ceiling(sorted.Length * p) - 1];
    }

    partial void OnSamplesChanged(IReadOnlyList<CycleSample> value) => OnPropertyChanged(nameof(TraceSummary));
    partial void OnTracePausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseLabel));
        if (!value && Shell.Online is { } status) OnStatus(this, status);
    }

    [RelayCommand]
    private void ToggleTrace() => TracePaused = !TracePaused;

    private async Task FetchCyclesAsync()
    {
        if (_disposed || _fetchingTrace || TracePaused || _traceRun == Guid.Empty) return;
        _fetchingTrace = true;
        int session = _traceSession;
        try
        {
            var request = new CycleRequest(_traceRun, Samples.Count == 0 ? 0 : Samples[^1].Cycle);
            var batch = await Client.GetCyclesAsync(request);
            if (_disposed || TracePaused || session != _traceSession || _traceRun != batch.RunId ||
                batch.Samples.Count == 0) return;
            if (request.AfterCycle != 0 && batch.Samples[0].Cycle != request.AfterCycle + 1)
                Samples = [];
            Samples = [.. Samples.Concat(batch.Samples).TakeLast(MaxSamples)];
        }
        catch (Exception ex) { if (!_disposed && session == _traceSession) Notice = ex.Message; }
        finally { _fetchingTrace = false; }
    }
    private readonly DbiProject _project;
    private readonly IUserPrompt _prompt;
    private readonly TagSubscription _subscription;
    private readonly Dictionary<string, SimulationSignal> _signals = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;
    private int _eventRequest;
    private bool _initializing = true;
    private string? _lastRevision;
    private RuntimeState? _lastState;
    private int _lastForceCount;

    public ControllerDashboardViewModel(ShellViewModel shell, DbiProject project, IUserPrompt prompt)
        : base(Id, "PLC Overview")
    {
        Shell = shell;
        _project = project;
        _prompt = prompt;
        _subscription = new TagSubscription(Client);
        _subscription.Failed += message => Notice = message;
        Client.TagValueChanged += OnTag;
        Client.StatusUpdated += OnStatus;
        Client.DeviceStatesChanged += OnDevices;
        Client.StateChanged += OnConnection;
        Shell.PropertyChanged += OnShellChange;
        var settings = project.Runtime;
        PipeName = settings.PipeName;
        ScanMs = settings.ScanIntervalMs.ToString(CultureInfo.InvariantCulture);
        WatchdogMs = settings.WatchdogMs.ToString(CultureInfo.InvariantCulture);
        Sensitivity = settings.WatchdogSensitivity.ToString(CultureInfo.InvariantCulture);
        TimeoutMs = settings.IoTimeoutMs.ToString(CultureInfo.InvariantCulture);
        AutoStart = settings.AutoStart;
        _initializing = false;
        RefreshProject();
        if (Shell.Online is { } status) OnStatus(this, status);
    }

    public ShellViewModel Shell { get; }
    private IRuntimeClient Client => Shell.Runtime;
    public string ProjectName => _project.Name;
    public string Inventory => $"{_project.Blocks.Count} block(s)    ·    {_project.AllTags().Count()} tag(s)    ·    {_project.Devices.Count} device(s)";
    public string RuntimeName => Shell.Online?.ProjectName ?? "—";
    public string RuntimeBuild => ShellViewModel.Short(Shell.Online?.Revision);
    public string RuntimeTarget => Shell.ConnectedPipe ?? _project.Runtime.PipeName;
    public string TargetPeriod => $"{Shell.Online?.Settings?.ScanIntervalMs ?? _project.Runtime.ScanIntervalMs} ms";
    public string RetainHint => _project.AllTags().Any(t => t.Retain)
        ? $"RETAIN · {_project.AllTags().Count(t => t.Retain)} tag(s) saved on STOP. After an interruption, start RUN manually even if AutoStart is enabled."
        : "Enable RETAIN in the PLC Tag Table to persist Memory tags when STOP completes.";
    public string? Alert => Shell.Online switch
    {
        { FaultMessage: { } fault } => "FAULT  ·  " + fault,
        { StorageError: { } error } => "Storage  ·  " + error,
        { Maintenance: true } => "Maintenance lock active via .norun",
        { Retain.Warning: { } message } => message,
        _ => null
    };

    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private IReadOnlyList<DeviceStateInfo> _devices = [];
    [ObservableProperty] private IReadOnlyList<RuntimeEvent> _events = [];
    [ObservableProperty] private IReadOnlyList<CycleSample> _samples = [];
    private const int PageSize = 100;
    private int _page;
    private SimulationSignal[] _filtered = [];
    private (Guid? Run, RuntimeState? State, string? Transition) _image;
    [ObservableProperty] private string _signalFilter = "";
    [ObservableProperty] private IReadOnlyList<SimulationSignal> _signalsView = [];
    public string SignalCount => _filtered.Length == 0
        ? (_signals.Count == 0 ? "No Simulation device configured" : "No matching signals")
        : $"{1 + _page * PageSize:N0}–{_page * PageSize + SignalsView.Count:N0} / {_filtered.Length:N0} tags";

    partial void OnSignalFilterChanged(string value) => FilterSignals(0);
    private bool HasNextPage() => (_page + 1) * PageSize < _filtered.Length;
    private bool HasPreviousPage() => _page > 0;

    [RelayCommand(CanExecute = nameof(HasNextPage))]
    private void NextPage() => ShowPage(_page + 1);

    [RelayCommand(CanExecute = nameof(HasPreviousPage))]
    private void PreviousPage() => ShowPage(_page - 1);

    private void FilterSignals(int page)
    {
        string filter = SignalFilter.Trim();
        _filtered = _signals.Values.Where(s => filter.Length == 0 ||
            s.Tag.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            s.Tag.Device.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            s.Tag.Comment.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        ShowPage(page);
    }

    private void ShowPage(int page)
    {
        _page = Math.Clamp(page, 0, Math.Max(0, (_filtered.Length - 1) / PageSize));
        var current = _filtered.Skip(_page * PageSize).Take(PageSize).ToArray();
        foreach (var row in SignalsView.Except(current)) row.Display = "—";
        SignalsView = current;
        SubscribeSignals();
        OnPropertyChanged(nameof(SignalCount));
        NextPageCommand.NotifyCanExecuteChanged();
        PreviousPageCommand.NotifyCanExecuteChanged();
    }

    [ObservableProperty] private string _pipeName = "";
    [ObservableProperty] private string _scanMs = "";
    [ObservableProperty] private string _watchdogMs = "";
    [ObservableProperty] private string _sensitivity = "";
    [ObservableProperty] private string _timeoutMs = "";
    [ObservableProperty] private bool _autoStart;
    public string? SettingsError => Settings(out _);
    public string WatchdogHint => Settings(out var s) == null && s != null
        ? $"FAULT if a scan cycle exceeds {s.WatchdogMs * s.WatchdogSensitivity} ms or no new cycle starts within {Math.Max(s.WatchdogMs * s.WatchdogSensitivity, 2 * s.ScanIntervalMs)} ms."
        : "";
    public string SettingsHint => SettingsError ?? (IsDirty
        ? "Unsaved changes. Redeploy to apply."
        : "Settings are stored in the project file. Redeploy to apply.");

    partial void OnPipeNameChanged(string value) => Changed();
    partial void OnScanMsChanged(string value) => Changed();
    partial void OnWatchdogMsChanged(string value) => Changed();
    partial void OnSensitivityChanged(string value) => Changed();
    partial void OnTimeoutMsChanged(string value) => Changed();
    partial void OnAutoStartChanged(bool value) => Changed();

    private void Changed()
    {
        if (_initializing) return;
        IsDirty = Settings(out var next) != null || next != _project.Runtime.ToSettings();
        OnPropertyChanged(nameof(SettingsError));
        OnPropertyChanged(nameof(WatchdogHint));
        OnPropertyChanged(nameof(SettingsHint));
    }

    private string? Settings(out ControllerSettings? next)
    {
        next = null;
        if (!int.TryParse(ScanMs, out int scan) || !int.TryParse(WatchdogMs, out int watchdog) ||
            !int.TryParse(Sensitivity, out int sensitivity) || !int.TryParse(TimeoutMs, out int timeout))
            return "Scan interval, watchdog, sensitivity, and I/O timeout must be integers.";
        next = new(scan, AutoStart, watchdog, sensitivity, timeout, PipeName.Trim());
        if (Client.State != RuntimeClientState.Disconnected && next.PipeName != _project.Runtime.PipeName)
            return "Disconnect before changing the pipe name.";
        return next.Validate();
    }

    internal ControllerSettings PrepareSettings()
    {
        if (Settings(out var value) is { } error) throw new InvalidDataException(error);
        if (AutoStart && !_project.Runtime.AutoStart &&
            !_prompt.Confirm("After a power loss, if the Runtime restarts while previously in RUN, the machine may start automatically. " +
                "Enable only if interlocks and operating procedures permit.", "Enable AutoStart?"))
            throw new InvalidOperationException("AutoStart was not confirmed.");
        return value!;
    }

    internal bool StillMatches(ControllerSettings prepared) => Settings(out var value) == null && value == prepared;

    internal override void OnProjectSaved()
    {
        IsDirty = false;
        OnPropertyChanged(nameof(SettingsHint));
        RefreshLabels();
    }

    public void RefreshProject()
    {
        var simulation = _project.Devices.Where(d => DriverCatalog.Find(d.DriverType)?.DriverType == "Simulation")
            .Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previous = new Dictionary<string, SimulationSignal>(_signals, StringComparer.OrdinalIgnoreCase);
        _signals.Clear();
        foreach (var tag in _project.AllTags().Where(t => simulation.Contains(t.Device) ||
            (simulation.Count > 0 && t.Direction == TagDirection.Memory)))
        {
            bool editable = tag.Direction == TagDirection.Input;
            _signals.TryAdd(tag.Name, previous.TryGetValue(tag.Name, out var signal) && signal.Tag == tag &&
                signal.Editable == editable ? signal : new(tag, editable));
        }
        FilterSignals(_page);
        if (Shell.Online is null) ShowConfiguredDevices();
        OnPropertyChanged(nameof(Inventory));
        OnPropertyChanged(nameof(RetainHint));
    }

    private void ShowConfiguredDevices() =>
        Devices = _project.Devices.Select(d => new DeviceStateInfo(d.Name, "Offline", null)).ToArray();

    private void RefreshLabels()
    {
        OnPropertyChanged(nameof(RuntimeName));
        OnPropertyChanged(nameof(RuntimeBuild));
        OnPropertyChanged(nameof(RuntimeTarget));
        OnPropertyChanged(nameof(TargetPeriod));
        OnPropertyChanged(nameof(Alert));
    }

    private void OnShellChange(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ShellViewModel.SameRevision)) SubscribeSignals();
        if (args.PropertyName == nameof(ShellViewModel.ConnectedPipe)) RefreshLabels();
    }

    partial void OnSelectedTabChanged(int value)
    {
        SubscribeSignals();
        Notice = "";
        if (value == 3 && Shell.Online != null) _ = RefreshEventsAsync();
        if (value == 0 && Shell.Online is { } status) OnStatus(this, status);
    }

    private void SubscribeSignals()
    {
        var status = Shell.Online;
        var image = (status?.RunId, status?.State, status?.Transition);
        bool listen = SelectedTab == 2 && Shell.SameRevision &&
            status is { State: RuntimeState.Running or RuntimeState.Stopped, Transition: null };
        if (!listen || image != _image)
            foreach (var signal in SignalsView) signal.Display = "—";
        _image = image;
        _subscription.Set(listen ? SignalsView.Select(s => s.Tag.Name) : []);
    }

    private void OnTag(object? sender, TagValueUpdate update)
    {
        if (_subscription.Contains(update.TagName) && _signals.TryGetValue(update.TagName, out var signal))
            signal.Display = update.ValueJson switch { "true" => "TRUE", "false" => "FALSE", _ => update.ValueJson };
    }

    private void OnDevices(object? sender, IReadOnlyList<DeviceStateInfo> devices)
    {
        if (Shell.Online != null) Devices = devices;
    }

    private void OnConnection(object? sender, RuntimeClientState state)
    {
        if (state == RuntimeClientState.Connected) return;
        ++_eventRequest;
        IncludeMessages = false;
        ++_traceSession;
        _traceRun = Guid.Empty;
        TracePaused = false;
        _lastState = null;
        _lastRevision = null;
        ShowConfiguredDevices();
        Events = [];
        Samples = [];
        foreach (var row in SignalsView) row.Display = "—";
        RefreshLabels();
        OnPropertyChanged(nameof(SettingsHint));
    }

    private void OnStatus(object? sender, StatusResponse status)
    {
        if (_disposed || Shell.Online == null) return;
        if (!TracePaused)
        {
            if (_traceRun != status.RunId)
            {
                _traceRun = status.RunId;
                Samples = [];
            }
            if (SelectedTab == 0 && status.CycleCount > (Samples.Count == 0 ? 0 : Samples[^1].Cycle))
                _ = FetchCyclesAsync();
        }
        if (SelectedTab == 3 && (_lastState != status.State || _lastRevision != status.Revision ||
            _lastForceCount != status.ForceCount)) _ = RefreshEventsAsync();
        _lastState = status.State;
        _lastRevision = status.Revision;
        _lastForceCount = status.ForceCount;
        RefreshLabels();
    }

    [RelayCommand]
    private async Task SetSignalAsync(SimulationSignal? signal)
    {
        if (signal is not { Ready: true } || !Shell.CanWrite || !SignalsView.Contains(signal) ||
            !_subscription.Contains(signal.Tag.Name) ||
            _image.Run != Shell.Online?.RunId || _image.State != RuntimeState.Running) return;
        try
        {
            object value = signal.CanToggle ? signal.Display != "TRUE" : TagValueParser.Parse(signal.Tag.DataType, signal.Entry);
            var response = await Client.SetSimulationInputAsync(signal.Tag.Name, value);
            Notice = response.Ok ? $"{signal.Tag.Name}  ←  {value}" : response.Error ?? "Failed to write signal.";
        }
        catch (Exception ex) { Notice = ex.Message; }
    }

    [RelayCommand]
    private async Task RefreshEventsAsync()
    {
        if (Shell.Online is null) return;
        int request = ++_eventRequest;
        try
        {
            var events = await Client.GetEventsAsync();
            if (request == _eventRequest && !_disposed)
            {
                Events = events.OrderByDescending(x => x.Time).ToArray();
                Notice = "";
            }
        }
        catch (Exception ex) { if (request == _eventRequest) Notice = ex.Message; }
    }

    [RelayCommand]
    private async Task SaveTraceAsync()
    {
        bool log = SelectedTab == 3;
        string name = log ? "Events" : "Trace";
        string? path = _prompt.AskCsvPath($"{ControllerPackageBuilder.FileStem(_project.Name)}-{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (path == null) return;
        try
        {
            var text = log ? DiagnosticArchive.EventCsv(Events) : DiagnosticArchive.CycleCsv(Samples);
            await Task.Run(() => AtomicFile.WriteText(path, text));
            Notice = $"Saved {path}";
        }
        catch (Exception ex) { Notice = ex.Message; }
    }

    [ObservableProperty] private bool _includeMessages;

    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        if (_disposed || Shell.Online is not { Transition: null } status)
        {
            Notice = "Wait for Runtime to connect and stabilize before exporting.";
            return;
        }
        try
        {
            bool include = IncludeMessages;
            var target = CommandTarget.From(status);
            var name = ControllerPackageBuilder.FileStem(status.ProjectName ?? "Runtime");
            if (_prompt.AskDiagnosticsPath($"{name}-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}") is not { } path ||
                _disposed) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var report = await Client.GetDiagnosticsAsync(target, timeout.Token);
            if (_disposed) return;
            await Task.Run(() => DiagnosticArchive.Write(path, report, include));
            Notice = $"Saved {report.Cycles.Samples.Count} cycle(s) and {report.Events.Count} event(s) to {path}";
            IncludeMessages = false;
        }
        catch (Exception ex) { Notice = $"Failed to export diagnostics · {ex.Message}"; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _subscription.Dispose();
        Client.TagValueChanged -= OnTag;
        Client.StatusUpdated -= OnStatus;
        Client.DeviceStatesChanged -= OnDevices;
        Client.StateChanged -= OnConnection;
        Shell.PropertyChanged -= OnShellChange;
    }
}
