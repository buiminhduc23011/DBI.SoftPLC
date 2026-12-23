using System.Globalization;
using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services;

internal static class TagValueParser
{
    public static object Parse(TagDataType type, string text)
    {
        string trimmed = text.Trim();
        return type switch
        {
            TagDataType.Bool when trimmed.ToLowerInvariant() is "true" or "1" => true,
            TagDataType.Bool when trimmed.ToLowerInvariant() is "false" or "0" => false,
            TagDataType.Int when int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) => n,
            TagDataType.Real when float.TryParse(trimmed.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture,
                out float f) && float.IsFinite(f) => f,
            _ => throw new FormatException($"'{text}' không hợp lệ với kiểu {type}.")
        };
    }
}
