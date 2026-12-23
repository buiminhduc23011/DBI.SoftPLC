using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;

namespace DBI.Controller.Protocol;

/// <summary>
/// Transport phía client (Studio) qua NamedPipe.
/// </summary>
/// <remarks>
/// Một luồng đọc duy nhất bơm bản tin từ pipe rồi phân loại: có <c>requestId</c> khớp thì hoàn tất
/// <c>TaskCompletionSource</c> đang chờ, còn lại là push đẩy vào hàng đợi. Nhờ vậy nhiều lệnh gửi
/// song song không giẫm chân nhau, và push đến giữa lúc đang chờ response không bị nuốt mất.
/// </remarks>
public sealed class NamedPipeTransport : IIpcTransport
{
    private readonly string _serverName;
    private readonly string _pipeName;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcResponse>> _pending = new();
    private readonly Channel<IpcPush> _pushes = Channel.CreateBounded<IpcPush>(128);
    private volatile string? _closed;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readLoopCts;
    private Task? _readLoop;
    private int _disposed;

    public NamedPipeTransport(string pipeName = ProtocolConstants.DefaultPipeName, string serverName = ".")
    {
        _pipeName = pipeName;
        _serverName = serverName;
    }

    public bool IsConnected => _closed is null && _pipe?.IsConnected == true;

    public event EventHandler<string>? Disconnected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (IsConnected) return;
        if (_pipe is not null) throw new IOException("IPC session is closed; create a new session.");

        var pipe = new NamedPipeClientStream(
            _serverName, _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(5000, cancellationToken).ConfigureAwait(false); }
        catch { pipe.Dispose(); throw; }

        _pipe = pipe;
        _readLoopCts = new CancellationTokenSource();
        _readLoop = Task.Run(() => ReadLoopAsync(_readLoopCts.Token), CancellationToken.None);
    }

    public async Task<IpcResponse> SendAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        var pipe = _pipe ?? throw new InvalidOperationException("Not connected to Runtime.");

        var completion = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(request.RequestId, completion))
            throw new InvalidOperationException("RequestId is already in use.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(request.Type is CommandType.Deploy or CommandType.Rollback
            or CommandType.Start or CommandType.Stop or CommandType.ForceTag or CommandType.WriteTag or CommandType.ReleaseAllForces
            ? TimeSpan.FromSeconds(75) : TimeSpan.FromSeconds(15));
        var token = deadline.Token;

        try
        {
            if (_closed is { } reason) throw new IOException(reason);
            await _writeLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await IpcFraming.WriteMessageAsync(pipe, ProtocolJson.Serialize(request), token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Ghi dang dở gây mất ranh giới frame. Không tái sử dụng kết nối này.
                pipe.Dispose();
                throw;
            }
            finally
            {
                _writeLock.Release();
            }

            return await completion.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Runtime did not respond to {request.Type}. Check Runtime status before retrying.");
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
        }
    }

    public async IAsyncEnumerable<IpcPush> ReceivePushAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var push in _pushes.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            yield return push;
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        string reason = "Connection to Runtime closed.";

        try
        {
            while (!ct.IsCancellationRequested)
            {
                string? json = await IpcFraming.ReadMessageAsync(_pipe!, ct).ConfigureAwait(false);
                if (json is null) break;

                Dispatch(json);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            reason = $"Lost connection to Runtime: {ex.Message}";
        }

        _closed = reason;
        FailPending(reason);
        _pushes.Writer.TryComplete();
        Disconnected?.Invoke(this, reason);
    }

    /// <summary>
    /// Phân loại bản tin đến. Response và push khác nhau ở chỗ response có <c>requestId</c>;
    /// đọc thử trường đó thay vì đoán theo thứ tự đến.
    /// </summary>
    private void Dispatch(string json)
    {
        using var document = JsonDocument.Parse(json);

        if (document.RootElement.TryGetProperty(ProtocolJson.RequestIdProperty, out var requestId) &&
            requestId.ValueKind == JsonValueKind.String)
        {
            var response = ProtocolJson.Deserialize<IpcResponse>(json);
            if (response is { RequestId: "connection", Ok: false })
                throw new IOException(response.Error);
            if (response is not null && _pending.TryRemove(response.RequestId, out var completion))
                completion.TrySetResult(response);

            return;
        }

        var push = ProtocolJson.Deserialize<IpcPush>(json);
        if (push is not null && !_pushes.Writer.TryWrite(push))
            throw new IOException("Monitoring stream overloaded. Resynchronize tag values.");
    }

    private void FailPending(string reason)
    {
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var completion))
                completion.TrySetException(new IOException(reason));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        _closed = "Transport closed.";
        _readLoopCts?.Cancel();

        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* canceled as requested */ }
        }

        FailPending("Transport closed.");
        _pushes.Writer.TryComplete();

        _pipe?.Dispose();
        _readLoopCts?.Dispose();

    }
}
