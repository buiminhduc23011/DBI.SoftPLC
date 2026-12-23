using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services.Devices;

public sealed record DriverSetting(string Key, string Label, string DefaultValue, bool Required = true);

public sealed record DriverDescriptor(
    string DriverType,
    string DisplayName,
    string Description,
    string AddressPlaceholder,
    IReadOnlyList<DriverSetting> Settings);

public static class DriverCatalog
{
    // Khóa setting phải khớp CHÍNH XÁC những gì từng adapter đọc trong FromSpec —
    // adapter là nguồn sự thật, không được đổi chiều ngược lại.
    private static readonly IReadOnlyList<DriverDescriptor> Descriptors = new[]
    {
        new DriverDescriptor("Simulation", "Simulation", "Deterministic in-memory driver", "Sim_0", Array.Empty<DriverSetting>()),
        new DriverDescriptor("Modbus", "Modbus TCP", "Coil, DI, HR, IR · offset từ 0", "HR:0", new[]
        {
            new DriverSetting("ip", "IP Address", "127.0.0.1"), new DriverSetting("port", "Port", "502"),
            new DriverSetting("slaveId", "Slave ID", "1")
        }),
        new DriverDescriptor("Delta.PLC", "Delta PLC", "Delta DVP PLC", "D100", new[]
        {
            new DriverSetting("ip", "IP Address", ""), new DriverSetting("port", "Port", "502"),
            new DriverSetting("slaveId", "Station", "1")
        }),
        new DriverDescriptor("Omron", "Omron PLC", "FINS TCP · CIO, WR, HR và DM", "CIO100", new[]
        {
            new DriverSetting("ip", "IP Address", ""), new DriverSetting("port", "Port", "9600")
        }),
        new DriverDescriptor("Siemens", "Siemens S7", "S7 qua Rack/Slot · DB, M, I, Q, V", "DB1.DBX0.0", new[]
        {
            new DriverSetting("ip", "IP Address", ""),
            new DriverSetting("rack", "Rack", "0"), new DriverSetting("slot", "Slot", "1")
        }),
        new DriverDescriptor("MitsubishiFX5U", "Mitsubishi FX5U", "SLMP TCP 3E binary · X/Y hệ 16 · D, W, R dùng 2 word", "D100", new[]
        {
            new DriverSetting("ip", "Địa chỉ IPv4", ""), new DriverSetting("port", "Cổng SLMP", "")
        }),
        new DriverDescriptor("KeyenceKV8000", "KEYENCE KV-8000", "Host Link TCP · MR, LR, DM, EM · word thấp trước", "DM100", new[]
        {
            new DriverSetting("ip", "Địa chỉ IPv4", ""), new DriverSetting("port", "Cổng Host Link", "")
        }),
        new DriverDescriptor("FactoryIO", "Factory I/O", "Factory I/O Modbus adapter", "Input_0", new[]
        {
            new DriverSetting("ip", "IP Address", "127.0.0.1"), new DriverSetting("port", "Port", "502"),
            new DriverSetting("slaveId", "Slave ID", "1")
        })
    };

    public static IReadOnlyList<DriverDescriptor> All => Descriptors;

    public static DriverDescriptor? Find(string driverType) =>
        Descriptors.FirstOrDefault(d => d.DriverType.Equals(Controller.Core.Models.DeviceRules.CanonicalType(driverType), StringComparison.OrdinalIgnoreCase));

    public static DeviceConfig CreateDefault(string driverType, string name)
    {
        var descriptor = Find(driverType) ?? throw new ArgumentException($"Unknown driver '{driverType}'.", nameof(driverType));
        return new DeviceConfig
        {
            Name = name,
            DriverType = descriptor.DriverType,
            Settings = descriptor.Settings.ToDictionary(s => s.Key, s => s.DefaultValue, StringComparer.OrdinalIgnoreCase)
        };
    }
}
