using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ExtDrive.App.Localization;
using ExtDrive.App.Services;

namespace ExtDrive.App.ViewModels;

/// <summary>Sample page: a counter with localized computed text and a confirmation dialog.</summary>
public sealed partial class HomePageViewModel : LocalizedViewModel
{
    private readonly DialogService _dialogs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ClicksText))]
    [NotifyCanExecuteChangedFor(nameof(ResetCommand))]
    private int _clicks;

    public HomePageViewModel(DialogService dialogs) => _dialogs = dialogs;

    public string ClicksText => Loc.Format("Home_Clicks", Clicks);

    [RelayCommand]
    private void Click() => Clicks++;

    private bool CanReset() => Clicks > 0;

    [RelayCommand(CanExecute = nameof(CanReset))]
    private async Task ResetAsync()
    {
        if (await _dialogs.ConfirmAsync(Loc.Get("Home_ResetTitle"), Loc.Get("Home_ResetMessage"), Loc.Get("Home_Reset"), destructive: true))
        {
            Clicks = 0;
        }
    }
}
