using CommunityToolkit.Mvvm.ComponentModel;
using DBI.Controller.Protocol;
using DBI.Controller.Studio.Core.Services;
using DBI.Controller.Studio.Core.Services.Runtime;

namespace DBI.Controller.Studio.Core.ViewModels;

/// <summary>Một marker ⟨giá trị⟩ hiển thị cuối dòng code khi monitoring bật.</summary>
public readonly record struct OverlayMarker(int Line, string TagName, string DisplayValue);

/// <summary>
/// Live code overlay cho một tab editor (phase-13): phân tích <c>IO.tag</c> trong nguồn,
/// nhận giá trị push từ Runtime, cung cấp marker cho vùng nhìn thấy.
/// </summary>
/// <remarks>
/// Task 13.4 chống nghẽn: giá trị push đổ vào buffer, chỉ rót theo yêu cầu vẽ lại
/// (throttle do View lo — ≤10Hz). Subscribe chỉ những tag trong file (Task 13.3).
/// </remarks>
public sealed partial class CodeOverlayViewModel : ObservableObject, IDisposable
{
    private readonly LiveCodeOverlayService _overlay;
    private readonly IRuntimeClient _runtime;
    private readonly TagSubscription _subscribed;
    private IReadOnlyList<CodeTagReference> _references = Array.Empty<CodeTagReference>();
    private bool _disposed;
    private bool _matches = true;

    internal void SetProgramMatch(bool matches, bool reset = false)
    {
        if (_matches == matches && !reset) return;
        _matches = matches;
        if (!matches || reset)
        {
            if (!matches) _subscribed.Set([]);
            _overlay.Clear();
            Markers = [];
            MarkersChanged?.Invoke(this, EventArgs.Empty);
        }
        if (matches && Monitoring) Resubscribe();
    }

    public CodeOverlayViewModel(LiveCodeOverlayService overlay, IRuntimeClient runtime)
    {
        _overlay = overlay;
        _runtime = runtime;
        _subscribed = new TagSubscription(runtime);
        _runtime.TagValueChanged += OnTagValueChanged;
        _runtime.StateChanged += OnConnection;
    }

    /// <summary>Monitoring bật/tắt. Bật → subscribe tag trong file; tắt → dọn sạch.</summary>
    [ObservableProperty]
    private bool _monitoring;

    partial void OnMonitoringChanged(bool value)
    {
        if (_disposed) return;

        if (value)
        {
            Resubscribe();
        }
        else
        {
            _subscribed.Set([]);
            _overlay.Clear();
            Markers = Array.Empty<OverlayMarker>();
        }
    }

    /// <summary>Marker hiện tại cho vùng nhìn thấy — View đọc để vẽ.</summary>
    public IReadOnlyList<OverlayMarker> Markers { get; private set; } = Array.Empty<OverlayMarker>();

    /// <summary>Phát khi marker đổi — View vẽ lại đúng lúc.</summary>
    public event EventHandler? MarkersChanged;

    /// <summary>Phân tích lại nguồn khi file đổi (Task 13.2).</summary>
    public void UpdateSource(string source)
    {
        if (_disposed) return;
        _references = _overlay.Analyze(source);
        if (Monitoring) Resubscribe();
    }

    /// <summary>Cập nhật marker cho vùng nhìn thấy (Task 13.3 — chỉ subscribe/vẽ vùng thấy).</summary>
    public void UpdateVisibleRange(int firstLine, int lastLine)
    {
        if (_disposed || !Monitoring || !_matches) return;

        var markers = _overlay.BuildVisibleMarkers(_references, firstLine, lastLine);
        Markers = markers
            .Select(m => new OverlayMarker(m.Line, m.TagName, m.DisplayValue))
            .ToList();
        MarkersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Resubscribe() => _subscribed.Set(_matches ? _references.Select(r => r.TagName) : []);

    private void OnConnection(object? sender, RuntimeClientState state)
    {
        if (state == RuntimeClientState.Connected) return;
        _overlay.Clear();
        Markers = [];
        MarkersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTagValueChanged(object? sender, TagValueUpdate update)
    {
        if (!Monitoring || !_subscribed.Contains(update.TagName)) return;
        _overlay.Apply(update); // buffer — View rót qua UpdateVisibleRange ≤10Hz
    }

    public void Dispose()
    {
        if (_disposed) return;
        Monitoring = false;
        _disposed = true;
        _subscribed.Dispose();
        _runtime.StateChanged -= OnConnection;
        _runtime.TagValueChanged -= OnTagValueChanged;
        GC.SuppressFinalize(this);
    }
}
