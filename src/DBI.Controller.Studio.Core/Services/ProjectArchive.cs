using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services;

public sealed record RestoredProject(string ProjectPath, string? Revision, DateTimeOffset CreatedUtc);

/// <summary>Bản sao nguồn độc lập với gói chạy. Chỉ nhận .dbiproj và khối được khai báo.</summary>
public static class ProjectArchive
{
    public const string Extension = ".dbisrc";
    private const string IndexName = "source-manifest.json";
    private const int MaxFiles = 2049;
    private const int MaxIndexBytes = 2 * 1024 * 1024;
    private const long MaxTotalBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        WriteIndented = true
    };

    private sealed record Part(string Path, long Length, string Sha256);
    private sealed record Manifest(int Format, string Project, DateTimeOffset CreatedUtc,
        string StudioVersion, string? Revision, List<Part> Files);

    /// <summary>Cho phép sao lưu cả bản nháp. Chỉ gắn mã chương trình khi có kết quả build khớp.</summary>
    public static Task SaveAsync(DbiProject project, string destination, ProjectBuild? build = null,
        CancellationToken ct = default)
    {
        string projectFile = Path.GetFullPath(project.ProjectFilePath);
        string snapshot = ProjectService.Snapshot(project);
        string target = Path.GetFullPath(destination);
        RequireExtension(target);
        return Task.Run(() =>
        {
            var source = Open(projectFile);
            if (ProjectService.Snapshot(source) != snapshot)
                throw new IOException("Files on disk differ from the open project. Save and verify before backing up.");
            if (build != null && (build.Bundle == null || build.ProjectSnapshot != snapshot || !build.MatchesDisk(source)))
                throw new IOException("Source files changed after Build. Rebuild before archiving this revision.");
            var paths = DeclaredFiles(source);
            string directory = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(directory);
            string pending = Path.Combine(directory, $".dbi-archive-{Guid.NewGuid():N}.tmp");
            try
            {
                var parts = new List<Part>(paths.Count);
                long total = 0;
                using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        foreach (var (key, file) in paths)
                        {
                            ct.ThrowIfCancellationRequested();
                            byte[] bytes = ReadFile(file, key);
                            if ((total += bytes.LongLength) > MaxTotalBytes) throw TooLarge();
                            parts.Add(new(key, bytes.LongLength, Hash(bytes)));
                            WriteEntry(zip, key, bytes);
                        }
                        var manifest = new Manifest(1, Path.GetFileName(projectFile), DateTimeOffset.UtcNow,
                            typeof(ProjectArchive).Assembly.GetName().Version!.ToString(3), build?.Bundle?.Revision, parts);
                        var index = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
                        if (index.Length > MaxIndexBytes) throw TooLarge();
                        WriteEntry(zip, IndexName, index);
                    }
                    output.Flush(flushToDisk: true);
                }
                // Không ghi đè bản sao cũ khi tệp đang được thay đổi bên ngoài Studio.
                foreach (var part in parts)
                {
                    ct.ThrowIfCancellationRequested();
                    if (part.Sha256 != Hash(ReadFile(paths[part.Path], part.Path)))
                        throw new IOException($"File '{part.Path}' changed during archive.");
                }
                if (ProjectService.Snapshot(Open(projectFile)) != snapshot || build?.MatchesDisk(source) == false)
                    throw new IOException("Project changed during archive.");
                ct.ThrowIfCancellationRequested();
                File.Move(pending, target, overwrite: true);
            }
            finally { File.Delete(pending); }
        }, ct);
    }

    /// <summary>Kiểm tra dữ liệu trong thư mục tạm cùng ổ đĩa, sau đó mới đổi tên sang thư mục đích mới.</summary>
    public static Task<RestoredProject> RestoreAsync(string archive, string destination, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            string source = Path.GetFullPath(archive);
            RequireExtension(source);
            var target = new DirectoryInfo(Path.GetFullPath(destination));
            if (target.Parent is not { Exists: true } parent || target.Exists || File.Exists(target.FullName) ||
                target.LinkTarget != null || !ValidLeaf(target.Name))
                throw new IOException("Select a new, non-existent destination folder inside an existing parent directory.");
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is 0 or > MaxTotalBytes + 8 * 1024 * 1024) throw TooLarge();
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            if (zip.Entries.Count is < 2 or > MaxFiles + 1) throw Invalid();
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
                if (!entries.TryAdd(entry.FullName, entry)) throw Invalid();
            if (!entries.Remove(IndexName, out var index) || index.FullName != IndexName) throw Invalid();
            Manifest manifest;
            try { manifest = JsonSerializer.Deserialize<Manifest>(ReadEntry(index, MaxIndexBytes), Json) ?? throw Invalid(); }
            catch (JsonException ex) { throw new InvalidDataException("Unable to read source archive manifest.", ex); }
            if (manifest.Format != 1 || !ProjectName(manifest.Project) || manifest.Files == null ||
                manifest.Files.Count != entries.Count || manifest.Revision != null && !IsHash(manifest.Revision))
                throw Invalid();
            long total = 0;
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in manifest.Files)
            {
                if (part == null || !IsHash(part.Sha256) || string.IsNullOrEmpty(part.Path) ||
                    part.Path != manifest.Project && !BlockName(part.Path) ||
                    !entries.TryGetValue(part.Path, out var entry) || entry.FullName != part.Path ||
                    entry.Length != part.Length || part.Length < 0 || part.Length > Limit(part.Path) ||
                    (total += part.Length) > MaxTotalBytes || !files.Add(part.Path)) throw Invalid();
            }
            if (!files.Contains(manifest.Project)) throw Invalid();

            var stage = parent.CreateSubdirectory($".dbi-restore-{Guid.NewGuid():N}");
            try
            {
                string blocks = stage.CreateSubdirectory(ProjectService.BlocksFolder).FullName;
                foreach (var part in manifest.Files)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] content = ReadEntry(entries[part.Path], Limit(part.Path));
                    if (Hash(content) != part.Sha256)
                        throw new InvalidDataException($"File '{part.Path}' failed SHA-256 verification in the archive.");
                    string path = part.Path == manifest.Project ? Path.Combine(stage.FullName, manifest.Project)
                        : Path.Combine(blocks, Path.GetFileName(part.Path));
                    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(content);
                    file.Flush(flushToDisk: true);
                }
                var project = Open(Path.Combine(stage.FullName, manifest.Project));
                if (!files.SetEquals(DeclaredFiles(project).Keys)) throw Invalid();
                AtomicFile.WriteText(Path.Combine(stage.FullName, ".gitignore"), BlockTemplates.GitIgnore, overwrite: false);
                ct.ThrowIfCancellationRequested();
                Directory.Move(stage.FullName, target.FullName);
                return new RestoredProject(Path.Combine(target.FullName, manifest.Project), manifest.Revision, manifest.CreatedUtc);
            }
            finally
            {
                if (Directory.Exists(stage.FullName)) stage.Delete(recursive: true);
            }
        }, ct);

    private static Dictionary<string, string> DeclaredFiles(DbiProject project)
    {
        string name = Path.GetFileName(project.ProjectFilePath);
        if (!ProjectName(name) || project.Blocks.Count >= MaxFiles) throw Invalid();
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [name] = project.ProjectFilePath };
        foreach (var block in project.Blocks)
        {
            if (!ProjectService.TryResolveBlock(project, block.FileName, out string path))
                throw new InvalidDataException($"Invalid block path · {block.Name}.");
            string key = ProjectService.BlocksFolder + "/" + Path.GetFileName(path);
            if (!BlockName(key) || !paths.TryAdd(key, path)) throw Invalid();
            if (!File.Exists(path)) throw new FileNotFoundException($"Missing block file '{key}'.", path);
        }
        return paths;
    }

    private static DbiProject Open(string path)
    {
        var result = new ProjectService().Open(path, remember: false);
        return result.Project ?? throw new InvalidDataException(string.Join("\n", result.Issues.Select(i => i.Message)));
    }

    private static bool ValidLeaf(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && name == name.Trim() && !name.EndsWith('.') &&
        !ProjectService.IsReservedFile(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        !name.Contains('\\') && !name.Contains('/') && !name.Contains(':');

    private static bool ProjectName(string? name) => name != null && ValidLeaf(name) &&
        name.Length > ProjectService.ProjectFileExtension.Length &&
        name.EndsWith(ProjectService.ProjectFileExtension, StringComparison.OrdinalIgnoreCase);

    private static bool BlockName(string name) => name.StartsWith("Blocks/", StringComparison.Ordinal) &&
        name.Length > 10 && name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && ValidLeaf(name[7..]);

    private static void RequireExtension(string path)
    {
        if (!Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a source archive file with the .dbisrc extension.");
    }

    private static int Limit(string key) => key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        ? ProjectService.MaxSourceBytes : ProjectService.MaxProjectBytes;

    private static byte[] ReadFile(string file, string key)
    {
        if (new FileInfo(file).LinkTarget != null) throw Invalid();
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > Limit(key)) throw TooLarge();
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
    {
        using var output = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        output.Write(bytes);
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length < 0 || entry.Length > limit) throw TooLarge();
        using var stream = entry.Open();
        byte[] bytes = new byte[entry.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Invalid();
        return bytes;
    }

    private static string Hash(byte[] content) => Convert.ToHexString(SHA256.HashData(content));
    private static bool IsHash(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);
    private static InvalidDataException TooLarge() => new("Source archive size limit exceeded.");
    private static InvalidDataException Invalid() => new("Source archive is corrupted, has an unsupported version, or contains invalid paths.");
}
