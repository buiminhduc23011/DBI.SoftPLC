using DBI.Controller.Studio.Core.Models;

namespace DBI.Controller.Studio.Core.Services;

public record TagFieldErrors(
    IReadOnlyList<string> NameErrors,
    IReadOnlyList<string> DeviceErrors,
    IReadOnlyList<string> AddressErrors);

public static class TagValidationService
{
    public static TagFieldErrors ValidateFieldErrors(DbiProject project, Tag tag) =>
        ValidateFieldErrors(project, tag, null);

    private static TagFieldErrors ValidateFieldErrors(DbiProject project, Tag tag, HashSet<string>? duplicates)
    {
        var nameErrors = new List<string>();
        var deviceErrors = new List<string>();
        var addressErrors = new List<string>();

        if (string.IsNullOrWhiteSpace(tag.Name))
            nameErrors.Add("Tên tag không được để trống.");
        else if (!ProjectValidator.IsValidTagName(tag.Name))
            nameErrors.Add($"Tên tag '{tag.Name}' chứa ký tự không hợp lệ.");

        if (duplicates?.Contains(tag.Name) ??
            project.AllTags().Count(t => t.Name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase)) > 1)
            nameErrors.Add($"Đã có tag tên '{tag.Name}'.");

        if (tag.Retain && (tag.Direction != TagDirection.Memory || !string.IsNullOrEmpty(tag.Device) || !string.IsNullOrEmpty(tag.Address)))
            nameErrors.Add("RETAIN chỉ dùng với Memory không gán địa chỉ thiết bị.");
        if (tag.Direction != TagDirection.Memory)
        {
            var device = project.Devices.FirstOrDefault(d => d.Name.Equals(tag.Device, StringComparison.OrdinalIgnoreCase));
            if (device == null)
            {
                deviceErrors.Add(string.IsNullOrWhiteSpace(tag.Device)
                    ? "Tag Input/Output phải trỏ tới một thiết bị."
                    : $"Thiết bị '{tag.Device}' chưa được khai báo.");
            }

            if (string.IsNullOrWhiteSpace(tag.Address))
                addressErrors.Add("Tag Input/Output phải có địa chỉ phần cứng.");
            else if (device != null && !Controller.Core.Models.DeviceRules.TryAddress(device.DriverType,
                new(tag.Name, (Controller.Core.Models.TagDataType)tag.DataType, (Controller.Core.Models.TagDirection)tag.Direction,
                    tag.Device, tag.Address), out _, out string error))
                addressErrors.Add(error);
        }

        return new TagFieldErrors(nameErrors, deviceErrors, addressErrors);
    }

    public static IReadOnlyList<ValidationIssue> ValidateProject(DbiProject project,
        Action<Tag, TagFieldErrors>? report = null)
    {
        var duplicateNames = project.AllTags().GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var issues = new List<ValidationIssue>(ProjectValidator.Validate(project));
        var routeCollisions = project.AllTags()
            .Where(t => t.Direction != TagDirection.Memory &&
                        !string.IsNullOrWhiteSpace(t.Device) &&
                        !string.IsNullOrWhiteSpace(t.Address))
            .GroupBy(t => $"{t.Device}\0{t.Address}", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var collision in routeCollisions)
        {
            var sample = collision.First();
            issues.Add(new ValidationIssue(
                IssueSeverity.Warning,
                $"Có nhiều tag cùng trỏ tới ({sample.Device}, {sample.Address}). Hợp lệ nhưng đáng ngờ.",
                sample.Name));
        }

        foreach (var tag in project.AllTags())
        {
            var fields = ValidateFieldErrors(project, tag, duplicateNames);
            report?.Invoke(tag, fields);
            foreach (string message in fields.NameErrors.Concat(fields.DeviceErrors).Concat(fields.AddressErrors))
                issues.Add(new ValidationIssue(IssueSeverity.Error, message, tag.Name));
        }

        return issues
            .DistinctBy(i => (i.Severity, i.Message, i.Target))
            .ToList();
    }
}
