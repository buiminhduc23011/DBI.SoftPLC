using DBI.Controller.Core.Models;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Host;

/// <summary>
/// Một ảnh của các biến Memory sau khi luồng quét đã thoát. Lưu trong manifest cùng trạng thái STOP.
/// Không tuần tự hóa lớp Force hoặc trường của đối tượng chương trình.
/// </summary>
public sealed record RetainSnapshot(DateTimeOffset SavedAt, List<RetainedValue> Values)
{
    public static RetainSnapshot? Capture(MemorySnapshot image, IReadOnlyList<TagRoute> routes)
    {
        if (!routes.Any(t => t.Retain)) return null;
        if (image.ForceCount > 0) throw new InvalidOperationException("Clear all active Forces before saving RETAIN values.");
        var values = new List<RetainedValue>();
        foreach (var route in routes)
        {
            if (!route.Retain) continue;
            string tag = route.TagName;
            double value = route.DataType switch
            {
                TagDataType.Bool => image.GetRawOutputBool(tag) ? 1d : 0d,
                TagDataType.Int => image.GetRawOutputInt(tag),
                TagDataType.Real => image.GetRawOutputFloat(tag),
                _ => throw new InvalidDataException($"Invalid RETAIN data type · {tag}.")
            };
            values.Add(new(tag, route.DataType, value));
        }
        var result = new RetainSnapshot(DateTimeOffset.UtcNow, values);
        return result.IsValidFor(routes) ? result : throw new InvalidDataException("Invalid RETAIN snapshot.");
    }

    public bool IsValidFor(IReadOnlyList<TagRoute> routes)
    {
        if (SavedAt == default || Values is not { Count: > 0 and <= DeviceRules.MaxRetainedTags }) return false;
        int index = 0;
        foreach (var route in routes)
        {
            if (!route.Retain) continue;
            if (index >= Values.Count || route.Direction != TagDirection.Memory ||
                !string.IsNullOrEmpty(route.Device) || !string.IsNullOrEmpty(route.Address)) return false;
            var sample = Values[index++];
            if (sample == null || sample.Name != route.TagName || sample.Type != route.DataType ||
                !double.IsFinite(sample.Value)) return false;
            bool valid = sample.Type switch
            {
                TagDataType.Bool => sample.Value is 0 or 1,
                TagDataType.Int => sample.Value == (int)sample.Value,
                TagDataType.Real => sample.Value == (double)(float)sample.Value,
                _ => false
            };
            if (!valid) return false;
        }
        return index == Values.Count;
    }

    internal void Apply(MemorySnapshot image)
    {
        foreach (var value in Values)
        {
            switch (value.Type)
            {
                case TagDataType.Bool: image.SetBool(value.Name, value.Value == 1); break;
                case TagDataType.Int: image.SetInt(value.Name, (int)value.Value); break;
                case TagDataType.Real: image.SetFloat(value.Name, (float)value.Value); break;
            }
        }
        image.SwapOutputBuffers();
    }
}

public sealed record RetainedValue(string Name, TagDataType Type, double Value);
