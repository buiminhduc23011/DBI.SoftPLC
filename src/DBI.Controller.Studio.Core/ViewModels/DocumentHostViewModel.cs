using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>
/// Vùng tài liệu ở giữa: mở, chuyển, đóng tab.
/// </summary>
/// <remarks>
/// Tách khỏi <see cref="ShellViewModel"/> vì đây là một trách nhiệm riêng — shell lo vòng đời
/// project và bố cục, chỗ này lo tab nào đang mở và có gì chưa lưu.
/// </remarks>
public partial class DocumentHostViewModel : ObservableObject
{
    private readonly IUserPrompt _prompt;

    public DocumentHostViewModel(IUserPrompt prompt) =>
        _prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));

    public ObservableCollection<DocumentViewModelBase> Documents { get; } = new();

    [ObservableProperty]
    private DocumentViewModelBase? _activeDocument;

    public Func<bool>? CanWrite { get; init; }

    public event EventHandler? ChangesDiscarded;
    public bool HasProgramChanges => Documents.Any(d => d.IsDirty && d is not WatchTableViewModel);
    public bool HasUnsavedChanges => Documents.Any(d => d.IsDirty);

    /// <summary>Phát khi cần ghi chú vào Inspector — shell nối vào.</summary>
    public event EventHandler<(string Message, IssueSeverity Severity)>? Notice;

    /// <summary>Mở khối trong tab mới, hoặc chuyển sang tab đã mở sẵn.</summary>
    public CodeEditorViewModel OpenBlock(CodeBlock block, string projectDirectory)
    {
        string contentId = CodeEditorViewModel.ContentIdFor(block);

        if (Documents.FirstOrDefault(d => d.ContentId == contentId) is CodeEditorViewModel opened)
        {
            ActiveDocument = opened;
            return opened;
        }

        string absolutePath = Path.Combine(
            projectDirectory, block.FileName.Replace('/', Path.DirectorySeparatorChar));

        bool exists = File.Exists(absolutePath);

        if (!exists)
        {
            Notice?.Invoke(this, (
                $"Block '{block.Name}' references '{block.FileName}', which does not exist. " +
                "Opened as an empty tab — saving will create a new file.",
                IssueSeverity.Warning));
        }

        var editor = new CodeEditorViewModel(block, absolutePath, exists ? File.ReadAllText(absolutePath) : "");

        Documents.Add(editor);
        ActiveDocument = editor;

        return editor;
    }

    public TagTableViewModel OpenTagTable(DbiProject project, TagTable table, IoCodeGenerator generator)
    {
        string contentId = TagTableViewModel.ContentIdFor(table);

        if (Documents.FirstOrDefault(d => d.ContentId == contentId) is TagTableViewModel opened)
        {
            ActiveDocument = opened;
            return opened;
        }

        var editor = new TagTableViewModel(project, table, generator, _prompt);
        Documents.Add(editor);
        ActiveDocument = editor;
        return editor;
    }

    public GeneratedCodeViewModel OpenGeneratedCode(string absolutePath)
    {
        if (Documents.FirstOrDefault(d => d.ContentId == GeneratedCodeViewModel.GeneratedContentId)
            is GeneratedCodeViewModel opened)
        {
            ActiveDocument = opened;
            return opened;
        }

        string text = File.Exists(absolutePath) ? File.ReadAllText(absolutePath) : string.Empty;
        var editor = new GeneratedCodeViewModel(absolutePath, text);
        Documents.Add(editor);
        ActiveDocument = editor;
        return editor;
    }

    public DeviceConfigurationViewModel OpenDeviceConfiguration(
        DbiProject project, ProjectService projects, IRuntimeClient runtime, IUserPrompt prompt)
    {
        if (Documents.FirstOrDefault(d => d.ContentId == "DeviceConfiguration") is DeviceConfigurationViewModel opened)
        {
            ActiveDocument = opened;
            opened.Refresh();
            return opened;
        }

        var document = new DeviceConfigurationViewModel(project, projects, runtime, prompt);
        document.DevicesChanged += (_, _) =>
        {
            foreach (var table in Documents.OfType<TagTableViewModel>()) table.RefreshDevices();
        };
        Documents.Add(document);
        ActiveDocument = document;
        return document;
    }

    public WatchTableViewModel OpenWatchTable(DbiProject project, WatchTable table, IRuntimeClient runtime, ProjectService projects)
    {
        if (Documents.FirstOrDefault(d => d.ContentId == $"Watch:{table.Name}") is WatchTableViewModel opened)
        { ActiveDocument = opened; return opened; }
        var document = new WatchTableViewModel(project, table, runtime, projects) { CanWrite = CanWrite, Prompt = _prompt };
        document.Notice += (s, n) => Notice?.Invoke(this, n);
        Documents.Add(document); ActiveDocument = document;
        _ = document.RefreshForcesAsync(); // force có thể đã tồn tại trước khi bảng được mở
        return document;
    }

    public ForceTableViewModel OpenForceTable(IRuntimeClient runtime, DbiProject? project)
    {
        if (Documents.FirstOrDefault(d => d.ContentId == "ForceTable") is ForceTableViewModel opened)
        {
            ActiveDocument = opened;
            _ = opened.RefreshCommand.ExecuteAsync(null);
            return opened;
        }
        var document = new ForceTableViewModel(runtime, _prompt, project) { CanWrite = CanWrite };
        Documents.Add(document); ActiveDocument = document;
        _ = document.RefreshCommand.ExecuteAsync(null);
        return document;
    }

    /// <summary>Đóng tab. Hỏi lại nếu còn thay đổi chưa lưu.</summary>
    /// <returns><c>false</c> nếu người dùng huỷ.</returns>
    public bool Close(DocumentViewModelBase? document)
    {
        if (document == null || !ConfirmClose(document)) return false;
        RemoveClosed(document);
        return true;
    }

    public bool ConfirmClose(DocumentViewModelBase document) =>
        document.CanClose && (!document.IsDirty || _prompt.Confirm(
            $"'{document.Title}' has unsaved changes. Close and discard changes?", "Close Tab"));

    public void RemoveClosed(DocumentViewModelBase document)
    {
        if (!Documents.Remove(document)) return;
        if (document.IsDirty)
        {
            document.DiscardChanges();
            ChangesDiscarded?.Invoke(this, EventArgs.Empty);
        }
        if (document is IDisposable disposable) disposable.Dispose();
        if (ReferenceEquals(ActiveDocument, document)) ActiveDocument = Documents.LastOrDefault();
    }

    public void CloseAll()
    {
        foreach (var document in Documents.OfType<IDisposable>())
            document.Dispose();
        Documents.Clear();
        ActiveDocument = null;
    }

    internal async Task SaveSourcesAsync()
    {
        var editors = Documents.OfType<CodeEditorViewModel>().ToList();
        foreach (var code in editors) code.RequireUnchanged();
        foreach (var code in editors.Where(c => c.IsDirty)) await code.SaveAsync();
        if (Documents.OfType<CodeEditorViewModel>().Any(c => c.IsDirty))
            throw new InvalidOperationException("Source code changed while saving. Please save again.");
    }

    public DocumentViewModelBase? Find(string contentId) =>
        Documents.FirstOrDefault(d => d.ContentId == contentId);

    public CodeEditorViewModel? Find(CodeBlock block) =>
        Documents.OfType<CodeEditorViewModel>()
            .FirstOrDefault(d => ReferenceEquals(d.Block, block) ||
                                 string.Equals(d.Block.FileName, block.FileName, StringComparison.OrdinalIgnoreCase));
}
