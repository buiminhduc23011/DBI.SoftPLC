using System.Diagnostics;
using DBI.Controller.Core.Interfaces;
using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Engine;

/// <summary>
/// Một luồng ghi. Dữ liệu số nằm trong các mảng cố định cấp khi cấu hình trên IPC.
/// Giao diện đọc bản sao, không giữ khóa và không có callback trên luồng quét.
/// </summary>
internal sealed class SignalRecorder
{
    private readonly TraceSettings _settings;
    private readonly TraceChannel[] _channels;
    private readonly string _revision;
    private readonly long[] _version;
    private readonly long[] _started;
    private readonly long[] _cycles;
    private readonly int[] _forces;
    private readonly double[] _values;
    private readonly int _triggerIndex;
    private readonly DateTimeOffset _utc = DateTimeOffset.UtcNow;
    private readonly long _origin = Stopwatch.GetTimestamp();
    private long _published;
    private long _trigger;
    private double _previous;
    private int _stop;
    private int _finished;
    public Guid Id { get; } = Guid.NewGuid();

    public SignalRecorder(TraceSettings settings, IReadOnlyList<TagRoute> routes, string revision)
    {
        if (settings.Tags is not { Count: >= 1 and <= TraceSettings.MaxSignals } tags ||
            tags.Any(string.IsNullOrWhiteSpace) || tags.Distinct(StringComparer.OrdinalIgnoreCase).Count() != tags.Count)
            throw new ArgumentException("Select between 1 and 8 distinct tags.");
        if (!Enum.IsDefined(settings.Trigger) || !double.IsFinite(settings.Threshold) ||
            settings.Samples is < 2 or > TraceSettings.MaxSamples || settings.PreTrigger < 0 || settings.PreTrigger >= settings.Samples)
            throw new ArgumentException("Check threshold, sample count, and pre-trigger sample count.");
        _channels = tags.Select(name =>
        {
            var tag = routes.FirstOrDefault(t => string.Equals(t.TagName, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Tag '{name}' does not exist in the program.");
            return new TraceChannel(tag.TagName, tag.DataType);
        }).ToArray();
        _triggerIndex = Array.FindIndex(_channels, t => t.Name.Equals(settings.TriggerTag, StringComparison.OrdinalIgnoreCase));
        if (settings.Trigger != TraceTrigger.Immediate && _triggerIndex < 0)
            throw new ArgumentException("Select an added channel as the trigger.");
        bool direct = settings.Trigger == TraceTrigger.Immediate;
        _settings = settings with
        {
            Tags = _channels.Select(channel => channel.Name).ToList(),
            PreTrigger = direct ? 0 : settings.PreTrigger,
            TriggerTag = direct ? null : _channels[_triggerIndex].Name,
            Threshold = direct || _channels[_triggerIndex].Type == TagDataType.Bool ? 0.5 : settings.Threshold
        };
        _revision = revision;
        _version = new long[settings.Samples];
        _cycles = new long[settings.Samples];
        _started = new long[settings.Samples];
        _forces = new int[settings.Samples];
        _values = new double[settings.Samples * _channels.Length];
    }

    public bool Finished => Volatile.Read(ref _finished) != 0 || Volatile.Read(ref _stop) != 0;
    public void Stop() => Interlocked.Exchange(ref _stop, 1);

    // Sau Execute, trước khi commit I/O ra driver. Đọc giá trị hiệu lực (kể cả Force).
    public void Record(IMemoryImage image, long cycle, long start)
    {
        if (Finished) return;
        long number = _published + 1;
        int slot = (int)((number - 1) % _cycles.Length);
        int offset = slot * _channels.Length;
        Interlocked.Exchange(ref _version[slot], -number);
        int forced = 0;
        for (int c = 0; c < _channels.Length; c++)
        {
            var channel = _channels[c];
            _values[offset + c] = channel.Type switch
            {
                TagDataType.Bool => image.GetBool(channel.Name) ? 1d : 0d,
                TagDataType.Int => image.GetInt(channel.Name),
                _ => image.GetFloat(channel.Name)
            };
            if (image is IForceLayer layer && layer.IsForced(channel.Name)) forced |= 1 << c;
        }
        _started[slot] = start;
        _cycles[slot] = cycle;
        _forces[slot] = forced;
        Volatile.Write(ref _version[slot], number);

        if (_trigger == 0)
        {
            bool hit = _settings.Trigger == TraceTrigger.Immediate;
            if (!hit)
            {
                double current = _values[offset + _triggerIndex];
                if (number != 1)
                {
                    double level = _settings.Threshold;
                    hit = _settings.Trigger == TraceTrigger.Rising
                        ? _previous < level && current >= level : _previous >= level && current < level;
                }
                _previous = current;
            }
            if (hit) Volatile.Write(ref _trigger, number);
        }
        Volatile.Write(ref _published, number);
        if (_trigger > 0 && number >= Math.Max(1, _trigger - _settings.PreTrigger) + _settings.Samples - 1)
            Volatile.Write(ref _finished, 1);
    }

    public TraceCapture Snapshot()
    {
        // Lần đọc trong lúc vòng đệm xoay có thể mất mẫu đầu tiên. Thử lại trên IPC.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            bool complete = Volatile.Read(ref _finished) != 0;
            bool stopped = Volatile.Read(ref _stop) != 0;
            long end = Volatile.Read(ref _published);
            long trigger = Volatile.Read(ref _trigger);
            if (trigger > end) continue;
            long first = Math.Max(1, trigger == 0 ? end - _settings.PreTrigger + 1 : trigger - _settings.PreTrigger);
            var samples = new List<TraceSample>((int)(end - first + 1));
            long? triggerCycle = null;
            for (long i = first; i <= end; i++)
            {
                int slot = (int)((i - 1) % _cycles.Length);
                if (Volatile.Read(ref _version[slot]) != i) break;
                var values = new double[_channels.Length];
                Array.Copy(_values, slot * _channels.Length, values, 0, values.Length);
                long cycle = _cycles[slot], timestamp = _started[slot];
                int forced = _forces[slot];
                if (Interlocked.Read(ref _version[slot]) != i) break;
                if (i == trigger) triggerCycle = cycle;
                samples.Add(new(_utc + Stopwatch.GetElapsedTime(_origin, timestamp), cycle, values, forced));
            }
            if (samples.Count != end - first + 1) continue;
            var state = complete ? TraceState.Complete : stopped ? TraceState.Stopped :
                trigger == 0 ? TraceState.Waiting : TraceState.Recording;
            return new(Id, _settings with { Tags = [.. _settings.Tags] }, [.. _channels], state, triggerCycle, samples, _revision);
        }
        throw new IOException("Trace buffer is currently updating. Try reading again.");
    }
}
