using DBI.Controller.Protocol;
using System.Text.Json;
using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services;

/// <summary>Kết quả mở/tạo project. <see cref="Project"/> là <c>null</c> khi thất bại.</summary>
public record ProjectLoadResult(DbiProject? Project, IReadOnlyList<ValidationIssue> Issues)
{
    public bool Success => Project is not null;

    public static ProjectLoadResult Failed(string message) =>
        new(null, new[] { new ValidationIssue(IssueSeverity.Error, message) });
}

/// <summary>
/// Tạo / mở / lưu project trên đĩa.
/// </summary>
/// <remarks>
/// Bố cục Git-friendly (Constraint C-7):
/// <code>
/// MyMachine/
/// ├── MyMachine.dbiproj     ← JSON có indent
/// ├── Blocks/*.cs           ← file .cs thật
/// ├── Generated/IO.g.cs     ← phase-06 sinh
/// └── .dbistudio/           ← layout AvalonDock, không commit
/// </code>
/// </remarks>
public partial class ProjectService
{
    public const string ProjectFileExtension = ".dbiproj";
    public const string BlocksFolder = "Blocks";
    public const string GeneratedFolder = "Generated";
    public const string StudioFolder = ".dbistudio";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        // Không escape ký tự Unicode — comment tiếng Việt phải đọc được trong Git diff.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly RecentProjectsService _recent;
    private string? _diskJson;
    internal const int MaxProjectBytes = 16 * 1024 * 1024;
    internal const int MaxSourceBytes = 4 * 1024 * 1024;

    public bool HasExternalChanges => Current is { } project &&
        (_diskJson == null || !File.Exists(project.ProjectFilePath) ||
         new FileInfo(project.ProjectFilePath).LinkTarget != null ||
         new FileInfo(project.ProjectFilePath).Length > MaxProjectBytes ||
         File.ReadAllText(project.ProjectFilePath) != _diskJson);

    public void RequireUnchangedProject()
    {
        if (HasExternalChanges)
            throw new IOException("Tệp .dbiproj đã thay đổi bên ngoài Studio. Hãy giữ lại phần đang sửa rồi mở lại dự án.");
    }

    internal static string Snapshot(DbiProject project)
    {
        string json = JsonSerializer.Serialize(project, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxProjectBytes)
            throw new IOException("Tệp dự án vượt quá 16 MiB.");
        return json;
    }

    internal static DbiProject FromSnapshot(string json) =>
        JsonSerializer.Deserialize<DbiProject>(json, JsonOptions) ?? throw new InvalidDataException("Thiếu dữ liệu dự án.");

    internal void CheckDirty()
    {
        if (Current != null && _diskJson != null)
            Current.IsDirty = JsonSerializer.Serialize(Current, JsonOptions) !=
                JsonSerializer.Serialize(JsonSerializer.Deserialize<DbiProject>(_diskJson, JsonOptions), JsonOptions);
    }

    public ProjectService(RecentProjectsService? recentProjects = null)
    {
        _recent = recentProjects ?? new RecentProjectsService();
    }

    public DbiProject? Current { get; private set; }

    public RecentProjectsService RecentProjects => _recent;

    /// <summary>Phát khi project đang mở thay đổi (mở, tạo, đóng).</summary>
    public event EventHandler<DbiProject?>? CurrentChanged;

    // ── New ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tạo cây thư mục project mới kèm <c>Blocks/Main.cs</c> và <c>.gitignore</c>.
    /// </summary>
    /// <param name="directory">Thư mục gốc của project. Tạo mới nếu chưa có.</param>
    /// <param name="name">Tên project — cũng là tên tệp <c>.dbiproj</c>.</param>
    public ProjectLoadResult CreateNew(string directory, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return ProjectLoadResult.Failed("Tên project không được để trống.");

        if (name.Length > 120 || name != name.Trim() || name.EndsWith('.') || IsReservedFile(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return ProjectLoadResult.Failed($"Tên project '{name}' chứa ký tự không dùng được cho tên tệp.");

        directory = Path.GetFullPath(directory);
        string projectPath = Path.Combine(directory, name + ProjectFileExtension);
        if (File.Exists(Path.Combine(directory, BlocksFolder, "Main.cs")))
            return ProjectLoadResult.Failed("Thư mục đã có Blocks/Main.cs. Hãy chọn thư mục khác.");

        if (File.Exists(projectPath))
            return ProjectLoadResult.Failed($"Đã có project tại '{projectPath}'.");

        if (new FileInfo(projectPath).LinkTarget != null ||
            new[] { BlocksFolder, GeneratedFolder, StudioFolder }.Any(folder =>
                new DirectoryInfo(Path.Combine(directory, folder)).LinkTarget != null))
            return ProjectLoadResult.Failed("Không tạo dự án trong thư mục con liên kết.");
        Directory.CreateDirectory(Path.Combine(directory, BlocksFolder));
        Directory.CreateDirectory(Path.Combine(directory, GeneratedFolder));

        var project = new DbiProject
        {
            Name = name,
            ProjectFilePath = projectPath,
            Blocks =
            {
                new CodeBlock
                {
                    Name = "Main",
                    Kind = BlockKind.Main,
                    FileName = $"{BlocksFolder}/Main.cs",
                    Comment = "Khối chính — Runtime gọi mỗi chu kỳ quét"
                }
            },
            TagTables = { new TagTable() }
        };

        Protocol.AtomicFile.WriteText(Path.Combine(directory, BlocksFolder, "Main.cs"), BlockTemplates.Main(), overwrite: false);

        string gitIgnorePath = Path.Combine(directory, ".gitignore");
        if (!File.Exists(gitIgnorePath))
            Protocol.AtomicFile.WriteText(gitIgnorePath, BlockTemplates.GitIgnore, overwrite: false);

        WriteProjectFile(project, create: true);

        SetCurrent(project);
        _recent.Add(projectPath);

        return new ProjectLoadResult(project, Array.Empty<ValidationIssue>());
    }

    // ── Open ─────────────────────────────────────────────────────────────────────

    public ProjectLoadResult Open(string projectFilePath, bool remember = true)
    {
        if (!File.Exists(projectFilePath))
            return ProjectLoadResult.Failed($"Không tìm thấy tệp project: '{projectFilePath}'.");

        var file = new FileInfo(projectFilePath);
        if (file.Length > MaxProjectBytes || file.LinkTarget != null ||
            !file.Extension.Equals(ProjectFileExtension, StringComparison.OrdinalIgnoreCase))
            return ProjectLoadResult.Failed("Tệp dự án phải là .dbiproj không liên kết và không quá 16 MiB.");
        string json = File.ReadAllText(file.FullName);
        DbiProject? project;
        try
        {
            // DBI.Studio HMI có cùng phần mở rộng .dbiproj. Không nhận nhầm rồi ghi mất màn hình.
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out _) ||
                !root.TryGetProperty("blocks", out _) || !root.TryGetProperty("name", out _))
                return ProjectLoadResult.Failed("Đây không phải dự án DBI.SoftPLC. Kiểm tra định dạng .dbiproj và các khối C#.");
            project = JsonSerializer.Deserialize<DbiProject>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ProjectLoadResult.Failed($"Tệp project hỏng, không đọc được JSON: {ex.Message}");
        }

        if (project is null)
            return ProjectLoadResult.Failed("Tệp project rỗng.");

        var schemaIssue = CheckSchemaVersion(project.SchemaVersion);
        if (schemaIssue is not null)
            return new ProjectLoadResult(null, new[] { schemaIssue });

        project.ProjectFilePath = Path.GetFullPath(projectFilePath);
        project.IsDirty = false;
        if (project.Runtime?.Host is null || project.Runtime.PipeName is null || project.Runtime.TransportType is null || project.Blocks is null || project.TagTables is null ||
            project.Devices is null || project.WatchTables is null || project.Name is null ||
            project.Devices.Any(d => d?.Settings is null || d.Name is null || d.DriverType is null ||
                d.Settings.Any(x => string.IsNullOrWhiteSpace(x.Key) || x.Value is null) ||
                d.Settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != d.Settings.Count) ||
            project.TagTables.Any(t => t?.Name == null || t.Tags is null ||
                t.Tags.Any(tag => tag?.Name is null || tag.Device is null || tag.Address is null ||
                    !Enum.IsDefined(tag.DataType) || !Enum.IsDefined(tag.Direction))) ||
            project.WatchTables.Any(t => t?.Name == null || t.TagNames is null || t.TagNames.Any(string.IsNullOrWhiteSpace)) ||
            project.Blocks.Any(b => b?.Name is null || !Enum.IsDefined(b.Kind) ||
                !TryResolveBlock(project, b.FileName, out var path) || File.Exists(path) && new FileInfo(path).Length > MaxSourceBytes))
            return ProjectLoadResult.Failed("Cấu trúc dự án không hợp lệ. Kiểm tra danh sách thiết bị, tag và tệp Blocks/*.cs.");
        foreach (var device in project.Devices)
            device.Settings = new(device.Settings, StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { BlocksFolder, GeneratedFolder, StudioFolder })
        {
            var output = new DirectoryInfo(Path.Combine(project.ProjectDirectory, name));
            if (output.LinkTarget is not null) return ProjectLoadResult.Failed($"Thư mục '{name}' không được là liên kết.");
        }

        var issues = new List<ValidationIssue>();
        issues.AddRange(CheckBlockFiles(project));
        issues.AddRange(ProjectValidator.Validate(project));

        _diskJson = json;
        SetCurrent(project);
        if (remember) _recent.Add(project.ProjectFilePath);

        return new ProjectLoadResult(project, issues);
    }

    /// <summary>
    /// Từ chối mở project có schema major cao hơn Studio — mở ra sẽ mất dữ liệu của các trường
    /// Studio chưa biết. Major thấp hơn thì đọc được (tương thích ngược).
    /// </summary>
    private static ValidationIssue? CheckSchemaVersion(string? schemaVersion)
    {
        if (!TryParseMajor(schemaVersion, out int fileMajor))
        {
            return new ValidationIssue(IssueSeverity.Error,
                $"Không đọc được schemaVersion '{schemaVersion}'. Tệp có thể đã hỏng.");
        }

        TryParseMajor(DbiProject.CurrentSchemaVersion, out int studioMajor);

        if (fileMajor > studioMajor)
        {
            return new ValidationIssue(IssueSeverity.Error,
                $"Project dùng schema {schemaVersion}, Studio này chỉ hỗ trợ tới " +
                $"{DbiProject.CurrentSchemaVersion}. Hãy cập nhật DBI.Studio rồi mở lại.");
        }

        return null;
    }

    private static bool TryParseMajor(string? version, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(version)) return false;

        string head = version.Split('.')[0];
        return int.TryParse(head, out major) && major >= 0;
    }

    /// <summary>
    /// Đối chiếu khối khai trong <c>.dbiproj</c> với file <c>.cs</c> thật trên đĩa — hai chiều.
    /// </summary>
    internal static bool TryResolveBlock(DbiProject project, string? relative, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(relative)) return false;
        var parts = relative.Replace('\\', '/').Split('/');
        if (parts.Length != 2 || !parts[0].Equals(BlocksFolder, StringComparison.OrdinalIgnoreCase)
            || IsReservedFile(parts[1]) || parts[1].Length <= 3 || !parts[1].EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || parts[1].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        var blocks = new DirectoryInfo(Path.Combine(project.ProjectDirectory, BlocksFolder));
        path = Path.Combine(blocks.FullName, parts[1]);
        return blocks.LinkTarget is null && new FileInfo(path).LinkTarget is null;
    }

    private static List<ValidationIssue> CheckBlockFiles(DbiProject project)
    {
        var issues = new List<ValidationIssue>();
        string root = project.ProjectDirectory;

        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var block in project.Blocks)
        {
            string full = Path.Combine(root, block.FileName.Replace('/', Path.DirectorySeparatorChar));
            declared.Add(Path.GetFullPath(full));

            if (!File.Exists(full))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Warning,
                    $"Khối '{block.Name}' khai báo tệp '{block.FileName}' nhưng tệp không tồn tại. " +
                    "Hãy xoá khối khỏi project, hoặc tạo lại từ mẫu.", block.Name));
            }
        }

        string blocksDir = Path.Combine(root, BlocksFolder);
        if (Directory.Exists(blocksDir))
        {
            foreach (string file in Directory.EnumerateFiles(blocksDir, "*.cs", SearchOption.TopDirectoryOnly))
            {
                if (declared.Contains(Path.GetFullPath(file))) continue;

                issues.Add(new ValidationIssue(IssueSeverity.Warning,
                    $"Tệp '{BlocksFolder}/{Path.GetFileName(file)}' có trong thư mục nhưng chưa khai " +
                    "trong project. Thêm vào project?", Path.GetFileNameWithoutExtension(file)));
            }
        }

        return issues;
    }

    // ── Save ─────────────────────────────────────────────────────────────────────

    /// <summary>Ghi <c>.dbiproj</c> của project đang mở. Ghi atomic.</summary>
    public void Save()
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        WriteProjectFile(Current);
        Current.IsDirty = false;
        _recent.Add(Current.ProjectFilePath);
    }

    /// <summary>
    /// Lưu project sang vị trí mới, copy toàn bộ <c>Blocks/</c> và <c>Generated/</c>.
    /// Project đang mở chuyển sang trỏ vị trí mới.
    /// </summary>
    public void SaveAs(string newProjectFilePath)
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        string newRoot = Path.GetDirectoryName(Path.GetFullPath(newProjectFilePath))
            ?? throw new ArgumentException("Đường dẫn không hợp lệ.", nameof(newProjectFilePath));

        string oldRoot = Current.ProjectDirectory;

        if (!Path.GetExtension(newProjectFilePath).Equals(ProjectFileExtension, StringComparison.OrdinalIgnoreCase)
            || File.Exists(newProjectFilePath) || File.Exists(Path.Combine(newRoot, ".gitignore"))
            || new[] { BlocksFolder, GeneratedFolder }.Any(folder => Directory.Exists(Path.Combine(newRoot, folder))))
            throw new IOException("Hãy chọn một thư mục mới cho bản sao .dbiproj.");
        RequireUnchangedProject();
        Directory.CreateDirectory(newRoot);

        foreach (string folder in new[] { BlocksFolder, GeneratedFolder })
        {
            CopyDirectory(Path.Combine(oldRoot, folder), Path.Combine(newRoot, folder));
        }

        string gitIgnore = Path.Combine(oldRoot, ".gitignore");
        if (File.Exists(gitIgnore))
            File.Copy(gitIgnore, Path.Combine(newRoot, ".gitignore"));

        var oldPath = Current.ProjectFilePath;
        var oldName = Current.Name;
        try
        {
            Current.ProjectFilePath = Path.GetFullPath(newProjectFilePath);
            Current.Name = Path.GetFileNameWithoutExtension(newProjectFilePath);
            WriteProjectFile(Current, create: true);
        }
        catch
        {
            Current.Name = oldName;
            Current.ProjectFilePath = oldPath;
            throw;
        }
        Current.IsDirty = false;
        _recent.Add(Current.ProjectFilePath);
    }

    // ── Block operations ────────────────────────────────────────────────────────

    public ProjectLoadResult SetMainBlock(CodeBlock block)
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        ArgumentNullException.ThrowIfNull(block);

        foreach (var candidate in Current.Blocks)
            candidate.Kind = candidate == block ? BlockKind.Main : candidate.Kind == BlockKind.Main ? BlockKind.FunctionBlock : candidate.Kind;

        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public CodeBlock AttachExistingBlock(string absolutePath)
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        string relativePath = Path.GetRelativePath(Current.ProjectDirectory, absolutePath)
            .Replace(Path.DirectorySeparatorChar, '/');
        if (!TryResolveBlock(Current, relativePath, out _))
            throw new InvalidOperationException("Khối phải là tệp .cs bên trong Blocks.");
        if (!File.Exists(absolutePath) || new FileInfo(absolutePath).Length > MaxSourceBytes)
            throw new IOException("Tệp khối không tồn tại hoặc quá lớn.");
        string name = Path.GetFileNameWithoutExtension(absolutePath);
        if (Current.Blocks.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Khối đã tồn tại trong dự án.");

        var block = new CodeBlock
        {
            Name = name,
            Kind = name.Equals("Main", StringComparison.OrdinalIgnoreCase) &&
                   Current.Blocks.All(b => b.Kind != BlockKind.Main)
                ? BlockKind.Main
                : BlockKind.FunctionBlock,
            FileName = relativePath
        };

        Current.Blocks.Add(block);
        Current.IsDirty = true;
        return block;
    }

    public ProjectLoadResult AddTagTable(string name)
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        string candidate = name.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Tên tag table không được để trống.");

        if (Current.TagTables.Any(t => t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"Đã có tag table tên '{candidate}'.");

        Current.TagTables.Add(new TagTable { Name = candidate });
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult RenameTagTable(TagTable table, string newName)
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        string candidate = newName.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Tên tag table không được để trống.");

        if (Current.TagTables.Any(t => !ReferenceEquals(t, table) &&
                                       t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"Đã có tag table tên '{candidate}'.");

        table.Name = candidate;
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult DeleteTagTable(TagTable table)
    {
        if (Current is null)
            throw new InvalidOperationException("Chưa mở project nào.");

        if (string.Equals(table.Name, "Default Tag Table", StringComparison.OrdinalIgnoreCase))
            return ProjectLoadResult.Failed("Không xoá được Default Tag Table.");

        Current.TagTables.Remove(table);
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult AddDevice(string name, string driverType)
    {
        if (Current is null) throw new InvalidOperationException("Chưa mở project nào.");
        if (!ProjectValidator.IsValidCSharpIdentifier(name.Trim()))
            return ProjectLoadResult.Failed($"Tên device '{name}' không hợp lệ.");
        if (Current.Devices.Any(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"Đã có device tên '{name.Trim()}'.");
        try { Current.Devices.Add(Devices.DriverCatalog.CreateDefault(driverType, name.Trim())); }
        catch (ArgumentException ex) { return ProjectLoadResult.Failed(ex.Message); }
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult RenameDevice(DeviceConfig device, string newName)
    {
        if (Current is null) throw new InvalidOperationException("Chưa mở project nào.");
        string candidate = newName.Trim();
        if (!ProjectValidator.IsValidCSharpIdentifier(candidate)) return ProjectLoadResult.Failed($"Tên device '{candidate}' không hợp lệ.");
        if (Current.Devices.Any(d => !ReferenceEquals(d, device) && d.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"Đã có device tên '{candidate}'.");
        foreach (var tag in Current.AllTags().Where(t => t.Device.Equals(device.Name, StringComparison.OrdinalIgnoreCase))) tag.Device = candidate;
        device.Name = candidate;
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult DeleteDevice(DeviceConfig device)
    {
        if (Current is null) throw new InvalidOperationException("Chưa mở project nào.");
        var usages = Current.AllTags().Where(t => t.Device.Equals(device.Name, StringComparison.OrdinalIgnoreCase)).Select(t => t.Name).ToList();
        if (usages.Count > 0) return ProjectLoadResult.Failed($"Không thể xoá device '{device.Name}'; đang được dùng bởi: {string.Join(", ", usages)}.");
        Current.Devices.Remove(device);
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    // ── Watch tables (phase-10) ──────────────────────────────────────────────────

    public ProjectLoadResult AddWatchTable(string name)
    {
        if (Current is null) throw new InvalidOperationException("Chưa mở project nào.");

        string candidate = name.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Tên watch table không được để trống.");

        if (Current.WatchTables.Any(t => t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"Đã có watch table tên '{candidate}'.");

        Current.WatchTables.Add(new WatchTable { Name = candidate });
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult RenameWatchTable(WatchTable table, string newName)
    {
        if (Current is null) throw new InvalidOperationException("Chưa mở project nào.");

        string candidate = newName.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Tên watch table không được để trống.");

        if (Current.WatchTables.Any(t => !ReferenceEquals(t, table) &&
                                         t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"Đã có watch table tên '{candidate}'.");

        table.Name = candidate;
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult DeleteWatchTable(WatchTable table)
    {
        if (Current is null) throw new InvalidOperationException("Chưa mở project nào.");

        Current.WatchTables.Remove(table);
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (!Directory.Exists(source)) return;

        Directory.CreateDirectory(destination);

        foreach (string file in Directory.EnumerateFiles(source, "*", new EnumerationOptions
                 { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
        {
            string relative = Path.GetRelativePath(source, file);
            string target = Path.Combine(destination, relative);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>
    /// Ghi atomic: ra tệp tạm cùng ổ đĩa, flush xuống đĩa, rồi mới thay thế bằng thao tác
    /// nguyên tử của hệ tệp. Kill tiến trình giữa chừng thì <c>.dbiproj</c> cũ vẫn nguyên vẹn —
    /// không bao giờ để lại tệp ghi dở.
    /// </summary>
    private void WriteProjectFile(DbiProject project, bool create = false)
    {
        string path = project.ProjectFilePath;
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new InvalidOperationException($"Đường dẫn project không hợp lệ: '{path}'.");

        Directory.CreateDirectory(directory);

        string json = Snapshot(project);
        if (!create) RequireUnchangedProject();
        if (create || _diskJson != json) Protocol.AtomicFile.WriteText(path, json, overwrite: !create);
        _diskJson = json;
    }

    // ── Close ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Đóng project đang mở. Gọi <see cref="Save"/> trước nếu muốn giữ thay đổi —
    /// lớp UI chịu trách nhiệm hỏi người dùng khi <see cref="DbiProject.IsDirty"/>.
    /// </summary>
    public void Close() => SetCurrent(null);

    private void SetCurrent(DbiProject? project)
    {
        Current = project;
        CurrentChanged?.Invoke(this, project);
    }

    private static ValidationIssue? ValidateNewBlockName(
        DbiProject project,
        string? name,
        BlockKind kind,
        CodeBlock? currentBlock)
    {
        string candidate = name?.Trim() ?? "";

        if (!ProjectValidator.IsValidCSharpIdentifier(candidate) || IsReservedFile(candidate) || candidate.Length > 120 ||
            Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(candidate) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None)
        {
            return new ValidationIssue(
                IssueSeverity.Error,
                $"Tên khối '{candidate}' không hợp lệ. Tên phải là identifier C# hợp lệ.",
                candidate);
        }

        if (project.Blocks.Any(b => !ReferenceEquals(b, currentBlock) &&
                                    b.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
        {
            return new ValidationIssue(IssueSeverity.Error, $"Đã có khối tên '{candidate}'.", candidate);
        }

        if (kind == BlockKind.Main &&
            project.Blocks.Any(b => !ReferenceEquals(b, currentBlock) && b.Kind == BlockKind.Main))
        {
            return new ValidationIssue(
                IssueSeverity.Error,
                "Project đã có khối Main. Không tạo thêm khối Main thứ hai.",
                candidate);
        }

        return null;
    }

    internal static bool IsReservedFile(string name) =>
        RuntimeInventory.IsReservedFile(name);
}
