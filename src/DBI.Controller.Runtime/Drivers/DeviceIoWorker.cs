using System.Diagnostics;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;

namespace DBI.Controller.Runtime.Drivers;

/// <summary>
/// Mỗi client thiết bị thuộc một worker duy nhất. Luồng scan chỉ trao đổi ảnh I/O
/// hoàn chỉnh. Không giữ khóa trong khi chờ mạng. Bỏ qua ảnh cũ nếu mạng chậm hơn scan.
/// </summary>
internal sealed class DeviceIoWorker(IHardwareDriver driver, IReadOnlyList<TagRoute> routes, int timeoutMs)
{
    private readonly object _gate = new();
    private readonly MemorySnapshot _exchange = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TagRoute[] _inputs = routes.Where(t => t.Direction == TagDirection.Input).ToArray();
    private readonly TagRoute[] _outputs = routes.Where(t => t.Direction == TagDirection.Output).ToArray();

    private long _completedAt;
    private long _exchanges;
    private double _durationMs;
    private volatile Exception? _failure;
    private bool _stopping;
    private bool _armed;

    public Task Completion { get; private set; } = Task.CompletedTask;

    public Task StartAsync(CancellationToken ct)
    {
        Completion = Task.Factory.StartNew(Run, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return AwaitReadyAsync(ct);
    }

    private async Task AwaitReadyAsync(CancellationToken ct)
    {
        int deadline = Math.Min(timeoutMs, 10000);
        try { await _ready.Task.WaitAsync(TimeSpan.FromMilliseconds(deadline), ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            RequestStop();
            throw new TimeoutException($"'{driver.DriverId}' did not connect or provide initial data within {deadline} ms.");
        }
    }

    private void Run()
    {
        try
        {
            if (driver.State != ConnectionState.Connected)
                driver.ConnectAsync(_stop.Token).GetAwaiter().GetResult();
            _stop.Token.ThrowIfCancellationRequested();
            if (driver.State != ConnectionState.Connected)
                throw new IOException($"Unable to connect to '{driver.DriverId}' · {driver.LastError}");
            // Chỉ đọc để nạp ảnh đầu tiên. Chưa được ghi nếu thiết bị khác không sẵn sàng.
            Exchange(write: false);
            _ready.TrySetResult();
            while (_signal.WaitOne() && !_stop.IsCancellationRequested)
                Exchange(write: true);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            _ready.TrySetCanceled();
        }
        catch (Exception ex)
        {
            _failure = ex;
            _ready.TrySetException(ex);
        }
        finally
        {
            // Ghi tuần tự trên chính luồng sở hữu socket. Cấm một lần ghi cũ hoàn tất sau flush.
            lock (_gate) _stopping = true;
            try
            {
                if (_armed) FlushOutputs();
            }
            catch (Exception ex)
            {
                if (_failure is not { } previous)
                {
                    _failure = ex;
                    throw;
                }
                var both = new IOException($"{previous.Message} · {ex.Message}", new AggregateException(previous, ex));
                _failure = both;
                throw both;
            }
            finally
            {
                try { driver.DisconnectAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) { _failure ??= ex; }
                _signal.Dispose();
                _stop.Dispose();
            }
        }
    }

    private void Exchange(bool write)
    {
        long start = Stopwatch.GetTimestamp();
        if (write)
        {
            lock (_gate)
            {
                if (_stopping) return;
                _exchange.SwapOutputBuffers();
                _armed = true;
            }
            driver.WriteOutputsAsync(_exchange, routes, _stop.Token).GetAwaiter().GetResult();
        }
        driver.ReadInputsAsync(_exchange, routes, _stop.Token).GetAwaiter().GetResult();
        lock (_gate)
        {
            _exchange.SwapInputBuffers();
            _completedAt = Stopwatch.GetTimestamp();
            _durationMs = Stopwatch.GetElapsedTime(start, _completedAt).TotalMilliseconds;
            _exchanges++;
        }
    }

    public void ReadInputs(IMemoryImage destination)
    {
        lock (_gate)
        {
            if (_failure is { } failure) throw new IOException($"'{driver.DriverId}' · {failure.Message}", failure);
            if (_stopping) return;
            if (_completedAt == 0 || Stopwatch.GetElapsedTime(_completedAt).TotalMilliseconds > timeoutMs)
                throw new TimeoutException($"Data from '{driver.DriverId}' timed out after {timeoutMs} ms.");
            foreach (var tag in _inputs)
            {
                string name = tag.TagName;
                switch (tag.DataType)
                {
                    case TagDataType.Bool: destination.SetRawInput(name, _exchange.GetBool(name)); break;
                    case TagDataType.Int: destination.SetRawInput(name, _exchange.GetInt(name)); break;
                    case TagDataType.Real: destination.SetRawInput(name, _exchange.GetFloat(name)); break;
                }
            }
        }
    }

    public void PublishOutputs(IMemoryImage source)
    {
        lock (_gate)
        {
            if (_stopping) return;
            foreach (var tag in _outputs)
            {
                string name = tag.TagName;
                switch (tag.DataType)
                {
                    case TagDataType.Bool: _exchange.SetBool(name, source.GetRawOutputBool(name)); break;
                    case TagDataType.Int: _exchange.SetInt(name, source.GetRawOutputInt(name)); break;
                    case TagDataType.Real: _exchange.SetFloat(name, source.GetRawOutputFloat(name)); break;
                }
            }
            _signal.Set();
        }
    }

    public void RequestStop()
    {
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            // Callback hủy của DLL chạy ngoài luồng yêu cầu dừng.
            _ = _stop.CancelAsync();
            _signal.Set();
        }
    }

    // Sau khi Completion kết thúc, xả được output không đồng nghĩa lượt I/O trước đó thành công.
    public Exception? Failure => _failure;

    public DeviceStateSnapshot GetState()
    {
        lock (_gate)
            return new(driver.DriverId, _failure is null ? driver.State : ConnectionState.Faulted,
                _failure?.Message ?? driver.LastError,
                _completedAt == 0 || _stopping ? null : Stopwatch.GetElapsedTime(_completedAt).TotalMilliseconds,
                _exchanges, _completedAt == 0 ? null : _durationMs);
    }

    private void FlushOutputs()
    {
        _exchange.ClearAllOutputs();
        List<string> failed = [];
        foreach (var tag in _outputs)
        {
            try { driver.WriteOutputsAsync(_exchange, [tag]).GetAwaiter().GetResult(); }
            catch (Exception ex) { failed.Add($"{tag.TagName} · {ex.Message}"); }
        }
        if (failed.Count != 0)
            throw new IOException($"Could not confirm outputs reset to 0 on '{driver.DriverId}' · {string.Join(", ", failed)}");
    }
}
