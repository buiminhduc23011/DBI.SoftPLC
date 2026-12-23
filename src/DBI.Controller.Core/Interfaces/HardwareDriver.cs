using DBI.Controller.Core.Models;

namespace DBI.Controller.Core.Interfaces;

/// <summary>Runtime phục vụ driver phần cứng trên luồng I/O riêng.</summary>
public interface IHardwareDriver : IDriver { }

public abstract class HardwareDriver<TClient>(string driverId, string type) : IHardwareDriver
    where TClient : class, IDisposable
{
    private TClient? _client;
    private volatile ConnectionState _state;
    private volatile string? _error;
    private IReadOnlyList<TagRoute>? _routes;
    private (TagRoute Route, DeviceAddress Address)[] _mapped = [];

    public string DriverId { get; } = driverId;
    public ConnectionState State => _state;
    public string? LastError { get => _error; protected set => _error = value; }

    protected abstract TClient CreateClient();
    protected abstract void Connect(TClient client);
    protected abstract void Read(TClient client, IMemoryImage memory, TagRoute tag, DeviceAddress address);
    protected abstract void Write(TClient client, IMemoryImage memory, TagRoute tag, DeviceAddress address);

    public Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_state == ConnectionState.Connected) return Task.CompletedTask;
        _state = ConnectionState.Connecting;
        try
        {
            _client?.Dispose();
            _client = CreateClient();
            Connect(_client);
            cancellationToken.ThrowIfCancellationRequested();
            LastError = null;
            _state = ConnectionState.Connected;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _state = ConnectionState.Faulted;
            _client?.Dispose();
            _client = null;
            throw;
        }
        return Task.CompletedTask;
    }

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var client = _client;
        _client = null;
        _state = ConnectionState.Disconnected;
        client?.Dispose();
        return Task.CompletedTask;
    }

    public Task ReadInputsAsync(IMemoryImage memoryImage, IReadOnlyList<TagRoute> routes,
        CancellationToken cancellationToken = default) => Exchange(memoryImage, routes, TagDirection.Input, cancellationToken);

    public Task WriteOutputsAsync(IMemoryImage memoryImage, IReadOnlyList<TagRoute> routes,
        CancellationToken cancellationToken = default) => Exchange(memoryImage, routes, TagDirection.Output, cancellationToken);

    private Task Exchange(IMemoryImage memory, IReadOnlyList<TagRoute> routes, TagDirection direction, CancellationToken ct)
    {
        if (_client is null) throw new IOException($"'{DriverId}' is not connected.");
        if (!ReferenceEquals(_routes, routes))
        {
            _mapped = routes.Select(tag =>
            {
                if (!DeviceRules.TryAddress(type, tag, out var parsed, out var error))
                    throw new InvalidDataException(error);
                return (tag, parsed);
            }).ToArray();
            _routes = routes;
        }

        foreach (var (tag, address) in _mapped)
        {
            if (tag.Direction != direction) continue;
            ct.ThrowIfCancellationRequested();
            try
            {
                if (direction == TagDirection.Input) Read(_client, memory, tag, address);
                else Write(_client, memory, tag, address);
            }
            catch (Exception ex)
            {
                LastError = $"{DriverId} · {tag.TagName} ({tag.Address}) · {ex.Message}";
                _state = ConnectionState.Faulted;
                throw new IOException(LastError, ex);
            }
        }
        return Task.CompletedTask;
    }

    protected static float Finite(float value) => float.IsFinite(value) ? value :
        throw new InvalidDataException("Real value must be finite.");
}
