using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DBI.Controller.Studio.Converters;

/// <summary>
/// Chuỗi rỗng (hoặc null) → hiện placeholder; có nội dung → ẩn.
/// Dùng cho watermark của ô lọc Toolbox kiểu VS.
/// </summary>
public class EmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.IsNullOrEmpty(value as string) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("One-way binding only.");
}
