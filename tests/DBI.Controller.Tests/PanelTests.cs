using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Host;
using DBI.Controller.Runtime.Ipc;
using static DBI.Controller.Tests.IpcFixture;

namespace DBI.Controller.Tests;

public class PanelTests
{
    private static DeployRequest Program(string name = "Line A") => SampleAssembly.Deploy() with
    {
        Settings = new(10, true, 250, 3, 500), ProjectName = name
    };

    [Fact]
    public void PanelPipe_IsReserved_AndWindowsCaseInsensitive()
    {
        var pipe = PanelProtocol.Pipe("DBI.DEMO", "revision");
        Assert.False(ProtocolConstants.IsValidPipeName(pipe));
        Assert.False(ProtocolConstants.IsValidPipeName(pipe.ToLowerInvariant()));
        Assert.Equal(pipe, PanelProtocol.Pipe("dbi.demo", "revision"));
        Assert.NotEqual(pipe, PanelProtocol.Pipe("DBI.DEMO", "other"));
        Assert.NotEqual(pipe, PanelProtocol.Pipe("DBI.DEMO2", "revision"));
    }

    [Fact]
    public async Task AutostartRequiresMatchingStandaloneBoot()
    {
        using var temp = new TempStore();
        var store = temp.Store;
        var package = DeploymentBundle.Create(Program());
        store.Save(Program("Line B"));
        store.UpdateLastCleanState(RuntimeState.Running);
        using var host = new RuntimeHost(store);
        Assert.False(await host.TryRestoreLastDeploymentAsync(bootRevision: package.Revision));
        Assert.Equal(RuntimeState.Stopped, host.State);
        Assert.Equal("Line B", host.GetStatus().ProjectName);
        Assert.Contains(host.Journal.Read().Events, e => e.Action == "Restore" && e.Level == "Warning");
    }

    [Fact]
    public async Task InvalidAssemblyOnDiskIsReportedWhenRestoring()
    {
        using var temp = new TempStore();
        var store = temp.Store;
        store.Save(Program() with { AssemblyBytes = SampleAssembly.WithoutControllerProgram });
        using var host = new RuntimeHost(store);
        Assert.False(await host.TryRestoreLastDeploymentAsync());
        Assert.Equal(RuntimeState.NoProgram, host.State);
        Assert.Contains("Khôi phục", host.GetStatus().StorageError);
    }

    [Fact]
    public async Task LargeProject_PanelPagesAndForceMarkersMatchWatchedTags()
    {
        await using var fixture = new IpcFixture();
        var program = Program() with { Settings = new(20, false, 500, 3, 2000), StartAfterDeploy = true };
        int count = DeviceRules.MaxTags - program.TagRoutes.Count;
        for (int i = 0; i < count; i++)
            program.TagRoutes.Add(new($"Slot{i:D4}", TagDataType.Int, TagDirection.Memory, "", ""));
        var bundle = DeploymentBundle.Create(program);
        var deployed = await fixture.Host.DeployAsync(program);
        Assert.True(deployed.Ok, deployed.Error);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var server = IpcServer.ForPanel(fixture.Host, fixture.PipeName, bundle.Revision);
        var loop = server.RunAsync(timeout.Token);
        await using var panel = new NamedPipeTransport(server.PipeName);
        await using var studio = await fixture.ConnectClientAsync();
        await panel.ConnectAsync(timeout.Token);
        try
        {
            Assert.True((await panel.SendAsync(Request(CommandType.Handshake,
                new HandshakeRequest("operator", ProtocolConstants.ProtocolVersion)), timeout.Token)).Ok);
            string last = $"Slot{count - 1:D4}";
            var status = fixture.Host.GetStatus();
            Assert.True((await studio.SendAsync(Request(CommandType.ForceTag,
                new ForceTagRequest(last, "777", true, status.RunId)), timeout.Token)).Ok);
            Assert.True((await studio.SendAsync(Request(CommandType.SubscribeTags, new SubscribeTagsRequest([last])),
                timeout.Token)).Ok);
            await foreach (var push in studio.ReceivePushAsync(timeout.Token))
            {
                if (push.Channel != ProtocolConstants.TagChannel) continue;
                var batch = ProtocolJson.Deserialize<TagValueBatch>(push.PayloadJson)!;
                Assert.True(batch.Matches(status));
                var update = Assert.Single(batch.Updates);
                Assert.Equal(last, update.TagName);
                Assert.Equal("777", update.ValueJson);
                break;
            }
            async Task<PanelSnapshot> PageAsync(int page, string filter)
            {
                var query = new PanelRequest(status.RunId, fixture.Host.Metrics.CycleCount, page, filter, false);
                while (true)
                {
                    var reply = await panel.SendAsync(Request(CommandType.GetPanelSnapshot, query), timeout.Token);
                    Assert.True(reply.Ok, reply.Error);
                    var result = ProtocolJson.Deserialize<PanelSnapshot>(reply.PayloadJson)!;
                    if (result.Signals != null) return result;
                    await Task.Delay(3, timeout.Token);
                }
            }
            var all = await PageAsync(99, "");
            Assert.Equal(10000, all.TotalSignals);
            Assert.Equal(PanelProtocol.PageSize, all.Signals!.Count);
            Assert.Equal(new PanelSignal(last, "777", true), all.Signals[^1]);
            Assert.Single(all.Signals, s => s.Forced);
            var partial = await PageAsync(99, "sLoT");
            Assert.Equal(count, partial.TotalSignals);
            Assert.Equal(count % PanelProtocol.PageSize, partial.Signals!.Count);
            Assert.Equal(all.Signals[^1], partial.Signals[^1]);
            Assert.Empty((await PageAsync(100, "slot")).Signals!);
            Assert.Empty((await PageAsync(0, "Unknown tag")).Signals!);
            await fixture.Host.StopAsync();
            Assert.Equal(new PanelSignal(last, "0", false), Assert.Single((await PageAsync(0, last)).Signals!));
        }
        finally
        {
            await timeout.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task OperatorAndStudio_CanObserveSimultaneously_WithSeparatePermissions()
    {
        await using var fixture = new IpcFixture();
        var bundle = DeploymentBundle.Create(Program());
        var deployed = await fixture.Host.DeployAsync(bundle.Program);
        Assert.True(deployed.Ok, deployed.Error);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var server = IpcServer.ForPanel(fixture.Host, fixture.PipeName, bundle.Revision);
        var loop = server.RunAsync(timeout.Token);
        await using var studio = await fixture.ConnectClientAsync();
        await using var panel = new NamedPipeTransport(server.PipeName);
        await panel.ConnectAsync(timeout.Token);
        Task<IpcResponse> SendAsync(CommandType type, object? payload = null) =>
            panel.SendAsync(Request(type, payload), timeout.Token);
        var empty = new PanelRequest(Guid.Empty, 0, 0, "", true);
        async Task<PanelSnapshot> ReadAsync(PanelRequest request)
        {
            var reply = await SendAsync(CommandType.GetPanelSnapshot, request);
            Assert.True(reply.Ok, reply.Error);
            return ProtocolJson.Deserialize<PanelSnapshot>(reply.PayloadJson)!;
        }
        try
        {
            Assert.False((await SendAsync(CommandType.GetPanelSnapshot, empty)).Ok);
            Assert.False((await SendAsync(CommandType.Handshake, new HandshakeRequest("operator", -1))).Ok);
            Assert.False((await SendAsync(CommandType.Stop)).Ok);
            Assert.True((await SendAsync(CommandType.Handshake, new HandshakeRequest("operator", ProtocolConstants.ProtocolVersion))).Ok);
            Assert.False((await studio.SendAsync(Request(CommandType.GetPanelSnapshot, empty))).Ok);
            Assert.True((await studio.SendAsync(Request(CommandType.GetStatus))).Ok);
            Assert.False((await SendAsync(CommandType.GetPanelSnapshot, empty with { Page = -1 })).Ok);
            Assert.False((await SendAsync(CommandType.GetPanelSnapshot, empty with { Filter = new string('z', 129) })).Ok);
            var initial = await ReadAsync(empty);
            var readInfo = Request(CommandType.GetDeploymentInfo) with { Target = CommandTarget.From(initial.Status) };
            Assert.False((await panel.SendAsync(readInfo, timeout.Token)).Ok);
            Assert.False((await studio.SendAsync(Request(CommandType.GetDeploymentInfo))).Ok);
            Assert.True((await studio.SendAsync(readInfo)).Ok);
            var diagnostics = Request(CommandType.GetDiagnostics) with { Target = readInfo.Target };
            Assert.False((await panel.SendAsync(diagnostics, timeout.Token)).Ok);
            Assert.False((await studio.SendAsync(Request(CommandType.GetDiagnostics))).Ok);
            Assert.True((await studio.SendAsync(diagnostics)).Ok);
            Assert.Equal(4, initial.TotalSignals);
            Assert.Equal(4, initial.Signals!.Count);
            Assert.Single(initial.Devices);
            Assert.NotEmpty(initial.Events!);
            Assert.Equal(RuntimeState.Stopped, initial.Status.State);
            Assert.Equal(bundle.Revision, initial.Status.Revision);
            var action = new PanelAction(bundle.Revision, initial.Status.RunId);
            Assert.False((await SendAsync(CommandType.Start, action with { Revision = "wrong" })).Ok);
            Assert.False((await SendAsync(CommandType.Start, action with { RunId = Guid.NewGuid() })).Ok);
            Assert.False((await SendAsync(CommandType.SetSimulationInput, action with { TagName = "StartButton" })).Ok);
            Assert.True((await SendAsync(CommandType.Start, action)).Ok);
            Assert.False((await SendAsync(CommandType.Shutdown)).Ok);
            Assert.False((await SendAsync(CommandType.Start, action)).Ok);
            var running = (await ReadAsync(empty)).Status;
            Assert.NotEqual(running.RunId, action.RunId);
            Assert.Equal(RuntimeState.Running, running.State);

            Assert.False((await SendAsync(CommandType.Deploy, Program("Line B"))).Ok);
            Assert.False((await SendAsync(CommandType.Rollback)).Ok);
            Assert.False((await SendAsync(CommandType.StartTrace, new TraceSettings(running.RunId, ["StartButton"]))).Ok);
            Assert.False((await SendAsync(CommandType.ReadTrace, new TraceQuery(Guid.Empty))).Ok);
            Assert.False((await SendAsync(CommandType.ForceTag, new ForceTagRequest("StartButton", "true", true))).Ok);
            Assert.False((await SendAsync(CommandType.WriteTag, new WriteTagRequest("ConveyorRun", "true"))).Ok);
            Assert.False((await SendAsync(CommandType.SetSimulationInput, action with { TagName = "StartButton" })).Ok);
            var change = new PanelAction(bundle.Revision, running.RunId, "StartButton", true);
            Assert.False((await SendAsync(CommandType.SetSimulationInput, change with { TagName = "ConveyorRun" })).Ok);
            Assert.True((await SendAsync(CommandType.SetSimulationInput, change)).Ok);
            var filter = empty with { Filter = "bUtToN", IncludeEvents = false };
            PanelSnapshot status;
            do
            {
                await Task.Delay(20, timeout.Token);
                status = await ReadAsync(filter);
            } while (status.Signals?.Any(s => s.Name == "StartButton" && s.Value == "true") != true);
            Assert.Equal(2, status.TotalSignals);
            Assert.Null(status.Events);
            Assert.Empty(fixture.Host.GetForces());
            Assert.True((await SendAsync(CommandType.Stop)).Ok);
            Assert.Equal(RuntimeState.Stopped, fixture.Host.State);
            Assert.True((await studio.SendAsync(fixture.Targeted(CommandType.Deploy, bundle.Program))).Ok);
            Assert.False((await SendAsync(CommandType.Start, action)).Ok);
            Assert.True((await studio.SendAsync(fixture.Targeted(CommandType.Deploy, Program("Line B")))).Ok);
            var other = await ReadAsync(empty);
            Assert.Null(other.Signals);
            Assert.NotEqual(bundle.Revision, other.Status.Revision);
            Assert.False((await SendAsync(CommandType.Start, new PanelAction(other.Status.Revision!, other.Status.RunId))).Ok);
            Assert.True((await studio.SendAsync(fixture.Targeted(CommandType.Start))).Ok);
            Assert.True((await SendAsync(CommandType.Stop)).Ok);
            Assert.Equal(RuntimeState.Stopped, fixture.Host.State);
            Assert.False((await SendAsync(CommandType.Shutdown)).Ok);
            Assert.True((await panel.SendAsync(fixture.Targeted(CommandType.Shutdown), timeout.Token)).Ok);
            Assert.False((await studio.SendAsync(fixture.Targeted(CommandType.Start))).Ok);
        }
        finally
        {
            await timeout.CancelAsync();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
