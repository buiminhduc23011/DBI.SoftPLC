using System.IO.Pipes;
using System.Reflection;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Host;
using DBI.Controller.Runtime.Safety;

namespace DBI.Controller.Runtime.Ipc;

/// <summary>
/// Phục vụ lệnh của Studio qua NamedPipe.
/// </summary>
/// <remarks>
/// <para>Mỗi kênh nhận <b>một</b> client tại một thời điểm. Client thứ hai bị từ chối kèm lý do rõ ràng
/// thay vì treo im lặng.</para>
/// <para>⚠️ Vòng push monitoring chạy trên <see cref="Task"/> riêng, <b>tuyệt đối không</b> trên
/// scan thread. Nó chỉ đọc ảnh chụp đã chốt. Phá điểm này là phá luôn lý do tồn tại của ADR-001.</para>
/// </remarks>
public sealed class IpcServer : IAsyncDisposable
{
    /// <summary>Chu kỳ đẩy giá trị tag lên Studio. 100ms đủ mượt mắt người, xa chu kỳ scan 20ms.</summary>
    public int PushIntervalMs { get; set; } = 100;

    private readonly RuntimeHost _host;
    private readonly string _pipeName;
    private readonly string? _panelRevision;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private readonly HashSet<string> _subscribedTags = new(StringComparer.OrdinalIgnoreCase);
    private string[] _watchedNames = [];
    private readonly Dictionary<string, object> _lastPushedValues = new(StringComparer.OrdinalIgnoreCase);

    private (Guid RunId, RuntimeState State, string? Revision) _lastSource;
    private NamedPipeServerStream? _activeClient;
    private int _clientConnected;
    private volatile bool _handshake;

    public IpcServer(RuntimeHost host, string pipeName = ProtocolConstants.DefaultPipeName)
        : this(host, pipeName, null) { }

    public static IpcServer ForPanel(RuntimeHost host, string controllerPipe, string bootRevision) =>
        new(host, PanelProtocol.Pipe(controllerPipe, bootRevision), bootRevision);

    private IpcServer(RuntimeHost host, string pipeName, string? panelRevision)
    {
        _panelRevision = panelRevision;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _pipeName = pipeName;

        if (_panelRevision == null) _host.FaultOccurred += OnFaultOccurred;
    }

    public event EventHandler? ShutdownRequested;

    public string PipeName => _pipeName;

    public bool HasClient => Volatile.Read(ref _clientConnected) == 1;

    public async Task RunAsync(CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = lifetime.Token;
        var pushLoop = _panelRevision == null ? Task.Run(() => PushLoopAsync(ct), CancellationToken.None) : Task.CompletedTask;
        Task serving = Task.CompletedTask;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // maxNumberOfServerInstances = 2: một chỗ phục vụ client hiện tại, một chỗ để
                // client thứ hai kết nối được và NGHE được lời từ chối.
                var pipe = new NamedPipeServerStream(
                    _pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 2,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                try
                {
                    await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    break;
                }

                if (Interlocked.CompareExchange(ref _clientConnected, 1, 0) == 1)
                {
                    await RejectSecondClientAsync(pipe, ct).ConfigureAwait(false);
                    continue;
                }

                _activeClient = pipe;

                // Phục vụ trên task riêng: nếu await ngay ở đây thì vòng accept đứng lại, không tạo
                // instance pipe mới, và client thứ hai treo vô hạn thay vì nhận được lời từ chối.
                serving = Task.Run(() => ServeClientAsync(pipe, ct), CancellationToken.None);
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await WhenAllIgnoringCancellation(serving, pushLoop).ConfigureAwait(false);
        }
    }

    private static async Task WhenAllIgnoringCancellation(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Đang tắt theo yêu cầu.
        }
    }

    private async Task RejectSecondClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            var refusal = IpcResponse.Failure(
                "connection",
                _panelRevision == null ? "Runtime is already serving another Studio session. Close the other session and reconnect."
                    : "The operator panel for this program is already open.");

            await IpcFraming.WriteMessageAsync(pipe, ProtocolJson.Serialize(refusal), ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Client đã bỏ đi trước khi nghe lời từ chối — không sao.
        }
        finally
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ServeClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        // Tách kết thúc xử lý khỏi gửi response. Client có thể gửi lệnh kế ngay khi nhận
        // byte cuối, trước khi continuation của lần ghi được lập lịch.
        Task<IpcResponse>? transition = null, stop = null, test = null, change = null;
        List<Task> replies = [];
        using var responses = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<IpcResponse> Dispatch(IpcRequest request)
        {
            var operation = HandleAsync(request, request.Type is CommandType.ForceTag or CommandType.WriteTag or CommandType.ReleaseAllForces
                ? responses.Token : ct);
            replies.RemoveAll(t => t.IsCompletedSuccessfully);
            replies.Add(RespondAsync(operation));
            return operation;
        }
        async Task RespondAsync(Task<IpcResponse> operation)
        {
            try
            {
                var response = await operation.ConfigureAwait(false);
                await SendAsync(ProtocolJson.Serialize(response), responses.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
            }
        }
        try
        {
            using var hello = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hello.CancelAfter(TimeSpan.FromSeconds(5));
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                string? json = await IpcFraming.ReadMessageAsync(pipe, _handshake ? ct : hello.Token).ConfigureAwait(false);
                if (json is null) break;

                var request = ProtocolJson.Deserialize<IpcRequest>(json);
                if (request is null) continue;

                // Tối đa một lệnh đổi trạng thái, một STOP và một lần thử thiết bị.
                // GetStatus, STOP và monitoring không phải xếp sau một kết nối TCP chậm.
                if (replies.Count >= 8)
                {
                    await Task.WhenAny(replies).ConfigureAwait(false);
                    replies.RemoveAll(t => t.IsCompletedSuccessfully);
                    if (replies.Count >= 8) throw new IOException("Failed to send IPC response.");
                }
                bool busy = false;
                if (_handshake)
                {
                    if (request.Type is CommandType.Start or CommandType.Deploy or CommandType.Reset or CommandType.Rollback)
                    {
                        if (transition?.IsCompleted != false && stop?.IsCompleted != false)
                        {
                            transition = Dispatch(request);
                            continue;
                        }
                        busy = true;
                    }
                    else if (request.Type == CommandType.Stop)
                    {
                        if (stop?.IsCompleted != false)
                        {
                            stop = Dispatch(request);
                            continue;
                        }
                        busy = true;
                    }
                    else if (request.Type is CommandType.WriteTag or CommandType.ForceTag or CommandType.ReleaseAllForces)
                    {
                        if (change?.IsCompleted != false)
                        {
                            change = Dispatch(request);
                            continue;
                        }
                        busy = true;
                    }
                    else if (request.Type == CommandType.TestDeviceConnection)
                    {
                        if (test?.IsCompleted != false)
                        {
                            test = Dispatch(request);
                            continue;
                        }
                        busy = true;
                    }
                    else if (request.Type == CommandType.Shutdown)
                        busy = transition?.IsCompleted == false || stop?.IsCompleted == false || _host.IsTransitioning;
                }
                var response = !_handshake && request.Type != CommandType.Handshake
                    ? IpcResponse.Failure(request.RequestId, "A compatible Handshake is required before sending commands.")
                    : busy ? IpcResponse.Failure(request.RequestId, "Previous command is still in progress. Check Runtime status.")
                    : await HandleAsync(request, ct).ConfigureAwait(false);
                if (request.Type == CommandType.Handshake) _handshake = response.Ok;
                bool shutdown = request.Type == CommandType.Shutdown && response.Ok;
                try { await SendAsync(ProtocolJson.Serialize(response), ct).ConfigureAwait(false); }
                finally { if (shutdown) ShutdownRequested?.Invoke(this, EventArgs.Empty); }
                if (shutdown) break;
            }
        }
        catch (OperationCanceledException)
        {
            // Runtime đang tắt.
        }
        catch (Exception ex)
        {
            // Studio bị kill giữa chừng là chuyện bình thường — máy phải chạy tiếp, chỉ ghi log.
            Console.Error.WriteLine($"[ipc] Lost connection to Studio: {ex.Message}");
        }
        finally
        {
            _handshake = false;
            await responses.CancelAsync().ConfigureAwait(false);
            await WhenAllIgnoringCancellation(replies.ToArray()).ConfigureAwait(false);
            _activeClient = null;

            lock (_subscribedTags)
            {
                _subscribedTags.Clear();
                _watchedNames = [];
                _lastPushedValues.Clear();
            }

            await pipe.DisposeAsync().ConfigureAwait(false);
            Volatile.Write(ref _clientConnected, 0);
        }
    }

    // ── Dispatch ─────────────────────────────────────────────────────────────────

    private async Task<IpcResponse> HandleAsync(IpcRequest request, CancellationToken ct)
    {
        try
        {
            if (_panelRevision != null)
            {
                if (request.Type == CommandType.GetPanelSnapshot)
                {
                    var query = ProtocolJson.Deserialize<PanelRequest>(request.PayloadJson)
                        ?? throw new InvalidDataException("Missing monitoring request payload.");
                    return Ok(request, _host.ReadPanel(query, _panelRevision));
                }
                if (request.Type is CommandType.Start or CommandType.Reset or CommandType.SetSimulationInput)
                {
                    var action = ProtocolJson.Deserialize<PanelAction>(request.PayloadJson)
                        ?? throw new InvalidDataException("Missing operator panel action payload.");
                    await _host.ApplyPanelActionAsync(request.Type, action, _panelRevision).ConfigureAwait(false);
                    return Ok(request, _host.GetStatus());
                }
                if (request.Type is not (CommandType.Handshake or CommandType.Stop or CommandType.Shutdown))
                    return IpcResponse.Failure(request.RequestId, "This command requires a Studio session.");
            }
            if (request.Type is CommandType.Deploy or CommandType.Start or CommandType.Reset
                or CommandType.Rollback or CommandType.Shutdown or CommandType.GetDeploymentInfo or CommandType.GetDiagnostics &&
                (request.Target == null || request.Target.RunId == Guid.Empty))
                return IpcResponse.Failure(request.RequestId, "Missing Runtime session target confirmation.");
            return request.Type switch
            {
                CommandType.Handshake => Handshake(request),
                CommandType.GetStatus => Ok(request, _host.GetStatus()),
                CommandType.GetDiagnostics => Ok(request, _host.GetDiagnostics(request.Target!, _pipeName)),
                CommandType.GetDeploymentInfo => Ok(request, _host.GetDeploymentInfo(request.Target!)),
                CommandType.StartTrace => Ok(request, _host.StartTrace(
                    ProtocolJson.Deserialize<TraceSettings>(request.PayloadJson) ?? throw new InvalidDataException("Missing trace settings."))),
                CommandType.ReadTrace or CommandType.StopTrace => Ok(request, _host.ReadTrace(
                    (ProtocolJson.Deserialize<TraceQuery>(request.PayloadJson) ?? throw new InvalidDataException("Missing trace ID.")).TraceId,
                    request.Type == CommandType.StopTrace)),
                CommandType.GetCycles => Ok(request, _host.GetCycles(
                    ProtocolJson.Deserialize<CycleRequest>(request.PayloadJson) ?? new(Guid.Empty))),
                CommandType.Deploy => await DeployAsync(request, ct).ConfigureAwait(false),
                CommandType.Start => await ChangeStateAsync(request, () => _host.StartAsync(request.Target)).ConfigureAwait(false),
                CommandType.Stop => await ChangeStateAsync(request, _host.StopAsync).ConfigureAwait(false),
                CommandType.Reset => await ChangeStateAsync(request, () => _host.ResetAsync(request.Target)).ConfigureAwait(false),
                CommandType.Shutdown => _host.TryShutdown(request.Target)
                    ? IpcResponse.Success(request.RequestId)
                    : IpcResponse.Failure(request.RequestId, "Stop Runtime and clear any Fault before shutting down."),
                CommandType.GetEvents => Ok(request, _host.Journal.Read()),
                CommandType.Rollback => await RollbackAsync(request, ct).ConfigureAwait(false),
                CommandType.SubscribeTags => SubscribeTags(request),
                CommandType.UnsubscribeTags => UnsubscribeTags(request),
                CommandType.GetDeviceStates => Ok(request, _host.GetDeviceStates()),
                CommandType.TestDeviceConnection => await TestDeviceConnectionAsync(request, ct).ConfigureAwait(false),
                CommandType.WriteTag or CommandType.SetSimulationInput => await WriteTagAsync(request, ct).ConfigureAwait(false),
                CommandType.ForceTag => await ForceTagAsync(request, ct).ConfigureAwait(false),
                CommandType.ReleaseAllForces => await ReleaseAllForcesAsync(request, ct).ConfigureAwait(false),
                CommandType.GetForceList => Ok(request, new ForceListResponse(_host.GetForces().Select(f => new ForceInfo(f.Key, ProtocolJson.Serialize(f.Value))).ToList())),
                _ => IpcResponse.Failure(request.RequestId, $"Command '{request.Type}' is not supported.")
            };
        }
        catch (Exception ex)
        {
            return IpcResponse.Failure(request.RequestId, ex.Message);
        }
    }

    private static IpcResponse Ok<T>(IpcRequest request, T payload) =>
        IpcResponse.Success(request.RequestId, ProtocolJson.Serialize(payload));

    private IpcResponse Handshake(IpcRequest request)
    {
        var handshake = ProtocolJson.Deserialize<HandshakeRequest>(request.PayloadJson);

        if (handshake is null)
            return IpcResponse.Failure(request.RequestId, "Handshake payload is missing.");

        if (handshake.ProtocolVersion != ProtocolConstants.ProtocolVersion)
        {
            return IpcResponse.Failure(request.RequestId,
                $"[{ErrorCodes.ProtocolMismatch}] Studio uses protocol v{handshake.ProtocolVersion}, " +
                $"Runtime uses v{ProtocolConstants.ProtocolVersion}. Update to matching versions.");
        }

        string runtimeVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";

        return Ok(request, new HandshakeResponse(
            runtimeVersion, ProtocolConstants.ProtocolVersion, _host.State));
    }

    private async Task<IpcResponse> DeployAsync(IpcRequest request, CancellationToken ct)
    {
        var deploy = ProtocolJson.Deserialize<DeployRequest>(request.PayloadJson);

        if (deploy is null)
            return IpcResponse.Failure(request.RequestId, "Deploy payload is missing.");

        var result = await _host.DeployAsync(deploy, ct, request.Target).ConfigureAwait(false);
        lock (_subscribedTags) _lastPushedValues.Clear();

        return result.Ok
            ? Ok(request, result)
            : IpcResponse.Failure(request.RequestId, FormatError(result.Error, result.ErrorCode));
    }

    private async Task<IpcResponse> TestDeviceConnectionAsync(IpcRequest request, CancellationToken ct)
    {
        var test = ProtocolJson.Deserialize<TestConnectionRequest>(request.PayloadJson);

        if (test?.Device is null)
            return IpcResponse.Failure(request.RequestId, "TestDeviceConnection payload is missing.");

        // Kết quả test luôn nằm trong payload — lỗi thiết bị không phải lỗi IPC.
        return Ok(request, await _host.TestDeviceConnectionAsync(test, ct).ConfigureAwait(false));
    }

    private async Task<IpcResponse> WriteTagAsync(IpcRequest request, CancellationToken ct)
    {
        var write = ProtocolJson.Deserialize<WriteTagRequest>(request.PayloadJson);

        if (write is null)
            return IpcResponse.Failure(request.RequestId, "WriteTag payload is missing.");

        if (write.RunId == Guid.Empty) return IpcResponse.Failure(request.RequestId, "Missing RUN session ID.");
        var result = request.Type == CommandType.SetSimulationInput
            ? await _host.SetSimulationInputAsync(write, ct).ConfigureAwait(false)
            : await _host.WriteTagAsync(write, ct).ConfigureAwait(false);

        return result.Ok ? Ok(request, result) : IpcResponse.Failure(request.RequestId, result.Error ?? "Write tag failed.");
    }

    private static string FormatError(string? error, string? code) =>
        string.IsNullOrEmpty(code) ? error ?? "Unknown error." : $"[{code}] {error}";

    private async Task<IpcResponse> ChangeStateAsync(IpcRequest request, Func<Task> change)
    {
        await change().ConfigureAwait(false);
        return Ok(request, _host.GetStatus());
    }

    private async Task<IpcResponse> RollbackAsync(IpcRequest request, CancellationToken ct)
    {
        var result = await _host.RollbackAsync(ct, request.Target).ConfigureAwait(false);
        lock (_subscribedTags) _lastPushedValues.Clear();
        return result.Ok ? Ok(request, _host.GetStatus())
            : IpcResponse.Failure(request.RequestId, result.Error ?? "Rollback failed.");
    }

    private async Task<IpcResponse> ForceTagAsync(IpcRequest request, CancellationToken ct)
    {
        var force = ProtocolJson.Deserialize<ForceTagRequest>(request.PayloadJson);
        if (force is null) return IpcResponse.Failure(request.RequestId, "ForceTag payload is missing.");
        if (force.RunId == Guid.Empty) return IpcResponse.Failure(request.RequestId, "Missing RUN session ID.");
        var result = await _host.ForceTagAsync(force, ct).ConfigureAwait(false);
        return result.Ok ? Ok(request, result) : IpcResponse.Failure(request.RequestId, result.Error ?? "Force tag failed.");
    }

    private async Task<IpcResponse> ReleaseAllForcesAsync(IpcRequest request, CancellationToken ct)
    {
        var payload = ProtocolJson.Deserialize<ReleaseForcesRequest>(request.PayloadJson)
            ?? throw new InvalidDataException("Missing confirmed Force list.");
        var result = await _host.ReleaseAllForcesAsync(payload, ct).ConfigureAwait(false);
        return result.Ok ? Ok(request, result) : IpcResponse.Failure(request.RequestId, result.Error ?? "Release Force failed.");
    }

    private IpcResponse SubscribeTags(IpcRequest request)
    {
        var subscribe = ProtocolJson.Deserialize<SubscribeTagsRequest>(request.PayloadJson);

        if (subscribe?.TagNames is not { Count: <= DeviceRules.MaxTags } || subscribe.TagNames.Any(name =>
                string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl)))
            return IpcResponse.Failure(request.RequestId, "SubscribeTags payload is missing or invalid.");

        lock (_subscribedTags)
        {
            if (_subscribedTags.Union(subscribe.TagNames, StringComparer.OrdinalIgnoreCase).Take(DeviceRules.MaxTags + 1).Count() > DeviceRules.MaxTags)
                return IpcResponse.Failure(request.RequestId, $"Exceeded limit of {DeviceRules.MaxTags} subscribed tags.");
            foreach (string tag in subscribe.TagNames)
            {
                _subscribedTags.Add(tag);

                // Xoá giá trị đã nhớ để lần push đầu luôn gửi trạng thái hiện tại —
                // nếu không, tag đăng ký lại mà giá trị không đổi sẽ không bao giờ được gửi.
                _lastPushedValues.Remove(tag);
            }
            _watchedNames = [.. _subscribedTags];
        }

        return IpcResponse.Success(request.RequestId);
    }

    private IpcResponse UnsubscribeTags(IpcRequest request)
    {
        var unsubscribe = ProtocolJson.Deserialize<SubscribeTagsRequest>(request.PayloadJson);

        if (unsubscribe?.TagNames == null || unsubscribe.TagNames.Any(string.IsNullOrWhiteSpace))
            return IpcResponse.Failure(request.RequestId, "UnsubscribeTags tag list is missing.");
        lock (_subscribedTags)
        {
            foreach (string tag in unsubscribe.TagNames)
            {
                _subscribedTags.Remove(tag);
                _lastPushedValues.Remove(tag);
            }
            _watchedNames = [.. _subscribedTags];
        }

        return IpcResponse.Success(request.RequestId);
    }

    // ── Push ─────────────────────────────────────────────────────────────────────

    private async Task PushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PushIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!HasClient || !_handshake) continue;
            var changed = CollectChangedTags();
            if (changed == null) continue;

            try
            {
                await PushAsync(ProtocolConstants.TagChannel, changed, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                // Chưa chuyển được lô này. Sau khi kết nối lại phải gửi cả các giá trị đứng yên.
                lock (_subscribedTags) _lastPushedValues.Clear();
            }
        }
    }

    /// <summary>Chỉ gửi tag đã đăng ký <b>và</b> có giá trị thay đổi — băng thông IPC không phải vô hạn.</summary>
    private TagValueBatch? CollectChangedTags()
    {
        // Danh sách chỉ thay khi đăng ký hoặc bỏ theo dõi. Không sao chép toàn bộ
        // ảnh chương trình để xem vài tag, không giữ khóa trong lúc đọc ảnh.
        string[] names;
        lock (_subscribedTags) names = _watchedNames;
        if (names.Length == 0) return null;
        var snapshot = _host.ReadPublishedTags(out var source, names);
        if (snapshot == null) return null;
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var changed = new List<TagValueUpdate>();

        lock (_subscribedTags)
        {
            if (!ReferenceEquals(names, _watchedNames)) return null;
            // Sau STOP hoặc RUN lại, gửi cả các tag đứng yên để xác nhận giá trị ở phiên mới.
            if (source != _lastSource)
            {
                _lastPushedValues.Clear();
                _lastSource = source;
            }
            foreach (string tagName in names)
            {
                if (!snapshot.TryGetValue(tagName, out var value)) continue;

                if (_lastPushedValues.TryGetValue(tagName, out var previous) && Equals(previous, value)) continue;
                string valueJson = ProtocolJson.Serialize(value);
                _lastPushedValues[tagName] = value;
                changed.Add(new TagValueUpdate(tagName, valueJson, timestamp));
            }
        }

        return changed.Count == 0 ? null : new(changed, source.RunId, source.State, source.Revision);
    }

    private void OnFaultOccurred(object? sender, FaultEvent fault)
    {
        var notification = new FaultNotification(
            fault.Message, fault.StackTrace, fault.OccurredAt.ToUnixTimeMilliseconds());

        // Fire-and-forget: chuỗi xử lý an toàn đang chạy, không được chặn nó vì chuyện gửi tin.
        _ = Task.Run(async () =>
        {
            try { await PushAsync(ProtocolConstants.FaultChannel, notification, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        });
    }

    private async Task PushAsync<T>(string channel, T payload, CancellationToken ct)
    {
        var pipe = _activeClient;
        if (pipe is null || !pipe.IsConnected) return;

        if (!_handshake) return;
        var push = new IpcPush(channel, ProtocolJson.Serialize(payload));
        await SendAsync(ProtocolJson.Serialize(push), ct).ConfigureAwait(false);
    }

    /// <summary>Mọi lần ghi đi qua đây — response và push chen nhau sẽ làm hỏng khung bản tin.</summary>
    private async Task SendAsync(string json, CancellationToken ct)
    {
        var pipe = _activeClient;
        if (pipe is null || !pipe.IsConnected) return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            await IpcFraming.WriteMessageAsync(pipe, json, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            pipe.Dispose();
            throw;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        _host.FaultOccurred -= OnFaultOccurred;
        _activeClient?.Dispose();
        _writeLock.Dispose();

        return ValueTask.CompletedTask;
    }
}
