using DBI.Controller.Core.Models;

namespace DBI.Controller.Protocol;

public enum TraceTrigger { Immediate, Rising, Falling }
public enum TraceState { Waiting, Recording, Complete, Stopped }

/// <summary>Đo theo chu kỳ PLC, tối đa tám tín hiệu trong cùng một lượt RUN.</summary>
public sealed record TraceSettings(Guid RunId, List<string> Tags, TraceTrigger Trigger = TraceTrigger.Immediate,
    string? TriggerTag = null, double Threshold = 0.5, int Samples = 256, int PreTrigger = 0)
{
    public const int MaxSignals = 8;
    public const int MaxSamples = 4096;
}

public sealed record TraceChannel(string Name, TagDataType Type);
public sealed record TraceSample(DateTimeOffset Time, long Cycle, double[] Values, int Forced);
public sealed record TraceCapture(Guid TraceId, TraceSettings Settings, List<TraceChannel> Channels,
    TraceState State, long? TriggerCycle, List<TraceSample> Samples, string Revision);
public sealed record TraceQuery(Guid TraceId);
