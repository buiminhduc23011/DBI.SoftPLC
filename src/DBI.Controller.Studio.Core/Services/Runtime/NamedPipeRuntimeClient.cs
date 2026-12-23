using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Studio.Core.Services.Runtime;

/// <summary>
/// Nối <see cref="NamedPipeTransport"/> vào <see cref="IRuntimeClient"/>: poll trạng thái,
/// nhận push, và tự kết nối lại khi Runtime biến mất.
/// </summary>
public sealed class NamedPipeRuntimeClient : IRuntimeClient
{
    /// <summary>Backoff khi nối lại. Dừng ở 10s — nối lại mãi mà không dồn dập.</summary>
    private static readonly TimeSpan[] ReconnectBackoff =
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10)
    };

    private readonly SynchronizationContext? _uiContext;
    private readonly Func<string, string, IIpcTransport> _transportFactory;
    private readonly object _gate = new();

    private IIpcTransport? _transport;
    private CancellationTokenSource? _sessionCts;
    private Task? _statusLoop;
    private Task? _deviceStatesLoop;
    private Task? _pushLoop;
    private readonly Dictionary<string, TagValueUpdate> _latest = new(StringComparer.OrdinalIgnoreCase);
    private bool _uiPending;
    private StatusResponse? _shown;
    private readonly SemaphoreSlim _connect = new(1, 1);
    private readonly SemaphoreSlim _subscriptions = new(1, 1);
    private readonly Dictionary<string, int> _subscribed = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _retry;
    private Task? _reconnectLoop;

    private RuntimeConnectionTarget _target = new();
    public RuntimeConnectionTarget Target => _target;
    private RuntimeClientState _state = RuntimeClientState.Disconnected;
    private int _disposed;

    /// <param name="transportFactory">
    /// Nhận (pipeName, host) và trả về transport. Mặc định là NamedPipe thật; test tiêm bản giả.
    /// </param>
    public NamedPipeRuntimeClient(Func<string, string, IIpcTransport>? transportFactory = null)
    {
        // Bắt SynchronizationContext ngay lúc khởi tạo. Ở Studio, client được tạo trên UI thread
        // nên mọi event tự động về đúng thread — ViewModel không phải tự Dispatcher.BeginInvoke.
        _uiContext = SynchronizationContext.Current;
        _transportFactory = transportFactory ?? ((pipe, host) => new NamedPipeTransport(pipe, host));
    }

    /// <summary>Chu kỳ poll trạng thái.</summary>
    public int StatusPollIntervalMs { get; set; } = 500;

    /// <summary>Chu kỳ poll trạng thái thiết bị (phase-09 Task 09.4).</summary>
    public int DeviceStatesPollIntervalMs { get; set; } = 1000;

    /// <summary>Bật tự kết nối lại. Tắt trong test để không có task chạy nền ngoài ý muốn.</summary>
    public bool AutoReconnect { get; set; } = true;

    public string StudioVersion { get; set; } = typeof(NamedPipeRuntimeClient).Assembly.GetName().Version!.ToString(3);

    public RuntimeClientState State
    {
        get { lock (_gate) return _state; }
    }

    public StatusResponse? LastStatus { get; private set; }

    public event EventHandler<StatusResponse>? StatusUpdated;
    public event EventHandler<IReadOnlyList<DeviceStateInfo>>? DeviceStatesChanged;
    public event EventHandler<TagValueUpdate>? TagValueChanged;
    public event EventHandler<FaultNotification>? FaultOccurred;
    public event EventHandler<string>? ConnectionLost;
    public event EventHandler<RuntimeClientState>? StateChanged;

    // ── Kết nối ──────────────────────────────────────────────────────────────────

    public async Task<bool> ConnectAsync(RuntimeConnectionTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        await _connect.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (State == RuntimeClientState.Connected && target == _target && _transport?.IsConnected == true)
                return true;

            if (_retry is not null) await _retry.CancelAsync().ConfigureAwait(false);
            return await ConnectCoreAsync(target, cancellationToken).ConfigureAwait(false);
        }
        finally { _connect.Release(); }
    }

    private async Task<bool> ConnectCoreAsync(RuntimeConnectionTarget target, CancellationToken ct)
    {
        SetState(RuntimeClientState.Connecting);
        await TearDownSessionAsync().ConfigureAwait(false);
        _target = target;
        IIpcTransport? transport = null;
        try
        {
            if (!target.IsLocal || !ProtocolConstants.IsValidPipeName(target.PipeName))
                throw new InvalidOperationException("Chỉ hỗ trợ Named Pipe cục bộ với tên hợp lệ.");

            transport = _transportFactory(target.PipeName, ".");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            await transport.ConnectAsync(timeout.Token).ConfigureAwait(false);
            var hello = await HandshakeAsync(transport, timeout.Token).ConfigureAwait(false);
            if (hello?.ProtocolVersion != ProtocolConstants.ProtocolVersion)
                throw new InvalidOperationException("Studio và Runtime khác phiên bản giao thức.");

            var status = await transport.SendAsync(NewRequest(CommandType.GetStatus), timeout.Token).ConfigureAwait(false);
            if (!status.Ok || ProtocolJson.Deserialize<StatusResponse>(status.PayloadJson) is not { } initial)
                throw new InvalidOperationException(status.Error ?? "Không đọc được trạng thái Runtime.");

            _transport = transport;
            transport = null;
            _sessionCts = new CancellationTokenSource();
            var token = _sessionCts.Token;
            SetState(RuntimeClientState.Connected);
            PublishStatus(initial);
            _statusLoop = Task.Run(() => StatusLoopAsync(token), CancellationToken.None);
            _deviceStatesLoop = Task.Run(() => DeviceStatesLoopAsync(token), CancellationToken.None);
            _pushLoop = Task.Run(() => PushLoopAsync(token), CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException
            or OperationCanceledException or InvalidOperationException or System.Text.Json.JsonException)
        {
            SetState(RuntimeClientState.Disconnected);
            if (ct.IsCancellationRequested) throw;
            RaiseConnectionLost($"Không kết nối được Runtime · {ex.Message}");
            return false;
        }
        finally
        {
            if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Từ chối nếu protocol lệch — nói rõ lý do thay vì để lỗi lạ xuất hiện lúc deploy.</summary>
    private async Task<HandshakeResponse?> HandshakeAsync(IIpcTransport transport, CancellationToken ct)
    {
        var response = await transport.SendAsync(
            NewRequest(CommandType.Handshake,
                new HandshakeRequest(StudioVersion, ProtocolConstants.ProtocolVersion)),
            ct).ConfigureAwait(false);

        if (!response.Ok)
        {
            RaiseConnectionLost(response.Error ?? "Handshake bị từ chối.");
            return null;
        }

        return ProtocolJson.Deserialize<HandshakeResponse>(response.PayloadJson);
    }

    public async Task DisconnectAsync()
    {
        await _connect.WaitAsync().ConfigureAwait(false);
        try
        {
            SetState(RuntimeClientState.Disconnected);
            if (_retry is not null) await _retry.CancelAsync().ConfigureAwait(false);
            await TearDownSessionAsync().ConfigureAwait(false);
        }
        finally { _connect.Release(); }
    }

    // ── Lệnh ─────────────────────────────────────────────────────────────────────

    public Task<DeployResult> DeployAsync(
        byte[] assembly,
        IEnumerable<TagRoute> routes,
        IEnumerable<DeviceSpec> devices,
        CancellationToken cancellationToken = default) =>
        DeployProjectAsync(new DeployRequest(assembly, routes.ToList(), devices.ToList()), cancellationToken);

    public async Task<DeployResult> DeployProjectAsync(DeployRequest payload, CancellationToken cancellationToken = default, CommandTarget? target = null)
    {
        try
        {
            var response = await SendAsync(TargetedRequest(CommandType.Deploy, target, payload), cancellationToken)
                .ConfigureAwait(false);

            if (response.Ok)
            {
                var status = await SendAsync(NewRequest(CommandType.GetStatus), cancellationToken).ConfigureAwait(false);
                if (status.Ok && ProtocolJson.Deserialize<StatusResponse>(status.PayloadJson) is { } updated) PublishStatus(updated);
            }
            return response.Ok ? DeployResult.Succeeded : new DeployResult(false, response.Error);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            // Mất kết nối giữa lúc deploy: trả lỗi rõ ràng chứ không treo UI mãi mãi.
            return new DeployResult(false, $"Mất kết nối tới Runtime giữa lúc nạp chương trình: {ex.Message}");
        }
    }

    public Task StartAsync(CancellationToken ct = default, CommandTarget? target = null) => SendCommandAsync(CommandType.Start, ct, target);
    public Task StopAsync(CancellationToken ct = default) => SendCommandAsync(CommandType.Stop, ct);
    public Task ResetAsync(CancellationToken ct = default, CommandTarget? target = null) => SendCommandAsync(CommandType.Reset, ct, target);

    private IpcRequest TargetedRequest(CommandType type, CommandTarget? target, object? payload = null)
    {
        if (LastStatus is not { Transition: null } status || target != null && !target.Matches(status))
            throw new InvalidOperationException("Phiên Runtime đã đổi. Kiểm tra lại trước khi thao tác.");
        return NewRequest(type, payload) with { Target = target ?? CommandTarget.From(status) };
    }

    private async Task SendCommandAsync(CommandType type, CancellationToken ct, CommandTarget? target = null)
    {
        var request = type == CommandType.Stop ? NewRequest(type) : TargetedRequest(type, target);
        var response = await SendAsync(request, ct).ConfigureAwait(false);

        if (!response.Ok)
            throw new InvalidOperationException(response.Error ?? $"Lệnh {type} thất bại.");

        var status = ProtocolJson.Deserialize<StatusResponse>(response.PayloadJson);
        if (status is not null) PublishStatus(status);
    }

    public async Task ShutdownAsync(CancellationToken ct = default, CommandTarget? target = null)
    {
        bool previous = AutoReconnect;
        AutoReconnect = false;
        try
        {
            var result = await SendAsync(TargetedRequest(CommandType.Shutdown, target), ct).ConfigureAwait(false);
            if (!result.Ok) throw new InvalidOperationException(result.Error);
            await DisconnectAsync().ConfigureAwait(false);
        }
        finally { AutoReconnect = previous; }
    }

    public Task RollbackAsync(CancellationToken ct = default, CommandTarget? target = null) => SendCommandAsync(CommandType.Rollback, ct, target);

    public async Task<RuntimeDiagnostics> GetDiagnosticsAsync(CommandTarget target, CancellationToken ct = default)
    {
        var response = await SendAsync(TargetedRequest(CommandType.GetDiagnostics, target), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error);
        var report = ProtocolJson.Deserialize<RuntimeDiagnostics>(response.PayloadJson);
        if (report == null || !target.Matches(report.Status) || target.RunId != report.Cycles.RunId ||
            !string.Equals(report.Pipe, _target?.PipeName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Báo cáo không khớp với phiên Runtime đã chọn.");
        return report;
    }

    public async Task<DeploymentInfo> GetDeploymentInfoAsync(CommandTarget target, CancellationToken ct = default)
    {
        var response = await SendAsync(TargetedRequest(CommandType.GetDeploymentInfo, target), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error);
        var data = ProtocolJson.Deserialize<DeploymentInfo>(response.PayloadJson);
        if (data?.Target != target || !target.Matches(LastStatus))
            throw new InvalidOperationException("Phiên Runtime đã thay đổi. Hãy đối chiếu lại.");
        return data;
    }

    public Task<TraceCapture> StartTraceAsync(TraceSettings settings, CancellationToken ct = default) =>
        TraceAsync(CommandType.StartTrace, settings, ct);

    public Task<TraceCapture> ReadTraceAsync(Guid traceId, bool stop = false, CancellationToken ct = default) =>
        TraceAsync(stop ? CommandType.StopTrace : CommandType.ReadTrace, new TraceQuery(traceId), ct);

    private async Task<TraceCapture> TraceAsync(CommandType type, object payload, CancellationToken ct)
    {
        var response = await SendAsync(NewRequest(type, payload), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error);
        return ProtocolJson.Deserialize<TraceCapture>(response.PayloadJson)
            ?? throw new InvalidDataException("Không đọc được bản ghi tín hiệu.");
    }

    public async Task<CycleBatch> GetCyclesAsync(CycleRequest request, CancellationToken ct = default)
    {
        var response = await SendAsync(NewRequest(CommandType.GetCycles, request), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error);
        return ProtocolJson.Deserialize<CycleBatch>(response.PayloadJson)
            ?? throw new InvalidDataException("Không đọc được dữ liệu chu kỳ.");
    }

    public async Task<IReadOnlyList<RuntimeEvent>> GetEventsAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(NewRequest(CommandType.GetEvents), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error);
        return ProtocolJson.Deserialize<EventLogResponse>(response.PayloadJson)?.Events ?? [];
    }

    public async Task<WriteTagResponse> SetSimulationInputAsync(string tagName, object value, CancellationToken ct = default)
    {
        var response = await SendAsync(NewRequest(CommandType.SetSimulationInput,
            new WriteTagRequest(tagName, ProtocolJson.Serialize(value), ExpectedRunId())), ct).ConfigureAwait(false);
        return new(response.Ok, response.Error);
    }

    public Task SubscribeTagsAsync(IEnumerable<string> tagNames, CancellationToken ct = default) =>
        ChangeSubscriptionsAsync(tagNames.ToArray(), true, ct);

    public Task UnsubscribeTagsAsync(IEnumerable<string> tagNames, CancellationToken ct = default) =>
        ChangeSubscriptionsAsync(tagNames.ToArray(), false, ct);

    // Watch và overlay có thể cùng theo dõi một tag. Chỉ ngừng khi không còn người xem.
    private async Task ChangeSubscriptionsAsync(string[] names, bool subscribe, CancellationToken ct)
    {
        await _subscriptions.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State != RuntimeClientState.Connected) return;
            var requested = names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var changed = requested.Where(name => subscribe || _subscribed.GetValueOrDefault(name) == 1).ToList();
            if (changed.Count > 0)
            {
                // Cửa sổ mới cần ngay giá trị hiện tại, kể cả khi đã có cửa sổ khác theo dõi.
                var reply = await SendAsync(NewRequest(subscribe ? CommandType.SubscribeTags : CommandType.UnsubscribeTags,
                    new SubscribeTagsRequest(changed)), ct).ConfigureAwait(false);
                if (!reply.Ok) throw new InvalidOperationException(reply.Error);
            }
            foreach (var name in requested)
            {
                int next = _subscribed.GetValueOrDefault(name) + (subscribe ? 1 : -1);
                if (next <= 0) _subscribed.Remove(name);
                else _subscribed[name] = next;
            }
        }
        finally { _subscriptions.Release(); }
    }

    public async Task<bool> ForceTagAsync(string tagName, object value, bool enable, CancellationToken ct = default)
    {
        var payload = new ForceTagRequest(tagName, ProtocolJson.Serialize(value), enable, ExpectedRunId());
        var response = await SendAsync(NewRequest(CommandType.ForceTag, payload), ct).ConfigureAwait(false);

        return response.Ok;
    }

    public async Task ReleaseAllForcesAsync(IReadOnlyList<ForceInfo> expected, CancellationToken ct = default)
    {
        var payload = new ReleaseForcesRequest(ExpectedRunId(), [.. expected]);
        var response = await SendAsync(NewRequest(CommandType.ReleaseAllForces, payload), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error ?? "Gỡ Force thất bại.");
    }

    public async Task<IReadOnlyList<ForceInfo>> GetForcesAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(NewRequest(CommandType.GetForceList), ct).ConfigureAwait(false);
        if (!response.Ok) throw new InvalidOperationException(response.Error ?? "Không truy vấn được danh sách Force.");
        return ProtocolJson.Deserialize<ForceListResponse>(response.PayloadJson)?.Forces
            ?? throw new InvalidDataException("Danh sách Force không hợp lệ.");
    }

    public async Task<IReadOnlyList<DeviceStateInfo>> GetDeviceStatesAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(NewRequest(CommandType.GetDeviceStates), ct).ConfigureAwait(false);

        if (!response.Ok) throw new InvalidOperationException(response.Error ?? "Không truy vấn được trạng thái thiết bị.");
        return ProtocolJson.Deserialize<DeviceStatesResponse>(response.PayloadJson)?.Devices
            ?? throw new InvalidDataException("Dữ liệu trạng thái thiết bị không hợp lệ.");
    }

    public async Task<TestConnectionResponse> TestDeviceConnectionAsync(DeviceSpec device, CancellationToken ct = default)
    {
        var response = await SendAsync(
            NewRequest(CommandType.TestDeviceConnection, new TestConnectionRequest(device)), ct).ConfigureAwait(false);

        if (!response.Ok)
            return new TestConnectionResponse(false, response.Error ?? "Test kết nối thất bại.");

        return ProtocolJson.Deserialize<TestConnectionResponse>(response.PayloadJson)
            ?? new TestConnectionResponse(false, "Runtime trả về payload không đọc được.");
    }

    public async Task<WriteTagResponse> WriteTagAsync(string tagName, object value, CancellationToken ct = default)
    {
        var response = await SendAsync(
            NewRequest(CommandType.WriteTag, new WriteTagRequest(tagName, ProtocolJson.Serialize(value), ExpectedRunId())), ct)
            .ConfigureAwait(false);

        return response.Ok
            ? new WriteTagResponse(true, null)
            : new WriteTagResponse(false, response.Error ?? "Ghi tag thất bại.");
    }

    private Guid ExpectedRunId() => LastStatus is { State: RuntimeState.Running, Transition: null } online && online.RunId != Guid.Empty
        ? online.RunId : throw new InvalidOperationException("Cần đúng phiên RUN để thay đổi tín hiệu.");

    private static IpcRequest NewRequest(CommandType type, object? payload = null) =>
        new(Guid.NewGuid().ToString("N"), type, payload is null ? null : ProtocolJson.Serialize(payload));

    private async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken ct)
    {
        var transport = _transport ?? throw new InvalidOperationException("Chưa kết nối tới Runtime.");
        var response = await transport.SendAsync(request, ct).ConfigureAwait(false);
        if (transport != _transport || State != RuntimeClientState.Connected)
            throw new IOException("Phiên kết nối Runtime đã đổi.");
        return response;
    }

    // ── Vòng nền ─────────────────────────────────────────────────────────────────

    private async Task StatusLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(4));
                var response = await SendAsync(NewRequest(CommandType.GetStatus), heartbeat.Token).ConfigureAwait(false);
                if (!response.Ok || ProtocolJson.Deserialize<StatusResponse>(response.PayloadJson) is not { } status)
                    throw new InvalidDataException(response.Error ?? "Runtime không trả về trạng thái.");
                PublishStatus(status);

                await Task.Delay(StatusPollIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) HandleConnectionDropped($"Mất kết nối tới Runtime · {ex.Message}");
                return;
            }
        }
    }

    private async Task DeviceStatesLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var response = await SendAsync(NewRequest(CommandType.GetDeviceStates), ct).ConfigureAwait(false);

                if (response.Ok)
                {
                    var states = ProtocolJson.Deserialize<DeviceStatesResponse>(response.PayloadJson)?.Devices;
                    if (states is not null) RaiseDeviceStates(states);
                }

                await Task.Delay(DeviceStatesPollIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested) HandleConnectionDropped(ex.Message);
                return;
            }
        }
    }

    private void RaiseDeviceStates(IReadOnlyList<DeviceStateInfo> states)
    {
        Raise(DeviceStatesChanged, states);
    }

    private async Task PushLoopAsync(CancellationToken ct)
    {
        var transport = _transport;
        if (transport is null) return;

        try
        {
            await foreach (var push in transport.ReceivePushAsync(ct).ConfigureAwait(false))
            {
                switch (push.Channel)
                {
                    case ProtocolConstants.TagChannel:
                        var batch = ProtocolJson.Deserialize<TagValueBatch>(push.PayloadJson);
                        if (batch is null) break;
                        RaiseBatch(batch);
                        break;

                    case ProtocolConstants.FaultChannel:
                        var fault = ProtocolJson.Deserialize<FaultNotification>(push.PayloadJson);
                        if (fault is not null) Raise(FaultOccurred, fault);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Phiên đã đóng.
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) HandleConnectionDropped($"Mất luồng dữ liệu từ Runtime · {ex.Message}");
        }
    }

    private void RaiseBatch(TagValueBatch batch)
    {
        // Nếu UI bận, giữ một mẫu mới nhất cho mỗi tag và một callback duy nhất.
        CancellationTokenSource session;
        lock (_gate)
        {
            if (_sessionCts == null || _state != RuntimeClientState.Connected ||
                !batch.Matches(LastStatus) || !batch.Matches(_shown)) return;
            session = _sessionCts;
            foreach (var update in batch.Updates) _latest[update.TagName] = update;
            if (_uiPending) return;
            _uiPending = true;
        }
        UiDispatch.Post(_uiContext, () =>
        {
            TagValueUpdate[] pending;
            lock (_gate)
            {
                if (session != _sessionCts) return;
                _uiPending = false;
                pending = _state == RuntimeClientState.Connected && SameImage(_shown, LastStatus)
                    ? _latest.Values.ToArray() : [];
                _latest.Clear();
            }
            foreach (var update in pending) TagValueChanged?.Invoke(this, update);
        });
    }

    private static bool SameImage(StatusResponse? a, StatusResponse? b) =>
        a != null && b != null && a.State == b.State && a.RunId == b.RunId &&
        a.Revision == b.Revision && a.Transition == b.Transition;

    private void PublishStatus(StatusResponse status)
    {
        lock (_gate)
        {
            if (_state != RuntimeClientState.Connected || status.Sequence > 0 && LastStatus?.Sequence >= status.Sequence)
                return;
            if (!SameImage(LastStatus, status)) _latest.Clear();
            LastStatus = status;
        }
        UiDispatch.Post(_uiContext, () =>
        {
            bool refresh;
            CancellationToken token;
            lock (_gate)
            {
                if (!ReferenceEquals(LastStatus, status) || _state != RuntimeClientState.Connected || _sessionCts == null)
                    return;
                refresh = !SameImage(_shown, status) && status.Transition == null &&
                    status.State is RuntimeState.Running or RuntimeState.Stopped;
                _shown = status;
                token = _sessionCts.Token;
            }
            StatusUpdated?.Invoke(this, status);
            if (refresh) _ = RefreshImageAsync(token);
        });
    }

    private async Task RefreshImageAsync(CancellationToken ct)
    {
        // Lô đầu có thể đến trước GetStatus. Xin lại giá trị kể cả khi tag đứng yên,
        // không làm tăng số cửa sổ sở hữu đăng ký.
        try
        {
            await _subscriptions.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_subscribed.Count == 0 || ct.IsCancellationRequested) return;
                var reply = await SendAsync(NewRequest(CommandType.SubscribeTags,
                    new SubscribeTagsRequest([.. _subscribed.Keys])), ct).ConfigureAwait(false);
                if (!reply.Ok) throw new InvalidDataException(reply.Error ?? "Không đọc được tín hiệu.");
            }
            finally { _subscriptions.Release(); }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) HandleConnectionDropped(ex.Message);
        }
    }

    // ── Mất kết nối và nối lại ───────────────────────────────────────────────────

    private void HandleConnectionDropped(string reason)
    {
        RuntimeClientState state;
        lock (_gate)
        {
            if (_state != RuntimeClientState.Connected || _disposed != 0) return;
            _state = state = AutoReconnect ? RuntimeClientState.Reconnecting : RuntimeClientState.Disconnected;
            LastStatus = null;
            if (AutoReconnect)
            {
                _retry?.Dispose();
                _retry = new CancellationTokenSource();
                var token = _retry.Token;
                _reconnectLoop = Task.Run(() => ReconnectLoopAsync(token), CancellationToken.None);
            }
        }
        Raise(StateChanged, state);
        RaiseConnectionLost(reason);
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        try
        {
            for (int i = 0; AutoReconnect && _disposed == 0; i++)
            {
                await Task.Delay(ReconnectBackoff[Math.Min(i, ReconnectBackoff.Length - 1)], ct).ConfigureAwait(false);
                await _connect.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (await ConnectCoreAsync(_target, ct).ConfigureAwait(false)) return;
                    SetState(RuntimeClientState.Reconnecting);
                }
                finally { _connect.Release(); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task TearDownSessionAsync()
    {
        CancellationTokenSource? cts;
        IIpcTransport? transport;
        Task?[] loops;

        lock (_gate)
        {
            cts = _sessionCts;
            transport = _transport;
            loops = [_statusLoop, _pushLoop, _deviceStatesLoop];
            _deviceStatesLoop = null;
            _shown = null;
            _latest.Clear();
            _uiPending = false;
            LastStatus = null;

            _sessionCts = null;
            _transport = null;
            _statusLoop = null;
            _pushLoop = null;
        }

        if (cts is not null) await cts.CancelAsync().ConfigureAwait(false);
        await _subscriptions.WaitAsync().ConfigureAwait(false);
        try { _subscribed.Clear(); }
        finally { _subscriptions.Release(); }

        foreach (var loop in loops)
        {
            if (loop is null) continue;

            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        if (transport is not null) await transport.DisposeAsync().ConfigureAwait(false);
        cts?.Dispose();
    }

    // ── Raise event trên UI thread ───────────────────────────────────────────────

    private void SetState(RuntimeClientState state)
    {
        lock (_gate)
        {
            if (_state == state) return;
            _state = state;
        }

        Raise(StateChanged, state);
    }

    private void RaiseConnectionLost(string reason) => Raise(ConnectionLost, reason);

    /// <summary>
    /// Đẩy event về context bắt được lúc khởi tạo. Không có context (test, console) thì gọi thẳng.
    /// </summary>
    private void Raise<T>(EventHandler<T>? handler, T args)
    {
        if (handler is null) return;

        if (_uiContext is null || _uiContext == SynchronizationContext.Current)
        {
            handler(this, args);
            return;
        }

        var session = _sessionCts;
        UiDispatch.Post(_uiContext, () =>
        {
            if (args is RuntimeClientState or string || session == _sessionCts) handler(this, args);
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        AutoReconnect = false;
        await DisconnectAsync().ConfigureAwait(false);

        if (_reconnectLoop is not null)
        {
            try { await _reconnectLoop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        _retry?.Dispose();
    }
}
