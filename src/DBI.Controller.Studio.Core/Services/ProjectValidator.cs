using System.Globalization;
using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services;

public enum IssueSeverity { Error, Warning, Information }

/// <summary>Một vấn đề tìm thấy khi kiểm tra project. Hiển thị ở Inspector tab Information (phase-04).</summary>
/// <param name="Severity">Error chặn biên dịch/deploy; Warning chỉ nhắc.</param>
/// <param name="Message">Thông báo cho kỹ sư, tiếng Việt, nói rõ phải làm gì.</param>
/// <param name="Target">Đối tượng liên quan — tên tag, tên block, tên thiết bị. Để UI nhảy tới.</param>
public record ValidationIssue(IssueSeverity Severity, string Message, string Target = "")
{
    public override string ToString() =>
        Severity == IssueSeverity.Error ? $"[Error] {Message}" : $"[Warning] {Message}";
}

/// <summary>
/// Kiểm tra tính hợp lệ của <see cref="DbiProject"/> trước khi sinh code / biên dịch / deploy.
/// </summary>
public static class ProjectValidator
{
    /// <summary>
    /// Từ khoá C# <b>dành riêng</b> — không dùng làm identifier được (khác với contextual keyword
    /// như <c>value</c>, <c>var</c>, <c>async</c> vốn vẫn dùng làm tên biến bình thường).
    /// </summary>
    private static readonly HashSet<string> ReservedKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while"
    };

    public static IReadOnlyList<ValidationIssue> Validate(DbiProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var issues = new List<ValidationIssue>();

        ValidateTags(project, issues);
        ValidateBlocks(project, issues);

        return issues;
    }

    internal static void ValidateTags(DbiProject project, List<ValidationIssue> issues)
    {
        // MemorySnapshot dùng OrdinalIgnoreCase, nên "Motor" và "motor" là CÙNG một tag lúc chạy.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var devices = new HashSet<string>(project.Devices.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
        var properties = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var tag in project.AllTags())
        {
            if (!Enum.IsDefined(tag.Direction) || !Enum.IsDefined(tag.DataType))
                issues.Add(new ValidationIssue(IssueSeverity.Error, $"Tag '{tag.Name}' has an invalid data type or direction.", tag.Name));

            if (string.IsNullOrWhiteSpace(tag.Name) || !IsValidTagName(tag.Name))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error,
                    $"Tag name '{tag.Name}' is invalid. Tag names cannot be empty or contain invalid characters.", tag.Name));
            }
            else if (ReservedKeywords.Contains(tag.Name))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error,
                    $"Tag name '{tag.Name}' conflicts with a C# reserved keyword. Choose another name.", tag.Name));
            }

            string property = IoCodeGenerator.SanitizePropertyName(tag.Name);
            if (property is "IOContainer" or "_memoryImage" or "Item" or "GetBool" or "SetBool" or
                "GetInt" or "SetInt" or "GetFloat" or "SetFloat")
                issues.Add(new(IssueSeverity.Error, $"Tag name '{tag.Name}' conflicts with SDK member IO.{property}.", tag.Name));
            if (!properties.TryAdd(property, tag.Name) && properties[property] != tag.Name)
                issues.Add(new(IssueSeverity.Error,
                    $"Tag names {properties[property]}, {tag.Name} both generate IO.{property}.", tag.Name));

            if (!seen.Add(tag.Name))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error,
                    $"Duplicate tag name '{tag.Name}'. Tag names are case-insensitive.", tag.Name));
            }

            if (tag.Direction != TagDirection.Memory && !devices.Contains(tag.Device))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error,
                    string.IsNullOrWhiteSpace(tag.Device)
                        ? $"Tag '{tag.Name}' is {tag.Direction} and must be mapped to a device."
                        : $"Device '{tag.Device}' is not defined.", tag.Name));
            }
        }
    }

    private static void ValidateBlocks(DbiProject project, List<ValidationIssue> issues)
    {
        int mainCount = project.Blocks.Count(b => b.Kind == BlockKind.Main);

        if (mainCount != 1)
        {
            issues.Add(new ValidationIssue(IssueSeverity.Error,
                mainCount == 0
                    ? "Project must have exactly one Main block. None found."
                    : $"Project must have exactly one Main block. Found {mainCount}."));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var block in project.Blocks)
        {
            if (!Enum.IsDefined(block.Kind) || string.IsNullOrWhiteSpace(block.Name))
                issues.Add(new ValidationIssue(IssueSeverity.Error, "Invalid block kind or name.", block.Name));

            if (!seen.Add(block.Name))
            {
                issues.Add(new ValidationIssue(IssueSeverity.Error,
                    $"A block named '{block.Name}' already exists.", block.Name));
            }
        }
    }

    /// <summary>
    /// Tên tag có thể chứa khoảng trắng. Tên thuộc tính C# được tạo bởi IoCodeGenerator.
    /// </summary>
    public static bool IsValidTagName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Length <= 128 && name == name.Trim() && !name.Any(c => char.IsControl(c) || c == '"' || c == '\n' || c == '\r' || c == '\t' || c == '\\');
    }

    public static bool IsValidCSharpIdentifier(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;

        if (!IsIdentifierStart(name[0])) return false;

        for (int i = 1; i < name.Length; i++)
        {
            if (!IsIdentifierPart(name[i])) return false;
        }

        return true;
    }

    private static bool IsIdentifierStart(char c) =>
        c == '_' || char.GetUnicodeCategory(c) is
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;

    private static bool IsIdentifierPart(char c) =>
        IsIdentifierStart(c) || char.GetUnicodeCategory(c) is
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation or
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
            UnicodeCategory.Format;
}
