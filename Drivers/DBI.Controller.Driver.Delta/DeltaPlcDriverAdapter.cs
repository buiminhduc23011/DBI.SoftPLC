using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Drivers.Delta.PLC;

namespace DBI.Controller.Driver.Delta;

public sealed class DeltaPlcDriverAdapter(
    string driverId = "DELTA_PLC_DRIVER", string ipAddress = "192.168.1.5", int port = 502, byte slaveId = 1)
    : HardwareDriver<DeltaClient>(driverId, "Delta.PLC")
{
    public const string DriverTypeId = "DBI.Controller.Driver.Delta";
    public string IpAddress { get; set; } = ipAddress;
    public int Port { get; set; } = port;
    public byte SlaveId { get; set; } = slaveId;

    public static DeltaPlcDriverAdapter FromSpec(DeviceSpec spec) => new(
        spec.Name, spec.Get("ip", "192.168.1.5"), spec.GetInt("port", 502), checked((byte)spec.GetInt("slaveId", 1)));

    protected override DeltaClient CreateClient() => new(IpAddress, Port, DeltaConnectionType.TcpDVP, SlaveId);
    protected override void Connect(DeltaClient client) => client.Connect();

    protected override void Read(DeltaClient client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        int index = address.Offset;
        switch (address.Area)
        {
            case "X": memory.SetRawInput(tag.TagName, client.ReadX(index, 1)[0]); break;
            case "Y": memory.SetRawInput(tag.TagName, client.ReadY(index, 1)[0]); break;
            case "M": memory.SetRawInput(tag.TagName, client.ReadM(index, 1)[0]); break;
            case "D" when tag.DataType == TagDataType.Int: memory.SetRawInput(tag.TagName, client.ReadDInt(index)); break;
            case "D": memory.SetRawInput(tag.TagName, Finite(client.ReadFloat(index))); break;
            default: throw new InvalidDataException(tag.Address);
        }
    }

    protected override void Write(DeltaClient client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        int index = address.Offset;
        switch (address.Area)
        {
            case "Y": client.WriteY(index, [memory.GetRawOutputBool(tag.TagName)]); break;
            case "M": client.WriteM(index, [memory.GetRawOutputBool(tag.TagName)]); break;
            case "D" when tag.DataType == TagDataType.Int: client.WriteDInt(index, memory.GetRawOutputInt(tag.TagName)); break;
            case "D": client.WriteFloat(index, Finite(memory.GetRawOutputFloat(tag.TagName))); break;
            default: throw new InvalidDataException(tag.Address);
        }
    }

    public bool TryParseAddress(TagRoute route, out char area, out int address)
    {
        bool ok = DeviceRules.TryAddress(DriverTypeId, route, out var parsed, out var error);
        LastError = ok ? null : error;
        area = ok ? parsed.Area[0] : '\0';
        address = parsed.Offset;
        return ok;
    }
}
