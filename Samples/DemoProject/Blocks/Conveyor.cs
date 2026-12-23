using DBI.Controller.SDK.IO;
using DBI.Controller.SDK.Primitives;

namespace UserProgram;

public sealed class Conveyor
{
    private readonly RisingEdge _part = new();
    private readonly RisingEdge _start = new();
    private bool _enabled;

    public void Initialize(IOContainer io)
    {
        // Yêu cầu cạnh lên mới sau khi chuyển STOP → RUN.
        _enabled = false;
        _start.Update(io.StartButton);
        _part.Update(io.SensorPart);
    }

    public void Scan(IOContainer io)
    {
        bool start = _start.Update(io.StartButton);
        bool newPart = _part.Update(io.SensorPart);
        if (io.StopButton) _enabled = false;
        else if (start) _enabled = true;

        io.ClampDown = _enabled && io.SensorPart;
        io.ConveyorRun = _enabled && !io.ClampDown;
        io.SpeedPercent = io.ConveyorRun ? 65.5f : 0f;
        if (_enabled && newPart && io.CycleCount < int.MaxValue)
            io.CycleCount++;
    }
}
