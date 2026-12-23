using System.Collections.Concurrent;
using System.Diagnostics;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Drivers;
using DBI.Controller.Runtime.Host;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Tests;

public sealed class OperationalRuntimeTests
{
    private static DeployRequest Program(bool run = false, bool auto = false, string project = "LineA") =>
        SampleAssembly.Deploy() with
        {
            Settings = new(10, auto, 100, 3, 400), ProjectName = project, StartAfterDeploy = run
        };

    [Fact]
    public async Task Deployment_PropagatesSettingsAndRevision_RequiresExplicitRun_AndRollsBackOnlyAfterStop()
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        var a = Program();
        var b = Program(true, true, "LineB") with { Settings = new(37, true, 250, 2, 1000) };

        Assert.True((await host.DeployAsync(a)).Ok);
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.False(host.GetStatus().CanRollback);
        Assert.Equal(a.Settings, host.GetStatus().Settings);

        Assert.True((await host.DeployAsync(b)).Ok);
        Assert.Equal(b.Settings, host.GetStatus().Settings);
        Assert.Equal(DeploymentBundle.Create(b).Revision, host.GetStatus().Revision);
        Assert.True(host.GetStatus().CanRollback);
        Assert.False((await host.RollbackAsync()).Ok);
        Assert.Equal("LineB", host.GetStatus().ProjectName);
        await host.StopAsync();

        Assert.True((await host.RollbackAsync()).Ok);
        Assert.Equal(a.Settings, host.GetStatus().Settings);
        Assert.Equal("LineA", host.GetStatus().ProjectName);
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.Equal(DeploymentBundle.Create(a).Revision, host.GetStatus().Revision);
        Assert.Contains(host.Journal.Read().Events, e => e.Action == "Rollback");
        Assert.True((await host.RollbackAsync()).Ok);
        Assert.Equal("LineB", host.GetStatus().ProjectName);
        Assert.Equal(RuntimeState.Stopped, host.State);
    }

    [Fact]
    public async Task CorruptManifestOrIncompleteDeployment_DoesNotAutoStart_RecoveryRestoresValidBackup()
    {
        using var temp = new TempStore();
        var store = temp.Store;
        store.Save(Program(project: "Station A"));
        store.Save(Program(auto: true, project: "Station B"));
        store.UpdateLastCleanState(RuntimeState.Running);
        string path = Path.Combine(temp.Root, "manifest.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("Station B", "Station C"));
        Assert.Null(store.Load());

        using var host = new RuntimeHost(store);
        Assert.False(await host.TryRestoreLastDeploymentAsync());
        Assert.NotNull(host.GetStatus().StorageError);
        Assert.Equal(RuntimeState.NoProgram, host.State);
        Assert.True((await host.RollbackAsync()).Ok);
        Assert.Equal("Station A", host.GetStatus().ProjectName);
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.Null(host.GetStatus().StorageError);
    }

    [Theory]
    [InlineData("other-project")]
    [InlineData("same-revision")]
    [InlineData("dll")]
    [InlineData("checksum")]
    [InlineData("missing")]
    public async Task Run_RechecksDeployedImageBeforeConnectingOrStarting(string change)
    {
        using var temp = new TempStore();
        var store = temp.Store;
        var spy = new ProgramSpy(_ => { });
        using var host = new RuntimeHost(store, new Swapper(spy));
        var program = Program(auto: true);
        Assert.True((await host.DeployAsync(program)).Ok);
        var before = host.GetStatus();
        switch (change)
        {
            case "other-project":
                store.Save(Program(auto: true, project: "Other"));
                store.UpdateLastCleanState(RuntimeState.Running);
                break;
            case "same-revision":
                store.Save(program);
                store.UpdateLastCleanState(RuntimeState.Running);
                break;
            case "dll":
                File.WriteAllBytes(Path.Combine(temp.Root, "program.dll"), [1, 2, 3]);
                break;
            case "checksum":
                File.AppendAllText(Path.Combine(temp.Root, "program.sha256"), new string(' ', 1024));
                break;
            case "missing":
                File.Delete(Path.Combine(temp.Root, "program.sha256"));
                break;
        }
        string path = Path.Combine(temp.Root, "manifest.json");
        string replaced = File.ReadAllText(path);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.StartAsync());
        Assert.Equal(replaced, File.ReadAllText(path));
        var after = host.GetStatus();
        Assert.NotNull(after.StorageError);
        Assert.Equal(before.RunId, after.RunId);
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(RuntimeState.Stopped, after.State);
        Assert.NotEqual(RuntimeState.Running, store.DecideStartupState(store.Load()));
        Assert.Equal(0, spy.Starts);
        Assert.Contains(host.Journal.Read().Events, e => e.Action == "Storage");
        Assert.True((await host.DeployAsync(program)).Ok);
        Assert.Null(host.GetStatus().StorageError);
        await host.StartAsync();
        Assert.Equal(1, spy.Starts);
        await host.StopAsync();
    }

    [Theory]
    [InlineData("program.dll")]
    [InlineData("program.sha256")]
    [InlineData("manifest.json")]
    public async Task StopRejectsCorruptDataAndResetAllowsRecoveryWithoutRestart(string file)
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        host.Safety.WriteToConsole = false;
        var program = RetainedProgram();
        Assert.True((await host.DeployAsync(program)).Ok);
        await host.StartAsync();
        await UntilAsync(() => host.Metrics.CycleCount >= 3);
        string path = Path.Combine(temp.Root, file);
        File.WriteAllText(path, "{");
        await Assert.ThrowsAsync<InvalidDataException>(() => host.StopAsync());
        Assert.Equal(RuntimeState.Faulted, host.State);
        Assert.Null(host.GetStatus().Retain!.SavedAt);
        Assert.True(File.Exists(Path.Combine(temp.Root, ".inhibit")));
        Assert.Equal("{", File.ReadAllText(path));
        await host.ResetAsync();
        Assert.Equal(RuntimeState.NoProgram, host.State);
        Assert.NotNull(host.GetStatus().StorageError);
        Assert.True((await host.DeployAsync(program)).Ok);
        Assert.Null(host.GetStatus().StorageError);
        await host.StartAsync();
        await UntilAsync(() => host.Metrics.CycleCount >= 2);
        await host.StopAsync();
        Assert.True(host.GetStatus().Retain!.SavedAt.HasValue);
    }

    [Fact]
    public async Task StopPreservesForeignManifestAndResetRequiresNewDeployment()
    {
        using var temp = new TempStore();
        var store = temp.Store;
        using var host = new RuntimeHost(store);
        Assert.True((await host.DeployAsync(Program(run: true))).Ok);
        string? activeRevision = host.GetStatus().Revision;
        store.Save(Program(auto: true, project: "Other"));
        var other = store.UpdateLastCleanState(RuntimeState.Running);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.StopAsync());
        Assert.Equal(RuntimeState.Faulted, host.State);
        Assert.Equal(activeRevision, host.GetStatus().Revision);
        Assert.True(host.Drivers.IoStopped);
        Assert.Equal(RuntimeState.Stopped, store.DecideStartupState(store.Load()));
        await host.ResetAsync();
        Assert.Equal(RuntimeState.NoProgram, host.State);
        Assert.Null(host.GetStatus().Revision);
        Assert.NotNull(host.GetStatus().StorageError);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Assert.Equal(other.Revision, store.Load()!.Manifest.Revision);
        Assert.Equal(RuntimeState.Running, store.Load()!.Manifest.LastCleanState);
        Assert.True((await host.DeployAsync(Program())).Ok);
        Assert.Null(host.GetStatus().StorageError);
        Assert.Equal(RuntimeState.Stopped, host.State);
    }

    [Fact]
    public async Task NoRunOrInhibitDirectory_DoesNotCountAsClearance()
    {
        using var temp = new TempStore();
        var store = temp.Store;
        using var host = new RuntimeHost(store);
        Assert.True((await host.DeployAsync(Program(auto: true))).Ok);
        Directory.CreateDirectory(store.NoRunFilePath);
        Assert.True(host.GetStatus().Maintenance);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
        Directory.Delete(store.NoRunFilePath);
        store.UpdateLastCleanState(RuntimeState.Running);
        Directory.CreateDirectory(Path.Combine(temp.Root, ".inhibit"));
        Assert.Equal(RuntimeState.Stopped, store.DecideStartupState(store.Load()));
    }

    [Fact]
    public async Task ConcurrentMonitoringDoesNotBlockManifestWritesOrMixRunAndProject()
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var request = Program(auto: true);
        var second = RetainedProgram();
        var firstRevision = DeploymentBundle.Create(request).Revision;
        var secondRevision = DeploymentBundle.Create(second).Revision;
        Assert.True((await host.DeployAsync(request)).Ok);
        var observer = temp.Store;
        var snapshots = new ConcurrentQueue<StatusResponse>();
        var observedRuns = new ConcurrentDictionary<Guid, byte>();
        var monitoring = Task.Factory.StartNew(() =>
        {
            while (!end.IsCancellationRequested)
            {
                _ = observer.Load();
                var status = host.GetStatus();
                if (status.Transition == null)
                {
                    snapshots.Enqueue(status);
                    if (status is { State: RuntimeState.Running, CycleCount: > 0 })
                        observedRuns.TryAdd(status.RunId, 0);
                }
                Thread.Yield();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await UntilAsync(() => !snapshots.IsEmpty);
            for (int i = 0; i < 8; i++)
            {
                Assert.True((await host.DeployAsync(i % 2 == 0 ? second : request)).Ok);
                await host.StartAsync();
                // Chờ đúng quan sát từ luồng đọc. Scan đầu tiên có thể xong ngay trước
                // khi luồng đó thức dậy, nhất là khi build và kiểm thử cùng lúc.
                Guid current = host.GetStatus().RunId;
                await UntilAsync(() => observedRuns.ContainsKey(current));
                await host.StopAsync();
                Assert.Null(host.GetStatus().StorageError);
            }
        }
        finally
        {
            await end.CancelAsync();
            await monitoring;
        }
        Assert.Equal(8, observedRuns.Count);
        Assert.Contains(snapshots, snapshot => snapshot.State == RuntimeState.Running);
        foreach (var group in snapshots.GroupBy(x => x.RunId))
        {
            var revision = Assert.Single(group.Select(x => x.Revision).Distinct());
            Assert.True(revision == firstRevision || revision == secondRevision);
            foreach (var sample in group)
            {
                Assert.Equal(revision == secondRevision, sample.Retain != null);
                Assert.Equal(revision == firstRevision ? request.Settings : second.Settings, sample.Settings);
                Assert.Null(sample.StorageError);
            }
        }
    }

    [Fact]
    public async Task ConnectFromStudio_CanInhibitAutostart_WithoutLosingDeployedSettings()
    {
        using var temp = new TempStore();
        var store = temp.Store;
        store.Save(Program(auto: true));
        store.UpdateLastCleanState(RuntimeState.Running);
        Assert.Equal(RuntimeState.Running, store.DecideStartupState(store.Load()));
        using var host = new RuntimeHost(store);
        Assert.False(await host.TryRestoreLastDeploymentAsync(allowAutoStart: false));
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.True(host.GetStatus().Settings!.AutoStart);
        Assert.Equal(RuntimeState.Stopped, store.DecideStartupState(store.Load()));
    }

    [Fact]
    public async Task FaultOrStop_RemovesForces_NonFiniteAndIncorrectTypeAndDirectionAreRejected()
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        var program = Program();
        program.TagRoutes.Add(new("Speed", TagDataType.Real, TagDirection.Memory, "", ""));
        program.TagRoutes.Add(new("Batch", TagDataType.Int, TagDirection.Memory, "", ""));
        Assert.True((await host.DeployAsync(program)).Ok);
        Assert.False(host.SetSimulationInput(new("StartButton", "true")).Ok);
        Assert.False(host.ForceTag(new("Speed", "7", true)).Ok);

        await host.StartAsync();
        Assert.False(host.WriteTag(new("StartButton", "false")).Ok);
        Assert.False(host.SetSimulationInput(new("ConveyorRun", "true")).Ok);
        Assert.False(host.SetSimulationInput(new("Batch", "10")).Ok);
        Assert.False(host.SetSimulationInput(new("StartButton", "1")).Ok);
        Assert.False(host.WriteTag(new("Speed", "1e9999")).Ok);
        Assert.False(host.ForceTag(new("Batch", "0.5", true)).Ok);
        Assert.False(host.ForceTag(new("Missing", "false", true)).Ok);
        Assert.True(host.WriteTag(new("Speed", "9.5")).Ok);
        Assert.Equal(9.5f, host.ReadTags()["Speed"]);
        Assert.True(host.ForceTag(new("Speed", "10.25", true)).Ok);
        Assert.Equal(10.25f, host.ReadTags()["Speed"]);
        Assert.False(host.WriteTag(new("Speed", "2")).Ok);
        Assert.True(host.ForceTag(new("Speed", "", false)).Ok);
        Assert.Equal(9.5f, host.ReadTags()["Speed"]);
        Assert.True(host.ForceTag(new("ConveyorRun", "true", true)).Ok);
        Assert.Equal(1, host.GetStatus().ForceCount);
        await host.StopAsync();
        Assert.Empty(host.GetForces());
        Assert.Equal(false, host.ReadTags()["ConveyorRun"]);
        Assert.False(host.WriteTag(new("Batch", "10")).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlineChangesAreAppliedAtTheNextScanBoundary(bool force)
    {
        using var temp = new TempStore();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        int count = 0;
        bool before = true, after = true;
        var spy = new ProgramSpy(memory =>
        {
            if (Interlocked.Increment(ref count) == 1)
            {
                before = memory.GetBool("Flag");
                entered.Set();
                resume.Wait(TimeSpan.FromSeconds(5));
                after = memory.GetBool("Flag");
            }
            memory.SetBool("ConveyorRun", memory.GetBool("Flag"));
        });
        using var host = new RuntimeHost(temp.Store, new Swapper(spy));
        var request = Program(true) with { Settings = new(20, WatchdogMs: 2500) };
        request.TagRoutes.Add(new("Flag", TagDataType.Bool, TagDirection.Memory, "", ""));
        Assert.True((await host.DeployAsync(request)).Ok);
        Task<WriteTagResponse> pending;
        try
        {
            await UntilAsync(() => entered.IsSet);
            var run = host.GetStatus().RunId;
            pending = force ? host.ForceTagAsync(new("Flag", "true", true, run))
                : host.WriteTagAsync(new("Flag", "true", run));
            Assert.False(pending.IsCompleted);
            Assert.False((await host.WriteTagAsync(new("Flag", "false", run))).Ok);
            Assert.Equal(false, host.ReadTags()["Flag"]);
            Assert.Empty(host.GetForces());
        }
        finally { resume.Set(); }
        Assert.True((await pending).Ok);
        await UntilAsync(() => host.Metrics.CycleCount >= 2);
        Assert.False(before);
        Assert.False(after);
        Assert.Equal(true, host.ReadTags()["ConveyorRun"]);
        Assert.Equal(force ? 1 : 0, host.GetStatus().ForceCount);
    }

    [Fact]
    public async Task StopCancelsPendingWriteAndStaleCommandsAreRejectedAfterRestart()
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        var request = Program(true) with { Settings = new(3000, WatchdogMs: 500, IoTimeoutMs: 6000) };
        request.TagRoutes.Add(new("Flag", TagDataType.Bool, TagDirection.Memory, "", ""));
        Assert.True((await host.DeployAsync(request)).Ok);
        await UntilAsync(() => host.Metrics.CycleCount > 0);
        var old = host.GetStatus().RunId;
        using var cancel = new CancellationTokenSource();
        var force = host.ForceTagAsync(new("Flag", "true", true, old), cancel.Token);
        await cancel.CancelAsync();
        Assert.False((await force).Ok);
        var write = host.WriteTagAsync(new("Flag", "true", old));
        Assert.False(write.IsCompleted);
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False((await write).Ok);
        Assert.Empty(host.GetForces());
        await host.StartAsync();
        Assert.False((await host.WriteTagAsync(new("Flag", "true", old))).Ok);
        Assert.False((await host.ForceTagAsync(new("Flag", "true", true, old))).Ok);
        Assert.False((await host.SetSimulationInputAsync(new("StartButton", "true", old))).Ok);
        await UntilAsync(() => host.Metrics.CycleCount > 0);
        Assert.Equal(false, host.ReadTags()["Flag"]);
    }

    [Fact]
    public async Task InvalidConfiguration_DoesNotStopAnAlreadyRunningProgram()
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        var original = Program(run: true);
        Assert.True((await host.DeployAsync(original)).Ok);
        var bad = Program(project: "Invalid");
        bad.TagRoutes.Add(new("ConveyorRun", TagDataType.Real, TagDirection.Memory, "", ""));
        Assert.Equal(ErrorCodes.InvalidConfiguration, (await host.DeployAsync(bad)).ErrorCode);
        Assert.False((await host.DeployAsync(original with { Settings = new(0) })).Ok);
        Assert.Equal(RuntimeState.Running, host.State);
        Assert.Equal(DeploymentBundle.Create(original).Revision, host.GetStatus().Revision);
    }

    private sealed class ProgramSpy(Action<IMemoryImage> action) : IControllerProgramContract
    {
        private IMemoryImage? _memory;
        public int Starts;
        public int Stops;
        public void Initialize(IMemoryImage memoryImage) => _memory = memoryImage;
        public void OnStart() => Interlocked.Increment(ref Starts);
        public void Execute() => action(_memory!);
        public void OnStop() => Interlocked.Increment(ref Stops);
    }

    private sealed class Swapper(ProgramSpy program) : IProgramSwapper
    {
        public Task<SwapResult> SwapAsync(byte[] bytes, SwapMode mode, IMemoryImage image, CancellationToken ct)
        {
            program.Initialize(image);
            return Task.FromResult(new SwapResult(true, program));
        }
        public void Unload() { }
    }

    [Fact]
    public async Task IndependentWatchdog_FaultsWhileExecuteIsBlocked_PreventsRestartAndLateOutputs()
    {
        using var temp = new TempStore();
        using var resume = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var spy = new ProgramSpy(memory =>
        {
            entered.Set();
            resume.Wait(TimeSpan.FromSeconds(15));
            memory.SetBool("ConveyorRun", true);
        });
        using var host = new RuntimeHost(temp.Store, new Swapper(spy));
        host.Safety.WriteToConsole = false;
        var request = Program(run: true, auto: true) with { Settings = new(10, true, 100, 2, 400) };
        try
        {
            Assert.True((await host.DeployAsync(request)).Ok);
            await UntilAsync(() => entered.IsSet);
            var forcing = host.ForceTagAsync(new("ConveyorRun", "true", true));
            Assert.False(forcing.IsCompleted);
            await UntilAsync(() => host.State == RuntimeState.Faulted && temp.Store.Load()?.Manifest.LastCleanState == RuntimeState.Faulted);
            Assert.False((await forcing).Ok);
            Assert.Null(host.ReadPublishedTags());
            Assert.Contains("Watchdog", host.GetStatus().FaultMessage);
            Assert.Empty(host.GetForces());
            Assert.Equal(RuntimeState.Stopped, temp.Store.DecideStartupState(temp.Store.Load()));
            await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
            Assert.False((await host.DeployAsync(Program())).Ok);
            Assert.Equal(1, spy.Starts);
        }
        finally { resume.Set(); }
        await host.ResetAsync();
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.Equal(false, host.ReadTags()["ConveyorRun"]);
        Assert.Equal(1, spy.Stops);
        await host.StopAsync();
        Assert.Equal(1, spy.Stops);
    }

    [Fact]
    public async Task Overruns_AreCounted_WithoutRunningMissedCyclesBackToBack()
    {
        using var temp = new TempStore();
        var spy = new ProgramSpy(_ => Thread.Sleep(32));
        using var host = new RuntimeHost(temp.Store, new Swapper(spy));
        Assert.True((await host.DeployAsync(Program(run: true) with { Settings = new(10, false, 500) })).Ok);
        await UntilAsync(() => host.Metrics.CycleCount >= 4);
        await host.StopAsync();
        Assert.True(host.Metrics.MissedCycles >= 8);
        Assert.True(host.Metrics.OverrunCount >= 4);
        Assert.Equal(RuntimeState.Stopped, host.State);
    }

    private sealed class Device(string name) : IHardwareDriver
    {
        public string DriverId => name;
        public ConnectionState State { get; private set; }
        public string? LastError => null;
        public int Reads;
        public readonly ConcurrentQueue<(string Name, bool Value)> Writes = [];
        public Action? OnConnect;
        public Action<int>? OnRead;
        public Action<string, bool>? OnWrite;

        public Task ConnectAsync(CancellationToken ct)
        {
            OnConnect?.Invoke();
            State = ConnectionState.Connected;
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken ct)
        {
            State = ConnectionState.Disconnected;
            return Task.CompletedTask;
        }
        public Task ReadInputsAsync(IMemoryImage image, IReadOnlyList<TagRoute> routes, CancellationToken ct)
        {
            int count = Interlocked.Increment(ref Reads);
            OnRead?.Invoke(count);
            foreach (var tag in routes.Where(t => t.Direction == TagDirection.Input)) image.SetRawInput(tag.TagName, true);
            return Task.CompletedTask;
        }
        public Task WriteOutputsAsync(IMemoryImage image, IReadOnlyList<TagRoute> routes, CancellationToken ct)
        {
            foreach (var tag in routes.Where(t => t.Direction == TagDirection.Output))
            {
                bool value = image.GetRawOutputBool(tag.TagName);
                Writes.Enqueue((tag.TagName, value));
                OnWrite?.Invoke(tag.TagName, value);
            }
            return Task.CompletedTask;
        }
    }

    private static DeployRequest MockProgram(params Device[] devices) => new([1],
        devices.SelectMany(d => new TagRoute[]
        {
            new(d.DriverId + "Input", TagDataType.Bool, TagDirection.Input, d.DriverId, "0"),
            new(d.DriverId + "Output", TagDataType.Bool, TagDirection.Output, d.DriverId, "0")
        }).ToList(),
        devices.Select(d => new DeviceSpec(d.DriverId, "Test", new())).ToList(),
        Settings: new(10, true, 200, 3, 300), ProjectName: "Unit");

    private static RuntimeHost CreateMockHost(TempStore folder, params Device[] devices)
    {
        var factory = new DriverFactory();
        factory.Register("Test", spec => devices.Single(d => d.DriverId == spec.Name));
        var spy = new ProgramSpy(memory =>
        {
            foreach (var d in devices)
                memory.SetBool(d.DriverId + "Output", memory.GetBool(d.DriverId + "Input"));
        });
        var host = new RuntimeHost(folder.Store, new Swapper(spy), factory);
        host.Safety.WriteToConsole = false;
        return host;
    }

    private static RuntimeHost WriterHost(TempStore folder, Device device)
    {
        var factory = new DriverFactory();
        factory.Register("Modbus", _ => device);
        return new RuntimeHost(folder.Store,
            new Swapper(new ProgramSpy(m => m.SetBool("Motor", true))), factory);
    }

    private static DeployRequest WriterProgram(string name, int port) => new([1],
        [new("Motor", TagDataType.Bool, TagDirection.Output, name, "Coil:2")],
        [new(name, "Modbus", new() { ["ip"] = "127.0.0.1", ["port"] = port.ToString() })],
        Settings: new(20, false, 500, 3, 1000), ProjectName: name, StartAfterDeploy: false);

    [Fact]
    public async Task OutputOwnerSurvivesStopUntilFinalWriteAndBlocksAnotherRuntimeBeforeConnect()
    {
        using var temp1 = new TempStore();
        using var temp2 = new TempStore();
        using var flush = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var plc = new Device("Line1") { OnWrite = (_, value) =>
        {
            if (value) return;
            flush.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        }};
        var other = new Device("Line2");
        using var first = WriterHost(temp1, plc);
        using var second = WriterHost(temp2, other);
        Assert.True((await first.DeployAsync(WriterProgram("Line1", 31001))).Ok);
        Assert.True((await second.DeployAsync(WriterProgram("Line2", 31001))).Ok);
        await first.StartAsync();
        await UntilAsync(() => plc.Writes.Any(x => x.Value));
        var stop = first.StopAsync();
        try
        {
            await UntilAsync(() => flush.IsSet);
            var conflict = await Assert.ThrowsAsync<OutputBusyException>(second.StartAsync);
            Assert.Contains("Line2", conflict.Message);
            Assert.Contains("127.0.0.1:31001", conflict.Message);
            Assert.Contains(second.Journal.Read().Events, e => e.Action == "OutputBusy");
            Assert.Equal(RuntimeState.Stopped, second.State);
            Assert.Null(second.GetStatus().StorageError);
            Assert.Equal(0, other.Reads);
            Assert.Empty(other.Writes);
            Assert.False(stop.IsCompleted);
        }
        finally { release.Set(); }
        await stop;
        await second.StartAsync();
        await UntilAsync(() => other.Writes.Any(x => x.Value));
        await second.StopAsync();
        Assert.False(other.Writes.Last().Value);
        await first.StartAsync();
        await first.StopAsync();
    }

    [Fact]
    public async Task OutputOwnerStaysWithFaultedRuntimeUntilReset()
    {
        using var temp1 = new TempStore();
        using var temp2 = new TempStore();
        var plc = new Device("A") { OnRead = n => { if (n == 4) throw new IOException("Input offline"); } };
        var other = new Device("B");
        using var first = WriterHost(temp1, plc);
        first.Safety.WriteToConsole = false;
        using var second = WriterHost(temp2, other);
        Assert.True((await first.DeployAsync(WriterProgram("A", 31002))).Ok);
        Assert.True((await second.DeployAsync(WriterProgram("B", 31002))).Ok);
        await first.StartAsync();
        await UntilAsync(() => first.State == RuntimeState.Faulted && first.Drivers.IoStopped);
        await Assert.ThrowsAsync<OutputBusyException>(second.StartAsync);
        Assert.Empty(other.Writes);
        Assert.False(plc.Writes.Last().Value);
        await first.ResetAsync();
        await second.StartAsync();
        await UntilAsync(() => other.Writes.Any(x => x.Value));
        await second.StopAsync();
    }

    [Fact]
    public async Task SimulationHasInputTimingsAndCountersScopedToEachRun()
    {
        using var temp = new TempStore();
        using var host = new RuntimeHost(temp.Store);
        Assert.True((await host.DeployAsync(Program())).Ok);
        DeviceStateSnapshot Sample() => Assert.Single(host.Drivers.GetDeviceStates());
        Assert.Equal(0, Sample().Exchanges);
        Assert.Null(Sample().AgeMs);
        Assert.Null(Sample().DurationMs);
        await host.StartAsync();
        await UntilAsync(() => host.Metrics.CycleCount >= 5);
        var running = Sample();
        Assert.True(running.Exchanges >= 6);
        Assert.True(running.DurationMs >= 0 && running.AgeMs >= 0);
        await host.StopAsync();
        var stopped = Sample();
        Assert.InRange(stopped.Exchanges - host.Metrics.CycleCount, 1, 2);
        Assert.Null(stopped.AgeMs);
        Assert.True(stopped.DurationMs >= 0);
        await host.StartAsync();
        await UntilAsync(() => host.Metrics.CycleCount >= 1);
        Assert.InRange(Sample().Exchanges - host.Metrics.CycleCount, 0, 2);
        await host.StopAsync();
    }

    [Fact]
    public async Task OversizedInt16WritesAndForcesAreRejectedWithoutTrippingRunningPlc()
    {
        using var temp = new TempStore();
        var factory = new DriverFactory();
        factory.Register("Modbus", spec => new Device(spec.Name));
        using var host = new RuntimeHost(temp.Store, new Swapper(new ProgramSpy(_ => { })), factory);
        var request = new DeployRequest([1], [
            new("Value", TagDataType.Int, TagDirection.Output, "PLC", "HR:18"),
            new("Counter", TagDataType.Int, TagDirection.Memory, "", "")],
            [new("PLC", "Modbus", new() { ["ip"] = "127.0.0.1" })], ProjectName: "Test", StartAfterDeploy: true);
        Assert.True((await host.DeployAsync(request)).Ok);
        Assert.Contains("Int16", host.WriteTag(new("Value", "-32769")).Error);
        Assert.Contains("Int16", host.ForceTag(new("Value", "32768", true)).Error);
        Assert.Empty(host.GetForces());
        Assert.True(host.WriteTag(new("Value", "-32768")).Ok);
        Assert.True(host.WriteTag(new("Counter", "2147483647")).Ok);
        Assert.True(host.SetForce("Value", 32767, true));
        await UntilAsync(() => host.Metrics.CycleCount > 1);
        Assert.Equal(RuntimeState.Running, host.State);
        await host.StopAsync();
        Assert.Empty(host.GetForces());
    }

    [Fact]
    public async Task HungDevice_DoesNotBlockScan_StaleInputTripsFault_AndOtherDeviceIsFlushedImmediately()
    {
        using var temp = new TempStore();
        using var release = new ManualResetEventSlim();
        var slow = new Device("Slow") { OnRead = n => { if (n > 1) release.Wait(TimeSpan.FromSeconds(10)); } };
        var fast = new Device("Fast");
        using var host = CreateMockHost(temp, slow, fast);
        try
        {
            Assert.True((await host.DeployAsync(MockProgram(slow, fast))).Ok);
            await UntilAsync(() => host.State == RuntimeState.Faulted || (slow.Reads > 1 && fast.Reads > 5));
            Assert.True(fast.Reads > 5, $"Slow reads {slow.Reads} · Fast reads {fast.Reads} · {host.Metrics} · {host.GetStatus().FaultMessage}");
            Assert.True(host.Metrics.CycleCount >= 4);
            Assert.Contains(("FastOutput", true), fast.Writes);
            await UntilAsync(() => host.State == RuntimeState.Faulted && fast.Writes.Last().Value == false);
            Assert.Contains("Slow", host.GetStatus().FaultMessage);
            await UntilAsync(() => temp.Store.DecideStartupState(temp.Store.Load()) == RuntimeState.Stopped);
            Assert.False(host.Drivers.IoStopped);
        }
        finally { release.Set(); }
        await UntilAsync(() => host.Drivers.IoStopped);
        await host.ResetAsync();
        Assert.Equal(("SlowOutput", false), slow.Writes.Last());
        Assert.Equal(RuntimeState.Stopped, host.State);
    }

    [Fact]
    public async Task Stop_InhibitsRestartBeforeSlowAcknowledgement_AndRepeatedRunUsesFreshWorker()
    {
        using var temp = new TempStore();
        using var release = new ManualResetEventSlim();
        var device = new Device("PLC") { OnWrite = (_, value) => { if (!value) release.Wait(TimeSpan.FromSeconds(8)); } };
        using var host = CreateMockHost(temp, device);
        Assert.True((await host.DeployAsync(MockProgram(device))).Ok);
        await UntilAsync(() => device.Writes.Any(x => x.Value));
        var stop = host.StopAsync();
        try
        {
            await UntilAsync(() => device.Writes.Any(x => !x.Value));
            Assert.False(stop.IsCompleted);
            Assert.Equal(RuntimeState.Stopped, temp.Store.DecideStartupState(temp.Store.Load()));
        }
        finally { release.Set(); }
        await stop;
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.Equal(ConnectionState.Disconnected, device.State);
        await host.StartAsync();
        await UntilAsync(() => device.Writes.Last().Value);
        await host.StopAsync();
        Assert.Equal(("PLCOutput", false), device.Writes.Last());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IoFailureDuringStop_FlushesZerosButKeepsLastCleanCheckpoint(bool duringRead)
    {
        using var temp = new TempStore();
        using var release = new ManualResetEventSlim();
        using var waiting = new ManualResetEventSlim();
        var device = new Device("PLC");
        var request = MockProgram(device);
        request.TagRoutes.Add(new("Batch", TagDataType.Int, TagDirection.Memory, "", "", true));
        using var host = CreateMockHost(temp, device);
        Assert.True((await host.DeployAsync(request)).Ok);
        await UntilAsync(() => device.Writes.Any(w => w.Value));
        await host.StopAsync();
        var saved = host.GetStatus().Retain!.SavedAt;
        Assert.NotNull(saved);
        void Fail()
        {
            waiting.Set();
            release.Wait(TimeSpan.FromSeconds(6));
            throw new IOException("Exchange rejected by PLC");
        }
        while (device.Writes.TryDequeue(out _)) { }
        if (duringRead) device.OnRead = _ => { if (device.Writes.Any(w => w.Value)) Fail(); };
        else device.OnWrite = (_, value) => { if (value) Fail(); };
        await host.StartAsync();
        await UntilAsync(() => waiting.IsSet);
        var stop = host.StopAsync();
        try
        {
            await UntilAsync(() => host.IsTransitioning && File.Exists(Path.Combine(temp.Root, ".inhibit")));
            Assert.False(stop.IsCompleted);
        }
        finally { release.Set(); }
        try
        {
            await stop;
            Assert.Fail("STOP cần báo lỗi nếu lần trao đổi cuối bị PLC từ chối.");
        }
        catch (IOException io) { Assert.Contains("Exchange rejected by PLC", io.Message); }
        Assert.Equal(RuntimeState.Faulted, host.State);
        Assert.Equal(("PLCOutput", false), device.Writes.Last());
        Assert.Equal(saved, host.GetStatus().Retain!.SavedAt);
        Assert.Equal(RuntimeState.Stopped, temp.Store.DecideStartupState(temp.Store.Load()));
        await host.ResetAsync();
        Assert.True(host.GetStatus().Retain!.ReviewRequired);
    }

    [Fact]
    public async Task ConnectTimeout_DoesNotBlockCommandLoopOrPublishAnyOutput()
    {
        using var temp = new TempStore();
        using var release = new ManualResetEventSlim();
        var device = new Device("Offline") { OnConnect = () => release.Wait(TimeSpan.FromSeconds(10)) };
        using var host = CreateMockHost(temp, device);
        try
        {
            var result = await host.DeployAsync(MockProgram(device)).WaitAsync(TimeSpan.FromSeconds(6));
            Assert.False(result.Ok);
            Assert.Equal(RuntimeState.Faulted, host.State);
            Assert.Empty(device.Writes);
            await Assert.ThrowsAsync<InvalidOperationException>(host.ResetAsync);
        }
        finally { release.Set(); }
        await UntilAsync(() => host.Drivers.IoStopped);
        await host.ResetAsync();
        Assert.Empty(device.Writes);
    }

    [Fact]
    public async Task OutputFlushFailure_RaisesFault_TriesOtherOutputs_ThenAllowsRecoveryAndRedeploy()
    {
        using var temp = new TempStore();
        var bad = new Device("Bad")
        {
            OnWrite = (name, value) => { if (!value && name == "BadOutput") throw new IOException("No acknowledgement"); }
        };
        var good = new Device("Good");
        var request = MockProgram(bad, good);
        request.TagRoutes.Add(new("Other", TagDataType.Bool, TagDirection.Output, "Bad", "1"));
        using var host = CreateMockHost(temp, bad, good);
        Assert.True((await host.DeployAsync(request)).Ok);
        await UntilAsync(() => bad.Writes.Any() && good.Writes.Any());
        await Assert.ThrowsAsync<IOException>(host.StopAsync);
        Assert.Equal(RuntimeState.Faulted, host.State);
        Assert.Contains("BadOutput", host.GetStatus().FaultMessage);
        Assert.Equal(("Other", false), bad.Writes.Last());
        Assert.Equal(("GoodOutput", false), good.Writes.Last());
        await host.ResetAsync();
        Assert.True((await host.DeployAsync(MockProgram(good) with { StartAfterDeploy = false })).Ok);
    }

    [Fact]
    public async Task Server_RejectsMissingHandshake_AndStatusCanStillBeReadAfterInvalidRequest()
    {
        await using var fixture = new IpcFixture();
        await using var client = await fixture.ConnectClientAsync(handshake: false);
        Assert.False((await client.SendAsync(IpcFixture.Request(CommandType.Start))).Ok);
        var handshake = new HandshakeRequest("test", ProtocolConstants.ProtocolVersion);
        Assert.True((await client.SendAsync(IpcFixture.Request(CommandType.Handshake, handshake))).Ok);
        Assert.True((await client.SendAsync(IpcFixture.Request(CommandType.GetStatus))).Ok);
    }

    [Fact]
    public async Task LocalNamedPipe_RejectsRemoteTargetsAndReportsCoherentStopAfterConcurrentRequests()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false };
        Assert.False(await client.ConnectAsync(new(fixture.PipeName, "unavailable.invalid")));
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        Assert.True((await client.DeployProjectAsync(Program(run: true))).Ok);
        var reads = Enumerable.Range(0, 24).Select(_ => client.GetEventsAsync()).ToList();
        await client.StopAsync();
        await Task.WhenAll(reads);
        Assert.Equal(RuntimeState.Stopped, client.LastStatus!.State);
        Assert.All(reads, task => Assert.True(task.IsCompletedSuccessfully));
    }

    [Fact]
    public void Journal_RetainsBoundedHistory_AndSkipsTornLastLineAfterRestart()
    {
        using var temp = new TempStore();
        var journal = new RuntimeJournal(temp.Root);
        for (int n = 0; n < 510; n++) journal.Record("test", n.ToString());
        File.AppendAllText(Path.Combine(temp.Root, "events.jsonl"), "{");
        var events = new RuntimeJournal(temp.Root).Read().Events;
        Assert.Equal(500, events.Count);
        Assert.Equal("509", events.First().Message);
        Assert.Equal("10", events.Last().Message);
        new RuntimeJournal(temp.Root).Record("test", "after restart");
        Assert.Equal("after restart", new RuntimeJournal(temp.Root).Read().Events.First().Message);
    }

    [Fact]
    public async Task StopDuringConnectionCannotTurnIntoDelayedRun()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var device = new Device("PLC")
        {
            OnConnect = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
        };
        var factory = new DriverFactory();
        factory.Register("Test", _ => device);
        await using var fixture = new IpcFixture(factory);
        await using var client = new NamedPipeRuntimeClient { StatusPollIntervalMs = 40, AutoReconnect = false };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        var program = MockProgram(device) with
        {
            AssemblyBytes = SampleAssembly.Bytes, Settings = new(20, true, IoTimeoutMs: 8000), StartAfterDeploy = false
        };
        Assert.True((await client.DeployProjectAsync(program)).Ok);
        var start = client.StartAsync();
        try
        {
            await UntilAsync(() => entered.IsSet && client.LastStatus?.Transition == "Starting");
            var stop = client.StopAsync();
            await UntilAsync(() => client.LastStatus?.Transition == "Stopping");
            Assert.False(stop.IsCompleted);
            release.Set();
            var failure = await Record.ExceptionAsync(async () => await start.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.IsType<InvalidOperationException>(failure);
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(RuntimeState.Stopped, client.LastStatus!.State);
            Assert.Null(client.LastStatus.Transition);
            Assert.Empty(device.Writes);
            Assert.Equal(0, fixture.Host.Metrics.CycleCount);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task TestConnectionDoesNotHoldStopOrStatusBehindBlockingDriver()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        var factory = new DriverFactory();
        factory.Register("Test", _ => new Device("Probe")
        {
            OnConnect = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
        });
        await using var fixture = new IpcFixture(factory);
        await using var client = new NamedPipeRuntimeClient { StatusPollIntervalMs = 30, AutoReconnect = false };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        Assert.True((await client.DeployProjectAsync(Program(run: true))).Ok);
        var probe = client.TestDeviceConnectionAsync(new("Probe", "Test", new()));
        try
        {
            await UntilAsync(() => entered.IsSet);
            await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(probe.IsCompleted);
            Assert.Equal(RuntimeState.Stopped, client.LastStatus!.State);
        }
        finally { release.Set(); }
        Assert.True((await probe).Ok);
    }

    private sealed class PendingLoad : IProgramSwapper
    {
        public TaskCompletionSource<SwapResult> Load { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<SwapResult> SwapAsync(byte[] bytes, SwapMode mode, IMemoryImage image, CancellationToken ct) =>
            Load.Task.WaitAsync(ct);
        public void Unload() { }
    }

    [Fact]
    public async Task HungInitializeHasDeadlineAndMustFinishBeforeReset()
    {
        using var store = new TempStore();
        var swapper = new PendingLoad();
        using var host = new RuntimeHost(store.Store, swapper);
        try
        {
            var result = await host.DeployAsync(Program(run: true)).WaitAsync(TimeSpan.FromSeconds(9));
            Assert.False(result.Ok);
            Assert.Contains("Initialize", result.Error);
            Assert.Equal(RuntimeState.Faulted, host.State);
            await Assert.ThrowsAsync<InvalidOperationException>(host.ResetAsync);
            await Assert.ThrowsAsync<InvalidOperationException>(host.StartAsync);
            Assert.False(store.Store.HasDeployment);
        }
        finally { swapper.Load.TrySetResult(new(true, new ProgramSpy(_ => { }))); }
        for (int i = 0; i < 40 && host.State == RuntimeState.Faulted; i++)
        {
            try { await host.ResetAsync(); }
            catch (InvalidOperationException) { await Task.Delay(20); }
        }
        Assert.Equal(RuntimeState.NoProgram, host.State);
        Assert.Null(host.GetStatus().Revision);
        Assert.Equal(0, host.Metrics.CycleCount);
    }

    [Fact]
    public async Task MonitoringNeverPublishesIntermediateOutputsDuringExecute()
    {
        using var temp = new TempStore();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var program = new ProgramSpy(m =>
        {
            if (entered.IsSet) return;
            m.SetBool("ConveyorRun", true);
            entered.Set();
            resume.Wait(TimeSpan.FromSeconds(4));
            m.SetBool("ConveyorRun", false);
        });
        using var host = new RuntimeHost(temp.Store, new Swapper(program));
        Assert.True((await host.DeployAsync(Program(true) with { Settings = new(20, WatchdogMs: 2000) })).Ok);
        try
        {
            await UntilAsync(() => entered.IsSet);
            Assert.True((bool)host.ReadTags()["ConveyorRun"]);
            Assert.Null(host.ReadPublishedTags());
        }
        finally { resume.Set(); }
        await UntilAsync(() => host.Metrics.CycleCount > 0 && host.ReadPublishedTags()?["ConveyorRun"] is false);
    }

    [Fact]
    public async Task ReleaseAllForcesChecksTheConfirmedValuesAndReleasesThemInOneScan()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false, StatusPollIntervalMs = 50 };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        Assert.True((await client.DeployProjectAsync(Program(true))).Ok);
        Assert.True(await client.ForceTagAsync("StartButton", true, true));
        Assert.True(await client.ForceTagAsync("StopButton", true, true));
        var first = await client.GetForcesAsync();
        Assert.Equal(2, first.Count);
        Assert.True(await client.ForceTagAsync("StartButton", false, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReleaseAllForcesAsync(first));
        var checkedList = await client.GetForcesAsync();
        Assert.Equal(2, checkedList.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ReleaseAllForcesAsync([checkedList[1], checkedList[1]]));
        var capture = await client.StartTraceAsync(new(client.LastStatus!.RunId, ["StartButton", "StopButton"],
            TraceTrigger.Falling, "StopButton", Samples: 15, PreTrigger: 5));
        await UntilAsync(() => fixture.Host.ReadTrace(capture.TraceId).Samples.Count == 5);
        await client.ReleaseAllForcesAsync(checkedList);
        Assert.Empty(await client.GetForcesAsync());
        await UntilAsync(() => fixture.Host.ReadTrace(capture.TraceId).State == TraceState.Complete);
        var trace = await client.ReadTraceAsync(capture.TraceId);
        Assert.All(trace.Samples.Take(5), sample => Assert.Equal(3, sample.Forced));
        Assert.All(trace.Samples.Skip(5), sample => Assert.Equal(0, sample.Forced));
        Assert.Contains(await client.GetEventsAsync(), e => e.Action == "ReleaseAll");
        await client.StopAsync();
    }

    [Fact]
    public async Task PendingForceDoesNotBlockStopOverIpc()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false, StatusPollIntervalMs = 50 };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        var request = Program(true) with { Settings = new(5000, IoTimeoutMs: 6000) };
        Assert.True((await client.DeployProjectAsync(request)).Ok);
        await UntilAsync(() => client.LastStatus?.CycleCount > 0);
        var pending = client.ForceTagAsync("ConveyorRun", true, true);
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);
        await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(await pending);
        Assert.Equal(RuntimeState.Stopped, fixture.Host.State);
        Assert.Empty(await client.GetForcesAsync());
    }

    [Fact]
    public async Task SignalCaptureWaitsForEdgeRetainsPrehistoryAndIsReadOnlyAfterStop()
    {
        using var temp = new TempStore();
        int step = 0, input = 0;
        var program = new ProgramSpy(memory =>
        {
            var count = Interlocked.Increment(ref step);
            memory.SetInt("Count", count);
            memory.SetFloat("Level", count * 0.125f);
            memory.SetBool("ConveyorRun", Volatile.Read(ref input) != 0);
        });
        using var host = new RuntimeHost(temp.Store, new Swapper(program));
        var request = Program(true) with { Settings = new(5, WatchdogMs: 1000) };
        request.TagRoutes.Add(new("Count", TagDataType.Int, TagDirection.Memory, "", ""));
        request.TagRoutes.Add(new("Level", TagDataType.Real, TagDirection.Memory, "", ""));
        Assert.True((await host.DeployAsync(request)).Ok);
        var run = host.GetStatus().RunId;
        Assert.True((await host.ForceTagAsync(new("StartButton", "true", true, run))).Ok);
        TraceSettings settings = new(run, ["ConveyorRun", "Count", "Level", "StartButton"], TraceTrigger.Rising,
            "ConveyorRun", Threshold: 500, Samples: 32, PreTrigger: 12);
        Assert.Throws<InvalidOperationException>(() => host.StartTrace(settings with { RunId = Guid.NewGuid() }));
        Assert.Throws<ArgumentException>(() => host.StartTrace(settings with { Tags = ["NotFound"] }));
        Assert.Throws<ArgumentException>(() => host.StartTrace(settings with { Samples = 1 }));
        Assert.Throws<ArgumentException>(() => host.StartTrace(settings with { Samples = 4097 }));
        Assert.Throws<ArgumentException>(() => host.StartTrace(settings with { PreTrigger = 32 }));
        Assert.Throws<ArgumentException>(() => host.StartTrace(settings with { TriggerTag = "Missing" }));
        Assert.Throws<ArgumentException>(() => host.StartTrace(settings with { Tags = ["Count", "COUNT"] }));
        var recording = host.StartTrace(settings);
        Assert.Throws<InvalidOperationException>(() => host.StartTrace(settings));
        Assert.Throws<InvalidOperationException>(() => host.ReadTrace(Guid.NewGuid(), true));
        long start = host.Metrics.CycleCount;
        await UntilAsync(() => host.Metrics.CycleCount > start + 75);
        var waiting = host.ReadTrace(recording.TraceId);
        Assert.Equal(TraceState.Waiting, waiting.State);
        Assert.Equal(12, waiting.Samples.Count);
        Assert.Null(waiting.TriggerCycle);
        Volatile.Write(ref input, 1);
        await UntilAsync(() => host.ReadTrace(recording.TraceId).State == TraceState.Complete);
        var trace = host.ReadTrace(Guid.Empty);
        Assert.Equal(32, trace.Samples.Count);
        Assert.Equal(trace.Samples[12].Cycle, trace.TriggerCycle);
        for (int i = 0; i < trace.Samples.Count; i++)
        {
            var sample = trace.Samples[i];
            Assert.Equal(trace.Samples[0].Cycle + i, sample.Cycle);
            Assert.Equal(i < 12 ? 0 : 1, sample.Values[0]);
            Assert.Equal(sample.Cycle, sample.Values[1]);
            Assert.Equal(sample.Cycle * 0.125, sample.Values[2]);
            Assert.Equal(1, sample.Values[3]);
            Assert.Equal(8, sample.Forced);
        }
        var csv = Studio.Core.ViewModels.SignalTraceViewModel.ToCsv(trace).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(33, csv.Length);
        Assert.Contains("StartButton_forced", csv[0]);
        Assert.Equal("1", csv[13].Split(',')[2]);
        Assert.Equal("1", csv[4].Split(',')[^1]);
        Assert.Equal(1, csv.Skip(1).Count(line => line.Split(',')[2] == "1"));
        trace.Samples[0].Values[0] = 9;
        Assert.Equal(0, host.ReadTrace(recording.TraceId).Samples[0].Values[0]);
        var second = host.StartTrace(settings with { Trigger = TraceTrigger.Falling });
        Assert.NotEqual(second.TraceId, trace.TraceId);
        await UntilAsync(() => host.ReadTrace(second.TraceId).Samples.Count >= 2);
        Volatile.Write(ref input, 0);
        await UntilAsync(() => host.ReadTrace(second.TraceId).State == TraceState.Complete);
        var falling = host.ReadTrace(second.TraceId);
        Assert.Equal(32, falling.Samples.Count);
        Assert.Equal(0, falling.Samples.Single(t => t.Cycle == falling.TriggerCycle).Values[0]);
        var third = host.StartTrace(settings with { Trigger = TraceTrigger.Rising, TriggerTag = "Level",
            Threshold = (host.Metrics.CycleCount + 35) * 0.125 });
        Assert.Throws<InvalidOperationException>(() => host.ReadTrace(second.TraceId, true));
        await UntilAsync(() => host.ReadTrace(third.TraceId).State == TraceState.Complete);
        var numeric = host.ReadTrace(third.TraceId);
        Assert.Equal(third.Settings.Threshold, numeric.Samples[12].Values[2]);
        var fourth = host.StartTrace(settings);
        await host.StopAsync();
        var interrupted = host.ReadTrace(fourth.TraceId);
        Assert.Equal(TraceState.Stopped, interrupted.State);
        Assert.Equal(run, interrupted.Settings.RunId);
        await host.StartAsync();
        Assert.Equal(TraceState.Stopped, host.ReadTrace(fourth.TraceId).State);
        Assert.Throws<InvalidOperationException>(() => host.StartTrace(settings));
    }

    [Fact]
    public async Task SignalCaptureThroughIpcCanBeRecoveredAndStoppedWithoutStoppingTheController()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false, StatusPollIntervalMs = 50 };
        var target = new RuntimeConnectionTarget(fixture.PipeName);
        Assert.True(await client.ConnectAsync(target));
        Assert.True((await client.DeployProjectAsync(Program(true))).Ok);
        var run = client.LastStatus!.RunId;
        var trace = await client.StartTraceAsync(new(run, ["StartButton", "ConveyorRun"],
            TraceTrigger.Rising, "StartButton", Samples: 12, PreTrigger: 4));
        await client.DisconnectAsync();
        await Task.Delay(250);
        Assert.True(await client.ConnectAsync(target));
        Assert.Equal(trace.TraceId, (await client.ReadTraceAsync(Guid.Empty)).TraceId);
        Assert.True((await client.SetSimulationInputAsync("StartButton", true)).Ok);
        await UntilAsync(() => fixture.Host.ReadTrace(trace.TraceId).State == TraceState.Complete);
        var result = await client.ReadTraceAsync(trace.TraceId);
        Assert.Equal(result.TriggerCycle, result.Samples[4].Cycle);
        Assert.Equal(12, result.Samples.Count);
        var next = await client.StartTraceAsync(trace.Settings);
        var stopped = await client.ReadTraceAsync(next.TraceId, stop: true);
        Assert.Equal(TraceState.Stopped, stopped.State);
        Assert.Equal(RuntimeState.Running, fixture.Host.State);
        Assert.Equal(run, fixture.Host.GetStatus().RunId);
        await client.StopAsync();
    }

    [Fact]
    public async Task TraceIsBoundedAndUsesNewIdentityOnRestart()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false, StatusPollIntervalMs = 60 };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        Assert.True((await client.DeployProjectAsync(Program(true) with { Settings = new(1) })).Ok);
        await UntilAsync(() => client.LastStatus?.CycleCount > CycleBatch.Capacity + 10);
        await client.StopAsync();
        var full = await client.GetCyclesAsync(new(Guid.Empty));
        var status = client.LastStatus!;
        Assert.NotEqual(Guid.Empty, full.RunId);
        Assert.Equal(status.RunId, full.RunId);
        Assert.Equal(CycleBatch.Capacity, full.Samples.Count);
        Assert.Equal(status.CycleCount, full.Samples[^1].Cycle);
        Assert.Equal(status.LastScanMs, full.Samples[^1].Scan);
        Assert.True(status.MaxJitterMs >= full.Samples.Max(x => x.Jitter));
        Assert.Equal(Enumerable.Range(0, full.Samples.Count).Select(i => full.Samples[0].Cycle + i),
            full.Samples.Select(s => s.Cycle));
        var next = await client.GetCyclesAsync(new(status.RunId, status.CycleCount - 5));
        Assert.Equal(full.Samples.TakeLast(5), next.Samples);
        Assert.Empty((await client.GetCyclesAsync(new(status.RunId, long.MaxValue))).Samples);
        await client.StartAsync();
        await UntilAsync(() => client.LastStatus?.CycleCount > 5);
        var restarted = await client.GetCyclesAsync(new(status.RunId, status.CycleCount));
        Assert.NotEqual(full.RunId, restarted.RunId);
        Assert.Equal(1, restarted.Samples[0].Cycle);
        await client.StopAsync();
    }

    private static DeployRequest RetainedProgram() => Program(auto: true) with
    {
        TagRoutes = [
            .. SampleAssembly.ConveyorRoutes(),
            new("Batch", TagDataType.Int, TagDirection.Memory, "", "", true),
            new("Ready", TagDataType.Bool, TagDirection.Memory, "", "", true),
            new("Ratio", TagDataType.Real, TagDirection.Memory, "", "", true),
            new("Volatile", TagDataType.Int, TagDirection.Memory, "", "")
        ]
    };

    [Fact]
    public async Task Retain_CleanStopSavesOnlyNominatedUnderlyingValues_AndRedeployClearsEverything()
    {
        using var temp = new TempStore();
        var program = RetainedProgram();
        string revision;
        using (var host = new RuntimeHost(temp.Store))
        {
            Assert.True((await host.DeployAsync(program)).Ok);
            revision = host.GetStatus().Revision!;
            Assert.Equal(3, host.GetStatus().Retain!.Count);
            Assert.Null(host.GetStatus().Retain!.SavedAt);
            await host.StartAsync();
            Assert.True(host.WriteTag(new("Batch", "-2147483648")).Ok);
            Assert.True(host.WriteTag(new("Ready", "true")).Ok);
            Assert.True(host.WriteTag(new("Ratio", "1.234567")).Ok);
            Assert.True(host.WriteTag(new("Volatile", "123")).Ok);
            Assert.True(host.ForceTag(new("Batch", "777", true)).Ok);
            Assert.True(host.ForceTag(new("ConveyorRun", "true", true)).Ok);
            Assert.Equal(777, host.ReadTags()["Batch"]);
            await host.StopAsync();
            Assert.NotNull(host.GetStatus().Retain!.SavedAt);
            Assert.False(host.GetStatus().Retain!.ReviewRequired);
            Assert.Empty(host.GetForces());
            Assert.Equal(int.MinValue, host.ReadTags()["Batch"]);
            Assert.Equal(false, host.ReadTags()["ConveyorRun"]);
            Assert.Equal(0, host.ReadTags()["Volatile"]);
        }

        using var restored = new RuntimeHost(temp.Store);
        Assert.False(await restored.TryRestoreLastDeploymentAsync());
        Assert.Equal(RuntimeState.Stopped, restored.State);
        Assert.Equal(revision, restored.GetStatus().Revision);
        Assert.Equal(int.MinValue, restored.ReadPublishedTags()!["Batch"]);
        Assert.Equal(true, restored.ReadTags()["Ready"]);
        Assert.Equal(1.234567f, restored.ReadTags()["Ratio"]);
        Assert.Equal(0, restored.ReadTags()["Volatile"]);
        await restored.StartAsync();
        await UntilAsync(() => restored.Metrics.CycleCount >= 2);
        Assert.Equal(int.MinValue, restored.ReadTags()["Batch"]);
        Assert.True((await restored.DeployAsync(program)).Ok);
        Assert.Equal(0, restored.ReadTags()["Batch"]);
        Assert.Equal(false, restored.ReadTags()["Ready"]);
        Assert.Null(restored.GetStatus().Retain!.SavedAt);
        Assert.Null(temp.Store.Load()!.Manifest.Retained);
    }

    [Fact]
    public async Task Retain_AfterInterruptedRun_AlwaysHoldsStop_ReviewSurvivesRelaunchAndClearsOnManualStart()
    {
        using var temp = new TempStore();
        using (var host = new RuntimeHost(temp.Store))
        {
            Assert.True((await host.DeployAsync(RetainedProgram())).Ok);
            await host.StartAsync();
            Assert.True(host.WriteTag(new("Batch", "38")).Ok);
            await UntilAsync(() => host.ReadPublishedTags()?["Batch"] is 38);
            await host.StopAsync();
        }
        var store = temp.Store;
        store.UpdateLastCleanState(RuntimeState.Running);
        Assert.Equal(RuntimeState.Stopped, store.DecideStartupState(store.Load()));
        for (int i = 0; i < 2; ++i)
        {
            using var restored = new RuntimeHost(temp.Store);
            Assert.False(await restored.TryRestoreLastDeploymentAsync());
            var status = restored.GetStatus();
            Assert.Equal(RuntimeState.Stopped, status.State);
            Assert.NotNull(status.Retain?.Warning);
            Assert.Equal(38, restored.ReadTags()["Batch"]);
            if (i == 0) continue;
            await restored.StartAsync();
            Assert.Null(restored.GetStatus().Retain!.Warning);
            await restored.StopAsync();
            Assert.False(restored.GetStatus().Retain!.ReviewRequired);
        }
    }

    [Fact]
    public async Task Retain_OnFaultRestoresLastCleanStopAfterReset_WithoutRecordingFaultingCycle()
    {
        using var temp = new TempStore();
        bool fail = false;
        var spy = new ProgramSpy(image =>
        {
            if (!Volatile.Read(ref fail)) return;
            image.SetInt("Batch", 777);
            throw new IOException("Conveyor failure.");
        });
        using var host = new RuntimeHost(temp.Store, new Swapper(spy));
        host.Safety.WriteToConsole = false;
        Assert.True((await host.DeployAsync(RetainedProgram())).Ok);
        await host.StartAsync();
        Assert.True(host.WriteTag(new("Batch", "46")).Ok);
        await UntilAsync(() => host.ReadPublishedTags()?["Batch"] is 46);
        await host.StopAsync();
        var previous = host.GetStatus().Retain!.SavedAt;
        Volatile.Write(ref fail, true);
        await host.StartAsync();
        await UntilAsync(() => host.State == RuntimeState.Faulted &&
            (host.GetStatus().StorageError != null || temp.Store.Load()?.Manifest.LastCleanState == RuntimeState.Faulted));
        Assert.Null(host.GetStatus().StorageError);
        await host.ResetAsync();
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.Equal(46, host.ReadTags()["Batch"]);
        Assert.Equal(previous, host.GetStatus().Retain!.SavedAt);
        Assert.True(host.GetStatus().Retain!.ReviewRequired);
    }

    [Fact]
    public async Task Retain_ValidatesSchemaValuesAndChecksum_AndRollbackNeverRestoresOldMachineState()
    {
        using var temp = new TempStore();
        var program = RetainedProgram();
        var routes = program.TagRoutes;
        var invalid = routes.Select(t => t with { Retain = true }).ToList();
        Assert.Contains(DeviceRules.Validate(program.Devices, invalid), msg => msg.Contains("RETAIN"));
        var oversized = Enumerable.Range(0, DeviceRules.MaxRetainedTags + 1)
            .Select(i => new TagRoute($"M{i}", TagDataType.Real, TagDirection.Memory, "", "", true));
        Assert.Contains(DeviceRules.Validate(program.Devices, oversized), msg => msg.Contains("RETAIN"));
        Assert.DoesNotContain("retain", ProtocolJson.Serialize(routes[0]), StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(DeploymentBundle.Create(program).Revision, DeploymentBundle.Create(program with
        {
            TagRoutes = routes.Select(t => t with { Retain = false }).ToList()
        }).Revision);
        using (var host = new RuntimeHost(temp.Store))
        {
            Assert.True((await host.DeployAsync(program)).Ok);
            await host.StartAsync();
            Assert.True(host.WriteTag(new("Batch", "35")).Ok);
            await UntilAsync(() => host.ReadPublishedTags()?["Batch"] is 35);
            await host.StopAsync();
            var retention = temp.Store.Load()!.Manifest.Retained!;
            Assert.True(retention.IsValidFor(routes));
            Assert.False(retention.IsValidFor(routes.AsEnumerable().Reverse().ToList()));
            Assert.False(retention.IsValidFor(invalid));
            retention.Values[0] = retention.Values[0] with { Value = 1.5 };
            Assert.False(retention.IsValidFor(routes));
            Assert.Throws<InvalidDataException>(() => temp.Store.UpdateLastCleanState(RuntimeState.Stopped, retention));
            Assert.True((await host.DeployAsync(Program(project: "B"))).Ok);
            Assert.True((await host.RollbackAsync()).Ok);
            Assert.Equal(0, host.ReadTags()["Batch"]);
            Assert.Null(host.GetStatus().Retain!.SavedAt);
            await host.StartAsync();
            await UntilAsync(() => host.Metrics.CycleCount > 2);
            await host.StopAsync();
        }
        var file = Path.Combine(temp.Root, "manifest.json");
        string json = await File.ReadAllTextAsync(file);
        string tampered = json.Replace("\"value\":0", "\"value\":42");
        Assert.NotEqual(json, tampered);
        await File.WriteAllTextAsync(file, tampered);
        using var rejected = new RuntimeHost(temp.Store);
        Assert.False(await rejected.TryRestoreLastDeploymentAsync());
        Assert.Equal(RuntimeState.NoProgram, rejected.State);
        Assert.NotNull(rejected.GetStatus().StorageError);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition() && watch.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(10);
        Assert.True(condition(), "Timed out waiting for condition.");
    }
}
