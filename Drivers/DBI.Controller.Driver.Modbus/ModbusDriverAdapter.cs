using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Drivers.Modbus.Comm;
using DBI.Drivers.Modbus.TCP;

namespace DBI.Controller.Driver.Modbus;

public enum ModbusRegisterType { Coil, DiscreteInput, HoldingRegister, InputRegister }

/// <summary>Địa chỉ theo offset 0-based. Int 16-bit có dấu, Real 32-bit word cao trước.</summary>
public class ModbusDriverAdapter(
    string driverId = "MODBUS_DRIVER", string ipAddress = "127.0.0.1", int port = 502, byte slaveId = 1,
    string driverType = "Modbus") : HardwareDriver<ModbusTCPMaster>(driverId, driverType)
{
    public const string DriverTypeId = "DBI.Controller.Driver.Modbus";
    public string IpAddress { get; set; } = ipAddress;
    public int Port { get; set; } = port;
    public byte SlaveId { get; set; } = slaveId;

    public static ModbusDriverAdapter FromSpec(DeviceSpec spec) => new(
        spec.Name, spec.Get("ip", "127.0.0.1"), spec.GetInt("port", 502), checked((byte)spec.GetInt("slaveId", 1)));

    protected override ModbusTCPMaster CreateClient() => new(IpAddress, Port,
        new ModbusConnectionOptions { ConnectTimeoutMs = 3000, ResponseTimeoutMs = 1000, InterFrameDelayMs = 0 });
    protected override void Connect(ModbusTCPMaster client) => client.Connect();

    protected override void Read(ModbusTCPMaster client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        var offset = (ushort)address.Offset;
        if (tag.DataType == TagDataType.Bool)
        {
            var values = address.Area == "Coil" ? client.ReadCoils(SlaveId, offset, 1)
                : client.ReadDiscreteInputs(SlaveId, offset, 1);
            memory.SetRawInput(tag.TagName, values[0]);
            return;
        }

        var words = address.Area == "IR"
            ? client.ReadInputRegisters(SlaveId, offset, (ushort)address.Width)
            : client.ReadHoldingRegisters(SlaveId, offset, (ushort)address.Width);
        if (tag.DataType == TagDataType.Int) memory.SetRawInput(tag.TagName, (int)(short)words[0]);
        else memory.SetRawInput(tag.TagName, Finite(BitConverter.Int32BitsToSingle((words[0] << 16) | words[1])));
    }

    protected override void Write(ModbusTCPMaster client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        var offset = (ushort)address.Offset;
        switch (tag.DataType)
        {
            case TagDataType.Bool:
                client.WriteSingleCoil(SlaveId, offset, memory.GetRawOutputBool(tag.TagName));
                break;
            case TagDataType.Int:
                short value = checked((short)memory.GetRawOutputInt(tag.TagName));
                client.WriteSingleRegister(SlaveId, offset, unchecked((ushort)value));
                break;
            case TagDataType.Real:
                int bits = BitConverter.SingleToInt32Bits(Finite(memory.GetRawOutputFloat(tag.TagName)));
                client.WriteMultipleRegisters(SlaveId, offset, [(ushort)(bits >> 16), (ushort)bits]);
                break;
        }
    }

    public bool TryParseAddress(TagRoute route, out ModbusRegisterType registerType, out ushort address)
    {
        bool ok = DeviceRules.TryRegister("Modbus", route, out string area, out address);
        registerType = area switch
        {
            "DI" => ModbusRegisterType.DiscreteInput,
            "HR" => ModbusRegisterType.HoldingRegister,
            "IR" => ModbusRegisterType.InputRegister,
            _ => ModbusRegisterType.Coil
        };
        LastError = ok ? null : $"Tag '{route.TagName}' requires a Coil, DI, HR, or IR address with offset 0–65535.";
        return ok;
    }
}
