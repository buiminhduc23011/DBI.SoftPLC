using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Services.Runtime;

/// <summary>
/// Chạy EXE và DLL đã giải nén. Chỉ dùng PLC giả lập cục bộ tại cổng ngẫu nhiên do hệ điều hành cấp.
/// Kiểm tra khung MBAP, đọc ba công tắc và ghi hai cuộn dây, gồm lệnh xả khi STOP và FAULT.
/// </summary>
internal static class ModbusAcceptance
{
    private sealed class LoopbackPlc
    {
        public volatile bool Start, Part, Reject;
        public volatile bool Motor, Clamp;
        public int Reads, Writes, Errors;
        public int MotorWrites, ClampWrites;

        public async Task ServeAsync(TcpListener listener, CancellationToken ct)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            client.NoDelay = true;
            using var stream = client.GetStream();
            byte[] request = new byte[12];
            while (true)
            {
                int first = await stream.ReadAsync(request.AsMemory(0, 1), ct);
                if (first == 0) break;
                await stream.ReadExactlyAsync(request.AsMemory(1), ct);
                Check(BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(2)) == 0 &&
                    BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(4)) == 6 && request[6] == 7, "Invalid MBAP or unit ID");
                int address = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(8));
                int value = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(10));
                if (request[7] == 5)
                {
                    Check(address is 10 or 11 && value is 0 or 0xff00, "Unexpected output");
                    if (address == 10) { Motor = value != 0; MotorWrites++; }
                    else { Clamp = value != 0; ClampWrites++; }
                    Writes++;
                    await stream.WriteAsync(request, ct);
                }
                else
                {
                    Check(request[7] == 2 && address is >= 3 and <= 5 && value == 1, "Unexpected input read");
                    Reads++;
                    if (Reject && address == 5)
                    {
                        Errors++;
                        request[5] = 3;
                        request[7] = 0x82;
                        request[8] = 2; // Illegal Data Address
                        await stream.WriteAsync(request.AsMemory(0, 9), ct);
                    }
                    else
                    {
                        bool bit = address == 3 && Start || address == 5 && Part;
                        request[5] = 4;
                        request[8] = 1;
                        request[9] = bit ? (byte)1 : (byte)0;
                        await stream.WriteAsync(request.AsMemory(0, 10), ct);
                    }
                }
            }
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Published Modbus · " + message);
    }

    // Dùng một EXE, kênh và thư mục dữ liệu khác. Kiểm tra Runtime thứ hai dừng
    // trước khi mở TCP, kể cả khi người vận hành dùng tên thiết bị khác.
    private static async Task CheckSecondWriterAsync(string directory, DeploymentBundle program,
        string root, TcpListener listener, CancellationToken ct)
    {
        string pipe = "DBI.Other." + Guid.NewGuid().ToString("N");
        string boot = Path.Combine(root, "other.dbiplc");
        var other = DeploymentBundle.Create(program.Program with
        {
            ProjectName = "SecondWriter",
            Devices = [program.Program.Devices.Single() with { Name = "OtherBench", DriverType = "ModbusTCP" }],
            TagRoutes = program.Program.TagRoutes.Select(t => t.Device == "Bench" ? t with { Device = "OtherBench" } : t).ToList(),
            Settings = program.Program.Settings! with { PipeName = pipe }
        });
        other.EnsureValid();
        other.Write(boot);
        var start = new ProcessStartInfo(Path.Combine(directory, "DBI.Controller.Runtime.exe"))
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "--headless", "--no-autostart", "--pipe", pipe, "--data", Path.Combine(root, "other-data"), "--boot", boot }
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot start second Runtime.");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            await using var control = new NamedPipeRuntimeClient { AutoReconnect = false };
            Check(await control.ConnectAsync(new(pipe), ct) && control.LastStatus?.Revision == other.Revision,
                "Second Runtime failed to load.");
            bool refused = false;
            try { await control.StartAsync(ct); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("OtherBench")) { refused = true; }
            Check(refused && control.LastStatus is { State: RuntimeState.Stopped, FaultMessage: null } &&
                  (await control.GetEventsAsync(ct)).Any(e => e.Action == "OutputBusy") && !listener.Pending(),
                "A second writer was not rejected before opening TCP.");
            await control.ShutdownAsync(ct);
            await process.WaitForExitAsync(ct);
            Check(process.ExitCode == 0, "Second Runtime did not shut down normally.");
            Console.WriteLine("Second published Runtime + different IPC · duplicate Modbus writer refused before connect");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            string log = await output + await errors;
            if (process.ExitCode != 0) await Console.Error.WriteLineAsync(log);
        }
    }

    public static async Task CheckAsync(string directory, DeploymentBundle demo, string testRoot)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        string port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var pipe = "DBI.Loop." + Guid.NewGuid().ToString("N");
        string boot = Path.Combine(testRoot, "local.dbiplc");
        string data = Path.Combine(testRoot, "local-data");
        var package = DeploymentBundle.Create(demo.Program with
        {
            ProjectName = "LocalTest", Settings = new(20, false, 250, 3, 2000, pipe), StartAfterDeploy = false,
            Devices = [new("Bench", "Modbus", new() { ["ip"] = "127.0.0.1", ["port"] = port, ["slaveId"] = "7" })],
            TagRoutes =
            [
                new("StartButton", TagDataType.Bool, TagDirection.Input, "Bench", "DI:3"),
                new("StopButton", TagDataType.Bool, TagDirection.Input, "Bench", "DI:4"),
                new("SensorPart", TagDataType.Bool, TagDirection.Input, "Bench", "DI:5"),
                new("ConveyorRun", TagDataType.Bool, TagDirection.Output, "Bench", "Coil:10"),
                new("ClampDown", TagDataType.Bool, TagDirection.Output, "Bench", "Coil:11"),
                new("CycleCount", TagDataType.Int, TagDirection.Memory, "", "", true),
                new("SpeedPercent", TagDataType.Real, TagDirection.Memory, "", "")
            ]
        });
        package.EnsureValid();
        package.Write(boot);
        var start = new ProcessStartInfo(Path.Combine(directory, "DBI.Controller.Runtime.exe"))
        {
            WorkingDirectory = testRoot, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true,
            ArgumentList = { "--headless", "--no-autostart", "--pipe", pipe, "--data", data, "--boot", boot }
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot launch published Modbus test.");
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            await using var control = new NamedPipeRuntimeClient { AutoReconnect = false, StatusPollIntervalMs = 40 };
            Check(await control.ConnectAsync(new(pipe), ct), "Runtime not responding.");
            Check(control.LastStatus is { State: RuntimeState.Stopped } initial &&
                initial.Revision == package.Revision && !listener.Pending(), "Boot must remain at STOP.");
            var info = await control.GetDeploymentInfoAsync(CommandTarget.From(control.LastStatus!), ct);
            Check(info.Devices.Single().Endpoint == $"127.0.0.1:{port} · ID 7" && info.Routes.Count == 7,
                "Wrong deployment info");
            foreach (bool fault in new[] { false, true })
            {
                var plc = new LoopbackPlc();
                var exchange = plc.ServeAsync(listener, ct);
                async Task UntilAsync(Func<bool> completed, string step)
                {
                    var watch = Stopwatch.StartNew();
                    while (!completed())
                    {
                        if (exchange.Exception != null) throw exchange.Exception.GetBaseException();
                        Check(watch.Elapsed < TimeSpan.FromSeconds(6), step + " · " + control.LastStatus?.FaultMessage);
                        await Task.Delay(15, ct);
                    }
                }

                try
                {
                    await control.StartAsync(ct);
                    Check(control.LastStatus!.State == RuntimeState.Running, "Cannot RUN.");
                    await UntilAsync(() => Volatile.Read(ref plc.Reads) >= 9, "No I/O");
                    Check(!plc.Motor && !plc.Clamp, "Unexpected startup output");
                    plc.Start = true;
                    await UntilAsync(() => plc.Motor, "Motor start");
                    plc.Start = false;
                    plc.Part = true;
                    await UntilAsync(() => !plc.Motor && plc.Clamp, "PLC did not clamp the part");
                    var states = await control.GetDeviceStatesAsync(ct);
                    Check(states.Single() is { DriverId: "Bench", State: "Connected", Exchanges: > 2, AgeMs: >= 0, DurationMs: >= 0 },
                        "Missing live I/O statistics");
                    if (!fault)
                    {
                        int heartbeat = Volatile.Read(ref plc.Reads);
                        await CheckSecondWriterAsync(directory, package, testRoot, listener, ct);
                        await UntilAsync(() => Volatile.Read(ref plc.Reads) > heartbeat, "Original writer paused");
                        Check(plc.Clamp && !plc.Motor && control.LastStatus?.State == RuntimeState.Running,
                            "Duplicate writer affected primary Runtime.");
                    }
                    int prior = Volatile.Read(ref plc.ClampWrites);
                    if (fault)
                    {
                        plc.Reject = true;
                        await UntilAsync(() => control.LastStatus?.State == RuntimeState.Faulted, "Missing FAULT");
                        Check(control.LastStatus?.FaultMessage?.Contains("SensorPart", StringComparison.Ordinal) == true,
                            "Fault did not identify the rejected read");
                    }
                    else await control.StopAsync(ct);
                    await exchange.WaitAsync(ct);
                    Check(!plc.Motor && !plc.Clamp && plc.ClampWrites > prior && plc.MotorWrites == plc.ClampWrites &&
                        plc.Errors == (fault ? 1 : 0), "Failed final zero writes or retried rejected read");
                    if (fault)
                    {
                        await control.ResetAsync(ct);
                        Check(control.LastStatus?.Retain?.ReviewRequired == true, "RETAIN needs review after FAULT");
                    }
                    Check(control.LastStatus is { State: RuntimeState.Stopped, ForceCount: 0 }, "Expected STOP");
                    Console.WriteLine($"Published Modbus TCP + loopback · {(fault ? "FAULT/Reset" : "STOP")} · " +
                        $"{plc.Reads} reads, {plc.Writes} writes, motor/clamp zero confirmed");
                }
                finally
                {
                    if (!exchange.IsCompleted) await timeout.CancelAsync();
                    if (exchange.IsFaulted) await exchange;
                }
            }
            await control.ShutdownAsync(ct);
            await process.WaitForExitAsync(ct);
            Check(process.ExitCode == 0, $"Exit {process.ExitCode}");
        }
        finally
        {
            await timeout.CancelAsync();
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            string log = await output + await errors;
            if (process.ExitCode != 0) await Console.Error.WriteLineAsync(log);
        }
    }
}
