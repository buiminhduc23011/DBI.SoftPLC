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
            nameErrors.Add("Tag name cannot be empty.");
        else if (!ProjectValidator.IsValidTagName(tag.Name))
            nameErrors.Add($"Tag name '{tag.Name}' contains invalid characters.");

        if (duplicates?.Contains(tag.Name) ??
            project.AllTags().Count(t => t.Name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase)) > 1)
            nameErrors.Add($"Duplicate tag name '{tag.Name}'.");

        if (tag.Retain && (tag.Direction != TagDirection.Memory || !string.IsNullOrEmpty(tag.Device) || !string.IsNullOrEmpty(tag.Address)))
            nameErrors.Add("RETAIN is only supported for Memory tags without a device address.");
        if (tag.Direction != TagDirection.Memory)
        {
            var device = project.Devices.FirstOrDefault(d => d.Name.Equals(tag.Device, StringComparison.OrdinalIgnoreCase));
            if (device == null)
            {
                deviceErrors.Add(string.IsNullOrWhiteSpace(tag.Device)
                    ? "Input/Output tags must be mapped to a device."
                    : $"Device '{tag.Device}' is not defined.");
            }

            if (string.IsNullOrWhiteSpace(tag.Address))
                addressErrors.Add("Input/Output tags require a hardware address.");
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
                $"Multiple tags point to ({sample.Device}, {sample.Address}). Valid but potentially unintended.",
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
