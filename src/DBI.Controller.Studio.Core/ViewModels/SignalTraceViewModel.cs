using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>Ghi dữ liệu theo từng chu kỳ ở Runtime. Vẫn có thể đọc lại sau khi đóng cửa sổ hay ngắt kết nối.</summary>
public sealed partial class SignalTraceViewModel : DocumentViewModelBase, IDisposable
{
    public const string Id = "SignalTrace";
    private readonly ShellViewModel _shell;
    private readonly DbiProject _project;
    private readonly IUserPrompt _prompt;
    private IRuntimeClient Client => _shell.Runtime;
    private bool _disposed;
    private bool _reading;
    private int _request;
    private long _lastRead;

    public SignalTraceViewModel(ShellViewModel shell, DbiProject project, IUserPrompt prompt)
        : base(Id, "Signal Trace")
    {
        _shell = shell;
        _project = project;
        _prompt = prompt;
        foreach (var tag in project.AllTags().Take(4)) Selected.Add(tag.Name);
        TriggerTag = Selected.FirstOrDefault();
        RefreshChoices();
        shell.PropertyChanged += OnShellChange;
        Client.StatusUpdated += OnStatus;
        Client.StateChanged += ConnectionChanged;
    }

    public ObservableCollection<string> Selected { get; } = [];
    public IReadOnlyList<string> Modes { get; } = ["Immediate", "Rising Edge", "Falling Edge"];
    public bool CanConfigure => !IsRecording && !Busy;
    public bool CanStart => CanConfigure && _shell.CanWrite && Selected.Count > 0;
    public bool CanRead => _shell.Online != null && !Busy;
    public bool CanStop => IsRecording && CanRead;
    public bool CanExport => Capture?.Samples.Count > 0 && !Busy;
    public bool HasTrigger => Mode > 0;
    public bool NumericTrigger => HasTrigger && TriggerTag != null &&
        _project.AllTags().Any(t => t.Name == TriggerTag && t.DataType != TagDataType.Bool);
    public bool IsRecording => Capture is { State: TraceState.Recording or TraceState.Waiting } capture &&
        _shell.Online is { State: RuntimeState.Running } status && status.RunId == capture.Settings.RunId;
    public string SelectionSummary => $"{Selected.Count} / {TraceSettings.MaxSignals} channels";
    public string Summary
    {
        get
        {
            if (Capture is not { } data)
                return _shell.CanWrite ? "Select signals to begin" : "RUN state and In Sync build required to record";
            string state = data.State switch
            {
                TraceState.Complete => "Recording complete",
                TraceState.Stopped => "Recording stopped",
                TraceState.Waiting => "Waiting for trigger",
                _ => "Recording"
            };
            if (_shell.Online == null || _shell.Online.RunId != data.Settings.RunId) state = "Loaded recording";
            var trigger = data.TriggerCycle == null ? "" : $"   ·   Trigger #{data.TriggerCycle:N0}";
            return $"{state}   ·   {data.Samples.Count:N0}/{data.Settings.Samples:N0} samples{trigger}   ·   {ShellViewModel.Short(data.Revision)}";
        }
    }

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private IReadOnlyList<string> _available = [];
    [ObservableProperty] private string? _newTag;
    [ObservableProperty] private int _mode;
    [ObservableProperty] private string? _triggerTag;
    [ObservableProperty] private string _threshold = "0.5";
    [ObservableProperty] private string _sampleCount = "256";
    [ObservableProperty] private string _preTrigger = "64";
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private TraceCapture? _capture;
    partial void OnBusyChanged(bool value) => RefreshState();
    partial void OnCaptureChanged(TraceCapture? value) => RefreshState();
    partial void OnModeChanged(int value)
    {
        OnPropertyChanged(nameof(HasTrigger));
        OnPropertyChanged(nameof(NumericTrigger));
    }
    partial void OnTriggerTagChanged(string? value) => OnPropertyChanged(nameof(NumericTrigger));

    private void RefreshState()
    {
        foreach (string name in new[] { nameof(CanStart), nameof(CanStop), nameof(CanRead), nameof(CanExport),
            nameof(CanConfigure), nameof(IsRecording), nameof(SelectionSummary), nameof(Summary) })
            OnPropertyChanged(name);
    }

    private void OnShellChange(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ShellViewModel.CanWrite) or nameof(ShellViewModel.Online))
            RefreshState();
    }

    private void ConnectionChanged(object? sender, RuntimeClientState state)
    {
        _request++;
        if (state != RuntimeClientState.Connected && Capture != null)
            Notice = "Disconnected. Use Read to fetch the latest recording from Runtime.";
        RefreshState();
    }

    private void RefreshChoices()
    {
        var names = _project.AllTags().Select(tag => tag.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!IsRecording)
            foreach (var name in Selected.Where(name => !names.Contains(name)).ToArray()) Selected.Remove(name);
        names.ExceptWith(Selected);
        Available = names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        NewTag = Available.FirstOrDefault();
        if (TriggerTag == null || !Selected.Contains(TriggerTag)) TriggerTag = Selected.FirstOrDefault();
        OnPropertyChanged(nameof(NumericTrigger));
        RefreshState();
    }

    internal override void OnProjectSaved() => RefreshChoices();

    [RelayCommand]
    private void Add()
    {
        if (!CanConfigure || NewTag is not { } name || !Available.Contains(name)) return;
        if (Selected.Count >= TraceSettings.MaxSignals) { Notice = "Maximum 8 signals per recording."; return; }
        Selected.Add(name);
        Notice = "";
        RefreshChoices();
    }

    [RelayCommand]
    private void Remove(string? name)
    {
        if (!CanConfigure || name == null || !Selected.Remove(name)) return;
        Notice = "";
        RefreshChoices();
    }

    private void OnStatus(object? sender, StatusResponse status)
    {
        if (_disposed || Busy || _reading || Capture is not { State: TraceState.Waiting or TraceState.Recording } data ||
            status.RunId != data.Settings.RunId || System.Diagnostics.Stopwatch.GetElapsedTime(_lastRead).TotalMilliseconds < 300)
            return;
        _ = PollAsync(data.TraceId);
    }

    private async Task PollAsync(Guid id)
    {
        _reading = true;
        _lastRead = System.Diagnostics.Stopwatch.GetTimestamp();
        int request = _request;
        try
        {
            var next = await Client.ReadTraceAsync(id);
            if (!_disposed && request == _request) Capture = next;
        }
        catch (Exception ex) { if (!_disposed && request == _request) Notice = ex.Message; }
        finally { _reading = false; }
    }

    [RelayCommand]
    private async Task RecordAsync()
    {
        if (!CanStart || _shell.Online is not { } status) return;
        int before = 0;
        double level = 0.5;
        if (!int.TryParse(SampleCount, out int count) || count is < 2 or > TraceSettings.MaxSamples ||
            HasTrigger && (!int.TryParse(PreTrigger, out before) || before < 0 || before >= count))
        {
            Notice = "Enter 2–4,096 samples. Pre-trigger samples must be less than total samples.";
            return;
        }
        if (NumericTrigger && (!double.TryParse(Threshold.Replace(',', '.'), NumberStyles.Float,
            CultureInfo.InvariantCulture, out level) || !double.IsFinite(level)))
        {
            Notice = "Threshold must be a finite number.";
            return;
        }
        var settings = new TraceSettings(status.RunId, [.. Selected], (TraceTrigger)Mode, TriggerTag, level, count, before);
        await ExecuteAsync(() => Client.StartTraceAsync(settings));
    }

    [RelayCommand]
    private async Task ReadAsync()
    {
        if (CanRead) await ExecuteAsync(() => Client.ReadTraceAsync(Guid.Empty), restore: true);
    }

    [RelayCommand]
    private async Task StopRecordingAsync()
    {
        if (CanStop && Capture != null)
        {
            var id = Capture.TraceId;
            await ExecuteAsync(() => Client.ReadTraceAsync(id, stop: true));
        }
    }

    private async Task ExecuteAsync(Func<Task<TraceCapture>> operation, bool restore = false)
    {
        int request = ++_request;
        Busy = true;
        Notice = "";
        try
        {
            var result = await operation();
            if (_disposed || request != _request) return;
            Capture = result;
            if (restore && _shell.SameRevision && result.Revision == _shell.BuiltRevision)
            {
                Selected.Clear();
                foreach (var tag in result.Settings.Tags) Selected.Add(tag);
                Mode = (int)result.Settings.Trigger;
                TriggerTag = result.Settings.TriggerTag;
                Threshold = result.Settings.Threshold.ToString("R", CultureInfo.InvariantCulture);
                SampleCount = result.Settings.Samples.ToString(CultureInfo.InvariantCulture);
                PreTrigger = result.Settings.PreTrigger.ToString(CultureInfo.InvariantCulture);
                RefreshChoices();
            }
        }
        catch (Exception ex) { if (!_disposed && request == _request) Notice = ex.Message; }
        finally { Busy = false; }
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        if (!CanExport || Capture is not { } capture) return;
        try
        {
            string? file = _prompt.AskCsvPath($"{ControllerPackageBuilder.FileStem(_project.Name)}-Signals-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (file == null) return;
            await Task.Run(() => AtomicFile.WriteText(file, ToCsv(capture)));
            Notice = $"Saved {capture.Samples.Count:N0} samples · {Path.GetFileName(file)}";
        }
        catch (Exception ex) { Notice = ex.Message; }
    }

    public static string ToCsv(TraceCapture data)
    {
        var text = new StringBuilder("\uFEFFtime_utc,cycle,trigger,run_id,revision");
        foreach (var channel in data.Channels)
            text.Append(',').Append(TagCsv.Cell(channel.Name))
                .Append(',').Append(TagCsv.Cell(channel.Name + "_forced"));
        text.Append("\r\n");
        foreach (var sample in data.Samples)
        {
            text.Append(sample.Time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)).Append(',')
                .Append(sample.Cycle).Append(',').Append(sample.Cycle == data.TriggerCycle ? 1 : 0)
                .Append(',').Append(data.Settings.RunId).Append(',').Append(data.Revision);
            for (int i = 0; i < data.Channels.Count; i++)
                text.Append(',').Append(sample.Values[i].ToString("R", CultureInfo.InvariantCulture)).Append(',')
                    .Append((sample.Forced >> i) & 1);
            text.Append("\r\n");
        }
        return text.ToString();
    }

    public void Dispose()
    {
        _disposed = true;
        _request++;
        _shell.PropertyChanged -= OnShellChange;
        Client.StatusUpdated -= OnStatus;
        Client.StateChanged -= ConnectionChanged;
    }
}
