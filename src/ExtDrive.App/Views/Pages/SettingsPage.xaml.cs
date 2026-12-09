using System.Windows.Controls;
using ExtDrive.App.ViewModels;

namespace ExtDrive.App.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage(SettingsPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
