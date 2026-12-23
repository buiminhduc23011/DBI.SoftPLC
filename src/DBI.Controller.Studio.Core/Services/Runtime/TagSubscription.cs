namespace DBI.Controller.Studio.Core.Services.Runtime;

/// <summary>Mỗi view sở hữu đúng một lượt đăng ký mỗi tag, kể cả khi chỉnh sửa liên tục.</summary>
internal sealed class TagSubscription : IDisposable
{
    private readonly IRuntimeClient _client;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _desired = new(StringComparer.OrdinalIgnoreCase);
    private int _session;
    private int _lastSession;
    private bool _disposed;

    public TagSubscription(IRuntimeClient client)
    {
        _client = client;
        _client.StateChanged += StateChanged;
    }

    public event Action<string>? Failed;

    public void Set(IEnumerable<string> names)
    {
        if (_disposed) return;
        var next = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_desired.SetEquals(next)) return;
        _desired = next;
        _ = ApplyChangesAsync();
    }

    public bool Contains(string tag) => _desired.Contains(tag);

    private void StateChanged(object? sender, RuntimeClientState state)
    {
        if (state == RuntimeClientState.Connected) _ = ApplyChangesAsync();
        else _session++;
    }

    private async Task ApplyChangesAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_session != _lastSession)
            {
                _active.Clear();
                _lastSession = _session;
            }
            var wanted = _desired;
            var remove = _active.Except(wanted, StringComparer.OrdinalIgnoreCase).ToArray();
            if (remove.Length > 0)
            {
                await _client.UnsubscribeTagsAsync(remove);
                _active.ExceptWith(remove);
            }
            if (_session != _lastSession) return;
            var add = wanted.Except(_active, StringComparer.OrdinalIgnoreCase).ToArray();
            if (add.Length > 0 && (_client.State == RuntimeClientState.Connected || _client is FakeRuntimeClient))
            {
                await _client.SubscribeTagsAsync(add);
                _active.UnionWith(add);
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && _client.State == RuntimeClientState.Connected)
                Failed?.Invoke(ex.Message);
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _client.StateChanged -= StateChanged;
        Set([]);
        _disposed = true;
    }
}
