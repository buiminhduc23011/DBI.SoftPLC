using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace DBI.Controller.Studio.Core.Services.Runtime;

public enum LaunchOutcome
{
    /// <summary>Đã có Runtime chạy sẵn — kết nối thẳng, không khởi động thêm.</summary>
    AlreadyRunning,

    Started,

    /// <summary>Target ở máy khác. Studio không bao giờ tự khởi động tiến trình trên máy người khác.</summary>
    SkippedRemote,

    /// <summary>Không tìm thấy tệp Runtime, hoặc khởi động rồi mà pipe không lên.</summary>
    Failed
}

public record LaunchResult(LaunchOutcome Outcome, string? Message = null, int? ProcessId = null)
{
    public bool CanConnect => Outcome is LaunchOutcome.AlreadyRunning or LaunchOutcome.Started;
}

/// <summary>
/// Khởi động tiến trình Runtime cục bộ khi chưa có cái nào chạy.
/// </summary>
/// <remarks>
/// ⚠️ <b>Studio không bao giờ giết Runtime.</b> Đóng Studio thì máy phải chạy tiếp — đó chính là lý
/// do tồn tại của ADR-001. Lớp này chỉ khởi động, không có đường tắt máy.
/// </remarks>
public class RuntimeProcessLauncher
{
    /// <summary>Tên tệp thực thi của Runtime.</summary>
    public string ExecutableName { get; set; } = "DBI.Controller.Runtime";

    /// <summary>Thư mục tìm tệp thực thi. Mặc định cạnh Studio.</summary>
    public string? SearchDirectory { get; set; }

    public int PipeReadyTimeoutMs { get; set; } = 10_000;

    public bool Headless { get; set; } = true;

    public async Task<LaunchResult> EnsureRunningAsync(
        RuntimeConnectionTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!target.IsLocal)
            return new LaunchResult(LaunchOutcome.SkippedRemote,
                $"Runtime is on '{target.Host}' — Studio connects only and does not launch remote processes.");

        if (!Protocol.ProtocolConstants.IsValidPipeName(target.PipeName))
            return new(LaunchOutcome.Failed, "Invalid pipe name.");

        if (await Task.Run(() => IsPipeAvailable(target.PipeName), cancellationToken).ConfigureAwait(false))
            return new LaunchResult(LaunchOutcome.AlreadyRunning);

        string? executable = ResolveExecutable();

        if (executable is null)
        {
            return new LaunchResult(LaunchOutcome.Failed,
                $"'{ExecutableName}' not found in '{SearchDirectory ?? AppContext.BaseDirectory}'. " +
                "Start the Runtime manually or verify your installation.");
        }

        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(executable))!;
            await Task.Run(() => Protocol.RuntimeInventory.VerifyForLaunch(folder, ct: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return new(LaunchOutcome.Failed, $"Unable to launch Runtime · {ex.Message}");
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var process = StartProcess(executable, target);

        if (process is null)
            return new LaunchResult(LaunchOutcome.Failed, $"Failed to start '{executable}'.");

        bool ready = await WaitForPipeAsync(target.PipeName, cancellationToken).ConfigureAwait(false);

        return ready
            ? new LaunchResult(LaunchOutcome.Started, null, process.Id)
            : new LaunchResult(LaunchOutcome.Failed,
                $"Runtime started, but pipe '{target.PipeName}' was not ready after " +
                $"{PipeReadyTimeoutMs / 1000}s.", process.Id);
    }

    /// <summary>
    /// Kiểm tra đã có Runtime nào phục vụ pipe này chưa. Nhanh và không phụ thuộc tên tiến trình —
    /// Runtime chạy dạng service hay chạy tay đều nhận ra.
    /// </summary>
    public virtual bool IsPipeAvailable(string pipeName)
    {
        // Không kết nối thử trên Windows. Việc chiếm phiên duy nhất bằng probe
        // có thể khiến Runtime từ chối ngay chính phiên kết nối tiếp theo của Studio.
        if (OperatingSystem.IsWindows())
        {
            string name = @"\\.\pipe\" + pipeName;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                if (WaitNamedPipe(name, 1)) return true;
                if (Marshal.GetLastWin32Error() is 121 or 231) return true;
                Thread.Sleep(10);
            }
            return false;
        }
        try
        {
            using var probe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            probe.Connect(timeout: 200);

            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (IOException)
        {
            // Pipe có nhưng đang bận — vẫn nghĩa là Runtime đang chạy.
            return true;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "WaitNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WaitNamedPipe(string pipeName, uint timeoutMs);

    protected virtual string? ResolveExecutable()
    {
        var roots = new List<string> { SearchDirectory ?? AppContext.BaseDirectory };
        if (SearchDirectory is null)
        {
            roots.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Runtime")));
            // Cây build từ mã nguồn, cùng cấu hình Debug/Release với Studio.
            var framework = new DirectoryInfo(AppContext.BaseDirectory);
            if (framework.Parent?.Parent?.Name == "bin")
                roots.Add(Path.GetFullPath(Path.Combine(framework.FullName, "..", "..", "..", "..",
                    "DBI.Controller.Runtime", "bin", framework.Parent.Name, "net10.0")));
        }
        foreach (var root in roots)
        foreach (var suffix in new[] { ".exe", "", ".dll" })
        {
            string path = Path.Combine(root, ExecutableName + suffix);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    protected virtual Process? StartProcess(string executable, RuntimeConnectionTarget target)
    {
        var info = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = Headless
        };

        if (executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            info.FileName = "dotnet";
            info.ArgumentList.Add(executable);
        }
        else
        {
            info.FileName = executable;
        }

        // Mở Studio để kiểm tra không được tự chạy chương trình đã lưu từ trước.
        info.ArgumentList.Add("--no-autostart");
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(target.PipeName);

        if (Headless) info.ArgumentList.Add("--headless");

        return Process.Start(info);
    }

    private async Task<bool> WaitForPipeAsync(string pipeName, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(PipeReadyTimeoutMs);

        while (DateTime.UtcNow < deadline)
        {
            if (ct.IsCancellationRequested) return false;
            if (await Task.Run(() => IsPipeAvailable(pipeName), ct).ConfigureAwait(false)) return true;

            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// Câu cảnh báo hiện khi người dùng đóng Studio lúc Runtime đang chạy máy.
    /// </summary>
    public const string ClosingWhileRunningWarning =
        "Runtime is still running. Closing Studio will not stop the PLC.";
}
