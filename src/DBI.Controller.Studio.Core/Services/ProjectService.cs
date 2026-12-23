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
            throw new IOException("The .dbiproj file was modified outside Studio. Save your pending work and reopen the project.");
    }

    internal static string Snapshot(DbiProject project)
    {
        string json = JsonSerializer.Serialize(project, JsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaxProjectBytes)
            throw new IOException("Project file exceeds 16 MiB.");
        return json;
    }

    internal static DbiProject FromSnapshot(string json) =>
        JsonSerializer.Deserialize<DbiProject>(json, JsonOptions) ?? throw new InvalidDataException("Project data is missing.");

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
            return ProjectLoadResult.Failed("Project name cannot be empty.");

        if (name.Length > 120 || name != name.Trim() || name.EndsWith('.') || IsReservedFile(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return ProjectLoadResult.Failed($"Project name '{name}' contains invalid filename characters.");

        directory = Path.GetFullPath(directory);
        string projectPath = Path.Combine(directory, name + ProjectFileExtension);
        if (File.Exists(Path.Combine(directory, BlocksFolder, "Main.cs")))
            return ProjectLoadResult.Failed("Folder already contains Blocks/Main.cs. Choose a different folder.");

        if (File.Exists(projectPath))
            return ProjectLoadResult.Failed($"A project already exists at '{projectPath}'.");

        if (new FileInfo(projectPath).LinkTarget != null ||
            new[] { BlocksFolder, GeneratedFolder, StudioFolder }.Any(folder =>
                new DirectoryInfo(Path.Combine(directory, folder)).LinkTarget != null))
            return ProjectLoadResult.Failed("Cannot create a project inside a symbolic-linked subfolder.");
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
                    Comment = "Main block — invoked by Runtime every scan cycle"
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
            return ProjectLoadResult.Failed($"Project file not found: '{projectFilePath}'.");

        var file = new FileInfo(projectFilePath);
        if (file.Length > MaxProjectBytes || file.LinkTarget != null ||
            !file.Extension.Equals(ProjectFileExtension, StringComparison.OrdinalIgnoreCase))
            return ProjectLoadResult.Failed("Project file must be a regular .dbiproj file no larger than 16 MiB.");
        string json = File.ReadAllText(file.FullName);
        DbiProject? project;
        try
        {
            // DBI.Studio HMI có cùng phần mở rộng .dbiproj. Không nhận nhầm rồi ghi mất màn hình.
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schemaVersion", out _) ||
                !root.TryGetProperty("blocks", out _) || !root.TryGetProperty("name", out _))
                return ProjectLoadResult.Failed("This is not a DBI.SoftPLC project. Check the .dbiproj format and C# blocks.");
            project = JsonSerializer.Deserialize<DbiProject>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return ProjectLoadResult.Failed($"Corrupted project file; failed to parse JSON: {ex.Message}");
        }

        if (project is null)
            return ProjectLoadResult.Failed("Project file is empty.");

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
            return ProjectLoadResult.Failed("Invalid project structure. Check device list, tags, and Blocks/*.cs files.");
        foreach (var device in project.Devices)
            device.Settings = new(device.Settings, StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { BlocksFolder, GeneratedFolder, StudioFolder })
        {
            var output = new DirectoryInfo(Path.Combine(project.ProjectDirectory, name));
            if (output.LinkTarget is not null) return ProjectLoadResult.Failed($"Folder '{name}' must not be a symbolic link.");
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
                $"Unable to parse schemaVersion '{schemaVersion}'. The file may be corrupted.");
        }

        TryParseMajor(DbiProject.CurrentSchemaVersion, out int studioMajor);

        if (fileMajor > studioMajor)
        {
            return new ValidationIssue(IssueSeverity.Error,
                $"Project uses schema {schemaVersion}, but this Studio only supports up to " +
                $"{DbiProject.CurrentSchemaVersion}. Please update DBI.Studio and reopen.");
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
                    $"Block '{block.Name}' references '{block.FileName}', which does not exist. " +
                    "Remove the block from the project or recreate it from a template.", block.Name));
            }
        }

        string blocksDir = Path.Combine(root, BlocksFolder);
        if (Directory.Exists(blocksDir))
        {
            foreach (string file in Directory.EnumerateFiles(blocksDir, "*.cs", SearchOption.TopDirectoryOnly))
            {
                if (declared.Contains(Path.GetFullPath(file))) continue;

                issues.Add(new ValidationIssue(IssueSeverity.Warning,
                    $"File '{BlocksFolder}/{Path.GetFileName(file)}' exists in the folder but is not declared " +
                    "in the project. Add it to the project?", Path.GetFileNameWithoutExtension(file)));
            }
        }

        return issues;
    }

    // ── Save ─────────────────────────────────────────────────────────────────────

    /// <summary>Ghi <c>.dbiproj</c> của project đang mở. Ghi atomic.</summary>
    public void Save()
    {
        if (Current is null)
            throw new InvalidOperationException("No project is open.");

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
            throw new InvalidOperationException("No project is open.");

        string newRoot = Path.GetDirectoryName(Path.GetFullPath(newProjectFilePath))
            ?? throw new ArgumentException("Invalid path.", nameof(newProjectFilePath));

        string oldRoot = Current.ProjectDirectory;

        if (!Path.GetExtension(newProjectFilePath).Equals(ProjectFileExtension, StringComparison.OrdinalIgnoreCase)
            || File.Exists(newProjectFilePath) || File.Exists(Path.Combine(newRoot, ".gitignore"))
            || new[] { BlocksFolder, GeneratedFolder }.Any(folder => Directory.Exists(Path.Combine(newRoot, folder))))
            throw new IOException("Select a new folder for the copied .dbiproj project.");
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
            throw new InvalidOperationException("No project is open.");

        ArgumentNullException.ThrowIfNull(block);

        foreach (var candidate in Current.Blocks)
            candidate.Kind = candidate == block ? BlockKind.Main : candidate.Kind == BlockKind.Main ? BlockKind.FunctionBlock : candidate.Kind;

        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public CodeBlock AttachExistingBlock(string absolutePath)
    {
        if (Current is null)
            throw new InvalidOperationException("No project is open.");

        string relativePath = Path.GetRelativePath(Current.ProjectDirectory, absolutePath)
            .Replace(Path.DirectorySeparatorChar, '/');
        if (!TryResolveBlock(Current, relativePath, out _))
            throw new InvalidOperationException("Block must be a .cs file inside Blocks/.");
        if (!File.Exists(absolutePath) || new FileInfo(absolutePath).Length > MaxSourceBytes)
            throw new IOException("Block file does not exist or exceeds size limit.");
        string name = Path.GetFileNameWithoutExtension(absolutePath);
        if (Current.Blocks.Any(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Block already exists in the project.");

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
            throw new InvalidOperationException("No project is open.");

        string candidate = name.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Tag table name cannot be empty.");

        if (Current.TagTables.Any(t => t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"A tag table named '{candidate}' already exists.");

        Current.TagTables.Add(new TagTable { Name = candidate });
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult RenameTagTable(TagTable table, string newName)
    {
        if (Current is null)
            throw new InvalidOperationException("No project is open.");

        string candidate = newName.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Tag table name cannot be empty.");

        if (Current.TagTables.Any(t => !ReferenceEquals(t, table) &&
                                       t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"A tag table named '{candidate}' already exists.");

        table.Name = candidate;
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult DeleteTagTable(TagTable table)
    {
        if (Current is null)
            throw new InvalidOperationException("No project is open.");

        if (string.Equals(table.Name, "Default Tag Table", StringComparison.OrdinalIgnoreCase))
            return ProjectLoadResult.Failed("Cannot delete the Default Tag Table.");

        Current.TagTables.Remove(table);
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult AddDevice(string name, string driverType)
    {
        if (Current is null) throw new InvalidOperationException("No project is open.");
        if (!ProjectValidator.IsValidCSharpIdentifier(name.Trim()))
            return ProjectLoadResult.Failed($"Device name '{name}' is invalid.");
        if (Current.Devices.Any(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"A device named '{name.Trim()}' already exists.");
        try { Current.Devices.Add(Devices.DriverCatalog.CreateDefault(driverType, name.Trim())); }
        catch (ArgumentException ex) { return ProjectLoadResult.Failed(ex.Message); }
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult RenameDevice(DeviceConfig device, string newName)
    {
        if (Current is null) throw new InvalidOperationException("No project is open.");
        string candidate = newName.Trim();
        if (!ProjectValidator.IsValidCSharpIdentifier(candidate)) return ProjectLoadResult.Failed($"Device name '{candidate}' is invalid.");
        if (Current.Devices.Any(d => !ReferenceEquals(d, device) && d.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"A device named '{candidate}' already exists.");
        foreach (var tag in Current.AllTags().Where(t => t.Device.Equals(device.Name, StringComparison.OrdinalIgnoreCase))) tag.Device = candidate;
        device.Name = candidate;
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult DeleteDevice(DeviceConfig device)
    {
        if (Current is null) throw new InvalidOperationException("No project is open.");
        var usages = Current.AllTags().Where(t => t.Device.Equals(device.Name, StringComparison.OrdinalIgnoreCase)).Select(t => t.Name).ToList();
        if (usages.Count > 0) return ProjectLoadResult.Failed($"Cannot delete device '{device.Name}'; currently used by: {string.Join(", ", usages)}.");
        Current.Devices.Remove(device);
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    // ── Watch tables (phase-10) ──────────────────────────────────────────────────

    public ProjectLoadResult AddWatchTable(string name)
    {
        if (Current is null) throw new InvalidOperationException("No project is open.");

        string candidate = name.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Watch table name cannot be empty.");

        if (Current.WatchTables.Any(t => t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"A watch table named '{candidate}' already exists.");

        Current.WatchTables.Add(new WatchTable { Name = candidate });
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult RenameWatchTable(WatchTable table, string newName)
    {
        if (Current is null) throw new InvalidOperationException("No project is open.");

        string candidate = newName.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
            return ProjectLoadResult.Failed("Watch table name cannot be empty.");

        if (Current.WatchTables.Any(t => !ReferenceEquals(t, table) &&
                                         t.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            return ProjectLoadResult.Failed($"A watch table named '{candidate}' already exists.");

        table.Name = candidate;
        Current.IsDirty = true;
        return new ProjectLoadResult(Current, Array.Empty<ValidationIssue>());
    }

    public ProjectLoadResult DeleteWatchTable(WatchTable table)
    {
        if (Current is null) throw new InvalidOperationException("No project is open.");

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
            ?? throw new InvalidOperationException($"Invalid project path: '{path}'.");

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
                $"Block name '{candidate}' is invalid. Name must be a valid C# identifier.",
                candidate);
        }

        if (project.Blocks.Any(b => !ReferenceEquals(b, currentBlock) &&
                                    b.Name.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
        {
            return new ValidationIssue(IssueSeverity.Error, $"A block named '{candidate}' already exists.", candidate);
        }

        if (kind == BlockKind.Main &&
            project.Blocks.Any(b => !ReferenceEquals(b, currentBlock) && b.Kind == BlockKind.Main))
        {
            return new ValidationIssue(
                IssueSeverity.Error,
                "Project already has a Main block. Cannot create a second Main block.",
                candidate);
        }

        return null;
    }

    internal static bool IsReservedFile(string name) =>
        RuntimeInventory.IsReservedFile(name);
}
