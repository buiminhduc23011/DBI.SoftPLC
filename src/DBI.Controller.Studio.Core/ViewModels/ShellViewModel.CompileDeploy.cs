using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

public partial class ShellViewModel
{
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _operation = "Ready";
    [ObservableProperty] private string? _builtRevision;
    [ObservableProperty] private string? _connectedPipe;
    private ProjectBuild? _lastBuild;
    private int _stopSequence;
    private bool _stopping;

    public bool CanCompile => Project is not null && !IsBusy;
    public bool CanDeploy => CanCompile && Online?.State is not RuntimeState.Faulted && Online?.Transition == null;
    public bool CanConnect => CanCompile && Runtime.State == RuntimeClientState.Disconnected;
    public bool CanDisconnect => !IsBusy && Runtime.State != RuntimeClientState.Disconnected;
    public StatusResponse? Online => Runtime.State == RuntimeClientState.Connected ? Runtime.LastStatus : null;
    public bool SameTarget => Project != null && Online != null &&
        string.Equals(ConnectedPipe, Project.Runtime.PipeName, StringComparison.OrdinalIgnoreCase);
    public bool SameRevision => SameTarget && BuiltRevision != null && BuiltRevision == Online?.Revision &&
        !Editors.HasProgramChanges && Project is { IsDirty: false };
    public bool CanStart => !IsBusy && SameRevision && Online is { State: RuntimeState.Stopped, Maintenance: false, Transition: null };
    // STOP phải luôn sẵn sàng trong cả lúc build hoặc xuất gói.
    public bool CanStop => !_stopping && Online is { } status && status.Transition != "Stopping" &&
        (status.State == RuntimeState.Running || status.Transition is "Starting" or "Deploying");
    public bool CanReset => !IsBusy && SameTarget && Online is { State: RuntimeState.Faulted, Transition: null };
    public bool CanRollback => CanCompile && SameTarget && Online is
        { CanRollback: true, Transition: null, State: RuntimeState.Stopped or RuntimeState.NoProgram };
    public bool CanShutdown => !IsBusy && Online is { Transition: null, State: RuntimeState.Stopped or RuntimeState.NoProgram };
    public bool CanWrite => !IsBusy && SameRevision && Online is { Transition: null, State: RuntimeState.Running };

    public string RevisionSummary => Online switch
    {
        null => BuiltRevision is null ? "Disconnected" : $"Build {Short(BuiltRevision)}",
        _ when !SameTarget => $"Different pipe · {ConnectedPipe}",
        { Revision: null } => "No program loaded",
        _ when SameRevision => $"In Sync · {Short(BuiltRevision)}",
        _ when BuiltRevision is null => "Build to compare with Runtime",
        _ => $"Out of Sync · PLC {Short(Online.Revision)}"
    };

    internal static string Short(string? revision) =>
        string.IsNullOrEmpty(revision) ? "—" : revision[..Math.Min(revision.Length, 12)];

    private void ObserveRuntime()
    {
        Runtime.StatusUpdated += (_, status) =>
        {
            if (Online == null) return;
            if (ActiveForceCount != status.ForceCount)
            {
                ActiveForceCount = status.ForceCount;
                if (Editors.Find("ForceTable") is ForceTableViewModel forces)
                    _ = forces.RefreshCommand.ExecuteAsync(null);
                foreach (var watch in Editors.Documents.OfType<WatchTableViewModel>())
                    _ = watch.RefreshForcesAsync();
            }
            RefreshCommandState();
        };
        Runtime.ConnectionLost += (_, message) => Inspector.LogDiagnostic(message, IssueSeverity.Error);
        Runtime.StateChanged += (_, state) =>
        {
            if (state == RuntimeClientState.Connected && Runtime is NamedPipeRuntimeClient named)
                ConnectedPipe = named.Target.PipeName;
            else if (state != RuntimeClientState.Connected)
            {
                ProjectTree.UpdateDeviceStatuses([]);
                if (state == RuntimeClientState.Disconnected)
                {
                    ConnectedPipe = null;
                    StatusBar.AutoStartEnabled = Project?.Runtime.AutoStart == true && !Project.AllTags().Any(t => t.Retain);
                }
            }
            RefreshCommandState();
        };
    }

    partial void OnIsBusyChanged(bool value) => RefreshCommandState();

    [RelayCommand]
    private Task CompileAsync() => RunOperationAsync("Build", async () => { await BuildCurrentAsync(); });

    [RelayCommand]
    private Task ExportPackageAsync() => RunOperationAsync("Export Package", async () =>
    {
        if (Project is null || _prompt.AskPackagePath(Project.Name) is not { } destination) return;
        if (await BuildCurrentAsync() is not { } bundle) return;
        var progress = new Progress<string>(s => { if (IsBusy) Operation = s; });
        await new ControllerPackageBuilder().ExportAsync(bundle, ControllerPackageBuilder.ResolveRuntimeDirectory(),
            destination, progress);
        Report($"Exported {Path.GetFileName(destination)} · {Short(bundle.Revision)}");
        _prompt.ShowInformation($"Created {destination}\n\nRevision {Short(bundle.Revision)} · Starts in STOP.",
            "Export Succeeded");
    });

    [RelayCommand]
    private Task ConnectAsync() => RunOperationAsync("Connect", async () =>
    {
        if (Project is null) return;
        await ConnectTargetAsync(Project);
        Report($"Connected to {ConnectedPipe} · {Online?.State}");
    });

    private async Task ConnectTargetAsync(DbiProject project)
    {
        var target = new RuntimeConnectionTarget(project.Runtime.PipeName, project.Runtime.Host, project.Runtime.Port);
        if (Runtime.State != RuntimeClientState.Disconnected)
        {
            if (SameTarget) return;
            throw new InvalidOperationException("Disconnect from the current pipe before switching targets.");
        }
        Operation = $"Connecting to {target.PipeName}…";
        if (Runtime is not FakeRuntimeClient)
        {
            var launch = await _launcher.EnsureRunningAsync(target);
            if (!launch.CanConnect) throw new InvalidOperationException(launch.Message ?? "Unable to start Runtime.");
        }
        if (!await Runtime.ConnectAsync(target))
            throw new InvalidOperationException($"Cannot connect to {target.PipeName}. Check version compatibility and other Studio sessions.");
        ConnectedPipe = target.PipeName;
        RefreshCommandState();
    }

    [RelayCommand]
    private Task DisconnectAsync() => RunOperationAsync("Disconnect", async () =>
    {
        if (Online?.State == RuntimeState.Running &&
            !_prompt.Confirm("Runtime will keep running after disconnecting. Continue?", "Disconnect")) return;
        if (!await ConfirmCloseWithForcesAsync()) return;
        await Runtime.DisconnectAsync();
        ActiveForceCount = 0;
        Report("Disconnected Studio.");
    });

    public bool CanCompare => CanCompile && SameTarget && Online is { Transition: null };

    [RelayCommand]
    private Task CompareDeploymentAsync() => RunOperationAsync("Compare", async () =>
    {
        if (!SameTarget || Project == null || await BuildCurrentAsync() is not { } bundle) return;
        var current = Online ?? throw new InvalidOperationException("Lost connection before comparing.");
        var comparison = await CompareCurrentAsync(current, bundle, null);
        using var review = new DeploymentReviewViewModel(this, comparison, _prompt);
        _prompt.ReviewDeployment(review);
        Report(review.IsCurrent ? $"Compare · {comparison.Summary}" : "Comparison ended. Runtime state changed.");
    });

    private async Task<DeploymentComparison> CompareCurrentAsync(StatusResponse current, DeploymentBundle bundle, bool? start)
    {
        if (!SameTarget || current.Transition != null || ConnectedPipe is not { } pipe)
            throw new InvalidOperationException("Not connected to the target pipe or Runtime is transitioning.");
        Operation = $"Comparing with {pipe}…";
        var info = current.Revision == null ? null : await Runtime.GetDeploymentInfoAsync(CommandTarget.From(current));
        int warnings = _lastBuild?.Diagnostics.Count(d => d.Severity == CompileDiagnosticSeverity.Warning) ?? 0;
        var comparison = await Task.Run(() => DeploymentComparison.Create(pipe, current, info, bundle, start, warnings));
        if (!comparison.Matches(Online) || !SameTarget || BuiltRevision != bundle.Revision)
            throw new InvalidOperationException("Runtime session changed. Please compare again.");
        return comparison;
    }

    [RelayCommand] private Task DeployAsync() => DeployCurrentAsync(start: false);
    [RelayCommand] private Task DeployAndRunAsync() => DeployCurrentAsync(start: true);

    private Task DeployCurrentAsync(bool start) => RunOperationAsync("Deploy", async () =>
    {
        var sequence = _stopSequence;
        if (Project is not { } project || await BuildCurrentAsync() is not { } bundle) return;
        await ConnectTargetAsync(project);
        var current = Online ?? throw new InvalidOperationException("Lost connection before deploying.");
        if (current.State == RuntimeState.Faulted || current.Transition != null || (start && current.Maintenance))
            throw new InvalidOperationException("Clear Fault state and maintenance lock before continuing.");
        var program = bundle.Program;
        var settings = program.Settings!;
        var comparison = await CompareCurrentAsync(current, bundle, start);
        using var review = new DeploymentReviewViewModel(this, comparison, _prompt);
        if (!_prompt.ReviewDeployment(review)) return;
        if (sequence != _stopSequence || !review.CanApply || Project != project || Editors.HasUnsavedChanges || project.IsDirty ||
            BuiltRevision != bundle.Revision)
            throw new InvalidOperationException("Project or machine state changed. Review and deploy again.");
        RequireCurrentBuild(project);
        Operation = $"Deploying revision {Short(bundle.Revision)}…";
        var result = await Runtime.DeployProjectAsync(program with { StartAfterDeploy = start }, target: CommandTarget.From(current));
        if (!result.Ok) throw new InvalidOperationException(result.Error ?? "Runtime rejected the deployment.");
        if (Online?.Revision != bundle.Revision)
            throw new InvalidOperationException("Could not verify deployed revision. Inspect Runtime before running.");
        Report($"Deployed {Short(bundle.Revision)} · {Online.State}" +
            (settings.AutoStart && Online.Retain == null ? " · Auto-RUN on power recovery is enabled." : ""));
        OpenDiagnostics();
    });

    [RelayCommand]
    private Task StartRuntimeAsync() => RunOperationAsync("RUN", async () =>
    {
        if (!SameRevision || Online is not { State: RuntimeState.Stopped, Maintenance: false, Transition: null } status) return;
        if (!_prompt.Confirm($"Start {status.ProjectName} · {Short(status.Revision)} on {ConnectedPipe}?\n" +
            (status.Retain is { } info ? (info.Warning ?? info.Description) + "\n" : "") +
            "Verify the machine area and outputs before confirming.", "Switch to RUN")) return;
        if (!SameRevision || status.Revision != Online?.Revision || status.RunId != Online?.RunId ||
            Online is not { State: RuntimeState.Stopped, Maintenance: false, Transition: null }) return;
        RequireCurrentBuild(Project!);
        await Runtime.StartAsync(target: CommandTarget.From(status));
        if (Online?.State != RuntimeState.Running)
            throw new InvalidOperationException(Online?.FaultMessage ?? "Failed to confirm RUN state.");
        Report("Switched to RUN.");
    });

    [RelayCommand]
    private async Task StopRuntimeAsync()
    {
        if (!CanStop) return;
        _stopSequence++;
        _stopping = true;
        RefreshCommandState();
        try
        {
            await Runtime.StopAsync();
            if (Online?.State != RuntimeState.Stopped)
                throw new InvalidOperationException(Online?.FaultMessage ?? "Failed to confirm STOP state.");
            Report("Runtime confirmed STOP.");
        }
        catch (Exception ex) { ReportError("Failed to confirm STOP", ex); }
        finally { _stopping = false; RefreshCommandState(); }
    }

    [RelayCommand]
    private Task ResetRuntimeAsync() => RunOperationAsync("Reset", async () =>
    {
        if (!SameTarget || Online is not { State: RuntimeState.Faulted, Transition: null } status ||
            !_prompt.Confirm($"Confirm the root cause has been resolved?\n{Online.FaultMessage}\nReset will return the PLC to STOP.", "Reset Fault")) return;
        await Runtime.ResetAsync(target: CommandTarget.From(status));
        Report($"Reset · {Online?.State}");
    });

    [RelayCommand]
    private Task RollbackAsync() => RunOperationAsync("Rollback", async () =>
    {
        if (!SameTarget || Online is not { CanRollback: true, Transition: null, State: RuntimeState.Stopped or RuntimeState.NoProgram } status) return;
        if (!_prompt.Confirm($"Roll back to the previous revision on {ConnectedPipe} in STOP?\n" +
            $"Current revision  {Online.ProjectName} · {Short(Online.Revision)}\n" +
            "Rollback reinitializes all tags, including RETAIN.", "Rollback Program")) return;
        await Runtime.RollbackAsync(target: CommandTarget.From(status));
        Report($"Rolled back to {Online?.ProjectName} · {Short(Online?.Revision)} · STOP");
    });

    [RelayCommand]
    private Task ShutdownRuntimeAsync() => RunOperationAsync("Exit Runtime", async () =>
    {
        if (Online is not { State: RuntimeState.Stopped or RuntimeState.NoProgram, Transition: null } status ||
            !_prompt.Confirm($"Exit the Runtime process on {ConnectedPipe}?", "Exit Runtime")) return;
        await Runtime.ShutdownAsync(target: CommandTarget.From(status));
        Report("Requested Runtime shutdown.");
    });

    private async Task<DeploymentBundle?> BuildCurrentAsync()
    {
        if (Project is not { } project) return null;
        ResetBuildState();
        Inspector.ClearInformationCommand.Execute(null);
        Inspector.SelectedTabIndex = 1;
        Operation = $"Building {project.Name}…";
        await SaveProjectAsync();
        var result = await new ProjectBuildService(_compiler, _generator).BuildAsync(project);
        Inspector.LogInformation(result.Issues);
        if (result.Bundle is not { } bundle)
        {
            Operation = "Build failed · See Information";
            if (result.Diagnostics.Count == 0 && result.Issues.Count == 0) Inspector.LogInformation(Operation, IssueSeverity.Error);
            foreach (var diagnostic in result.Diagnostics.OrderBy(d => d.Severity == CompileDiagnosticSeverity.Error))
                Inspector.LogBuildDiagnostic(diagnostic);
            Inspector.IsVisible = true;
            return null;
        }
        foreach (var diagnostic in result.Diagnostics) Inspector.LogBuildDiagnostic(diagnostic);
        if (Project != project || project.IsDirty || Editors.HasUnsavedChanges)
            throw new InvalidOperationException("Changes occurred during build. Save and build again.");
        _projects.RequireUnchangedProject();
        _lastBuild = result;
        BuiltRevision = bundle.Revision;
        int warnings = result.Diagnostics.Count(d => d.Severity == CompileDiagnosticSeverity.Warning);
        if (warnings > 0) Inspector.IsVisible = true;
        Report($"Build {Short(bundle.Revision)} · {project.Blocks.Count} block(s) · {bundle.Program.TagRoutes.Count} tag(s)" +
            (warnings == 0 ? "" : $" · {warnings} warning(s)"));
        return bundle;
    }

    private async Task RunOperationAsync(string title, Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        Operation = title;
        try { await action(); }
        catch (Exception ex) { ReportError(title, ex); }
        finally
        {
            if (Operation == title || Operation.EndsWith('…')) Operation = "Ready";
            IsBusy = false;
        }
    }

    private void ReportError(string title, Exception ex)
    {
        Operation = $"{title} · {ex.Message}";
        Inspector.LogDiagnostic(Operation, IssueSeverity.Error);
        Inspector.SelectedTabIndex = 2;
        _prompt.ShowError(ex.Message, title);
    }

    private void Report(string message)
    {
        Operation = message;
        Inspector.LogInformation(message);
    }

    private void RequireCurrentBuild(DbiProject project)
    {
        if (_lastBuild?.MatchesDisk(project) == true && !_projects.HasExternalChanges) return;
        ResetBuildState();
        throw new IOException("Source files or .dbiproj changed. Review and build again.");
    }

    private void ResetBuildState()
    {
        _lastBuild = null;
        BuiltRevision = null;
        RefreshCommandState();
    }

    private (Guid? Run, RuntimeState? State, string? Transition) _image;

    private void RefreshCommandState()
    {
        var current = Online;
        var image = (current?.RunId, current?.State, current?.Transition);
        bool reset = image != _image;
        _image = image;
        bool matches = SameRevision && current is { Transition: null, State: RuntimeState.Stopped or RuntimeState.Running };
        foreach (var doc in Editors.Documents)
        {
            if (doc is WatchTableViewModel watch) watch.SetProgramMatch(matches, reset);
            if (doc is CodeEditorViewModel code) code.Overlay?.SetProgramMatch(matches, reset);
        }
        foreach (var name in new[] { nameof(CanCompile), nameof(CanCompare), nameof(CanDeploy), nameof(CanStart), nameof(CanStop),
            nameof(CanReset), nameof(CanRollback), nameof(CanShutdown), nameof(CanConnect), nameof(CanDisconnect),
            nameof(Online), nameof(SameTarget), nameof(SameRevision), nameof(CanWrite), nameof(RevisionSummary) })
            OnPropertyChanged(name);
    }
}
