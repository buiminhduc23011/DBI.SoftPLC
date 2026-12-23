using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DBI.Controller.Core.Models;

namespace DBI.Controller.Protocol;

/// <summary>Gói boot dùng chung cho Studio, Runtime và bản dự phòng. Chỉ kiểm tra tính toàn vẹn.</summary>
public sealed record DeploymentBundle(int Format, string Revision, DeployRequest Program)
{
    public static DeploymentBundle Create(DeployRequest program)
    {
        // Khởi chạy là thao tác của người vận hành tại máy đích, không phải thuộc tính của file.
        var normalized = program with
        {
            StartAfterDeploy = false,
            Devices = program.Devices.Select(d => d with
            {
                Settings = d.Settings.OrderBy(x => x.Key, StringComparer.Ordinal)
                    .ToDictionary(x => x.Key, x => x.Value)
            }).ToList()
        };
        return new DeploymentBundle(1, Hash(normalized), normalized);
    }

    public static DeploymentBundle Read(string path)
    {
        if (new FileInfo(path).Length is 0 or > ProtocolConstants.MaxMessageBytes)
            throw new InvalidDataException("Invalid boot package size.");
        var bundle = ProtocolJson.Deserialize<DeploymentBundle>(File.ReadAllText(path));
        if (bundle == null) throw new InvalidDataException("Boot package is empty.");
        bundle.EnsureValid();
        return bundle;
    }

    public void EnsureValid()
    {
        if (Format != 1 || Program is not { StartAfterDeploy: false, AssemblyBytes.Length: > 0 and <= 32 * 1024 * 1024,
                Mode: SwapMode.ColdRestart, TagRoutes: not null, Devices: not null, Settings: not null }
            || Revision != Hash(Program))
            throw new InvalidDataException("Boot package is corrupted or has an unsupported format.");
        if (Program.Settings.Validate() is { } error) throw new InvalidDataException(error);
        if (DeviceRules.Validate(Program.Devices, Program.TagRoutes).FirstOrDefault() is { } issue)
            throw new InvalidDataException(issue);
    }

    public void Write(string path) => AtomicFile.WriteText(path, ProtocolJson.Serialize(this));

    private static string Hash(DeployRequest value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Options)));
}

public static class AtomicFile
{
    public static void WriteText(string path, string text, bool overwrite = true) => Write(path, Encoding.UTF8.GetBytes(text), overwrite);

    public static void Write(string path, byte[] data, bool overwrite = true)
    {
        string target = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(data);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, target, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
