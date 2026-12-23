using DBI.Controller.Core.Models;
using DBI.Controller.Runtime.Drivers;

namespace DBI.Controller.Tests;

public sealed class OutputOwnershipTests
{
    private static DeviceSpec Device(string name, string driver, string ip) =>
        new(name, driver, new() { ["ip"] = ip });

    private static TagRoute Output(string name) => new(name + "Y", TagDataType.Bool, TagDirection.Output, name, "Coil:0");

    [Theory]
    [InlineData("ModbusTCP", "10.0.0.1", "MB/10.0.0.1/502/1")]
    [InlineData("DBI.Controller.Driver.Delta", "10.0.0.1", "MB/10.0.0.1/502/1")]
    [InlineData("Factory I/O", "10.0.0.2", "MB/10.0.0.2/502/1")]
    [InlineData("OmronFINS", "10.0.0.3", "FINS/10.0.0.3/9600")]
    [InlineData("S7", "10.0.0.4", "S7/10.0.0.4/0/1")]
    [InlineData("Simulation", "", null)]
    public void ResolvesPhysicalEndpointAndDefaults(string driver, string ip, string? expected) =>
        Assert.Equal(expected, DeviceRules.OutputEndpoint(Device("A", driver, ip)));

    [Fact]
    public void DetectsAliasesAndReleasesPartialAcquisition()
    {
        var a = Device("A", "Modbus", "192.0.2.70");
        var b = Device("B", "DeltaPLC", "192.0.2.71");
        var other = Device("Station", "Factory I/O", "192.0.2.71");
        other.Settings["PORT"] = "00502";
        other.Settings["slaveID"] = "01";
        using var held = OutputOwnership.Acquire([b], [Output("B")]);
        Assert.Throws<OutputBusyException>(() =>
            OutputOwnership.Acquire([a, other], [Output("A"), Output("Station")]));
        using var unaffected = OutputOwnership.Acquire([a], [Output("A")]);
        using var read = OutputOwnership.Acquire([other], [Output("Station") with { Direction = TagDirection.Input }]);
        other.Settings["slaveID"] = "02";
        using var separate = OutputOwnership.Acquire([other], [Output("Station")]);
    }

    [Theory]
    [InlineData("MitsubishiFX5U")]
    [InlineData("KeyenceKV8000")]
    public void SameOwnerCanUseMultipleWritersToOneDevice(string type)
    {
        var a = Device("A", type, "192.0.2.80");
        a.Settings["port"] = "5001";
        var b = a with { Name = "B" };
        using var owner = OutputOwnership.Acquire([a, b], [Output("A"), Output("B") with { Address = "Y1" }]);
        Assert.Throws<OutputBusyException>(() => OutputOwnership.Acquire([a], [Output("A")]));
        var another = b with { Settings = new(b.Settings) { ["port"] = "5002" } };
        using var active = OutputOwnership.Acquire([another], [Output("B")]);
    }
}
