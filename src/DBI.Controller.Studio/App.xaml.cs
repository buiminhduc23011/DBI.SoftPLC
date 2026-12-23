using System.IO;
using System.Windows;
using System.Windows.Threading;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;
using DBI.Controller.Studio.Core.Services.Runtime;
using DBI.Controller.Studio.Core.ViewModels;
using DBI.Controller.Studio.Services;
using RoslynPad.Roslyn;

namespace DBI.Controller.Studio;

/// <summary>Khởi tạo WPF, công cụ biên dịch và client IPC. Runtime có vòng đời riêng.</summary>
public partial class App : Application
{
    private bool _selfTest;
    private bool _closingOnError;

    protected override void OnStartup(StartupEventArgs e)
    {
        _selfTest = e.Args.FirstOrDefault() == "--self-test";
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            Fail(args.Exception);
        };
        base.OnStartup(e);
        ShutdownMode = _selfTest ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnMainWindowClose;
        var workspace = new StudioRoslynWorkspace(new RoslynHost());
        if (_selfTest)
        {
            _ = RunSelfTestAsync(workspace, e.Args.ElementAtOrDefault(1));
            return;
        }

        var shell = CreateShell(workspace, new ProjectService());
        MainWindow = new MainWindow(shell);
        MainWindow.Show();
        string? path = e.Args.FirstOrDefault(arg => arg.EndsWith(".dbiproj", StringComparison.OrdinalIgnoreCase));
        if (path != null) shell.OpenRecentCommand.Execute(path);
    }

    private static ShellViewModel CreateShell(StudioRoslynWorkspace workspace, ProjectService projects) =>
        new(projects, new NamedPipeRuntimeClient(), new UserPrompt(), new IoCodeGenerator(),
            new RoslynCompilerService(), new RuntimeProcessLauncher(), new ThemeService(), roslynWorkspace: workspace);

    // Kiểm tra bản phát hành thực tế ở chế độ ngoại tuyến, dùng bản sao tạm của dự án mẫu.
    private async Task RunSelfTestAsync(StudioRoslynWorkspace workspace, string? expectedRevision)
    {
        try
        {
            var temp = Directory.CreateTempSubdirectory("DBI.SoftPLC.StudioCheck.");
            try
            {
                var projects = new ProjectService(new RecentProjectsService(temp.FullName));
                var shell = CreateShell(workspace, projects);
                MainWindow = new MainWindow(shell)
                {
                    ShowActivated = false, ShowInTaskbar = false, Opacity = 0,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -16000, Top = -12000
                };
                MainWindow.Show();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                string path = DemoProject.CopyToDocuments(documents: temp.FullName);
                await shell.OpenRecentCommand.ExecuteAsync(path);
                if (shell.Project is not { Name: "DemoProject", Devices: [{ DriverType: "DBI.Controller.Driver.Simulation" }] })
                    throw new InvalidDataException("Missing Simulation demo project.");
                shell.OpenMainBlockCommand.Execute(null);
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                await shell.CompileCommand.ExecuteAsync(null);
                if (shell.BuiltRevision == null || expectedRevision != null &&
                    !string.Equals(shell.BuiltRevision, expectedRevision, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Studio build revision {shell.BuiltRevision} differs from expected {expectedRevision}.");
                if (shell.Runtime.State != RuntimeClientState.Disconnected)
                    throw new InvalidOperationException("Studio self-test must run offline.");
                await shell.CloseStudioAsync();
            }
            finally { temp.Delete(recursive: true); }
            Shutdown(0);
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception error)
    {
        if (_closingOnError) return;
        _closingOnError = true;
        string? path = StudioFailureLog.Record(error);
        if (!_selfTest)
        {
            string report = path is null ? "" : $"\n\nError report\n{path}";
            MessageBox.Show($"Studio encountered an error and will close. Runtime may still be running and active Forces remain in effect. " +
                $"Check machine state before reopening Studio.\n\n{error.Message}{report}",
                "DBI.SoftPLC", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        Shutdown(1);
    }
}
