using System.Windows.Controls;
using ExtDrive.App.ViewModels;

namespace ExtDrive.App.Views.Pages;

public partial class HomePage : Page
{
    public HomePage(HomePageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
