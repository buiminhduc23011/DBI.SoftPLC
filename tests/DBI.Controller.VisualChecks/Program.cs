using System.Diagnostics;
using AvalonDock;
using AvalonDock.Layout;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DBI.Controller.Protocol;
using DBI.Controller.Studio;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;
using DBI.Controller.Studio.Core.Services.Runtime;
using DBI.Controller.Studio.Core.ViewModels;
using DBI.Controller.Studio.Services;
using RoslynPad.Roslyn;

namespace DBI.Controller.VisualChecks;

/// <summary>Kiểm tra WPF ngoài màn hình, chỉ chạy dự án mô phỏng trong tiến trình riêng.</summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(Output);
        File.WriteAllText(Path.Combine(Output, "bindings.log"), "");
        using var bindings = new TextWriterTraceListener(Path.Combine(Output, "bindings.log"));
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindings);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string resource in new[] { "Dark", "Shared" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"/DBI.Controller.Studio;component/Themes/{resource}.xaml", UriKind.Relative) });
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception);
            e.Handled = true;
            if (_testRuntime is { HasExited: false }) _testRuntime.Kill();
            app.Shutdown(2);
        };
        app.Startup += (_, _) => _ = CheckAsync(app, args);
        int code = app.Run();
        bindings.Flush();
        if (new FileInfo(Path.Combine(Output, "bindings.log")).Length > 0)
        {
            Console.Error.WriteLine("WPF binding errors · artifacts/screenshots/bindings.log");
            return 3;
        }
        return code;
    }

    private static Process? _testRuntime;
    private static readonly string Output = Path.GetFullPath("artifacts/screenshots");

    private static async Task CheckAsync(Application app, string[] args)
    {
        int exitCode = 1;
        var temp = Directory.CreateTempSubdirectory("DBI.Visual.");
        Process? runtime = null;
        try
        {
            bool onlyToolbox = args is ["--toolbox"];
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
            var exe = Path.GetFullPath(args.Length > 0 ? args[0] :
                $"src/DBI.Controller.Runtime/bin/{configuration}/net10.0/DBI.Controller.Runtime.exe");
            string pipe = "DBI.Check." + Guid.NewGuid().ToString("N");
            string store = Path.Combine(temp.FullName, "store");
            var start = new ProcessStartInfo(exe)
            {
                CreateNoWindow = true, UseShellExecute = false,
                WorkingDirectory = temp.FullName,
                ArgumentList = { "--headless", "--no-autostart", "--pipe", pipe, "--data", store }
            };
            if (!onlyToolbox)
                runtime = _testRuntime = Process.Start(start) ?? throw new InvalidOperationException("Runtime missing.");
            var projects = new ProjectService(new RecentProjectsService(temp.FullName));
            var prompts = new Prompts(temp.FullName);
            var client = new NamedPipeRuntimeClient { AutoReconnect = false };
            var shell = new ShellViewModel(projects, client, prompts, new IoCodeGenerator(), new RoslynCompilerService(),
                new RuntimeProcessLauncher { SearchDirectory = temp.FullName }, new ThemeService(),
                roslynWorkspace: new StudioRoslynWorkspace(new RoslynHost()));
            var window = new MainWindow(shell)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -12000,
                Width = 1360, Height = 840, Opacity = 0
            };
            app.MainWindow = window;
            window.Show();
            if (onlyToolbox)
            {
                await CheckToolboxAsync(shell, window, temp.FullName, prompts);
                await shell.CloseStudioAsync();
                exitCode = 0;
                Console.WriteLine("TOOLBOX ACCEPTANCE PASSED");
                return;
            }
            await CaptureAsync(window, "welcome");
            shell.ToggleThemeCommand.Execute(null);
            await CaptureAsync(window, "welcome-light");
            shell.ToggleThemeCommand.Execute(null);

            var path = DemoProject.CopyToDocuments(Path.GetFullPath("Samples/DemoProject"), temp.FullName);
            var source = new ProjectService(new RecentProjectsService(temp.FullName));
            var copy = source.Open(path, remember: false).Project!;
            Assert(copy.Devices is [{ DriverType: "DBI.Controller.Driver.Simulation" }], "Use only Simulation.");
            copy.Runtime.PipeName = pipe;
            source.Save();
            await shell.OpenRecentCommand.ExecuteAsync(path);
            var dashboard = shell.Editors.Documents.OfType<ControllerDashboardViewModel>().Single();
            await CaptureAsync(window, "offline");
            var menu = Children(window).OfType<System.Windows.Controls.Menu>().Single(m => m.IsVisible);
            var firstMenu = (System.Windows.Controls.MenuItem)menu.Items[0];
            Assert(window.Icon != null && window.Title == shell.WindowTitle &&
                firstMenu.Header?.ToString() == "_Project" && firstMenu.TranslatePoint(new Point(), window).X < 22,
                "Windows keeps DBI icon and title, project menu starts at the left edge");
            var menuHeader = VisualTreeHelper.GetParent(menu);
            Assert(!Children(menuHeader).OfType<System.Windows.Controls.Image>().Any(i => i.IsVisible) &&
                !Children(menuHeader).OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text == "SoftPLC"),
                "No repeated brand in Studio menu");
            await shell.DeployCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(shell.Online?.State == RuntimeState.Stopped && shell.CanStart, "Deploy to STOP");
            Assert(prompts.Reviewed is { ReadOnly: false, Outputs: > 0, Retained: 1 }, "First deployment reviews output and RETAIN");
            using (var review = new DeploymentReviewViewModel(shell, prompts.Reviewed!, prompts))
            {
                var dialog = new DBI.Controller.Studio.Views.DeploymentReviewWindow(review)
                {
                    ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -12000, Opacity = 0
                };
                dialog.Show();
                await CaptureAsync(dialog, "review-expired");
                Assert(!review.IsCurrent && !review.CanApply, "Completed deployment invalidates older preview");
                dialog.Close();
            }
            await shell.StartRuntimeCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(shell.CanWrite && shell.CanStop, "RUN");
            var currentRun = shell.Online!.RunId;
            await shell.CompareDeploymentCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(prompts.Reviewed is { IsSame: true, ReadOnly: true, Changes: 0 } &&
                shell.Online is { State: RuntimeState.Running } && shell.Online.RunId == currentRun, "F7 compares without deployment");
            prompts.Allow = false;
            await shell.DeployCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(prompts.Reviewed is { IsSame: true, ReadOnly: false } && shell.Online?.RunId == currentRun,
                "Cancel deployment during RUN");
            using (var review = new DeploymentReviewViewModel(shell, prompts.Reviewed!, prompts))
            {
                Assert(review.CanStop && review.CanApply && review.Visible.Count == 0, "Review allows STOP while RUN");
                var dialog = new DBI.Controller.Studio.Views.DeploymentReviewWindow(review)
                {
                    ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -12000, Opacity = 0
                };
                review.Group = 1;
                dialog.Show();
                await CaptureAsync(dialog, "review");
                review.Filter = "conveyor";
                Assert(review.Visible.Count == 1 && review.Visible[0].Output, "Compare output filter");
                await review.ExportCommand.ExecuteAsync(null);
                Assert(File.ReadAllLines(prompts.Csv).Length == review.Comparison.Rows.Count + 1, "Export all compared rows");
                dialog.Close();
            }
            prompts.Allow = true;
            dashboard.SelectedTab = 2;
            var startInput = dashboard.SignalsView.Single(row => row.Tag.Name == "StartButton");
            var motor = dashboard.SignalsView.Single(row => row.Tag.Name == "ConveyorRun");
            await UntilAsync(() => startInput.Display == "FALSE", "Initial input");
            await dashboard.SetSignalCommand.ExecuteAsync(startInput);
            await UntilAsync(() => motor.Display == "TRUE", "Simulated conveyor");
            await dashboard.SetSignalCommand.ExecuteAsync(startInput);
            await CaptureAsync(window, "simulation");
            dashboard.SignalFilter = "sensor";
            Assert(dashboard.SignalsView.Any(s => s.Tag.Name == "SensorPart") && !startInput.Ready, "Filter simulation and retire hidden subscriptions");
            dashboard.SignalFilter = "";
            await UntilAsync(() => startInput.Ready, "Simulation resumes on return to page");
            shell.OpenSignalTraceCommand.Execute(null);
            var signals = shell.Editors.Documents.OfType<SignalTraceViewModel>().Single();
            signals.RemoveCommand.Execute("StopButton");
            signals.RemoveCommand.Execute("StartButton");
            foreach (string name in new[] { "ClampDown", "CycleCount" })
            {
                signals.NewTag = name;
                signals.AddCommand.Execute(null);
            }
            signals.Mode = 1;
            signals.TriggerTag = "SensorPart";
            signals.SampleCount = "100";
            signals.PreTrigger = "25";
            await signals.RecordCommand.ExecuteAsync(null);
            Assert(signals.IsRecording && signals.Capture?.Settings.TriggerTag == "SensorPart", "Signal capture arms on SensorPart");
            shell.OpenDiagnosticsCommand.Execute(null);
            var part = dashboard.SignalsView.Single(row => row.Tag.Name == "SensorPart");
            await UntilAsync(() => signals.Capture!.Samples.Count == 25, "Pretrigger buffer full");
            await dashboard.SetSignalCommand.ExecuteAsync(part);
            await UntilAsync(() => part.Display == "TRUE" && motor.Display == "FALSE", "Part stops conveyor");
            await Task.Delay(450);
            await dashboard.SetSignalCommand.ExecuteAsync(part);
            await UntilAsync(() => motor.Display == "TRUE", "Conveyor resumed");
            shell.OpenSignalTraceCommand.Execute(null);
            await UntilAsync(() => signals.Capture?.State == TraceState.Complete, "Signal capture completed");
            var capture = signals.Capture!;
            Assert(capture.Samples.Count == 100 && capture.TriggerCycle == capture.Samples[25].Cycle &&
                capture.Samples[24].Values.SequenceEqual(new double[] { 0, 1, 0, 0 }) &&
                capture.Samples[25].Values.SequenceEqual(new double[] { 1, 0, 1, 1 }), "Signal plot and process image agree");
            await signals.ExportCommand.ExecuteAsync(null);
            var rows = File.ReadAllLines(prompts.Csv);
            Assert(rows.Length == 101 && rows[26].Split(',')[2] == "1", "Export includes the trigger");
            File.Copy(prompts.Csv, Path.Combine(Output, "signals.csv"), true);
            await CaptureAsync(window, "signals");
            shell.ToggleThemeCommand.Execute(null);
            await CaptureAsync(window, "signals-light");
            shell.ToggleThemeCommand.Execute(null);
            shell.OpenDiagnosticsCommand.Execute(null);
            dashboard.SelectedTab = 1;
            await CaptureAsync(window, "io");
            dashboard.SelectedTab = 3;
            await UntilAsync(() => dashboard.Events.Count != 0, "Runtime events");
            await CaptureAsync(window, "events");
            dashboard.SelectedTab = 4;
            await CaptureAsync(window, "settings");
            dashboard.SelectedTab = 0;
            shell.OpenMainBlockCommand.Execute(null);
            await Task.Delay(1300);
            await CaptureAsync(window, "code");
            var conveyor = shell.Project!.Blocks.Single(b => b.Name == "Conveyor");
            var blockNode = shell.ProjectTree.Roots[0].Children.SelectMany(n => n.Children)
                .Single(n => ReferenceEquals(n.Payload, conveyor));
            shell.OpenNode(blockNode);
            var editor = (CodeEditorViewModel)shell.Editors.ActiveDocument!;
            editor.Overlay!.Monitoring = true;
            await UntilAsync(() => editor.Overlay.Markers.Count > 0, "Code overlay markers");
            await CaptureAsync(window, "overlay");
            shell.OpenWatchCommand.Execute(null);
            var watch = shell.Editors.Documents.OfType<WatchTableViewModel>().Single();
            watch.Monitoring = true;
            await UntilAsync(() => watch.Rows.Any(row => row.Name == "ConveyorRun" && row.ValueText == "TRUE"), "Watch motor");
            await CaptureAsync(window, "watch");
            shell.OpenNode(shell.ProjectTree.Roots[0].Children.SelectMany(n => n.Children)
                .Single(n => n.Kind == ProjectNodeKind.ForceTable));
            await CaptureAsync(window, "force");
            shell.OpenNode(shell.ProjectTree.Roots[0].Children.SelectMany(n => n.Children)
                .Single(n => n.Payload is DBI.Controller.Studio.Core.Models.TagTable));
            var tags = (TagTableViewModel)shell.Editors.ActiveDocument!;
            Assert(tags.Rows.Where(t => t.Retain).Select(t => t.Name).SequenceEqual(["CycleCount"]), "Counter configured as RETAIN");
            await CaptureAsync(window, "tags");
            tags.Filter = "Retain";
            Assert(tags.VisibleRows.Count == 1 && tags.VisibleRows[0].Name == "CycleCount", "Filter retained tag");
            await tags.ExportCsvCommand.ExecuteAsync(null);
            Assert(File.ReadAllLines(prompts.Csv).Length == 8, "Export whole tag table even when filtered");
            File.Copy(prompts.Csv, Path.Combine(Output, "tags.csv"), true);
            tags.Filter = "";
            shell.OpenDevicesCommand.Execute(null);
            await CaptureAsync(window, "devices");
            shell.OpenDiagnosticsCommand.Execute(null);
            await UntilAsync(() => dashboard.Samples.Count >= 14, "Scan trace");
            await CaptureAsync(window, "dashboard");
            InspectDocTabs(window);
            dashboard.ToggleTraceCommand.Execute(null);
            var trace = dashboard.Samples;
            await UntilAsync(() => client.LastStatus?.CycleCount > trace[^1].Cycle + 15, "RUN continues with frozen trace");
            Assert(ReferenceEquals(trace, dashboard.Samples), "Trace freeze");
            await dashboard.SaveTraceCommand.ExecuteAsync(null);
            var csv = File.ReadAllLines(prompts.Csv).Skip(1).ToArray();
            Assert(csv.Length == trace.Count && csv.Select(line => long.Parse(line.Split(',')[1]))
                .SequenceEqual(Enumerable.Range(0, csv.Length).Select(i => trace[0].Cycle + i)), "Contiguous CSV cycles");
            dashboard.ToggleTraceCommand.Execute(null);
            await UntilAsync(() => dashboard.Samples[^1].Cycle > trace[^1].Cycle, "Trace resumes");
            shell.ToggleThemeCommand.Execute(null);
            await CaptureAsync(window, "dashboard-light");
            InspectDocTabs(window);
            window.Width = 1024;
            window.Height = 700;
            await CaptureAsync(window, "compact");
            dashboard.SelectedTab = 3;
            await UntilAsync(() => dashboard.Events.Any(e => e.Action == "Run"), "Recent operational events");
            await CaptureAsync(window, "journal");
            await dashboard.ExportDiagnosticsCommand.ExecuteAsync(null);
            Assert(File.Exists(prompts.Diagnostics), "Diagnostic ZIP " + dashboard.Notice);
            using (var archive = System.IO.Compression.ZipFile.OpenRead(prompts.Diagnostics))
            {
                using var reader = archive.GetEntry("status.json")!.Open();
                using var document = System.Text.Json.JsonDocument.Parse(reader);
                var header = document.RootElement;
                Assert(!header.GetProperty("includeMessages").GetBoolean() &&
                    header.GetProperty("cycleSamples").GetInt32() > 14 &&
                    header.GetProperty("status").GetProperty("runId").GetGuid() == client.LastStatus?.RunId,
                    "Private report from current RUN");
            }
            dashboard.SelectedTab = 0;
            await shell.StopRuntimeCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(shell.CanStart, "STOP");
            Assert(shell.Online is { Retain.Count: 1, Retain.SavedAt: not null, Retain.ReviewRequired: false }, "RETAIN checkpoint");
            await UntilAsync(() => watch.Rows.Any(row => row.Name == "CycleCount" && !row.IsStale && row.ValueText == "1"),
                "Watch retains count after STOP");
            await shell.ExportPackageCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(DeploymentBundle.Read(prompts.Export).Revision == client.LastStatus?.Revision, "Export revision");
            await shell.ShutdownRuntimeCommand.ExecuteAsync(null);
            await runtime!.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
            Assert(runtime.ExitCode == 0, "Shutdown");
            window.Width = 1360;
            window.Height = 840;
            shell.ToggleThemeCommand.Execute(null);
            // Kiểm tra luồng nhập ở dự án tạm sau khi Runtime đã thoát.
            shell.Editors.ActiveDocument = tags;
            string tagCsv = TagCsv.Header + "\r\n" +
                "SpeedPercent,Real,Memory,,,FALSE,Tốc độ đặt (%)\r\n" +
                "CycleCount,Int,Memory,,,TRUE,Số sản phẩm\r\n" +
                "BatchTarget,Int,Memory,,,TRUE,Số lượng cho một mẻ\r\n" +
                "Release,Bool,Output,Sim,Output_7,FALSE,Cho phép xuất\r\n" +
                "Finished,Bool,Input,Sim,Input_4,FALSE,Báo hoàn thành\r\n";
            File.WriteAllText(prompts.Csv, tagCsv);
            prompts.Allow = false;
            await tags.ImportCsvCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(tags.Rows.Count == 7 && !tags.IsDirty, "Cancel tag import leaves project unchanged");
            var preview = new DBI.Controller.Studio.Views.TagImportWindow(prompts.Import!)
            {
                ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -12000, Opacity = 0
            };
            preview.Show();
            await CaptureAsync(preview, "tag-import");
            preview.Close();
            prompts.Allow = true;
            await tags.ImportCsvCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(tags.Rows.Count == 10 && tags.IsDirty && tags.Rows.Single(t => t.Name == "BatchTarget").Retain, "Merge CSV");
            await CaptureAsync(window, "tag-imported");
            await shell.CompileCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(!tags.IsDirty && shell.BuiltRevision != null, "Build after tag import");
            string? archivedRevision = shell.BuiltRevision;
            await shell.BackupSourceCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(File.Exists(prompts.Archive), "Saved project source archive");
            shell.OpenMainBlockCommand.Execute(null);
            var main = (CodeEditorViewModel)shell.Editors.ActiveDocument!;
            var original = main.Text;
            main.Text += "\n// edit for confirmation";
            var docking = (DockingManager)window.FindName("Docking");
            LayoutDocument FindDocument(object model) => docking.Layout.Descendents().OfType<LayoutDocument>()
                .Single(doc => ReferenceEquals(doc.Content, model));
            prompts.Allow = false;
            FindDocument(main).Close();
            Assert(shell.Editors.Documents.Contains(main) && main.IsDirty, "Cancel close keeps edits");
            prompts.Allow = true;
            FindDocument(main).Close();
            await UntilAsync(() => !shell.Editors.Documents.Contains(main), "Discard removes document");
            shell.OpenMainBlockCommand.Execute(null);
            Assert(((CodeEditorViewModel)shell.Editors.ActiveDocument!).Text == original, "Discard restores source");
            await shell.CloseProjectCommand.ExecuteAsync(null);
            Assert(shell.Project == null && shell.Editors.Documents.Count == 0, "Project closed");
            await shell.OpenRecentCommand.ExecuteAsync(path);
            await CaptureAsync(window, "reopened");
            var reopened = shell.Editors.Documents.OfType<ControllerDashboardViewModel>().Single();
            Assert(FindDocument(reopened).IsSelected, "Workspace restored");
            Assert(shell.Project!.AllTags().Count() == 10, "CSV persisted");
            await shell.RestoreSourceCommand.ExecuteAsync(null);
            prompts.Check();
            Assert(shell.Project?.ProjectFilePath != path && shell.Project?.AllTags().Count() == 10,
                "Restored source opened independently");
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision == archivedRevision, "Restored Studio project reproduces archive revision");
            prompts.Check();
            shell.OpenMainBlockCommand.Execute(null);
            var bad = (CodeEditorViewModel)shell.Editors.ActiveDocument!;
            string savedSource = bad.Text;
            bad.Text = bad.Text.Replace("_station.Scan(IO);", "MissingControllerMethod(IO);", StringComparison.Ordinal);
            Assert(bad.IsDirty, "Create a temporary compiler error");
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision == null, "Invalid program cannot deploy");
            var problem = shell.Inspector.Information.First(entry => entry.Diagnostic?.Id == "CS0103");
            FindDocument(bad).Close();
            await UntilAsync(() => !shell.Editors.Documents.Contains(bad), "Close invalid source tab");
            window.UpdateLayout();
            var jump = Children(window).OfType<System.Windows.Controls.Button>().Single(button =>
                ReferenceEquals(button.CommandParameter, problem) && button.IsVisible && button.IsEnabled);
            Assert(jump.Command == shell.Inspector.NavigateCommand, "Visible compiler action points to the exact diagnostic");
            var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(jump);
            ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
            await UntilAsync(() => shell.Editors.ActiveDocument is CodeEditorViewModel current && current != bad &&
                !current.FocusAtCaret && current.CaretLine == problem.Diagnostic!.Line &&
                current.CaretColumn == problem.Diagnostic.Column, "Build diagnostic opens and positions Roslyn caret");
            await CaptureAsync(window, "compiler");
            ((CodeEditorViewModel)shell.Editors.ActiveDocument!).Text = savedSource;
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision == archivedRevision, "Fix restores matching revision");
            var editing = (CodeEditorViewModel)shell.Editors.ActiveDocument!;
            int executeLine = Array.FindIndex(editing.Text.Split('\n'), line => line.Contains("_station.Scan(IO);")) + 1;
            editing.GoTo(executeLine, 9);
            window.UpdateLayout();
            var code = Children(window).OfType<RoslynPad.Editor.RoslynCodeEditor>()
                .Single(control => control.DataContext == editing && control.IsVisible);
            void InsertFromToolbox(Func<object, bool> match)
            {
                var button = Children(window).OfType<System.Windows.Controls.Button>().Single(control =>
                    control.IsVisible && control.IsEnabled && control.CommandParameter is { } arg && match(arg));
                var automation = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
                ((System.Windows.Automation.Provider.IInvokeProvider)automation).Invoke();
            }
            InsertFromToolbox(item => item is TaskCardItem { Name: "Ton" });
            await UntilAsync(() => code.SelectedText == "false" && editing.IsDirty &&
                editing.Text.Contains("_ton.Update(false);"), "Insert TON and select IN");
            await CaptureAsync(window, "toolbox");
            InsertFromToolbox(item => item is DeviceTagItem { Name: "SensorPart" });
            await UntilAsync(() => code.Text.Contains("_ton.Update(IO.SensorPart);"), "Insert input into selected TON argument");
            Assert(code.CanUndo, "Instruction can be undone");
            code.Undo();
            Assert(editing.Text.Contains("_ton.Update(false);"), "Undo only tag");
            code.Undo();
            Assert(editing.Text == savedSource && !editing.IsDirty, "Undo instruction and its declaration together");
            code.Redo();
            code.Redo();
            Assert(editing.Text.Contains("_ton.Update(IO.SensorPart);"), "Redo TON and input");
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision != null && shell.BuiltRevision != archivedRevision, "Build after adding a TON from the Toolbox");
            editing.Text = savedSource.Replace("_station.Scan(IO);", "Thread.Sleep(30);", StringComparison.Ordinal);
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision != null && shell.Inspector.Information.Any(e => e.Diagnostic?.Id == "DBI101"),
                "Blocking call warning is navigable");
            editing.Text = savedSource.Replace("override void Execute()", "override async void Execute()", StringComparison.Ordinal)
                .Replace("_station.Scan(IO);", "await Task.Yield();", StringComparison.Ordinal);
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision == null && shell.Inspector.Information.Any(e => e.Diagnostic?.Id == "DBI003"),
                "Asynchronous Execute is rejected");
            await CaptureAsync(window, "analysis");
            editing.Text = savedSource;
            await shell.CompileCommand.ExecuteAsync(null);
            Assert(shell.BuiltRevision == archivedRevision, "Restore Main after code checks");
            prompts.Check();
            await CheckToolboxAsync(shell, window, temp.FullName, prompts);
            await shell.CloseStudioAsync();
            exitCode = 0;
            Console.WriteLine("WPF ACCEPTANCE PASSED");
        }
        catch (Exception ex) { await Console.Error.WriteLineAsync(ex.ToString()); }
        finally
        {
            if (runtime is { HasExited: false }) { runtime.Kill(); await runtime.WaitForExitAsync(); }
            runtime?.Dispose();
            try { temp.Delete(true); } catch (IOException ex) { await Console.Error.WriteLineAsync(ex.Message); }
            app.Shutdown(exitCode);
        }
    }

    private static async Task CheckToolboxAsync(ShellViewModel shell, MainWindow window, string directory, Prompts prompts)
    {
        prompts.NewProject = new(Path.Combine(directory, "Machine"), "Machine");
        await shell.NewProjectCommand.ExecuteAsync(null);
        Assert(shell.Project?.Name == "Machine", "Create Machine in an isolated workspace");
        shell.OpenMainBlockCommand.Execute(null);
        prompts.NewBlock = new("Conveyor", DBI.Controller.Studio.Core.Models.BlockKind.FunctionBlock, "");
        shell.AddBlockCommand.Execute(null);
        await UntilAsync(() => shell.Editors.ActiveDocument is CodeEditorViewModel { Block.Name: "Conveyor" },
            "Open the newly created Conveyor function block");
        var editor = (CodeEditorViewModel)shell.Editors.ActiveDocument!;
        await CaptureAsync(window, "toolbox-before");
        var view = Children(window).OfType<RoslynPad.Editor.RoslynCodeEditor>()
            .Single(control => control.DataContext == editor && control.IsVisible);
        var area = view.TextArea;
        var document = view.Document;
        int comment = Array.FindIndex(view.Text.Split('\n'), line => line.Contains("Write control logic here")) + 1;
        Assert(comment > 0, "Locate logic placeholder in Execute(IOContainer IO)");
        Assert(editor.CaretLine == comment && view.CaretOffset == document.GetLineByNumber(comment).EndOffset,
            "Fresh Conveyor opens inside Execute ready for Toolbox");
        // Di chuyển con trỏ ở chính AvalonEdit. GoTo của VM sẽ che mất lỗi đồng bộ.
        area.Focus();
        area.Caret.Offset = document.GetLineByNumber(comment).EndOffset;
        string newline = view.Text.Contains("\r\n") ? "\r\n" : "\n";
        area.PerformTextInput(newline + "        ");
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var target = document.GetLineByNumber(comment + 1);
        area.Caret.Offset = target.EndOffset;
        var location = document.GetLocation(view.CaretOffset);
        Assert(location.Line == comment + 1 && editor.IsDirty && editor.Text == view.Text, "Type a blank line in Execute");
        Assert((editor.CaretLine, editor.CaretColumn) == (location.Line, location.Column),
            $"AvalonEdit = {location.Line},{location.Column} · bound = {editor.CaretLine},{editor.CaretColumn}");
        await CaptureAsync(window, "toolbox-caret");
        string saved = view.Text;
        var button = Children(window).OfType<System.Windows.Controls.Button>().Single(control =>
            control.IsVisible && control.IsEnabled && control.CommandParameter is TaskCardItem { Name: "Tof" });
        button.Focus();
        var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
        ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        await CaptureAsync(window, "toolbox-tof");
        Assert(view.SelectedText == "false" && editor.Text == view.Text &&
            view.Text.Contains("_tof.Update(false);") && view.Text.Contains("Tof _tof = new(1000);"),
            "TOF inserted at the actual editor caret after switching focus to Toolbox");
        Assert(editor.CaretLine == comment + 2 && editor.CaretColumn == document.GetLocation(view.CaretOffset).Column,
            "Bound caret follows selected argument");
        view.Undo();
        Assert(view.Text == saved && editor.Text == saved, "Undo TOF keeps earlier typed line");
        view.Redo();
        await shell.CompileCommand.ExecuteAsync(null);
        Assert(shell.BuiltRevision != null, "Build Machine with TOF in Conveyor");
        prompts.Check();

        var main = shell.Editors.Documents.OfType<CodeEditorViewModel>().Single(e => e.Block.Name == "Main");
        int argument = editor.Text.IndexOf("_tof.Update(false);", StringComparison.Ordinal) + "_tof.Update(".Length;
        view.Select(argument, 5);
        Assert(view.SelectedText == "false", "Select the TOF input in the real editor");
        var beforeTab = (editor.CaretLine, editor.CaretColumn);
        shell.Editors.ActiveDocument = main;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var mainView = Children(window).OfType<RoslynPad.Editor.RoslynCodeEditor>()
            .Single(c => c.DataContext == main && c.IsVisible);
        mainView.TextArea.Caret.Offset = mainView.Document.GetLineByNumber(6).Offset;
        Assert(main.CaretLine == 6 && (editor.CaretLine, editor.CaretColumn) == beforeTab, "Caret is independent per tab");
        shell.Editors.ActiveDocument = editor;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        view = Children(window).OfType<RoslynPad.Editor.RoslynCodeEditor>()
            .Single(c => c.DataContext == editor && c.IsVisible);
        Assert(view.CaretOffset == argument + 5 && view.SelectedText == "false" &&
            (editor.CaretLine, editor.CaretColumn) == beforeTab, "Switching tabs preserves the selected TOF argument");
        view.TextArea.PerformTextInput("true");
        Assert(editor.Text.Contains("_tof.Update(true);") && !main.IsDirty, "Typing replaces only the selected input in Conveyor");
        var closeBrace = view.Document.GetLineByNumber(comment + 3);
        view.TextArea.Caret.Offset = closeBrace.Offset;
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var filter = Children(window).OfType<System.Windows.Controls.TextBox>()
            .Single(c => c.Name == "ToolboxFilterBox" && c.IsVisible);
        filter.Focus();
        filter.Text = "TON";
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var ton = Children(window).OfType<System.Windows.Controls.Button>().Single(control =>
            control.IsVisible && control.IsEnabled && control.CommandParameter is TaskCardItem { Name: "Ton" });
        var invoke = new System.Windows.Automation.Peers.ButtonAutomationPeer(ton);
        ((System.Windows.Automation.Provider.IInvokeProvider)invoke).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        Assert(view.Text.Contains("_ton.Update(false);") && view.Text.Contains("_tof.Update(true);") &&
            view.SelectedText == "false" && !main.IsDirty, "Toolbox search keeps target document and insertion line");
        await shell.CompileCommand.ExecuteAsync(null);
        Assert(shell.BuiltRevision != null, "Build after editing and switching between two code tabs");
        prompts.Check();
    }

    private static async Task UntilAsync(Func<bool> condition, string operation)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(100);
        Assert(condition(), operation);
    }

    private static void Assert(bool ok, string check)
    {
        if (!ok) throw new InvalidOperationException($"FAILED · {check}");
        Console.WriteLine($"OK · {check}");
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var item in Children(child)) yield return item;
        }
    }

    private static void InspectDocTabs(Window window)
    {
        var headers = Children(window).OfType<System.Windows.Controls.TabItem>()
            .Where(item => item.Header is LayoutDocument && item.IsVisible).ToList();
        Assert(headers.Count >= 3 && headers.All(item =>
            item.Template == item.TryFindResource("DocumentTabChrome") &&
            Children(item).OfType<AvalonDock.Controls.LayoutDocumentTabItem>().Any()),
            "Document headers preserve AvalonDock controls in both themes");
        foreach (var pane in Children(window).OfType<AvalonDock.Controls.LayoutDocumentPaneControl>())
        {
            var frame = (System.Windows.Controls.Border)pane.Template.FindName("ContentPanel", pane);
            Assert(frame.BorderBrush == pane.TryFindResource("BorderColor"), "Docking pane follows theme");
        }
    }

    private static async Task CaptureAsync(Window window, string name)
    {
        await Task.Delay(220);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        var view = (FrameworkElement)window.Content;
        view.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)view.ActualWidth, (int)view.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(view);
        using var stream = File.Create(Path.Combine(Output, name + ".png"));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
        Console.WriteLine($"Rendered {name} · {view.ActualWidth} × {view.ActualHeight}");
    }

    private sealed class Prompts(string directory) : IUserPrompt
    {
        public string Export => Path.Combine(directory, "checked.dbiplc");
        public string Diagnostics => Path.Combine(directory, "report.zip");
        public string? AskDiagnosticsPath(string suggestedName) => Diagnostics;
        public string Csv => Path.Combine(directory, "trace.csv");
        private readonly List<string> _errors = [];
        public void Check() => Assert(_errors.Count == 0, "No error dialogs " + string.Join(" / ", _errors));
        public string? AskProjectToOpen() => null;
        public string Archive => Path.Combine(directory, "Bản nguồn.dbisrc");
        public string? AskSourceArchivePath(string suggestedName) => Archive;
        public string? AskSourceArchiveToOpen() => Archive;
        public string? AskRestoreParent() => directory;
        public string? AskPackagePath(string projectName) => Export;
        public string? AskCsvPath(string suggestedName) => Csv;
        public string? AskTagCsvToOpen() => Csv;
        public TagImportPreview? Import { get; private set; }
        public DeploymentComparison? Reviewed { get; private set; }
        public bool ReviewDeployment(DeploymentReviewViewModel review)
        {
            Reviewed = review.Comparison;
            return !review.Comparison.ReadOnly && Allow;
        }

        public bool ConfirmTagImport(TagImportPreview preview)
        {
            Import = preview;
            return Allow;
        }
        public NewProjectRequest? NewProject { get; set; }
        public NewBlockRequest? NewBlock { get; set; }
        public NewProjectRequest? AskNewProjectLocation() => NewProject;
        public string? AskSaveProjectAs(string suggestedName) => null;
        public NewBlockRequest? AskNewBlock(bool canCreateMain) => NewBlock;
        public string? AskText(string title, string prompt, string initialValue) => null;
        public bool Allow { get; set; } = true;
        public bool Confirm(string message, string title) => Allow;
        public bool ConfirmForceSafety(string tagName, string dataTypeDescription, string valueText) => false;
        public CloseWithForcesChoice? AskCloseWithForces(int forceCount) => CloseWithForcesChoice.Cancel;
        public void ShowError(string message, string title) { Console.Error.WriteLine(message); _errors.Add(message); }
        public void ShowInformation(string message, string title) => Console.WriteLine($"{title} · {message}");
    }
}
