using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Core.ViewModels;

public sealed partial class TagTableViewModel
{
    [ObservableProperty] private string _filter = "";
    [ObservableProperty] private string _csvNotice = "";
    [ObservableProperty] private bool _csvBusy;
    public IReadOnlyList<TagRowViewModel> VisibleRows { get; private set; } = [];
    public string CountLabel => $"{VisibleRows.Count:N0} / {Rows.Count:N0}";

    partial void OnFilterChanged(string value) => RefreshFilter();
    partial void OnCsvBusyChanged(bool value)
    {
        ImportCsvCommand.NotifyCanExecuteChanged();
        ExportCsvCommand.NotifyCanExecuteChanged();
    }

    private void RefreshFilter()
    {
        string term = Filter.Trim();
        bool Matches(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        VisibleRows = term == "" ? Rows : Rows.Where(row => Matches(row.Name) || Matches(row.Device)
            || Matches(row.Address) || Matches(row.Comment) || Matches(row.Direction.ToString())
            || Matches(row.DataType.ToString()) || row.Retain && Matches("RETAIN")).ToList();
        if (SelectedRow != null && !VisibleRows.Contains(SelectedRow)) SelectedRow = null;
        OnPropertyChanged(nameof(VisibleRows));
        OnPropertyChanged(nameof(CountLabel));
    }

    private bool CanExchangeCsv => _prompt != null && !CsvBusy && !_disposed;

    [RelayCommand(CanExecute = nameof(CanExchangeCsv))]
    private async Task ExportCsvAsync()
    {
        if (!CanExchangeCsv) return;
        CsvBusy = true;
        try
        {
            string name = ControllerPackageBuilder.FileStem($"{_project.Name}-{_table.Name}-Tags");
            if (_prompt!.AskCsvPath(name) is not { } path) return;
            var snapshot = _table.Tags.Select(TagCsvRow.From).ToArray();
            char separator = CultureInfo.CurrentCulture.TextInfo.ListSeparator == ";" ? ';' : ',';
            CsvNotice = "Exporting tag table…";
            await Task.Run(() => TagCsv.Save(path, snapshot, separator));
            CsvNotice = $"Exported {snapshot.Length:N0} tag(s) · {Path.GetFileName(path)}";
        }
        catch (Exception ex) { CsvError("Export CSV", ex); }
        finally { CsvBusy = false; }
    }

    [RelayCommand(CanExecute = nameof(CanExchangeCsv))]
    private async Task ImportCsvAsync()
    {
        if (!CanExchangeCsv) return;
        CsvBusy = true;
        try
        {
            if (_prompt!.AskTagCsvToOpen() is not { } path) return;
            CsvNotice = "Validating tag table…";
            int index = _project.TagTables.IndexOf(_table);
            string snapshot = ProjectService.Snapshot(_project);
            var preview = await Task.Run(() => TagCsv.Preview(snapshot, index, TagCsv.Read(path)));
            if (_disposed) return;
            CheckSnapshot();
            if (preview.Changes.Count == 0) { CsvNotice = "CSV matches current table."; return; }
            if (!_prompt.ConfirmTagImport(preview)) { CsvNotice = "Import cancelled."; return; }
            if (_disposed) return;
            CheckSnapshot();
            ApplyChanges(preview);
            CsvNotice = $"{preview.Summary} · Unsaved";

            void CheckSnapshot()
            {
                if (_project.TagTables.IndexOf(_table) != index || ProjectService.Snapshot(_project) != snapshot)
                    throw new InvalidOperationException("Project changed during import. Review and import again.");
            }
        }
        catch (Exception ex) { CsvError("Import CSV", ex); }
        finally { CsvBusy = false; }
    }

    private void ApplyChanges(TagImportPreview preview)
    {
        // Duy trì đối tượng gốc để Watch theo đúng tag đã được đổi tên trong phiên chỉnh sửa.
        var existing = _table.Tags.ToDictionary(tag => tag.Name, StringComparer.Ordinal);
        foreach (var change in preview.Changes)
        {
            if (change.Before != null) change.After.CopyTo(existing[change.Before.Name]);
            else _table.Tags.Add(change.After.CopyTo(new Tag()));
        }
        SelectedRow = null;
        Rows = new ObservableCollection<TagRowViewModel>(
            _table.Tags.Select(tag => new TagRowViewModel(_project, tag, OnRowsChanged)));
        OnPropertyChanged(nameof(Rows));
        if (Filter == "") RefreshFilter();
        else Filter = "";
        SelectedRow = Rows.First(row => row.Name == preview.Changes[0].After.Name);
        OnRowsChanged();
    }

    private void CsvError(string title, Exception error)
    {
        if (_disposed) return;
        CsvNotice = error.Message.Split('\n')[0];
        _prompt?.ShowError(error.Message, title);
    }

    public void Dispose() => _disposed = true;
}
