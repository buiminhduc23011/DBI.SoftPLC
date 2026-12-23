using CommunityToolkit.Mvvm.ComponentModel;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.CodeAnalysis;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>
/// Một tab soạn mã — mỗi khối logic một thể hiện.
/// </summary>
/// <remarks>
/// <see cref="PaneViewModelBase.ContentId"/> lấy theo đường dẫn tương đối của tệp: ổn định giữa
/// các phiên nên AvalonDock khôi phục lại đúng tab đang mở, và không đụng nhau khi hai khối
/// trùng tên ở thư mục khác.
/// </remarks>
public partial class CodeEditorViewModel : DocumentViewModelBase, IDisposable
{
    private string _absolutePath;
    private string _savedText;
    private bool _exists;

    public CodeEditorViewModel(CodeBlock block, string absolutePath, string text)
        : base(ContentIdFor(block), block.Name)
    {
        Block = block;
        _absolutePath = absolutePath;
        _exists = File.Exists(absolutePath);
        _savedText = text;
        _text = text;

        // Khi vừa tạo hoặc mở lại khối mẫu chưa sửa, con trỏ ở cuối chú thích
        // trong Execute. Toolbox có thể chèn lệnh đầu tiên ngay dưới chú thích.
        if (block.Kind is BlockKind.Main or BlockKind.FunctionBlock &&
            text.ReplaceLineEndings("\n") == BlockTemplates.For(block.Kind, block.Name).ReplaceLineEndings("\n"))
        {
            int comment = text.LastIndexOf("//", StringComparison.Ordinal);
            if (block.Kind == BlockKind.Main)
                comment = text.LastIndexOf("// IO[", StringComparison.Ordinal);
            if (comment >= 0)
            {
                int end = text.IndexOfAny(['\r', '\n'], comment);
                if (end >= 0) (_caretLine, _caretColumn) = TextPositionMath.OffsetToPosition(text, end);
            }
        }
    }

    public CodeBlock Block { get; }

    public string AbsolutePath => _absolutePath;

    /// <summary>
    /// Live overlay (phase-13) — gắn sau khi dựng, vì cần <see cref="LiveCodeOverlayService"/>
    /// và runtime client từ shell.
    /// </summary>
    public CodeOverlayViewModel? Overlay { get; set; }

    [ObservableProperty]
    private string _text;

    /// <summary>Dòng/cột con trỏ, hiện ở thanh trạng thái.</summary>
    [ObservableProperty]
    private int _caretLine = 1;

    [ObservableProperty]
    private int _caretColumn = 1;

    public static string ContentIdFor(CodeBlock block) =>
        string.IsNullOrWhiteSpace(block.FileName) ? "Block:" + block.Name : "Block:" + block.FileName;

    partial void OnTextChanged(string value)
    {
        if (!IsInsertion) _selection = default;
        IsDirty = !string.Equals(value, _savedText, StringComparison.Ordinal);
        Overlay?.UpdateSource(value); // overlay phân tích lại khi file đổi (Task 13.2)
    }

    public int PendingSelectionLength { get; private set; }
    public bool IsInsertion { get; private set; }
    private (int Start, int Length) _selection;
    public (int Start, int Length) Selection => _selection;
    public void UpdateSelection(int start, int length) => _selection = (start, length);

    public string? InsertTagReference(string name, out string message)
    {
        int offset = TextPositionMath.PositionToOffset(Text, CaretLine, CaretColumn);
        var target = IoReferences.AtCaret(Text, offset);
        if (target == null)
        {
            message = "Method has multiple IOContainer parameters. Enter the parameter and tag name directly.";
            return null;
        }
        string reference = $"{target}.{IoCodeGenerator.SanitizePropertyName(name)}";
        InsertAtCaret(reference);
        message = $"Inserted {reference} into '{Title}'.";
        return reference;
    }

    public bool TryInsertInstruction(TaskCardItem card, out string message)
    {
        int offset = TextPositionMath.PositionToOffset(Text, CaretLine, CaretColumn);
        if (!InstructionInsertion.TryCreate(Text, offset, card, out var edit, out message) || edit == null)
            return false;
        ApplyInsertion(edit.Source, edit.Selection, "false".Length);
        message = $"Inserted {card.Code} · {edit.Instance}. Replace false with a signal or condition, and read {edit.Instance}." +
            (card.Code == "CTUD" ? "QU and QD for output state." : "Q for output state.");
        return true;
    }

    private void ApplyInsertion(string source, int offset, int length)
    {
        SetPendingCaretOffset(offset);
        PendingSelectionLength = length;
        FocusAtCaret = true;
        IsInsertion = true;
        _selection = (offset, length);
        try { Text = source; }
        finally { IsInsertion = false; }
        (CaretLine, CaretColumn) = TextPositionMath.OffsetToPosition(Text, offset + length);
    }

    /// <summary>
    /// Chèn <paramref name="snippet"/> tại vị trí caret và đặt pending-caret cho tầng WPF
    /// (editor consume qua <see cref="TryTakePendingCaretOffset"/> để đưa caret tới cuối đoạn chèn).
    /// </summary>
    public void InsertAtCaret(string snippet)
    {
        if (string.IsNullOrEmpty(snippet)) return;

        int start = TextPositionMath.PositionToOffset(Text, CaretLine, CaretColumn);
        int length = 0;
        var selected = _selection;
        if (selected.Length > 0 && selected.Start >= 0 && selected.Start + selected.Length <= Text.Length &&
            (start == selected.Start + selected.Length || start == selected.Start))
            (start, length) = selected;
        ApplyInsertion(Text.Remove(start, length).Insert(start, snippet), start + snippet.Length, 0);
    }

    /// <summary>Con trỏ đích chờ tầng WPF consume — consume-once, ghi đè khi chèn liên tiếp.</summary>
    private int? _pendingCaretOffset;
    public bool FocusAtCaret { get; private set; }

    public void GoTo(int line, int column)
    {
        int offset = TextPositionMath.PositionToOffset(Text, line, column);
        // Không đặt caret giữa CR và LF nếu kết quả Build đã cũ.
        if (offset > 0 && offset < Text.Length && Text[offset - 1] == '\r' && Text[offset] == '\n') offset--;
        SetPendingCaretOffset(offset);
        FocusAtCaret = true;
        (CaretLine, CaretColumn) = TextPositionMath.OffsetToPosition(Text, offset);
        PendingRefreshTicket++;
    }

    /// <summary>
    /// Lấy (và xoá) offset con trỏ đích của lần chèn/reload gần nhất.
    /// Trả về false nếu không có pending hoặc đã bị consume — semantics consume-once.
    /// </summary>
    public bool TryTakePendingCaretOffset(out int offset)
    {
        if (_pendingCaretOffset is { } value)
        {
            offset = value;
            _pendingCaretOffset = null;
            PendingSelectionLength = 0;
            FocusAtCaret = false;
            return true;
        }

        offset = 0;
        return false;
    }

    private void SetPendingCaretOffset(int offset)
    {
        _pendingCaretOffset = offset;
        _selection = default;
        PendingSelectionLength = 0;
        FocusAtCaret = false;
    }

    public bool WasModifiedOnDisk()
    {
        var file = new FileInfo(_absolutePath);
        return file.LinkTarget != null || file.Directory?.LinkTarget != null || file.Exists != _exists ||
            file.Exists && (file.Length > ProjectService.MaxSourceBytes || File.ReadAllText(_absolutePath) != _savedText);
    }

    public void RequireUnchanged()
    {
        if (WasModifiedOnDisk())
            throw new IOException($"File '{Block.FileName}' was modified on disk. Copy any changes you want to keep, then close and reopen the block.");
    }

    public override async Task SaveAsync()
    {
        string? directory = Path.GetDirectoryName(_absolutePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string snapshot = Text;
        string path = _absolutePath;
        if (System.Text.Encoding.UTF8.GetByteCount(snapshot) > ProjectService.MaxSourceBytes)
            throw new IOException("A block file cannot exceed 4 MiB.");
        await Task.Run(() =>
        {
            RequireUnchanged();
            Protocol.AtomicFile.WriteText(path, snapshot, overwrite: _exists);
        });
        _exists = true;
        _savedText = snapshot;
        IsDirty = Text != _savedText;
    }

    public void Retarget(CodeBlock block, string absolutePath)
    {
        Block.Name = block.Name;
        Block.Kind = block.Kind;
        Block.FileName = block.FileName;
        ContentId = ContentIdFor(block);
        BaseTitle = block.Name;
        _absolutePath = absolutePath;
        _exists = File.Exists(absolutePath);
    }

    /// <summary>
    /// Tăng 1 mỗi lần reload — kể cả khi nội dung trùng (ObservableProperty không raise
    /// PropertyChanged khi giá trị bằng nhau, nên tầng WPF cần tín hiệu riêng để refresh
    /// editor và consume pending caret).
    /// </summary>
    [ObservableProperty]
    private int _pendingRefreshTicket;

    /// <summary>Nạp lại từ đĩa, bỏ mọi thay đổi chưa lưu.</summary>
    public async Task ReloadAsync()
    {
        if (!File.Exists(_absolutePath)) return;

        LoadSavedText(await File.ReadAllTextAsync(_absolutePath));
    }

    public void LoadSavedText(string text)
    {
        _exists = File.Exists(_absolutePath);
        _savedText = text;
        SetPendingCaretOffset(_savedText.Length); // caret clamp cuối văn bản cho tầng WPF
        Text = _savedText;
        IsDirty = false;
        PendingRefreshTicket++;
    }

    public void Dispose()
    {
        Overlay?.Dispose();
        Overlay = null;
        GC.SuppressFinalize(this);
    }
}
