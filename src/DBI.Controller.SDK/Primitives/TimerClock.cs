using System;
using System.Diagnostics;

namespace DBI.Controller.SDK.Primitives;

/// <summary>
/// Mốc đơn điệu dùng khi chạy thật. Có thể cung cấp thời gian bước quét để thử logic
/// từng bước. Không làm tròn thời gian về mili giây ở từng lần gọi khi chạy thật.
/// </summary>
internal struct TimerClock
{
    private long _origin;
    private int _offsetMs;

    internal void Start()
    {
        _origin = Stopwatch.GetTimestamp();
        _offsetMs = 0;
    }

    internal int Elapsed(int? deltaTimeMs)
    {
        if (deltaTimeMs.HasValue)
        {
            _origin = Stopwatch.GetTimestamp();
            _offsetMs = (int)Math.Min(int.MaxValue, (long)_offsetMs + deltaTimeMs.Value);
            return _offsetMs;
        }
        return (int)Math.Min(int.MaxValue, _offsetMs + Stopwatch.GetElapsedTime(_origin).TotalMilliseconds);
    }

    internal static void ValidateStep(int? deltaTimeMs)
    {
        if (deltaTimeMs < 0) throw new ArgumentOutOfRangeException(nameof(deltaTimeMs));
    }
}
