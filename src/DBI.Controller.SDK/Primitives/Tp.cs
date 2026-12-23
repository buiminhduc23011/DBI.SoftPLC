using System;

namespace DBI.Controller.SDK.Primitives;

/// <summary>Phát một xung từ cạnh lên. Các cạnh xuất hiện trong xung không kéo dài xung.</summary>
public class Tp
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
    public Tp(int ptMs = 0) => PtMs = ptMs;

    public void Reset() { _in = Q = false; EtMs = 0; }
    public bool Update(bool inSignal) => Scan(inSignal, null);
    public bool Update(bool inSignal, int deltaTimeMs) => Scan(inSignal, deltaTimeMs);

    private bool Scan(bool inSignal, int? step)
    {
        TimerClock.ValidateStep(step);
        if (Q)
        {
            EtMs = Math.Min(_clock.Elapsed(step), PtMs);
            Q = EtMs < PtMs;
        }
        if (inSignal && !_in && !Q)
        {
            _clock.Start();
            Q = PtMs > 0;
            EtMs = 0;
        }
        _in = inSignal;
        return Q;
    }
}
