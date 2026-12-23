namespace DBI.Controller.Studio.Core.Services;

/// <summary>Mẫu cài đặt chỉ dùng để sao chép. Mỗi lần mở tạo một dự án có thể chỉnh sửa độc lập.</summary>
public static class DemoProject
{
    public static string CopyToDocuments(string? source = null, string? documents = null)
    {
        var root = source ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Samples", "DemoProject"));
        if (source is null && !Directory.Exists(root))
            root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Samples", "DemoProject"));
        const string name = "DemoProject.dbiproj";
        if (!File.Exists(Path.Combine(root, name))) throw new FileNotFoundException($"Missing sample {name} at {root}.");
        string parent = Path.Combine(documents ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "DBI SoftPLC", "Projects");
        string target = Path.Combine(parent, $"DemoProject-{DateTime.Now:yyyyMMdd-HHmmss}");
        if (Directory.Exists(target)) target += "-" + Guid.NewGuid().ToString("N")[..6];
        string blocks = Directory.CreateDirectory(Path.Combine(target, ProjectService.BlocksFolder)).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, ProjectService.BlocksFolder), "*.cs"))
            File.Copy(file, Path.Combine(blocks, Path.GetFileName(file)));
        string project = Path.Combine(target, name);
        File.Copy(Path.Combine(root, name), project);
        return project;
    }
}
