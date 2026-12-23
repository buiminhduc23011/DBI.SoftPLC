using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DBI.Controller.Protocol;
using DBI.Controller.Panel;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

int seconds = 0;
if (args.Length is not (1 or 3 or 4) || (args.Length >= 3 &&
    (args[1] != "--soak" || !int.TryParse(args[2], out seconds) || seconds is < 1 or > 86400)))
    throw new ArgumentException("DemoProject-PLC.zip [--soak seconds [report.json]]");
var root = Directory.CreateTempSubdirectory("DBI.SoftPLC.Acceptance.");
try
{
    string extracted = Path.Combine(root.FullName, "payload");
    string data = Path.Combine(root.FullName, "data");
    string pipe = "DBI.Check." + Guid.NewGuid().ToString("N");
    ZipFile.ExtractToDirectory(args[0], extracted);
    var bundle = DeploymentBundle.Read(Path.Combine(extracted, "boot.dbiplc"));
    Check(bundle.Program.ProjectName == "DemoProject" && bundle.Program.Devices is [{ DriverType: "DBI.Controller.Driver.Simulation" }],
        "Only the bundled Simulation demo may run in this test.");
    Check(!bundle.Program.StartAfterDeploy && bundle.Program.Settings?.AutoStart == false, "Unsafe demo startup.");
    foreach (string line in File.ReadLines(Path.Combine(extracted, "SHA256SUMS.txt")))
    {
        string name = line[66..];
        Check(name == Path.GetFileName(name), "Invalid checksum entry.");
        using var file = File.OpenRead(Path.Combine(extracted, name));
        Check(Convert.ToHexString(SHA256.HashData(file)) == line[..64], "Checksum mismatch " + name);
    }
    Console.WriteLine($"ZIP OK · {bundle.Revision}");

    int savedCount = -1;
    Check(bundle.Program.TagRoutes.Where(t => t.Retain).Select(t => t.TagName).SequenceEqual(["CycleCount"]),
        "Demo must retain only the product count.");
    async Task LaunchAsync(bool maintenance)
    {
        var start = new ProcessStartInfo(Path.Combine(extracted, "DBI.Controller.Runtime.exe"))
        {
            WorkingDirectory = root.FullName, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var option in new[] { "--headless", "--pipe", pipe, "--data", data })
            start.ArgumentList.Add(option);
        using var process = Process.Start(start) ?? throw new IOException("Launch failed.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            await using var client = new NamedPipeRuntimeClient { AutoReconnect = false, StatusPollIntervalMs = 50 };
            var target = new RuntimeConnectionTarget(pipe);
            Check(await client.ConnectAsync(target), "Cannot connect to standalone executable.");
            Check(client.LastStatus is { State: RuntimeState.Stopped, ForceCount: 0 } status &&
                status.Revision == bundle.Revision && status.Maintenance == maintenance, "Unexpected initial status.");
            var states = await client.GetDeviceStatesAsync();
            Check(states.Count == 1 && states[0].DriverId == "Sim", "Device table mismatch.");
            if (maintenance)
            {
                bool denied = false;
                try { await client.StartAsync(); }
                catch (InvalidOperationException ex) when (ex.Message.Contains(".norun")) { denied = true; }
                Check(denied && client.LastStatus!.State == RuntimeState.Stopped, "Maintenance stop bypass.");
                Check((await client.GetEventsAsync()).Any(e => e.Action == "Force"), "Journal did not survive restart.");
                Check(client.LastStatus is { Retain.SavedAt: not null, Retain.ReviewRequired: false },
                    "Clean STOP checkpoint missing.");
                var snapshot = new ConcurrentDictionary<string, string>();
                client.TagValueChanged += (_, update) => snapshot[update.TagName] = update.ValueJson;
                await client.SubscribeTagsAsync(["CycleCount", "ConveyorRun", "SpeedPercent"]);
                await UntilAsync(() => snapshot.Count == 3 && snapshot["CycleCount"] == savedCount.ToString() &&
                    snapshot["ConveyorRun"] == "false" && snapshot["SpeedPercent"] == "0", "Only RETAIN survives restart");
                Console.WriteLine($"Restart / .norun / journal / RETAIN ({savedCount} parts) OK");
            }
            else
            {
                var values = new ConcurrentDictionary<string, string>();
                client.TagValueChanged += (_, e) => values[e.TagName] = e.ValueJson;
                await client.StartAsync();
                await client.SubscribeTagsAsync(bundle.Program.TagRoutes.Select(t => t.TagName));
                await UntilAsync(() => values.Count == 7 && values["ConveyorRun"] == "false", "Initial tag values");
                Check((await client.SetSimulationInputAsync("StartButton", true)).Ok, "StartButton input.");
                await UntilAsync(() => values["ConveyorRun"] == "true" && values["SpeedPercent"] == "65.5", "Conveyor start");
                Check((await client.SetSimulationInputAsync("StartButton", false)).Ok, "Release input.");
                await CheckPanelAsync(extracted, pipe);
                int count = 0;
                if (seconds > 0)
                {
                    await MeasureAsync(client, bundle, values, seconds, args.Length == 4 ? args[3] : null);
                    count = int.Parse(values["CycleCount"]);
                }
                Check((await client.SetSimulationInputAsync("SensorPart", true)).Ok, "Part input.");
                await UntilAsync(() => values["ClampDown"] == "true" && values["CycleCount"] == (count + 1).ToString() &&
                    values["ConveyorRun"] == "false", "Part and counter");
                Check((await client.SetSimulationInputAsync("SensorPart", false)).Ok, "Release part.");
                await UntilAsync(() => values["ConveyorRun"] == "true", "Conveyor resume");
                Check(await client.ForceTagAsync("ConveyorRun", false, true), "Force rejected.");
                await UntilAsync(() => values["ConveyorRun"] == "false", "Force reflected in watch");
                Check((await client.GetForcesAsync()).Count == 1, "Force missing.");
                var before = client.LastStatus!.CycleCount;
                await client.DisconnectAsync();
                await Task.Delay(350);
                Check(await client.ConnectAsync(target), "Reconnect failed.");
                Check(client.LastStatus!.CycleCount > before && client.LastStatus.ForceCount == 1,
                    "PLC stopped or lost Force after client detached.");
                Check(await client.ForceTagAsync("StopButton", true, true), "Input force rejected.");
                var forces = await client.GetForcesAsync();
                Check(forces.Count == 2, "Both forces should be visible.");
                await client.ReleaseAllForcesAsync(forces);
                Check((await client.GetForcesAsync()).Count == 0, "Confirmed forces not cleared.");
                savedCount = count + 1;
                Check(await client.ForceTagAsync("ConveyorRun", true, true), "Output force rejected.");
                await client.StopAsync();
                Check(client.LastStatus is { State: RuntimeState.Stopped, ForceCount: 0 }, "Force persisted across STOP.");
                values.Clear();
                await client.SubscribeTagsAsync(["ConveyorRun", "ClampDown", "SpeedPercent"]);
                await UntilAsync(() => values.Count == 3 && values["ConveyorRun"] == "false" &&
                    values["ClampDown"] == "false" && values["SpeedPercent"] == "0", "Output flush");
                var metrics = client.LastStatus!;
                await CheckDiagnosticsAsync(client, metrics, pipe, Path.Combine(root.FullName, "diagnostics.zip"));
                Console.WriteLine($"Control + reconnect OK · {metrics.CycleCount} scans · average jitter {metrics.AverageJitterMs:F3} ms · max {metrics.MaxJitterMs:F3} ms");
            }
            await client.ShutdownAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Check(process.ExitCode == 0, $"Exit code {process.ExitCode}.");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            await Console.Out.WriteAsync(await output);
            await Console.Error.WriteAsync(await errors);
        }
    }

    await CheckMixedInstallAsync(extracted, bundle, root.FullName);
    await CheckColdStartAsync(extracted, bundle, root.FullName);
    await LaunchAsync(false);
    File.WriteAllText(Path.Combine(data, ".norun"), "");
    await LaunchAsync(true);
    await ModbusAcceptance.CheckAsync(extracted, bundle, root.FullName);
    Console.WriteLine("STANDALONE ACCEPTANCE PASSED");
}
finally { root.Delete(recursive: true); }

static void Check(bool condition, string reason)
{
    if (!condition) throw new InvalidOperationException(reason);
}

static async Task UntilAsync(Func<bool> condition, string action)
{
    var watch = Stopwatch.StartNew();
    while (!condition())
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException(action);
        await Task.Delay(20);
    }
}

static async Task CheckMixedInstallAsync(string directory, DeploymentBundle bundle, string root)
{
    // Chỉ đổi bản sao đã giải nén trong thư mục tạm. Thiết bị của dự án mẫu chỉ có Simulation.
    var data = Path.Combine(root, "mixed");
    string pipe = "DBI.Check." + Guid.NewGuid().ToString("N");
    const string driver = "DBI.Drivers.Keyence.dll";
    var file = Path.Combine(directory, driver);
    var known = await File.ReadAllBytesAsync(file);
    try
    {
        await File.AppendAllTextAsync(file, "wrong-version");
        await using var first = new PanelSession(bundle, pipe, directory, data);
        bool rejected = false;
        try { await first.ConnectAsync(launch: true, noAutoStart: true); }
        catch (InvalidDataException ex) when (ex.Message.Contains(driver)) { rejected = true; }
        if (first.StartedProcessId is { } pid)
        {
            using var owned = Process.GetProcessById(pid);
            if (!owned.HasExited && owned.MainModule?.FileName == Path.Combine(directory, "DBI.Controller.Runtime.exe"))
            {
                owned.Kill();
                await owned.WaitForExitAsync();
            }
        }
        Check(rejected && first.StartedProcessId == null && !Directory.Exists(data),
            "Panel must refuse a mismatched DLL before starting the Runtime.");

        var start = new ProcessStartInfo(Path.Combine(directory, "DBI.Controller.Runtime.exe"))
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "--headless", "--pipe", pipe, "--data", data }
        };
        using var runtime = Process.Start(start) ?? throw new IOException("Cannot launch inventory check.");
        try
        {
            var errors = runtime.StandardError.ReadToEndAsync();
            await runtime.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Check(runtime.ExitCode != 0 && (await errors).Contains(driver) && !Directory.Exists(data),
                "Standalone console must reject a mismatched DLL before startup.");
        }
        finally { if (!runtime.HasExited) { runtime.Kill(); await runtime.WaitForExitAsync(); } }
        Console.WriteLine("Mixed DLL refused by Panel + published Runtime before startup OK");
    }
    finally { await File.WriteAllBytesAsync(file, known); }
}

static async Task CheckColdStartAsync(string directory, DeploymentBundle bundle, string root)
{
    string pipe = "DBI.Check." + Guid.NewGuid().ToString("N");
    string data = Path.Combine(root, "cold-start");
    await using var first = new PanelSession(bundle, pipe, directory, data);
    try
    {
        await first.ConnectAsync(launch: true, noAutoStart: true);
        var initial = await first.QueryAsync(new(Guid.Empty, 0, 0, "", true));
        Check(first.StartedProcessId.HasValue && initial.Status.State == RuntimeState.Stopped &&
            initial.Status.Revision == bundle.Revision && Path.GetFullPath(initial.DataDirectory) == data,
            "New operator session must boot a new stopped instance in the test directory.");
        using var runtime = Process.GetProcessById(first.StartedProcessId!.Value);
        await first.CommandAsync(CommandType.Start, new PanelAction(bundle.Revision, initial.Status.RunId));
        var live = await first.QueryAsync(new(Guid.Empty, 0, 0, "", false));
        Check(live.Status.State == RuntimeState.Running, "Panel RUN failed.");
        await first.DisposeAsync();
        await Task.Delay(250);
        await using var second = new PanelSession(bundle, pipe, directory, data);
        // Mất tệp SHA trong lúc RUN vẫn phải kết nối lại để gửi STOP.
        string list = Path.Combine(directory, "SHA256SUMS.txt");
        File.Move(list, list + ".bak");
        try { await second.ConnectAsync(launch: true, noAutoStart: true); }
        finally { File.Move(list + ".bak", list); }
        var next = await second.QueryAsync(new(Guid.Empty, 0, 0, "", true));
        Check(second.StartedProcessId is null && next.Status.State == RuntimeState.Running &&
            next.Status.RunId == live.Status.RunId && next.Status.CycleCount > live.Status.CycleCount,
            "Closing and opening a panel must preserve a running instance.");
        await second.CommandAsync(CommandType.Stop, null);
        var stopped = await second.QueryAsync(new(Guid.Empty, 0, 0, "", false));
        Check(stopped.Status.State == RuntimeState.Stopped, "STOP before shutdown");
        await second.ShutdownAsync(stopped.Status);
        await runtime.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(runtime.ExitCode == 0, $"Operator host exit {runtime.ExitCode}.");
        Console.WriteLine("Cold start at STOP + panel RUN + reattach + STOP + shutdown OK");
    }
    catch
    {
        if (first.StartedProcessId is { } pid)
        {
            try
            {
                using var owned = Process.GetProcessById(pid);
                if (!owned.HasExited && owned.MainModule?.FileName == Path.Combine(directory, "DBI.Controller.Runtime.exe"))
                {
                    owned.Kill();
                    await owned.WaitForExitAsync();
                }
            }
            catch (ArgumentException) { }
        }
        throw;
    }
}

static async Task CheckDiagnosticsAsync(NamedPipeRuntimeClient client, StatusResponse status, string pipe, string destination)
{
    var report = await client.GetDiagnosticsAsync(CommandTarget.From(status));
    var samples = report.Cycles.Samples;
    Check(report.Pipe == pipe && report.Status.Revision == status.Revision &&
        report.Status.State == RuntimeState.Stopped && report.Status.RunId == status.RunId &&
        report.Status.ForceCount == 0 && report.Status.Retain is { Count: 1, SavedAt: not null } &&
        report.Devices is [{ DriverId: "Sim" }] && report.Events.Any(e => e.Action == "Force"),
        "Diagnostics must describe the stopped program and device.");
    Check(samples.Count == Math.Min(CycleBatch.Capacity, status.CycleCount) &&
        samples[^1].Cycle == status.CycleCount && samples[0].Cycle == status.CycleCount - samples.Count + 1,
        "Incomplete cycle history in diagnostic report.");
    DiagnosticArchive.Write(destination, report);
    using var zip = ZipFile.OpenRead(destination);
    string Text(string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open());
        return reader.ReadToEnd();
    }
    Check(zip.Entries.Count == 6 && Text("status.json").Contains(status.Revision!) &&
        Text("events.csv").Contains("[đã ẩn]") && Text("cycles.csv").Count(c => c == '\n') == samples.Count + 1,
        "Diagnostic archive should include the cycle CSV, revision and redacted events.");
    var checksums = Text("SHA256SUMS.txt").Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    Check(checksums.Length == 5, "Missing diagnostics checksums.");
    foreach (var line in checksums)
    {
        using var input = zip.GetEntry(line[66..])!.Open();
        Check(Convert.ToHexString(SHA256.HashData(input)) == line[..64], "Diagnostic checksum mismatch.");
    }
    Console.WriteLine($"Post-STOP diagnostics + redaction + checksums OK · {samples.Count} cycles");
}

static async Task CheckPanelAsync(string directory, string pipe)
{
    var start = new ProcessStartInfo(Path.Combine(directory, "DemoProject-PLC.exe"))
    {
        WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        ArgumentList = { "--self-test", pipe }
    };
    using var panel = Process.Start(start) ?? throw new IOException("Cannot launch operator app.");
    var errors = panel.StandardError.ReadToEndAsync();
    try
    {
        await panel.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Check(panel.ExitCode == 0, $"Operator app exit {panel.ExitCode} · {await errors}");
        Console.WriteLine("Operator app + simultaneous engineering IPC + offline view OK");
    }
    finally
    {
        if (!panel.HasExited) { panel.Kill(); await panel.WaitForExitAsync(); }
    }
}

static async Task MeasureAsync(NamedPipeRuntimeClient client, DeploymentBundle bundle,
    ConcurrentDictionary<string, string> values, int seconds, string? reportFile)
{
    var runId = client.LastStatus!.RunId;
    var baseline = await client.GetCyclesAsync(new CycleRequest(runId, 0));
    var initial = baseline.Samples.Last();
    long lastCycle = initial.Cycle;
    var startedAt = DateTimeOffset.UtcNow;
    var watch = Stopwatch.StartNew();
    var scanTimes = new List<double>();
    var jitters = new List<double>();
    CycleSample last = default;
    int transitions = 0;
    Console.WriteLine($"Soak starting · {seconds} seconds");
    do
    {
        await Task.Delay(500);
        var batch = await client.GetCyclesAsync(new CycleRequest(runId, lastCycle));
        Check(batch.RunId == runId && batch.Samples.Count > 0, "No scan progress or restarted.");
        Check(client.LastStatus is { State: RuntimeState.Running, FaultMessage: null, StorageError: null, ForceCount: 0 },
            "Runtime state during soak.");
        foreach (var sample in batch.Samples)
        {
            Check(sample.Cycle == lastCycle + 1 && sample.Scan >= 0 && sample.Jitter >= 0, "Missing or invalid sample.");
            last = sample;
            lastCycle = sample.Cycle;
            scanTimes.Add(sample.Scan);
            jitters.Add(sample.Jitter);
        }

        if (watch.Elapsed.TotalSeconds >= (transitions + 1) * 4)
        {
            bool sensor = ++transitions % 2 != 0;
            Check((await client.SetSimulationInputAsync("SensorPart", sensor)).Ok, "Soak simulation input rejected.");
            await UntilAsync(() => values["ClampDown"] == (sensor ? "true" : "false") &&
                values["ConveyorRun"] == (sensor ? "false" : "true") &&
                values["CycleCount"] == ((transitions + 1) / 2).ToString(), "Tracking simulated parts");
        }
    } while (watch.Elapsed.TotalSeconds < seconds);
    watch.Stop();
    if (transitions % 2 == 1)
    {
        Check((await client.SetSimulationInputAsync("SensorPart", false)).Ok, "Release last simulated part.");
        await UntilAsync(() => values["ClampDown"] == "false" && values["ConveyorRun"] == "true", "Release sensor");
    }
    static object Stats(List<double> samples)
    {
        samples.Sort();
        double Pct(double p) => samples[(int)Math.Ceiling(samples.Count * p) - 1];
        return new { MeanMs = samples.Average(), P50Ms = Pct(.5), P95Ms = Pct(.95), P99Ms = Pct(.99), MaxMs = samples[^1] };
    }
    var report = new
    {
        bundle.Revision, StartedAtUtc = startedAt, DurationSeconds = watch.Elapsed.TotalSeconds,
        Environment.OSVersion.VersionString, Environment.ProcessorCount, bundle.Program.Settings!.ScanIntervalMs,
        Samples = scanTimes.Count, SensorTransitions = transitions,
        Overruns = last.Overruns - initial.Overruns, Missed = last.Missed - initial.Missed,
        Scan = Stats(scanTimes), Jitter = Stats(jitters)
    };
    string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
    if (reportFile != null) await File.WriteAllTextAsync(reportFile, json);
    Console.WriteLine(json);
}
