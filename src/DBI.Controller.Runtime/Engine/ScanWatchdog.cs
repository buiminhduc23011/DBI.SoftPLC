using System.Diagnostics;

namespace DBI.Controller.Runtime.Engine;

/// <summary>
/// Hai hạn độc lập dùng chung một đồng hồ đơn điệu. Khi luồng quét ngủ chờ chu kỳ,
/// supervisor canh thời điểm bắt đầu kế tiếp. Khi đang quét, canh thời gian xử lý.
/// </summary>
internal readonly struct ScanWatchdog(int periodMs, int budgetMs, int sensitivity)
{
    internal long Interval { get; } = Stopwatch.Frequency * periodMs / 1000;
    internal long Budget { get; } = Stopwatch.Frequency * budgetMs / 1000;
    internal long ExecutionLimit => Budget * sensitivity;
    internal long StartLimit => Math.Max(ExecutionLimit, 2 * Interval);

    internal void CheckStart(long lastStart, long now)
    {
        if (now - lastStart > StartLimit)
            throw new TimeoutException($"Watchdog · next scan cycle did not start after {Stopwatch.GetElapsedTime(lastStart, now).TotalMilliseconds:F2} ms. "
                + $"Limit: {Math.Max((long)budgetMs * sensitivity, 2L * periodMs)} ms.");
    }

    internal void CheckExecution(long elapsed, int priorOverBudget)
    {
        if (elapsed > ExecutionLimit || elapsed > Budget && priorOverBudget + 1 >= sensitivity)
            throw new TimeoutException($"Watchdog · scan cycle {1000d * elapsed / Stopwatch.Frequency:F2} ms exceeded budget {budgetMs} ms (sensitivity {sensitivity}).");
    }
}
