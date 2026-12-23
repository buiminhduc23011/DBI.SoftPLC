using System.Diagnostics;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Protocol;
using DBI.Controller.Runtime.Drivers;
using DBI.Controller.Runtime.Safety;

namespace DBI.Controller.Runtime.Engine;

public sealed record ScanMetrics(long CycleCount, double LastScanMs, double MaxScanMs,
    double JitterMs, double MaxJitterMs, double AverageJitterMs, long OverrunCount = 0, long MissedCycles = 0)
{
    internal long StartedAt { get; init; }
    public static readonly ScanMetrics Empty = new(0, 0, 0, 0, 0, 0);
}

/// <summary>Chu kỳ có deadline tuyệt đối. Watchdog chạy độc lập với Execute của người dùng.</summary>
public sealed class ScanEngine(IMemoryImage memory, DriverManager drivers, SafetyCatchManager safety)
{
    private readonly ManualResetEventSlim _stop = new(false);
    private IControllerProgramContract? _program;
    private volatile bool _isRunning;
    private Thread? _engineThread;
    private Thread? _supervisor;
    private ScanMetrics _metrics = ScanMetrics.Empty;
    private long _deadline;
    private long _runRequestedAt;
    private ScanWatchdog _watchdog;
    // Đổi cả khi nạp lại cùng revision ở STOP để từ chối lệnh từ cửa sổ cũ.
    private volatile CycleHistory _history = new(Guid.NewGuid());
    public Guid RunId => _history.Id;
    public CycleBatch GetCycles(CycleRequest request) => _history.Read(request);
    private long _imageVersion;
    private ScanChange? _pending;
    private volatile SignalRecorder? _recorder;

    internal void StartTrace(SignalRecorder recorder)
    {
        if (!_isRunning || safety.IsFaulted) throw new InvalidOperationException("Chưa RUN.");
        if (_recorder is { Finished: false }) throw new InvalidOperationException("Đang ghi tín hiệu. Dừng lần ghi trước.");
        _recorder = recorder;
        if (!_isRunning || safety.IsFaulted) recorder.Stop();
    }

    internal TraceCapture ReadTrace(Guid traceId, bool stop)
    {
        var recorder = _recorder ?? throw new InvalidOperationException("Chưa có bản ghi tín hiệu.");
        if ((stop || traceId != Guid.Empty) && traceId != recorder.Id)
            throw new InvalidOperationException("Đã có bản ghi tín hiệu khác.");
        if (stop) recorder.Stop();
        return recorder.Snapshot();
    }

    internal Task<WriteTagResponse> ScheduleAsync(ScanChange change, CancellationToken ct)
    {
        if (!_isRunning || safety.IsFaulted || ct.IsCancellationRequested)
            return Task.FromResult(new WriteTagResponse(false, "Chương trình đã dừng hoặc lệnh bị hủy."));
        if (Interlocked.CompareExchange(ref _pending, change, null) != null)
            return Task.FromResult(new WriteTagResponse(false, "Đang chờ lệnh trước ở đầu chu kỳ."));
        // STOP có thể đến giữa lần đọc _isRunning và lúc đăng ký.
        if (!_isRunning || safety.IsFaulted) RejectPending();
        return WaitForChangeAsync(change, ct);
    }

    private async Task<WriteTagResponse> WaitForChangeAsync(ScanChange change, CancellationToken ct)
    {
        try
        {
            return await change.Completion.WaitAsync(TimeSpan.FromMilliseconds(ScanIntervalMs + 5000), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            if (Interlocked.CompareExchange(ref _pending, null, change) == change)
                change.Reject("Đã hủy lệnh chưa được vòng quét tiếp nhận.");
            // Nếu vòng quét đã nhận, trả đúng kết quả áp dụng.
            return await change.Completion.ConfigureAwait(false);
        }
    }

    private void RejectPending() => Interlocked.Exchange(ref _pending, null)?.Reject("Runtime đã dừng trước khi áp dụng lệnh.");

    // Lẻ từ lúc đổi ảnh input đến khi đã chốt output. Monitoring bỏ qua một mẫu
    // khi có cạnh tranh, không bao giờ buộc scan đợi luồng IPC.
    public long ImageVersion => Volatile.Read(ref _imageVersion);

    public int ScanIntervalMs { get; set; } = 20;
    public int WatchdogMs { get; set; } = 100;
    public int WatchdogSensitivity { get; set; } = 3;
    public ScanMetrics Metrics => Volatile.Read(ref _metrics);
    public bool IsRunning => _isRunning;
    public bool IsAlive => _engineThread?.IsAlive == true || _supervisor?.IsAlive == true;

    public void SetProgram(IControllerProgramContract? program)
    {
        if (IsAlive) throw new InvalidOperationException("Luồng quét cũ vẫn chưa dừng.");
        _program = program;
    }

    public void ResetMetrics() => Volatile.Write(ref _metrics, ScanMetrics.Empty);

    public void Start()
    {
        if (_isRunning) return;
        if (IsAlive || safety.IsFaulted) throw new InvalidOperationException("Chưa thể khởi động lại sau lỗi.");
        if (_program is null) throw new InvalidOperationException("Chưa thiết lập ControllerProgram cho ScanEngine.");
        if (ScanIntervalMs <= 0 || WatchdogMs <= 0 || WatchdogSensitivity <= 0)
            throw new InvalidOperationException("Tham số chu kỳ hoặc watchdog không hợp lệ.");
        ResetMetrics();
        _history = new CycleHistory(Guid.NewGuid());
        _stop.Reset();
        _isRunning = true;
        _watchdog = new(ScanIntervalMs, WatchdogMs, WatchdogSensitivity);
        _runRequestedAt = Stopwatch.GetTimestamp();
        Volatile.Write(ref _deadline, _runRequestedAt + _watchdog.StartLimit);
        _engineThread = new Thread(RunLoop)
        {
            Name = "DBI_SoftPLC_ScanEngine", Priority = ThreadPriority.Highest, IsBackground = true
        };
        _supervisor = new Thread(Supervise)
        {
            Name = "DBI_SoftPLC_Watchdog", Priority = ThreadPriority.AboveNormal, IsBackground = true
        };
        _supervisor.Start();
        _engineThread.Start();
    }

    public void RequestStop()
    {
        _isRunning = false;
        RejectPending();
        _stop.Set();
    }

    public void Stop()
    {
        RequestStop();
        if (_engineThread?.Join(TimeSpan.FromSeconds(2)) == false ||
            _supervisor?.Join(TimeSpan.FromSeconds(2)) == false)
            throw new TimeoutException("Luồng quét hoặc watchdog chưa thoát. Không được chạy thêm luồng mới.");
    }

    private void Supervise()
    {
        int periodMs = Math.Clamp(WatchdogMs / 4, 1, 25);
        while (!_stop.Wait(periodMs))
        {
            long deadline = Volatile.Read(ref _deadline);
            if (deadline == 0 || Stopwatch.GetTimestamp() <= deadline) continue;
            if (deadline == Volatile.Read(ref _deadline) && _isRunning)
            {
                Trip(new TimeoutException("Watchdog · luồng quét không bắt đầu hoặc hoàn tất trong thời hạn cho phép."));
                return;
            }
        }
    }

    private void Trip(Exception ex)
    {
        RequestStop();
        safety.HandleUnhandledExceptionAsync(ex, memory, drivers).GetAwaiter().GetResult();
    }

    private void RunLoop()
    {
        try
        {
            using var timerScope = new HighResolutionTimerScope();
            using var timer = new ScanCycleTimer(_stop);
            var watchdog = _watchdog;
            long interval = watchdog.Interval;
            long next = Stopwatch.GetTimestamp();
            long previous = 0;
            int consecutive = 0;
            double jitterSum = 0;
            var metrics = ScanMetrics.Empty;

            while (_isRunning && !safety.IsFaulted)
            {
                long start = Stopwatch.GetTimestamp();
                // Nếu Windows tạm dừng cả hai luồng, scan có thể thức trước supervisor.
                // Kiểm tra hạn cũ trước khi ghi hạn mới hoặc dùng bất kỳ dữ liệu I/O nào.
                watchdog.CheckStart(previous == 0 ? _runRequestedAt : previous, start);
                Volatile.Write(ref _deadline, start + watchdog.ExecutionLimit);

                drivers.ReadInputsAsync(memory).GetAwaiter().GetResult();
                if (!_isRunning || safety.IsFaulted) break;
                watchdog.CheckExecution(Stopwatch.GetTimestamp() - start, consecutive);
                Interlocked.Increment(ref _imageVersion);
                memory.SwapInputBuffers();
                // Không sửa process image giữa Execute, kể cả khi cả Studio và Panel đang mở.
                if (Interlocked.Exchange(ref _pending, null) is { } change)
                {
                    if (!_isRunning || safety.IsFaulted)
                    {
                        change.Reject("Runtime đã dừng trước khi áp dụng lệnh.");
                        break;
                    }
                    change.Apply(memory);
                }
                if (!_isRunning || safety.IsFaulted) break;
                _program!.Execute();

                // Kiểm tra trước khi công bố output, kể cả khi supervisor chưa được OS đánh thức.
                if (!_isRunning || safety.IsFaulted) break;
                watchdog.CheckExecution(Stopwatch.GetTimestamp() - start, consecutive);

                memory.SwapOutputBuffers();
                // Một bảng tag lớn cũng có thể dùng hết phần thời gian còn lại.
                if (!_isRunning || safety.IsFaulted) break;
                _recorder?.Record(memory, metrics.CycleCount + 1, start);
                watchdog.CheckExecution(Stopwatch.GetTimestamp() - start, consecutive);
                if (!_isRunning || safety.IsFaulted) break;
                Interlocked.Increment(ref _imageVersion);
                drivers.WriteOutputsAsync(memory).GetAwaiter().GetResult();
                long finish = Stopwatch.GetTimestamp();
                long elapsed = finish - start;
                watchdog.CheckExecution(elapsed, consecutive);
                consecutive = elapsed > watchdog.Budget ? consecutive + 1 : 0;

                double duration = Milliseconds(elapsed);
                double jitter = previous == 0 ? 0 : Milliseconds(Math.Abs(start - previous - interval));
                jitterSum += jitter;
                previous = start;
                next += interval;
                long skipped = finish <= next ? 0 : 1 + (finish - next - 1) / interval;
                next += skipped * interval;

                metrics = new ScanMetrics(metrics.CycleCount + 1, duration, Math.Max(metrics.MaxScanMs, duration),
                    jitter, Math.Max(metrics.MaxJitterMs, jitter),
                    metrics.CycleCount == 0 ? 0 : jitterSum / metrics.CycleCount,
                    metrics.OverrunCount + (elapsed > interval ? 1 : 0), metrics.MissedCycles + skipped) { StartedAt = start };
                Volatile.Write(ref _metrics, metrics);
                _history.Publish(metrics);
                Volatile.Write(ref _deadline, start + watchdog.StartLimit);
                timer.WaitUntil(next);
            }
        }
        catch (Exception ex)
        {
            Trip(ex);
        }
        finally
        {
            RequestStop();
            _recorder?.Stop();
            if (memory is IForceLayer layer) layer.ClearAllForces();
            if (safety.IsFaulted)
            {
                // Execute có thể trở về sau khi watchdog đã ngắt I/O.
                memory.ClearAllOutputs();
                memory.SwapOutputBuffers();
            }
            if ((ImageVersion & 1) != 0) Interlocked.Increment(ref _imageVersion);
        }
    }

    private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;
}
