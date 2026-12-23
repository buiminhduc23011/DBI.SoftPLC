using System.Security.Cryptography;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Studio.Core.Services;

public sealed record DeploymentDifference(string Group, string Name, string Before, string After,
    bool Output = false, bool Retain = false)
{
    public string Action => Before.Length == 0 ? "Add" : After.Length == 0 ? "Remove" : Before == After ? "Keep" : "Change";
    public bool Changed => Before != After;

    public bool Contains(string text) =>
        Name.Contains(text, StringComparison.OrdinalIgnoreCase) || Group.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        Before.Contains(text, StringComparison.OrdinalIgnoreCase) || After.Contains(text, StringComparison.OrdinalIgnoreCase);
}

/// <summary>So sánh cấu hình đã biên dịch và cấu hình trong bộ nhớ Runtime. Chỉ dùng dữ liệu tại một lần chụp.</summary>
public sealed class DeploymentComparison
{
    public required CommandTarget Target { get; init; }
    public required string Pipe { get; init; }
    public required string ProjectName { get; init; }
    public required string? ActiveProject { get; init; }
    public required string Revision { get; init; }
    public required string? CurrentAssembly { get; init; }
    public required string NewAssembly { get; init; }
    public required IReadOnlyList<DeploymentDifference> Rows { get; init; }
    public required string Warning { get; init; }
    public required int ActiveForces { get; init; }
    public required bool Maintenance { get; init; }
    public required bool? StartAfterDeploy { get; init; }
    public bool ReadOnly => StartAfterDeploy == null;
    public string Title => ReadOnly ? "Compare with Runtime" : "Pre-Deployment Check";
    public string Action => StartAfterDeploy == true ? "Deploy & RUN" : "Deploy in STOP";
    public string State => Target.State switch
    {
        RuntimeState.Running => "RUN", RuntimeState.Stopped => "STOP", RuntimeState.Faulted => "FAULT", _ => "Empty"
    };
    public bool IsSame => Revision == Target.Revision;
    public string Active => Target.Revision == null ? "No program loaded"
        : $"{ActiveProject} · {Short(Target.Revision)}";
    public string Candidate => $"{ProjectName} · {Short(Revision)}";
    public string AssemblyStatus => CurrentAssembly == null ? "Initial deploy" :
        CurrentAssembly == NewAssembly ? "Unchanged DLL" : "DLL changed";
    public int Changes => Rows.Count(r => r.Changed);
    public int Outputs => Rows.Count(r => r.Output && r.Changed);
    public int Retained => Rows.Count(r => r.Retain && r.Changed);
    public string Summary => $"{Changes:N0} change(s)  ·  Output {Outputs:N0}  ·  RETAIN {Retained:N0}";
    public bool Matches(StatusResponse? status) =>
        Target.Matches(status) && status!.Maintenance == Maintenance && status.ForceCount == ActiveForces;

    private static string Short(string hash) => hash[..Math.Min(12, hash.Length)];

    public static DeploymentComparison Create(string pipe, StatusResponse status, DeploymentInfo? current,
        DeploymentBundle build, bool? startAfterDeploy, int buildWarnings = 0)
    {
        var target = CommandTarget.From(status);
        if (status.Transition != null || (status.Revision != null && current == null) ||
            (current != null && (status.Revision == null || current.Target != target || status.Settings == null)))
            throw new InvalidOperationException("Comparison data belongs to a different Runtime session. Please reload.");
        var program = build.Program;
        var settings = program.Settings ?? throw new InvalidDataException("Missing program settings.");
        var previous = current == null ? null : status.Settings;
        string hash = Convert.ToHexString(SHA256.HashData(program.AssemblyBytes));
        var candidate = DeploymentInfo.Create(target, hash, program.Devices, program.TagRoutes);
        var rows = new List<DeploymentDifference>();
        void Change(string field, string? left, string right)
        {
            if (left != right) rows.Add(new("Program", field, left ?? "", right));
        }
        Change("Project", status.ProjectName, program.ProjectName);
        Change("DLL · SHA-256", current?.AssemblyHash, hash);
        Change("Pipe", previous?.PipeName, settings.PipeName);
        Change("Scan Cycle", previous == null ? null : $"{previous.ScanIntervalMs} ms", $"{settings.ScanIntervalMs} ms");
        static string Watchdog(ControllerSettings value) => $"{value.WatchdogMs} ms × {value.WatchdogSensitivity}";
        Change("Watchdog", previous == null ? null : Watchdog(previous), Watchdog(settings));
        Change("I/O Timeout", previous == null ? null : $"{previous.IoTimeoutMs} ms", $"{settings.IoTimeoutMs} ms");
        static string Auto(bool on, IEnumerable<TagRoute> routes) =>
            !on ? "Off" : routes.Any(t => t.Retain) ? "On · RETAIN blocks auto-RUN" : "On";
        Change("AutoStart", previous == null ? null : Auto(previous.AutoStart, current!.Routes),
            Auto(settings.AutoStart, candidate.Routes));

        var comparer = StringComparer.OrdinalIgnoreCase;
        var oldDevices = (current?.Devices ?? []).ToDictionary(d => d.Name, comparer);
        var newDevices = candidate.Devices.ToDictionary(d => d.Name, comparer);
        static string Endpoint(DeploymentDevice? d) => d == null ? "" :
            d.Endpoint == "" ? d.Driver : $"{d.Driver} · {d.Endpoint}";
        foreach (var name in oldDevices.Keys.Union(newDevices.Keys, comparer).Order(comparer))
        {
            var before = oldDevices.GetValueOrDefault(name);
            var after = newDevices.GetValueOrDefault(name);
            if (before == after) continue;
            bool casing = before != null && after != null && before.Name != after.Name;
            rows.Add(new("Device", name, (casing ? before!.Name + " · " : "") + Endpoint(before),
                (casing ? after!.Name + " · " : "") + Endpoint(after)));
        }

        string Mapping(TagRoute? tag, Dictionary<string, DeploymentDevice> devices)
        {
            if (tag == null) return "";
            string text = $"{tag.DataType} · {tag.Direction}";
            if (tag.Direction == TagDirection.Memory) return tag.Retain ? text + " · RETAIN" : text;
            return $"{text} · {tag.Device} / {tag.Address} · {Endpoint(devices[tag.Device])}";
        }
        var oldTags = (current?.Routes ?? []).ToDictionary(t => t.TagName, comparer);
        var newTags = candidate.Routes.ToDictionary(t => t.TagName, comparer);
        foreach (var name in oldTags.Keys.Union(newTags.Keys, comparer).Order(comparer))
        {
            var before = oldTags.GetValueOrDefault(name);
            var after = newTags.GetValueOrDefault(name);
            bool output = before?.Direction == TagDirection.Output || after?.Direction == TagDirection.Output;
            bool retained = before?.Retain == true || after?.Retain == true;
            bool casing = before != null && after != null && before.TagName != after.TagName;
            var row = new DeploymentDifference(output ? "Output" : retained ? "RETAIN" : "Tag", name,
                (casing ? before!.TagName + " · " : "") + Mapping(before, oldDevices),
                (casing ? after!.TagName + " · " : "") + Mapping(after, newDevices), output, retained);
            if (row.Changed || output || retained) rows.Add(row);
        }

        var warnings = new List<string>();
        if (buildWarnings > 0)
            warnings.Add($"Build has {buildWarnings} warning(s). Review the Info tab before deploying.");
        if (startAfterDeploy != null)
        {
            if (status.State == RuntimeState.Running)
                warnings.Add(status.ForceCount > 0
                    ? $"Deploying will stop RUN and clear {status.ForceCount} active Force(s)." : "Deploying will stop the currently running program.");
            if (status.Retain != null)
                warnings.Add($"Redeploying will clear {status.Retain.Count} RETAIN value(s), even for the same revision.");
            if (program.TagRoutes.Any(t => t.Retain))
                warnings.Add("RETAIN values are saved when STOP completes. After an interruption, inspect and start RUN manually.");
            else if (settings.AutoStart) warnings.Add("Auto-RUN after power loss during RUN is enabled.");
            if (startAfterDeploy == true)
                warnings.Add("The program may energize outputs. Check the machine area before confirming.");
            warnings.Add("Deploy code from trusted sources only.");
        }
        if (current != null && hash != current.AssemblyHash)
            warnings.Add("A different DLL may change the behavior of outputs even if their mappings are unchanged.");
        if (status.StorageError != null) warnings.Add("Runtime reported a storage error. Check the event log.");
        if (warnings.Count == 0) warnings.Add("Configuration preview only. No program will be deployed and no I/O will be written.");
        return new DeploymentComparison
        {
            Pipe = pipe, ProjectName = program.ProjectName, ActiveProject = status.ProjectName, Target = target,
            Revision = build.Revision, CurrentAssembly = current?.AssemblyHash, NewAssembly = hash,
            Rows = rows, ActiveForces = status.ForceCount, Maintenance = status.Maintenance,
            StartAfterDeploy = startAfterDeploy, Warning = string.Join(" ", warnings)
        };
    }
}
