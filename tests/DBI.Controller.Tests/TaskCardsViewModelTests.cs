using MemorySnapshot = DBI.Controller.Core.Models.MemorySnapshot;
using DBI.Controller.Runtime.Loading;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.SDK.Primitives;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Tests;

public sealed class TaskCardsViewModelTests
{
    [Fact]
    public void InsertInstruction_RaisesSnippetRequest()
    {
        var cards = new TaskCardsViewModel();
        TaskCardItem? requested = null;
        cards.SnippetRequested += (_, item) => requested = item;

        cards.InsertInstructionCommand.Execute(cards.Instructions.First(i => i.Name == "Ton"));

        Assert.NotNull(requested);
        Assert.Contains("Ton", requested!.Snippet);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task AllToolboxInstructionsGenerateCompilableCodeAndKeepStateBetweenScans(string eol)
    {
        var cards = new TaskCardsViewModel();
        Assert.Equal(typeof(Ton).Assembly.GetExportedTypes().Where(t => t.IsClass && t.Namespace == typeof(Ton).Namespace)
            .Select(t => t.Name).Order(), cards.Instructions.Select(i => i.Name).Order());
        var compiler = new RoslynCompilerService();
        var editor = NewEditor("""
            namespace UserProgram;
            public sealed class Main : DBI.Controller.SDK.ControllerProgram
            { // Keep the user's notes
                public override void Execute()
                {
                    // Existing implementation
                    System.GC.KeepAlive(IO);
                }
            }
            """.ReplaceLineEndings(eol));
        foreach (var item in cards.Instructions)
        {
            editor.GoTo(editor.Text.Split('\n').Length - 2, 5);
            Assert.True(editor.TryInsertInstruction(item, out string reason), reason);
            Assert.True(editor.IsDirty);
            Assert.Equal(5, editor.PendingSelectionLength);
            Assert.True(editor.TryTakePendingCaretOffset(out int selection));
            Assert.Equal("false", editor.Text.Substring(selection, 5));
            editor.InsertAtCaret("IO[\"Part\"]");
            Assert.Contains(item.Invocation(item.Variable).Replace("false", "IO[\"Part\"]", StringComparison.Ordinal)
                .Split(',')[0], editor.Text);
            Assert.Contains(item.Declaration(item.Variable), editor.Text);
            Assert.Equal(1, editor.Text.Split(item.Declaration(item.Variable)).Length - 1);
        }
        Assert.Equal(cards.Instructions.Count, editor.Text.Split("IO[\"Part\"]").Length - 1);
        Assert.Contains("{ // Keep the user's notes" + eol, editor.Text);
        Assert.Equal(editor.Text, editor.Text.ReplaceLineEndings(eol));
        var result = await compiler.CompileAsync(new([new("Main.cs", editor.Text)], "Device",
            CompileOptimizationLevel.Release));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Select(d => d.Message)));
    }

    [Theory]
    [InlineData("public static class Helper { public static void Scan() { $$ } }")]
    [InlineData("class Main { $$ }")]
    [InlineData("class Main { void Execute() => $$Call(); }")]
    [InlineData("class Main { void Execute() { if ($$test) X(); } }")]
    [InlineData("class Main { void Execute() { string s = \"test$$\"; } }")]
    [InlineData("class Main { void Execute() { /* this $$ comment */ } }")]
    [InlineData("class Main { void Execute() { return; $$ } }")]
    [InlineData("class Main { void Execute() { Action a = () => { $$ }; } }")]
    [InlineData("class Main { void Execute() { X(; $$ } }")]
    public void InstructionNeverInsertsIntoExpressionCommentOrStaticMethod(string sample)
    {
        string original = sample.Replace("$$", "");
        var editor = NewEditor(original);
        editor.GoTo(1, sample.IndexOf("$$", StringComparison.Ordinal) + 1);
        var card = new TaskCardsViewModel().Instructions[0];
        Assert.False(editor.TryInsertInstruction(card, out string reason));
        Assert.NotEmpty(reason);
        Assert.Equal(original, editor.Text);
        Assert.False(editor.IsDirty);
    }

    [Theory]
    [InlineData(BlockKind.FunctionBlock, "Conveyor", "\r\n")]
    [InlineData(BlockKind.FunctionBlock, "Conveyor", "\n")]
    [InlineData(BlockKind.Main, "Main", "\r\n")]
    [InlineData(BlockKind.Main, "Main", "\n")]
    public void UntouchedBlockStartsAtValidToolboxPosition(BlockKind kind, string name, string newline)
    {
        string source = BlockTemplates.For(kind, name).ReplaceLineEndings(newline);
        var editor = new CodeEditorViewModel(new CodeBlock { Name = name, Kind = kind }, "temp.cs", source);
        var tof = new TaskCardsViewModel().Instructions.Single(item => item.Code == "TOF");
        Assert.False(editor.IsDirty);
        Assert.True(editor.TryInsertInstruction(tof, out var reason), reason);
        Assert.Contains("Tof _tof = new(1000);", editor.Text);
        Assert.Contains(newline + "        _tof.Update(false);" + newline, editor.Text);
        Assert.Equal(editor.Text, editor.Text.ReplaceLineEndings(newline));
    }

    [Fact]
    public void ClickOnTemplateHintInsertsBelowItAndKeepsUserNotes()
    {
        string source = BlockTemplates.FunctionBlock("Conveyor");
        var editor = NewEditor(source);
        editor.GoTo(21, 16);
        var tof = new TaskCardsViewModel().Instructions.Single(item => item.Code == "TOF");
        Assert.True(editor.TryInsertInstruction(tof, out var reason), reason);
        Assert.Contains("// Viết logic điều khiển tại đây\n        _tof.Update(false);", editor.Text.ReplaceLineEndings("\n"));
        var user = NewEditor(source.Replace("Viết logic điều khiển tại đây", "Ghi chú của người dùng"));
        user.GoTo(21, 16);
        Assert.False(user.TryInsertInstruction(tof, out _));
        Assert.False(user.IsDirty);
        user.GoTo(1, 1);
        Assert.False(user.TryInsertInstruction(tof, out string hint));
        Assert.Contains("Execute", hint);
        Assert.Contains("dòng 22", hint);
    }

    [Fact]
    public async Task ToolboxCounterRunsInFunctionBlockWithItsOwnIoParameter()
    {
        var editor = NewEditor("""
            using DBI.Controller.SDK.IO;
            sealed class Main : DBI.Controller.SDK.ControllerProgram
            {
                private readonly Station _station = new();
                public override void Execute() => _station.Scan(IO);
            }
            sealed class Station
            {
                public void Scan(global::DBI.Controller.SDK.IO.IOContainer io)
                {
                    io.SetInt("Count", 0);
                }
            }
            namespace DBI.Controller.SDK.IO
            {
                public partial class IOContainer
                {
                    public bool Photo_eye => GetBool("Photo-eye");
                }
            }
            """);
        editor.GoTo(11, 9);
        var card = new TaskCardsViewModel().Instructions.Single(item => item.Code == "CTU");
        Assert.True(editor.TryInsertInstruction(card, out var reason), reason);
        Assert.Equal("io.Photo_eye", editor.InsertTagReference("Photo-eye", out _));
        Assert.Contains("_countUp.Update(io.Photo_eye, reset: false);", editor.Text);
        editor.Text = editor.Text.Replace(", 0);", ", _countUp.Value);");
        var result = await new RoslynCompilerService().CompileAsync(new([new("Program.cs", editor.Text)],
            "ToolboxSample", CompileOptimizationLevel.Release));
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Select(d => d.Message)));

        var image = new MemorySnapshot();
        var loader = new UserProgramLoader();
        try
        {
            var program = loader.Load(result.AssemblyBytes!, image);
            program.OnStart();
            foreach (var (input, count) in new[] { (false, 0), (true, 1), (true, 1), (false, 1), (true, 2) })
            {
                image.SetBool("Photo-eye", input);
                program.Execute();
                Assert.Equal(count, image.GetInt("Count"));
            }
            program.OnStop();
        }
        finally { loader.UnloadProgram(); }
    }

    [Theory]
    [InlineData("class A { void Scan(IOContainer @in) { $$ } }", "@in.Part")]
    [InlineData("class A { void Scan(IOContainer a) { void F(IOContainer b) { $$ } } }", "b.Part")]
    [InlineData("class A { void Scan(IOContainer a) {} void Execute() { $$ } }", "IO.Part")]
    [InlineData("class A { void Scan(IOContainer a, IOContainer b) { $$ } }", null)]
    public void InsertTagUsesOnlyUnambiguousParameterInCurrentScope(string source, string? expected)
    {
        var editor = NewEditor(source.Replace("$$", ""));
        editor.GoTo(1, source.IndexOf("$$", StringComparison.Ordinal) + 1);
        Assert.Equal(expected, editor.InsertTagReference("Part", out var message));
        Assert.NotEmpty(message);
        Assert.Equal(source.Replace("$$", expected ?? ""), editor.Text);
        Assert.Equal(expected != null, editor.IsDirty);
    }

    [Fact]
    public void RepeatedInstructionHasOwnNameAndReturnsFocusToFirstArgument()
    {
        var editor = NewEditor(BlockTemplates.Main());
        var cards = new TaskCardsViewModel { FilterText = "ctd" };
        var card = Assert.IsType<TaskCardItem>(Assert.Single(Assert.Single(cards.Groups).Items));
        Assert.Equal("CounterDown", card.Name);
        for (int i = 1; i <= 2; ++i)
        {
            int line = Array.FindIndex(editor.Text.Split('\n'), s => s.Contains("Ví dụ điều khiển")) + 1;
            editor.GoTo(line, 1);
            Assert.True(editor.TryInsertInstruction(card, out string reason), reason);
            Assert.True(editor.FocusAtCaret);
            Assert.Contains(card.Invocation(card.Variable + (i == 1 ? "" : "2")), editor.Text);
        }
    }

    [Fact]
    public void CodeEditor_InsertsSnippetAtCaret()
    {
        var editor = new CodeEditorViewModel(
            new CodeBlock { Name = "Main", FileName = "Blocks/Main.cs" },
            Path.Combine(Path.GetTempPath(), "Main.cs"),
            "abc\ndef");
        editor.CaretLine = 2;
        editor.CaretColumn = 2;

        editor.InsertAtCaret("X");

        Assert.Equal("abc\ndXef", editor.Text);
    }

    [Fact]
    public void InsertAtCaret_MultiLineSnippet_CaretCuoiDoanChen()
    {
        var editor = NewEditor("abc\ndef");
        editor.CaretLine = 2;
        editor.CaretColumn = 2;

        editor.InsertAtCaret("X\nY");

        Assert.Equal("abc\ndX\nYef", editor.Text);
        // Chèn tại offset 5 ('e'), snippet dài 3 → caret-end offset 8 = ngay sau 'Y' (dòng 3 cột 2).
        Assert.Equal(3, editor.CaretLine);
        Assert.Equal(2, editor.CaretColumn);
        // Pending caret cho tầng WPF consume: offset cuối đoạn chèn.
        Assert.True(editor.TryTakePendingCaretOffset(out int pending));
        Assert.Equal("abc\ndX\nY".Length, pending);
    }

    [Fact]
    public void InsertAtCaret_CRLF_Chuẩn()
    {
        var editor = NewEditor("abc\r\ndef");
        editor.CaretLine = 2;
        editor.CaretColumn = 2;

        editor.InsertAtCaret("X");

        // Chèn vào text GỐC (giữ CRLF), không normalize mất \r.
        Assert.Equal("abc\r\ndXef", editor.Text);
        Assert.True(editor.TryTakePendingCaretOffset(out int pending));
        Assert.Equal(7, pending); // offset của 'X' + 1 = sau ký tự chèn
    }

    [Fact]
    public void InsertAtCaret_CaretNgoaiPhamVi_KhongCrash()
    {
        var editor = NewEditor("abc\ndef");

        editor.CaretLine = 99;
        editor.CaretColumn = 99;

        editor.InsertAtCaret("Z");

        // Clamp về cuối file: dòng 2 cột 4 → chèn sau 'f'.
        Assert.Equal("abc\ndefZ", editor.Text);
        Assert.Equal(2, editor.CaretLine);
        Assert.Equal(5, editor.CaretColumn);
    }

    [Fact]
    public async Task Reload_SameContent_VanPhatRefreshSignal()
    {
        string path = Path.Combine(Path.GetTempPath(), "dbi-reload-" + Guid.NewGuid().ToString("N") + ".cs");
        await File.WriteAllTextAsync(path, "khong doi");
        try
        {
            var editor = new CodeEditorViewModel(
                new CodeBlock { Name = "Main", FileName = "Blocks/Main.cs" }, path, "khong doi");

            int tickets = editor.PendingRefreshTicket;
            editor.PendingRefreshTicket.ToString(); // chạm property

            await editor.ReloadAsync();

            // Nội dung GIỐNG NHAU → ObservableProperty(Text) không raise, nhưng ticket vẫn phải tăng
            // để tầng WPF biết cần refresh editor và consume pending caret.
            Assert.Equal("khong doi", editor.Text);
            Assert.True(editor.PendingRefreshTicket > tickets, $"Ticket không tăng: {editor.PendingRefreshTicket} <= {tickets}");
            Assert.True(editor.TryTakePendingCaretOffset(out int pending));
            Assert.Equal("khong doi".Length, pending); // caret clamp cuối văn bản
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static CodeEditorViewModel NewEditor(string text) =>
        new(new CodeBlock { Name = "Main", FileName = "Blocks/Main.cs" },
            Path.Combine(Path.GetTempPath(), "Main.cs"), text);

    [Fact]
    public void LoadProject_ListsTagsWithMapStatus()
    {
        var cards = new TaskCardsViewModel();
        var project = new DbiProject { Name = "Machine" };
        project.TagTables.Add(new TagTable());
        project.TagTables[0].Tags.Add(new Tag { Name = "StartButton", Device = "Sim", Address = "Sim_0" });
        project.TagTables[0].Tags.Add(new Tag { Name = "InternalFlag", Direction = TagDirection.Memory });

        cards.LoadProject(project);

        Assert.Equal(2, cards.DeviceTags.Count);
        Assert.True(cards.DeviceTags.Single(t => t.Name == "StartButton").IsMapped);
        Assert.False(cards.DeviceTags.Single(t => t.Name == "InternalFlag").IsMapped);
    }

    [Fact]
    public void InsertDeviceTag_RaisesTagDragRequest()
    {
        var cards = new TaskCardsViewModel();
        DeviceTagItem? requested = null;
        cards.TagDragRequested += (_, item) => requested = item;
        var tag = new DeviceTagItem("StartButton", "Bool", "Sim", "Sim_0", IsMapped: true);

        cards.InsertDeviceTagCommand.Execute(tag);

        Assert.Same(tag, requested);
    }

    [Fact]
    public void ShowInstructions_DoiDocKhongCode_NhomHienLai()
    {
        var cards = new TaskCardsViewModel();

        // Code → non-code: nhóm Instructions biến mất
        cards.ShowInstructions = false;
        Assert.DoesNotContain(cards.Groups, g => g.Title == "Khối lệnh");

        // non-code → code: nhóm Instructions quay lại
        cards.ShowInstructions = true;
        Assert.Contains(cards.Groups, g => g.Title == "Khối lệnh");
    }
}
