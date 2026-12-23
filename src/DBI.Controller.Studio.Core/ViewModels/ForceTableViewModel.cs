using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Models;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

public sealed partial class ForceRowViewModel : ObservableObject
{
    public ForceRowViewModel(ForceInfo force)
    {
        TagName = force.TagName;
        ValueText = Format(force.ValueJson);
        _forceValueJson = force.ValueJson;
    }

    public string TagName { get; }

    /// <summary>Giá trị force dạng JSON gốc — dùng khi Clear (cần đúng kiểu để gỡ).</summary>
    private readonly string _forceValueJson;

    [ObservableProperty] private string _valueText;

    public string ForceValueJson => _forceValueJson;

    /// <summary>Giá trị hiển thị: TRUE/FALSE cho bool, số thập phân cho số.</summary>
    internal static string Format(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.True => "TRUE",
                JsonValueKind.False => "FALSE",
                JsonValueKind.Number => doc.RootElement.GetRawText(),
                _ => json
            };
        }
        catch { return json; }
    }
}

/// <summary>
/// Force Table — trạng thái force của Runtime. Force là trạng thái runtime tạm thời,
/// KHÔNG lưu vào .dbiproj; deploy mới và fault đều xoá sạch.
/// </summary>
/// <remarks>
/// ⚠️ An toàn máy móc: tạo force phải qua hộp thoại xác nhận có checkbox bắt buộc, không có
/// "đừng hỏi lại". Banner đỏ ở status bar hiện khi còn force bất kỳ (Shell lo phần đó).
/// </remarks>
public sealed partial class ForceTableViewModel : DocumentViewModelBase
{
    private readonly IRuntimeClient _runtime;
    private readonly IUserPrompt _prompt;
    private readonly DbiProject? _project;

    public ForceTableViewModel(IRuntimeClient runtime, IUserPrompt prompt, DbiProject? project = null)
        : base("ForceTable", "Bảng Force")
    {
        _runtime = runtime;
        _prompt = prompt;
        _project = project;
    }

    public Func<bool>? CanWrite { get; init; }
    private int _refreshTicket;
    public ObservableCollection<ForceRowViewModel> Rows { get; } = new();

    /// <summary>Danh sách tag của project — nguồn cho dropdown tạo force.</summary>
    public IReadOnlyList<string> AvailableTags =>
        _project?.AllTags().Select(t => t.Name).ToList() ?? new List<string>();

    [ObservableProperty] private string? _selectedTagName;

    /// <summary>Giá trị muốn force, người dùng nhập dạng chữ ("true", "85.0"...).</summary>
    [ObservableProperty] private string _newValueText = "";

    internal override void OnProjectSaved()
    {
        SelectedTagName = null;
        NewValueText = "";
        OnPropertyChanged(nameof(AvailableTags));
    }

    /// <summary>Đếm số tag đang bị force.</summary>
    public string Banner => Rows.Count == 0 ? "Không có Force" : $"⚠️ {Rows.Count} TAG ĐANG BỊ FORCE";

    /// <summary>Còn force nào không — Shell dùng để bật/tắt banner đỏ toàn cửa sổ.</summary>
    public bool HasForces => Rows.Count > 0;

    /// <summary>Phát khi tập force đổi — banner status bar và badge cây cần làm mới.</summary>
    public event EventHandler? ForcesChanged;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        int ticket = ++_refreshTicket;
        IReadOnlyList<ForceInfo> current;
        if (_runtime.State != RuntimeClientState.Connected && _runtime is not FakeRuntimeClient) return;
        try { current = await _runtime.GetForcesAsync(); }
        catch (Exception ex)
        {
            if (_runtime.State == RuntimeClientState.Connected) _prompt.ShowError(ex.Message, "Force");
            return;
        }
        if (ticket != _refreshTicket) return;
        Rows.Clear();
        foreach (var force in current)
            Rows.Add(new ForceRowViewModel(force));
        OnPropertyChanged(nameof(Banner));
        OnPropertyChanged(nameof(HasForces));
        ForcesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Tạo force mới — LUÔN đi qua hộp thoại xác nhận an toàn có checkbox bắt buộc
    /// (Task 11.5). Không có tuỳ chọn "đừng hỏi lại".
    /// </summary>
    [RelayCommand]
    private async Task ApplyForceAsync()
    {
        string? tagName = SelectedTagName;
        if (string.IsNullOrWhiteSpace(tagName) || string.IsNullOrWhiteSpace(NewValueText)) return;

        var tag = _project?.AllTags().FirstOrDefault(
            t => t.Name.Equals(tagName, StringComparison.OrdinalIgnoreCase));
        if (tag is null) return;

        try
        {
            if (CanWrite?.Invoke() == false) throw new InvalidOperationException(
                "Cần RUN và bản build khớp với Runtime trước khi Force.");
            var runId = _runtime.LastStatus?.RunId;
            object value = TagValueParser.Parse(tag.DataType, NewValueText);
            // Luôn xác nhận có checkbox trước khi ghi đè tín hiệu thật.
            if (!_prompt.ConfirmForceSafety(tagName, DescribeValue(tag.DataType), NewValueText)) return;
            if (CanWrite?.Invoke() == false || _runtime.LastStatus?.RunId != runId) return;
            if (!await _runtime.ForceTagAsync(tagName, value, enable: true))
                throw new InvalidOperationException($"Không force được tag '{tagName}'.");
            NewValueText = "";
            await RefreshAsync();
        }
        catch (Exception ex) { _prompt.ShowError(ex.Message, "Force"); }
    }

    [RelayCommand]
    private async Task ClearAsync(ForceRowViewModel? row)
    {
        if (row == null || !Rows.Contains(row)) return;
        var runId = _runtime.LastStatus?.RunId;
        if (!_prompt.Confirm($"Gỡ Force của {row.TagName}? Tín hiệu sẽ trở về giá trị do logic hoặc thiết bị quyết định.",
            "Gỡ Force")) return;
        try
        {
            if (!Rows.Contains(row) || runId != _runtime.LastStatus?.RunId ||
                !await _runtime.ForceTagAsync(row.TagName, false, enable: false))
                throw new InvalidOperationException($"Không gỡ được Force của {row.TagName}. Kiểm tra lại phiên RUN.");
        }
        catch (Exception ex) { _prompt.ShowError(ex.Message, "Gỡ Force"); }
        finally { await RefreshAsync(); }
    }

    [RelayCommand]
    private async Task ClearAllAsync()
    {
        var snapshot = Rows.Select(row => new ForceInfo(row.TagName, row.ForceValueJson)).ToList();
        var runId = _runtime.LastStatus?.RunId;
        if (snapshot.Count == 0 || !_prompt.Confirm($"Gỡ đồng thời {snapshot.Count} Force ở đầu chu kỳ tiếp theo?",
            "Gỡ Force")) return;
        try
        {
            if (runId != _runtime.LastStatus?.RunId) throw new InvalidOperationException("Lượt RUN đã thay đổi.");
            await _runtime.ReleaseAllForcesAsync(snapshot);
        }
        catch (Exception ex) { _prompt.ShowError(ex.Message, "Gỡ Force"); }
        finally { await RefreshAsync(); }
    }

    private static string DescribeValue(TagDataType dataType) => dataType switch
    {
        TagDataType.Bool => "TRUE/FALSE",
        TagDataType.Int => "số nguyên",
        TagDataType.Real => "số thực",
        _ => "giá trị"
    };
}
