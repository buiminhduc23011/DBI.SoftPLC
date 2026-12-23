using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using AvalonDock.Controls;
using DBI.Controller.Studio.Behaviors;
using DBI.Controller.Studio.Core.ViewModels;
using DBI.Controller.Studio.Services;

namespace DBI.Controller.Studio;

public partial class MainWindow : Window
{
    /// <summary>Ctrl+T — hiện pane Toolbox (nếu đang ẩn) rồi focus ô lọc. View-layer command: không qua VM.</summary>
    public static readonly RoutedCommand FocusToolboxFilter = new(nameof(FocusToolboxFilter), typeof(MainWindow));

    private readonly ShellViewModel _shell;

    static MainWindow()
    {
        foreach (var type in new[] { typeof(LayoutDocumentPaneControl), typeof(LayoutAnchorablePaneControl) })
            EventManager.RegisterClassHandler(type, LoadedEvent, new RoutedEventHandler(DockChrome.ApplyPane));
    }

    public MainWindow(ShellViewModel shell)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));

        InitializeComponent();

        DataContext = _shell;
        _shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.Project) && _shell.Project != null &&
                _shell.Editors.Documents.Count == 0)
                _shell.OpenDiagnosticsCommand.Execute(null);
        };
        ProjectPane.Content = _shell.ProjectTree;
        InspectorPane.Content = _shell.Inspector;
        ToolboxPane.Content = _shell.TaskCards;

        // Đồng bộ hóa đa luồng cho các ObservableCollection được ghi từ thread nền (build / deploy)
        BindingOperations.EnableCollectionSynchronization(_shell.Inspector.Information, _shell.Inspector.LogLock);
        BindingOperations.EnableCollectionSynchronization(_shell.Inspector.Diagnostics, _shell.Inspector.LogLock);

        // DockingManager chỉ tồn tại sau InitializeComponent, nên dịch vụ bố cục phải ráp ở đây.
        // Nó vẫn đi qua interface ILayoutPersistence — ShellViewModel không biết AvalonDock là gì.
        _shell.AttachLayout(new DockLayoutService(Docking, _shell.ResolveContent));
        Docking.Loaded += (_, _) => NormalizeDockChrome();
        // Nút X và menu của AvalonDock cũng phải qua bước xác nhận thay đổi chưa lưu.
        Docking.DocumentClosing += (_, e) =>
        {
            if (e.Document.Content is not DocumentViewModelBase doc) return;
            e.Cancel = !_shell.Editors.ConfirmClose(doc);
        };
        Docking.DocumentClosed += (_, e) =>
        {
            if (e.Document.Content is DocumentViewModelBase doc)
                _shell.Editors.RemoveClosed(doc);
        };
    }

    /// <summary>
    /// Ctrl+T: <c>ToolboxPane.Show()</c> khi hidden/auto-hidden (KHÔNG đụng
    /// <c>Docking.ActiveContent</c> — nó two-way bind Editors.ActiveDocument), tìm ô lọc trong
    /// visual tree từ Docking, defer focus nếu template chưa render xong.
    /// </summary>
    private void OnFocusToolboxFilter(object sender, ExecutedRoutedEventArgs e)
    {
        if (ToolboxPane.IsHidden || ToolboxPane.IsAutoHidden) ToolboxPane.Show();

        FocusToolboxFilterBox();
    }

    private void FocusToolboxFilterBox(bool firstAttempt = true)
    {
        var filterBox = Descendants(Docking).OfType<TextBox>().FirstOrDefault(t => t.Name == "ToolboxFilterBox");
        if (filterBox is null)
        {
            // Template của pane chưa render xong (vừa Show) — thử lại ở priority Loaded.
            if (firstAttempt) _ = RetryFocusAsync();
            return;
        }

        filterBox.Focus();
        filterBox.SelectAll();
    }

    private async Task RetryFocusAsync()
    {
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
        FocusToolboxFilterBox(false);
    }

    private void OnFocusToolboxFilterCanExecute(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = _shell.Project is not null;

    private void NormalizeDockChrome()
    {
        foreach (var element in Descendants(Docking).OfType<FrameworkElement>())
        {
            var typeName = element.GetType().Name;
            if (typeName.Contains("PaneControl", StringComparison.Ordinal) ||
                typeName is "LayoutAnchorableControl" or "LayoutDocumentControl")
            {
                element.Margin = new Thickness(0);
                if (element is Control control) control.Padding = new Thickness(0);
            }
            else if (element is GridSplitter splitter)
            {
                splitter.Margin = new Thickness(0);
            }
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    /// <summary>
    /// Cảnh báo trước khi đóng nếu máy đang chạy — đóng Studio <b>không</b> dừng máy (ADR-001).
    /// Còn force thì hỏi 3 lựa chọn (Task 11.4) — force tiếp tục hiệu lực ở Runtime.
    /// </summary>
    private bool _confirmingClose;
    private bool _readyToClose;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_readyToClose || e.Cancel) return;
        e.Cancel = true;
        if (_confirmingClose) return;
        _confirmingClose = true;
        // Thoát OnClosing trước khi gọi Close lần cuối, kể cả khi mọi Task hoàn thành đồng bộ.
        _ = ConfirmCloseAsync();
    }

    private async Task ConfirmCloseAsync()
    {
        await Task.Yield();
        try
        {
            if (_shell.IsBusy)
            {
                MessageBox.Show(this, "Please wait for the current operation to complete.", "DBI SoftPLC");
                return;
            }
            if (_shell.HasUnsavedChanges)
            {
                var result = MessageBox.Show(this, "Save changes before closing?", "Close Studio",
                    MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
                if (result == MessageBoxResult.Cancel) return;
                if (result == MessageBoxResult.Yes)
                {
                    await _shell.SaveAllCommand.ExecuteAsync(null);
                    if (_shell.HasUnsavedChanges) return;
                }
            }
            if (_shell.ClosingWarning is { } warning && MessageBox.Show(this, warning + "\n\nClose Studio anyway?",
                "Runtime Running", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                != MessageBoxResult.Yes) return;
            if (!await _shell.ConfirmCloseWithForcesAsync()) return;
            IsEnabled = false;
            await _shell.CloseStudioAsync();
            _readyToClose = true;
            Close();
        }
        catch (Exception ex)
        {
            IsEnabled = true;
            MessageBox.Show(this, ex.Message, "Close Studio", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _confirmingClose = false; }
    }
}
