using System.Windows;
using DBI.Controller.Studio.Core.Services;

namespace DBI.Controller.Studio.Views;

public partial class TagImportWindow : Window
{
    public TagImportWindow(TagImportPreview preview)
    {
        InitializeComponent();
        DataContext = preview;
    }

    private void Apply(object sender, RoutedEventArgs e) => DialogResult = true;
}
