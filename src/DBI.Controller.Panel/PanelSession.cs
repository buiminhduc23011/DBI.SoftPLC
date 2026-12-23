using System.Diagnostics;
using System.IO;
using DBI.Controller.Protocol;

namespace DBI.Controller.Panel;

/// <summary>Phiên cục bộ dành cho cửa sổ vận hành. Không giữ Runtime làm tiến trình con phải thoát theo UI.</summary>
internal sealed class PanelSession(DeploymentBundle bundle, string pipe, string? folder = null, string? dataDirectory = null) : IAsyncDisposable
{
    private NamedPipeTransport? _connection;
    private readonly CancellationTokenSource _closed = new();
    private long _requestId;
    private int _disposed;

    public int? StartedProcessId { get; private set; }
    public string Pipe => pipe;
    public DeploymentBundle Boot => bundle;
    public bool IsConnected => _connection?.IsConnected == true;

    public async Task ConnectAsync(bool launch, bool noAutoStart)
    {
        string directory = folder ?? AppContext.BaseDirectory;
        var runtime = Path.Combine(directory, "DBI.Controller.Runtime.exe");
        if (_connection != null) await _connection.DisposeAsync();
        _connection = null;
        Process? started = null;
        try
        {
            if (launch && !HasRuntime())
            {
                if (!File.Exists(runtime)) throw new FileNotFoundException("Missing DBI.Controller.Runtime.exe. Check the installation.");
                // Giữ nguyên quyền kết nối lại để quan sát và STOP khi Runtime đã chạy.
                var ct = _closed.Token;
                await Task.Run(() => RuntimeInventory.VerifyForLaunch(directory, bundle.Revision, ct), ct);
                ct.ThrowIfCancellationRequested();
                var start = new ProcessStartInfo(runtime)
                {
                    WorkingDirectory = directory,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    ArgumentList = { "--headless", "--pipe", pipe, "--boot", Path.Combine(directory, "boot.dbiplc") }
                };
                if (dataDirectory != null)
                {
                    start.ArgumentList.Add("--data");
                    start.ArgumentList.Add(dataDirectory);
                }
                if (noAutoStart) start.ArgumentList.Add("--no-autostart");
                started = Process.Start(start) ?? throw new IOException("Failed to start Runtime.");
                StartedProcessId = started.Id;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(started != null ? 35 : 8));
            while (true)
            {
                var channel = new NamedPipeTransport(PanelProtocol.Pipe(pipe, bundle.Revision));
                try
                {
                    await channel.ConnectAsync(deadline.Token);
                    var response = await channel.SendAsync(NewRequest(CommandType.Handshake,
                        new HandshakeRequest("DBI.Panel", ProtocolConstants.ProtocolVersion)), deadline.Token);
                    var hello = ProtocolJson.Deserialize<HandshakeResponse>(response.PayloadJson);
                    if (!response.Ok || hello?.ProtocolVersion != ProtocolConstants.ProtocolVersion)
                        throw new InvalidOperationException(response.Error ?? "Incompatible Runtime version.");
                    _connection = channel;
                    break;
                }
                catch (TimeoutException) when (started is { HasExited: false } && !deadline.IsCancellationRequested)
                {
                    await channel.DisposeAsync();
                }
                catch
                {
                    await channel.DisposeAsync();
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        {
            throw new IOException($"Cannot connect to {pipe}. Check that Runtime runs under the same user account, matches the package, and the pipe is not in use.", ex);
        }
        finally { started?.Dispose(); }
    }

    private bool HasRuntime()
    {
        if (!Mutex.TryOpenExisting(ProtocolConstants.RuntimeMutex(pipe), out var marker)) return false;
        marker.Dispose();
        return true;
    }

    public async Task<PanelSnapshot> QueryAsync(PanelRequest query)
    {
        var reply = await SendAsync(CommandType.GetPanelSnapshot, query);
        return ProtocolJson.Deserialize<PanelSnapshot>(reply.PayloadJson) ?? throw new IOException("Missing Runtime status.");
    }

    public Task CommandAsync(CommandType type, PanelAction? action) => SendAsync(type, action);

    public Task ShutdownAsync(StatusResponse stopped) =>
        SendAsync(CommandType.Shutdown, null, CommandTarget.From(stopped));

    private async Task<IpcResponse> SendAsync(CommandType type, object? payload, CommandTarget? target = null)
    {
        var channel = _connection;
        if (channel is not { IsConnected: true }) throw new IOException("Runtime connection lost.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(type == CommandType.GetPanelSnapshot ? 3 : 40));
        var reply = await channel.SendAsync(NewRequest(type, payload) with { Target = target }, timeout.Token);
        if (channel != _connection) throw new IOException("Operator session changed.");
        if (!reply.Ok) throw new InvalidOperationException(reply.Error ?? "Runtime rejected the request.");
        return reply;
    }

    private IpcRequest NewRequest(CommandType type, object? data) =>
        new(Interlocked.Increment(ref _requestId).ToString(), type, data is null ? null : ProtocolJson.Serialize(data));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _closed.CancelAsync();
        if (_connection != null) await _connection.DisposeAsync();
        _closed.Dispose();
    }
}
