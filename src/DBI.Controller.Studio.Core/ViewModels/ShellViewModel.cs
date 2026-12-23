using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>
/// Vỏ ứng dụng: bố cục, menu, toolbar, vòng đời project.
/// </summary>
/// <remarks>
/// Thay cho <c>MainViewModel</c> cũ (188 dòng trộn theme token, dữ liệu thiết bị, tag mapping,
/// mã nguồn, compiler và monitoring vào một chỗ).
/// </remarks>
public partial class ShellViewModel : ObservableObject
{
    private readonly ProjectService _projects;
    private readonly IUserPrompt _prompt;
    private readonly IThemeSwitcher _theme;
    private readonly IoCodeGenerator _generator;
    private readonly IProjectCompiler _compiler;
    private readonly RuntimeProcessLauncher _launcher;
    private readonly StudioRoslynWorkspace _roslynWorkspace;
    private readonly SynchronizationContext? _uiContext;

    private ILayoutPersistence? _layout;
    private FileSystemWatcher? _blocksWatcher;
    private FileSystemWatcher? _projectWatcher;

    public ShellViewModel(
        ProjectService projects,
        IRuntimeClient runtime,
        IUserPrompt prompt,
        IoCodeGenerator generator,
        IProjectCompiler compiler,
        RuntimeProcessLauncher launcher,
        IThemeSwitcher theme,
        ILayoutPersistence? layout = null,
        StudioRoslynWorkspace? roslynWorkspace = null)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _compiler = compiler ?? throw new ArgumentNullException(nameof(compiler));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        _layout = layout;
        _roslynWorkspace = roslynWorkspace ?? StudioRoslynWorkspace.Current ?? new StudioRoslynWorkspace();
        _uiContext = SynchronizationContext.Current;
        _roslynWorkspace.WorkspaceChanged += OnRoslynWorkspaceChanged;

        Runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        StatusBar = new StatusBarViewModel(runtime);
        Editors = new DocumentHostViewModel(prompt) { CanWrite = () => CanWrite };
        Panes = new ObservableCollection<PaneViewModelBase> { ProjectTree, Inspector, TaskCards };

        Inspector.NavigationRequested += (_, diagnostic) => OpenDiagnostic(diagnostic);
        ProjectTree.NodeActivated += (_, node) => OpenNode(node);
        ProjectTree.PropertyChanged += OnProjectTreeSelectionChanged;
        TaskCards.SnippetRequested += (_, card) => InsertSnippet(card);
        TaskCards.TagDragRequested += (_, tag) => InsertTagReference(tag);
        Editors.PropertyChanged += OnActiveDocumentChanged;
        Editors.ChangesDiscarded += (_, _) =>
        {
            _projects.CheckDirty();
            if (Project != null)
            {
                try { EnsureGeneratedCode(Project); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    Inspector.LogDiagnostic($"Unable to update I/O code · {ex.Message}", IssueSeverity.Warning);
                }
            }
            foreach (var table in Editors.Documents.OfType<TagTableViewModel>()) table.RefreshDevices();
            ProjectTree.Load(Project);
            ConfigureProjectTree();
            TaskCards.LoadProject(Project);
            if (Editors.Find(ControllerDashboardViewModel.Id) is ControllerDashboardViewModel dashboard)
                dashboard.RefreshProject();
            RefreshCommandState();
        };
        Editors.Notice += (_, n) => Inspector.LogInformation(n.Message, n.Severity);
        Runtime.FaultOccurred += (_, fault) =>
            Inspector.LogDiagnostic($"FAULT: {fault.Message}", IssueSeverity.Error);
        Runtime.DeviceStatesChanged += OnDeviceStatesChanged;
        ObserveRuntime();
        Editors.Documents.CollectionChanged += (_, changes) =>
        {
            if (changes.OldItems != null)
                foreach (DocumentViewModelBase doc in changes.OldItems) doc.PropertyChanged -= ObserveDirty;
            if (changes.NewItems != null)
                foreach (DocumentViewModelBase doc in changes.NewItems) doc.PropertyChanged += ObserveDirty;
            RefreshCommandState();
        };
    }

    private void OnDeviceStatesChanged(object? sender, IReadOnlyList<DeviceStateInfo> states) =>
        ProjectTree.UpdateDeviceStatuses(states);

    /// <summary>Số tag đang bị force — banner đỏ ở status bar và badge trên cây project.</summary>
    /// <remarks>Force là trạng thái Runtime; Studio chỉ phản ánh số nó biết qua GetForces.</remarks>
    [ObservableProperty]
    private int _activeForceCount;

    public bool HasActiveForces => ActiveForceCount > 0;

    public string ForceBanner => $"⚠️ {ActiveForceCount} TAG(S) CURRENTLY FORCED";

    partial void OnActiveForceCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasActiveForces));
        OnPropertyChanged(nameof(ForceBanner));
    }

    private void OnForcesChanged(object? sender, EventArgs e)
    {
        if (sender is not ForceTableViewModel forceTable) return;
        ActiveForceCount = forceTable.Rows.Count;

        // Task 11.4 — mọi Watch Table đang mở phải phản ánh ngay dấu 🔒 của force mới/gỡ force.
        foreach (var watch in Editors.Documents.OfType<WatchTableViewModel>())
            _ = watch.RefreshForcesAsync();
    }

    public IRuntimeClient Runtime { get; }
    public ProjectTreeViewModel ProjectTree { get; } = new();
    public InspectorViewModel Inspector { get; } = new();
    public TaskCardsViewModel TaskCards { get; } = new();
    public StatusBarViewModel StatusBar { get; }
    public DocumentHostViewModel Editors { get; }

    public ObservableCollection<PaneViewModelBase> Panes { get; }

    private void InsertSnippet(TaskCardItem card)
    {
        if (Editors.ActiveDocument is not CodeEditorViewModel editor)
        {
            Inspector.LogInformation("Open a program block before inserting an instruction.");
            return;
        }

        Inspector.SelectedTabIndex = 1;
        if (editor.TryInsertInstruction(card, out string message)) Inspector.LogInformation(message);
        else Inspector.LogInformation(message, IssueSeverity.Warning);
    }

    /// <summary>Kéo/double-click tag từ Toolbox vào code editor — chèn <c>IO.TenTag</c> tại con trỏ (Task 12.3).</summary>
    private void InsertTagReference(DeviceTagItem tag)
    {
        if (Editors.ActiveDocument is not CodeEditorViewModel editor)
        {
            Inspector.LogInformation("Open a program block before inserting a tag.");
            return;
        }

        if (editor.InsertTagReference(tag.Name, out var message) == null)
            Inspector.LogInformation(message, IssueSeverity.Warning);
        else Inspector.LogInformation(message);
    }

    /// <summary>Task 12.4 — card Toolbox đổi theo loại document đang active.</summary>
    private void OnActiveDocumentChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DocumentHostViewModel.ActiveDocument)) return;
        TaskCards.ShowInstructions = Editors.ActiveDocument is CodeEditorViewModel;
    }

    /// <summary>Phase-13 — gắn live overlay cho editor (một lần, idempotent).</summary>
    private void AttachOverlay(CodeEditorViewModel editor)
    {
        if (editor.Overlay is not null) return;

        var overlay = new CodeOverlayViewModel(new LiveCodeOverlayService(name =>
            Project?.AllTags().FirstOrDefault(t => IoCodeGenerator.SanitizePropertyName(t.Name) == name)?.Name ?? name), Runtime);
        overlay.SetProgramMatch(SameRevision);
        overlay.UpdateSource(editor.Text);
        editor.Overlay = overlay;
    }

    public DbiProject? Project => _projects.Current;

    public bool IsDarkMode => _theme.IsDark;

    public string ThemeToggleText => _theme.IsDark ? "Light Theme" : "Dark Theme";

    /// <summary>
    /// Tra <c>ContentId</c> → ViewModel khi AvalonDock khôi phục layout.
    /// </summary>
    /// <remarks>
    /// ⚠️ <c>layout.xml</c> chỉ lưu cấu trúc và <c>ContentId</c>, <b>không</b> lưu content. Thiếu
    /// bảng tra này thì panel khôi phục ra rỗng trơn.
    /// </remarks>
    public object? ResolveContent(string? contentId)
    {
        if (string.IsNullOrEmpty(contentId)) return null;

        return Panes.FirstOrDefault(p => p.ContentId == contentId)
            ?? (object?)Editors.Find(contentId);
    }

    // ── Vòng đời project ─────────────────────────────────────────────────────────

    public bool HasUnsavedChanges => Editors.HasUnsavedChanges || Project?.IsDirty == true;
    public IReadOnlyList<string> RecentProjects => _projects.RecentProjects.Items;
    public bool HasRecentProjects => RecentProjects.Count > 0;
    public string WindowTitle => Project == null ? "DBI SoftPLC Studio" : $"{Project.Name}   ·   DBI SoftPLC Studio";
    public string VersionText => $"v{typeof(ShellViewModel).Assembly.GetName().Version?.ToString(3)}";

    private void ObserveDirty(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(DocumentViewModelBase.IsDirty)) return;
        if (sender is DocumentViewModelBase { IsDirty: true } and not WatchTableViewModel) ResetBuildState();
        else RefreshCommandState();
    }

    [RelayCommand]
    private async Task NewProjectAsync()
    {
        var request = _prompt.AskNewProjectLocation();
        if (request == null || !await CanLeaveProjectAsync()) return;
        TryLoad(() => _projects.CreateNew(request.Directory, request.Name), $"Created project {request.Name}.");
    }

    [RelayCommand]
    private Task OpenProjectAsync() => OpenRecentAsync(_prompt.AskProjectToOpen());

    [RelayCommand]
    private async Task OpenRecentAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !await CanLeaveProjectAsync()) return;
        TryLoad(() => _projects.Open(path), $"Opened {Path.GetFileNameWithoutExtension(path)}.");
    }

    [RelayCommand]
    private async Task OpenDemoAsync()
    {
        if (!await CanLeaveProjectAsync()) return;
        TryLoad(() => _projects.Open(DemoProject.CopyToDocuments()), "Opened a copy of the demo project.");
    }

    private void TryLoad(Func<ProjectLoadResult> load, string message)
    {
        try { ApplyLoadResult(load(), message); }
        catch (Exception ex) { ReportError("Open Project", ex); }
    }

    private async Task<bool> CanLeaveProjectAsync()
    {
        if (IsBusy) return false;
        if (HasUnsavedChanges && !_prompt.Confirm(
            "The project has unsaved changes. Discard changes and continue?", "Close Project")) return false;
        if (Runtime.State != RuntimeClientState.Disconnected)
        {
            if (!_prompt.Confirm($"Disconnect from {ConnectedPipe} and close the project?\nIf in RUN, the Runtime will keep running.",
                "Close Project") || !await ConfirmCloseWithForcesAsync()) return false;
            await Runtime.DisconnectAsync();
            ActiveForceCount = 0;
        }
        TrySaveLayout();
        return true;
    }

    private void TrySaveLayout()
    {
        try { SaveLayout(); }
        catch (Exception ex) { Inspector.LogInformation($"Unable to save layout · {ex.Message}"); }
    }

    private void ApplyLoadResult(ProjectLoadResult result, string successMessage)
    {
        if (!result.Success)
        {
            _prompt.ShowError(
                string.Join("\n", result.Issues.Select(i => i.Message)), "Unable to Open Project");
            Inspector.LogInformation(result.Issues);
            return;
        }

        Editors.CloseAll();
        Inspector.ForgetSourceLocations();
        EnsureGeneratedCode(result.Project!);
        ProjectTree.Load(result.Project);
        ConfigureProjectTree();
        TaskCards.LoadProject(result.Project);
        StatusBar.ProjectName = result.Project!.Name;
        StatusBar.AutoStartEnabled = result.Project.Runtime.AutoStart && !result.Project.AllTags().Any(t => t.Retain);
        ResetBuildState();
        _roslynWorkspace.OpenProject(result.Project);

        Inspector.LogInformation(successMessage);
        Inspector.LogInformation(result.Issues);

        RestoreLayout();
        StartWatchingProject();
        ProjectChanged();
    }

    private void ProjectChanged()
    {
        Operation = "Ready";
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(RecentProjects));
        OnPropertyChanged(nameof(HasRecentProjects));
        OnPropertyChanged(nameof(Project));
    }

    [RelayCommand]
    private Task SaveAllAsync() => RunOperationAsync("Save", SaveProjectAsync);

    private async Task SaveProjectAsync()
    {
        if (Project is not { } project) return;
        _projects.RequireUnchangedProject();
        // Xác nhận cấu hình trước khi ghi bất kỳ khối nguồn nào. Giữ bản nháp trên tab đến khi .dbiproj được thay thế.
        var dashboard = Editors.Documents.OfType<ControllerDashboardViewModel>().FirstOrDefault();
        var prepared = dashboard?.IsDirty == true ? dashboard.PrepareSettings() : null;
        await Editors.SaveSourcesAsync();
        if (Project != project || (prepared != null && (!Editors.Documents.Contains(dashboard!) ||
            !dashboard!.StillMatches(prepared))) || (prepared == null && Editors.Documents.OfType<ControllerDashboardViewModel>().Any(d => d.IsDirty)))
            throw new InvalidOperationException("Project or settings changed while saving. Please try again.");

        // Một lần ánh xạ theo đối tượng tag gốc. Đổi chỗ hai tên không được đổi hai lần.
        var renames = Editors.Documents.OfType<TagTableViewModel>().SelectMany(t => t.PendingRenames)
            .GroupBy(t => t.OldName, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().NewName, StringComparer.OrdinalIgnoreCase);
        var prior = project.WatchTables.Select(table => (Table: table, Names: table.TagNames)).ToList();
        var previousSettings = project.Runtime.ToSettings();
        try
        {
            if (prepared != null) project.Runtime.Apply(prepared);
            foreach (var watch in Editors.Documents.OfType<WatchTableViewModel>().Where(w => w.IsDirty))
                await watch.SaveAsync();
            if (renames.Count != 0)
                foreach (var table in project.WatchTables)
                    table.TagNames = table.TagNames.Select(name => renames.GetValueOrDefault(name, name)).ToList();
            EnsureGeneratedCode(project);
            _projects.Save();
        }
        catch
        {
            project.Runtime.Apply(previousSettings);
            foreach (var (table, names) in prior) table.TagNames = names;
            _projects.CheckDirty();
            throw;
        }
        foreach (var doc in Editors.Documents) doc.OnProjectSaved();
        dashboard?.RefreshProject();
        ProjectTree.Load(Project);
        ConfigureProjectTree();
        TaskCards.LoadProject(Project);
        _roslynWorkspace.OpenProject(Project);
        TrySaveLayout();
        if (Online is null) StatusBar.AutoStartEnabled = Project.Runtime.AutoStart && !Project.AllTags().Any(t => t.Retain);
        Report("Saved project and open blocks.");
    }

    [RelayCommand]
    private async Task CloseProjectAsync()
    {
        if (Project is null || !await CanLeaveProjectAsync()) return;
        Editors.CloseAll();
        Inspector.ForgetSourceLocations();
        StopWatchingProject();
        _projects.Close();
        ProjectTree.Load(null);
        TaskCards.LoadProject(null);
        StatusBar.ProjectName = "No project open";
        StatusBar.AutoStartEnabled = false;
        ResetBuildState();
        _roslynWorkspace.OpenProject(null);

        ProjectChanged();
    }

    [RelayCommand]
    private void OpenDiagnostics()
    {
        if (Project is null) return;
        if (Editors.Find(ControllerDashboardViewModel.Id) is not ControllerDashboardViewModel dashboard)
        {
            dashboard = new ControllerDashboardViewModel(this, Project, _prompt);
            Editors.Documents.Add(dashboard);
        }
        Editors.ActiveDocument = dashboard;
    }

    [RelayCommand]
    private void OpenSignalTrace()
    {
        if (Project == null) return;
        if (Editors.Find(SignalTraceViewModel.Id) is not SignalTraceViewModel trace)
        {
            trace = new SignalTraceViewModel(this, Project, _prompt);
            Editors.Documents.Add(trace);
        }
        Editors.ActiveDocument = trace;
    }

    [RelayCommand]
    private void OpenMainBlock()
    {
        if (Project?.Blocks.FirstOrDefault(b => b.Kind == BlockKind.Main) is { } main)
            SelectAndOpenBlock(main.Name);
    }

    [RelayCommand]
    private void OpenDevices()
    {
        if (Project != null) Editors.OpenDeviceConfiguration(Project, _projects, Runtime, _prompt);
    }

    [RelayCommand]
    private void OpenWatch()
    {
        if (Project is null) return;
        if (Project.WatchTables.Count == 0) AddWatchTable(null);
        if (Project.WatchTables.FirstOrDefault() is { } table)
            Editors.OpenWatchTable(Project, table, Runtime, _projects);
    }

    // ── Tài liệu ─────────────────────────────────────────────────────────────────

    public void OpenNode(ProjectNode node)
    {
        if (node.Payload is CodeBlock block && Project is not null)
        {
            var editor = Editors.OpenBlock(block, Project.ProjectDirectory);
            AttachOverlay(editor);
            return;
        }

        if (node.Payload is TagTable table && Project is not null)
        {
            var document = Editors.OpenTagTable(Project, table, _generator);
            document.ValidationIssuesChanged -= OnTagTableValidationIssuesChanged;
            document.ValidationIssuesChanged += OnTagTableValidationIssuesChanged;
            document.GeneratedCodeChanged -= OnGeneratedCodeChanged;
            document.GeneratedCodeChanged += OnGeneratedCodeChanged;
            return;
        }

        if (node.Kind == ProjectNodeKind.GeneratedFile && Project is not null)
        {
            Editors.OpenGeneratedCode(_generator.GetGeneratedFilePath(Project));
            return;
        }

        if (node.Kind == ProjectNodeKind.OnlineDiagnostics)
        {
            OpenDiagnostics();
            return;
        }
        
        if ((node.Kind == ProjectNodeKind.DeviceConfiguration || node.Kind == ProjectNodeKind.Device) && Project is not null)
        {
            var doc = Editors.OpenDeviceConfiguration(Project, _projects, Runtime, _prompt);
            if (node.Payload is DeviceConfig dev)
            {
                var row = doc.Devices.FirstOrDefault(d => string.Equals(d.Name, dev.Name, StringComparison.OrdinalIgnoreCase));
                if (row is not null) doc.SelectedRow = row;
            }
            return;
        }

        if (node.Kind == ProjectNodeKind.WatchTable && Project is not null && node.Payload is WatchTable watch)
        {
            Editors.OpenWatchTable(Project, watch, Runtime, _projects);
            return;
        }

        if (node.Kind == ProjectNodeKind.ForceTable)
        {
            var forceTable = Editors.OpenForceTable(Runtime, Project);
            forceTable.ForcesChanged -= OnForcesChanged;
            forceTable.ForcesChanged += OnForcesChanged;
            return;
        }
    }

    [RelayCommand]
    private void CloseDocument(DocumentViewModelBase? document) => Editors.Close(document);

    private void OpenDiagnostic(CompileDiagnostic diagnostic)
    {
        if (Project is not { } project) return;
        try
        {
            // Chỉ mở tệp đã khai báo trong dự án hiện tại. Không coi chuỗi trong log là đường dẫn để đọc.
            string source = diagnostic.FilePath.Replace('\\', '/');
            foreach (var block in project.Blocks)
            {
                if (!ProjectService.TryResolveBlock(project, block.FileName, out var path) ||
                    !(block.FileName.Replace('\\', '/').Equals(source, StringComparison.OrdinalIgnoreCase) ||
                      path.Replace('\\', '/').Equals(source, StringComparison.OrdinalIgnoreCase))) continue;
                if (Editors.Find(block) == null && (!File.Exists(path) || new FileInfo(path).Length > ProjectService.MaxSourceBytes))
                    break;
                var editor = Editors.OpenBlock(block, project.ProjectDirectory);
                AttachOverlay(editor);
                editor.GoTo(diagnostic.Line, diagnostic.Column);
                Operation = $"{diagnostic.Id} · {block.Name} · Line {editor.CaretLine}, Col {editor.CaretColumn}";
                return;
            }
            Operation = "Source block not found. Please rebuild the project.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Operation = $"Unable to open block · {ex.Message}";
        }
    }

    private int _diagnosticsTicket;

    private void OnRoslynWorkspaceChanged(object? sender, EventArgs e)
    {
        if (_uiContext != null) _ = UpdateDiagnosticsAsync(Interlocked.Increment(ref _diagnosticsTicket));
    }

    private async Task UpdateDiagnosticsAsync(int ticket)
    {
        try
        {
            await Task.Delay(250).ConfigureAwait(false);
            if (ticket != Volatile.Read(ref _diagnosticsTicket)) return;
            var diagnostics = await _roslynWorkspace.GetCurrentDiagnosticsAsync().ConfigureAwait(false);
            PostToUi(() => { if (ticket == _diagnosticsTicket) Inspector.SetCodeDiagnostics(diagnostics); });
        }
        catch (Exception ex)
        {
            PostToUi(() => Inspector.LogDiagnostic($"IntelliSense · {ex.Message}", IssueSeverity.Error));
        }
    }

    // ── Giao diện ────────────────────────────────────────────────────────────────

    [RelayCommand]
    private void ToggleTheme()
    {
        _theme.Apply(!_theme.IsDark);

        OnPropertyChanged(nameof(IsDarkMode));
        OnPropertyChanged(nameof(ThemeToggleText));
    }

    [RelayCommand]
    private void ResetLayout()
    {
        _layout?.ResetToDefault();
        Inspector.LogInformation("Restored default layout.");
    }

    /// <summary>
    /// Ráp dịch vụ bố cục sau khi cửa sổ đã dựng xong.
    /// </summary>
    /// <remarks>
    /// <c>DockingManager</c> chỉ tồn tại sau <c>InitializeComponent()</c> nên không tiêm qua
    /// constructor được. Vẫn đi qua interface — shell không biết AvalonDock là gì.
    /// </remarks>
    public void AttachLayout(ILayoutPersistence layout)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        RestoreLayout();
    }

    /// <summary>Layout riêng từng máy nên nằm trong <c>.dbistudio/</c> — thư mục không commit.</summary>
    public string? LayoutFilePath => Project is null
        ? null
        : Path.Combine(Project.ProjectDirectory, ProjectService.StudioFolder, "layout.xml");

    public void SaveLayout()
    {
        if (LayoutFilePath is null || _layout is null) return;

        var file = new FileInfo(LayoutFilePath);
        if (file.LinkTarget != null || file.Directory?.LinkTarget != null)
            throw new IOException("Layout file path must not be a symbolic link.");
        file.Directory!.Create();
        _layout.Save(LayoutFilePath);
    }

    public void RestoreLayout()
    {
        if (LayoutFilePath is not null) _layout?.Restore(LayoutFilePath);
    }

    /// <summary>
    /// Cảnh báo khi đóng Studio lúc máy đang chạy. <c>null</c> nghĩa là đóng thoải mái.
    /// </summary>
    public string? ClosingWarning =>
        StatusBar.RuntimeState == Protocol.RuntimeState.Running
            ? RuntimeProcessLauncher.ClosingWhileRunningWarning
            : null;

    /// <summary>
    /// Gọi trước khi đóng cửa sổ: còn force thì hỏi 3 lựa chọn (xoá rồi đóng / giữ force và đóng /
    /// huỷ). Trả về <c>false</c> nếu người dùng huỷ đóng.
    /// </summary>
    /// <remarks>Force sống ở Runtime, không chết theo Studio — người dùng phải được nói rõ điều đó.</remarks>
    public async Task<bool> ConfirmCloseWithForcesAsync()
    {
        try
        {
            var runId = Runtime.LastStatus?.RunId;
            var forces = Runtime.State == RuntimeClientState.Connected ? await Runtime.GetForcesAsync() : null;
            if (forces != null) ActiveForceCount = forces.Count;
            if (ActiveForceCount == 0) return true;
            var choice = _prompt.AskCloseWithForces(ActiveForceCount);
            if (choice is null or CloseWithForcesChoice.Cancel) return false;
            if (choice != CloseWithForcesChoice.ClearForcesAndClose) return true;
            if (Runtime.State != RuntimeClientState.Connected)
                throw new InvalidOperationException("Not connected to Runtime to clear Forces.");
            if (runId != Runtime.LastStatus?.RunId || forces == null)
                throw new InvalidOperationException("RUN session changed. Check active Forces.");
            await Runtime.ReleaseAllForcesAsync(forces);
            ActiveForceCount = (await Runtime.GetForcesAsync()).Count;
            if (ActiveForceCount != 0) throw new InvalidOperationException("Runtime still has active Forces.");
            return true;
        }
        catch (Exception ex) { ReportError("Check Forces", ex); return false; }
    }

    public async Task CloseStudioAsync()
    {
        TrySaveLayout();
        StopWatchingProject();
        _roslynWorkspace.WorkspaceChanged -= OnRoslynWorkspaceChanged;
        Interlocked.Increment(ref _diagnosticsTicket);
        Editors.CloseAll();
        StatusBar.Dispose();
        await Runtime.DisposeAsync();
    }

    [RelayCommand]
    private void OpenNodeFromMenu(ProjectNode? node)
    {
        if (node is not null) OpenNode(node);
    }

    [RelayCommand]
    private void AddBlock(ProjectNode? _)
    {
        if (Project is null) return;

        bool canCreateMain = Project.Blocks.All(b => b.Kind != BlockKind.Main);
        var request = _prompt.AskNewBlock(canCreateMain);
        if (request is null) return;

        if (IsBusy) return;
        ProjectLoadResult result;
        try { result = _projects.AddBlock(request); }
        catch (Exception ex) { ReportError("Add Block", ex); return; }
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Create Block", result.Issues);
            return;
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        ResetBuildState();
        SelectAndOpenBlock(request.Name.Trim());
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
        Inspector.LogInformation($"Created block '{request.Name}'.");
    }

    [RelayCommand]
    private void RenameBlock(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not CodeBlock block) return;

        string? newName = _prompt.AskText("Rename Block", "New name", block.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == block.Name) return;

        if (IsBusy) return;
        var code = Editors.Documents.OfType<CodeEditorViewModel>().ToArray();
        if (code.Any(editor => editor.IsDirty))
        {
            _prompt.ShowError("Save all blocks before renaming so references can be updated.", "Rename Block");
            return;
        }
        ProjectLoadResult result;
        try
        {
            foreach (var editor in code) editor.RequireUnchanged();
            result = _projects.RenameBlock(block, newName);
        }
        catch (Exception ex) { ReportError("Rename Block", ex); return; }
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Rename Block", result.Issues);
            return;
        }

        ResetBuildState();
        foreach (var opened in code)
        {
            if (opened.Block == block)
                opened.Retarget(block, Path.Combine(Project.ProjectDirectory, block.FileName));
            if (opened.WasModifiedOnDisk()) opened.LoadSavedText(File.ReadAllText(opened.AbsolutePath));
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        SelectBlock(block);
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
        Inspector.LogInformation($"Renamed block to '{block.Name}'.");
    }

    [RelayCommand]
    private void DeleteBlock(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not CodeBlock block) return;

        if (IsBusy || !_prompt.Confirm($"Move '{block.FileName}' to .dbistudio/Trash and remove from project?", "Delete Block"))
            return;
        var opened = Editors.Find(block);
        if (opened != null && !Editors.ConfirmClose(opened)) return;
        try
        {
            opened?.RequireUnchanged();
            _projects.DeleteBlock(block);
        }
        catch (Exception ex) { ReportError("Delete Block", ex); return; }
        if (opened != null) Editors.RemoveClosed(opened);
        ResetBuildState();
        ProjectTree.Load(Project);
        ConfigureProjectTree();
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
        Inspector.LogInformation($"Deleted block '{block.Name}'.");
    }

    [RelayCommand]
    private void SetMainBlock(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not CodeBlock block || block.Kind == BlockKind.Main) return;

        _projects.SetMainBlock(block);
        ResetBuildState();
        ProjectTree.Load(Project);
        ConfigureProjectTree();
        SelectBlock(block);
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
        Inspector.LogInformation($"Set '{block.Name}' as Main block.");
    }

    [RelayCommand]
    private void AddTagTable(ProjectNode? _)
    {
        if (Project is null) return;

        string? name = _prompt.AskText("Add Tag Table", "Tag table name:", "New Tag Table");
        if (string.IsNullOrWhiteSpace(name)) return;

        var result = _projects.AddTagTable(name);
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Create Tag Table", result.Issues);
            return;
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        SelectAndOpenTagTable(name.Trim());
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
        Inspector.LogInformation($"Created tag table '{name.Trim()}'.");
    }

    [RelayCommand]
    private void RenameTagTable(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not TagTable table) return;

        string? name = _prompt.AskText("Rename Tag Table", "New name:", table.Name);
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, table.Name, StringComparison.Ordinal)) return;

        var tab = Editors.Find(TagTableViewModel.ContentIdFor(table)) as TagTableViewModel;
        var result = _projects.RenameTagTable(table, name);
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Rename Tag Table", result.Issues);
            return;
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        tab?.Retitle();
        SelectAndOpenTagTable(table.Name);
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
    }

    [RelayCommand]
    private void DeleteTagTable(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not TagTable table) return;

        if (!_prompt.Confirm($"Delete tag table '{table.Name}'?", "Delete Tag Table"))
            return;

        if (Editors.Find(TagTableViewModel.ContentIdFor(table)) is { } opened && !Editors.Close(opened)) return;

        var result = _projects.DeleteTagTable(table);
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Delete Tag Table", result.Issues);
            return;
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        EnsureGeneratedCode(Project);
        if (Project is not null) _roslynWorkspace.OpenProject(Project);
        Inspector.LogInformation($"Deleted tag table '{table.Name}'.");
    }

    // ── Watch tables (phase-10) ──────────────────────────────────────────────────

    [RelayCommand]
    private void AddWatchTable(ProjectNode? _)
    {
        if (Project is null) return;

        string? name = _prompt.AskText("Add Watch Table", "Watch table name:", "Watch table_1");
        if (string.IsNullOrWhiteSpace(name)) return;

        var result = _projects.AddWatchTable(name);
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Create Watch Table", result.Issues);
            return;
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        Inspector.LogInformation($"Created watch table '{name.Trim()}'.");
    }

    [RelayCommand]
    private void RenameWatchTable(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not WatchTable table) return;

        string? newName = _prompt.AskText("Rename Watch Table", "New name:", table.Name);
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, table.Name, StringComparison.Ordinal)) return;

        string oldTitle = table.Name;
        if (Editors.Find($"Watch:{oldTitle}")?.IsDirty == true)
        {
            _prompt.ShowError("Save the table before renaming.", "Rename Watch Table");
            return;
        }
        var result = _projects.RenameWatchTable(table, newName);
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Rename Watch Table", result.Issues);
            return;
        }

        if (Editors.Find($"Watch:{oldTitle}") is { } opened && !Editors.Close(opened)) return;

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        Inspector.LogInformation($"Renamed watch table to '{table.Name}'.");
    }

    [RelayCommand]
    private void DeleteWatchTable(ProjectNode? node)
    {
        if (Project is null || node?.Payload is not WatchTable table) return;

        if (!_prompt.Confirm($"Delete watch table '{table.Name}'?", "Delete Watch Table"))
            return;

        if (Editors.Find($"Watch:{table.Name}") is { } opened && !Editors.Close(opened)) return;

        var result = _projects.DeleteWatchTable(table);
        if (!result.Success)
        {
            ReportProjectIssues("Unable to Delete Watch Table", result.Issues);
            return;
        }

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        Inspector.LogInformation($"Deleted watch table '{table.Name}'.");
    }

    private void OnProjectTreeSelectionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProjectTreeViewModel.SelectedNode)) return;

        if (ProjectTree.SelectedNode is { } node && Project is { } selected)
            Inspector.ShowProperties(node.Title, ProjectTreeViewModel.DescribeNode(node, () =>
            {
                if (!ReferenceEquals(selected, Project)) return;
                selected.IsDirty = true;
                RefreshCommandState();
            }));
        else Inspector.ShowProperties("", []);
    }

    private void ConfigureProjectTree() =>
        ProjectTree.ConfigureMenus(
            AddBlockCommand,
            AddTagTableCommand,
            OpenNodeFromMenuCommand,
            RenameBlockCommand,
            DeleteBlockCommand,
            SetMainBlockCommand,
            RenameTagTableCommand,
            DeleteTagTableCommand,
            AddWatchTableCommand,
            RenameWatchTableCommand,
            DeleteWatchTableCommand);

    private void ReportProjectIssues(string title, IReadOnlyList<ValidationIssue> issues)
    {
        string message = string.Join("\n", issues.Select(i => i.Message));
        _prompt.ShowError(message, title);
        Inspector.LogInformation(issues);
    }

    private void SelectAndOpenBlock(string blockName)
    {
        if (ProjectTree.Roots.FirstOrDefault() is not { } root) return;

        var node = root.Children
            .FirstOrDefault(c => c.Key == "ProgramBlocks")?
            .Children.FirstOrDefault(c => c.Title.Equals(blockName, StringComparison.OrdinalIgnoreCase));

        if (node is null) return;

        ProjectTree.SelectedNode = node;
        OpenNode(node);
    }

    private void SelectAndOpenTagTable(string tableName)
    {
        if (ProjectTree.Roots.FirstOrDefault() is not { } root) return;

        var node = root.Children
            .FirstOrDefault(c => c.Key == "Tags")?
            .Children.FirstOrDefault(c => c.Title.Equals(tableName, StringComparison.OrdinalIgnoreCase));

        if (node is null) return;

        ProjectTree.SelectedNode = node;
        OpenNode(node);
    }

    private void SelectBlock(CodeBlock block)
    {
        if (ProjectTree.Roots.FirstOrDefault() is not { } root) return;

        ProjectTree.SelectedNode = root.Children
            .FirstOrDefault(c => c.Key == "ProgramBlocks")?
            .Children.FirstOrDefault(c => ReferenceEquals(c.Payload, block));
    }

    private void StartWatchingProject()
    {
        StopWatchingProject();

        if (Project is null || _uiContext is null) return;

        string blocksPath = Path.Combine(Project.ProjectDirectory, ProjectService.BlocksFolder);
        Directory.CreateDirectory(blocksPath);

        _blocksWatcher = new FileSystemWatcher(blocksPath, "*.cs")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
        };

        var project = Project;
        _projectWatcher = new FileSystemWatcher(project.ProjectDirectory, Path.GetFileName(project.ProjectFilePath))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite
        };
        void FileChanged(object sender, FileSystemEventArgs change) => PostToUi(() =>
        {
            if (Project != project || sender != _blocksWatcher && sender != _projectWatcher) return;
            try
            {
                if (_lastBuild != null && (_projects.HasExternalChanges || !_lastBuild.MatchesDisk(project)))
                {
                    ResetBuildState();
                    Inspector.LogInformation("Project files changed. Review and rebuild.", IssueSeverity.Warning);
                }
                if (sender == _blocksWatcher && File.Exists(change.FullPath) &&
                    Path.GetExtension(change.FullPath).Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                    change.ChangeType is WatcherChangeTypes.Created or WatcherChangeTypes.Renamed)
                    OnExternalBlockCreated(change.FullPath);
            }
            catch (Exception ex)
            {
                ResetBuildState();
                Inspector.LogInformation(ex.Message, IssueSeverity.Warning);
            }
        });
        foreach (var watcher in new[] { _blocksWatcher, _projectWatcher })
        {
            watcher.Created += FileChanged;
            watcher.Changed += FileChanged;
            watcher.Deleted += FileChanged;
            watcher.Renamed += FileChanged;
            watcher.Error += (_, _) => PostToUi(() => { if (Project == project) ResetBuildState(); });
            watcher.EnableRaisingEvents = true;
        }
    }

    private void StopWatchingProject()
    {
        _projectWatcher?.Dispose();
        _projectWatcher = null;
        _blocksWatcher?.Dispose();
        _blocksWatcher = null;
    }

    private void OnExternalBlockCreated(string absolutePath)
    {
        if (Project is null || Project.Blocks.Any(b =>
                Path.GetFullPath(Path.Combine(Project.ProjectDirectory, b.FileName.Replace('/', Path.DirectorySeparatorChar)))
                    .Equals(Path.GetFullPath(absolutePath), StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (_prompt.Confirm(
                $"Detected new block file '{Path.GetFileName(absolutePath)}' in Blocks/. Add to project?",
                "External Block Detected"))
        {
            _projects.AttachExistingBlock(absolutePath);
            ResetBuildState();
            ProjectTree.Load(Project);
            ConfigureProjectTree();
            Inspector.LogInformation($"Added '{Path.GetFileNameWithoutExtension(absolutePath)}' to project.");
            return;
        }

        Inspector.LogInformation(
            $"Detected new block file '{Path.GetFileName(absolutePath)}' but did not add it to project.",
            IssueSeverity.Warning);
    }

    private void PostToUi(Action action) => UiDispatch.Post(_uiContext, action);

    private void EnsureGeneratedCode(DbiProject project)
    {
        var result = _generator.WriteIfChanged(project);
        if (result.Changed)
            OnGeneratedCodeChanged(this, result);
    }

    private void OnTagTableValidationIssuesChanged(object? sender, IReadOnlyList<ValidationIssue> issues)
    {
        Inspector.ClearInformationCommand.Execute(null);
        Inspector.LogInformation(issues);
    }

    private void OnGeneratedCodeChanged(object? sender, CodeGenerationResult result)
    {
        if (Editors.Find(GeneratedCodeViewModel.GeneratedContentId) is GeneratedCodeViewModel generated)
            _ = generated.ReloadAsync();

        ProjectTree.Load(Project);
        ConfigureProjectTree();
        TaskCards.LoadProject(Project);
        if (Editors.Find(ControllerDashboardViewModel.Id) is ControllerDashboardViewModel dashboard)
            dashboard.RefreshProject();

        if (result.Changed)
            Inspector.LogInformation("Regenerated Generated/IO.g.cs.");

        ResetBuildState();
    }
}
