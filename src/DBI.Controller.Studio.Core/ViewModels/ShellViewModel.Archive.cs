using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Core.ViewModels;

public partial class ShellViewModel
{
    [RelayCommand]
    private Task BackupSourceAsync() => RunOperationAsync("Sao lưu mã nguồn", async () =>
    {
        if (Project is not { } project || _prompt.AskSourceArchivePath(project.Name) is not { } path) return;
        if (HasUnsavedChanges)
        {
            if (!_prompt.Confirm("Lưu các thay đổi của dự án trước khi sao lưu?", "Sao lưu mã nguồn")) return;
            await SaveProjectAsync();
        }
        if (Project != project || HasUnsavedChanges) throw new IOException("Hãy lưu và kiểm tra lại dự án.");
        _projects.RequireUnchangedProject();
        var build = _lastBuild is { } last && last.ProjectSnapshot == ProjectService.Snapshot(project)
            && last.MatchesDisk(project) ? last : null;
        Operation = "Đang sao lưu mã nguồn…";
        await ProjectArchive.SaveAsync(project, path, build);
        string revision = build?.Bundle == null ? "Bản nháp chưa xác nhận Build" : $"Build {Short(build.Bundle.Revision)}";
        Report($"Đã sao lưu {Path.GetFileName(path)} · {revision}");
        _prompt.ShowInformation($"Đã lưu {path}\n\n{revision}.\nGói có mã nguồn và cấu hình thiết bị. " +
            "Chỉ chia sẻ với người được phép.", "Sao lưu mã nguồn");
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
        await RunOperationAsync("Khôi phục mã nguồn", async () =>
        {
            Operation = "Đang kiểm tra bản sao nguồn…";
            restored = await ProjectArchive.RestoreAsync(source, folder);
            Report($"Đã khôi phục tại {restored.ProjectPath}");
        });
        if (restored == null) return;
        string revision = restored.Revision is null ? "Bản nháp" : $"Build {Short(restored.Revision)}";
        if (!_prompt.Confirm($"Đã khôi phục tại {restored.ProjectPath}\n\n{revision} · {restored.CreatedUtc.ToLocalTime():g}\n" +
            "Chỉ mở dự án từ nguồn tin cậy. Mở và kiểm tra cấu hình trước khi nạp?", "Mở dự án đã khôi phục")) return;
        await OpenRecentAsync(restored.ProjectPath);
        if (Project?.ProjectFilePath == restored.ProjectPath)
            Report($"Đã mở bản khôi phục · {revision} · Kiểm tra thiết bị và Build trước khi nạp.");
    }
}
