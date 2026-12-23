using DBI.Controller.Core.Interfaces;
using DBI.Controller.Runtime.Drivers;

namespace DBI.Controller.Runtime.Safety;

public sealed record FaultEvent(string Message, string? StackTrace, DateTimeOffset OccurredAt);

public sealed class SafetyCatchManager
{
    private int _faulted;
    private volatile FaultEvent? _fault;
    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
    public Exception? LastException { get; private set; }
    public FaultEvent? LastFault => _fault;
    internal event EventHandler<FaultEvent>? FaultDetected;
    public event EventHandler<FaultEvent>? FaultOccurred;
    public event EventHandler? ClearForcesRequested;
    public bool WriteToConsole { get; set; } = true;

    public async Task HandleUnhandledExceptionAsync(Exception ex, IMemoryImage memoryImage, DriverManager driverManager)
    {
        if (Interlocked.CompareExchange(ref _faulted, 1, 0) != 0) return;
        LastException = ex;
        var fault = new FaultEvent($"{ex.GetType().Name} · {ex.Message}", ex.StackTrace, DateTimeOffset.UtcNow);
        _fault = fault;

        // Xóa trực tiếp, kể cả khi không có subscriber. Không để ngoại lệ từ UI cản việc ngắt I/O.
        if (memoryImage is IForceLayer layer) layer.ClearAllForces();
        SafeInvoke(() => ClearForcesRequested?.Invoke(this, EventArgs.Empty));
        memoryImage.ClearAllOutputs();
        memoryImage.SwapOutputBuffers();
        var flush = driverManager.StopOutputsAsync();
        SafeInvoke(() => FaultDetected?.Invoke(this, fault));
        try
        {
            await flush.ConfigureAwait(false);
        }
        catch (Exception io)
        {
            _fault = fault = fault with { Message = $"{fault.Message} · Không xác nhận được trạng thái output: {io.Message}" };
        }
        if (WriteToConsole) Console.Error.WriteLine($"[FAULT] {fault.Message}");
        SafeInvoke(() => FaultOccurred?.Invoke(this, fault));
    }

    public void ResetFault()
    {
        LastException = null;
        _fault = null;
        Volatile.Write(ref _faulted, 0);
    }

    private static void SafeInvoke(Action action)
    {
        try { action(); }
        catch (Exception ex) { Console.Error.WriteLine($"[fault callback] {ex.Message}"); }
    }
}
