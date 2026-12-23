using System;

namespace DBI.Controller.SDK.Primitives;

/// <summary>Trễ tắt. Cạnh xuống bắt đầu đếm, IN trở lại true sẽ hủy lần đếm.</summary>
public class Tof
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
    public Tof(int ptMs = 0) => PtMs = ptMs;

    public void Reset() { _in = Q = false; EtMs = 0; }
    public bool Update(bool inSignal) => Scan(inSignal, null);
    public bool Update(bool inSignal, int deltaTimeMs) => Scan(inSignal, deltaTimeMs);

    private bool Scan(bool inSignal, int? step)
    {
        TimerClock.ValidateStep(step);
        if (inSignal)
        {
            _in = Q = true;
            EtMs = 0;
        }
        else if (_in)
        {
            _in = false;
            _clock.Start();
            Q = PtMs > 0;
        }
        else if (Q)
        {
            EtMs = Math.Min(_clock.Elapsed(step), PtMs);
            Q = EtMs < PtMs;
        }
        return Q;
    }
}
