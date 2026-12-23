using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Drivers.Omron;

namespace DBI.Controller.Driver.Omron;

public sealed class OmronPlcDriverAdapter(
    string driverId = "OMRON_PLC_DRIVER", string ipAddress = "192.168.1.10", int port = 9600)
    : HardwareDriver<OmronClient>(driverId, "Omron")
{
    public const string DriverTypeId = "DBI.Controller.Driver.Omron";
    public string IpAddress { get; set; } = ipAddress;
    public int Port { get; set; } = port;

    public static OmronPlcDriverAdapter FromSpec(DeviceSpec spec) => new(
        spec.Name, spec.Get("ip", "192.168.1.10"), spec.GetInt("port", 9600));

    protected override OmronClient CreateClient() => new(IpAddress, Port);
    protected override void Connect(OmronClient client) => client.Connect();

    private static string BitAddress(TagRoute tag, DeviceAddress address) =>
        tag.Address.Trim().ToUpperInvariant() + (address.Bit is null ? ".0" : "");

    protected override void Read(OmronClient client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        switch (tag.DataType)
        {
            case TagDataType.Bool: memory.SetRawInput(tag.TagName, (bool)client.Read(BitAddress(tag, address))); break;
            case TagDataType.Int: memory.SetRawInput(tag.TagName, client.ReadDMInt(address.Offset)); break;
            case TagDataType.Real: memory.SetRawInput(tag.TagName, Finite(client.ReadDMFloat(address.Offset))); break;
        }
    }

    protected override void Write(OmronClient client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        switch (tag.DataType)
        {
            case TagDataType.Bool: client.Write(BitAddress(tag, address), memory.GetRawOutputBool(tag.TagName)); break;
            case TagDataType.Int: client.WriteDMInt(address.Offset, memory.GetRawOutputInt(tag.TagName)); break;
            case TagDataType.Real: client.WriteDMFloat(address.Offset, Finite(memory.GetRawOutputFloat(tag.TagName))); break;
        }
    }

    public bool TryParseAddress(TagRoute route, out string area, out int address)
    {
        bool ok = DeviceRules.TryAddress(DriverTypeId, route, out var parsed, out var error);
        LastError = ok ? null : error + " Examples: CIO100, WR5.2, or DM100.";
        area = ok ? (parsed.Area == "HR_BIT" ? "HR" : parsed.Area) : "";
        address = parsed.Offset;
        return ok;
    }
}
