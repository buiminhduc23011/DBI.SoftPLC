using System;

namespace DBI.Controller.SDK.Primitives;

/// <summary>Trễ bật. IN về false xóa thời gian và Q ngay trong lần gọi này.</summary>
public class Ton
{
    private TimerClock _clock;
    private int _ptMs;
    public int PtMs
    {
        get => _ptMs;
        set => _ptMs = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(PtMs));
    }
    public int EtMs { get; private set; }
    public bool Q { get; private set; }
    private bool _in;
    public bool In { get => _in; set => Update(value); }
    public Ton(int ptMs = 0) => PtMs = ptMs;

    public void Reset() { _in = Q = false; EtMs = 0; }
    public bool Update(bool inSignal) => Scan(inSignal, null);

    /// <summary>Bước mô phỏng. Cạnh lên bắt đầu ở ET = 0, cộng delta từ lần gọi kế tiếp.</summary>
    public bool Update(bool inSignal, int deltaTimeMs) => Scan(inSignal, deltaTimeMs);

    private bool Scan(bool inSignal, int? step)
    {
        TimerClock.ValidateStep(step);
        if (!inSignal) { Reset(); return false; }
        if (!_in)
        {
            _in = true;
            _clock.Start();
            EtMs = 0;
        }
        else EtMs = Math.Min(_clock.Elapsed(step), PtMs);
        return Q = EtMs >= PtMs;
    }
}
