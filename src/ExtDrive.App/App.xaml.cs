using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using ExtDrive.App.Localization;
using ExtDrive.App.Services;
using ExtDrive.App.ViewModels;
using ExtDrive.App.Views;
using ExtDrive.App.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Wpf.Ui;

namespace ExtDrive.App;

public partial class App : Application
{
    private ServiceProvider? _services;

    /// <summary>Started by CI with <see cref="SmokeTest.Argument"/>: no dialogs, the exit code is the result.</summary>
    public static bool IsSmokeTest { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        IsSmokeTest = e.Args.Contains(SmokeTest.Argument, StringComparer.OrdinalIgnoreCase);
        DispatcherUnhandledException += OnUnhandledException;

        int diskTest = Array.FindIndex(e.Args, a => string.Equals(a, DiskTest.Argument, StringComparison.OrdinalIgnoreCase));
        if (diskTest >= 0 && diskTest + 1 < e.Args.Length)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string image = e.Args[diskTest + 1];
            Dispatcher.BeginInvoke(async () => Shutdown(await Task.Run(() => DiskTest.RunAsync(image))));
            return;
        }

        int mountTest = Array.FindIndex(e.Args, a => string.Equals(a, MountTest.Argument, StringComparison.OrdinalIgnoreCase));
        if (mountTest >= 0 && mountTest + 1 < e.Args.Length)
        {
            // CI: no window, the exit code is the result.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string image = e.Args[mountTest + 1];
            string? mode = mountTest + 2 < e.Args.Length ? e.Args[mountTest + 2] : null;
            Dispatcher.BeginInvoke(async () => Shutdown(await Task.Run(() => MountTest.RunAsync(image, mode))));
            return;
        }

        _services = ConfigureServices();
        var settings = _services.GetRequiredService<SettingsService>();

        // Language first: windows and pages created below read their texts at construction.
        AppearanceService.ApplyLanguage(settings.Settings.Language);

        var window = _services.GetRequiredService<MainWindow>();
        var appearance = _services.GetRequiredService<AppearanceService>();
        appearance.Attach(window);
        appearance.ApplyTheme(settings.Settings.Theme);

        MainWindow = window;
        window.Show();

        if (IsSmokeTest)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () => Shutdown(await SmokeTest.RunAsync(window, appearance)));
            return;
        }

        _ = _services.GetRequiredService<UpdateService>().CheckOnStartupAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.Dispose();
        base.OnExit(e);
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        services.AddSingleton(_ =>
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ExtDrive/1.0");
            return client;
        });

        services.AddSingleton<SettingsService>();
        services.AddSingleton<AppearanceService>();
        services.AddSingleton<IContentDialogService, ContentDialogService>();
        services.AddSingleton<DialogService>();
        services.AddSingleton<UpdateService>();
        services.AddSingleton<VolumeService>();

        services.AddSingleton<DisksPageViewModel>();
        services.AddSingleton<BrowserPageViewModel>();
        services.AddSingleton<CheckPageViewModel>();
        services.AddSingleton<SettingsPageViewModel>();
        services.AddSingleton<DisksPage>();
        services.AddSingleton<BrowserPage>();
        services.AddSingleton<CheckPage>();
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var log = WriteErrorLog(e.Exception);
        var message = e.Exception.Message;
        if (log != null)
        {
            message += Environment.NewLine + Environment.NewLine + log;
        }

        e.Handled = true;
        if (IsSmokeTest)
        {
            // No dialog on a CI runner: the error is in error.log and the exit code fails the step.
            Shutdown(2);
            return;
        }

        MessageBox.Show(message, Loc.Get("Error_Title"), MessageBoxButton.OK, MessageBoxImage.Error);
    }

    /// <summary>Appends the full exception to %LOCALAPPDATA%\ExtDrive\error.log; returns the log path.</summary>
    private static string? WriteErrorLog(Exception exception)
    {
        try
        {
            var path = Path.Combine(SettingsService.DataFolder, "error.log");
            Directory.CreateDirectory(SettingsService.DataFolder);
            File.AppendAllText(path, $"[{DateTime.Now:O}] {exception}{Environment.NewLine}{Environment.NewLine}");
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
