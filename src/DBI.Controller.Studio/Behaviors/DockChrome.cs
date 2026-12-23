using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvalonDock.Controls;

namespace DBI.Controller.Studio.Behaviors;

/// <summary>Giữ HeaderTemplate và lệnh của AvalonDock, thay phần viền TabItem mặc định của Windows.</summary>
public static class DockChrome
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(DockChrome), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject obj) => (bool)obj.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject obj, bool value) => obj.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not Control control) return;
        control.Loaded -= OnLoaded;
        if (!(bool)args.NewValue) return;
        control.Loaded += OnLoaded;
        if (control.IsLoaded) Apply(control);
    }

    private static void OnLoaded(object sender, RoutedEventArgs args) => Apply((Control)sender);

    private static void Apply(Control control)
    {
        if (control is not LayoutDocumentTabItem) return;
        DependencyObject? parent = control;
        while (parent != null && parent is not TabItem) parent = VisualTreeHelper.GetParent(parent);
        if (parent is TabItem item && item.TryFindResource("DocumentTabChrome") is ControlTemplate template &&
            item.Template != template)
        {
            item.Padding = item.Margin = new Thickness(0);
            item.Template = template;
        }
    }

    internal static void ApplyPane(object sender, RoutedEventArgs args)
    {
        if (sender is not Control control) return;
        control.Padding = control.Margin = new Thickness(0);
        if (control.Template?.FindName("ContentPanel", control) is not Border border) return;
        border.SetResourceReference(Border.BackgroundProperty, "CardBg");
        border.SetResourceReference(Border.BorderBrushProperty, "BorderColor");
        border.BorderThickness = new Thickness(1);
        border.Padding = border.Margin = new Thickness(0);
    }
}
