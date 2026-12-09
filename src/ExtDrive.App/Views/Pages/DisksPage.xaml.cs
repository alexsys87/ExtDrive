using System.Windows.Controls;
using ExtDrive.App.ViewModels;

namespace ExtDrive.App.Views.Pages;

public partial class DisksPage : Page
{
    private bool _scanned;

    public DisksPage(DisksPageViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            if (!_scanned)
            {
                _scanned = true;
                await viewModel.Volumes.RescanAsync();
            }
        };
    }
}
