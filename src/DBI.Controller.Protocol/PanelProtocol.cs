using System.Security.Cryptography;
using System.Text;

namespace DBI.Controller.Protocol;

/// <summary>Kênh vận hành dùng cùng ABI nhưng có tập lệnh giới hạn riêng ở phía Runtime.</summary>
public static class PanelProtocol
{
    public const int PageSize = 100;
    public static string Pipe(string controllerPipe, string bootRevision)
    {
        var bytes = Encoding.UTF8.GetBytes(controllerPipe.ToUpperInvariant() + "|" + bootRevision);
        return "DBI.Panel." + Convert.ToHexString(SHA256.HashData(bytes))[..32];
    }

    public static string DefaultDataDirectory(string bootRevision, string controllerPipe) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DBI.SoftPLC", "Standalone", bootRevision[..16], controllerPipe, "last-deploy");
}

public sealed record PanelRequest(Guid RunId, long AfterCycle, int Page, string Filter, bool IncludeEvents);
public sealed record PanelSignal(string Name, string Value, bool Forced);
public sealed record PanelSnapshot(StatusResponse Status, string DataDirectory, IReadOnlyList<DeviceStateInfo> Devices,
    IReadOnlyList<PanelSignal>? Signals, int TotalSignals, CycleBatch Cycles, IReadOnlyList<RuntimeEvent>? Events);

/// <summary>Mọi lệnh trừ STOP phải ứng với trạng thái người vận hành vừa thấy.</summary>
public sealed record PanelAction(string Revision, Guid RunId, string? TagName = null, bool Value = false);
