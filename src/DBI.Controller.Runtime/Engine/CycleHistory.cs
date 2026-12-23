using System.Diagnostics;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Engine;

/// <summary>
/// Mỗi lần RUN có một vòng đệm riêng. Một luồng scan ghi lại tham chiếu bất biến
/// đã dùng cho Status. Chỉ luồng đọc tạo danh sách mẫu và đổi mốc thời gian.
/// </summary>
internal sealed class CycleHistory(Guid id)
{
    private readonly ScanMetrics?[] _samples = new ScanMetrics?[CycleBatch.Capacity];
    private readonly long _origin = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _utc = DateTimeOffset.UtcNow;
    private long _published;

    internal Guid Id => id;

    internal void Publish(ScanMetrics metrics)
    {
        Volatile.Write(ref _samples[metrics.CycleCount % _samples.Length], metrics);
        Volatile.Write(ref _published, metrics.CycleCount);
    }

    internal CycleBatch Read(CycleRequest request)
    {
        long end = Volatile.Read(ref _published);
        long last = request.RunId == Id ? Math.Clamp(request.AfterCycle, 0, end) : 0;
        long first = Math.Max(last, end - _samples.Length) + 1;
        var result = new List<CycleSample>((int)(end - first + 1));
        for (long cycle = first; cycle <= end; cycle++)
        {
            var sample = Volatile.Read(ref _samples[cycle % _samples.Length]);
            if (sample?.CycleCount != cycle) continue;
            result.Add(new CycleSample(_utc + Stopwatch.GetElapsedTime(_origin, sample.StartedAt), cycle,
                sample.LastScanMs, sample.JitterMs, sample.OverrunCount, sample.MissedCycles));
        }
        return new CycleBatch(Id, result);
    }
}
