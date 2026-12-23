using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using DBI.Controller.Protocol;

namespace DBI.Controller.Studio.Core.Services;

/// <summary>Đóng gói Runtime win-x64 đã publish. Studio không cần SDK .NET hay source để xuất.</summary>
public sealed class ControllerPackageBuilder
{
    public const string RuntimeFile = RuntimeInventory.RuntimeFile;
    public const string PanelFile = RuntimeInventory.PanelFile;

    public static string ResolveRuntimeDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("DBI_SOFTPLC_RUNTIME");
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        string installed = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Runtime"));
        if (File.Exists(Path.Combine(installed, RuntimeFile))) return installed;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "artifacts", "sdk", "Runtime"));
    }

    public static string FileStem(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').Take(64).ToArray();
        string slug = new string(chars).Trim('-');
        return slug == "" ? "DBI" : slug;
    }

    public static string? FindCompiler()
    {
        string? configured = Environment.GetEnvironmentVariable("DBI_ISCC");
        if (!string.IsNullOrEmpty(configured)) return File.Exists(configured) ? configured : null;
        foreach (var root in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        })
        foreach (var version in new[] { "6", "7" })
        {
            var path = Path.Combine(root, "Inno Setup " + version, "ISCC.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public Task ExportAsync(DeploymentBundle bundle, string runtimeDirectory, string target,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            string output = Path.GetFullPath(target);
            string runtime = Path.GetFullPath(runtimeDirectory);
            string ext = Path.GetExtension(output).ToLowerInvariant();
            if (ext is not (".zip" or ".exe" or ".dbiplc"))
                throw new ArgumentException("Chọn tệp ZIP, EXE hoặc DBIPLC.");
            if (output.StartsWith(Path.TrimEndingDirectorySeparator(runtime) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Chọn nơi xuất bên ngoài thư mục Runtime.");
            bundle.EnsureValid();
            if (ext == ".dbiplc") { bundle.Write(output); return; }
            foreach (string file in RuntimeInventory.RequiredFiles)
                if (!File.Exists(Path.Combine(runtime, file)))
                    throw new FileNotFoundException($"Thiếu {file} trong {runtime}. Dùng bộ SDK win-x64 hoặc chạy scripts/build-sdk.ps1.");

            string name = FileStem(bundle.Program.ProjectName);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var stage = Directory.CreateTempSubdirectory("DBI.SoftPLC.");
            string pending = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                progress?.Report("Đang kiểm tra bộ Runtime win-x64…");
                string payload = stage.CreateSubdirectory("Controller").FullName;
                CopyRuntime(runtime, payload, name, ct);
                string boot = Path.Combine(payload, "boot.dbiplc");
                bundle.Write(boot);
                _ = DeploymentBundle.Read(boot);
                File.WriteAllText(Path.Combine(payload, "HUONG-DAN.txt"), $"""
                    DBI.SoftPLC   ·   {bundle.Program.ProjectName}
                    Phiên bản  {bundle.Revision}
                    Named Pipe  {bundle.Program.Settings!.PipeName}
                    Chu kỳ  {bundle.Program.Settings.ScanIntervalMs} ms
                    AutoStart hiệu lực  {(bundle.Program.Settings.AutoStart && !bundle.Program.TagRoutes.Any(t => t.Retain) ? "Bật" : "Tắt")}
                    RETAIN  {bundle.Program.TagRoutes.Count(t => t.Retain)} tag Memory lưu khi STOP hoàn tất.
                    Khi có RETAIN, sau gián đoạn cần kiểm tra bản lưu gần nhất rồi RUN thủ công.
                    Nạp lại và khôi phục phiên bản chương trình khởi tạo lại RETAIN.

                    Giữ nguyên SHA256SUMS.txt cùng các tệp trong thư mục. Khi phát hiện lỗi, cài lại gói đã kiểm tra.
                    Mở {name}-PLC.exe trên Windows x64.
                    Kiểm tra đúng máy, tag, thiết bị, chiều I/O và liên động trước khi RUN.
                    Để tránh tự chạy lúc mở tiến trình mới, thêm --no-autostart khi khởi động.
                    F11 hoặc --kiosk để xem toàn màn hình. Esc để trở về cửa sổ.
                    Tab Tín hiệu chỉ cho đổi Bool đầu vào của thiết bị Simulation khi RUN.
                    Đóng cửa sổ không dừng Runtime. Muốn thoát cả hai, nhấn STOP rồi Thoát Runtime.
                    Có thể mở lại cửa sổ hoặc dùng Studio cùng tài khoản Windows và pipe để kiểm tra.
                    Tạo .norun trong thư mục dữ liệu để chặn RUN. Tệp này không dừng máy đang chạy.
                    Nếu muốn vận hành từ console, dùng DBI.Controller.Runtime.exe.
                    R rồi nhập RUN để chạy. S dừng, A reset lỗi, I xem thông tin, Q dừng và thoát.
                    Không chạy song song hai Runtime cho cùng cơ cấu. Cần mạch an toàn độc lập.
                    """, Encoding.UTF8);
                string[] sums = Directory.EnumerateFiles(payload).Order(StringComparer.Ordinal)
                    .Select(file => $"{RuntimeInventory.HashFile(file)}  {Path.GetFileName(file)}").ToArray();
                File.WriteAllLines(Path.Combine(payload, "SHA256SUMS.txt"), sums);
                ct.ThrowIfCancellationRequested();
                if (ext == ".zip")
                {
                    progress?.Report("Đang nén gói chạy độc lập…");
                    ZipFile.CreateFromDirectory(payload, pending, CompressionLevel.Optimal, false);
                }
                else
                {
                    progress?.Report("Đang tạo bộ cài bằng Inno Setup…");
                    await CompileInstallerAsync(stage.FullName, payload, name, bundle.Program.Settings.PipeName, ct).ConfigureAwait(false);
                    File.Copy(Path.Combine(stage.FullName, "ControllerSetup.exe"), pending);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(pending, output, overwrite: true);
            }
            finally
            {
                File.Delete(pending);
                stage.Delete(recursive: true);
            }
        }, ct);

    private static void CopyRuntime(string runtime, string payload, string name, CancellationToken ct)
    {
        // Luôn dùng bản SDK sạch. Không đóng gói journal, dữ liệu hiện trường, chương trình cũ hay PDB.
        var hashes = RuntimeInventory.ReadSdk(runtime);

        foreach (string file in Directory.EnumerateFiles(runtime))
        {
            ct.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(file);
            if (Path.GetExtension(leaf).ToLowerInvariant() != ".dll" &&
                leaf is not (RuntimeFile or PanelFile or "DBI.Controller.Panel.deps.json"
                    or "DBI.Controller.Panel.runtimeconfig.json" or "createdump.exe" or "DBI.Controller.Runtime.deps.json"
                    or "DBI.Controller.Runtime.runtimeconfig.json" or "LICENSE.txt" or "THIRD-PARTY-NOTICES.txt")) continue;
            string target = Path.Combine(payload, leaf == PanelFile ? name + "-PLC.exe" : leaf);
            if (new FileInfo(file).LinkTarget != null || !hashes.TryGetValue(leaf, out string? expected))
                throw new InvalidDataException($"Tệp nằm ngoài danh sách SDK · {leaf}.");
            File.Copy(file, target);
            if (!string.Equals(expected, RuntimeInventory.HashFile(target), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Sai checksum của SDK · {leaf}.");
        }
        if (hashes.Keys.Any(leaf => !File.Exists(Path.Combine(runtime, leaf))))
            throw new InvalidDataException("SDK thiếu tệp trong danh sách kiểm tra.");
    }

    private static async Task CompileInstallerAsync(string stage, string payload, string name, string pipe, CancellationToken ct)
    {
        string compiler = FindCompiler() ?? throw new FileNotFoundException(
            "Cần Inno Setup 6/7 để xuất EXE. Cài ISCC.exe hoặc khai báo DBI_ISCC.");
        void Extract(string leaf)
        {
            using var input = typeof(ControllerPackageBuilder).Assembly.GetManifestResourceStream("Packaging/" + leaf)
                ?? throw new FileNotFoundException(leaf);
            using var output = File.Create(Path.Combine(stage, leaf));
            input.CopyTo(output);
        }
        Extract("controller.iss");
        Extract("install-guard.iss");
        Extract("app.ico");
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name + "|" + pipe)))[..16];
        var start = new ProcessStartInfo(compiler)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = stage,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in new[] { "/Q", "/O" + stage, "/DProjectId=" + id, "/DProjectName=" + name,
            "/DAppVersion=" + typeof(ControllerPackageBuilder).Assembly.GetName().Version!.ToString(3),
            "/DBrandIcon=" + Path.Combine(stage, "app.ico"), "/DPayload=" + payload, Path.Combine(stage, "controller.iss") })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new IOException("Không khởi động được ISCC.");
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        string log = string.Join(Environment.NewLine, await Task.WhenAll(output, errors).ConfigureAwait(false));
        if (process.ExitCode != 0) throw new IOException($"ISCC {process.ExitCode} · {log.Trim()}");
    }
}
