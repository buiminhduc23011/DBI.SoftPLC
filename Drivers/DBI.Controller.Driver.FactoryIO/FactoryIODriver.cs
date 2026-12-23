using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Controller.Driver.Modbus;
using DBI.Drivers.Modbus.TCP;

namespace DBI.Controller.Driver.FactoryIO;

/// <summary>Factory I/O ở chế độ Modbus TCP Server. Giữ mapping Input_n, Output_n của project cũ.</summary>
public sealed class FactoryIODriver(
    string driverId = "FACTORY_IO_DRIVER", string ipAddress = "127.0.0.1", int port = 502, byte slaveId = 1)
    : ModbusDriverAdapter(driverId, ipAddress, port, slaveId, "FactoryIO")
{
    public new const string DriverTypeId = "DBI.Controller.Driver.FactoryIO";

    public new static FactoryIODriver FromSpec(DeviceSpec spec) => new(
        spec.Name, spec.Get("ip", "127.0.0.1"), spec.GetInt("port", 502), checked((byte)spec.GetInt("slaveId", 1)));

    // Các tín hiệu số đọc từ Discrete Input. Tín hiệu analog đọc từ Holding Register.
    protected override void Read(ModbusTCPMaster client, IMemoryImage memory, TagRoute tag, DeviceAddress address) =>
        base.Read(client, memory, tag, address with { Area = tag.DataType == TagDataType.Bool ? "DI" : "HR" });
}
