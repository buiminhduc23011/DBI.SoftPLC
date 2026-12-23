using System.Text;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DeviceRules = DBI.Controller.Core.Models.DeviceRules;

namespace DBI.Controller.Studio.Core.Services;

/// <summary>Giá trị bất biến tại thời điểm xuất hoặc xem trước.</summary>
public sealed record TagCsvRow(string Name, TagDataType DataType, TagDirection Direction,
    string Device, string Address, bool Retain, string Comment)
{
    internal static TagCsvRow From(Tag tag) =>
        new(tag.Name, tag.DataType, tag.Direction, tag.Device, tag.Address, tag.Retain, tag.Comment ?? "");

    internal Tag CopyTo(Tag tag)
    {
        tag.Name = Name;
        tag.DataType = DataType;
        tag.Direction = Direction;
        tag.Device = Device;
        tag.Address = Address;
        tag.Retain = Retain;
        tag.Comment = Comment;
        return tag;
    }

    public string Mapping => Direction == TagDirection.Memory
        ? $"{DataType} · Memory{(Retain ? " · RETAIN" : "")}"
        : $"{DataType} · {Direction} · {Device} / {Address}";
}

public sealed record TagCsvChange(int Line, TagCsvRow? Before, TagCsvRow After)
{
    public string Action => Before is null ? "Add" : Before.Mapping == After.Mapping ? "Comment" : "Update";
    public bool AffectsOutput => After.Direction == TagDirection.Output || Before?.Direction == TagDirection.Output;
    public string Previous => Before?.Mapping ?? "—";
}

public sealed record TagImportPreview(string TableName, IReadOnlyList<TagCsvChange> Changes, int Unchanged)
{
    public string Summary
    {
        get
        {
            int added = Changes.Count(c => c.Before is null);
            return $"{added:N0} added · {Changes.Count - added:N0} updated · {Unchanged:N0} unchanged";
        }
    }

    public string Impact =>
        $"{Changes.Count(c => c.AffectsOutput):N0} Output change(s) · " +
        $"{Changes.Count(c => c.After.Retain != (c.Before?.Retain ?? false)):N0} RETAIN change(s)";
}

/// <summary>Trao đổi bảng tag với bảng tính. Chỉ thêm và cập nhật theo tên trong bảng đã chọn.</summary>
public static class TagCsv
{
    public const string Header = "Name,DataType,Direction,Device,Address,Retain,Comment";
    private const int MaxBytes = ProjectService.MaxProjectBytes;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string Serialize(IEnumerable<TagCsvRow> rows, char separator = ',')
    {
        if (separator is not (',' or ';')) throw new ArgumentOutOfRangeException(nameof(separator));
        var text = new StringBuilder("\uFEFF").Append(Header.Replace(',', separator)).Append("\r\n");
        int count = 0;
        foreach (var row in rows)
        {
            if (++count > DeviceRules.MaxTags) throw TooMany();
            text.Append(Cell(row.Name)).Append(separator).Append(row.DataType).Append(separator)
                .Append(row.Direction).Append(separator).Append(Cell(row.Device)).Append(separator)
                .Append(Cell(row.Address)).Append(separator).Append(row.Retain ? "TRUE" : "FALSE")
                .Append(separator).Append(Cell(row.Comment)).Append("\r\n");
            if (text.Length > MaxBytes) throw TooLarge();
        }
        string result = text.ToString();
        if (Utf8.GetByteCount(result) > MaxBytes) throw TooLarge();
        return result;
    }

    public static void Save(string path, IReadOnlyList<TagCsvRow> rows, char separator)
    {
        RequireCsv(path);
        AtomicFile.WriteText(path, Serialize(rows, separator));
    }

    public static string Read(string path)
    {
        RequireCsv(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxBytes) throw TooLarge();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Save the CSV file using UTF-8 encoding.", ex); }
    }

    private static void RequireCsv(string path)
    {
        if (!Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Select a file with the .csv extension.");
    }

    public static TagImportPreview Preview(DbiProject project, TagTable table, string text) =>
        Preview(ProjectService.Snapshot(project), project.TagTables.IndexOf(table), text);

    internal static TagImportPreview Preview(string snapshot, int index, string text)
    {
        // Bản sao dùng cho phép kiểm tra toàn dự án. Không chạm dữ liệu của editor.
        var project = ProjectService.FromSnapshot(snapshot);
        if (index < 0 || index >= project.TagTables.Count) throw new InvalidOperationException("Tag table is closed.");
        var table = project.TagTables[index];
        var all = new Dictionary<string, Tag>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in project.AllTags())
            if (!all.TryAdd(tag.Name, tag)) throw new InvalidDataException($"Project contains duplicate tag '{tag.Name}'.");
        var current = table.Tags.ToHashSet();
        var lines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var changes = new List<TagCsvChange>();
        foreach (var (line, values) in Records(text))
        {
            var row = Parse(line, values);
            if (!lines.TryAdd(row.Name, line))
                throw Invalid(line, $"Duplicate tag '{row.Name}' (already on line {lines[row.Name]}).");
            TagCsvRow? before = null;
            if (all.TryGetValue(row.Name, out var prior))
            {
                if (!current.Contains(prior)) throw Invalid(line, $"Tag '{row.Name}' already exists in another table.");
                if (prior.Name != row.Name) throw Invalid(line, $"Name casing must match existing tag · {prior.Name}.");
                before = TagCsvRow.From(prior);
                if (before == row) continue;
                row.CopyTo(prior);
            }
            else
            {
                if (all.Count >= DeviceRules.MaxTags) throw TooMany();
                var tag = row.CopyTo(new Tag());
                table.Tags.Add(tag);
                all.Add(row.Name, tag);
            }
            changes.Add(new(line, before, row));
        }
        if (lines.Count == 0) throw new InvalidDataException("CSV contains no tag rows.");
        var issues = new List<ValidationIssue>();
        ProjectValidator.ValidateTags(project, issues);
        ProjectBuildService.ValidateIo(project, new(), issues);
        var errors = issues.Where(i => i.Severity == IssueSeverity.Error).ToList();
        if (errors.Count != 0)
        {
            string Format(ValidationIssue issue) =>
                lines.TryGetValue(issue.Target, out int n) ? $"Line {n} · {issue.Message}" : issue.Message;
            throw new InvalidDataException(string.Join("\n", errors.Take(6).Select(Format)) +
                (errors.Count > 6 ? $"\n{errors.Count - 6:N0} more error(s)." : ""));
        }
        _ = ProjectService.Snapshot(project); // Từ chối trước khi sửa nếu không lưu được dự án sau nhập.
        return new(table.Name, changes.AsReadOnly(), lines.Count - changes.Count);
    }

    private static TagCsvRow Parse(int line, string[] fields)
    {
        string name = Unescape(fields[0]);
        if (!ProjectValidator.IsValidTagName(name)) throw Invalid(line, "Invalid tag name.");
        TagDataType dataType = fields[1].Trim().ToUpperInvariant() switch
        {
            "BOOL" => TagDataType.Bool, "INT" => TagDataType.Int, "REAL" => TagDataType.Real,
            _ => throw Invalid(line, "DataType must be Bool, Int, or Real.")
        };
        TagDirection direction = fields[2].Trim().ToUpperInvariant() switch
        {
            "INPUT" => TagDirection.Input, "OUTPUT" => TagDirection.Output, "MEMORY" => TagDirection.Memory,
            _ => throw Invalid(line, "Direction must be Input, Output, or Memory.")
        };
        string device = Unescape(fields[3]), address = Unescape(fields[4]);
        bool retain = fields[5].Trim().ToUpperInvariant() switch
        {
            "TRUE" or "1" => true, "FALSE" or "0" => false,
            _ => throw Invalid(line, "Retain must be TRUE, FALSE, 1, or 0.")
        };
        if (direction == TagDirection.Memory && (device.Length != 0 || address.Length != 0))
            throw Invalid(line, "Leave Device and Address empty for Memory tags.");
        if (direction != TagDirection.Memory && retain) throw Invalid(line, "RETAIN is only supported for Memory tags.");
        if (address.Length > 128 || address.Any(char.IsControl) || device.Length > 128 || device.Any(char.IsControl))
            throw Invalid(line, "Invalid Device or Address.");
        return new(name, dataType, direction, device, address, retain, Unescape(fields[6]));
    }

    // Ghi nháy đơn trước tiền tố công thức. Nhân đôi nháy đơn gốc để đọc lại nguyên văn.
    private static bool NeedsEscape(string value) =>
        value.StartsWith('\'') || value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠';
    internal static string Cell(string value) =>
        "\"" + (NeedsEscape(value) ? "'" : "") + value.Replace("\"", "\"\"") + "\"";
    private static string Unescape(string value) =>
        value.StartsWith('\'') && NeedsEscape(value[1..]) ? value[1..] : value;

    private static InvalidDataException TooLarge() => new("CSV file exceeds 16 MiB.");
    private static InvalidDataException TooMany() => new($"Each Runtime supports at most {DeviceRules.MaxTags:N0} tags.");
    private static InvalidDataException Invalid(int line, string reason) => new($"Line {line} · {reason}");

    // Bảy cột cố định, giữ nguyên CR/LF và dấu phân cách trong trường được trích dẫn.
    private static IEnumerable<(int Line, string[] Values)> Records(string text)
    {
        if (text.Length > MaxBytes || Utf8.GetByteCount(text) > MaxBytes) throw TooLarge();
        if (text.Contains('\0')) throw new InvalidDataException("CSV contains NUL characters. Please save as UTF-8.");
        int pos = text.StartsWith('\uFEFF') ? 1 : 0;
        if (pos >= text.Length || text[pos] is '\r' or '\n') throw Invalid(1, $"Expected header {Header}.");
        int line = 1;
        int end = text.IndexOfAny(['\r', '\n'], pos);
        if (end < 0) end = text.Length;
        char separator = text.AsSpan(pos, end - pos).Contains(';') ? ';' : ',';
        var field = new StringBuilder();
        while (pos < text.Length)
        {
            int start = line;
            if (text[pos] is '\r' or '\n') { NewLine(); continue; }
            var columns = new string[7];
            int n = 0;
            while (true)
            {
                if (n == columns.Length) throw Invalid(start, "Too many columns. Expected exactly 7 columns.");
                field.Clear();
                if (pos < text.Length && text[pos] == '"')
                {
                    pos++;
                    while (true)
                    {
                        if (pos >= text.Length) throw Invalid(start, "Unterminated quoted field.");
                        if (text[pos] is '\r' or '\n')
                        {
                            int from = pos;
                            NewLine();
                            field.Append(text, from, pos - from);
                            continue;
                        }
                        if (text[pos++] != '"') { field.Append(text[pos - 1]); continue; }
                        if (pos == text.Length || text[pos] != '"') break;
                        pos++;
                        field.Append('"');
                    }
                    if (pos < text.Length && text[pos] != separator && text[pos] is not ('\r' or '\n'))
                        throw Invalid(line, "Unexpected character after closing quote.");
                }
                else
                {
                    while (pos < text.Length && text[pos] != separator && text[pos] is not ('\r' or '\n'))
                    {
                        if (text[pos] == '"') throw Invalid(line, "Unexpected quote inside unquoted field.");
                        field.Append(text[pos++]);
                    }
                }
                columns[n++] = field.ToString();
                if (pos >= text.Length) break;
                if (text[pos] != separator) { NewLine(); break; }
                pos++;
            }
            if (start == 1)
            {
                if (n != 7 || !columns.SequenceEqual(Header.Split(','), StringComparer.OrdinalIgnoreCase))
                    throw Invalid(start, $"Expected header {Header}.");
            }
            else
            {
                if (n != 7) throw Invalid(start, "Too few columns. Expected exactly 7 columns.");
                yield return (start, columns);
            }
        }
        void NewLine()
        {
            if (text[pos++] == '\r' && pos < text.Length && text[pos] == '\n') pos++;
            line++;
        }
    }
}
