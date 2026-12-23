using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Drivers;
using DBI.Controller.Runtime.Engine;
using DBI.Controller.Runtime.Safety;

namespace DBI.Controller.Runtime.Host;

/// <summary>Một hàng lệnh thay đổi trạng thái. Luồng quét và watchdog không chờ hàng này.</summary>
public sealed partial class RuntimeHost : IDisposable
{
    private readonly SemaphoreSlim _control = new(1, 1);
    private readonly object _startGate = new();
    private readonly object _statusGate = new();
    private volatile string? _transition;
    private long _statusSequence;
    private long _stopSequence;
    private CancellationTokenSource? _starting;
    private bool _abandonedProgram;
    private OutputOwnership? _ownership;

    public bool IsTransitioning => _transition != null;
    private readonly IProgramSwapper _swapper;
    private readonly DriverFactory _factory;
    private readonly ControllerSettings _defaults;
    private volatile MemorySnapshot _memory = new();
    private volatile ScanEngine _engine;
    private volatile DeploymentManifest? _manifest;
    private volatile string? _assemblyHash;
    private volatile RetainInfo? _retain;
    private volatile RuntimeState _state = RuntimeState.NoProgram;
    private volatile string? _storageError;
    private IControllerProgramContract? _program;
    private Task _lifecycle = Task.CompletedTask;
    private bool _started;
    private bool _disposed;
    private volatile bool _shuttingDown;

    public RuntimeHost(DeploymentStore? store = null, IProgramSwapper? swapper = null,
        DriverFactory? driverFactory = null, int scanIntervalMs = 20)
    {
        Store = store ?? new DeploymentStore();
        Journal = new RuntimeJournal(Store.RootDirectory);
        _swapper = swapper ?? new ColdRestartSwapper();
        _factory = driverFactory ?? new DriverFactory();
        _defaults = new ControllerSettings(ScanIntervalMs: scanIntervalMs, IoTimeoutMs: Math.Max(1000, scanIntervalMs));
        _engine = CreateEngine(_defaults);
        Safety.FaultDetected += OnFaultDetected;
        Safety.FaultOccurred += OnFaultOccurred;
    }

    public DeploymentStore Store { get; }
    public RuntimeJournal Journal { get; }
    public SafetyCatchManager Safety { get; } = new();
    public DriverManager Drivers { get; } = new();
    public RuntimeState State => _state;
    public ScanMetrics Metrics => _engine.Metrics;
    public event EventHandler<FaultEvent>? FaultOccurred;

    private ScanEngine CreateEngine(ControllerSettings settings) => new(_memory, Drivers, Safety)
    {
        ScanIntervalMs = settings.ScanIntervalMs,
        WatchdogMs = settings.WatchdogMs,
        WatchdogSensitivity = settings.WatchdogSensitivity
    };

    public StatusResponse GetStatus()
    {
        lock (_statusGate) return SnapshotStatus();
    }

    private StatusResponse SnapshotStatus()
    {
        // GetStatus chạy đồng thời với lệnh điều khiển. Không trả về RunId của lượt cũ
        // kèm trạng thái RUN, phiên bản hay số chu kỳ của lượt kế tiếp.
        while (true)
        {
            var transition = _transition;
            var engine = _engine;
            var run = engine.RunId;
            var state = State;
            var manifest = _manifest;
            var metrics = engine.Metrics;
            var fault = Safety.LastFault;
            var forceCount = _memory.ForceCount;
            var backup = Store.HasBackup;
            var maintenance = Store.HasNoRunFile;
            var storageError = _storageError ?? Journal.LastError;
            var retain = _retain;
            if (state != State || run != engine.RunId || !ReferenceEquals(engine, _engine) ||
                !ReferenceEquals(manifest, _manifest) || transition != _transition) continue;
            return new(state, metrics.CycleCount, metrics.LastScanMs, metrics.MaxScanMs, metrics.JitterMs,
                fault?.Message, manifest?.Settings ?? _defaults,
                manifest?.ProjectName, manifest?.Revision, manifest?.DeployedAt,
                metrics.MaxJitterMs, metrics.AverageJitterMs, metrics.OverrunCount, metrics.MissedCycles,
                forceCount, backup, maintenance, storageError, transition, ++_statusSequence, run, retain);
        }
    }

    internal DeploymentInfo GetDeploymentInfo(CommandTarget target)
    {
        VerifyTarget(target);
        var manifest = _manifest;
        var hash = _assemblyHash;
        if (manifest == null || hash == null || manifest.Revision != target.Revision)
            throw new InvalidOperationException("No program is loaded in Runtime.");
        var snapshot = DeploymentInfo.Create(target, hash, manifest.Devices, manifest.TagRoutes);
        VerifyTarget(target);
        return snapshot;
    }

    // Chỉ sao chép các bản ghi có sẵn, không truy cập PLC hay giữ khóa điều khiển khi tạo báo cáo.
    internal RuntimeDiagnostics GetDiagnostics(CommandTarget target, string pipe)
    {
        VerifyTarget(target);
        var engine = _engine;
        var cycles = engine.GetCycles(new(target.RunId));
        var devices = GetDeviceStates().Devices;
        var events = Journal.Read().Events;
        var status = GetStatus();
        VerifyTarget(target);
        if (!target.Matches(status) || cycles.RunId != target.RunId || !ReferenceEquals(engine, _engine))
            throw new InvalidOperationException("Runtime session has changed. Fetch the diagnostics report again.");
        return new(DateTimeOffset.UtcNow, pipe, typeof(RuntimeHost).Assembly.GetName().Version!.ToString(),
            Environment.OSVersion.VersionString, System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            Environment.ProcessorCount, status, cycles, devices, events);
    }

    public CycleBatch GetCycles(CycleRequest request) => _engine.GetCycles(request);

    public Task<DeployResponse> DeployAsync(DeployRequest request, CancellationToken ct = default, CommandTarget? target = null)
    {
        var sequence = Interlocked.Read(ref _stopSequence);
        return ExecuteAsync(() =>
        {
            VerifyTarget(target);
            return InstallAsync(request, null, sequence, ct);
        }, ct);
    }

    public Task<DeployResponse> RollbackAsync(CancellationToken ct = default, CommandTarget? target = null) =>
        ExecuteAsync(async () =>
        {
            VerifyTarget(target);
            if (State is RuntimeState.Running or RuntimeState.Faulted)
                return Failure("Stop Runtime and clear Fault before rolling back.", ErrorCodes.DeployFailed);
            try
            {
                var backup = DeploymentBundle.Read(Store.BackupPath);
                var result = await InstallAsync(backup.Program, null, Interlocked.Read(ref _stopSequence), ct).ConfigureAwait(false);
                if (result.Ok) Journal.Record("Rollback", $"Rolled back to {backup.Revision[..12]} in STOP state.", "Warning");
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Failure($"Rollback failed · {ex.Message}", ErrorCodes.DeployFailed);
            }
        }, ct);

    public Task<bool> TryRestoreLastDeploymentAsync(CancellationToken ct = default, bool allowAutoStart = true,
        string? bootRevision = null) =>
        ExecuteAsync(async () =>
        {
            if (State != RuntimeState.NoProgram) throw new InvalidOperationException("Runtime already has a program loaded.");
            var sequence = Interlocked.Read(ref _stopSequence);
            var stored = Store.Load();
            if (stored is null)
            {
                if (Store.HasDeployment)
                {
                    _storageError = "Stored deployment data is corrupted. Auto-start blocked; check the backup.";
                    Journal.Record("Restore", _storageError, "Error");
                }
                return false;
            }
            bool matches = bootRevision == null || stored.Manifest.Revision == bootRevision;
            if (!matches)
                Journal.Record("Restore", "Stored deployment differs from boot package. Staying in STOP for review in Studio.", "Warning");
            bool run = allowAutoStart && matches && Store.DecideStartupState(stored) == RuntimeState.Running;
            var result = await InstallAsync(stored.ToRequest() with { StartAfterDeploy = run }, stored.Manifest, sequence, ct)
                .ConfigureAwait(false);
            if (!result.Ok && State == RuntimeState.NoProgram)
                _storageError = "Restore failed · " + result.Error;
            return result.Ok && State == RuntimeState.Running;
        }, ct);

    private async Task<DeployResponse> InstallAsync(DeployRequest request, DeploymentManifest? restoring, long sequence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_shuttingDown) return Failure("Runtime is shutting down.", ErrorCodes.DeployFailed);
        if (request.Mode != SwapMode.ColdRestart)
            return Failure("Only Cold Restart is supported.", ErrorCodes.HotReloadUnsupported);
        if (request.AssemblyBytes is not { Length: > 0 } || request.AssemblyBytes.Length > 32 * 1024 * 1024)
            return Failure("Assembly DLL is empty or exceeds the 32 MiB limit.", ErrorCodes.AssemblyLoadFailed);
        if (request.Devices is null || request.TagRoutes is null || request.ProjectName is null || request.ProjectName.Length > 200)
            return Failure("Missing project metadata.", ErrorCodes.InvalidConfiguration);

        var settings = request.Settings ?? _defaults;
        if (settings.Validate() is { } invalid) return Failure(invalid, ErrorCodes.InvalidConfiguration);
        if (DeviceRules.Validate(request.Devices, request.TagRoutes).FirstOrDefault() is { } issue)
            return Failure(issue, ErrorCodes.InvalidConfiguration);

        // Kiểm tra cấu hình và tạo adapter trước khi tác động tới chương trình hiện hành.
        IDriver[] built;
        try { built = request.Devices.Select(_factory.Create).ToArray(); }
        catch (UnknownDriverException ex) { return Failure(ex.Message, ErrorCodes.UnknownDriver); }
        catch (Exception ex) { return Failure(ex.Message, ErrorCodes.InvalidConfiguration); }
        if (State == RuntimeState.Faulted || Safety.IsFaulted)
            return Failure("Clear the fault and Reset before deploying.", ErrorCodes.DeployFailed);
        ct.ThrowIfCancellationRequested();
        try
        {
            _transition = "Deploying";
            // Từ lúc bắt đầu Stop, không phụ thuộc thời gian sống của client.
            await StopCoreAsync().ConfigureAwait(false);
            if (State == RuntimeState.Faulted || !IsQuiescent)
                return Failure("Could not confirm stopped state.", ErrorCodes.DeployFailed);
            _transition = "Deploying";
            var memory = new MemorySnapshot();
            InitializeImage(memory, request.TagRoutes);
            var load = Task.Run(() => _swapper.SwapAsync(request.AssemblyBytes, request.Mode, memory));
            _lifecycle = load;
            SwapResult swap;
            try { swap = await load.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) when (!load.IsCompletedSuccessfully)
            {
                _abandonedProgram = true;
                _program = null;
                _manifest = null;
                _assemblyHash = null;
                _retain = null;
                _engine.SetProgram(null);
                var error = new TimeoutException("Loading DLL or Initialize timed out after 5 seconds. Wait for it to exit, then Reset and redeploy.");
                await Safety.HandleUnhandledExceptionAsync(error, _memory, Drivers).ConfigureAwait(false);
                return Failure(error.Message, ErrorCodes.AssemblyLoadFailed);
            }
            if (!swap.Ok || swap.Program is null)
                return Failure(swap.Error ?? "Failed to load DLL.", swap.ErrorCode ?? ErrorCodes.AssemblyLoadFailed);

            await Drivers.DisconnectAllAsync().ConfigureAwait(false);
            Drivers.ClearDrivers();
            Drivers.RoutingTable.Load(request.TagRoutes);
            Drivers.IoTimeoutMs = settings.IoTimeoutMs;
            foreach (var driver in built) Drivers.RegisterDriver(driver);

            _memory = memory;
            _program = swap.Program;
            _engine = CreateEngine(settings);
            _engine.SetProgram(_program);
            _state = RuntimeState.Stopped;
            _manifest = null;
            _assemblyHash = null;
            _retain = null;
            try
            {
                PublishManifest(restoring is null
                    ? Store.Save(request with { Settings = settings })
                    : Store.UpdateLastCleanState(RuntimeState.Stopped, expected: restoring));
                _assemblyHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(request.AssemblyBytes));
                _manifest!.Retained?.Apply(_memory);
                if (_retain is { } info)
                    Journal.Record("Retain", info.Warning ?? info.Description, info.ReviewRequired ? "Warning" : "Info");
                _storageError = null;
            }
            catch (Exception ex)
            {
                _storageError = ex.Message;
                _state = RuntimeState.NoProgram;
                UnloadProgram();
                throw;
            }
            Journal.Record(restoring is null ? "Deploy" : "Restore",
                $"{request.ProjectName} · {_manifest.Revision[..12]} · {request.TagRoutes.Count} tag · {settings.ScanIntervalMs} ms");

            if (request.StartAfterDeploy && !Store.HasNoRunFile)
                await StartCoreAsync(sequence).ConfigureAwait(false);
            else if (Store.HasNoRunFile)
                Journal.Record("Maintenance", ".norun file detected; staying in STOP state.", "Warning");

            return new DeployResponse(true, null);
        }
        catch (Exception ex) { return Failure(ex.Message, ErrorCodes.DeployFailed); }
    }

    private DeployResponse Failure(string error, string code)
    {
        Journal.Record("Deploy", $"{code} · {error}", "Error");
        return new DeployResponse(false, error, code);
    }

    public void Start() => StartAsync().GetAwaiter().GetResult();
    public void Stop() => StopAsync().GetAwaiter().GetResult();
    public void Reset() => ResetAsync().GetAwaiter().GetResult();
    public Task StartAsync() => StartAsync(null);

    internal Task StartAsync(CommandTarget? target)
    {
        var sequence = Interlocked.Read(ref _stopSequence);
        return ExecuteAsync(() =>
        {
            VerifyTarget(target);
            return StartCoreAsync(sequence);
        });
    }

    public Task StopAsync()
    {
        // STOP có hiệu lực cả khi lệnh nạp đang chờ constructor hoặc PLC đang kết nối.
        lock (_startGate)
        {
            Interlocked.Increment(ref _stopSequence);
            if (_starting != null) _ = _starting.CancelAsync();
        }
        return ExecuteAsync(StopCoreAsync);
    }
    public Task ResetAsync() => ResetAsync(null);

    internal Task ResetAsync(CommandTarget? target) => ExecuteAsync(() =>
    {
        VerifyTarget(target);
        return ResetCoreAsync();
    });
    private bool IsQuiescent => !_engine.IsAlive && Drivers.IoStopped && _lifecycle.IsCompleted;

    private async Task StartCoreAsync(long sequence)
    {
        if (_shuttingDown) throw new InvalidOperationException("Runtime is shutting down.");
        if (State == RuntimeState.Running) return;
        if (_program is null || _manifest is null) throw new InvalidOperationException("No program is loaded.");
        if (Safety.IsFaulted || State != RuntimeState.Stopped || !IsQuiescent)
            throw new InvalidOperationException("Cannot start RUN. Check faults, I/O state, and Reset.");
        if (Store.RunBlocked) throw new InvalidOperationException("Startup is locked by the .norun file.");

        using var pending = new CancellationTokenSource();
        lock (_startGate)
        {
            if (sequence != _stopSequence) throw new InvalidOperationException("RUN command was canceled by STOP.");
            _starting = pending;
            _transition = "Starting";
        }
        var token = pending.Token;
        bool verified = false;
        try
        {
            Store.VerifyBeforeRun(_manifest);
            verified = true;
            _storageError = null;
            _ownership = OutputOwnership.Acquire(_manifest.Devices, _manifest.TagRoutes);
            token.ThrowIfCancellationRequested();
            await Drivers.ConnectAllAsync(token).ConfigureAwait(false);
            await Drivers.ReadInputsAsync(_memory, token).ConfigureAwait(false);
            _memory.SwapInputBuffers();
            token.ThrowIfCancellationRequested();
            await InvokeLifecycleAsync(_program.OnStart, "OnStart").ConfigureAwait(false);
            _started = true;
            lock (_startGate)
            {
                token.ThrowIfCancellationRequested();
                if (Store.RunBlocked) throw new InvalidOperationException("Startup is locked by the .norun file.");
                // Ghi trạng thái trước khi scan bắt đầu để lỗi chu kỳ đầu không bị ghi đè.
                Persist(RuntimeState.Running);
                _state = RuntimeState.Running;
                _engine.Start();
            }
            Journal.Record("Run", _manifest.ProjectName);
        }
        catch (Exception ex) when (!verified)
        {
            // Chưa truy cập I/O. Giữ ở STOP để người vận hành có thể kiểm tra và nạp lại.
            _storageError = $"Cannot start RUN · {ex.Message}";
            Journal.Record("Storage", _storageError, "Error");
            throw;
        }
        catch (OutputBusyException ex) when (_ownership == null)
        {
            // Chưa mở kết nối. Người vận hành có thể thử RUN lại sau khi xử lý xung đột.
            Journal.Record("OutputBusy", ex.Message, "Warning");
            throw;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await StopCoreAsync(forceCleanup: true).ConfigureAwait(false);
            throw new InvalidOperationException("RUN command was canceled by STOP.");
        }
        catch (Exception ex)
        {
            await Safety.HandleUnhandledExceptionAsync(ex, _memory, Drivers).ConfigureAwait(false);
            throw;
        }
        finally
        {
            lock (_startGate) _starting = null;
        }
    }

    private Task StopCoreAsync() => StopCoreAsync(forceCleanup: false);

    private async Task StopCoreAsync(bool forceCleanup)
    {
        if (State == RuntimeState.NoProgram) return;
        if (!forceCleanup && State == RuntimeState.Stopped && !_started && IsQuiescent) return;
        _transition = "Stopping";
        _engine.RequestStop();
        // Gửi yêu cầu xả ngay, trước khi đợi Execute/OnStop của người dùng trả về.
        var flush = Drivers.StopOutputsAsync();
        Exception? error = null;
        // Ghi phanh trước khi chờ Execute, I/O hoặc OnStop. Mất điện trong khi chờ không được tự RUN.
        try { Store.InhibitAutoStart("stopping"); }
        catch (Exception ex) { error = new IOException($"Failed to set auto-start inhibit lock · {ex.Message}", ex); }
        try { await Task.Run(_engine.Stop).ConfigureAwait(false); }
        catch (Exception ex) { error = ex; }
        try { await flush.ConfigureAwait(false); }
        catch (Exception ex) { error = new IOException($"Could not confirm outputs at 0 · {ex.Message}", ex); }

        // Có thể worker nhận lỗi ở lượt I/O cuối, sau thời điểm scan đã ngừng đọc trạng thái.
        // Vẫn phải xả các output, nhưng không được coi lần STOP này là sạch để lưu RETAIN.
        if (error is null && !Safety.IsFaulted)
        {
            try { Drivers.VerifyStoppedIo(); }
            catch (IOException ex) { error = ex; }
        }
        RetainSnapshot? checkpoint = null;
        if (!_engine.IsAlive) _memory.ClearAllForces();
        if (_started && !_engine.IsAlive)
        {
            // Chỉ lấy giá trị đã chốt, sau khi bỏ Force và trước khi OnStop có thể thay đổi Memory.
            if (!forceCleanup && error == null && !Safety.IsFaulted && _manifest is { } active)
            {
                try { checkpoint = RetainSnapshot.Capture(_memory, active.TagRoutes); }
                catch (Exception ex) { error = ex; }
            }
            _started = false;
            try { await InvokeLifecycleAsync(_program!.OnStop, "OnStop").ConfigureAwait(false); }
            catch (Exception ex) { error ??= ex; }
        }
        _memory.ClearAllOutputs();
        _memory.SwapOutputBuffers();
        if (error is not null)
        {
            await Safety.HandleUnhandledExceptionAsync(error, _memory, Drivers).ConfigureAwait(false);
            throw error;
        }
        if (Safety.IsFaulted) return;
        _state = RuntimeState.Stopped;
        try
        {
            Persist(RuntimeState.Stopped, checkpoint);
            _manifest?.Retained?.Apply(_memory);
            if (checkpoint != null) Journal.Record("Retain", $"Saved {checkpoint.Values.Count} RETAIN tag(s) on STOP.");
        }
        catch (Exception ex)
        {
            await Safety.HandleUnhandledExceptionAsync(ex, _memory, Drivers).ConfigureAwait(false);
            throw;
        }
        ReleaseOutputs();
        Journal.Record("Stop", "Stopped scan, cleared Forces, and reset outputs to 0.");
    }

    private async Task ResetCoreAsync()
    {
        if (State == RuntimeState.Running)
            throw new InvalidOperationException("Stop Runtime before Reset.");
        _transition = "Resetting";
        if (_engine.IsAlive) await Task.Run(_engine.Stop).ConfigureAwait(false);
        if (!IsQuiescent) throw new InvalidOperationException("Wait for scan and I/O threads to finish before Reset.");
        if (_started)
        {
            _started = false;
            await InvokeLifecycleAsync(_program!.OnStop, "OnStop").ConfigureAwait(false);
        }
        await Drivers.DisconnectAllAsync().ConfigureAwait(false);
        if (_abandonedProgram) UnloadProgram();
        _memory.ClearAllForces();
        _memory.ClearAllOutputs();
        _memory.SwapOutputBuffers();
        if (_program is not null)
        {
            try
            {
                Persist(RuntimeState.Stopped);
                _manifest?.Retained?.Apply(_memory);
            }
            catch (InvalidDataException)
            {
                // Tệp khác đã thay thế chương trình. Giữ .inhibit và yêu cầu nạp mới sau Reset.
                UnloadProgram();
            }
        }
        Safety.ResetFault();
        ReleaseOutputs();
        _state = _program is null ? RuntimeState.NoProgram : RuntimeState.Stopped;
        Journal.Record("Reset", "Fault cleared. A separate Start command is required.");
    }

    private void UnloadProgram()
    {
        _swapper.Unload();
        Drivers.ClearDrivers();
        Drivers.RoutingTable.Load([]);
        _memory = new MemorySnapshot();
        _engine = CreateEngine(_defaults);
        _manifest = null;
        _assemblyHash = null;
        _program = null;
        _retain = null;
        _abandonedProgram = false;
    }

    private async Task InvokeLifecycleAsync(Action callback, string name)
    {
        _lifecycle = Task.Run(callback);
        try { await _lifecycle.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) { throw new TimeoutException($"{name} timed out after 5 seconds."); }
    }

    private void PublishManifest(DeploymentManifest manifest)
    {
        _manifest = manifest;
        int count = manifest.TagRoutes.Count(t => t.Retain);
        _retain = count == 0 ? null : new(count, manifest.Retained?.SavedAt, manifest.ReviewRetain);
    }

    private void Persist(RuntimeState state, RetainSnapshot? checkpoint = null)
    {
        try
        {
            if (_manifest == null)
            {
                Store.InhibitAutoStart(state.ToString());
                return;
            }
            var next = Store.UpdateLastCleanState(state, checkpoint, _manifest);
            if (_program != null && _manifest != null) PublishManifest(next);
            _storageError = null;
        }
        catch (Exception ex)
        {
            _storageError = $"Failed to save {state} state · {ex.Message}";
            Journal.Record("Storage", _storageError, "Error");
            throw;
        }
    }

    private void OnFaultDetected(object? sender, FaultEvent fault)
    {
        _memory.ClearAllForces();
        _state = RuntimeState.Faulted;
        try { Persist(RuntimeState.Faulted); }
        catch (Exception) { /* Persist already recorded details in Journal and Status. */ }
    }

    private void OnFaultOccurred(object? sender, FaultEvent fault)
    {
        Journal.Record("Fault", fault.Message, "Error");
        FaultOccurred?.Invoke(this, fault);
    }

    // Từ lúc phản hồi Shutdown, chặn RUN và Deploy ở cả console lẫn kênh IPC còn lại.
    // Kiểm tra sau khi lấy _control. Studio và Panel có thể gửi lệnh cùng lúc.
    private void VerifyTarget(CommandTarget? target)
    {
        if (target != null && (target.RunId != _engine.RunId || target.State != State ||
            target.Revision != _manifest?.Revision || IsTransitioning || _shuttingDown))
            throw new InvalidOperationException("Runtime revision or state has changed. Refresh and verify before retrying.");
    }

    internal bool TryShutdown(CommandTarget? target = null)
    {
        if (!_control.Wait(0)) return false;
        try
        {
            VerifyTarget(target);
            if (_disposed || IsTransitioning || State is not (RuntimeState.Stopped or RuntimeState.NoProgram) || !IsQuiescent)
                return false;
            _shuttingDown = true;
            return true;
        }
        finally { _control.Release(); }
    }

    internal Task ApplyPanelActionAsync(CommandType type, PanelAction action, string bootRevision)
    {
        var sequence = Interlocked.Read(ref _stopSequence);
        if (!_control.Wait(0)) throw new InvalidOperationException("Runtime is changing state.");
        return ApplyAsync();

        async Task ApplyAsync()
        {
            try
            {
                VerifyPanelTarget(action, bootRevision);
                if (type == CommandType.Start && State == RuntimeState.Stopped)
                    await StartCoreAsync(sequence).ConfigureAwait(false);
                else if (type == CommandType.Reset && State == RuntimeState.Faulted)
                    await ResetCoreAsync().ConfigureAwait(false);
                else if (type == CommandType.SetSimulationInput && action.TagName is { } name &&
                    Drivers.RoutingTable.Find(name) is { DataType: TagDataType.Bool })
                {
                    var result = await ModifyCoreAsync(name, ProtocolJson.Serialize(action.Value), ChangeKind.Simulate,
                        CancellationToken.None).ConfigureAwait(false);
                    if (!result.Ok) throw new InvalidOperationException(result.Error);
                }
                else throw new InvalidOperationException("State has changed. Refresh and verify before retrying.");
            }
            finally
            {
                _transition = null;
                _control.Release();
            }
        }
    }

    private void VerifyPanelTarget(PanelAction action, string bootRevision)
    {
        if (_disposed || _shuttingDown || _manifest?.Revision != bootRevision || action.Revision != bootRevision ||
            action.RunId != _engine.RunId)
            throw new InvalidOperationException("Revision or RUN session mismatch. Verify in Studio.");
    }

    private async Task<T> ExecuteAsync<T>(Func<Task<T>> command, CancellationToken ct = default)
    {
        await _control.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await command().ConfigureAwait(false);
        }
        finally
        {
            _transition = null;
            _control.Release();
        }
    }

    private Task ExecuteAsync(Func<Task> command) =>
        ExecuteAsync(async () => { await command().ConfigureAwait(false); return true; });

    private void ReleaseOutputs()
    {
        if (_ownership is not { } owner) return;
        _ownership = null;
        _ = Drivers.ReleaseAfterIoStoppedAsync(owner);
    }

    public void Dispose()
    {
        _control.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            try { StopCoreAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine($"[stop] {ex.Message}"); }
            ReleaseOutputs();
            if (IsQuiescent)
            {
                Drivers.DisconnectAllAsync().GetAwaiter().GetResult();
                _swapper.Unload();
            }
            Safety.FaultDetected -= OnFaultDetected;
            Safety.FaultOccurred -= OnFaultOccurred;
        }
        finally { _control.Release(); }
    }
}
