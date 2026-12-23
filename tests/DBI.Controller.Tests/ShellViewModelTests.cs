using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Tests;

/// <summary>Hộp thoại giả — trả lời sẵn, ghi lại đã hỏi những gì.</summary>
internal sealed class ScriptedPrompt : IUserPrompt
{
    public string? ProjectToOpen { get; set; }
    public NewProjectRequest? NewProject { get; set; }
    public NewBlockRequest? NewBlock { get; set; }
    public string? TextAnswer { get; set; }
    public bool ConfirmAnswer { get; set; } = true;

    public List<string> Errors { get; } = new();
    public int ConfirmCount { get; private set; }
    public int ForceSafetyCount { get; private set; }

    public string? AskProjectToOpen() => ProjectToOpen;
    public string? CsvPath { get; set; }
    public string? AskCsvPath(string suggestedName) => CsvPath;
    public string? AskTagCsvToOpen() => CsvPath;
    public Action<TagImportPreview>? DuringPreview { get; set; }
    public Action<DeploymentReviewViewModel>? DuringReview { get; set; }
    public bool ReviewDeployment(DeploymentReviewViewModel review)
    {
        DuringReview?.Invoke(review);
        return !review.Comparison.ReadOnly && ConfirmAnswer;
    }

    public bool ConfirmTagImport(TagImportPreview preview)
    {
        DuringPreview?.Invoke(preview);
        return ConfirmAnswer;
    }
    public NewProjectRequest? AskNewProjectLocation() => NewProject;
    public string? AskSaveProjectAs(string suggestedName) => null;
    public NewBlockRequest? AskNewBlock(bool canCreateMain) => NewBlock;
    public string? AskText(string title, string prompt, string initialValue) => TextAnswer;

    public bool Confirm(string message, string title)
    {
        ConfirmCount++;
        return ConfirmAnswer;
    }

    public bool ConfirmForceSafety(string tagName, string dataTypeDescription, string valueText)
    {
        ForceSafetyCount++;
        return ConfirmAnswer;
    }

    public CloseWithForcesChoice? AskCloseWithForces(int forceCount) =>
        ConfirmAnswer ? CloseWithForcesChoice.KeepForcesAndClose : CloseWithForcesChoice.Cancel;

    public void ShowError(string message, string title) => Errors.Add(message);
    public void ShowInformation(string message, string title) { }
}

internal sealed class FakeThemeSwitcher : IThemeSwitcher
{
    public bool IsDark { get; private set; }
    public int ApplyCount { get; private set; }

    public void Apply(bool dark)
    {
        IsDark = dark;
        ApplyCount++;
    }
}

internal sealed class FakeLayoutPersistence : ILayoutPersistence
{
    public string? SavedTo { get; private set; }
    public string? RestoredFrom { get; private set; }
    public int ResetCount { get; private set; }

    public void Save(string layoutFilePath) => SavedTo = layoutFilePath;

    public bool Restore(string layoutFilePath)
    {
        RestoredFrom = layoutFilePath;
        return File.Exists(layoutFilePath);
    }

    public void ResetToDefault() => ResetCount++;
}

internal sealed class FakeCompiler : IProjectCompiler
{
    public CompileResult Result { get; set; } = new(true, new byte[] { 1, 2, 3 }, null, Array.Empty<CompileDiagnostic>());
    public int CompileCount { get; private set; }
    public CompileRequest? LastRequest { get; private set; }

    public Task<CompileResult> CompileAsync(CompileRequest request, CancellationToken cancellationToken = default)
    {
        CompileCount++;
        LastRequest = request;
        return Task.FromResult(Result);
    }
}

public class ShellViewModelTests
{
    private static (ShellViewModel Shell, ScriptedPrompt Prompt, FakeRuntimeClient Runtime, FakeCompiler Compiler) NewShell(
        TempWorkspace temp, FakeLayoutPersistence? layout = null)
    {
        var prompt = new ScriptedPrompt();
        var runtime = new FakeRuntimeClient();
        var compiler = new FakeCompiler();
        var launcher = new RecordingLauncher { PipeAvailable = true };

        var shell = new ShellViewModel(
            new ProjectService(new RecentProjectsService(temp.SettingsDirectory)),
            runtime,
            prompt,
            new IoCodeGenerator(),
            compiler,
            launcher,
            new FakeThemeSwitcher(),
            layout);

        return (shell, prompt, runtime, compiler);
    }

    // ── Vòng đời project ─────────────────────────────────────────────────────────

    [Fact]
    public async Task CompareDoesNotDeployAndChangedStateCancelsPendingApproval()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, runtime, _) = NewShell(temp);
        prompt.NewProject = new NewProjectRequest(temp.Root, "ReviewMachine");
        await shell.NewProjectCommand.ExecuteAsync(null);
        await shell.ConnectCommand.ExecuteAsync(null);
        Assert.True(shell.CanCompare);
        DeploymentComparison? review = null;
        prompt.DuringReview = model => review = model.Comparison;
        await shell.CompareDeploymentCommand.ExecuteAsync(null);
        Assert.Empty(prompt.Errors);
        Assert.True(review!.ReadOnly);
        Assert.Equal(RuntimeState.NoProgram, runtime.LastStatus!.State);
        prompt.ConfirmAnswer = false;
        await shell.DeployCommand.ExecuteAsync(null);
        Assert.False(review.ReadOnly);
        Assert.Equal(RuntimeState.NoProgram, runtime.LastStatus!.State);
        prompt.ConfirmAnswer = true;
        await shell.DeployCommand.ExecuteAsync(null);
        Assert.Equal(RuntimeState.Stopped, runtime.LastStatus!.State);
        string? revision = runtime.LastStatus.Revision;
        prompt.DuringReview = model =>
        {
            Assert.True(model.CanApply);
            Assert.True(model.Comparison.IsSame);
            runtime.SimulateFault("External change");
            Assert.False(model.CanApply);
            Assert.False(model.IsCurrent);
        };
        await shell.DeployAndRunCommand.ExecuteAsync(null);
        Assert.Equal(RuntimeState.Faulted, runtime.LastStatus!.State);
        Assert.Equal(revision, runtime.LastStatus.Revision);
        Assert.Single(prompt.Errors);
        Assert.Contains("changed", prompt.Errors[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedProjectKeepsDirtyTabsUntilRetryOrExplicitDiscard(bool retry)
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);
        prompt.NewProject = new NewProjectRequest(temp.Root, "Packaging");
        await shell.NewProjectCommand.ExecuteAsync(null);
        var project = shell.Project!;
        var table = project.TagTables[0];
        table.Tags.Clear();
        table.Tags.Add(new Tag { Name = "Batch", Direction = TagDirection.Memory, DataType = TagDataType.Int });
        table.Tags.Add(new Tag { Name = "Count", Direction = TagDirection.Memory, DataType = TagDataType.Int });
        project.WatchTables.Add(new WatchTable { Name = "Checks", TagNames = ["Batch"] });
        await shell.SaveAllCommand.ExecuteAsync(null);
        Assert.Empty(prompt.Errors);
        var before = File.ReadAllText(project.ProjectFilePath);
        var drivers = project.Devices.Count;
        int originalScan = project.Runtime.ScanIntervalMs;
        shell.OpenDiagnosticsCommand.Execute(null);
        var dashboard = Assert.Single(shell.Editors.Documents.OfType<ControllerDashboardViewModel>());
        shell.OpenDevicesCommand.Execute(null);
        var devices = Assert.Single(shell.Editors.Documents.OfType<DeviceConfigurationViewModel>());
        shell.OpenWatchCommand.Execute(null);
        var watch = Assert.Single(shell.Editors.Documents.OfType<WatchTableViewModel>());
        var tags = shell.Editors.OpenTagTable(project, table, new IoCodeGenerator());
        dashboard.ScanMs = "35";
        devices.AddSimulationCommand.Execute(null);
        watch.SelectedTagName = "Count";
        watch.AddSelectedTagCommand.Execute(null);
        tags.Rows[0].Name = "NextBatch";
        DocumentViewModelBase[] edited = [dashboard, devices, watch, tags];
        Assert.All(edited, doc => Assert.True(doc.IsDirty));
        using (File.Open(project.ProjectFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await shell.SaveAllCommand.ExecuteAsync(null);
        Assert.Single(prompt.Errors);
        Assert.All(edited, doc => Assert.True(doc.IsDirty && doc.Title.EndsWith('*')));
        Assert.Equal(before, File.ReadAllText(project.ProjectFilePath));
        Assert.Equal(["Batch"], project.WatchTables.Single().TagNames);
        Assert.Equal(originalScan, project.Runtime.ScanIntervalMs);
        Assert.Equal("35", dashboard.ScanMs);
        prompt.Errors.Clear();
        if (retry)
        {
            await shell.SaveAllCommand.ExecuteAsync(null);
            Assert.Empty(prompt.Errors);
            Assert.All(edited, doc => Assert.False(doc.IsDirty));
            var copy = temp.NewService().Open(project.ProjectFilePath).Project!;
            Assert.Equal(35, copy.Runtime.ScanIntervalMs);
            Assert.Equal(drivers + 1, copy.Devices.Count);
            Assert.Equal(["NextBatch", "Count"], copy.WatchTables.Single().TagNames);
        }
        else
        {
            prompt.ConfirmAnswer = false;
            Assert.False(shell.Editors.Close(tags));
            prompt.ConfirmAnswer = true;
            foreach (var doc in edited) Assert.True(shell.Editors.Close(doc));
            Assert.Equal(originalScan, project.Runtime.ScanIntervalMs);
            Assert.Equal(drivers, project.Devices.Count);
            Assert.Equal(["Batch"], project.WatchTables.Single().TagNames);
            Assert.Equal("Batch", table.Tags[0].Name);
            Assert.DoesNotContain("NextBatch", File.ReadAllText(new IoCodeGenerator().GetGeneratedFilePath(project)));
            Assert.Equal(before, File.ReadAllText(project.ProjectFilePath));
        }
        Assert.False(shell.HasUnsavedChanges);
    }

    [Fact]
    public async Task CompileAndLiveDiagnosticsOpenTheDeclaredBlockWithoutOverwritingEdits()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, compiler) = NewShell(temp);
        prompt.NewProject = new NewProjectRequest(temp.Root, "Navigation");
        await shell.NewProjectCommand.ExecuteAsync(null);
        var path = temp.At("Blocks", "Main.cs");
        var error = new CompileDiagnostic("CS1001", CompileDiagnosticSeverity.Error, "Expected", "Blocks/Main.cs", 2, 4);
        compiler.Result = new(false, null, null, [error]);
        await shell.CompileCommand.ExecuteAsync(null);
        Assert.Null(shell.BuiltRevision);
        var entry = Assert.Single(shell.Inspector.Information, line => line.HasLocation);
        shell.Inspector.NavigateCommand.Execute(entry);
        var editor = Assert.IsType<CodeEditorViewModel>(shell.Editors.ActiveDocument);
        Assert.Equal((2, 4), (editor.CaretLine, editor.CaretColumn));
        Assert.True(editor.FocusAtCaret);
        Assert.True(editor.TryTakePendingCaretOffset(out int offset));
        Assert.Equal(TextPositionMath.PositionToOffset(editor.Text, 2, 4), offset);
        Assert.False(editor.FocusAtCaret);
        Assert.False(editor.IsDirty);
        editor.Text = "abc\r\nNạp\r\nline";
        shell.Inspector.SetCodeDiagnostics([error with { FilePath = path, Line = 2, Column = 200 }]);
        var live = Assert.Single(shell.Inspector.Diagnostics, row => row.FromEditor);
        shell.Inspector.NavigateCommand.Execute(live);
        Assert.Same(editor, shell.Editors.ActiveDocument);
        Assert.True(editor.IsDirty);
        Assert.True(editor.TryTakePendingCaretOffset(out int fresh));
        Assert.Equal(8, fresh);
        Assert.Equal("abc\r\nNạp\r\nline", editor.Text);
        shell.Inspector.SetCodeDiagnostics([error with { FilePath = "Blocks/../Outside.cs" },
            error with { FilePath = "Generated/IO.g.cs" }]);
        foreach (var item in shell.Inspector.Diagnostics) shell.Inspector.NavigateCommand.Execute(item);
        Assert.False(editor.TryTakePendingCaretOffset(out _));
        Assert.Single(shell.Editors.Documents);
        await shell.CloseProjectCommand.ExecuteAsync(null);
        Assert.DoesNotContain(shell.Inspector.Information, item => item.HasLocation);
        Assert.DoesNotContain(shell.Inspector.Diagnostics, item => item.HasLocation);
        Assert.Empty(prompt.Errors);
    }

    [Fact]
    public async Task SimulationPage_ReachesAllSignalsIncludingMemoryAndFiltersAcrossPages()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);
        prompt.NewProject = new NewProjectRequest(temp.Root, "Production");
        await shell.NewProjectCommand.ExecuteAsync(null);
        var project = shell.Project!;
        project.Devices.Clear();
        project.Devices.Add(new() { DriverType = "Simulation", Name = "SIM" });
        project.TagTables[0].Tags.Clear();
        var tags = project.TagTables[0].Tags;
        for (int i = 0; i < 302; i++)
            tags.Add(new Tag { Name = $"Input{i}", Direction = TagDirection.Input, Device = "SIM",
                Comment = i == 301 ? "Part present" : "", DataType = TagDataType.Bool });
        tags.Add(new Tag { Name = "Counter", Direction = TagDirection.Memory, DataType = TagDataType.Int });
        tags.Add(new Tag { Name = "Hardware", Direction = TagDirection.Input, Device = "PLC" });
        shell.OpenDiagnosticsCommand.Execute(null);
        var view = Assert.Single(shell.Editors.Documents.OfType<ControllerDashboardViewModel>());
        view.RefreshProject();
        view.SelectedTab = 2;
        Assert.Equal(100, view.SignalsView.Count);
        Assert.False(view.PreviousPageCommand.CanExecute(null));
        for (int i = 0; i < 3; i++) view.NextPageCommand.Execute(null);
        Assert.False(view.NextPageCommand.CanExecute(null));
        Assert.Equal(["Input300", "Input301", "Counter"], view.SignalsView.Select(s => s.Tag.Name));
        Assert.False(view.SignalsView[1].Ready);
        Assert.False(view.SignalsView[2].Editable);
        view.SignalFilter = " present ";
        Assert.Equal("Input301", Assert.Single(view.SignalsView).Tag.Name);
        Assert.False(view.PreviousPageCommand.CanExecute(null));
        view.SignalFilter = "count";
        Assert.Equal("Counter", Assert.Single(view.SignalsView).Tag.Name);
        view.SignalFilter = "SIM";
        Assert.Equal(100, view.SignalsView.Count);
        view.SignalFilter = "hardware";
        Assert.Empty(view.SignalsView);
    }

    [Fact]
    public async Task SaveUpdatesOpenAndClosedWatchTablesAndInvalidatesStaleForceInput()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, runtime, _) = NewShell(temp);
        prompt.NewProject = new NewProjectRequest(temp.Root, "Test");
        await shell.NewProjectCommand.ExecuteAsync(null);
        var project = shell.Project!;
        var table = project.TagTables[0];
        table.Tags.Add(new Tag { Name = "A", Direction = TagDirection.Memory, DataType = TagDataType.Int });
        table.Tags.Add(new Tag { Name = "B", Direction = TagDirection.Memory, DataType = TagDataType.Bool });
        project.WatchTables.Add(new WatchTable { Name = "One", TagNames = ["A", "B"] });
        project.WatchTables.Add(new WatchTable { Name = "Two", TagNames = ["B", "A"] });
        await shell.SaveAllCommand.ExecuteAsync(null);
        var tags = shell.Editors.OpenTagTable(project, table, new IoCodeGenerator());
        shell.OpenWatchCommand.Execute(null);
        var watch = Assert.Single(shell.Editors.Documents.OfType<WatchTableViewModel>());
        var forces = shell.Editors.OpenForceTable(runtime, project);
        forces.SelectedTagName = "A";
        forces.NewValueText = "25";
        watch.Rows[0].ModifyText = "65";
        tags.Rows[0].Name = "B";
        tags.Rows[0].DataType = TagDataType.Real;
        tags.Rows[1].Name = "A";
        await shell.SaveAllCommand.ExecuteAsync(null);
        Assert.Equal(["B", "A"], watch.Rows.Select(r => r.Name).ToList());
        Assert.Equal(TagDataType.Real, watch.Rows[0].DataType);
        Assert.Equal("", watch.Rows[0].ModifyText);
        Assert.Equal("", forces.NewValueText);
        Assert.Null(forces.SelectedTagName);
        var disk = new ProjectService(new RecentProjectsService(temp.SettingsDirectory)).Open(project.ProjectFilePath);
        Assert.Equal(["A", "B"], disk.Project!.WatchTables[1].TagNames);
        tags.SelectedRow = tags.Rows[0];
        tags.DeleteRowCommand.Execute(null);
        await shell.SaveAllCommand.ExecuteAsync(null);
        Assert.True(watch.Rows[0].IsMissing);
        Assert.False(watch.Rows[0].CanModify);
        Assert.Equal("Missing tag", watch.Rows[0].ValueText);
        await shell.CloseStudioAsync();
    }

    [Fact]
    public void TaoProjectMoi_DungCayVaCapNhatThanhTrangThai()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        Assert.NotNull(shell.Project);
        Assert.Equal("MyMachine", shell.StatusBar.ProjectName);

        var root = Assert.Single(shell.ProjectTree.Roots);
        Assert.Equal("MyMachine", root.Title);
        Assert.Equal(7, root.Children.Count);   // Device Config / Diagnostics / Blocks / Tags / Generated / Watch / Devices
        Assert.Contains(root.Children, c => c.Key == "ProgramBlocks" && c.Children.Count == 1);
    }

    [Fact]
    public void ThemKhoiMoi_SinhTepVaMoDungTab()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        prompt.NewBlock = new NewBlockRequest("Conveyor", BlockKind.FunctionBlock, "Logic bang tai");
        shell.AddBlockCommand.Execute(null);

        Assert.Contains(shell.Project!.Blocks, b => b.Name == "Conveyor" && b.Kind == BlockKind.FunctionBlock);
        Assert.True(File.Exists(temp.At("Blocks", "Conveyor.cs")));
        Assert.Contains("class Conveyor", File.ReadAllText(temp.At("Blocks", "Conveyor.cs")));
        Assert.Contains(shell.Editors.Documents.OfType<CodeEditorViewModel>(), d => d.Block.Name == "Conveyor");
    }

    [Fact]
    public void KhongTaoMainThuHai()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        prompt.NewBlock = new NewBlockRequest("Main2", BlockKind.Main, "khong hop le");
        shell.AddBlockCommand.Execute(null);

        Assert.Single(prompt.Errors);
        Assert.DoesNotContain(shell.Project!.Blocks, b => b.Name == "Main2");
    }

    [Fact]
    public void DoiTenKhoi_DoiCaTepClassVaDbiproj()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        prompt.NewBlock = new NewBlockRequest("Conveyor", BlockKind.FunctionBlock, "");
        shell.AddBlockCommand.Execute(null);

        var blockNode = shell.ProjectTree.Roots[0].Children
            .Single(c => c.Key == "ProgramBlocks").Children.Single(c => c.Title == "Conveyor");

        prompt.TextAnswer = "Line1";
        shell.RenameBlockCommand.Execute(blockNode);

        Assert.DoesNotContain(shell.Project!.Blocks, b => b.Name == "Conveyor");
        var renamed = Assert.Single(shell.Project.Blocks, b => b.Name == "Line1");
        Assert.Equal("Blocks/Line1.cs", renamed.FileName);
        Assert.True(File.Exists(temp.At("Blocks", "Line1.cs")));
        Assert.False(File.Exists(temp.At("Blocks", "Conveyor.cs")));
        Assert.Contains("class Line1", File.ReadAllText(temp.At("Blocks", "Line1.cs")));
    }

    [Fact]
    public void XoaKhoi_XoaDungTep()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        prompt.NewBlock = new NewBlockRequest("Conveyor", BlockKind.FunctionBlock, "");
        shell.AddBlockCommand.Execute(null);

        var blockNode = shell.ProjectTree.Roots[0].Children
            .Single(c => c.Key == "ProgramBlocks").Children.Single(c => c.Title == "Conveyor");

        shell.DeleteBlockCommand.Execute(blockNode);

        Assert.DoesNotContain(shell.Project!.Blocks, b => b.Name == "Conveyor");
        Assert.False(File.Exists(temp.At("Blocks", "Conveyor.cs")));
    }

    [Fact]
    public void DatKhoiKhacLamMain_HaMainCuXuongFunctionBlock()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);
        prompt.NewBlock = new NewBlockRequest("Conveyor", BlockKind.FunctionBlock, "");
        shell.AddBlockCommand.Execute(null);

        var blockNode = shell.ProjectTree.Roots[0].Children
            .Single(c => c.Key == "ProgramBlocks").Children.Single(c => c.Title == "Conveyor");

        shell.SetMainBlockCommand.Execute(blockNode);

        Assert.Equal(BlockKind.Main, shell.Project!.Blocks.Single(b => b.Name == "Conveyor").Kind);
        Assert.Equal(BlockKind.FunctionBlock, shell.Project.Blocks.Single(b => b.Name == "Main").Kind);
    }

    [Fact]
    public void MoProjectSchemaTuongLai_HienLoiRoRangKhongCrash()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);
        shell.CloseProjectCommand.Execute(null);

        string path = temp.At("MyMachine.dbiproj");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"1.0\"", "\"9.0\""));

        prompt.ProjectToOpen = path;
        shell.OpenProjectCommand.Execute(null);

        Assert.Null(shell.Project);
        Assert.Single(prompt.Errors);
        Assert.Contains("9.0", prompt.Errors[0]);
    }

    [Fact]
    public void DongProject_ConThayDoiChuaLuu_HoiLaiTruoc()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        var editor = shell.Editors.OpenBlock(shell.Project!.Blocks[0], shell.Project.ProjectDirectory);
        editor.Text += "\n// sửa";

        prompt.ConfirmAnswer = false;
        shell.CloseProjectCommand.Execute(null);

        Assert.Equal(1, prompt.ConfirmCount);
        Assert.NotNull(shell.Project);           // người dùng huỷ -> project vẫn mở

        prompt.ConfirmAnswer = true;
        shell.CloseProjectCommand.Execute(null);

        Assert.Null(shell.Project);
        Assert.Empty(shell.Editors.Documents);
    }

    // ── Tài liệu ─────────────────────────────────────────────────────────────────

    [Fact]
    public void MoNhieuTabVaDongTungCai()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        var project = shell.Project!;
        File.WriteAllText(temp.At("Blocks", "Conveyor.cs"), "// conveyor");
        project.Blocks.Add(new CodeBlock { Name = "Conveyor", FileName = "Blocks/Conveyor.cs" });

        shell.Editors.OpenBlock(project.Blocks[0], project.ProjectDirectory);
        var second = shell.Editors.OpenBlock(project.Blocks[1], project.ProjectDirectory);

        Assert.Equal(2, shell.Editors.Documents.Count);
        Assert.Same(second, shell.Editors.ActiveDocument);

        shell.CloseDocumentCommand.Execute(second);

        Assert.Single(shell.Editors.Documents);
        Assert.Equal("Main", shell.Editors.ActiveDocument!.BaseTitle);
    }

    [Fact]
    public void MoLaiKhoiDaMo_ChuyenSangTabCu_KhongTaoTabTrung()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        var block = shell.Project!.Blocks[0];
        var first = shell.Editors.OpenBlock(block, shell.Project.ProjectDirectory);
        var again = shell.Editors.OpenBlock(block, shell.Project.ProjectDirectory);

        Assert.Same(first, again);
        Assert.Single(shell.Editors.Documents);
    }

    [Fact]
    public async Task SuaRoiLuu_XoaDauSaoTrenTieuDeTab()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        var editor = shell.Editors.OpenBlock(shell.Project!.Blocks[0], shell.Project.ProjectDirectory);
        Assert.Equal("Main", editor.Title);

        editor.Text += "\n// sửa";
        Assert.True(editor.IsDirty);
        Assert.Equal("Main *", editor.Title);

        await shell.SaveAllCommand.ExecuteAsync(null);

        Assert.False(editor.IsDirty);
        Assert.Equal("Main", editor.Title);
        Assert.Contains("// sửa", File.ReadAllText(temp.At("Blocks", "Main.cs")));
    }

    [Fact]
    public void MoKhoiThieuTepCs_GhiCanhBaoVaoInspector_KhongCrash()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        File.Delete(temp.At("Blocks", "Main.cs"));
        shell.Editors.OpenBlock(shell.Project!.Blocks[0], shell.Project.ProjectDirectory);

        lock (shell.Inspector.LogLock)
        {
            Assert.Contains(shell.Inspector.Information.ToList(), e => e.Message.Contains("does not exist"));
        }
    }

    // ── Inspector ────────────────────────────────────────────────────────────────

    [Fact]
    public void ChonNodeTrenCay_InspectorHienThuocTinhTuongUng()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        var blockNode = shell.ProjectTree.Roots[0].Children
            .Single(c => c.Key == "ProgramBlocks").Children[0];

        shell.ProjectTree.SelectedNode = blockNode;

        Assert.Equal("Main", shell.Inspector.SelectedNodeTitle);
        Assert.Contains(shell.Inspector.Properties, p => p.Name == "File" && p.Value == "Blocks/Main.cs");
        Assert.Contains(shell.Inspector.Properties, p => p.Name == "Block Kind" && p.Value == "Main");
    }

    [Fact]
    public async Task EditableMetadataIsPersistedAndTreeStateIsIndependentOfDisplayLabels()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);
        prompt.NewProject = new NewProjectRequest(temp.Root, "Line");
        await shell.NewProjectCommand.ExecuteAsync(null);
        var project = shell.Project!;
        var root = shell.ProjectTree.Roots.Single();
        shell.ProjectTree.SelectedNode = root;
        shell.Inspector.Properties.Single(row => row.IsEditable).Value = "Băng tải trạm A";
        Assert.True(shell.HasUnsavedChanges);
        var folder = root.Children.Single(row => row.Key == "ProgramBlocks");
        folder.IsExpanded = false;
        folder.Title = "Localized";
        var block = folder.Children.Single();
        shell.ProjectTree.SelectedNode = block;
        shell.Inspector.Properties.Single(row => row.IsEditable).Value = "Khởi tạo khi bắt đầu";
        var readOnly = shell.Inspector.Properties.Single(row => row.Value == "Blocks/Main.cs");
        readOnly.Value = "Blocks/Missing.cs";
        Assert.Equal("Blocks/Main.cs", readOnly.Value);
        await shell.SaveAllCommand.ExecuteAsync(null);
        Assert.False(shell.HasUnsavedChanges);
        Assert.False(shell.ProjectTree.Roots.Single().Children.Single(row => row.Key == folder.Key).IsExpanded);
        Assert.Same(project.Blocks.Single(), shell.ProjectTree.SelectedNode?.Payload);
        var reopened = temp.NewService().Open(project.ProjectFilePath).Project!;
        Assert.Equal("Băng tải trạm A", reopened.Description);
        Assert.Equal("Khởi tạo khi bắt đầu", reopened.Blocks.Single().Comment);
        await shell.CloseProjectCommand.ExecuteAsync(null);
        Assert.Empty(shell.Inspector.Properties);
        Assert.Null(shell.ProjectTree.SelectedNode);
    }

    [Fact]
    public void Inspector_GioiHanSoDongLog()
    {
        var inspector = new InspectorViewModel();

        for (int i = 0; i < InspectorViewModel.MaxLogEntries + 50; i++)
            inspector.LogInformation($"dòng {i}");

        Assert.Equal(InspectorViewModel.MaxLogEntries, inspector.Information.Count);
        Assert.Equal("dòng 549", inspector.Information[^1].Message);
    }

    [Fact]
    public void Fault_TuRuntime_GhiVaoTabDiagnostics()
    {
        using var temp = new TempWorkspace();
        var (shell, _, runtime, _) = NewShell(temp);

        runtime.SimulateFault("Chia cho 0 ở khối Conveyor");

        Assert.Contains(shell.Inspector.Diagnostics,
            e => e.Severity == IssueSeverity.Error && e.Message.Contains("Chia cho 0"));
    }

    // ── Theme và layout ──────────────────────────────────────────────────────────

    [Fact]
    public void DoiTheme_QuaIThemeSwitcher_KhongPhaiDoiChuoiMauTrenViewModel()
    {
        using var temp = new TempWorkspace();
        var theme = new FakeThemeSwitcher();

        var shell = new ShellViewModel(
            new ProjectService(new RecentProjectsService(temp.SettingsDirectory)),
            new FakeRuntimeClient(), new ScriptedPrompt(), new IoCodeGenerator(),
            new FakeCompiler(), new RecordingLauncher { PipeAvailable = true }, theme);

        Assert.False(shell.IsDarkMode);

        shell.ToggleThemeCommand.Execute(null);

        Assert.True(theme.IsDark);
        Assert.True(shell.IsDarkMode);
        Assert.Equal("Light Theme", shell.ThemeToggleText);
    }

    [Fact]
    public void ResetLayout_GoiXuongLopLuuBoCuc()
    {
        using var temp = new TempWorkspace();
        var layout = new FakeLayoutPersistence();
        var (shell, _, _, _) = NewShell(temp, layout);

        shell.ResetLayoutCommand.Execute(null);

        Assert.Equal(1, layout.ResetCount);
        Assert.Contains(shell.Inspector.Information, e => e.Message.Contains("default layout"));
    }

    [Fact]
    public void Layout_LuuVaoThuMucDbistudioCuaProject()
    {
        using var temp = new TempWorkspace();
        var layout = new FakeLayoutPersistence();
        var (shell, prompt, _, _) = NewShell(temp, layout);

        Assert.Null(shell.LayoutFilePath);   // chưa mở project thì chưa có chỗ lưu

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        shell.SaveLayout();

        Assert.Equal(Path.Combine(temp.Root, ProjectService.StudioFolder, "layout.xml"), layout.SavedTo);
        Assert.True(Directory.Exists(Path.GetDirectoryName(layout.SavedTo!)!));
    }

    // ── Bảng tra ContentId → ViewModel ───────────────────────────────────────────

    [Fact]
    public void ResolveContent_TraDungViewModelChoTungContentId()
    {
        using var temp = new TempWorkspace();
        var (shell, prompt, _, _) = NewShell(temp);

        prompt.NewProject = new NewProjectRequest(temp.Root, "MyMachine");
        shell.NewProjectCommand.Execute(null);

        var editor = shell.Editors.OpenBlock(shell.Project!.Blocks[0], shell.Project.ProjectDirectory);

        Assert.Same(shell.ProjectTree, shell.ResolveContent("ProjectTree"));
        Assert.Same(shell.Inspector, shell.ResolveContent("Inspector"));
        Assert.Same(shell.TaskCards, shell.ResolveContent("TaskCards"));
        Assert.Same(editor, shell.ResolveContent(editor.ContentId));

        // ContentId lạ -> null, để lớp bố cục bỏ qua thay vì dựng panel rỗng.
        Assert.Null(shell.ResolveContent("KhongCoPanelNay"));
        Assert.Null(shell.ResolveContent(null));
    }

    [Fact]
    public void ContentId_CuaTabMaNguon_OnDinhGiuaCacPhien()
    {
        var block = new CodeBlock { Name = "Conveyor", FileName = "Blocks/Conveyor.cs" };

        Assert.Equal("Block:Blocks/Conveyor.cs", CodeEditorViewModel.ContentIdFor(block));

        // Hai khối trùng tên ở thư mục khác nhau phải ra ContentId khác nhau.
        var other = new CodeBlock { Name = "Conveyor", FileName = "Blocks/Line2/Conveyor.cs" };
        Assert.NotEqual(CodeEditorViewModel.ContentIdFor(block), CodeEditorViewModel.ContentIdFor(other));
    }

    // ── Cảnh báo khi đóng Studio ─────────────────────────────────────────────────

    [Fact]
    public async Task DongStudioLucMayDangChay_CoCanhBaoRangKhongDungMay()
    {
        using var temp = new TempWorkspace();
        var (shell, _, runtime, _) = NewShell(temp);

        Assert.Null(shell.ClosingWarning);

        await runtime.ConnectAsync(new RuntimeConnectionTarget());
        await runtime.DeployAsync(
            Array.Empty<byte>(), SampleAssembly.ConveyorRoutes(), SampleAssembly.SimulationDevice());

        Assert.Equal(RuntimeState.Running, shell.StatusBar.RuntimeState);
        Assert.NotNull(shell.ClosingWarning);
        Assert.Contains("will not stop the PLC", shell.ClosingWarning, StringComparison.OrdinalIgnoreCase);
    }
}
