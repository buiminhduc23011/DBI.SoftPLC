using DBI.Controller.Core.Models;

namespace DBI.Controller.Protocol;

public static class ProtocolConstants
{
    /// <summary>Tăng khi phá tương thích. Handshake từ chối nếu hai bên lệch.</summary>
    public const int ProtocolVersion = 2;

    public const string DefaultPipeName = "DBI.Runtime";

    public static string RuntimeMutex(string pipeName) => @"Global\DBI.SoftPLC." + pipeName.ToUpperInvariant();

    public static bool IsValidPipeName(string? name) =>
        name is { Length: > 0 and <= 96 } && !name.StartsWith("DBI.Panel.", StringComparison.OrdinalIgnoreCase)
        && !name.EndsWith('.') && name is not "." and not ".."
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
    public const int DefaultTcpPort = 5580;

    /// <summary>Kênh push khi Runtime gặp lỗi chương trình người dùng.</summary>
    public const string FaultChannel = "fault";

    /// <summary>Kênh push giá trị tag đã đăng ký qua <see cref="CommandType.SubscribeTags"/>.</summary>
    public const string TagChannel = "tags";

    /// <summary>Chặn payload quá lớn — 64MB đủ cho assembly người dùng, đủ nhỏ để không cạn RAM.</summary>
    public const int MaxMessageBytes = 64 * 1024 * 1024;
}

public enum RuntimeState
{
    /// <summary>Chưa có chương trình nào được nạp.</summary>
    NoProgram,

    /// <summary>Có chương trình, chưa chạy.</summary>
    Stopped,

    Running,

    /// <summary>Đã yêu cầu dừng I/O vì lỗi. Kiểm tra xác nhận của thiết bị. Cần <see cref="CommandType.Reset"/>.</summary>
    Faulted
}

public enum CommandType
{
    Handshake,
    GetStatus,
    Deploy,
    Start,
    Stop,
    Reset,
    SubscribeTags,
    UnsubscribeTags,
    ForceTag,
    GetForceList,
    GetDeviceStates,
    TestDeviceConnection,
    WriteTag,
    GetEvents,
    Rollback,
    SetSimulationInput,
    Shutdown,
    GetCycles,
    GetPanelSnapshot,
    StartTrace,
    ReadTrace,
    StopTrace,
    ReleaseAllForces,
    GetDeploymentInfo,
    GetDiagnostics
}

/// <summary>Đích đã hiển thị cho người xác nhận. STOP luôn độc lập với thông tin này.</summary>
public sealed record CommandTarget(Guid RunId, RuntimeState State, string? Revision)
{
    public static CommandTarget From(StatusResponse status) => new(status.RunId, status.State, status.Revision);
    public bool Matches(StatusResponse? status) => status is { Transition: null } &&
        status.RunId == RunId && status.State == State && status.Revision == Revision;
}

public record IpcRequest(string RequestId, CommandType Type, string? PayloadJson, CommandTarget? Target = null);

public record IpcResponse(string RequestId, bool Ok, string? PayloadJson, string? Error)
{
    public static IpcResponse Success(string requestId, string? payloadJson = null) =>
        new(requestId, true, payloadJson, null);

    public static IpcResponse Failure(string requestId, string error) =>
        new(requestId, false, null, error);
}

/// <summary>Server → client, không cần request tương ứng.</summary>
public record IpcPush(string Channel, string PayloadJson);

// ── Payloads ─────────────────────────────────────────────────────────────────────

public record HandshakeRequest(string StudioVersion, int ProtocolVersion);

public record HandshakeResponse(string RuntimeVersion, int ProtocolVersion, RuntimeState State);

public record StatusResponse(
    RuntimeState State,
    long CycleCount,
    double LastScanMs,
    double MaxScanMs,
    double JitterMs,
    string? FaultMessage,
    ControllerSettings? Settings = null,
    string? ProjectName = null,
    string? Revision = null,
    DateTimeOffset? DeployedAt = null,
    double MaxJitterMs = 0,
    double AverageJitterMs = 0,
    long OverrunCount = 0,
    long MissedCycles = 0,
    int ForceCount = 0,
    bool CanRollback = false,
    bool Maintenance = false,
    string? StorageError = null,
    string? Transition = null,
    long Sequence = 0,
    Guid RunId = default,
    RetainInfo? Retain = null);

public sealed record RetainInfo(int Count, DateTimeOffset? SavedAt, bool ReviewRequired)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string Description => $"RETAIN · {Count} tags · " +
        (SavedAt is { } stamp ? $"saved at {stamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "never saved, defaulting to 0");

    [System.Text.Json.Serialization.JsonIgnore]
    public string? Warning => ReviewRequired ? "Previous run was interrupted. Review " + Description + " before starting RUN." : null;
}

/// <summary>Đọc từ bộ đệm Runtime. Không gửi mã nguồn, assembly, cấu hình thiết bị hay giá trị tag.</summary>
public sealed record RuntimeDiagnostics(DateTimeOffset CapturedAt, string Pipe, string RuntimeVersion,
    string Platform, string Framework, int ProcessorCount, StatusResponse Status, CycleBatch Cycles,
    IReadOnlyList<DeviceStateInfo> Devices, IReadOnlyList<RuntimeEvent> Events);

public sealed record CycleRequest(Guid RunId, long AfterCycle = 0);

public readonly record struct CycleSample(DateTimeOffset Time, long Cycle, double Scan, double Jitter,
    long Overruns, long Missed);

public sealed record CycleBatch(Guid RunId, IReadOnlyList<CycleSample> Samples)
{
    public const int Capacity = 2048;
}

public sealed record ControllerSettings(
    int ScanIntervalMs = 20,
    bool AutoStart = false,
    int WatchdogMs = 100,
    int WatchdogSensitivity = 3,
    int IoTimeoutMs = 1000,
    string PipeName = ProtocolConstants.DefaultPipeName)
{
    public string? Validate()
    {
        if (!ProtocolConstants.IsValidPipeName(PipeName)) return "Pipe name may only contain ASCII letters, digits, '.', '_', and '-'.";
        if (ScanIntervalMs is < 1 or > 60000) return "Scan interval must be between 1 and 60000 ms.";
        if (WatchdogMs is < 1 or > 60000) return "Watchdog timeout must be between 1 and 60000 ms.";
        if (WatchdogSensitivity is < 1 or > 100) return "Watchdog sensitivity must be between 1 and 100.";
        if (IoTimeoutMs < ScanIntervalMs || IoTimeoutMs > 120000)
            return "I/O timeout must be between one scan interval and 120000 ms.";
        return null;
    }
}

public sealed record RuntimeEvent(DateTimeOffset Time, string Level, string Action, string Message);
public sealed record EventLogResponse(IReadOnlyList<RuntimeEvent> Events);

public record DeployRequest(
    byte[] AssemblyBytes,
    List<TagRoute> TagRoutes,
    List<DeviceSpec> Devices,
    SwapMode Mode = SwapMode.ColdRestart,
    ControllerSettings? Settings = null,
    string ProjectName = "",
    bool StartAfterDeploy = true);

/// <summary>ADR-004 — v1 chỉ hỗ trợ <see cref="ColdRestart"/>.</summary>
public enum SwapMode { ColdRestart, HotReload }

public record DeployResponse(bool Ok, string? Error, string? ErrorCode = null);

public static class ErrorCodes
{
    public const string HotReloadUnsupported = "E_HOTRELOAD_UNSUPPORTED";
    public const string ProtocolMismatch = "E_PROTOCOL_MISMATCH";
    public const string NoProgramEntryPoint = "E_NO_PROGRAM_ENTRYPOINT";
    public const string AssemblyLoadFailed = "E_ASSEMBLY_LOAD_FAILED";
    public const string UnknownDriver = "E_UNKNOWN_DRIVER";
    public const string AlreadyConnected = "E_ALREADY_CONNECTED";
    public const string InvalidConfiguration = "E_CONFIG";
    public const string DeployFailed = "E_DEPLOY";
}

public record SubscribeTagsRequest(List<string> TagNames);

public record TagValueUpdate(string TagName, string ValueJson, long TimestampMs);

/// <summary>Chỉ hiển thị giá trị trong đúng lượt chạy và trạng thái chốt ảnh I/O.</summary>
public record TagValueBatch(List<TagValueUpdate> Updates, Guid RunId, RuntimeState State, string? Revision)
{
    public bool Matches(StatusResponse? status) =>
        status is { Transition: null } && status.RunId == RunId && State == status.State && Revision == status.Revision;
}

public record DeviceStateInfo(string DriverId, string State, string? LastError,
    double? AgeMs = null, long Exchanges = 0, double? DurationMs = null);

public record DeviceStatesResponse(List<DeviceStateInfo> Devices);

/// <summary>
/// Thử kết nối một thiết bị <b>riêng lẻ</b> — Runtime dựng driver tạm từ spec, nối rồi ngắt ngay,
/// không đụng vào bộ driver đang chạy. Dùng cho nút Test Connection ở Device Configuration.
/// </summary>
public record TestConnectionRequest(DeviceSpec Device);

public record TestConnectionResponse(bool Ok, string? Error);

/// <summary>
/// Ghi MỘT lần vào tag từ Watch Table (phase-10) — khác <see cref="ForceTagRequest"/> ở chỗ
/// Force giữ giá trị liên tục, còn ghi thường logic có thể ghi đè ở chu kỳ sau.
/// </summary>
public record WriteTagRequest(string TagName, string ValueJson, Guid RunId = default);

public record WriteTagResponse(bool Ok, string? Error);

public record FaultNotification(string Message, string? StackTrace, long OccurredAtMs);

// ── Force I/O (phase-11) ─────────────────────────────────────────────────────────

public record ForceTagRequest(string TagName, string ValueJson, bool Enable, Guid RunId = default);

public record ReleaseForcesRequest(Guid RunId, List<ForceInfo> Expected);
public record ForceInfo(string TagName, string ValueJson);

public record ForceListResponse(List<ForceInfo> Forces);
