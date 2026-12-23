using System.Security.Cryptography;
using System.Text;

namespace DBI.Controller.Protocol;

/// <summary>
/// Phát hiện cài đặt thiếu tệp hoặc trộn nhiều phiên bản trước khi mở Runtime.
/// Danh sách SHA-256 không xác thực nhà phát hành. Chỉ dùng gói từ nguồn tin cậy.
/// </summary>
public static class RuntimeInventory
{
    private const string SdkList = "sdk.sha256";
    private const string ControllerList = "SHA256SUMS.txt";
    private const string Boot = "boot.dbiplc";
    public const string RuntimeFile = "DBI.Controller.Runtime.exe";
    public const string PanelFile = "DBI.Controller.Panel.exe";
    public static IReadOnlyList<string> RequiredFiles { get; } = Array.AsReadOnly<string>(
    [
        PanelFile, "DBI.Controller.Panel.dll", "DBI.Controller.Panel.deps.json", "DBI.Controller.Panel.runtimeconfig.json",
        "PresentationFramework.dll", "PresentationCore.dll", "WindowsBase.dll", "wpfgfx_cor3.dll",
        RuntimeFile, "DBI.Controller.Runtime.dll", "DBI.Controller.Runtime.deps.json", "DBI.Controller.Runtime.runtimeconfig.json",
        "DBI.Controller.Protocol.dll", "DBI.Controller.Core.dll", "DBI.Controller.SDK.dll",
        "DBI.Drivers.Modbus.dll", "DBI.Drivers.Omron.dll", "DBI.Drivers.Delta.PLC.dll", "DBI.Drivers.Siemens.dll",
        "DBI.Drivers.Core.dll", "DBI.Drivers.McProtocol.dll", "DBI.Drivers.Mitsubishi.dll", "DBI.Drivers.Keyence.dll",
        "DBI.Controller.Driver.Registers.dll",
        "System.IO.Ports.dll", "Sharp7.dll", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll",
        "DBI.Controller.Driver.Modbus.dll", "DBI.Controller.Driver.FactoryIO.dll",
        "DBI.Controller.Driver.Delta.dll", "DBI.Controller.Driver.Omron.dll",
        "DBI.Controller.Driver.Siemens.dll", "DBI.Controller.Driver.Simulation.dll"
    ]);

    /// <summary>Bản Debug hoặc build từ mã nguồn chỉ có Runtime riêng, không có bộ SDK đã publish.</summary>
    public static void VerifyForLaunch(string directory, string? panelRevision = null, CancellationToken ct = default)
    {
        directory = Path.GetFullPath(directory);
        bool controller = panelRevision != null || File.Exists(Path.Combine(directory, ControllerList)) ||
            File.Exists(Path.Combine(directory, Boot));
        bool sdk = File.Exists(Path.Combine(directory, SdkList));
        if (!controller && !sdk && !(File.Exists(Path.Combine(directory, "coreclr.dll")) &&
            File.Exists(Path.Combine(directory, "DBI.Controller.Panel.dll")))) return;
        if (controller && sdk)
            throw new InvalidDataException("Không đặt boot.dbiplc hoặc gói PLC vào Runtime SDK. Dùng --boot với đường dẫn riêng.");

        var hashes = controller ? ReadList(directory, ControllerList) : ReadSdk(directory);
        foreach (var file in RequiredFiles)
            if (!(file == PanelFile && controller) && !hashes.ContainsKey(file))
                throw new InvalidDataException($"Thiếu {file} trong danh sách SHA-256.");
        if (controller && (!hashes.ContainsKey(Boot) ||
            hashes.Keys.Count(s => s.EndsWith("-PLC.exe", StringComparison.OrdinalIgnoreCase)) != 1))
            throw new InvalidDataException("Gói PLC thiếu chương trình boot hoặc EXE vận hành trong SHA256SUMS.txt.");

        foreach (var (file, expected) in hashes)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, file);
            RequireFile(path);
            if (!HashFile(path).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Sai SHA-256 · {file}. Cài lại đúng gói trước khi khởi động Runtime.");
        }

        // Inno Setup có thể thêm unins000.exe, .dat và tệp nhật ký riêng.
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            ct.ThrowIfCancellationRequested();
            string leaf = Path.GetFileName(path);
            if ((leaf.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                 leaf.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
                 leaf.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase) ||
                 leaf.EndsWith(".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase) ||
                 leaf.EndsWith("-PLC.exe", StringComparison.OrdinalIgnoreCase)) && !hashes.ContainsKey(leaf))
                throw new InvalidDataException($"Tệp nằm ngoài danh sách SHA-256 · {leaf}. Kiểm tra thư mục cài đặt.");
        }
        if (panelRevision != null && DeploymentBundle.Read(Path.Combine(directory, Boot)).Revision != panelRevision)
            throw new InvalidDataException("Gói boot đã thay đổi. Mở lại cửa sổ vận hành trước khi chạy.");
    }

    public static IReadOnlyDictionary<string, string> ReadSdk(string directory) => ReadList(directory, SdkList);

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void RequireFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Thiếu tệp hoặc tệp liên kết không hợp lệ · {info.Name}.");
    }

    public static bool IsReservedFile(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name.Split('.')[0].Trim(),
            @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static Dictionary<string, string> ReadList(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        RequireFile(path);
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > 1024 * 1024)
            throw new InvalidDataException($"Kích thước {name} không hợp lệ.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var invalid = Path.GetInvalidFileNameChars();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length is <= 66 or > 321 || line[64..66] != "  " || line[..64].Any(c => !char.IsAsciiHexDigit(c)))
                throw new InvalidDataException($"Sai định dạng {name}.");
            var leaf = line[66..];
            if (leaf.IndexOfAny(invalid) >= 0 || leaf.IndexOfAny(['/', '\\', ':']) >= 0 || leaf.Any(char.IsControl) ||
                leaf.EndsWith('.') || leaf.Trim() != leaf || IsReservedFile(leaf) ||
                leaf.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                hashes.Count >= 4096 || !hashes.TryAdd(leaf, line[..64]))
                throw new InvalidDataException($"Tên tệp trùng hoặc không hợp lệ trong {name}.");
        }
        return hashes;
    }
}
