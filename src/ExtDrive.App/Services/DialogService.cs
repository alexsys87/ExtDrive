using System.Windows;
using System.Windows.Controls;
using ExtDrive.App.Localization;
using ExtDrive.Core.FileSystems;
using Wpf.Ui;
using Wpf.Ui.Controls;
using CheckBox = System.Windows.Controls.CheckBox;
using Grid = System.Windows.Controls.Grid;
using ScrollViewer = System.Windows.Controls.ScrollViewer;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace ExtDrive.App.Services;

/// <summary>Answer of a three-button dialog.</summary>
public enum DialogChoice
{
    Primary,
    Secondary,
    Cancel,
}

/// <summary>Permissions/owner edited in the properties dialog.</summary>
public sealed record PermissionsResult(uint Mode, uint Uid, uint Gid, bool Recursive);

/// <summary>Fluent ContentDialogs shown in MainWindow's ContentDialogHost.</summary>
public sealed class DialogService
{
    private readonly IContentDialogService _contentDialogs;

    public DialogService(IContentDialogService contentDialogs) => _contentDialogs = contentDialogs;

    private static TextBlock Text(string message) => new()
    {
        Text = message,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 480,
    };

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText, bool destructive = false, string? closeText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Text(message),
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText ?? Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };

        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary;
    }

    /// <summary>Two choices and Cancel.</summary>
    public async Task<DialogChoice> ChooseAsync(string title, string message, string primaryText, string secondaryText, string? closeText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = Text(message),
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
            CloseButtonText = closeText ?? Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        return await _contentDialogs.ShowAsync(dialog, CancellationToken.None) switch
        {
            ContentDialogResult.Primary => DialogChoice.Primary,
            ContentDialogResult.Secondary => DialogChoice.Secondary,
            _ => DialogChoice.Cancel,
        };
    }

    /// <summary>Asks for a line of text (new folder name, rename); null if cancelled.</summary>
    public async Task<string?> PromptAsync(string title, string initial, string primaryText)
    {
        var box = new Wpf.Ui.Controls.TextBox { Text = initial, MinWidth = 380 };
        box.Loaded += (_, _) =>
        {
            box.Focus();
            int dot = initial.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : initial.Length);
        };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = primaryText,
            CloseButtonText = Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null;
    }

    /// <summary>Shows a message with a single close button.</summary>
    public async Task AlertAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new ScrollViewer
            {
                Content = Text(message),
                MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
            CloseButtonText = Loc.Get("Close"),
        };
        await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
    }

    /// <summary>An existing item is in the way: overwrite or skip, optionally for all further conflicts.</summary>
    public async Task<(DialogChoice Choice, bool ForAll)> ConflictAsync(string path)
    {
        var all = new CheckBox { Content = Loc.Get("Conflict_ForAll"), Margin = new Thickness(0, 12, 0, 0) };
        var panel = new StackPanel();
        panel.Children.Add(Text(Loc.Format("Conflict_Message", path)));
        panel.Children.Add(all);
        var dialog = new ContentDialog
        {
            Title = Loc.Get("Conflict_Title"),
            Content = panel,
            PrimaryButtonText = Loc.Get("Conflict_Overwrite"),
            SecondaryButtonText = Loc.Get("Conflict_Skip"),
            CloseButtonText = Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Secondary,
            PrimaryButtonAppearance = ControlAppearance.Danger,
        };
        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        var choice = result switch
        {
            ContentDialogResult.Primary => DialogChoice.Primary,
            ContentDialogResult.Secondary => DialogChoice.Secondary,
            _ => DialogChoice.Cancel,
        };
        return (choice, all.IsChecked == true);
    }

    /// <summary>Permissions and owner of one or more entries; null if cancelled.</summary>
    public async Task<PermissionsResult?> PermissionsAsync(string title, FsEntry first, bool allowRecursive, bool readOnly)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var checks = new CheckBox[9];
        string[] who = [Loc.Get("Perm_Owner"), Loc.Get("Perm_Group"), Loc.Get("Perm_Others")];
        string[] what = [Loc.Get("Perm_Read"), Loc.Get("Perm_Write"), Loc.Get("Perm_Execute")];
        var bitsPanel = new StackPanel();
        for (int w = 0; w < 3; w++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = who[w], Width = 110, VerticalAlignment = VerticalAlignment.Center });
            for (int b = 0; b < 3; b++)
            {
                int index = (w * 3) + b;
                var check = new CheckBox
                {
                    Content = what[b],
                    MinWidth = 110,
                    IsChecked = (first.Mode & (1u << (8 - index))) != 0,
                    IsEnabled = !readOnly,
                };
                checks[index] = check;
                row.Children.Add(check);
            }

            bitsPanel.Children.Add(row);
        }

        var octal = new Wpf.Ui.Controls.TextBox { Text = FsMode.ToOctal(first.Mode), Width = 120, IsReadOnly = readOnly };
        var uid = new Wpf.Ui.Controls.TextBox { Text = first.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture), Width = 120, IsReadOnly = readOnly };
        var gid = new Wpf.Ui.Controls.TextBox { Text = first.Gid.ToString(System.Globalization.CultureInfo.InvariantCulture), Width = 120, IsReadOnly = readOnly };
        var recursive = new CheckBox { Content = Loc.Get("Perm_Recursive"), Visibility = allowRecursive && !readOnly ? Visibility.Visible : Visibility.Collapsed };

        bool syncing = false;
        void FromChecks()
        {
            if (syncing)
            {
                return;
            }

            syncing = true;
            uint mode = (FsMode.ParseOctal(octal.Text) ?? first.Mode) & ~0x1FFu;
            for (int i = 0; i < 9; i++)
            {
                if (checks[i].IsChecked == true)
                {
                    mode |= 1u << (8 - i);
                }
            }

            octal.Text = FsMode.ToOctal(mode);
            syncing = false;
        }

        void FromOctal()
        {
            if (syncing || FsMode.ParseOctal(octal.Text) is not { } mode)
            {
                return;
            }

            syncing = true;
            for (int i = 0; i < 9; i++)
            {
                checks[i].IsChecked = (mode & (1u << (8 - i))) != 0;
            }

            syncing = false;
        }

        foreach (var c in checks)
        {
            c.Checked += (_, _) => FromChecks();
            c.Unchecked += (_, _) => FromChecks();
        }

        octal.TextChanged += (_, _) => FromOctal();

        var panel = new StackPanel { MinWidth = 420 };
        panel.Children.Add(new TextBlock
        {
            Text = Loc.Format("Perm_Info", first.ModeText, first.Uid, first.Gid, first.ModifiedUtc.ToLocalTime(), first.Inode),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });
        panel.Children.Add(bitsPanel);
        panel.Children.Add(Labeled(Loc.Get("Perm_Octal"), octal));
        panel.Children.Add(Labeled(Loc.Get("Perm_Uid"), uid));
        panel.Children.Add(Labeled(Loc.Get("Perm_Gid"), gid));
        panel.Children.Add(recursive);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = readOnly ? string.Empty : Loc.Get("Apply"),
            CloseButtonText = readOnly ? Loc.Get("Close") : Loc.Get("Cancel"),
            DefaultButton = readOnly ? ContentDialogButton.Close : ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !readOnly,
        };
        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        if (result != ContentDialogResult.Primary || readOnly)
        {
            return null;
        }

        var parsedMode = FsMode.ParseOctal(octal.Text);
        if (parsedMode is null || !uint.TryParse(uid.Text, out var u) || !uint.TryParse(gid.Text, out var g))
        {
            await AlertAsync(Loc.Get("Error_Title"), Loc.Get("Perm_Invalid"));
            return null;
        }

        return new PermissionsResult(parsedMode.Value, u, g, recursive.IsChecked == true);
    }

    private static FrameworkElement Labeled(string label, FrameworkElement control)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock { Text = label, Width = 180, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(control);
        return row;
    }
}
