using System.Globalization;
using System.Windows.Data;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Studio.Converters;

/// <summary>Toolbox, Inspector và cây dự án có thể nhận focus mà không đổi tài liệu đích.</summary>
public sealed class ActiveDocumentConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DocumentViewModelBase document ? document : Binding.DoNothing;
}
