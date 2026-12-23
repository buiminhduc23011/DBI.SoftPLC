using System.Security.Cryptography;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Tests;

public class DeploymentComparisonTests
{
    private static DeploymentBundle Current() => DeploymentBundle.Create(new DeployRequest([4, 5, 6],
        [new("Actuator", TagDataType.Bool, TagDirection.Output, "Clamp", "0"),
         new("Part", TagDataType.Bool, TagDirection.Input, "Clamp", "1"),
         new("Counter", TagDataType.Int, TagDirection.Memory, "", "", true)],
        [new("Clamp", "Modbus", new() { ["IP"] = "192.0.2.1" })], Settings: new(AutoStart: true),
        ProjectName: "Line", StartAfterDeploy: false));

    private static (StatusResponse Status, DeploymentInfo Info) Online(DeploymentBundle program)
    {
        var status = new StatusResponse(RuntimeState.Running, 8, 3, 4, 0, null,
            program.Program.Settings, program.Program.ProjectName, program.Revision,
            RunId: Guid.NewGuid(), Retain: new(1, null, false));
        return (status, DeploymentInfo.Create(CommandTarget.From(status),
            Convert.ToHexString(SHA256.HashData(program.Program.AssemblyBytes)),
            program.Program.Devices, program.Program.TagRoutes));
    }

    [Fact]
    public void ChangingIpOrUnitHighlightsEveryAffectedMapping()
    {
        var program = Current();
        var (status, info) = Online(program);
        var next = DeploymentBundle.Create(program.Program with
        {
            Devices = [new("Clamp", "Modbus", new() { ["ip"] = "192.0.2.2", ["SlaveId"] = "3" })]
        });
        var diff = DeploymentComparison.Create("test", status, info, next, false);
        Assert.Equal(3, diff.Changes);
        Assert.Equal(1, diff.Outputs);
        Assert.Equal(0, diff.Retained);
        var output = Assert.Single(diff.Rows, row => row.Output);
        Assert.Contains("192.0.2.1:502 · ID 1", output.Before);
        Assert.Contains("192.0.2.2:502 · ID 3", output.After);
        Assert.True(output.Contains("actuATor"));
        Assert.True(output.Contains("2.2:502"));
        Assert.Equal("Change", output.Action);
        Assert.Contains("clear 1 RETAIN value(s)", diff.Warning);
        Assert.Contains("stop the currently running program", diff.Warning);
        Assert.Equal("Keep", Assert.Single(diff.Rows, row => row.Retain).Action);
    }

    [Fact]
    public void RemovingOutputConvertingRetainAndChangingTimersShowsBothDirections()
    {
        var program = Current();
        var (status, info) = Online(program);
        var next = DeploymentBundle.Create(program.Program with
        {
            Settings = new(10, true, 50, 2, 200),
            TagRoutes = [new("Counter", TagDataType.Bool, TagDirection.Output, "Clamp", "40"),
                new("=SUM(1,2)", TagDataType.Real, TagDirection.Memory, "", "")]
        });
        var diff = DeploymentComparison.Create("test", status, info, next, true);
        Assert.Equal(2, diff.Outputs);
        Assert.Equal(1, diff.Retained);
        Assert.Contains(diff.Rows, row => row.Name == "Actuator" && row.Action == "Remove" && row.Output);
        Assert.Contains(diff.Rows, row => row.Name == "Counter" && row.Retain && row.Output && row.Changed);
        Assert.Contains(diff.Rows, row => row.Name == "Watchdog" && row.After == "50 ms × 2");
        Assert.Contains(diff.Rows, row => row.Name == "I/O Timeout" && row.After == "200 ms");
        Assert.Contains(diff.Rows, row => row.Name == "Scan Cycle" && row.After == "10 ms");
        Assert.Contains(diff.Rows, row => row.Name == "AutoStart" && row.After == "On");
        Assert.Contains("energize outputs", diff.Warning);
        var csv = DeploymentReviewViewModel.ToCsv(diff);
        Assert.Contains("'=SUM(1,2)", csv);
        Assert.Contains(next.Revision, csv);
        Assert.Contains(status.RunId.ToString(), csv);
        Assert.Contains(program.Revision, csv);
    }

    [Fact]
    public void BinaryOnlyChangeAndSameRevisionRedeployKeepRetainWarning()
    {
        var program = Current();
        var (status, info) = Online(program);
        var next = DeploymentBundle.Create(program.Program with { AssemblyBytes = [1, 2, 3] });
        var diff = DeploymentComparison.Create("test", status, info, next, null);
        Assert.True(diff.ReadOnly);
        Assert.False(diff.IsSame);
        Assert.Equal(1, diff.Changes);
        Assert.Equal(0, diff.Outputs);
        Assert.Contains("A different DLL", diff.Warning);
        var same = DeploymentComparison.Create("test", status, info, program, false);
        Assert.True(same.IsSame);
        Assert.Equal(0, same.Changes);
        Assert.Contains("even for the same revision", same.Warning);
        Assert.False(same.Matches(status with { ForceCount = 1 }));
        Assert.False(same.Matches(status with { Maintenance = true }));
        Assert.False(same.Matches(status with { State = RuntimeState.Stopped }));
        Assert.False(same.Matches(status with { RunId = Guid.NewGuid() }));
        Assert.False(same.Matches(status with { Transition = "Starting" }));
        Assert.True(same.Matches(status with { CycleCount = 4850 }));
    }

    [Fact]
    public void MissingSnapshotOrDifferentRunNeverLooksLikeEmptyRuntime()
    {
        var program = Current();
        var (status, info) = Online(program);
        Assert.Throws<InvalidOperationException>(() => DeploymentComparison.Create("p", status, null, program, false));
        Assert.Throws<InvalidOperationException>(() => DeploymentComparison.Create("p",
            status with { RunId = Guid.NewGuid() }, info, program, false));
        Assert.Throws<InvalidOperationException>(() => DeploymentComparison.Create("p",
            status with { Transition = "Stopping" }, info, program, false));
    }

    [Theory]
    [InlineData("Omron", "192.0.2.1:9600")]
    [InlineData("Siemens", "192.0.2.1 · Rack 0 / Slot 1")]
    [InlineData("Delta.PLC", "192.0.2.1:502 · ID 1")]
    [InlineData("FactoryIO", "192.0.2.1:502 · ID 1")]
    [InlineData("MitsubishiFX5U", "192.0.2.1:5001")]
    [InlineData("KeyenceKV8000", "192.0.2.1:8501")]
    public void ComparisonShowsTheEffectiveControllerEndpoint(string type, string expected)
    {
        var settings = new Dictionary<string, string> { ["ip"] = "192.0.2.1" };
        if (type == "MitsubishiFX5U") settings["port"] = "5001";
        if (type == "KeyenceKV8000") settings["port"] = "8501";
        var device = DeploymentDevice.From(new("A", type, settings));
        Assert.Equal(expected, device.Endpoint);
    }

    [Fact]
    public async Task ReadOnlySnapshotFromRealRuntimeHasNoAssemblyOrSettingsAndRejectsStaleTarget()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        var request = SampleAssembly.Deploy() with { StartAfterDeploy = false, ProjectName = "Test" };
        request.Devices[0].Settings["private"] = "do-not-send";
        request.TagRoutes.Add(new("Batch", TagDataType.Int, TagDirection.Memory, "", "", true));
        Assert.True((await client.DeployProjectAsync(request)).Ok);
        var target = CommandTarget.From(client.LastStatus!);
        var info = await client.GetDeploymentInfoAsync(target);
        Assert.Equal(request.TagRoutes, info.Routes);
        Assert.Equal(target, info.Target);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(request.AssemblyBytes)), info.AssemblyHash);
        string json = ProtocolJson.Serialize(info);
        Assert.DoesNotContain("do-not-send", json);
        Assert.DoesNotContain("assemblyBytes", json);
        Assert.DoesNotContain("settings", json);
        await fixture.Host.StartAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDeploymentInfoAsync(target));
        Assert.Equal(RuntimeState.Running, fixture.Host.State);
        await fixture.Host.StopAsync();
    }
}
