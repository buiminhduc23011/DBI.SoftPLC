using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>Một dòng log ở tab Information / Diagnostics.</summary>
/// <param name="Severity">Quyết định màu hiển thị.</param>
/// <param name="Message">Nội dung cho kỹ sư đọc.</param>
/// <param name="At">Thời điểm ghi.</param>
public record LogEntry(IssueSeverity Severity, string Message, DateTimeOffset At)
{
    public bool FromEditor { get; init; }
    public CompileDiagnostic? Diagnostic { get; init; }
    public bool HasLocation => Diagnostic != null;
    public string BrushKey => Severity switch
    {
        IssueSeverity.Error => "DangerColor",
        IssueSeverity.Warning => "WarningColor",
        _ => "TextSecondary"
    };
    public string TimeText => At.ToLocalTime().ToString("HH:mm:ss");
}

/// <summary>Một thuộc tính của node đang chọn, hiện ở tab Properties.</summary>
public partial class PropertyRow : ObservableObject
{
    private readonly Action<string>? _commit;
    public PropertyRow(string name, string value, Action<string>? commit = null)
    {
        Name = name;
        _value = value;
        _commit = commit;
    }

    public string Name { get; }
    public bool IsEditable => _commit != null;
    public bool IsReadOnly => _commit == null;
    private string _value;
    public string Value
    {
        get => _value;
        set
        {
            if (_commit == null || !SetProperty(ref _value, value ?? "")) return;
            _commit(_value);
        }
    }
}

/// <summary>
/// Cửa sổ Inspector — ba tab cố định, thay hẳn ô <c>TextBox CompilerOutput</c> cũ.
/// </summary>
public partial class InspectorViewModel : PaneViewModelBase
{
    /// <summary>Giữ log ở mức đủ dùng — không để phiên chạy dài ăn hết RAM.</summary>
    public const int MaxLogEntries = 500;

    public InspectorViewModel() : base("Inspector", "Inspector") { }

    /// <summary>Thuộc tính của node đang chọn ở Project Tree.</summary>
    public ObservableCollection<PropertyRow> Properties { get; } = new();

    /// <summary>Log build, kết quả validation, thông báo deploy.</summary>
    public ObservableCollection<LogEntry> Information { get; } = new();

    /// <summary>Trạng thái Runtime, driver, fault của SafetyCatch.</summary>
    public ObservableCollection<LogEntry> Diagnostics { get; } = new();

    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private string _selectedNodeTitle = "(nothing selected)";

    public void ShowProperties(string nodeTitle, IEnumerable<PropertyRow> rows)
    {
        SelectedNodeTitle = nodeTitle;

        Properties.Clear();
        foreach (var row in rows) Properties.Add(row);
    }

    public void LogInformation(string message, IssueSeverity severity = IssueSeverity.Information) =>
        Append(Information, new LogEntry(severity, message, DateTimeOffset.Now));

    private readonly object _logLock = new();
    public object LogLock => _logLock;

    public void LogInformation(IEnumerable<ValidationIssue> issues)
    {
        lock (_logLock)
        {
            foreach (var issue in issues)
                AppendInternal(Information, new LogEntry(issue.Severity, issue.Message, DateTimeOffset.Now));
        }
    }

    public void LogDiagnostic(string message, IssueSeverity severity = IssueSeverity.Information)
    {
        lock (_logLock)
        {
            AppendInternal(Diagnostics, new LogEntry(severity, message, DateTimeOffset.Now));
        }
    }

    public event EventHandler<CompileDiagnostic>? NavigationRequested;

    [RelayCommand]
    private void Navigate(LogEntry? entry)
    {
        if (entry?.Diagnostic is { } diagnostic)
            NavigationRequested?.Invoke(this, diagnostic);
    }

    internal void ForgetSourceLocations()
    {
        lock (_logLock)
        {
            foreach (var log in new[] { Diagnostics, Information })
                for (int i = log.Count - 1; i >= 0; i--)
                    if (log[i].Diagnostic != null) log.RemoveAt(i);
        }
    }

    public void LogBuildDiagnostic(CompileDiagnostic diagnostic) =>
        Append(Information, DiagnosticEntry(diagnostic, false));

    private static LogEntry DiagnosticEntry(CompileDiagnostic diagnostic, bool fromEditor)
    {
        var severity = diagnostic.Severity switch
        {
            CompileDiagnosticSeverity.Error => IssueSeverity.Error,
            CompileDiagnosticSeverity.Warning => IssueSeverity.Warning,
            _ => IssueSeverity.Information
        };
        var path = diagnostic.FilePath.Replace('\\', '/');
        int index = path.LastIndexOf("/Blocks/", StringComparison.OrdinalIgnoreCase);
        if (index >= 0) path = path[(index + 1)..];
        return new(severity, $"[{diagnostic.Id}] {diagnostic.Message} ({path}:{diagnostic.Line}:{diagnostic.Column})",
            DateTimeOffset.Now)
        {
            FromEditor = fromEditor,
            Diagnostic = path.StartsWith("Blocks/", StringComparison.OrdinalIgnoreCase) ? diagnostic : null
        };
    }

    public void SetCodeDiagnostics(IEnumerable<CompileDiagnostic> diagnostics)
    {
        lock (_logLock)
        {
            for (int i = Diagnostics.Count - 1; i >= 0; i--)
                if (Diagnostics[i].FromEditor) Diagnostics.RemoveAt(i);
            foreach (var diagnostic in diagnostics)
                AppendInternal(Diagnostics, DiagnosticEntry(diagnostic, true));
        }
    }

    private void Append(ObservableCollection<LogEntry> target, LogEntry entry)
    {
        lock (_logLock)
        {
            AppendInternal(target, entry);
        }
    }

    private static void AppendInternal(ObservableCollection<LogEntry> target, LogEntry entry)
    {
        target.Add(entry);

        while (target.Count > MaxLogEntries) target.RemoveAt(0);
    }

    [RelayCommand]
    private void ClearInformation()
    {
        lock (_logLock) { Information.Clear(); }
    }

    [RelayCommand]
    private void ClearDiagnostics()
    {
        lock (_logLock) { Diagnostics.Clear(); }
    }
}
