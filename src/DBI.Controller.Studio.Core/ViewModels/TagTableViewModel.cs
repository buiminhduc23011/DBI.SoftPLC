using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Core.ViewModels;

public sealed class TagRowViewModel : ObservableObject, INotifyDataErrorInfo
{
    private readonly DbiProject _project;
    private readonly Tag _tag;
    private readonly Action _changed;
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public TagRowViewModel(DbiProject project, Tag tag, Action changed)
    {
        _project = project;
        _tag = tag;
        _changed = changed;
    }

    public Tag Tag => _tag;

    public string Name
    {
        get => _tag.Name;
        set
        {
            if (_tag.Name == value) return;
            _tag.Name = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public TagDataType DataType
    {
        get => _tag.DataType;
        set
        {
            if (_tag.DataType == value) return;
            _tag.DataType = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public TagDirection Direction
    {
        get => _tag.Direction;
        set
        {
            if (_tag.Direction == value) return;
            _tag.Direction = value;
            if (value == TagDirection.Memory)
            {
                _tag.Device = string.Empty;
                _tag.Address = string.Empty;
                OnPropertyChanged(nameof(Device));
                OnPropertyChanged(nameof(Address));
            }
            else
            {
                _tag.Retain = false;
                OnPropertyChanged(nameof(Retain));
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMemory));
            OnPropertyChanged(nameof(IsDeviceEnabled));
            _changed();
        }
    }

    public string Device
    {
        get => _tag.Device;
        set
        {
            if (_tag.Device == value) return;
            _tag.Device = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public string Address
    {
        get => _tag.Address;
        set
        {
            if (_tag.Address == value) return;
            _tag.Address = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public string Comment
    {
        get => _tag.Comment;
        set
        {
            if (_tag.Comment == value) return;
            _tag.Comment = value;
            OnPropertyChanged();
            _changed();
        }
    }

    public bool IsMemory => Direction == TagDirection.Memory;
    public bool IsDeviceEnabled => !IsMemory;

    public bool Retain
    {
        get => _tag.Retain;
        set
        {
            if (_tag.Retain == value || value && !IsMemory) return;
            _tag.Retain = value;
            OnPropertyChanged();
            _changed();
        }
    }
    public bool HasErrors => _errors.Count > 0;
    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public IEnumerable GetErrors(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
            return _errors.Values.SelectMany(e => e).ToList();

        return _errors.TryGetValue(propertyName, out var list) ? list : Array.Empty<string>();
    }

    public void ApplyErrors(TagFieldErrors errors)
    {
        ReplaceErrors(nameof(Name), errors.NameErrors);
        ReplaceErrors(nameof(Device), errors.DeviceErrors);
        ReplaceErrors(nameof(Address), errors.AddressErrors);
    }

    private void ReplaceErrors(string propertyName, IReadOnlyList<string> messages)
    {
        if (messages.Count == 0 && !_errors.Remove(propertyName)) return;
        if (messages.Count > 0 && _errors.TryGetValue(propertyName, out var prior) && prior.SequenceEqual(messages)) return;
        if (messages.Count > 0) _errors[propertyName] = messages.ToList();

        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
        OnPropertyChanged(nameof(HasErrors));
    }
}

public sealed partial class TagTableViewModel : DocumentViewModelBase, IDisposable
{
    private readonly DbiProject _project;
    private readonly TagTable _table;
    private readonly IoCodeGenerator _generator;
    private readonly IUserPrompt? _prompt;
    private bool _disposed;
    private List<Tag> _savedTags = [];

    private Dictionary<Tag, string> _originalNames = [];

    internal IEnumerable<(string OldName, string NewName)> PendingRenames =>
        _table.Tags.Where(t => _originalNames.TryGetValue(t, out var saved) && saved != t.Name &&
            !string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(saved))
            .Select(t => (_originalNames[t], t.Name));

    internal override void OnProjectSaved()
    {
        if (IsDirty) CsvNotice = "";
        IsDirty = false;
        _originalNames = _table.Tags.ToDictionary(t => t, t => t.Name);
        _savedTags = _table.Tags.Select(t => new Tag { Name = t.Name, DataType = t.DataType,
            Direction = t.Direction, Address = t.Address, Device = t.Device, Retain = t.Retain, Comment = t.Comment }).ToList();
    }

    public override void DiscardChanges() => _table.Tags = _savedTags;

    public void Retitle()
    {
        BaseTitle = $"Tags · {_table.Name}";
        ContentId = ContentIdFor(_table);
    }

    internal void RefreshDevices()
    {
        var names = _project.Devices.Select(d => d.Name).ToList();
        if (!AvailableDevices.SequenceEqual(names))
        {
            AvailableDevices.Clear();
            foreach (var name in names) AvailableDevices.Add(name);
        }
        Revalidate();
    }

    public TagTableViewModel(DbiProject project, TagTable table, IoCodeGenerator generator, IUserPrompt? prompt = null)
        : base(ContentIdFor(table), $"Tags · {table.Name}")
    {
        _project = project;
        _table = table;
        _generator = generator;
        _prompt = prompt;
        OnProjectSaved();

        Rows = new ObservableCollection<TagRowViewModel>(
            table.Tags.Select(t => new TagRowViewModel(project, t, OnRowsChanged)));

        AvailableDevices = new ObservableCollection<string>(_project.Devices.Select(d => d.Name));
        RefreshFilter();
        Revalidate();
    }

    public ObservableCollection<TagRowViewModel> Rows { get; private set; }
    public ObservableCollection<string> AvailableDevices { get; }
    public IReadOnlyList<TagDataType> DataTypes { get; } = Enum.GetValues<TagDataType>();
    public IReadOnlyList<TagDirection> Directions { get; } = Enum.GetValues<TagDirection>();

    public void RefreshAvailableDevices()
    {
        AvailableDevices.Clear();
        foreach (var device in _project.Devices)
            AvailableDevices.Add(device.Name);
    }

    [ObservableProperty]
    private TagRowViewModel? _selectedRow;

    public event EventHandler<IReadOnlyList<ValidationIssue>>? ValidationIssuesChanged;
    public event EventHandler<CodeGenerationResult>? GeneratedCodeChanged;

    public static string ContentIdFor(TagTable table) => "TagTable:" + table.Name;

    [RelayCommand]
    private void AddRow()
    {
        string baseName = "NewTag";
        string candidate = baseName;
        int index = 1;
        var existingNames = _project.AllTags().Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        while (existingNames.Contains(candidate))
        {
            candidate = $"{baseName}_{index++}";
        }

        string defaultDevice = _project.Devices.FirstOrDefault()?.Name ?? string.Empty;

        var tag = new Tag
        {
            Name = candidate,
            DataType = TagDataType.Bool,
            Direction = TagDirection.Input,
            Device = defaultDevice
        };

        _table.Tags.Add(tag);
        var row = new TagRowViewModel(_project, tag, OnRowsChanged);
        Rows.Add(row);
        Filter = "";
        SelectedRow = row;
        OnRowsChanged();
    }

    [RelayCommand]
    private void DeleteRow()
    {
        if (SelectedRow is null) return;

        _table.Tags.Remove(SelectedRow.Tag);
        Rows.Remove(SelectedRow);
        RefreshFilter();
        SelectedRow = VisibleRows.LastOrDefault();
        OnRowsChanged();
    }

    /// <summary>
    /// Task 12.3 — thả một device tag từ Toolbox xuống bảng: dòng đang chọn nhận Device/Address,
    /// dòng trống thì tạo tag mới tên gợi ý <c>Device_Address</c>. Sai kiểu bị chặn kèm lý do.
    /// </summary>
    /// <returns><c>null</c> nếu thả hợp lệ, ngược lại là thông báo lỗi để View hiện tooltip/log.</returns>
    public string? MapFromDevice(DeviceTagItem item)
    {
        var dataType = ParseDataType(item.DataType);

        if (SelectedRow is { } target)
        {
            if (target.IsMemory) return "Change the Memory tag direction to Input or Output before assigning a device.";
            if (target.DataType != dataType)
                return $"Type mismatch: {item.DataType} ≠ {target.DataType}";

            target.Device = item.Device;
            target.Address = item.Address;
            OnRowsChanged();
            return null;
        }

        // Dòng trống → tạo tag mới; Direction suy theo tiền tố địa chỉ quen thuộc của driver.
        var name = $"{item.Device}_{item.Address}";
        if (_table.Tags.Any(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return $"'{name}' already exists in this table.";

        var tag = new Tag
        {
            Name = name,
            DataType = dataType,
            Direction = SuggestDirection(item.Address),
            Device = item.Device,
            Address = item.Address
        };
        _table.Tags.Add(tag);
        var row = new TagRowViewModel(_project, tag, OnRowsChanged);
        Rows.Add(row);
        Filter = "";
        SelectedRow = row;
        OnRowsChanged();
        return null;
    }

    internal static TagDataType ParseDataType(string text) => text.Trim().ToLowerInvariant() switch
    {
        "bool" => TagDataType.Bool,
        "int" or "int16" or "int32" => TagDataType.Int,
        "real" or "float" => TagDataType.Real,
        _ => throw new FormatException($"Unsupported data type: '{text}'")
    };

    /// <summary>Địa chỉ dạng số (Modbus 4xxxx) là vùng holding đọc về; mọi địa chỉ device đều Input.</summary>
    private static TagDirection SuggestDirection(string address) => TagDirection.Input;

    public override Task SaveAsync()
    {
        var result = _generator.WriteIfChanged(_project);
        GeneratedCodeChanged?.Invoke(this, result);
        return Task.CompletedTask;
    }

    private void OnRowsChanged()
    {
        _project.IsDirty = true;
        IsDirty = true;
        CsvNotice = "";
        OnPropertyChanged(nameof(CountLabel));
        Revalidate();
    }

    private void Revalidate()
    {
        var rows = Rows.ToDictionary(row => row.Tag);
        var issues = TagValidationService.ValidateProject(_project, (tag, errors) =>
        {
            if (rows.TryGetValue(tag, out var row)) row.ApplyErrors(errors);
        });
        ValidationIssuesChanged?.Invoke(this, issues);
    }
}
