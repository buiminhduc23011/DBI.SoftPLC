using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Drivers.Core;
using DBI.Drivers.Keyence;
using DBI.Drivers.Mitsubishi;

namespace DBI.Controller.Driver.Registers;

/// <summary>Chuyển tag SoftPLC sang API thanh ghi của DBI.Drivers. Mỗi thiết bị có một worker I/O.</summary>
public sealed class RegisterDriverAdapter : IHardwareDriver
{
    private readonly string _type;
    private readonly PlcConnectionOptions _connection;
    private IPlcClient? _client;
    private volatile ConnectionState _state;
    private volatile string? _error;
    private IReadOnlyList<TagRoute>? _routes;
    private PlcTagRequest[][] _reads = [];
    private PlcTagRequest[] _writes = [];

    private RegisterDriverAdapter(DeviceSpec spec)
    {
        if (DeviceRules.ValidateDevice(spec) is string reason) throw new ArgumentException(reason, nameof(spec));
        DriverId = spec.Name;
        _type = DeviceRules.CanonicalType(spec.DriverType);
        if (_type is not ("MitsubishiFX5U" or "KeyenceKV8000"))
            throw new ArgumentException("Invalid register driver type.", nameof(spec));
        _connection = new(spec.Get("ip"), spec.GetInt("port", 0))
        {
            ConnectTimeout = TimeSpan.FromSeconds(3),
            TransactionTimeout = TimeSpan.FromSeconds(1),
            ReadRetries = 0
        };
    }

    public static RegisterDriverAdapter FromSpec(DeviceSpec spec) => new(spec);
    public string DriverId { get; }
    public ConnectionState State => _state;
    public string? LastError => _error;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_state == ConnectionState.Connected) return;
        _state = ConnectionState.Connecting;
        try
        {
            await DisposeClientAsync().ConfigureAwait(false);
            _client = _type == "MitsubishiFX5U"
                ? new MitsubishiClient(new MitsubishiOptions(_connection) { Model = MitsubishiModel.Fx5U })
                : new KeyenceHostLinkClient(KeyenceModel.Kv8000BuiltIn, _connection);
            await _client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _error = null;
            _state = ConnectionState.Connected;
        }
        catch (Exception ex)
        {
            Fault(ex);
            await DisposeClientAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _state = ConnectionState.Disconnected;
        return DisposeClientAsync();
    }

    private async Task DisposeClientAsync()
    {
        var client = _client;
        _client = null;
        if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
    }

    public async Task ReadInputsAsync(IMemoryImage memoryImage, IReadOnlyList<TagRoute> routes,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = Prepare(routes, cancellationToken);
            if (_reads.Length == 0) return;
            // Hủy một giao dịch TCP đang dở sẽ đóng socket. Cho phép hoàn tất lượt đọc
            // hiện tại để còn có thể ghi 0 khi STOP. Không bắt đầu lô mới sau yêu cầu dừng.
            using var drain = new CancellationTokenSource();
            using var registration = cancellationToken.UnsafeRegister(
                static state => ((CancellationTokenSource)state!).CancelAfter(250), drain);
            foreach (var batch in _reads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reply = await client.ReadManyAsync(batch, drain.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (reply.Results.Count != batch.Length)
                    throw new IOException($"{DriverId} · missing register read response.");
                for (int i = 0; i < batch.Length; i++)
                {
                    var tag = batch[i];
                    var result = reply.Results[i];
                    if (result.Id != tag.Id || !result.IsGood)
                        throw new IOException($"{tag.Id} ({tag.Address}) · {result.Quality} · {result.Error?.Message ?? "Invalid read response."}");
                    // Worker chỉ công bố ảnh đầu vào sau khi toàn bộ lượt đọc thành công.
                    switch (tag.DataType, result.Value)
                    {
                        case (PlcDataType.Bool, bool bit): memoryImage.SetRawInput(tag.Id, bit); break;
                        case (PlcDataType.Int32, int n): memoryImage.SetRawInput(tag.Id, n); break;
                        case (PlcDataType.Float32, float f) when float.IsFinite(f): memoryImage.SetRawInput(tag.Id, f); break;
                        default: throw new IOException($"{tag.Id} ({tag.Address}) · invalid response type or value.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { Fault(ex); throw; }
    }

    public async Task WriteOutputsAsync(IMemoryImage memoryImage, IReadOnlyList<TagRoute> routes,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var client = Prepare(routes, cancellationToken);
            foreach (var tag in _writes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Chờ ACK của lệnh đã gửi (tối đa TransactionTimeout), kể cả khi STOP.
                // Không gửi lệnh tiếp theo khi STOP hoặc thử lại khi mất ACK.
                var write = tag.DataType switch
                {
                    PlcDataType.Bool => client.WriteAsync(tag, memoryImage.GetRawOutputBool(tag.Id), CancellationToken.None),
                    PlcDataType.Int32 => client.WriteAsync(tag, memoryImage.GetRawOutputInt(tag.Id), CancellationToken.None),
                    PlcDataType.Float32 when memoryImage.GetRawOutputFloat(tag.Id) is float f && float.IsFinite(f) =>
                        client.WriteAsync(tag, f, CancellationToken.None),
                    _ => throw new InvalidDataException($"{tag.Id} ({tag.Address}) · invalid Output value.")
                };
                var result = await write.ConfigureAwait(false);
                if (result.Id != tag.Id || !result.IsSuccess)
                    throw new IOException($"{tag.Id} ({tag.Address}) · {result.Outcome} · {result.Error?.Message ?? "Write not acknowledged."}");
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { Fault(ex); throw; }
    }

    private IPlcClient Prepare(IReadOnlyList<TagRoute> routes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var client = _client ?? throw new IOException($"'{DriverId}' is not connected.");
        if (ReferenceEquals(_routes, routes)) return client;

        var inputs = new List<PlcTagRequest>();
        var outputs = new List<PlcTagRequest>();
        foreach (var tag in routes)
        {
            if (tag.Direction == TagDirection.Memory) continue;
            if (tag.Direction is not (TagDirection.Input or TagDirection.Output) ||
                !StringComparer.OrdinalIgnoreCase.Equals(tag.Device, DriverId))
                throw new InvalidDataException($"Tag '{tag.TagName}' is not mapped to device '{DriverId}'.");
            if (!DeviceRules.TryAddress(_type, tag, out _, out string reason)) throw new InvalidDataException(reason);
            var dataType = tag.DataType switch
            {
                TagDataType.Bool => PlcDataType.Bool,
                TagDataType.Int => PlcDataType.Int32,
                TagDataType.Real => PlcDataType.Float32,
                _ => throw new InvalidDataException($"Invalid data type for '{tag.TagName}'.")
            };
            var request = new PlcTagRequest(tag.TagName, tag.Address.Trim().ToUpperInvariant(), dataType,
                ByteOrder: dataType == PlcDataType.Bool ? ByteOrder.Device : ByteOrder.LittleEndian,
                WordOrder: dataType == PlcDataType.Bool ? WordOrder.Device : WordOrder.LowFirst);
            (tag.Direction == TagDirection.Input ? inputs : outputs).Add(request);
        }
        // RegisterPlanner giới hạn 256 lệnh, kể cả khi mọi tag nằm rời nhau.
        _reads = inputs.Chunk(256).ToArray();
        _writes = outputs.ToArray();
        _routes = routes;
        return client;
    }

    private void Fault(Exception ex)
    {
        _error = ex.Message;
        _state = ConnectionState.Faulted;
    }
}
