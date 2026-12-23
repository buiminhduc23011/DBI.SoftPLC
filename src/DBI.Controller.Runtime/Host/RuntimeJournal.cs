using System.Text.Json;
using DBI.Controller.Protocol;

namespace DBI.Controller.Runtime.Host;

/// <summary>Nhật ký vận hành cục bộ có giới hạn dung lượng. Không ghi theo từng chu kỳ.</summary>
public sealed class RuntimeJournal
{
    private const int Capacity = 500;
    private const int FileLimit = 2 * 1024 * 1024;
    private readonly Queue<RuntimeEvent> _events = new();
    private readonly string _file;
    private readonly object _gate = new();
    private bool _needsLineBreak;

    public RuntimeJournal(string directory)
    {
        _file = Path.Combine(directory, "events.jsonl");
        try
        {
            foreach (string path in new[] { _file + ".1", _file })
            {
                if (!File.Exists(path) || new FileInfo(path).Length > FileLimit + 65536) continue;
                if (path == _file)
                {
                    using var tail = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (tail.Length > 0)
                    {
                        tail.Seek(-1, SeekOrigin.End);
                        _needsLineBreak = tail.ReadByte() != '\n';
                    }
                }
                foreach (string line in File.ReadLines(path))
                {
                    try
                    {
                        if (ProtocolJson.Deserialize<RuntimeEvent>(line) is
                            { Level: not null, Action: not null, Message: { Length: <= 2048 } } item) Keep(item);
                    }
                    catch (JsonException) { /* Incomplete trailing line after power loss. */ }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LastError = ex.Message; }
    }

    public string? LastError { get; private set; }

    public EventLogResponse Read()
    {
        lock (_gate) return new(_events.Reverse().ToArray());
    }

    public void Record(string action, string message, string level = "Info")
    {
        var entry = new RuntimeEvent(DateTimeOffset.UtcNow, level, action,
            message.Length <= 2048 ? message : message[..2048]);
        lock (_gate)
        {
            Keep(entry);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                if (File.Exists(_file) && new FileInfo(_file).Length >= FileLimit)
                    File.Move(_file, _file + ".1", overwrite: true);
                File.AppendAllText(_file, (_needsLineBreak ? Environment.NewLine : "") +
                    ProtocolJson.Serialize(entry) + Environment.NewLine);
                _needsLineBreak = false;
                LastError = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _needsLineBreak = true;
                LastError = ex.Message;
                Console.Error.WriteLine($"[events] {ex.Message}");
            }
        }
    }

    private void Keep(RuntimeEvent entry)
    {
        if (_events.Count >= Capacity) _events.Dequeue();
        _events.Enqueue(entry);
    }
}
