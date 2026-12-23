using System.ComponentModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Core.ViewModels;

public sealed partial class DeploymentReviewViewModel : ObservableObject, IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly IUserPrompt _prompt;
    public DeploymentComparison Comparison { get; }
    public IAsyncRelayCommand StopCommand => _shell.StopRuntimeCommand;
    public bool CanStop => _shell.CanStop;
    private bool _stale;
    private bool Matches => Comparison.Matches(_shell.Online) && _shell.SameTarget && _shell.BuiltRevision == Comparison.Revision;
    public bool IsCurrent => !_stale && Matches;
    public bool CanApply => !Comparison.ReadOnly && IsCurrent && !Exporting;
    public string[] Groups { get; } = ["Thay đổi", "Mọi Output", "Mọi RETAIN", "Chương trình", "Thiết bị", "Tất cả"];
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private int _group;
    [ObservableProperty] private IReadOnlyList<DeploymentDifference> _visible = [];
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanApply))] private bool _exporting;

    public DeploymentReviewViewModel(ShellViewModel shell, DeploymentComparison comparison, IUserPrompt prompt)
    {
        _shell = shell;
        _prompt = prompt;
        Comparison = comparison;
        Refresh();
        _shell.PropertyChanged += Observe;
        Validate();
    }

    public string Result => Visible.Count > 0 ? $"{Visible.Count:N0} dòng" :
        Group == 0 && Filter.Length == 0 && Comparison.IsSame ? "Cùng phiên bản" : "Không có dòng phù hợp";

    private void Observe(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.Online) or nameof(ShellViewModel.BuiltRevision))
            Validate();
        if (e.PropertyName == nameof(ShellViewModel.CanStop)) OnPropertyChanged(nameof(CanStop));
    }

    private void Validate()
    {
        if (_stale || Matches) return;
        _stale = true;
        OnPropertyChanged(nameof(IsCurrent));
        OnPropertyChanged(nameof(CanApply));
    }

    partial void OnFilterChanged(string value) => Refresh();
    partial void OnGroupChanged(int value) => Refresh();
    private void Refresh()
    {
        string text = Filter.Trim();
        Visible = Comparison.Rows.Where(row => Group switch
        {
            0 => row.Changed,
            1 => row.Output,
            2 => row.Retain,
            3 => row.Group == "Chương trình",
            4 => row.Group == "Thiết bị",
            _ => true
        }).Where(row => text.Length == 0 || row.Contains(text)).ToArray();
        OnPropertyChanged(nameof(Result));
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        try
        {
            Exporting = true;
            var file = _prompt.AskCsvPath($"{ControllerPackageBuilder.FileStem(Comparison.ProjectName)}-Compare-{DateTime.Now:yyyyMMdd-HHmmss}");
            if (file == null) return;
            if (!string.Equals(Path.GetExtension(file), ".csv", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Hãy chọn tệp .csv.");
            await Task.Run(() => AtomicFile.WriteText(file, ToCsv(Comparison)));
            Notice = $"Đã xuất {Comparison.Rows.Count:N0} dòng · {Path.GetFileName(file)}";
        }
        catch (Exception ex) { Notice = ex.Message; }
        finally { Exporting = false; }
    }

    public static string ToCsv(DeploymentComparison data)
    {
        var text = new StringBuilder("\uFEFFPipe,RunId,State,CurrentRevision,BuildRevision,Group,Action,Name,Before,After,Output,Retain\r\n");
        string prefix = $"{TagCsv.Cell(data.Pipe)},{data.Target.RunId},{data.State},{data.Target.Revision},{data.Revision},";
        foreach (var row in data.Rows)
            text.Append(prefix).Append(row.Group).Append(',').Append(row.Action).Append(',')
                .Append(TagCsv.Cell(row.Name)).Append(',').Append(TagCsv.Cell(row.Before)).Append(',')
                .Append(TagCsv.Cell(row.After)).Append(',').Append(row.Output).Append(',').Append(row.Retain).Append("\r\n");
        return text.ToString();
    }

    public void Dispose() => _shell.PropertyChanged -= Observe;
}
