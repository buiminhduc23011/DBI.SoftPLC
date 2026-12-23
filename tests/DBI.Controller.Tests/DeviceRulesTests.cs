using DBI.Controller.Core.Models;
using DBI.Controller.Driver.Modbus;
using DBI.Controller.Runtime.Drivers;

namespace DBI.Controller.Tests;

public class DeviceRulesTests
{
    [Theory]
    [InlineData("Modbus", "HR:65535", TagDataType.Real)]
    [InlineData("Modbus", "IR:0", TagDataType.Int)]
    [InlineData("Modbus", "DI:0", TagDataType.Bool)]
    [InlineData("Modbus", "HR:999999999999999", TagDataType.Int)]
    [InlineData("Delta.PLC", "X1", TagDataType.Bool)]
    [InlineData("Delta.PLC", "D4999", TagDataType.Int)]
    [InlineData("Omron", "CIO123.16", TagDataType.Bool)]
    [InlineData("Omron", "DM16.1", TagDataType.Real)]
    [InlineData("S7", "DB2.DBW65535", TagDataType.Int)]
    [InlineData("Siemens", "DB1.DBW1", TagDataType.Real)]
    [InlineData("Siemens", "I0.1", TagDataType.Bool)]
    [InlineData("Siemens", "M10.8", TagDataType.Bool)]
    [InlineData("Siemens", "VD2147483647", TagDataType.Real)]
    public void RejectInvalidOutput(string driver, string address, TagDataType type)
    {
        Assert.False(DeviceRules.TryAddress(driver, new("Output", type, TagDirection.Output, "PLC", address),
            out _, out _));
    }

    [Theory]
    [InlineData("Modbus", "HR:12", TagDataType.Real, "ModbusTCP", "13", TagDataType.Int)]
    [InlineData("FactoryIO", "Output_2", TagDataType.Bool, "Modbus", "Coil:2", TagDataType.Bool)]
    [InlineData("Delta", "D0", TagDataType.Real, "Modbus", "HR:4097", TagDataType.Int)]
    [InlineData("Delta", "M1536", TagDataType.Bool, "Modbus", "C:45056", TagDataType.Bool)]
    [InlineData("Delta", "Y2", TagDataType.Bool, "Modbus", "Coil:1282", TagDataType.Bool)]
    [InlineData("Delta", "D22", TagDataType.Int, "Delta.PLC", "D23", TagDataType.Int)]
    [InlineData("Omron", "DM101", TagDataType.Int, "OmronFINS", "DM102", TagDataType.Real)]
    [InlineData("Omron", "CIO2", TagDataType.Bool, "Omron", "CIO2.0", TagDataType.Bool)]
    [InlineData("S7", "DB1.DBD1", TagDataType.Real, "Siemens", "V4.7", TagDataType.Bool)]
    [InlineData("S7", "MW2", TagDataType.Int, "Siemens", "M3.2", TagDataType.Bool)]
    public void OverlapUsesPhysicalEndpointAndFullWidth(string driver, string first, TagDataType a, string secondDriver,
        string second, TagDataType b)
    {
        DeviceSpec[] devices = [new("A", driver, new() { ["ip"] = "127.0.0.1" }),
            new("B", secondDriver, new() { ["IP"] = "127.0.0.1" })];
        TagRoute[] routes = [new("One", a, TagDirection.Output, "A", first), new("Two", b, TagDirection.Output, "B", second)];
        Assert.Contains("overlaps", Assert.Single(DeviceRules.Validate(devices, routes)));
        devices[1].Settings["IP"] = "127.0.0.2";
        Assert.Empty(DeviceRules.Validate(devices, routes));
    }

    [Fact]
    public void FactoryAndValidationAgreeOnCaseAndAliases()
    {
        var spec = new DeviceSpec("Line", "DBI.Controller.Driver.ModbusTCP",
            new() { ["IP"] = "127.0.0.3", ["pORt"] = "1502", ["slaveID"] = "12" });
        Assert.Null(DeviceRules.ValidateDevice(spec));
        var adapter = Assert.IsType<ModbusDriverAdapter>(new DriverFactory().Create(spec));
        Assert.Equal("127.0.0.3", adapter.IpAddress);
        Assert.Equal(1502, adapter.Port);
        Assert.Equal(12, adapter.SlaveId);
        spec.Settings.Add("ip", "192.0.2.1");
        Assert.NotNull(DeviceRules.ValidateDevice(spec));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("127.1")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("localhost")]
    [InlineData("192.168.1.999")]
    public void HardwareRequiresExplicitUnicastIPv4(string? value)
    {
        foreach (string driver in new[] { "Modbus", "Delta", "S7", "Omron", "FactoryIO" })
        {
            var spec = new DeviceSpec("Line", driver, new());
            if (value != null) spec.Settings["ip"] = value;
            Assert.NotNull(DeviceRules.ValidateDevice(spec));
        }
    }
    [Fact]
    public void RejectsUnboundedDeviceThreadsAndWatchTables()
    {
        var devices = Enumerable.Range(0, DeviceRules.MaxDevices + 1)
            .Select(i => new DeviceSpec($"D{i}", "Simulation", new()));
        var tags = Enumerable.Range(0, DeviceRules.MaxTags + 1)
            .Select(i => new TagRoute($"T{i}", TagDataType.Int, TagDirection.Memory, "", ""));
        Assert.Empty(DeviceRules.Validate(devices.Take(DeviceRules.MaxDevices), tags.Take(DeviceRules.MaxTags)));
        Assert.Contains("devices", Assert.Single(DeviceRules.Validate(devices, [])));
        Assert.Contains("tag", Assert.Single(DeviceRules.Validate([], tags)));
    }

    [Theory]
    [InlineData("S7", "DB2.DBW0", true)]
    [InlineData("S7", "VW10", true)]
    [InlineData("Siemens", "MD10", false)]
    [InlineData("ModbusTCP", "HR:0", true)]
    [InlineData("Factory I/O", "Output_0", true)]
    [InlineData("Delta.PLC", "D0", false)]
    [InlineData("Omron", "DM0", false)]
    public void RegisterSizeFollowsAdapter(string driver, string address, bool isInt16)
    {
        var route = new TagRoute("Number", TagDataType.Int, TagDirection.Output, "PLC", address);
        Assert.Equal(isInt16, DeviceRules.IsInt16(driver, route));
    }
}
