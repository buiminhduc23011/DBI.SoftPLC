using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Drivers.Siemens;

namespace DBI.Controller.Driver.Siemens;

/// <summary>Client S7 của DBI.Drivers.Siemens, kết nối theo Rack/Slot.</summary>
public sealed class SiemensDriverAdapter(PlcConfig config) : HardwareDriver<SiemensS7Client>(config.Name, "Siemens")
{
    public const string DriverTypeId = "DBI.Controller.Driver.Siemens";

    public static SiemensDriverAdapter FromSpec(DeviceSpec device) => new(new PlcConfig
    {
        Name = device.Name, Ip = device.Get("ip", "192.168.1.20"),
        Rack = checked((short)device.GetInt("rack", 0)), Slot = checked((short)device.GetInt("slot", 1)),
        UseTsapConnection = false
    });

    protected override SiemensS7Client CreateClient() => new(config);
    protected override void Connect(SiemensS7Client client) => client.Connect();

    private static PlcTag Map(TagRoute tag, DeviceAddress address) => new()
    {
        Name = tag.TagName, Address = tag.Address.Trim().ToUpperInvariant(),
        DataType = tag.DataType switch
        {
            TagDataType.Bool => "bool",
            TagDataType.Real => "real",
            _ => address.Width == 16 ? "int16" : "int32"
        }
    };

    protected override void Read(SiemensS7Client client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        var value = client.ReadValue(Map(tag, address)) ?? throw new IOException("S7 returned a null value.");
        switch (tag.DataType)
        {
            case TagDataType.Bool: memory.SetRawInput(tag.TagName, (bool)value); break;
            case TagDataType.Int: memory.SetRawInput(tag.TagName, Convert.ToInt32(value)); break;
            case TagDataType.Real: memory.SetRawInput(tag.TagName, Finite(Convert.ToSingle(value))); break;
        }
    }

    protected override void Write(SiemensS7Client client, IMemoryImage memory, TagRoute tag, DeviceAddress address)
    {
        object value = tag.DataType switch
        {
            TagDataType.Bool => memory.GetRawOutputBool(tag.TagName),
            TagDataType.Real => Finite(memory.GetRawOutputFloat(tag.TagName)),
            _ when address.Width == 16 => checked((short)memory.GetRawOutputInt(tag.TagName)),
            _ => memory.GetRawOutputInt(tag.TagName)
        };
        client.WriteValue(Map(tag, address), value);
    }
}
