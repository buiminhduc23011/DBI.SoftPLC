using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Core.ViewModels;

public partial class ShellViewModel
{
    [RelayCommand]
    private Task BackupSourceAsync() => RunOperationAsync("Backup Source", async () =>
    {
        if (Project is not { } project || _prompt.AskSourceArchivePath(project.Name) is not { } path) return;
        if (HasUnsavedChanges)
        {
            if (!_prompt.Confirm("Save project changes before backing up?", "Backup Source")) return;
            await SaveProjectAsync();
        }
        if (Project != project || HasUnsavedChanges) throw new IOException("Save and verify the project first.");
        _projects.RequireUnchangedProject();
        var build = _lastBuild is { } last && last.ProjectSnapshot == ProjectService.Snapshot(project)
            && last.MatchesDisk(project) ? last : null;
        Operation = "Backing up source…";
        await ProjectArchive.SaveAsync(project, path, build);
        string revision = build?.Bundle == null ? "Unverified draft build" : $"Build {Short(build.Bundle.Revision)}";
        Report($"Backed up {Path.GetFileName(path)} · {revision}");
        _prompt.ShowInformation($"Saved {path}\n\n{revision}.\nArchive contains source code and device configuration. " +
            "Share only with authorized personnel.", "Backup Source");
    });

    [RelayCommand]
    private async Task RestoreSourceAsync()
    {
        if (IsBusy || _prompt.AskSourceArchiveToOpen() is not { } source ||
            _prompt.AskRestoreParent() is not { } parent) return;
        string name = ControllerPackageBuilder.FileStem(Path.GetFileNameWithoutExtension(source));
        string folder = Path.Combine(parent, $"{name}-Restored-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (Directory.Exists(folder)) folder += "-" + Guid.NewGuid().ToString("N")[..6];
        RestoredProject? restored = null;
        await RunOperationAsync("Restore Source", async () =>
        {
            Operation = "Verifying source archive…";
            restored = await ProjectArchive.RestoreAsync(source, folder);
            Report($"Restored to {restored.ProjectPath}");
        });
        if (restored == null) return;
        string revision = restored.Revision is null ? "Draft" : $"Build {Short(restored.Revision)}";
        if (!_prompt.Confirm($"Restored to {restored.ProjectPath}\n\n{revision} · {restored.CreatedUtc.ToLocalTime():g}\n" +
            "Open projects from trusted sources only. Open and inspect configuration before deploying?", "Open Restored Project")) return;
        await OpenRecentAsync(restored.ProjectPath);
        if (Project?.ProjectFilePath == restored.ProjectPath)
            Report($"Opened restored project · {revision} · Review devices and Build before deploying.");
    }
}
