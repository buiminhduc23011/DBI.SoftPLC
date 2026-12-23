using System.IO;
using System.Windows;
using DBI.Controller.Protocol;

namespace DBI.Controller.Panel;

public partial class App : Application
{
    private Mutex? _singlePanel;
    private bool _check;
    private bool _closing;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _check = e.Args.FirstOrDefault() == "--self-test";
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            Fail(args.Exception);
        };
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "boot.dbiplc");
            var bundle = DeploymentBundle.Read(path);
            string pipe = bundle.Program.Settings!.PipeName;
            if (_check)
            {
                if (e.Args.Length != 2 || !e.Args[1].StartsWith("DBI.Check.", StringComparison.Ordinal) ||
                    !ProtocolConstants.IsValidPipeName(e.Args[1]))
                    throw new ArgumentException("Self-test requires a dedicated test pipe.");
                pipe = e.Args[1];
            }
            else if (e.Args.Any(arg => arg is not ("--no-autostart" or "--kiosk")))
                throw new ArgumentException("Only --no-autostart and --kiosk are supported. Use DBI.Controller.Runtime.exe for console commands.");

            _singlePanel = new Mutex(false, @"Global\DBI.SoftPLC.UI." + PanelProtocol.Pipe(pipe, bundle.Revision), out bool created);
            if (!created) throw new InvalidOperationException("Operator Panel is already open for this package and pipe.");

            var window = new OperatorWindow(new PanelSession(bundle, pipe), checkOnly: _check,
                noAutoStart: e.Args.Contains("--no-autostart"));
            MainWindow = window;
            if (_check)
            {
                window.Opacity = 0;
                window.ShowInTaskbar = false;
                window.ShowActivated = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = -16000;
                window.Top = -12000;
            }
            if (e.Args.Contains("--kiosk")) window.SetKiosk(true);
            window.Show();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception error)
    {
        if (_closing) return;
        _closing = true;
        if (_check) Console.Error.WriteLine(error);
        else MessageBox.Show(error.Message +
            "\n\nCheck machine state. Runtime may still be running.",
            "DBI.SoftPLC", MessageBoxButton.OK, MessageBoxImage.Error);
        Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singlePanel?.Dispose();
        base.OnExit(e);
    }
}
