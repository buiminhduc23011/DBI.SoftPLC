using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Host;

public sealed record DeploymentManifest(
    List<TagRoute> TagRoutes, List<DeviceSpec> Devices, DateTimeOffset DeployedAt,
    RuntimeState LastCleanState, ControllerSettings Settings, string ProjectName, string Revision,
    RetainSnapshot? Retained = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReviewRetain = false)
{
    public bool AutoStart => Settings.AutoStart;
}

public sealed record StoredDeployment(byte[] AssemblyBytes, DeploymentManifest Manifest)
{
    public DeployRequest ToRequest() => new(AssemblyBytes, Manifest.TagRoutes, Manifest.Devices,
        Settings: Manifest.Settings, ProjectName: Manifest.ProjectName, StartAfterDeploy: false);
}

/// <summary>
/// Lưu manifest sau cùng. Một lần ghi bị ngắt không được phép ghép DLL mới với đường ra cũ.
/// Thư mục riêng theo người dùng và pipe. Tệp .norun do người vận hành quản lý.
/// </summary>
public sealed class DeploymentStore
{
    public const string NoRunFileName = ".norun";
    // Các đối tượng Store cùng thư mục dùng chung khóa trong tiến trình. Giới hạn số khóa
    // cả khi người dùng mở nhiều dự án. Luồng quét không đọc tệp theo chu kỳ.
    private static readonly object[] Gates = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    private readonly object _gate;
    public string RootDirectory { get; }
    public string NoRunFilePath => Path.Combine(RootDirectory, NoRunFileName);
    public bool HasNoRunFile => Path.Exists(NoRunFilePath);
    internal bool RunBlocked => MarkerPresentOrInaccessible(NoRunFilePath);
    public string BackupPath => Path.Combine(RootDirectory, "previous.dbiplc");
    public bool HasBackup => File.Exists(BackupPath);
    private string AssemblyPath => Path.Combine(RootDirectory, "program.dll");
    private string ChecksumPath => Path.Combine(RootDirectory, "program.sha256");
    private string ManifestPath => Path.Combine(RootDirectory, "manifest.json");
    private string InhibitPath => Path.Combine(RootDirectory, ".inhibit");
    public bool HasDeployment => MarkerPresentOrInaccessible(ManifestPath) || MarkerPresentOrInaccessible(AssemblyPath)
        || MarkerPresentOrInaccessible(ChecksumPath) || MarkerPresentOrInaccessible(BackupPath);

    // Dùng khi quyết định RUN. Path.Exists dùng cho hiển thị, không phân biệt được lỗi truy cập.
    private static bool MarkerPresentOrInaccessible(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    public DeploymentStore(string? rootDirectory = null)
    {
        RootDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(rootDirectory ?? DefaultDirectory(ProtocolConstants.DefaultPipeName)));
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(RootDirectory);
        _gate = Gates[(uint)hash % Gates.Length];
    }

    public static string DefaultDirectory(string pipeName) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DBI.SoftPLC", "Runtime", pipeName, "last-deploy");

    public void Save(byte[] assemblyBytes, IEnumerable<TagRoute> routes, IEnumerable<DeviceSpec> devices, bool autoStart) =>
        Save(new DeployRequest(assemblyBytes, routes.ToList(), devices.ToList(),
            Settings: new ControllerSettings(AutoStart: autoStart)));

    public DeploymentManifest Save(DeployRequest program)
    {
        lock (_gate)
        {
            var bundle = DeploymentBundle.Create(program);
            var old = Load();
            if (old is not null && old.Manifest.Revision != bundle.Revision)
                DeploymentBundle.Create(old.ToRequest()).Write(BackupPath);

            AtomicFile.WriteText(InhibitPath, "deploy");
            var manifest = new DeploymentManifest(
                bundle.Program.TagRoutes, bundle.Program.Devices, DateTimeOffset.UtcNow, RuntimeState.Stopped,
                program.Settings ?? throw new InvalidOperationException("Missing scan cycle settings."),
                program.ProjectName, bundle.Revision);
            AtomicFile.Write(AssemblyPath, program.AssemblyBytes);
            AtomicFile.WriteText(ChecksumPath, Convert.ToHexString(SHA256.HashData(program.AssemblyBytes)));
            WriteManifest(manifest);
            return manifest;
        }
    }

    internal void InhibitAutoStart(string reason)
    {
        lock (_gate) AtomicFile.WriteText(InhibitPath, reason);
    }

    private const string Changed = "Program files on disk were modified or corrupted. Inspect and redeploy in STOP state.";

    internal void VerifyBeforeRun(DeploymentManifest expected)
    {
        lock (_gate)
        {
            // Đặt khóa trước cả kết nối PLC và OnStart. Chỉ bỏ khóa sau khi xác nhận lại bộ tệp.
            AtomicFile.WriteText(InhibitPath, "starting");
            RequireManifest(Load()?.Manifest, expected);
        }
    }

    private static DeploymentManifest RequireManifest(DeploymentManifest? current, DeploymentManifest? expected)
    {
        // Cùng mã biên dịch vẫn có thể khác lần nạp, trạng thái cuối hoặc dữ liệu RETAIN.
        if (current == null || (expected != null && Hash(current) != Hash(expected)))
            throw new InvalidDataException(Changed);
        return current;
    }

    public DeploymentManifest UpdateLastCleanState(RuntimeState state, RetainSnapshot? checkpoint = null,
        DeploymentManifest? expected = null)
    {
        lock (_gate)
        {
            // Trạng thái Fault/Stop phải chặn tự chạy kể cả khi cập nhật manifest bị gián đoạn.
            if (state != RuntimeState.Running) AtomicFile.WriteText(InhibitPath, state.ToString());
            // Luôn xác nhận cả DLL và checksum trước khi đổi trạng thái, kể cả STOP/Reset.
            // Nếu gói hỏng, giữ khóa và bản ghi cũ để người vận hành có thể kiểm tra và nạp lại.
            var manifest = RequireManifest(Load()?.Manifest, expected);
            if (checkpoint != null && (state != RuntimeState.Stopped || !checkpoint.IsValidFor(manifest.TagRoutes)))
                throw new InvalidDataException("RETAIN snapshot does not match the program in STOP state.");
            bool review = checkpoint == null && state != RuntimeState.Running &&
                (manifest.ReviewRetain || manifest.LastCleanState is RuntimeState.Running or RuntimeState.Faulted ||
                    state == RuntimeState.Faulted) && manifest.TagRoutes.Any(t => t.Retain);
            var next = manifest with
            {
                LastCleanState = state, Retained = checkpoint ?? manifest.Retained, ReviewRetain = review
            };
            WriteManifest(next);
            if (state == RuntimeState.Running) File.Delete(InhibitPath);
            return next;
        }
    }

    public StoredDeployment? Load()
    {
        lock (_gate)
        {
            try
            {
                var manifest = ReadManifest();
                if (manifest is null || !File.Exists(AssemblyPath) || !File.Exists(ChecksumPath)) return null;
                byte[] bytes;
                using (var dll = OpenSnapshot(AssemblyPath))
                {
                    if (dll.Length is 0 or > 32 * 1024 * 1024) return null;
                    bytes = new byte[(int)dll.Length];
                    dll.ReadExactly(bytes);
                }
                var checksum = ReadText(ChecksumPath, 128);
                if (Convert.ToHexString(SHA256.HashData(bytes)) != checksum?.Trim()) return null;
                var result = new StoredDeployment(bytes, manifest);
                return DeploymentBundle.Create(result.ToRequest()).Revision == manifest.Revision ? result : null;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
            {
                return null;
            }
        }
    }

    public RuntimeState DecideStartupState(StoredDeployment? deployment)
    {
        if (deployment is null) return RuntimeState.NoProgram;
        return deployment.Manifest is { LastCleanState: RuntimeState.Running, AutoStart: true }
            && !deployment.Manifest.TagRoutes.Any(t => t.Retain)
            && !RunBlocked && !MarkerPresentOrInaccessible(InhibitPath) ? RuntimeState.Running : RuntimeState.Stopped;
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (!Directory.Exists(RootDirectory)) return;
            foreach (string path in new[] { AssemblyPath, ChecksumPath, ManifestPath, BackupPath, InhibitPath })
                File.Delete(path);
        }
    }

    // Đóng tệp trước khi parse để rút ngắn thời gian giữ handle trên Windows.
    private static FileStream OpenSnapshot(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    private static string? ReadText(string path, int maximumBytes)
    {
        using var stream = OpenSnapshot(path);
        if (stream.Length == 0 || stream.Length > maximumBytes) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private DeploymentManifest? ReadManifest()
    {
        if (!File.Exists(ManifestPath) || ReadText(ManifestPath, ProtocolConstants.MaxMessageBytes) is not { } text)
            return null;
        var envelope = ProtocolJson.Deserialize<ManifestFile>(text);
        if (envelope?.Content is not { Settings: not null, TagRoutes: not null, Devices: not null } content
            || content.Settings.Validate() != null || content.TagRoutes.Any(r => r is null)
            || content.ProjectName == null || content.Revision is not { Length: 64 } || !Enum.IsDefined(content.LastCleanState)
            || content.Devices.Any(d => d?.Settings is null) || envelope.Checksum != Hash(content)
            || content.Retained?.IsValidFor(content.TagRoutes) == false) return null;
        return content;
    }

    private void WriteManifest(DeploymentManifest manifest) =>
        AtomicFile.WriteText(ManifestPath, ProtocolJson.Serialize(new ManifestFile(manifest, Hash(manifest))));

    private static string Hash(DeploymentManifest manifest) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest, ProtocolJson.Options)));

    private sealed record ManifestFile(DeploymentManifest Content, string Checksum);
}
