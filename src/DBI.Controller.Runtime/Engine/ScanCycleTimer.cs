using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DBI.Controller.Runtime.Engine;

/// <summary>
/// Chờ theo đồng hồ đơn điệu của luồng quét. Chờ được ngắt ngay bằng STOP.
/// Timer Windows độ phân giải cao được cấp một lần cho cả lượt RUN.
/// </summary>
internal sealed class ScanCycleTimer : IDisposable
{
    private readonly ManualResetEventSlim _stop;
    private readonly NativeTimer? _timer;
    private readonly WaitHandle[]? _waits;
    private static readonly long SpinMargin = Math.Max(1L, Stopwatch.Frequency * 600 / 1_000_000);

    public ScanCycleTimer(ManualResetEventSlim stop)
    {
        _stop = stop;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134)) return;
        var handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, HighResolution, Synchronize | TimerModifyState);
        if (handle.IsInvalid) { handle.Dispose(); return; }
        _timer = new NativeTimer(handle);
        _waits = [stop.WaitHandle, _timer];
    }

    public void WaitUntil(long target)
    {
        long left = target - Stopwatch.GetTimestamp();
        if (left > SpinMargin)
        {
            if (_timer is not null)
            {
                // Thời gian tương đối là số âm tính theo đơn vị 100 ns. Timer chỉ kích một lần.
                long due = -Math.Max(1, (left - SpinMargin) * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
                if (!SetWaitableTimerEx(_timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                if (WaitHandle.WaitAny(_waits!) == 0) return;
            }
            else
            {
                int remaining = (int)(left * 1000 / Stopwatch.Frequency) - 2;
                if (remaining > 0 && _stop.Wait(remaining)) return;
            }
        }
        while (!_stop.IsSet && Stopwatch.GetTimestamp() < target) Thread.SpinWait(24);
    }

    public void Dispose() => _timer?.Dispose();

    private sealed class NativeTimer : WaitHandle
    {
        public NativeTimer(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private const uint HighResolution = 2;
    private const uint Synchronize = 0x00100000;
    private const uint TimerModifyState = 2;

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimerEx(SafeWaitHandle timer, ref long dueTime, int period,
        IntPtr callback, IntPtr argument, IntPtr wakeContext, uint tolerableDelay);
}
