using System.Windows;
using DBI.Controller.Studio.Core.ViewModels;

namespace DBI.Controller.Studio.Views;

public partial class DeploymentReviewWindow : Window
{
    private readonly DeploymentReviewViewModel _review;

    public DeploymentReviewWindow(DeploymentReviewViewModel review)
    {
        InitializeComponent();
        DataContext = _review = review;
        if (review.Comparison.ReadOnly)
        {
            ApplyButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = "Close";
        }
    }

    private void Apply(object sender, RoutedEventArgs e)
    {
        if (_review.CanApply) DialogResult = true;
    }
}
