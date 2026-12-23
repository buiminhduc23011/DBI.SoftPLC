using System;

namespace DBI.Controller.SDK.Primitives;

/// <summary>Đếm cạnh lên, Q báo đạt ngưỡng. Giá trị bão hòa tại Int32.MaxValue.</summary>
public class CounterUp
{
    private readonly RisingEdge _edge = new();
    public int Value { get; private set; }
    public int PresetValue { get; set; }
    public bool Q => Value >= PresetValue;

    public CounterUp(int presetValue = 0) => PresetValue = presetValue;

    public void Update(bool cuSignal, bool reset = false)
    {
        // Vẫn lấy mẫu CU khi Reset để tín hiệu đang giữ không sinh cạnh giả.
        bool rising = _edge.Update(cuSignal);
        if (reset) Value = 0;
        else if (rising && Value < int.MaxValue) Value++;
    }

    public void Reset(bool currentSignal = false) { Value = 0; _edge.Reset(currentSignal); }
}

/// <summary>Nạp giá trị đặt khi LOAD, đếm lùi từng cạnh lên và dừng ở 0.</summary>
public class CounterDown
{
    private readonly RisingEdge _edge = new();
    private int _preset;
    public int Value { get; private set; }
    public int PresetValue
    {
        get => _preset;
        set => _preset = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(PresetValue));
    }
    public bool Q => Value == 0;
    public CounterDown(int presetValue = 0) => PresetValue = presetValue;

    public void Update(bool cdSignal, bool load = false)
    {
        bool rising = _edge.Update(cdSignal);
        if (load) Value = PresetValue;
        else if (rising && Value > 0) Value--;
    }

    public void Reset(bool currentSignal = false) { Value = 0; _edge.Reset(currentSignal); }
}

/// <summary>Đếm hai chiều. Reset ưu tiên trước Load, hai cạnh đồng thời giữ nguyên giá trị.</summary>
public class CounterUpDown
{
    private readonly RisingEdge _up = new();
    private readonly RisingEdge _down = new();
    private int _preset;
    public int Value { get; private set; }
    public int PresetValue
    {
        get => _preset;
        set => _preset = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(PresetValue));
    }
    public bool QU => Value >= PresetValue;
    public bool QD => Value == 0;
    public CounterUpDown(int presetValue = 0) => PresetValue = presetValue;

    public void Update(bool cuSignal, bool cdSignal, bool reset = false, bool load = false)
    {
        bool up = _up.Update(cuSignal);
        bool down = _down.Update(cdSignal);
        if (reset) Value = 0;
        else if (load) Value = PresetValue;
        else if (up != down)
        {
            if (up && Value < int.MaxValue) Value++;
            if (down && Value > 0) Value--;
        }
    }

    public void Reset(bool cuSignal = false, bool cdSignal = false)
    {
        Value = 0;
        _up.Reset(cuSignal);
        _down.Reset(cdSignal);
    }
}
