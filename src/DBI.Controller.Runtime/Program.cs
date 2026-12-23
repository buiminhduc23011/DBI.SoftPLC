using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Host;
using DBI.Controller.Runtime.Ipc;

namespace DBI.Controller.Runtime;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        try
        {
            var options = RuntimeOptions.Parse(args);
            if (options.ShowHelp) { Console.WriteLine(RuntimeOptions.HelpText); return 0; }
            return await RunAsync(options);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[DBI.SoftPLC] {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(RuntimeOptions options)
    {
        // Cả console và --headless đều kiểm tra trước khi tạo dữ liệu, kết nối I/O hay AutoStart.
        RuntimeInventory.VerifyForLaunch(AppContext.BaseDirectory);
        string bootPath = options.BootFile ?? Path.Combine(AppContext.BaseDirectory, "boot.dbiplc");
        var bundle = options.BootFile is not null || File.Exists(bootPath) ? DeploymentBundle.Read(bootPath) : null;
        string pipe = options.PipeName ?? bundle?.Program.Settings?.PipeName ?? ProtocolConstants.DefaultPipeName;
        if (!ProtocolConstants.IsValidPipeName(pipe)) throw new ArgumentException("Tên pipe không hợp lệ.");
        string root = options.DataDirectory ?? (bundle is null
            ? DeploymentStore.DefaultDirectory(pipe)
            : PanelProtocol.DefaultDataDirectory(bundle.Revision, pipe));

        // Một tiến trình duy nhất có quyền điều khiển theo pipe, trước cả bước khôi phục AutoStart.
        using var instance = new Mutex(false, ProtocolConstants.RuntimeMutex(pipe), out bool created);
        if (!created) throw new InvalidOperationException($"Runtime '{pipe}' đang chạy. Hãy kết nối bằng Studio.");
        Directory.CreateDirectory(root);
        using var storageLock = new FileStream(Path.Combine(root, ".runtime.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        using var shutdown = new CancellationTokenSource();
        using var host = new RuntimeHost(new DeploymentStore(root), scanIntervalMs: options.ScanIntervalMs);
        await using var server = new IpcServer(host, pipe);
        await using var panel = bundle == null ? null : IpcServer.ForPanel(host, pipe, bundle.Revision);
        server.ShutdownRequested += (_, _) => shutdown.Cancel();
        if (panel != null) panel.ShutdownRequested += (_, _) => shutdown.Cancel();
        if (!options.Headless)
        {
            Console.WriteLine($"DBI.SoftPLC Runtime  {typeof(Program).Assembly.GetName().Version}   |   {pipe}");
            Console.WriteLine($"Dữ liệu  {root}");
        }

        void Cancel(object? sender, ConsoleCancelEventArgs args) { args.Cancel = true; shutdown.Cancel(); }
        void Exit(object? sender, EventArgs args)
        {
            shutdown.Cancel();
            try { host.StopAsync().Wait(TimeSpan.FromSeconds(3)); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        }
        Console.CancelKeyPress += Cancel;
        AppDomain.CurrentDomain.ProcessExit += Exit;
        try
        {
            if (bundle is not null && !host.Store.HasDeployment)
            {
                var result = await host.DeployAsync(bundle.Program, shutdown.Token);
                if (!result.Ok) throw new InvalidDataException(result.Error);
            }
            else
            {
                await host.TryRestoreLastDeploymentAsync(shutdown.Token, allowAutoStart: !options.NoAutoStart,
                    bootRevision: bundle?.Revision);
            }

            PrintStatus(host);
            if (!options.Headless && !Console.IsInputRedirected && Environment.UserInteractive)
            {
                Console.WriteLine("R  Chạy     S  Dừng     A  Reset lỗi     I  Trạng thái     Q  Dừng và thoát");
                _ = Task.Run(() => ReadConsoleAsync(host, shutdown));
            }
            // Tệp hỏng phải còn đường vào Studio để chẩn đoán và phục hồi.
            var engineering = server.RunAsync(shutdown.Token);
            if (panel == null) await engineering;
            else
            {
                var local = panel.RunAsync(shutdown.Token);
                await Task.WhenAny(engineering, local);
                await shutdown.CancelAsync();
                await Task.WhenAll(engineering, local);
            }
            await host.StopAsync();
            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return 0; }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            AppDomain.CurrentDomain.ProcessExit -= Exit;
            await shutdown.CancelAsync();
        }
    }

    private static void PrintStatus(RuntimeHost host)
    {
        var status = host.GetStatus();
        Console.WriteLine($"{status.ProjectName}  ·  {status.State}  ·  {status.Settings!.ScanIntervalMs} ms  ·  " +
            $"{status.CycleCount:N0} scan  ·  jitter {status.JitterMs:F3} ms  ·  {status.ForceCount} Force");
        if (status.FaultMessage is not null) Console.Error.WriteLine(status.FaultMessage);
        if (status.StorageError is not null) Console.Error.WriteLine(status.StorageError);
        if (status.Retain is { } info) Console.WriteLine(info.Warning ?? info.Description);
        if (status.Maintenance) Console.WriteLine("Khóa bảo trì .norun đang bật.");
    }

    private static ConsoleKey ReadCommandKey() => Console.ReadKey(intercept: true).Key;

    private static async Task ReadConsoleAsync(RuntimeHost host, CancellationTokenSource shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                var key = ReadCommandKey();
                switch (key)
                {
                    case ConsoleKey.R:
                        var status = host.GetStatus();
                        if (status.Retain is { } info) Console.WriteLine(info.Warning ?? info.Description);
                        Console.WriteLine("Kiểm tra vùng máy an toàn. Nhập RUN và Enter để chạy.");
                        if (Console.ReadLine() == "RUN") await host.StartAsync(CommandTarget.From(status));
                        break;
                    case ConsoleKey.S: await host.StopAsync(); break;
                    case ConsoleKey.A: await host.ResetAsync(); break;
                    case ConsoleKey.Q: await shutdown.CancelAsync(); return;
                    case ConsoleKey.I: break;
                    default: continue;
                }
                PrintStatus(host);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
        }
    }
}

internal sealed record RuntimeOptions(string? PipeName, string? DataDirectory, string? BootFile,
    int ScanIntervalMs, bool Headless, bool ShowHelp, bool NoAutoStart)
{
    public const string HelpText = """
        DBI.SoftPLC Runtime
          --pipe <name>   Named Pipe cục bộ. Mặc định DBI.Runtime hoặc pipe của dự án.
          --data <path>   Thư mục chương trình và sự kiện riêng.
          --boot <file>   Gói .dbiplc khi khởi tạo. Mặc định boot.dbiplc cạnh EXE.
          --scan <ms>     Chu kỳ mặc định khi chương trình không có cấu hình riêng.
          --headless      Không đọc phím từ console.
          --no-autostart  Chỉ khôi phục chương trình ở STOP.
          --help          Xem trợ giúp.
        Tạo tệp .norun trong thư mục dữ liệu để chặn khởi động.
        """;

    public static RuntimeOptions Parse(string[] args)
    {
        string? pipe = null, directory = null, boot = null;
        bool headless = false, help = false, noAutoStart = false;
        int scan = 20;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--pipe" when i + 1 < args.Length: pipe = args[++i]; break;
                case "--data" when i + 1 < args.Length: directory = Path.GetFullPath(args[++i]); break;
                case "--boot" when i + 1 < args.Length: boot = Path.GetFullPath(args[++i]); break;
                case "--scan" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out scan) || scan is < 1 or > 60000)
                        throw new ArgumentException("Chu kỳ phải từ 1 tới 60000 ms.");
                    break;
                case "--no-autostart": noAutoStart = true; break;
                case "--headless": headless = true; break;
                case "--help" or "-h": help = true; break;
                default: throw new ArgumentException($"Tùy chọn không hợp lệ hoặc thiếu giá trị · {args[i]}");
            }
        }
        return new(pipe, directory, boot, scan, headless, help, noAutoStart);
    }
}
