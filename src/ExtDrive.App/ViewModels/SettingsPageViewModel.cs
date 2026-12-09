using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ExtDrive.App.Localization;
using ExtDrive.App.Services;

namespace ExtDrive.App.ViewModels;

public sealed partial class SettingsPageViewModel : LocalizedViewModel
{
    private readonly SettingsService _settings;
    private readonly AppearanceService _appearance;
    private readonly DialogService _dialogs;
    private readonly UpdateService _updates;
    private readonly VolumeService _volumes;

    [ObservableProperty]
    private LocalizedOption<AppTheme> _selectedTheme;

    [ObservableProperty]
    private LocalizedOption<LanguageMode> _selectedLanguage;

    public SettingsPageViewModel(SettingsService settings, AppearanceService appearance, DialogService dialogs, UpdateService updates, VolumeService volumes)
    {
        _volumes = volumes;
        _settings = settings;
        _appearance = appearance;
        _dialogs = dialogs;
        _updates = updates;
        Updates = updates;
        updates.PropertyChanged += OnUpdatesChanged;

        Themes = Enum.GetValues<AppTheme>().Select(t => new LocalizedOption<AppTheme>(t, $"Theme_{t}")).ToList();
        Languages =
        [
            new LocalizedOption<LanguageMode>(LanguageMode.System, "Language_System"),
            new LocalizedOption<LanguageMode>(LanguageMode.English, "Language_English"),
            new LocalizedOption<LanguageMode>(LanguageMode.Russian, "Language_Russian"),
        ];

        _selectedTheme = Themes.First(t => t.Value == settings.Settings.Theme);
        _selectedLanguage = Languages.First(l => l.Value == settings.Settings.Language);
    }

    public UpdateService Updates { get; }

    public VolumeService Volumes => _volumes;

    public bool OpenReadOnly
    {
        get => _settings.Settings.OpenReadOnly;
        set
        {
            _settings.Settings.OpenReadOnly = value;
            _settings.Save();
            OnPropertyChanged();
        }
    }

    public string DefaultOwner
    {
        get => $"{_settings.Settings.DefaultUid}:{_settings.Settings.DefaultGid}";
        set
        {
            var parts = (value ?? string.Empty).Split(':');
            if (parts.Length == 2 && uint.TryParse(parts[0], out var uid) && uint.TryParse(parts[1], out var gid))
            {
                _settings.Settings.DefaultUid = uid;
                _settings.Settings.DefaultGid = gid;
                _settings.Save();
            }

            OnPropertyChanged();
        }
    }

    public string WinFspText => _volumes.WinFspText;

    public bool WinFspMissing => !Mount.WinFspMounter.IsAvailable;

    public string ToolsText => Loc.Format(
        "Settings_ToolsStatus",
        VolumeService.NativeAvailable ? Loc.Get("Settings_Found") : Loc.Get("Settings_Missing"),
        VolumeService.FsckAvailable ? Loc.Get("Settings_Found") : Loc.Get("Settings_Missing"));

    [RelayCommand]
    private async Task InstallWinFspAsync()
    {
        await _volumes.InstallWinFspAsync();
        OnPropertyChanged(nameof(WinFspText));
        OnPropertyChanged(nameof(WinFspMissing));
    }

    public IReadOnlyList<LocalizedOption<AppTheme>> Themes { get; }

    public IReadOnlyList<LocalizedOption<LanguageMode>> Languages { get; }

    public string VersionText => Loc.Format(
        "Settings_Version",
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?",
        RuntimeInformation.FrameworkDescription.Replace(".NET ", string.Empty, StringComparison.Ordinal));

    private bool CanCheckForUpdates() => !_updates.IsBusy;

    private bool CanDownloadUpdate() => _updates.CanDownload;

    private bool CanInstallUpdate() => _updates.HasDownload;

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => _updates.CheckAsync();

    [RelayCommand(CanExecute = nameof(CanDownloadUpdate))]
    private Task DownloadUpdateAsync() => _updates.DownloadAsync();

    [RelayCommand]
    private void CancelUpdate() => _updates.Cancel();

    [RelayCommand]
    private void OpenReleasePage() => _updates.OpenReleasePage();

    [RelayCommand]
    private void ShowUpdateInFolder() => _updates.ShowDownloadInFolder();

    /// <summary>Runs the downloaded MSI and closes the app so the installer can replace it.</summary>
    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task InstallUpdateAsync()
    {
        if (await _dialogs.ConfirmAsync(Loc.Get("Update_InstallConfirmTitle"), Loc.Get("Update_InstallConfirmMessage"), Loc.Get("Update_Install"))
            && _updates.StartInstaller())
        {
            System.Windows.Application.Current.Shutdown();
        }
    }

    private void OnUpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UpdateService.State) or nameof(UpdateService.LastCheck) or nameof(UpdateService.Download))
        {
            CheckForUpdatesCommand.NotifyCanExecuteChanged();
            DownloadUpdateCommand.NotifyCanExecuteChanged();
            InstallUpdateCommand.NotifyCanExecuteChanged();
        }
    }

    partial void OnSelectedThemeChanged(LocalizedOption<AppTheme> value)
    {
        _settings.Settings.Theme = value.Value;
        _settings.Save();
        _appearance.ApplyTheme(value.Value);
    }

    partial void OnSelectedLanguageChanged(LocalizedOption<LanguageMode> value)
    {
        _settings.Settings.Language = value.Value;
        _settings.Save();
        AppearanceService.ApplyLanguage(value.Value);
    }
}
