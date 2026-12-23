using System.Diagnostics;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;

namespace DBI.Controller.Runtime.Drivers;

public class DriverManager(TagRoutingTable? routingTable = null)
{
    private readonly object _gate = new();
    private volatile IDriver[] _drivers = [];
    private volatile Dictionary<IDriver, DeviceIoWorker> _workers = new();
    private volatile Dictionary<IDriver, LocalIoStatistics> _local = new();
    private volatile Task? _flush;
    private volatile bool _stopping;
    public int IoTimeoutMs { get; set; } = 1000;
    public TagRoutingTable RoutingTable { get; } = routingTable ?? new TagRoutingTable();
    public IReadOnlyList<IDriver> Drivers => _drivers;
    public bool IoStopped => _workers.Values.All(w => w.Completion.IsCompleted) && _flush?.IsCompleted != false;

    // Dispose RuntimeHost có thể xảy ra giữa một lần xả quá hạn. Giữ khóa
    // ghi cho đến khi worker cuối cùng đã đóng client, kể cả khi ACK bị lỗi.
    internal async Task ReleaseAfterIoStoppedAsync(OutputOwnership owner)
    {
        var pending = _workers.Values.Select(w => w.Completion).ToList();
        if (_flush is { } flush) pending.Add(flush);
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception) { /* StopOutputsAsync already reported the error; wait for all workers to exit. */ }
        finally { owner.Dispose(); }
    }

    public void RegisterDriver(IDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        _drivers = [.. _drivers, driver];
    }

    public void ClearDrivers()
    {
        if (!IoStopped) throw new InvalidOperationException("Drivers are still exchanging I/O.");
        _drivers = [];
        _workers = new();
        _local = new();
        _flush = null;
    }

    public async Task ConnectAllAsync(CancellationToken cancellationToken = default)
    {
        if (!IoStopped) throw new InvalidOperationException("Wait for I/O workers to stop before reconnecting.");
        _stopping = false;
        _flush = null;
        _workers = new();
        _local = _drivers.Where(d => d is not IHardwareDriver).ToDictionary(d => d, _ => new LocalIoStatistics());
        foreach (var driver in _drivers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (driver is IHardwareDriver) continue;
            if (driver.State != ConnectionState.Connected)
                await driver.ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (driver.State != ConnectionState.Connected)
                throw new IOException($"Unable to connect to '{driver.DriverId}' · {driver.LastError}");
        }

        _workers = _drivers.OfType<IHardwareDriver>()
            .ToDictionary(d => (IDriver)d, d => new DeviceIoWorker(d, RoutesFor(d), IoTimeoutMs));
        try
        {
            await Task.WhenAll(_workers.Values.Select(w => w.StartAsync(cancellationToken))).ConfigureAwait(false);
        }
        catch
        {
            foreach (var worker in _workers.Values) worker.RequestStop();
            throw;
        }
    }

    public async Task ReadInputsAsync(IMemoryImage memoryImage, CancellationToken cancellationToken = default)
    {
        foreach (var driver in _drivers)
        {
            if (_stopping) return;
            if (_workers.TryGetValue(driver, out var worker)) worker.ReadInputs(memoryImage);
            else
            {
                long start = Stopwatch.GetTimestamp();
                await driver.ReadInputsAsync(memoryImage, RoutesFor(driver), cancellationToken).ConfigureAwait(false);
                if (_local.TryGetValue(driver, out var local)) local.Publish(start);
            }
        }
    }

    public async Task WriteOutputsAsync(IMemoryImage memoryImage, CancellationToken cancellationToken = default)
    {
        foreach (var driver in _drivers)
        {
            if (_stopping) return;
            if (_workers.TryGetValue(driver, out var worker)) worker.PublishOutputs(memoryImage);
            else
            {
                await driver.WriteOutputsAsync(memoryImage, RoutesFor(driver), cancellationToken).ConfigureAwait(false);
                if (_stopping)
                    await driver.WriteOutputsAsync(new MemorySnapshot(), RoutesFor(driver), CancellationToken.None)
                        .ConfigureAwait(false);
            }
        }
    }

    /// <summary>Thử xả mọi thiết bị dù một thiết bị đã lỗi. Không dùng token của client.</summary>
    public Task StopOutputsAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            _flush ??= FlushAllAsync();
            return _flush.WaitAsync(TimeSpan.FromMilliseconds(Math.Clamp(IoTimeoutMs + 1000, 2000, 10000)));
        }
    }

    private async Task FlushAllAsync()
    {
        foreach (var worker in _workers.Values) worker.RequestStop();
        var operations = _workers.Values.Select(w => w.Completion).ToList();
        var zeros = new MemorySnapshot();
        foreach (var driver in _drivers)
        {
            if (driver is IHardwareDriver || driver.State == ConnectionState.Disconnected) continue;
            try { operations.Add(driver.WriteOutputsAsync(zeros, RoutesFor(driver), CancellationToken.None)); }
            catch (Exception ex) { operations.Add(Task.FromException(ex)); }
        }
        var all = Task.WhenAll(operations);
        try { await all.ConfigureAwait(false); }
        catch
        {
            var failures = all.Exception?.Flatten().InnerExceptions.Select(e => e.Message) ?? ["I/O canceled."];
            throw new IOException(string.Join(" · ", failures));
        }
    }

    // Chỉ gọi sau khi xả thành công. Không lẫn lỗi trao đổi với thiếu ACK gửi output về 0.
    internal void VerifyStoppedIo()
    {
        var errors = _workers.Where(p => p.Value.Failure != null)
            .Select(p => $"{p.Key.DriverId} · {p.Value.Failure!.Message}").ToArray();
        if (errors.Length > 0)
            throw new IOException($"I/O error during stop · {string.Join(" · ", errors)}");
    }

    public async Task DisconnectAllAsync(CancellationToken cancellationToken = default)
    {
        if (!IoStopped) throw new InvalidOperationException("I/O workers have not stopped.");
        foreach (var driver in _drivers)
        {
            if (driver.State == ConnectionState.Disconnected) continue;
            try { await driver.DisconnectAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) { Console.Error.WriteLine($"[disconnect] {driver.DriverId} · {ex.Message}"); }
        }
        _workers = new();
        _local = new();
        _flush = null;
    }

    public IReadOnlyList<DeviceStateSnapshot> GetDeviceStates() =>
        _drivers.Select(d => _workers.TryGetValue(d, out var worker) ? worker.GetState()
            : _local.TryGetValue(d, out var local) ? local.Read(d, _stopping)
            : new DeviceStateSnapshot(d.DriverId, d.State, d.LastError)).ToList();

    // Một người ghi (luồng quét) và các trình đọc IPC. Không chạy phép tính thống kê trên luồng quét.
    private sealed class LocalIoStatistics
    {
        private long _version;
        private long _start;
        private long _completed;

        internal void Publish(long start)
        {
            Interlocked.Increment(ref _version);
            _start = start;
            _completed = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _version);
        }

        internal DeviceStateSnapshot Read(IDriver driver, bool stopping)
        {
            long first = Volatile.Read(ref _version);
            long start = Volatile.Read(ref _start);
            long completed = Volatile.Read(ref _completed);
            if (first == 0 || (first & 1) != 0 || first != Volatile.Read(ref _version))
                return new(driver.DriverId, driver.State, driver.LastError, Exchanges: first / 2);
            return new(driver.DriverId, driver.State, driver.LastError,
                stopping ? null : Stopwatch.GetElapsedTime(completed).TotalMilliseconds, first / 2,
                Stopwatch.GetElapsedTime(start, completed).TotalMilliseconds);
        }
    }

    private IReadOnlyList<TagRoute> RoutesFor(IDriver driver) => RoutingTable.GetRoutesForDevice(driver.DriverId);
}

public record DeviceStateSnapshot(string DriverId, ConnectionState State, string? LastError,
    double? AgeMs = null, long Exchanges = 0, double? DurationMs = null);
