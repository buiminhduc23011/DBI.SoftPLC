using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>Một dòng trong Watch Table — kèm kiểu/chiều của tag để khoá Modify cho Input.</summary>
public sealed partial class WatchRowViewModel : ObservableObject
{
    public WatchRowViewModel(string name, TagDataType dataType = TagDataType.Bool, TagDirection direction = TagDirection.Memory, bool missing = false)
    {
        Name = name;
        DataType = dataType;
        Direction = direction;
        IsMissing = missing;
        if (missing)
        {
            ValueText = "Missing tag";
            ApplyStale(true);
        }
    }

    public bool IsMissing { get; }
    public string Name { get; }
    public TagDataType DataType { get; }
    public TagDirection Direction { get; }

    /// <summary>Task 10.4 — tag Input do driver ghi đè mỗi chu kỳ nên không sửa được.</summary>
    public bool CanModify => !IsMissing && Direction is TagDirection.Output or TagDirection.Memory;
    public string ModifyToolTip => CanModify
        ? "Write value once to tag."
        : "Input tags cannot be modified: the driver overwrites the value every cycle (20ms). Use Force Table to override.";

    [ObservableProperty] private string _valueText = "—";
    [ObservableProperty] private DateTimeOffset? _updatedAt;

    /// <summary>Khóa màu của giá trị: Bool TRUE xanh / FALSE đỏ, mất kết nối thì xám.</summary>
    [ObservableProperty] private string _valueBrushKey = "TextPrimary";

    /// <summary>Nháy nền vàng 300ms khi giá trị đổi (Task 10.3).</summary>
    [ObservableProperty] private bool _isFlashing;

    /// <summary>Mất kết nối: giữ nguyên giá trị cuối, chỉ xám + ⚠️ — KHÔNG xoá về 0.</summary>
    [ObservableProperty] private bool _isStale;

    /// <summary>Task 11.4 — tag đang bị force: icon 🔒 + nền hồng nhạt, không thể bỏ sót.</summary>
    [ObservableProperty] private bool _isForced;

    public string ForcedToolTip => "This tag is currently FORCED — its value is continuously overridden regardless of logic. Unforce in the Force Table.";

    [ObservableProperty] private string _modifyText = "";

    public void ApplyStale(bool stale)
    {
        stale |= IsMissing;
        if (IsStale == stale) return;
        IsStale = stale;
        ValueBrushKey = stale ? "MutedColor" : DefaultBrushKey();
    }

    private string DefaultBrushKey() => DataType switch
    {
        TagDataType.Bool when ValueText == "TRUE" => "SuccessColor",
        TagDataType.Bool => "DangerColor",
        _ => "TextPrimary"
    };

    public void SetValueText(string text)
    {
        ValueText = text;
        ValueBrushKey = DefaultBrushKey();
    }
}

/// <summary>
/// Watch Table — theo dõi giá trị tag real-time qua kênh push của Runtime.
/// </summary>
/// <remarks>
/// Task 10.5 chống nghẽn UI: message push KHÔNG đụng vào row ngay mà đổ vào buffer
/// <see cref="_pending"/>; vòng quét 100ms mới rót xuống một lượt. 200 tag × 10Hz thành
/// ~10 lần cập nhật/giây thay vì 2000 lần raise PropertyChanged.
/// </remarks>
public partial class WatchTableViewModel : DocumentViewModelBase, IDisposable
{
    private readonly DbiProject _project;
    private readonly WatchTable _table;
    private readonly IRuntimeClient _runtime;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private readonly ConcurrentDictionary<string, TagValueUpdate> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer _flushTimer;
    private readonly TagSubscription _subscribed;
    private readonly Dictionary<string, WatchRowViewModel> _byName = new(StringComparer.OrdinalIgnoreCase);
    public Func<bool>? CanWrite { get; init; }
    public IUserPrompt? Prompt { get; init; }
    private int _disposed;
    private bool _synchronizing;
    private bool _matches = true;
    private int _forceTicket;

    public WatchTableViewModel(DbiProject project, WatchTable table, IRuntimeClient runtime, ProjectService projects)
        : base($"Watch:{table.Name}", $"Watch · {table.Name}")
    {
        _project = project; _table = table; _runtime = runtime;

        _subscribed = new TagSubscription(runtime);
        _subscribed.Failed += message => Notice?.Invoke(this, (message, IssueSeverity.Error));
        Rows.CollectionChanged += (_, _) => RefreshSubscriptions();
        OnProjectSaved();
        _runtime.TagValueChanged += OnTagValueChanged;
        _runtime.StateChanged += OnRuntimeStateChanged;
        // Có UI context thì rót trên UI thread; không có (test/headless) thì rót luôn trên
        // thread timer — chỉ set property nên WPF tự marshal được.
        _flushTimer = new Timer(
            _ =>
            {
                if (Monitoring) UiDispatch.Post(_uiContext, FlushPending);
            },
            null, 100, 100);
    }

    public ObservableCollection<WatchRowViewModel> Rows { get; } = new();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MonitoringLabel))] private bool _monitoring;
    public string MonitoringLabel => !Monitoring ? "Monitor" :
        _matches ? "Stop Monitoring" : "Waiting for Sync";

    // Việc nạp hoặc đổi metadata không được làm một ô cũ ghi sang tag có ý nghĩa mới.
    internal override void OnProjectSaved()
    {
        IsDirty = false;
        var tags = new Dictionary<string, Tag>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in _project.AllTags()) tags.TryAdd(tag.Name, tag);
        string? selected = SelectedRow?.Name;
        _synchronizing = true;
        try
        {
            var previous = new Dictionary<string, WatchRowViewModel>(_byName, StringComparer.OrdinalIgnoreCase);
            Rows.Clear();
            foreach (string name in _table.TagNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                tags.TryGetValue(name, out var tag);
                if (tag is not null && previous.TryGetValue(name, out var row) && !row.IsMissing &&
                    row.Name == tag.Name && row.DataType == tag.DataType && row.Direction == tag.Direction)
                    Rows.Add(row);
                else Rows.Add(new WatchRowViewModel(tag?.Name ?? name, tag?.DataType ?? TagDataType.Bool,
                    tag?.Direction ?? TagDirection.Memory, tag is null));
            }
        }
        finally { _synchronizing = false; }
        RefreshSubscriptions();
        SelectedRow = selected != null ? _byName.GetValueOrDefault(selected) : null;
        SelectedTagName = null;
        OnPropertyChanged(nameof(AvailableTags));
        if (Monitoring && _matches) _ = RefreshForcesAsync();
    }

    internal void SetProgramMatch(bool matches, bool reset = false)
    {
        if (_matches == matches && !reset) return;
        _matches = matches;
        _pending.Clear();
        foreach (var row in Rows)
        {
            row.ApplyStale(true);
            row.IsFlashing = false;
            row.ModifyText = "";
        }
        RefreshSubscriptions();
        OnPropertyChanged(nameof(MonitoringLabel));
        if (matches && Monitoring) _ = RefreshForcesAsync();
    }

    /// <summary>Danh sách tag của project còn chưa có trong bảng — nguồn cho dropdown thêm tag.</summary>
    public IReadOnlyList<string> AvailableTags =>
        _project.AllTags()
            .Where(t => !_byName.ContainsKey(t.Name))
            .Select(t => t.Name)
            .ToList();

    [ObservableProperty] private string? _selectedTagName;

    /// <summary>Dòng đang chọn ở DataGrid — nút Remove thao tác trên dòng này.</summary>
    [ObservableProperty] private WatchRowViewModel? _selectedRow;

    /// <summary>Phát khi tập dòng đổi — dropdown và cây project cần làm mới.</summary>
    public event EventHandler? RowsChanged;

    /// <summary>Phát khi cần ghi chú vào Inspector — DocumentHost nối sang <see cref="DocumentHostViewModel.Notice"/>.</summary>
    public event EventHandler<(string Message, IssueSeverity Severity)>? Notice;

    partial void OnMonitoringChanged(bool value)
    {
        RefreshSubscriptions();
        if (!value)
        {
            _pending.Clear();
            foreach (var row in Rows) row.ApplyStale(true);
        }
    }

    [RelayCommand]
    private void ToggleMonitoring() => Monitoring = !Monitoring;

    [RelayCommand]
    private void AddSelectedTag()
    {
        string? name = SelectedTagName;
        if (string.IsNullOrWhiteSpace(name)) return;

        var tag = _project.AllTags().FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (tag is null || _byName.ContainsKey(tag.Name)) return;

        Rows.Add(new WatchRowViewModel(tag.Name, tag.DataType, tag.Direction));
        IsDirty = true;
        SelectedTagName = null;
        OnPropertyChanged(nameof(AvailableTags));
        RowsChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void RemoveSelected(WatchRowViewModel? row)
    {
        if (row is null) return;
        Rows.Remove(row); IsDirty = true;
        OnPropertyChanged(nameof(AvailableTags));
        RowsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Task 12.3 — thả một device tag từ Toolbox xuống watch table. Chỉ nhận tag đã map
    /// tới device+address; chưa map thì từ chối kèm lý do.
    /// </summary>
    /// <returns><c>null</c> nếu thêm được, ngược lại là thông báo lỗi.</returns>
    public string? AddDeviceTag(DeviceTagItem item)
    {
        if (!item.IsMapped)
            return $"'{item.Name}' is not mapped to a device/address — drag it into the PLC Tag Table first.";

        if (Rows.Any(r => r.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
            return $"'{item.Name}' is already in the watch table.";

        var tag = _project.AllTags().FirstOrDefault(t => t.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        Rows.Add(new WatchRowViewModel(tag?.Name ?? item.Name, tag?.DataType ?? TagDataType.Bool, tag?.Direction ?? TagDirection.Memory));
        IsDirty = true;
        OnPropertyChanged(nameof(AvailableTags));
        RowsChanged?.Invoke(this, EventArgs.Empty);
        return null;
    }

    /// <summary>Task 10.4 — ghi một lần vào tag. Chỉ Output/Memory; Input bị chặn kèm giải thích.</summary>
    [RelayCommand]
    private async Task ModifyValueAsync(WatchRowViewModel? row)
    {
        if (row is null || !row.CanModify || string.IsNullOrWhiteSpace(row.ModifyText) ||
            !ReferenceEquals(_byName.GetValueOrDefault(row.Name), row)) return;

        try
        {
            if (CanWrite?.Invoke() == false)
                throw new InvalidOperationException("RUN state and an In Sync build are required before writing.");
            var runId = _runtime.LastStatus?.RunId;
            object value = TagValueParser.Parse(row.DataType, row.ModifyText);
            if (row.Direction == TagDirection.Output && Prompt is not null &&
                !Prompt.Confirm($"Writing {row.Name} = {value} directly may energize an output. Continue?", "Write Output"))
                return;
            if (CanWrite?.Invoke() == false || runId != _runtime.LastStatus?.RunId ||
                !ReferenceEquals(_byName.GetValueOrDefault(row.Name), row)) return;
            var result = await _runtime.WriteTagAsync(row.Name, value);
            if (!result.Ok) throw new InvalidOperationException(result.Error ?? "Tag write failed.");
            Notice?.Invoke(this, ($"Wrote '{row.Name}' = {value}.", IssueSeverity.Warning));
        }
        catch (Exception ex) { Notice?.Invoke(this, (ex.Message, IssueSeverity.Error)); }
    }

    private void RefreshSubscriptions()
    {
        if (_synchronizing) return;
        _byName.Clear();
        foreach (var row in Rows) _byName.TryAdd(row.Name, row);
        _subscribed.Set(Monitoring && _matches
            ? Rows.Where(r => !r.IsMissing).Select(r => r.Name) : []);
    }

    private void OnTagValueChanged(object? sender, TagValueUpdate update)
    {
        if (_matches && Monitoring && _subscribed.Contains(update.TagName)) _pending[update.TagName] = update;
    }

    /// <summary>Rót buffer vào UI một lượt mỗi 100ms (Task 10.5). Public để test gọi trực tiếp, không phụ thuộc timing.</summary>
    public void FlushPending()
    {
        if (Volatile.Read(ref _disposed) > 0 || !_matches || !Monitoring) return;

        foreach (var row in Rows.Where(r => r.IsFlashing)) row.IsFlashing = false;
        foreach (var kvp in _pending)
        {
            if (!_pending.TryRemove(kvp.Key, out var update)) continue;

            if (!_byName.TryGetValue(update.TagName, out var row)) continue;

            row.ApplyStale(false);
            try { row.SetValueText(FormatValue(update.ValueJson)); }
            catch { row.SetValueText(update.ValueJson); }
            row.UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(update.TimestampMs);
            row.IsFlashing = true;
        }

    }

    /// <summary>
    /// Task 11.4 — hỏi Runtime danh sách force đang có và đánh dấu 🔒 các dòng tương ứng.
    /// Shell gọi khi tập force đổi và khi mở bảng; gọi lại sau reconnect để phản ánh đúng trạng thái mới.
    /// </summary>
    public async Task RefreshForcesAsync()
    {
        int ticket = Interlocked.Increment(ref _forceTicket);
        IReadOnlyList<ForceInfo> forces;
        try { forces = await _runtime.GetForcesAsync().ConfigureAwait(true); }
        catch { return; } // mất kết nối — giữ nguyên dấu cũ, lần refresh sau sửa

        if (ticket != _forceTicket || Volatile.Read(ref _disposed) != 0) return;
        var forcedNames = forces.Select(f => f.TagName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows)
            row.IsForced = forcedNames.Contains(row.Name);
    }

    /// <summary>Mất kết nối → xám + ⚠️, giữ giá trị cuối. Nối lại → tự subscribe lại (DoD phase-10).</summary>
    private void OnRuntimeStateChanged(object? sender, RuntimeClientState state)
    {
        bool online = state == RuntimeClientState.Connected;

        if (!online)
        {
            _pending.Clear();
            Interlocked.Increment(ref _forceTicket);
        }
        foreach (var row in Rows) row.ApplyStale(true);

        if (online && Monitoring)
        {
            RefreshSubscriptions();
            _ = RefreshForcesAsync(); // trạng thái force có thể đã đổi trong lúc mất nối
        }
    }

    private static string FormatValue(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind switch
        {
            JsonValueKind.True => "TRUE",
            JsonValueKind.False => "FALSE",
            JsonValueKind.Number => doc.RootElement.GetRawText(),
            JsonValueKind.String => doc.RootElement.GetString() ?? "",
            _ => json
        };
    }

    public override Task SaveAsync()
    {
        _table.TagNames = Rows.Select(r => r.Name).ToList();
        _project.IsDirty = true;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Interlocked.Increment(ref _disposed);
        _flushTimer.Dispose();
        _runtime.TagValueChanged -= OnTagValueChanged;
        _runtime.StateChanged -= OnRuntimeStateChanged;
        _subscribed.Dispose();
        GC.SuppressFinalize(this);
    }
}
