using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services.Devices;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.Services;

public sealed record ProjectBuild(IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<CompileDiagnostic> Diagnostics,
    DeploymentBundle? Bundle)
{
    public bool Success => Bundle != null;
    internal IReadOnlyList<CompileSourceFile> Blocks { get; init; } = [];
    internal string? ProjectSnapshot { get; init; }
    internal bool MatchesDisk(DbiProject project) => Blocks.Count == project.Blocks.Count && Blocks.All(source =>
        ProjectService.TryResolveBlock(project, source.Path, out string file) && File.Exists(file) &&
        new FileInfo(file).Length <= ProjectService.MaxSourceBytes && File.ReadAllText(file) == source.Text);
}

/// <summary>Đường build duy nhất cho Studio và CLI. Mã, bảng tag và cấu hình được chụp cùng lúc.</summary>
public sealed class ProjectBuildService(IProjectCompiler compiler, IoCodeGenerator generator)
{
    // Cùng một phép kiểm tra địa chỉ và vùng ghi cho Build, nạp và xem trước CSV.
    internal static (List<DeviceSpec> Devices, List<TagRoute> Routes) ValidateIo(DbiProject project,
        IoCodeGenerator generator, List<ValidationIssue> errors)
    {
        void Error(string text) => errors.Add(new(IssueSeverity.Error, text));
        if (project.Devices.Any(d => d.Settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != d.Settings.Count))
            Error("Thông số thiết bị trùng tên. Kiểm tra chữ hoa, chữ thường.");
        if (errors.Any(e => e.Severity == IssueSeverity.Error)) return ([], []);

        var devices = project.Devices.Select(d => new DeviceSpec(d.Name, d.DriverType,
            new Dictionary<string, string>(d.Settings, StringComparer.OrdinalIgnoreCase))).ToList();
        foreach (var device in devices)
        {
            if (DriverCatalog.Find(device.DriverType) is null) Error($"Không có driver '{device.DriverType}' cho '{device.Name}'.");
        }

        // Memory cần được công bố cho Watch/Force và Write. Bảng định tuyến phía Runtime
        // không bao giờ phân phối những tag này cho adapter.
        var routes = generator.ExportRoutes(project, includeMemory: true).ToList();
        foreach (string issue in DeviceRules.Validate(devices, routes)) Error(issue);
        return (devices, routes);
    }

    public async Task<ProjectBuild> BuildAsync(DbiProject project, CancellationToken ct = default)
    {
        var errors = new List<ValidationIssue>(ProjectValidator.Validate(project));
        void Error(string text) => errors.Add(new(IssueSeverity.Error, text));

        if (string.IsNullOrWhiteSpace(project.Name) || project.Name.Length > 200) Error("Tên dự án phải có 1–200 ký tự.");
        var settings = project.Runtime.ToSettings();
        if (settings.Validate() is { } invalid) Error(invalid);
        if (!string.Equals(project.Runtime.TransportType, "NamedPipe", StringComparison.OrdinalIgnoreCase)
            || !new RuntimeConnectionTarget(Host: project.Runtime.Host).IsLocal)
            Error("Phiên bản này chỉ điều khiển Runtime qua Named Pipe cục bộ.");

        var (devices, routes) = ValidateIo(project, generator, errors);
        if (errors.Any(e => e.Severity == IssueSeverity.Error)) return new(errors, [], null);

        string name = project.Name;
        string projectSnapshot = ProjectService.Snapshot(project);
        var sources = new List<CompileSourceFile>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var block in project.Blocks)
        {
            if (!ProjectService.TryResolveBlock(project, block.FileName, out string path))
                Error($"Đường dẫn khối không hợp lệ · {block.FileName}.");
            else if (!paths.Add(path)) Error($"Khai báo trùng tệp khối · {block.FileName}.");
            else if (!File.Exists(path)) Error($"Không tìm thấy tệp khối · {block.FileName}.");
            else if (new FileInfo(path).Length > ProjectService.MaxSourceBytes) Error($"Khối vượt quá 4 MiB · {block.FileName}.");
            else sources.Add(new(block.FileName, File.ReadAllText(path)));
        }
        if (errors.Any(e => e.Severity == IssueSeverity.Error)) return new(errors, [], null);

        // Không tin nội dung Generated/ trên đĩa. Sinh lại từ metadata đã kiểm tra.
        var blocks = sources.ToArray();
        sources.Add(new("Generated/IO.g.cs", generator.Generate(project)));
        var build = await compiler.CompileAsync(
            new CompileRequest(sources, "DBI.UserProgram", CompileOptimizationLevel.Release,
                project.Blocks.Single(b => b.Kind == BlockKind.Main).FileName), ct).ConfigureAwait(false);
        if (!build.Success || build.AssemblyBytes is null) return new(errors, build.Diagnostics, null);
        var program = new DeployRequest(build.AssemblyBytes, routes, devices, Settings: settings,
            ProjectName: name, StartAfterDeploy: false);
        var result = new ProjectBuild(errors, build.Diagnostics, DeploymentBundle.Create(program))
        {
            Blocks = blocks,
            ProjectSnapshot = projectSnapshot
        };
        if (!result.MatchesDisk(project))
        {
            Error("Tệp khối vừa bị sửa khi đang build. Hãy kiểm tra và build lại.");
            return new(errors, build.Diagnostics, null);
        }
        return result;
    }
}
