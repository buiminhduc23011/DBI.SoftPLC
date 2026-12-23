using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Studio.Behaviors;

public static class LogBehavior
{
    public static readonly DependencyProperty FollowProperty = DependencyProperty.RegisterAttached(
        "Follow", typeof(bool), typeof(LogBehavior), new PropertyMetadata(false, Changed));

    public static bool GetFollow(DependencyObject element) => (bool)element.GetValue(FollowProperty);
    public static void SetFollow(DependencyObject element, bool value) => element.SetValue(FollowProperty, value);

    private static void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not ListBox list) return;
        list.RemoveHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(FollowEnd));
        list.MouseDoubleClick -= OnDoubleClick;
        list.PreviewKeyDown -= OnKey;
        if ((bool)args.NewValue)
        {
            list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(FollowEnd));
            list.MouseDoubleClick += OnDoubleClick;
            list.PreviewKeyDown += OnKey;
        }
    }

    private static void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var list = (ListBox)sender;
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(list, source) is ListBoxItem { Content: LogEntry { HasLocation: true } entry } &&
            list.DataContext is InspectorViewModel inspector)
        {
            e.Handled = true;
            inspector.NavigateCommand.Execute(entry);
        }
    }

    private static void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is ListBox
            { SelectedItem: LogEntry { HasLocation: true } entry, DataContext: InspectorViewModel inspector })
        {
            e.Handled = true;
            inspector.NavigateCommand.Execute(entry);
        }
    }

    // Cho phép kỹ sư cuộn lên đọc log cũ mà không bị kéo về cuối.
    private static void FollowEnd(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer || e.ExtentHeightChange <= 0) return;
        var previousEnd = viewer.ScrollableHeight - e.ExtentHeightChange + e.ViewportHeightChange;
        if (viewer.VerticalOffset - e.VerticalChange >= previousEnd - 0.5)
            viewer.ScrollToBottom();
    }
}
