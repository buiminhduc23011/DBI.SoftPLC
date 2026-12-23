using System.Text.Json;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Controller.Driver.Simulation;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Engine;

namespace DBI.Controller.Runtime.Host;

public sealed partial class RuntimeHost
{
    public DeviceStatesResponse GetDeviceStates() => new(Drivers.GetDeviceStates()
        .Select(d => new DeviceStateInfo(d.DriverId, d.State.ToString(), d.LastError, d.AgeMs, d.Exchanges, d.DurationMs))
        .ToList());

    private int _testingConnection;
    // Bảo vệ bởi _control. Từ khi scan nhận lệnh đến lúc hoàn tất, _pending đã rỗng
    // nhưng danh sách Force vẫn có thể đổi. Không kiểm tra lệnh mới trong khoảng đó.
    private Task<WriteTagResponse>? _scheduledChange;

    public async Task<TestConnectionResponse> TestDeviceConnectionAsync(TestConnectionRequest request, CancellationToken ct)
    {
        if (DeviceRules.ValidateDevice(request.Device) is { } error) return new(false, error);
        if (Interlocked.CompareExchange(ref _testingConnection, 1, 0) != 0)
            return new(false, "Đang chờ lần thử kết nối trước kết thúc.");
        // DLL đồng bộ có thể tiếp tục sau timeout. Tác vụ sở hữu driver riêng đến khi ngắt xong.
        var operation = Task.Run(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                IDriver driver = _factory.Create(request.Device);
                try
                {
                    await driver.ConnectAsync(deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                    return new TestConnectionResponse(driver.State == ConnectionState.Connected, driver.LastError);
                }
                finally { await driver.DisconnectAsync().ConfigureAwait(false); }
            }
            catch (OperationCanceledException) { return new(false, "Hết thời gian kết nối."); }
            catch (Exception ex) { return new(false, ex.Message); }
            finally { Volatile.Write(ref _testingConnection, 0); }
        });
        try { return await operation.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
        catch (TimeoutException) { return new(false, "Không có phản hồi sau 5 giây."); }
        catch (OperationCanceledException) { return new(false, "Đã hủy thử kết nối."); }
    }

    public IReadOnlyDictionary<string, object> ReadTags() => _memory.SnapshotAll();

    public IReadOnlyDictionary<string, object>? ReadPublishedTags() => ReadPublishedTags(out _);

    internal IReadOnlyDictionary<string, object>? ReadPublishedTags(
        out (Guid RunId, RuntimeState State, string? Revision) source,
        IReadOnlyCollection<string>? names = null, ISet<string>? forcedNames = null)
    {
        var engine = _engine;
        var version = engine.ImageVersion;
        source = (engine.RunId, State, _manifest?.Revision);
        if (IsTransitioning || (version & 1) != 0 || Safety.IsFaulted || source.State == RuntimeState.Faulted ||
            source.State == RuntimeState.Running && engine.Metrics.CycleCount == 0) return null;
        var image = names == null ? _memory.SnapshotPublished() : _memory.SnapshotPublished(names, forcedNames);
        if (engine != _engine || source.State != State || source.RunId != engine.RunId ||
            IsTransitioning || Safety.IsFaulted || version != engine.ImageVersion) return null;
        return image;
    }
    public IReadOnlyCollection<string> KnownTagNames => Drivers.RoutingTable.TagNames;
    public IReadOnlyDictionary<string, object> GetForces() => _memory.GetAllForces();

    public bool SetForce(string tagName, object value, bool enable) =>
        ForceTag(new(tagName, enable ? ProtocolJson.Serialize(value) : "", enable)).Ok;

    public WriteTagResponse ForceTag(ForceTagRequest request) => ForceTagAsync(request).GetAwaiter().GetResult();
    public WriteTagResponse WriteTag(WriteTagRequest request) => WriteTagAsync(request).GetAwaiter().GetResult();
    public WriteTagResponse SetSimulationInput(WriteTagRequest request) =>
        SetSimulationInputAsync(request).GetAwaiter().GetResult();

    public Task<WriteTagResponse> ForceTagAsync(ForceTagRequest request, CancellationToken ct = default) =>
        ModifyAsync(request.TagName, request.ValueJson, request.Enable ? ChangeKind.Force : ChangeKind.Release, request.RunId, ct);

    public Task<WriteTagResponse> WriteTagAsync(WriteTagRequest request, CancellationToken ct = default) =>
        ModifyAsync(request.TagName, request.ValueJson, ChangeKind.Write, request.RunId, ct);

    public Task<WriteTagResponse> SetSimulationInputAsync(WriteTagRequest request, CancellationToken ct = default) =>
        ModifyAsync(request.TagName, request.ValueJson, ChangeKind.Simulate, request.RunId, ct);

    public async Task<WriteTagResponse> ReleaseAllForcesAsync(ReleaseForcesRequest request, CancellationToken ct = default)
    {
        if (!_control.Wait(0)) return new(false, "Runtime đang đổi trạng thái.");
        Task<WriteTagResponse> change;
        int count;
        try
        {
            if (_disposed || State != RuntimeState.Running || _engine.RunId != request.RunId || !_engine.IsRunning)
                return new(false, "Lượt RUN đã thay đổi.");
            if (_scheduledChange is { IsCompleted: false }) return new(false, "Đang chờ lệnh trước ở đầu chu kỳ.");
            var forced = GetForces();
            count = forced.Count;
            if (request.Expected is not { Count: > 0 } expected || expected.Count != count ||
                expected.Any(f => f == null || string.IsNullOrWhiteSpace(f.TagName) ||
                    !forced.TryGetValue(f.TagName, out var value) || ProtocolJson.Serialize(value) != f.ValueJson) ||
                expected.Select(f => f.TagName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != count)
                return new(false, "Danh sách Force đã thay đổi. Hãy kiểm tra lại.");
            change = _scheduledChange = _engine.ScheduleAsync(new("", false, ChangeKind.ReleaseAll), ct);
        }
        finally { _control.Release(); }
        var result = await change.ConfigureAwait(false);
        if (result.Ok) Journal.Record("ReleaseAll", $"Đã gỡ đồng thời {count} Force.", "Warning");
        return result;
    }

    private Task<WriteTagResponse> ModifyAsync(string tagName, string json, ChangeKind op, Guid runId, CancellationToken ct)
    {
        if (!_control.Wait(0)) return Task.FromResult(new WriteTagResponse(false, "Runtime đang đổi trạng thái."));
        try
        {
            if (runId != Guid.Empty && runId != _engine.RunId)
                return Task.FromResult(new WriteTagResponse(false, "Lượt RUN đã thay đổi. Hãy kiểm tra lại."));
            // Chỉ giữ khóa đến khi đã kiểm tra và đặt lệnh, để STOP luôn có thể hủy lệnh đang chờ.
            return ModifyCoreAsync(tagName, json, op, ct);
        }
        finally { _control.Release(); }
    }

    private async Task<WriteTagResponse> ModifyCoreAsync(string tagName, string json, ChangeKind op, CancellationToken ct)
    {
        if (op != ChangeKind.Simulate && _scheduledChange is { IsCompleted: false })
            return new(false, "Đang chờ lệnh trước ở đầu chu kỳ.");
        var route = Drivers.RoutingTable.Find(tagName);
        if (route is null) return new(false, $"Tag '{tagName}' không có trong chương trình.");
        if (_disposed || State != RuntimeState.Running || Safety.IsFaulted || !_engine.IsRunning)
            return new(false, "Chỉ sửa giá trị khi Runtime đang chạy.");
        if (op == ChangeKind.Write && route.Direction == TagDirection.Input)
            return new(false, "Không ghi trực tiếp vào Input.");
        if (op is ChangeKind.Write or ChangeKind.Simulate && _memory.IsForced(route.TagName))
            return new(false, $"Gỡ Force cho '{route.TagName}' trước khi ghi.");
        object value = false;
        if (op != ChangeKind.Release && !TryParseValue(route.DataType, json, out value))
            return new(false, $"Giá trị không hợp lệ cho '{route.TagName}' kiểu {route.DataType}.");

        if (value is int and (< short.MinValue or > short.MaxValue) && route.Direction != TagDirection.Memory &&
            _manifest?.Devices.FirstOrDefault(d => d.Name.Equals(route.Device, StringComparison.OrdinalIgnoreCase)) is { } device &&
            DeviceRules.IsInt16(device.DriverType, route))
            return new(false, $"'{route.TagName}' dùng thanh ghi Int16. Giá trị phải trong khoảng -32768 đến 32767.");

        if (op == ChangeKind.Simulate)
        {
            // Chỉ sửa nguồn của driver. Ảnh chương trình vẫn được lấy ở đầu vòng quét.
            if (route.Direction != TagDirection.Input || Drivers.Drivers.FirstOrDefault(d =>
                d.DriverId.Equals(route.Device, StringComparison.OrdinalIgnoreCase)) is not SimulationDriver sim)
                return new(false, "Chỉ thay đổi được Input của thiết bị Simulation.");
            switch (value)
            {
                case bool b: sim.SetInputBool(route.TagName, b); break;
                case int i: sim.SetInputInt(route.TagName, i); break;
                case float f: sim.SetInputFloat(route.TagName, f); break;
            }
        }
        else
        {
            var engine = _engine;
            var identity = engine.RunId;
            _scheduledChange = engine.ScheduleAsync(new(route.TagName, value, op), ct);
            var result = await _scheduledChange.ConfigureAwait(false);
            if (!result.Ok) return result;
            if (identity != _engine.RunId || !engine.IsRunning || Safety.IsFaulted)
            {
                Journal.Record(op.ToString(), $"Đã áp dụng {route.TagName} trước khi phiên RUN dừng.", "Warning");
                return new(false, "Lượt RUN đã dừng sau khi nhận lệnh. Kiểm tra lại trạng thái.");
            }
        }
        Journal.Record(op.ToString(), op == ChangeKind.Release ? route.TagName : $"{route.TagName} = {value}",
            op == ChangeKind.Simulate ? "Info" : "Warning");
        return new(true, null);
    }

    public TraceCapture StartTrace(TraceSettings settings)
    {
        if (!_control.Wait(0)) throw new InvalidOperationException("Runtime đang đổi trạng thái.");
        try
        {
            if (_disposed || _shuttingDown || State != RuntimeState.Running || _manifest == null ||
                settings.RunId != _engine.RunId)
                throw new InvalidOperationException("Hãy kiểm tra lại lượt RUN trước khi ghi tín hiệu.");
            var recorder = new SignalRecorder(settings, _manifest.TagRoutes, _manifest.Revision);
            _engine.StartTrace(recorder);
            Journal.Record("Trace", $"Bắt đầu ghi {settings.Tags.Count} kênh · {settings.Trigger} · {settings.Samples} mẫu.");
            return recorder.Snapshot();
        }
        finally { _control.Release(); }
    }

    public TraceCapture ReadTrace(Guid traceId, bool stop = false)
    {
        var result = _engine.ReadTrace(traceId, stop);
        if (stop) Journal.Record("Trace", $"Dừng ghi tín hiệu · {result.Samples.Count} mẫu.");
        return result;
    }

    internal PanelSnapshot ReadPanel(PanelRequest request, string bootRevision)
    {
        if (request.Filter is not { Length: <= 128 } || request.Page < 0 || request.Page > DeviceRules.MaxTags)
            throw new InvalidDataException("Bộ lọc tín hiệu không hợp lệ.");
        var status = GetStatus();
        var events = request.IncludeEvents ? Journal.Read().Events.Take(100).ToList() : null;
        var cycles = GetCycles(new(request.RunId, request.AfterCycle));
        var devices = GetDeviceStates().Devices;
        List<PanelSignal>? signals = null;
        int count = 0;
        var manifest = _manifest;
        if (status.Revision == bootRevision && manifest?.Revision == bootRevision && !IsTransitioning)
        {
            int skip = request.Page * PanelProtocol.PageSize;
            var names = new List<string>(PanelProtocol.PageSize);
            if (request.Filter.Length == 0)
            {
                count = manifest.TagRoutes.Count;
                for (int i = skip; i < Math.Min(count, skip + PanelProtocol.PageSize); i++)
                    names.Add(manifest.TagRoutes[i].TagName);
            }
            else
            {
                foreach (var route in manifest.TagRoutes)
                {
                    if (!route.TagName.Contains(request.Filter, StringComparison.OrdinalIgnoreCase)) continue;
                    if (count++ >= skip && names.Count < PanelProtocol.PageSize) names.Add(route.TagName);
                }
            }
            var forced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var image = ReadPublishedTags(out var source, names, forced);
            if (image != null && ReferenceEquals(manifest, _manifest) && !IsTransitioning &&
                source == (status.RunId, status.State, status.Revision) && status.Transition == null)
            {
                signals = new(names.Count);
                foreach (string name in names)
                {
                    var value = image.GetValueOrDefault(name);
                    string text = value is null || value is float x && !float.IsFinite(x)
                        ? "—" : ProtocolJson.Serialize(value);
                    signals.Add(new(name, text, forced.Contains(name)));
                }
            }
        }
        return new(status, Store.RootDirectory, devices, signals, count, cycles, events);
    }

    private static bool TryParseValue(TagDataType type, string json, out object value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(json) || json.Length > 128) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var element = doc.RootElement;
            switch (type)
            {
                case TagDataType.Bool when element.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    value = element.GetBoolean(); return true;
                case TagDataType.Int when element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int i):
                    value = i; return true;
                case TagDataType.Real when element.ValueKind == JsonValueKind.Number && element.TryGetSingle(out float f) && float.IsFinite(f):
                    value = f; return true;
                default: return false;
            }
        }
        catch (JsonException) { return false; }
    }

    private static void InitializeImage(IMemoryImage image, IEnumerable<TagRoute> tags)
    {
        foreach (var tag in tags)
        {
            bool input = tag.Direction == TagDirection.Input;
            switch (tag.DataType)
            {
                case TagDataType.Bool:
                    if (input) image.SetRawInput(tag.TagName, false); else image.SetBool(tag.TagName, false);
                    break;
                case TagDataType.Int:
                    if (input) image.SetRawInput(tag.TagName, 0); else image.SetInt(tag.TagName, 0);
                    break;
                case TagDataType.Real:
                    if (input) image.SetRawInput(tag.TagName, 0f); else image.SetFloat(tag.TagName, 0f);
                    break;
            }
        }
        image.SwapInputBuffers();
        image.SwapOutputBuffers();
    }
}
