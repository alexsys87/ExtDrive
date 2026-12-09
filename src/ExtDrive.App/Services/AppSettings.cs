namespace ExtDrive.App.Services;

/// <summary>
/// Theme choice. Not named "ThemeMode": .NET 9+ WPF has System.Windows.ThemeMode,
/// and the two clash in files that import System.Windows.
/// </summary>
public enum AppTheme
{
    System,
    Light,
    Dark,
}

public enum LanguageMode
{
    System,
    English,
    Russian,
}

/// <summary>User preferences persisted between runs (settings.json).</summary>
public sealed class AppSettings
{
    /// <summary>Format version of settings.json, see <see cref="SettingsService"/> migrations.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; set; }

    public AppTheme Theme { get; set; } = AppTheme.System;

    public LanguageMode Language { get; set; } = LanguageMode.System;

    public WindowPlacement? Window { get; set; }

    /// <summary>Look for a new release on GitHub at startup (at most about once a day).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Also offer releases marked as pre-release. Off by default.</summary>
    public bool IncludePrereleaseUpdates { get; set; }

    /// <summary>When the last successful update check happened.</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>List internal (SATA/NVMe) disks too, not only cards, USB and external drives.</summary>
    public bool ShowInternalDisks { get; set; }

    /// <summary>Open file systems read-only unless asked otherwise.</summary>
    public bool OpenReadOnly { get; set; }

    /// <summary>Owner of files and folders created by ExtDrive (0 = root).</summary>
    public uint DefaultUid { get; set; }

    public uint DefaultGid { get; set; }

    /// <summary>Image files opened recently (shown on the Disks page).</summary>
    public List<string> RecentImages { get; set; } = [];
}

/// <summary>Main window bounds (in the "normal" state) and whether it was maximized.</summary>
public sealed class WindowPlacement
{
    public double Left { get; set; }

    public double Top { get; set; }

    public double Width { get; set; }

    public double Height { get; set; }

    public bool Maximized { get; set; }
}
