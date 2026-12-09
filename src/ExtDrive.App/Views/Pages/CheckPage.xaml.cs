using System.Windows.Controls;
using ExtDrive.App.ViewModels;

namespace ExtDrive.App.Views.Pages;

public partial class CheckPage : Page
{
    public CheckPage(CheckPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnOutputChanged(object sender, TextChangedEventArgs e) => OutputBox.ScrollToEnd();
}
