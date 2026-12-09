using ExtDrive.App.Localization;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace ExtDrive.App.Services;

/// <summary>Confirmation dialogs as Fluent ContentDialog shown in MainWindow's ContentDialogHost.</summary>
public sealed class DialogService
{
    private readonly IContentDialogService _contentDialogs;

    public DialogService(IContentDialogService contentDialogs) => _contentDialogs = contentDialogs;

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText, bool destructive = false, string? closeText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new System.Windows.Controls.TextBlock { Text = message, TextWrapping = System.Windows.TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText ?? Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };

        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary;
    }
}
