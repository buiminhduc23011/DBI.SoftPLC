using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Tests;

public class DiagnosticArchiveTests
{
    [Fact]
    public async Task SnapshotUsesActiveRuntimeEvenWhenNoProgramIsLoadedAndRefusesChangedRun()
    {
        await using var fixture = new IpcFixture();
        await using var client = new NamedPipeRuntimeClient { AutoReconnect = false };
        Assert.True(await client.ConnectAsync(new(fixture.PipeName)));
        var empty = await client.GetDiagnosticsAsync(CommandTarget.From(client.LastStatus!));
        Assert.Equal(RuntimeState.NoProgram, empty.Status.State);
        Assert.Empty(empty.Devices);
        Assert.Empty(empty.Cycles.Samples);

        var request = SampleAssembly.Deploy() with { StartAfterDeploy = false, ProjectName = "DeviceTest" };
        request.Devices[0].Settings["password"] = "not-in-diagnostic-files";
        Assert.True((await client.DeployProjectAsync(request)).Ok);
        await client.StartAsync();
        var target = CommandTarget.From(client.LastStatus!);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (fixture.Host.Metrics.CycleCount < 4) await Task.Delay(20, timeout.Token);
        var report = await client.GetDiagnosticsAsync(target);
        Assert.Equal(fixture.PipeName, report.Pipe);
        Assert.Equal("DeviceTest", report.Status.ProjectName);
        Assert.Equal(target.RunId, report.Cycles.RunId);
        Assert.True(report.Cycles.Samples.Count >= 4);
        Assert.True(report.Cycles.Samples[^1].Cycle <= report.Status.CycleCount);
        Assert.Single(report.Devices);
        Assert.Contains(report.Events, x => x.Action == "Run");
        Assert.Equal(RuntimeState.Running, fixture.Host.State);
        string json = ProtocolJson.Serialize(report);
        Assert.DoesNotContain("not-in-diagnostic-files", json);
        Assert.DoesNotContain("assemblyBytes", json);
        Assert.DoesNotContain("tagRoutes", json);
        await fixture.Host.StopAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetDiagnosticsAsync(target));
    }

    private static RuntimeDiagnostics Example()
    {
        var run = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var status = new StatusResponse(RuntimeState.Faulted, 9, 0.35, 0.4, 0.10, "PRIVATE-FAULT",
            new(), "Máy A", "TEST", StorageError: "PRIVATE-FILE", RunId: run);
        return new(now, "Local", "1.0.0.0", "Windows", ".NET", 8, status,
            new(run, [new(now, 9, 0.35, 0.10, 0, 0)]),
            [new("@D1", "Faulted", "PRIVATE-NETWORK", 0.01, 10, 0.014)],
            [new(now, "Error", "Fault", "=PRIVATE-EVENT,\"Test\"")]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IncludesChecksumsAndHidesMessageBodiesUnlessRequested(bool include)
    {
        using var folder = new TempWorkspace();
        var dest = folder.At("report.zip");
        var report = Example();
        DiagnosticArchive.Write(dest, report, include);
        using var zip = ZipFile.OpenRead(dest);
        Assert.Equal(6, zip.Entries.Count);
        var data = zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var stream = e.Open();
            using var output = new MemoryStream();
            stream.CopyTo(output);
            return output.ToArray();
        });
        string Text(string file) => Encoding.UTF8.GetString(data[file]);
        var sums = Text("SHA256SUMS.txt").Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, sums.Length);
        foreach (var line in sums)
            Assert.Equal(line[..64], Convert.ToHexString(SHA256.HashData(data[line[66..]])));
        using var status = JsonDocument.Parse(data["status.json"]);
        Assert.Equal(report.Status.RunId, status.RootElement.GetProperty("status").GetProperty("runId").GetGuid());
        Assert.Equal(include, status.RootElement.GetProperty("includeMessages").GetBoolean());
        Assert.Contains("Máy A", Text("BAO-CAO.txt"));
        Assert.Contains("\"'@D1\"", Text("devices.csv"));
        Assert.Contains(",9,0.350000,0.100000,0,0", Text("cycles.csv"));
        if (include)
        {
            Assert.Contains("\"'=PRIVATE-EVENT,\"\"Test\"\"\"", Text("events.csv"));
            Assert.Contains("PRIVATE-NETWORK", Text("devices.csv"));
            Assert.Contains("PRIVATE-FAULT", Text("status.json"));
            Assert.Contains("PRIVATE-FILE", Text("BAO-CAO.txt"));
        }
        else Assert.All(data.Keys, path => Assert.DoesNotContain("PRIVATE-", Text(path)));
    }

    [Fact]
    public void InvalidOrStaleReportNeverReplacesAnExistingFile()
    {
        using var folder = new TempWorkspace();
        var dest = folder.At("report.zip");
        File.WriteAllText(dest, "previous");
        var example = Example();
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.Write(dest, example with
        {
            Cycles = example.Cycles with { RunId = Guid.NewGuid() }
        }));
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.Write(dest, example with
        {
            Status = example.Status with { CycleCount = 8 }
        }));
        Assert.Throws<InvalidDataException>(() => DiagnosticArchive.Write(dest, example with
        {
            Status = example.Status with { Transition = "Starting" }
        }));
        Assert.Throws<ArgumentException>(() => DiagnosticArchive.Write(folder.At("Project.dbiproj"), example));
        Assert.Equal("previous", File.ReadAllText(dest));
    }
}
