using DBI.Controller.SDK.Primitives;

namespace DBI.Controller.Tests;

public sealed class PrimitiveTests
{
    [Fact]
    public void Ton_ZeroDelayAndInterruptedSignalAreHandledAtTheCurrentScan()
    {
        var timer = new Ton();
        Assert.True(timer.Update(true));
        Assert.True(timer.In);
        timer.Reset();
        Assert.False(timer.In);
        timer.PtMs = 60;
        Assert.False(timer.Update(true, 20));
        Assert.Equal(0, timer.EtMs);
        Assert.False(timer.Update(true, 54));
        Assert.Equal(54, timer.EtMs);
        Assert.False(timer.Update(false, 10));
        Assert.Equal(0, timer.EtMs);
        Assert.False(timer.Update(true, 20));
        Assert.False(timer.Update(true, 20));
        Assert.True(timer.Update(true, 40));
        Assert.Equal(60, timer.EtMs);
        Assert.True(timer.Update(true, int.MaxValue));
        Assert.Equal(60, timer.EtMs);
        timer.Reset();
        Assert.False(timer.Q);
        Assert.Equal(0, timer.EtMs);
    }

    [Fact]
    public void Tof_ZeroDelayAndRetriggerCancelTheWait()
    {
        var timer = new Tof();
        Assert.False(timer.Update(false));
        timer.In = true;
        Assert.True(timer.Q);
        Assert.False(timer.Update(false));
        timer.PtMs = 100;
        Assert.True(timer.Update(true));
        Assert.True(timer.Update(false, 20));
        Assert.Equal(0, timer.EtMs);
        Assert.True(timer.Update(false, 99));
        Assert.True(timer.Update(true, 20));
        Assert.Equal(0, timer.EtMs);
        Assert.True(timer.Update(false, 20));
        Assert.False(timer.Update(false, 100));
        Assert.Equal(100, timer.EtMs);
        timer.Reset();
        Assert.Equal(0, timer.EtMs);
        Assert.False(timer.In);
    }

    [Fact]
    public void Tp_NeverExtendsActivePulseOrRetriggersOnHeldInput()
    {
        var pulse = new Tp();
        Assert.False(pulse.Update(true));
        pulse.PtMs = 50;
        Assert.False(pulse.Update(true));
        Assert.False(pulse.Update(false));
        Assert.True(pulse.Update(true, 40));
        Assert.Equal(0, pulse.EtMs);
        Assert.True(pulse.Update(false, 25));
        Assert.True(pulse.Update(true, 24));
        Assert.False(pulse.Update(true, 1));
        Assert.False(pulse.Update(true, 10));
        Assert.Equal(50, pulse.EtMs);
        Assert.False(pulse.Update(false, 1));
        Assert.True(pulse.Update(true, 1));
        Assert.False(pulse.Update(false, 50));
        Assert.Equal(50, pulse.EtMs);
        pulse.Reset();
        Assert.False(pulse.In);
        Assert.Equal(0, pulse.EtMs);
    }

    [Fact]
    public void TimersRejectNegativeTimeBeforeChangingAnyState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Ton(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Tof(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Tp(-1));
        var timer = new Ton(100);
        Assert.Throws<ArgumentOutOfRangeException>(() => timer.Update(true, -1));
        Assert.False(timer.In);
    }

    [Fact]
    public void CTU_SamplesInputWhileResetHeld()
    {
        var counter = new CounterUp(2);
        counter.Update(true, reset: true);
        counter.Update(true);
        Assert.Equal(0, counter.Value);
        counter.Update(false);
        counter.Update(true);
        counter.Update(true);
        Assert.Equal(1, counter.Value);
        Assert.False(counter.Q);
        counter.Update(false);
        counter.Update(true);
        Assert.True(counter.Q);
        counter.Reset(true);
        counter.Update(true);
        Assert.Equal(0, counter.Value);
    }

    [Fact]
    public void CTD_LoadWinsAndRemainingNeverNegative()
    {
        var counter = new CounterDown(2);
        counter.Update(true, load: true);
        counter.Update(true);
        Assert.Equal(2, counter.Value);
        Assert.False(counter.Q);
        counter.Update(false);
        counter.Update(true);
        Assert.Equal(1, counter.Value);
        counter.Update(false);
        counter.Update(true);
        Assert.True(counter.Q);
        counter.Update(false);
        counter.Update(true);
        Assert.Equal(0, counter.Value);
        Assert.Throws<ArgumentOutOfRangeException>(() => counter.PresetValue = -1);
    }

    [Fact]
    public void CTUD_ResetLoadSimultaneousEdgesAndMaximum()
    {
        var counter = new CounterUpDown(3);
        counter.Update(true, true, reset: true, load: true);
        Assert.True(counter.QD);
        counter.Update(false, false, load: true);
        Assert.True(counter.QU);
        counter.Update(true, true);
        Assert.Equal(3, counter.Value);
        counter.Update(false, false);
        counter.Update(false, true);
        Assert.Equal(2, counter.Value);
        Assert.False(counter.QU);
        counter.Update(true, true);
        Assert.Equal(3, counter.Value);
        counter.PresetValue = int.MaxValue;
        counter.Update(false, false, load: true);
        counter.Update(true, false);
        Assert.Equal(int.MaxValue, counter.Value);
        counter.Reset();
        Assert.True(counter.QD);
    }

    [Fact]
    public void LatchesAreExplicitAboutSimultaneousSetAndReset()
    {
        var rs = new ResetDominantLatch();
        var sr = new SetDominantLatch();
        Assert.True(rs.Update(true, false));
        Assert.True(rs.Update(false, false));
        Assert.False(rs.Update(true, true));
        Assert.False(rs.Update(false, false));
        Assert.True(sr.Update(true, true));
        Assert.True(sr.Update(false, false));
        Assert.False(sr.Update(false, true));
        sr.Reset();
        Assert.False(sr.Q);
    }

    [Fact]
    public void EdgesCanBePrimedOnStartWithoutSendingAFalsePulse()
    {
        var rising = new RisingEdge();
        var falling = new FallingEdge();
        rising.Reset(true);
        falling.Reset(false);
        Assert.False(rising.Update(true));
        Assert.False(falling.Update(false));
        Assert.False(rising.Update(false));
        Assert.False(falling.Update(true));
        Assert.True(rising.Update(true));
        Assert.True(falling.Update(false));
    }
}
