using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DBI.Controller.Protocol;

namespace DBI.Controller.Studio.Core.Services;

/// <summary>Đóng gói cục bộ những dữ liệu đã có trên IPC. Không quét thư mục dữ liệu hay dự án.</summary>
public static class DiagnosticArchive
{
    private const string Hidden = "[redacted]";
    private static readonly JsonSerializerOptions Pretty = new(ProtocolJson.Options) { WriteIndented = true };

    internal static string CycleCsv(IEnumerable<CycleSample> samples) =>
        Csv(samples.Select(s => FormattableString.Invariant(
            $"{s.Time:O},{s.Cycle},{s.Scan:F6},{s.Jitter:F6},{s.Overruns},{s.Missed}"))
            .Prepend("time_utc,cycle,scan_ms,jitter_ms,overruns,missed"));

    internal static string EventCsv(IEnumerable<RuntimeEvent> events) =>
        Csv(events.Select(e => $"{e.Time:O},{TagCsv.Cell(e.Level)},{TagCsv.Cell(e.Action)},{TagCsv.Cell(e.Message)}")
            .Prepend("time,level,action,message"));

    private static string DeviceCsv(IEnumerable<DeviceStateInfo> devices) =>
        Csv(devices.Select(d => FormattableString.Invariant(
            $"{TagCsv.Cell(d.DriverId)},{TagCsv.Cell(d.State)},{d.AgeMs:F3},{d.Exchanges},{d.DurationMs:F3},{TagCsv.Cell(d.LastError ?? "")}"))
            .Prepend("driver,state,age_ms,exchanges,duration_ms,error"));

    private static string Csv(IEnumerable<string> lines) => "\uFEFF" + string.Join("\r\n", lines) + "\r\n";

    public static void Write(string destination, RuntimeDiagnostics report, bool includeMessages = false)
    {
        if (!string.Equals(Path.GetExtension(destination), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select a .zip file to save the diagnostic archive.");
        var samples = report.Cycles.Samples;
        if (report.Status.RunId == Guid.Empty || report.Status.RunId != report.Cycles.RunId ||
            report.Status.Transition != null || samples.Count > CycleBatch.Capacity ||
            samples.Count > 0 && (samples[0].Cycle < 1 || samples[^1].Cycle > report.Status.CycleCount ||
                samples.Where((s, i) => i > 0 && s.Cycle <= samples[i - 1].Cycle).Any()))
            throw new InvalidDataException("Cycle data does not match Runtime status.");

        string? Detail(string? text) => text == null || includeMessages ? text : Hidden;
        var status = report.Status with
        {
            FaultMessage = Detail(report.Status.FaultMessage),
            StorageError = Detail(report.Status.StorageError)
        };
        var devices = report.Devices.Select(d => d with { LastError = Detail(d.LastError) });
        var events = report.Events.Select(e => e with { Message = Detail(e.Message)! });
        var summary = new
        {
            format = 1, report.CapturedAt, report.Pipe, report.RuntimeVersion, report.Platform, report.Framework,
            report.ProcessorCount, protocol = ProtocolConstants.ProtocolVersion, includeMessages,
            status, cycleSamples = samples.Count, deviceCount = report.Devices.Count, eventCount = report.Events.Count
        };
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            List<string> hashes = [];
            void Add(string leaf, string text)
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                using var output = zip.CreateEntry(leaf, CompressionLevel.Fastest).Open();
                output.Write(bytes);
                hashes.Add($"{Convert.ToHexString(SHA256.HashData(bytes))}  {leaf}");
            }
            Add("status.json", JsonSerializer.Serialize(summary, Pretty));
            Add("cycles.csv", CycleCsv(samples));
            Add("devices.csv", DeviceCsv(devices));
            Add("events.csv", EventCsv(events));
            Add("BAO-CAO.txt", $"""
                DBI.SoftPLC    {report.RuntimeVersion}    {report.CapturedAt:O}
                {status.ProjectName ?? "Not loaded"}    {report.Pipe}    {status.State}
                Revision    {status.Revision ?? "—"}
                Run ID    {status.RunId}
                Scan Cycles    {status.CycleCount}    Overruns    {status.OverrunCount}    Missed    {status.MissedCycles}
                Max Scan    {status.MaxScanMs:F3} ms    Max Jitter    {status.MaxJitterMs:F3} ms
                Force    {status.ForceCount}    RETAIN    {status.Retain?.Count ?? 0}    Maintenance Lock    {(status.Maintenance ? "Yes" : "No")}
                Runtime Fault    {status.FaultMessage ?? "—"}
                Storage Error    {status.StorageError ?? "—"}

                status.json    Runtime status and timing configuration. The pipe field is the active IPC pipe.
                devices.csv    {report.Devices.Count} device(s) at capture time. Empty cells indicate no metrics yet.
                cycles.csv    {samples.Count} recent scan samples in UTC. The last two columns are cumulative counters.
                events.csv    {report.Events.Count} event(s), newest first. Log may include earlier runs.
                {(includeMessages ? "Error details and event messages are included. Review for sensitive data before sharing." :
                    "Error details and event messages are redacted. Project name, pipe, and device names remain in the report.")}
                """);
            Add("SHA256SUMS.txt", string.Join("\r\n", hashes) + "\r\n");
        }
        AtomicFile.Write(destination, buffer.ToArray());
    }
}
