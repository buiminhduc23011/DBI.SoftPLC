using DBI.Controller.SDK;

namespace UserProgram;

// Mẫu dành cho thiết bị Simulation. Dùng tab Mô phỏng để đổi tín hiệu và bảng Watch "Conveyor" để theo dõi.
public sealed class Main : ControllerProgram
{
    private readonly Conveyor _station = new();

    public override void OnStart() => _station.Initialize(IO);

    public override void Execute()
    {
        _station.Scan(IO);
    }
}
