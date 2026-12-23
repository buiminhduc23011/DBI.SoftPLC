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
        if (!ProtocolConstants.IsValidPipeName(pipe)) throw new ArgumentException("Invalid pipe name.");
        string root = options.DataDirectory ?? (bundle is null
            ? DeploymentStore.DefaultDirectory(pipe)
            : PanelProtocol.DefaultDataDirectory(bundle.Revision, pipe));

        // Một tiến trình duy nhất có quyền điều khiển theo pipe, trước cả bước khôi phục AutoStart.
        using var instance = new Mutex(false, ProtocolConstants.RuntimeMutex(pipe), out bool created);
        if (!created) throw new InvalidOperationException($"Runtime '{pipe}' is already running. Connect using Studio.");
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
            Console.WriteLine($"Data     {root}");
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
                Console.WriteLine("R  Run     S  Stop     A  Reset Fault     I  Status     Q  Stop and Quit");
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
        if (status.Maintenance) Console.WriteLine("Maintenance lock (.norun) is active.");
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
                        Console.WriteLine("Verify the machine area is safe. Type RUN and press Enter to start.");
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
          --pipe <name>   Local Named Pipe. Defaults to DBI.Runtime or the project pipe.
          --data <path>   Custom directory for program data and event logs.
          --boot <file>   Initial .dbiplc boot package. Defaults to boot.dbiplc next to EXE.
          --scan <ms>     Default scan interval when the program has no settings.
          --headless      Disable console key input.
          --no-autostart  Restore the program in STOP state only.
          --help          Show help.
        Create a .norun file in the data directory to prevent auto-start.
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
                        throw new ArgumentException("Scan interval must be between 1 and 60000 ms.");
                    break;
                case "--no-autostart": noAutoStart = true; break;
                case "--headless": headless = true; break;
                case "--help" or "-h": help = true; break;
                default: throw new ArgumentException($"Invalid option or missing value · {args[i]}");
            }
        }
        return new(pipe, directory, boot, scan, headless, help, noAutoStart);
    }
}
