using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DBI.Controller.Core.Models;

public readonly record struct DeviceAddress(string Area, int Offset, int Width, int? Bit = null)
{
    // Range in bits for S7/FINS, in coils or 16-bit words for other devices.
    public int Start => Area switch
    {
        "CIO" or "WR" or "HR_BIT" => Offset * 16 + (Bit ?? 0),
        _ when Area.StartsWith("S7/", StringComparison.Ordinal) => Offset * 8 + (Bit ?? 0),
        _ => Offset
    };
}

/// <summary>Kiểm tra cấu hình trước khi chạm phần cứng. Không tải DLL giao thức ở Studio.</summary>
public static partial class DeviceRules
{
    public const int MaxDevices = 64;
    public const int MaxTags = 10_000;
    public const int MaxRetainedTags = 512;

    /// <summary>Chỉ cho phép giá trị đúng độ rộng thanh ghi trước khi ghi hoặc Force.</summary>
    public static bool IsInt16(string driverType, TagRoute route) =>
        route is { DataType: TagDataType.Int, Direction: not TagDirection.Memory } &&
        (CanonicalType(driverType) switch
        {
            "Modbus" or "FactoryIO" => true,
            "Siemens" => TryAddress(driverType, route, out var address, out _) && address.Width == 16,
            _ => false
        });

    public static string CanonicalType(string? name)
    {
        const string prefix = "DBI.Controller.Driver.";
        if (name?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true) name = name[prefix.Length..];
        return name?.ToUpperInvariant() switch
        {
            "SIM" or "SIMULATION" => "Simulation",
            "MODBUS" or "MODBUSTCP" => "Modbus",
            "FACTORYIO" or "FACTORY I/O" => "FactoryIO",
            "DELTA" or "DELTAPLC" or "DELTA.PLC" => "Delta.PLC",
            "OMRON" or "OMRONFINS" => "Omron",
            "SIEMENS" or "S7" or "SIEMENSS7" => "Siemens",
            "MITSUBISHIFX5U" => "MitsubishiFX5U",
            "KEYENCEKV8000" => "KeyenceKV8000",
            _ => name ?? ""
        };
    }

    public static string? ValidateDevice(DeviceSpec device)
    {
        if (device == null || string.IsNullOrWhiteSpace(device.Name) || device.Name.Length > 128 ||
            device.Name.Trim() != device.Name || device.Name.Any(char.IsControl))
            return "A valid device name without leading or trailing spaces is required.";
        if (string.IsNullOrWhiteSpace(device.DriverType) || device.Settings is null)
            return $"Device '{device.Name}' is missing a driver or settings.";
        if (device.Settings.Count > 64 || device.Settings.Any(pair => string.IsNullOrWhiteSpace(pair.Key) ||
                pair.Key.Length > 128 || pair.Value == null || pair.Value.Length > 4096) ||
            device.Settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != device.Settings.Count)
            return $"Device '{device.Name}' has duplicate or invalid settings.";
        var type = CanonicalType(device.DriverType);
        if (type is "Simulation") return null;
        if (type is not ("Modbus" or "Omron" or "Delta.PLC" or "FactoryIO" or "Siemens" or "MitsubishiFX5U" or "KeyenceKV8000")) return null;

        string[] allowed = type switch
        {
            "Siemens" => ["ip", "rack", "slot"],
            "Omron" or "MitsubishiFX5U" or "KeyenceKV8000" => ["ip", "port"],
            _ => ["ip", "port", "slaveId"]
        };
        var settings = new Dictionary<string, string>(device.Settings, StringComparer.OrdinalIgnoreCase);
        foreach (var key in settings.Keys)
            if (!allowed.Contains(key, StringComparer.OrdinalIgnoreCase))
                return $"Device '{device.Name}' has an unsupported setting '{key}'.";
        bool Range(string key, int min, int max) => !settings.TryGetValue(key, out string? raw)
            || (!raw.Contains('\0') && int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n >= min && n <= max);
        if (!settings.TryGetValue("ip", out string? ip) || !IPAddress.TryParse(ip, out var parsed) ||
            parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || parsed.ToString() != ip ||
            parsed.GetAddressBytes()[0] is 0 or >= 224)
            return $"Device '{device.Name}' requires an IPv4 address.";
        if (type == "Siemens")
        {
            if (!Range("rack", 0, 7) || !Range("slot", 0, 31))
                return $"'{device.Name}' requires Rack 0–7 and Slot 0–31.";
        }
        else if (type is "MitsubishiFX5U" or "KeyenceKV8000")
        {
            if (!settings.ContainsKey("port") || !Range("port", 1, 65535))
                return $"'{device.Name}' requires a TCP port configured on the PLC (1–65535).";
        }
        else if (!Range("port", 1, 65535) || (type != "Omron" && !Range("slaveId", 0, 255)))
            return $"'{device.Name}' requires Port 1–65535 and Slave ID 0–255.";
        return null;
    }

    public static IEnumerable<string> Validate(IEnumerable<DeviceSpec> devices, IEnumerable<TagRoute> routes)
    {
        var byName = new Dictionary<string, DeviceSpec>(StringComparer.OrdinalIgnoreCase);
        int deviceCount = 0, tagCount = 0, retained = 0;
        foreach (var device in devices)
        {
            if (++deviceCount > MaxDevices) { yield return $"Each Runtime supports at most {MaxDevices} devices."; yield break; }
            if (device is null) { yield return "Device entry is null."; continue; }
            if (ValidateDevice(device) is { } error) { yield return error; continue; }
            if (!byName.TryAdd(device.Name, device)) yield return $"Duplicate device name '{device.Name}'.";
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outputs = new Dictionary<(string Device, string Area, int Position), string>();
        foreach (var tag in routes)
        {
            if (++tagCount > MaxTags) { yield return $"Each Runtime supports at most {MaxTags} tags."; yield break; }
            if (tag is null || string.IsNullOrWhiteSpace(tag.TagName) || tag.TagName.Length > 128 ||
                tag.TagName != tag.TagName.Trim() || tag.TagName.Any(char.IsControl) || !Enum.IsDefined(tag.Direction)
                || !Enum.IsDefined(tag.DataType))
            {
                yield return "Tag is missing a name, or has an invalid data type or I/O direction.";
                continue;
            }
            if (!names.Add(tag.TagName)) yield return $"Duplicate tag name '{tag.TagName}'.";
            if (tag.Retain)
            {
                if (tag.Direction != TagDirection.Memory || !string.IsNullOrEmpty(tag.Device) || !string.IsNullOrEmpty(tag.Address))
                    yield return $"RETAIN is only allowed on Memory tags without a device address · {tag.TagName}.";
                if (++retained > MaxRetainedTags)
                {
                    yield return $"Each Runtime supports at most {MaxRetainedTags} RETAIN tags.";
                    yield break;
                }
            }
            if (tag.Direction == TagDirection.Memory) continue;
            if (string.IsNullOrWhiteSpace(tag.Device) || !byName.TryGetValue(tag.Device, out var device))
            {
                yield return $"Tag '{tag.TagName}' does not reference a configured device.";
                continue;
            }
            if (!TryAddress(device.DriverType, tag, out var address, out var message))
            {
                yield return message;
                continue;
            }
            if (tag.Direction != TagDirection.Output || address.Width == 0) continue;
            var (endpoint, area, start) = PhysicalOutput(device, address);
            for (int i = start; i < start + address.Width; i++)
            {
                var key = (endpoint, area, i);
                if (!outputs.TryAdd(key, tag.TagName))
                {
                    yield return $"Output '{tag.TagName}' overlaps address '{tag.Address}' with '{outputs[key]}' on '{device.Name}'.";
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Danh tính đích ghi sau khi đã kiểm tra cấu hình. Dùng chung cho kiểm tra chồng
    /// địa chỉ và khóa ghi giữa các Runtime. Thiết bị chỉ mô phỏng không có đích vật lý.
    /// </summary>
    public static string? OutputEndpoint(DeviceSpec device)
    {
        string ip = device.Get("ip");
        string type = CanonicalType(device.DriverType);
        return type switch
        {
            "Siemens" => FormattableString.Invariant($"S7/{ip}/{device.GetInt("rack", 0)}/{device.GetInt("slot", 1)}"),
            "MitsubishiFX5U" or "KeyenceKV8000" => FormattableString.Invariant($"{type}/{ip}/{device.GetInt("port", 0)}"),
            "Omron" => FormattableString.Invariant($"FINS/{ip}/{device.GetInt("port", 9600)}"),
            // Delta DVP, Factory I/O và Modbus có thể cùng trỏ tới một Slave.
            "Modbus" or "Delta.PLC" or "FactoryIO" =>
                FormattableString.Invariant($"MB/{ip}/{device.GetInt("port", 502)}/{device.GetInt("slaveId", 1)}"),
            _ => null
        };
    }

    private static (string Endpoint, string Area, int Start) PhysicalOutput(DeviceSpec device, DeviceAddress address)
    {
        string bus = OutputEndpoint(device) ?? device.Name;
        if (CanonicalType(device.DriverType) != "Delta.PLC") return (bus, address.Area, address.Start);
        return address.Area switch
        {
            "D" => (bus, "HR", 0x1000 + address.Offset),
            "Y" => (bus, "Coil", 0x0500 + address.Offset),
            "M" when address.Offset < 1536 => (bus, "Coil", 0x0800 + address.Offset),
            "M" => (bus, "Coil", 0xB000 + address.Offset - 1536),
            _ => throw new InvalidDataException("Invalid Delta write area.")
        };
    }

    public static bool TryAddress(string driverType, TagRoute tag, out DeviceAddress address, out string error)
    {
        var raw = tag.Address?.Trim().ToUpperInvariant() ?? "";
        var type = CanonicalType(driverType);
        bool output = tag.Direction == TagDirection.Output;
        bool bit = tag.DataType == TagDataType.Bool;
        bool real = tag.DataType == TagDataType.Real;
        address = default;
        error = $"Tag '{tag.TagName}' ({tag.Direction} {tag.DataType}) cannot use address '{tag.Address}' on {type}.";
        if (raw.Length is 0 or > 128 || raw.Contains('\0')) return false;

        switch (type)
        {
            case "Modbus":
            case "FactoryIO":
                if (!TryRegister(type, tag, out var area, out var offset)) return false;
                if ((area is "Coil" or "DI") != bit || (output && area is "DI" or "IR")) return false;
                if (real && offset == ushort.MaxValue) return false;
                address = new(area, offset, real ? 2 : 1);
                return true;
            case "Delta.PLC":
                if (!TryNumber(raw[1..], out var delta)) return false;
                if (raw[0] switch
                    {
                        'X' => !bit || output || delta > 255,
                        'Y' => !bit || delta > 255,
                        'M' => !bit || delta > 4095,
                        'D' => bit || delta > 4998,
                        _ => true
                    }) return false;
                address = new(raw[..1], delta, bit ? 1 : 2);
                return true;
            case "Omron":
                var fins = Omron().Match(raw);
                if (!fins.Success || !TryNumber(fins.Groups[2].Value, out int word)) return false;
                string region = fins.Groups[1].Value;
                int? bitIndex = fins.Groups[3].Success ? int.Parse(fins.Groups[3].Value, CultureInfo.InvariantCulture) : null;
                if (region == "DM")
                {
                    if (bit || bitIndex is not null || word > 32766) return false;
                }
                else if (!bit || bitIndex > 15 || word > (region == "CIO" ? 6143 : 511)) return false;
                address = new(region == "HR" ? "HR_BIT" : region, word, bit ? 1 : 2, bitIndex);
                return true;
            case "MitsubishiFX5U":
                return TryFx5U(raw, bit, output, out address);
            case "KeyenceKV8000":
                return TryKv8000(raw, bit, output, out address);
            case "Siemens":
                var s7 = Siemens().Match(raw);
                if (!s7.Success || !TryNumber(s7.Groups["offset"].Value, out int index)) return false;
                var regionS7 = s7.Groups["area"].Value;
                var size = s7.Groups["size"].Value;
                if (regionS7.StartsWith("DB", StringComparison.Ordinal))
                {
                    if (!ushort.TryParse(regionS7[2..], out ushort db) || db == 0) return false;
                    regionS7 = "DB" + db;
                }
                else if (regionS7 == "V") regionS7 = "DB1";
                if (output && regionS7 == "I") return false;
                if (bit != s7.Groups["bit"].Success || (bit && size is not ("" or "X")) ||
                    (!bit && size is not ("W" or "D")) || (real && size != "D")) return false;
                int bits = bit ? 1 : size == "W" ? 16 : 32;
                if (index > 65535 - (bits - 1) / 8) return false;
                address = new("S7/" + regionS7, index, bits, bit ? s7.Groups["bit"].Value[0] - '0' : null);
                return true;
            default:
                // Simulation uses logical tag names. Registered third-party drivers own their syntax.
                return true;
        }
    }

    public static bool TryRegister(string type, TagRoute tag, out string area, out ushort offset)
    {
        bool bit = tag.DataType == TagDataType.Bool;
        bool output = tag.Direction == TagDirection.Output;
        area = bit ? (output ? "Coil" : "DI") : "HR";
        string raw = tag.Address?.Trim().ToUpperInvariant() ?? "";
        if (type == "FactoryIO")
        {
            string prefix = output ? "OUTPUT_" : "INPUT_";
            if (raw.StartsWith(prefix, StringComparison.Ordinal)) raw = raw[prefix.Length..];
        }
        else if (raw.IndexOf(':') is int separator and >= 0)
        {
            area = raw[..separator].Trim() switch
            {
                "COIL" or "C" => "Coil",
                "DI" or "DISCRETEINPUT" => "DI",
                "HR" or "HOLDINGREGISTER" => "HR",
                "IR" or "INPUTREGISTER" => "IR",
                _ => ""
            };
            raw = raw[(separator + 1)..].Trim();
        }
        return ushort.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out offset) && area != "";
    }

    // Giới hạn của hai profile DBI.Drivers. Int và Real luôn chiếm hai word.
    // Không ghi gộp cả word lên vùng relay, tránh tác động tới các bit lân cận.
    private static bool TryFx5U(string raw, bool bit, bool output, out DeviceAddress address)
    {
        address = default;
        char area = raw[0];
        if (raw.Length < 2 || bit != (area is 'M' or 'X' or 'Y' or 'L' or 'B') || (output && area == 'X')) return false;
        int points = area switch
        {
            'D' => 8000,
            'X' or 'Y' => 1024,
            'M' or 'L' or 'B' or 'R' or 'W' => 32768,
            _ => 0
        };
        int width = bit ? 1 : 2;
        var format = area is 'X' or 'Y' or 'B' or 'W' ? NumberStyles.AllowHexSpecifier : NumberStyles.None;
        if (!int.TryParse(raw.AsSpan(1), format, CultureInfo.InvariantCulture, out int index) ||
            index < 0 || index > points - width) return false;
        address = new(area.ToString(), index, width);
        return true;
    }

    private static bool TryKv8000(string raw, bool bit, bool output, out DeviceAddress address)
    {
        address = default;
        var match = Keyence().Match(raw);
        if (!match.Success || !TryNumber(match.Groups[2].Value, out int value)) return false;
        string area = match.Groups[1].Value;
        bool relay = area is "MR" or "LR" or "CR" or "R";
        if (bit != relay || output && area is "CR" or "R") return false;
        if (relay)
        {
            int word = match.Groups[3].Success ? value : value / 100;
            int position = match.Groups[3].Success ? int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture) : value % 100;
            int words = area switch { "MR" => 4000, "R" => 2000, "LR" => 1000, _ => 80 };
            if (position > 15 || word >= words) return false;
            address = new(area, word * 16 + position, 1);
        }
        else
        {
            if (match.Groups[3].Success || value > (area == "FM" ? 32766 : 65533)) return false;
            address = new(area, value, 2);
        }
        return true;
    }

    [GeneratedRegex(@"^(MR|LR|CR|R|DM|EM|FM)([0-9]{1,10})(?:\.([0-9]{1,2}))?$")]
    private static partial Regex Keyence();

    private static bool TryNumber(string text, out int number) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    [GeneratedRegex(@"^(CIO|WR|HR|DM)([0-9]+)(?:\.([0-9]{1,2}))?$")]
    private static partial Regex Omron();

    [GeneratedRegex(@"^(?:(?<area>DB[0-9]+)\.DB(?<size>[XWD])|(?<area>[IMQV])(?<size>[WD]?))(?<offset>[0-9]+)(?:\.(?<bit>[0-7]))?$")]
    private static partial Regex Siemens();
}
