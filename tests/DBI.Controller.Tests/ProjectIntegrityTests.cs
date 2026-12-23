using System.IO.Compression;
using System.Security.Cryptography;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Tests;

public class ProjectIntegrityTests
{
    [Fact]
    public async Task BuildIsReproducibleAndDoesNotTrustGeneratedFiles()
    {
        using var a = new TempWorkspace();
        using var b = new TempWorkspace();
        var project = a.NewService().CreateNew(a.Root, "Line").Project!;
        var other = b.NewService().CreateNew(b.Root, "Line").Project!;
        foreach (var p in new[] { project, other })
            p.TagTables[0].Tags.Add(new Tag { Name = "Cycle count", Direction = TagDirection.Memory,
                DataType = TagDataType.Int, Comment = "Vật qua trạm\nkhông phát sinh mã" });
        File.WriteAllText(a.At("Generated", "IO.g.cs"), "#error UNTRUSTED");
        File.WriteAllText(b.At("Blocks", "Main.cs"), BlockTemplates.Main().ReplaceLineEndings("\r\n"));
        var service = new ProjectBuildService(new RoslynCompilerService(), new());
        var one = await service.BuildAsync(project);
        var two = await service.BuildAsync(other);
        Assert.True(one.Success, string.Join("\n", one.Diagnostics.Select(d => d.Message)));
        Assert.Equal(one.Bundle!.Revision, two.Bundle!.Revision);
        Assert.False(one.Bundle.Program.StartAfterDeploy);
        Assert.Equal("Cycle count", Assert.Single(one.Bundle.Program.TagRoutes).TagName);
        other.Runtime.ScanIntervalMs++;
        Assert.NotEqual(one.Bundle.Revision, (await service.BuildAsync(other)).Bundle!.Revision);
    }

    [Fact]
    public async Task CompilerRequiresControllerInDesignatedMain()
    {
        using var root = new TempWorkspace();
        var projects = root.NewService();
        var project = projects.CreateNew(root.Root, "Line").Project!;
        projects.AddBlock(new NewBlockRequest("Motor", BlockKind.FunctionBlock, ""));
        projects.SetMainBlock(project.Blocks.Last());
        var result = await new ProjectBuildService(new RoslynCompilerService(), new()).BuildAsync(project);
        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, item => item.Id == "DBI002" && item.FilePath == "Blocks/Motor.cs");
    }

    [Fact]
    public async Task RejectSourcesChangedDuringCompilation()
    {
        using var root = new TempWorkspace();
        var project = root.NewService().CreateNew(root.Root, "Line").Project!;
        var changed = new EditingCompiler(() => File.AppendAllText(root.At("Blocks", "Main.cs"), "\n// external"));
        var build = await new ProjectBuildService(changed, new()).BuildAsync(project);
        Assert.False(build.Success);
        Assert.Contains(build.Issues, item => item.Message.Contains("khi đang build"));
    }

    private sealed class EditingCompiler(Action edit) : IProjectCompiler
    {
        public Task<CompileResult> CompileAsync(CompileRequest request, CancellationToken cancellationToken = default)
        {
            edit();
            return Task.FromResult(new CompileResult(true, [1], null, []));
        }
    }

    [Fact]
    public async Task ProjectAndEditorRefuseExternalOverwrite()
    {
        using var root = new TempWorkspace();
        var service = root.NewService();
        var project = service.CreateNew(root.Root, "Line").Project!;
        var copy = root.NewService();
        copy.Open(project.ProjectFilePath);
        project.Description = "saved by first editor";
        service.Save();
        Assert.Throws<IOException>(copy.Save);
        Assert.Throws<IOException>(() => copy.AddBlock(new("Other", BlockKind.FunctionBlock, "")));
        Assert.False(File.Exists(root.At("Blocks", "Other.cs")));
        Assert.Equal("saved by first editor", root.NewService().Open(project.ProjectFilePath).Project!.Description);

        var editor = new DocumentHostViewModel(new ScriptedPrompt()).OpenBlock(project.Blocks[0], root.Root);
        editor.Text += "\n// local";
        File.WriteAllText(editor.AbsolutePath, "external");
        await Assert.ThrowsAsync<IOException>(editor.SaveAsync);
        Assert.True(editor.IsDirty);
        Assert.Equal("external", File.ReadAllText(editor.AbsolutePath));
    }

    [Fact]
    public async Task DiscardTabRestoresTagsAndDeviceSettings()
    {
        using var root = new TempWorkspace();
        var service = root.NewService();
        var project = service.CreateNew(root.Root, "Line").Project!;
        service.AddDevice("PLC", "Modbus");
        project.TagTables[0].Tags.Add(new Tag { Name = "Door", Device = "PLC", Address = "DI:4" });
        service.Save();
        var prompt = new ScriptedPrompt { ConfirmAnswer = false };
        var tabs = new DocumentHostViewModel(prompt);
        var tags = tabs.OpenTagTable(project, project.TagTables[0], new());
        tags.Rows[0].Name = "Changed";
        tags.AddRowCommand.Execute(null);
        Assert.False(tabs.Close(tags));
        Assert.Equal(2, project.AllTags().Count());
        prompt.ConfirmAnswer = true;
        Assert.True(tabs.Close(tags));
        Assert.Equal("Door", project.AllTags().Single().Name);
        await using var client = new FakeRuntimeClient();
        var devices = tabs.OpenDeviceConfiguration(project, service, client, prompt);
        devices.SelectedRow = devices.Devices.Single();
        devices.Settings[0].Value = "10.5.0.2";
        devices.AddSimulationCommand.Execute(null);
        Assert.True(tabs.Close(devices));
        Assert.Equal("127.0.0.1", project.Devices.Single().Settings["ip"]);
    }

    [Fact]
    public void RenameUpdatesReferencesAndLeavesUnrelatedSymbolsAndPendingChangesAlone()
    {
        using var temp = new TempWorkspace();
        var projects = temp.NewService();
        var project = projects.CreateNew(temp.Root, "Line").Project!;
        project.Description = "unsaved";
        projects.AddBlock(new("Motor", BlockKind.FunctionBlock, ""));
        var block = project.Blocks.Last();
        File.WriteAllText(temp.At("Blocks", "Motor.cs"), """
            namespace UserProgram;
            public class Motor { public Motor() {} }
            public class MotorStarter { public string Motor => "class Motor"; }
            // class Motor
            """);
        File.WriteAllText(temp.At("Blocks", "Main.cs"), """
            namespace UserProgram;
            class Main { Motor m = new Motor(); string n = nameof(Motor); }
            """);
        Assert.True(projects.RenameBlock(block, "Drive").Success);
        var drive = File.ReadAllText(temp.At("Blocks", "Drive.cs"));
        Assert.Contains("class Drive { public Drive()", drive);
        Assert.Contains("class MotorStarter", drive);
        Assert.Contains("string Motor", drive);
        Assert.Contains("// class Motor", drive);
        Assert.Contains("Drive m = new Drive(); string n = nameof(Drive)", File.ReadAllText(temp.At("Blocks", "Main.cs")));
        Assert.False(File.Exists(temp.At("Blocks", "Motor.cs")));
        var reopened = temp.NewService().Open(project.ProjectFilePath).Project!;
        Assert.Equal("", reopened.Description);
        Assert.Equal("Drive", reopened.Blocks.Last().Name);
        Assert.True(project.IsDirty);
        projects.DeleteBlock(block);
        Assert.Single(temp.NewService().Open(project.ProjectFilePath).Project!.Blocks);
        Assert.Equal(drive, File.ReadAllText(Directory.GetFiles(temp.At(".dbistudio", "Trash")).Single()));
    }

    [Theory]
    [InlineData("Blocks/Main.cs", "../hidden.cs")]
    [InlineData("Blocks/Main.cs", "Blocks/../Main.cs")]
    [InlineData("Blocks/Main.cs", "Blocks/CON.cs")]
    [InlineData("\"Main\",", "801,")]
    [InlineData("\"devices\": []", "\"devices\":[{\"settings\":{\"ip\":\"127.0.0.1\",\"IP\":\"127.0.0.2\"}}]")]
    public void RejectUnsafeOrAmbiguousMetadata(string original, string replacement)
    {
        using var temp = new TempWorkspace();
        string path = temp.NewService().CreateNew(temp.Root, "Line").Project!.ProjectFilePath;
        var json = File.ReadAllText(path);
        Assert.Contains(original, json);
        File.WriteAllText(path, json.Replace(original, replacement));
        Assert.False(temp.NewService().Open(path).Success);
    }

    [Fact]
    public void RejectsHmiProjectWithSameExtensionAndKeepsCurrentProject()
    {
        using var temp = new TempWorkspace();
        var service = temp.NewService();
        var original = service.CreateNew(temp.Root, "Line").Project!;
        const string hmi = """{"id":"line","name":"HMI","screens":[],"tags":[],"devices":[]}""";
        var file = temp.At("hmi.dbiproj");
        File.WriteAllText(file, hmi);
        Assert.False(service.Open(file).Success);
        Assert.Same(original, service.Current);
        service.Save();
        Assert.Equal(hmi, File.ReadAllText(file));
    }

    [Fact]
    public async Task PackageRejectsTamperingAndNeverCopiesJournalOrSource()
    {
        using var temp = new TempWorkspace();
        var dir = Directory.CreateDirectory(temp.At("sdk")).FullName;
        var target = temp.At("Controller.zip");
        var package = new ControllerPackageBuilder();
        var bundle = DeploymentBundle.Create(new DeployRequest([1], [], [], Settings: new(), ProjectName: "Line"));
        File.WriteAllText(target, "keep prior package");
        await Assert.ThrowsAsync<FileNotFoundException>(() => package.ExportAsync(bundle, dir, target));

        foreach (var file in new[] { "DBI.Controller.Runtime.exe", "DBI.Controller.Runtime.dll",
            "DBI.Controller.Panel.exe", "DBI.Controller.Panel.dll", "DBI.Controller.Panel.deps.json",
            "DBI.Controller.Panel.runtimeconfig.json", "PresentationFramework.dll", "PresentationCore.dll",
            "WindowsBase.dll", "wpfgfx_cor3.dll",
            "DBI.Controller.Runtime.deps.json", "DBI.Controller.Runtime.runtimeconfig.json", "DBI.Controller.Protocol.dll",
            "DBI.Controller.Core.dll", "DBI.Controller.SDK.dll", "DBI.Drivers.Modbus.dll", "DBI.Drivers.Omron.dll",
            "DBI.Drivers.Delta.PLC.dll", "DBI.Drivers.Siemens.dll",
            "DBI.Drivers.Core.dll", "DBI.Drivers.McProtocol.dll", "DBI.Drivers.Mitsubishi.dll", "DBI.Drivers.Keyence.dll",
            "DBI.Controller.Driver.Registers.dll", "System.IO.Ports.dll", "Sharp7.dll",
            "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "DBI.Controller.Driver.Modbus.dll",
            "DBI.Controller.Driver.FactoryIO.dll", "DBI.Controller.Driver.Delta.dll", "DBI.Controller.Driver.Omron.dll",
            "DBI.Controller.Driver.Siemens.dll", "DBI.Controller.Driver.Simulation.dll" })
            File.WriteAllText(Path.Combine(dir, file), "test");

        await Assert.ThrowsAsync<InvalidDataException>(() => package.ExportAsync(bundle, dir, target));
        var sums = Directory.GetFiles(dir).Select(path =>
            $"{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}  {Path.GetFileName(path)}").ToList();
        File.WriteAllLines(Path.Combine(dir, "sdk.sha256"), sums);
        RuntimeInventory.VerifyForLaunch(dir);
        var dll = Path.Combine(dir, "DBI.Drivers.Modbus.dll");
        File.WriteAllText(dll, "changed");
        var launcher = new RecordingLauncher { SearchDirectory = dir };
        var targetPipe = new RuntimeConnectionTarget("DBI.Verify." + Guid.NewGuid().ToString("N"));
        var rejected = await launcher.EnsureRunningAsync(targetPipe);
        Assert.Equal(LaunchOutcome.Failed, rejected.Outcome);
        Assert.Contains("DBI.Drivers.Modbus.dll", rejected.Message);
        Assert.Equal(0, launcher.StartCount);
        launcher.PipeAvailable = true;
        Assert.Equal(LaunchOutcome.AlreadyRunning, (await launcher.EnsureRunningAsync(targetPipe)).Outcome);
        await Assert.ThrowsAsync<InvalidDataException>(() => package.ExportAsync(bundle, dir, target));
        Assert.Equal("keep prior package", File.ReadAllText(target));
        File.WriteAllText(dll, "test");
        File.WriteAllText(Path.Combine(dir, "runtime.jsonl"), "events");
        File.WriteAllText(Path.Combine(dir, "Main.cs"), "source");
        await package.ExportAsync(bundle, dir, target);
        using var zip = ZipFile.OpenRead(target);
        Assert.NotNull(zip.GetEntry("Line-PLC.exe"));
        Assert.NotNull(zip.GetEntry("DBI.Controller.Runtime.exe"));
        Assert.NotNull(zip.GetEntry("DBI.Controller.Panel.runtimeconfig.json"));
        Assert.NotNull(zip.GetEntry("DBI.Controller.Panel.deps.json"));
        Assert.Null(zip.GetEntry("DBI.Controller.Panel.exe"));
        Assert.Null(zip.GetEntry("Main.cs"));
        Assert.Null(zip.GetEntry("runtime.jsonl"));
        Assert.NotNull(zip.GetEntry("SHA256SUMS.txt"));
        zip.GetEntry("boot.dbiplc")!.ExtractToFile(temp.At("check.dbiplc"));
        Assert.Equal(bundle.Revision, DeploymentBundle.Read(temp.At("check.dbiplc")).Revision);
        var extracted = temp.At("installed");
        zip.ExtractToDirectory(extracted);
        File.WriteAllText(Path.Combine(extracted, "unins000.exe"), "Inno");
        RuntimeInventory.VerifyForLaunch(extracted, bundle.Revision);
        Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(extracted, "other"));
        var list = Path.Combine(extracted, "SHA256SUMS.txt");
        var known = File.ReadAllLines(list);
        var extra = Path.Combine(extracted, "Old.dll");
        File.WriteAllText(extra, "stale");
        Assert.Contains("Old.dll", Assert.Throws<InvalidDataException>(() =>
            RuntimeInventory.VerifyForLaunch(extracted)).Message);
        File.Delete(extra);
        File.WriteAllLines(list, known.Where(line => !line.EndsWith("boot.dbiplc")));
        Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(extracted));
        File.WriteAllLines(list, known.Where(line => !line.EndsWith("DBI.Drivers.Keyence.dll")));
        Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(extracted));
        foreach (string bad in new[] { known.First().ToLowerInvariant(), "not a hash",
            known[0][..66] + "CON.dll", known[0][..66] + "../out", known[0][..66] + "A.dll:other" })
        {
            File.WriteAllLines(list, known.Append(bad));
            Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(extracted));
        }
        File.Delete(list);
        Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(extracted));
        File.Delete(Path.Combine(extracted, "boot.dbiplc"));
        Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(extracted));
        File.Delete(Path.Combine(dir, "sdk.sha256"));
        Assert.Throws<InvalidDataException>(() => RuntimeInventory.VerifyForLaunch(dir));
    }
}
