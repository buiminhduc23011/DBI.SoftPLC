using DBI.Controller.Core.Models;

namespace DBI.Controller.Protocol;

/// <summary>Dữ liệu chỉ đọc dành cho Studio. Không chuyển DLL, mã nguồn, giá trị RETAIN hay cấu hình tùy ý.</summary>
public sealed record DeploymentInfo(CommandTarget Target, string AssemblyHash,
    IReadOnlyList<DeploymentDevice> Devices, IReadOnlyList<TagRoute> Routes)
{
    public static DeploymentInfo Create(CommandTarget target, string assemblyHash,
        IEnumerable<DeviceSpec> devices, IEnumerable<TagRoute> routes) =>
        new(target, assemblyHash, devices.Select(DeploymentDevice.From).ToArray(),
            routes.Select(t => t.Direction == TagDirection.Memory ? t with { Address = "", Device = "" } : t).ToArray());
}

public sealed record DeploymentDevice(string Name, string Driver, string Endpoint)
{
    public static DeploymentDevice From(DeviceSpec device)
    {
        string type = DeviceRules.CanonicalType(device.DriverType);
        string ip = device.Get("ip");
        string endpoint = type switch
        {
            "Siemens" => $"{ip} · Rack {device.GetInt("rack", 0)} / Slot {device.GetInt("slot", 1)}",
            "Omron" => $"{ip}:{device.GetInt("port", 9600)}",
            "MitsubishiFX5U" or "KeyenceKV8000" => $"{ip}:{device.GetInt("port", 0)}",
            "Delta.PLC" or "Modbus" or "FactoryIO" =>
                $"{ip}:{device.GetInt("port", 502)} · ID {device.GetInt("slaveId", 1)}",
            _ => ""
        };
        return new(device.Name, type, endpoint);
    }
}
