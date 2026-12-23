using DBI.Controller.Core.Models;

namespace DBI.Controller.Runtime.Drivers;

/// <summary>
/// Bảng định tuyến tag → thiết bị (B-5).
/// </summary>
/// <remarks>
/// Đây là mắt xích còn thiếu giữa Tag Table của Studio và driver. Trước đây
/// <c>DriverManager</c> đưa <b>cả</b> memory image cho <b>mọi</b> driver và mỗi driver tự đoán key
/// nào là của mình — nghĩa là hai thiết bị có tag trùng tên sẽ giẫm lên nhau mà không ai biết.
/// </remarks>
public class TagRoutingTable
{
    private static readonly IReadOnlyList<TagRoute> Empty = Array.Empty<TagRoute>();

    private sealed record Routes(IReadOnlyList<TagRoute> All, Dictionary<string, IReadOnlyList<TagRoute>> ByDevice,
        Dictionary<string, TagRoute> ByName);

    private volatile Routes _routes = new(Empty, new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));

    public IReadOnlyList<TagRoute> All => _routes.All;
    public TagRoute? Find(string name) => string.IsNullOrEmpty(name) ? null : _routes.ByName.GetValueOrDefault(name);

    /// <summary>
    /// Thay toàn bộ bảng bằng một lượt gán tham chiếu — deploy giữa chừng không để ai
    /// nhìn thấy bảng nửa cũ nửa mới.
    /// </summary>
    public void Load(IEnumerable<TagRoute> routes)
    {
        var all = routes.ToList();

        var byDevice = all
            .Where(r => r.Direction != TagDirection.Memory && !string.IsNullOrWhiteSpace(r.Device))
            .GroupBy(r => r.Device, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<TagRoute>)g.ToList().AsReadOnly(),
                StringComparer.OrdinalIgnoreCase);

        _routes = new(all.AsReadOnly(), byDevice, all.ToDictionary(r => r.TagName, StringComparer.OrdinalIgnoreCase));
    }

    public void Clear() => Load(Empty);

    /// <summary>Route của riêng một thiết bị. Thiết bị không có tag nào → danh sách rỗng.</summary>
    public IReadOnlyList<TagRoute> GetRoutesForDevice(string deviceName) =>
        _routes.ByDevice.TryGetValue(deviceName, out var routes) ? routes : Empty;

    /// <summary>Tên mọi tag đang khai báo — cho monitoring (phase-10) biết tag nào hợp lệ.</summary>
    public IReadOnlyCollection<string> TagNames =>
        _routes.ByName.Keys;
}
