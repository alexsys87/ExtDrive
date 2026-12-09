using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using ExtDrive.App.Localization;
using ExtDrive.App.ViewModels;
using ExtDrive.Core.Ext;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.Fsck;
using ExtDrive.Core.Volumes;
using ExtDrive.Core.Windows;
using ExtDrive.Mount;

namespace ExtDrive.App.Services;

/// <summary>
/// Disks, images and the file systems opened from them: scanning, opening (with the journal question), mounting
/// through WinFsp, checking with e2fsck and safe removal. All public members are used from the UI thread.
/// </summary>
public sealed partial class VolumeService : ObservableObject, IDisposable
{
    private readonly SettingsService _settings;
    private readonly DialogService _dialogs;
    private readonly HttpClient _http;
    private readonly WinFspMounter _mounter = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly List<string> _images = [];

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private string? _scanError;

    public VolumeService(SettingsService settings, DialogService dialogs, HttpClient http)
    {
        _settings = settings;
        _dialogs = dialogs;
        _http = http;
        _mounter.DriveIconPath = Environment.ProcessPath;
        _mounter.OperationFailed += (_, ex) => LastDriveError = ex.Message;
        foreach (var image in settings.Settings.RecentImages.Where(File.Exists).Take(10))
        {
            _images.Add(image);
        }
    }

    public ObservableCollection<DeviceItem> Devices { get; } = [];

    public ObservableCollection<OpenVolume> Volumes { get; } = [];

    /// <summary>Last error of a file operation on a mounted drive (for the status bar).</summary>
    public string? LastDriveError { get; private set; }

    /// <summary>Raised when a page should show a volume (Disks → Browser).</summary>
    public event EventHandler<OpenVolume>? BrowseRequested;

    /// <summary>Raised when the Check page should be opened for a partition.</summary>
    public event EventHandler<PartitionItem>? CheckRequested;

    public static bool IsAdministrator => OperatingSystem.IsWindows() && WindowsDisks.IsAdministrator();

    public static bool NativeAvailable => ExtFileSystem.IsNativeAvailable(out _);

    public static bool FsckAvailable => E2fsck.FindExecutable() is not null;

    public bool ShowInternalDisks
    {
        get => _settings.Settings.ShowInternalDisks;
        set
        {
            if (_settings.Settings.ShowInternalDisks != value)
            {
                _settings.Settings.ShowInternalDisks = value;
                _settings.Save();
                OnPropertyChanged();
                _ = RescanAsync();
            }
        }
    }

    // ------------------------------------------------------------------ scanning

    public async Task RescanAsync()
    {
        if (!await _scanGate.WaitAsync(0))
        {
            return; // a scan is running; device changes come in bursts
        }

        IsScanning = true;
        try
        {
            bool includeInternal = ShowInternalDisks;
            var images = _images.ToList();
            var (devices, error) = await Task.Run(() =>
            {
                var list = new List<ScannedDevice>();
                string? err = null;
                if (OperatingSystem.IsWindows())
                {
                    try
                    {
                        list.AddRange(DeviceScanner.ScanDisks(includeInternal));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        err = ex.Message;
                    }
                }

                foreach (var image in images)
                {
                    try
                    {
                        list.Add(DeviceScanner.ScanImage(image));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        list.Add(new ScannedDevice { Title = Path.GetFileName(image), Subtitle = image, ImagePath = image, Error = ex.Message });
                    }
                }

                return (list, err);
            });

            ScanError = error;
            Devices.Clear();
            foreach (var scanned in devices)
            {
                var item = new DeviceItem(scanned);
                foreach (var partition in item.Partitions)
                {
                    partition.OpenVolume = Volumes.FirstOrDefault(v => v.Source.Key == partition.Source.Key);
                }

                Devices.Add(item);
            }

            // Volumes whose disk disappeared (card pulled out) are closed.
            foreach (var orphan in Volumes.Where(v => !v.Source.IsImage && !devices.Any(d => d.Disk?.Number == v.Source.DiskNumber)).ToList())
            {
                await CloseAsync(orphan, silent: true);
            }
        }
        finally
        {
            IsScanning = false;
            _scanGate.Release();
        }
    }

    public async Task AddImageAsync(string path)
    {
        path = Path.GetFullPath(path);
        if (!_images.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            _images.Insert(0, path);
            _settings.Settings.RecentImages = _images.Take(10).ToList();
            _settings.Save();
        }

        await RescanAsync();
    }

    public async Task RemoveImageAsync(DeviceItem device)
    {
        if (device.Device.ImagePath is not { } path)
        {
            return;
        }

        foreach (var volume in Volumes.Where(v => string.Equals(v.Source.ImagePath, path, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            await CloseAsync(volume);
        }

        _images.RemoveAll(i => string.Equals(i, path, StringComparison.OrdinalIgnoreCase));
        _settings.Settings.RecentImages = _images.ToList();
        _settings.Save();
        await RescanAsync();
    }

    private PartitionItem? FindPartition(VolumeSource source) =>
        Devices.SelectMany(d => d.Partitions).FirstOrDefault(p => p.Source.Key == source.Key);

    // ------------------------------------------------------------------ open / close

    /// <summary>Opens a partition; asks what to do with an unreplayed journal. Null if cancelled or failed.</summary>
    public async Task<OpenVolume?> OpenAsync(PartitionItem partition, bool? readOnly = null, bool browse = true)
    {
        if (partition.OpenVolume is { } existing)
        {
            if (browse)
            {
                BrowseRequested?.Invoke(this, existing);
            }

            return existing;
        }

        // inline_data, casefold, large_dir, ea_inode: lwext4 does not open them, the C# reader does (read-only).
        bool managedReader = partition.Probe.Ext is { NeedsManagedReader: true };
        if (partition.IsExt && !managedReader && !NativeAvailable)
        {
            await _dialogs.AlertAsync(Loc.Get("Error_Title"), Loc.Get("Error_NativeMissing"));
            return null;
        }

        bool ro = readOnly ?? _settings.Settings.OpenReadOnly;
        if (partition.Source.IsSystemDisk || managedReader)
        {
            ro = true;
        }

        bool replay = true;
        if (partition.Probe.Ext is { NeedsRecovery: true } && !ro)
        {
            var choice = await _dialogs.ChooseAsync(
                Loc.Get("Journal_Title"),
                Loc.Get("Journal_Message"),
                Loc.Get("Journal_Replay"),
                Loc.Get("Journal_ReadOnly"));
            if (choice == DialogChoice.Cancel)
            {
                return null;
            }

            ro = choice == DialogChoice.Secondary;
            replay = choice == DialogChoice.Primary;
        }

        var options = new VolumeOpenOptions
        {
            ReadOnly = ro,
            ReplayJournal = replay,
            DefaultUid = _settings.Settings.DefaultUid,
            DefaultGid = _settings.Settings.DefaultGid,
        };

        OpenedVolume opened;
        try
        {
            opened = await Task.Run(() => OpenedVolume.Open(partition.Source, options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
            await _dialogs.AlertAsync(Loc.Get("Open_Failed"), ex.Message);
            return null;
        }

        string label = partition.Probe.Label.Length > 0 ? partition.Probe.Label : partition.Probe.KindName;
        var volume = new OpenVolume(opened, $"{partition.Device.Title} · {partition.Title} · {label}");
        Volumes.Add(volume);
        partition.OpenVolume = volume;

        if (volume.JournalReplayed)
        {
            await _dialogs.AlertAsync(Loc.Get("Journal_Title"), Loc.Get("Journal_Replayed"));
        }
        else if (volume.FileSystem is ExtReader { JournalReplayed: true } reader)
        {
            await _dialogs.AlertAsync(Loc.Get("Journal_Title"),
                Loc.Format("Journal_ReplayedInMemory", string.Join(", ", reader.Superblock.ManagedReadFeatures)));
        }

        if (browse)
        {
            BrowseRequested?.Invoke(this, volume);
        }

        return volume;
    }

    public async Task CloseAsync(OpenVolume volume, bool silent = false)
    {
        if (!Volumes.Contains(volume))
        {
            return;
        }

        if (volume.Mount is { } mount)
        {
            await Task.Run(mount.Dispose);
            volume.Mount = null;
        }

        try
        {
            await Task.Run(volume.Volume.Dispose);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            if (!silent)
            {
                await _dialogs.AlertAsync(Loc.Get("Error_Title"), ex.Message);
            }
        }

        Volumes.Remove(volume);
        if (FindPartition(volume.Source) is { } partition)
        {
            partition.OpenVolume = null;
        }

        if (!silent)
        {
            await RescanAsync();
        }
    }

    public void RequestCheck(PartitionItem partition) => CheckRequested?.Invoke(this, partition);

    // ------------------------------------------------------------------ mounting

    public async Task<bool> MountAsync(OpenVolume volume, string? letter = null)
    {
        if (volume.IsMounted)
        {
            return true;
        }

        if (!WinFspMounter.IsAvailable && !await InstallWinFspAsync())
        {
            return false;
        }

        try
        {
            string label = volume.FileSystem.Label.Length > 0 ? volume.FileSystem.Label : volume.KindText;
            volume.Mount = await Task.Run(() => _mounter.Mount(volume.FileSystem, label, letter));
            return true;
        }
        catch (InvalidOperationException ex)
        {
            await _dialogs.AlertAsync(Loc.Get("Mount_Failed"), ex.Message);
            return false;
        }
    }

    public async Task UnmountAsync(OpenVolume volume)
    {
        if (volume.Mount is { } mount)
        {
            await Task.Run(mount.Dispose);
            volume.Mount = null;
            await Task.Run(volume.FileSystem.Flush);
        }
    }

    /// <summary>Offers to download and install WinFsp; true when it is installed afterwards.</summary>
    public async Task<bool> InstallWinFspAsync()
    {
        if (!await _dialogs.ConfirmAsync(Loc.Get("WinFsp_Title"), Loc.Get("WinFsp_Missing"), Loc.Get("WinFsp_Install")))
        {
            return false;
        }

        try
        {
            bool ok = await WinFspSetup.DownloadAndInstallAsync(_http, null, CancellationToken.None);
            if (!ok)
            {
                await _dialogs.AlertAsync(Loc.Get("WinFsp_Title"), Loc.Get("WinFsp_NotInstalled"));
            }

            OnPropertyChanged(nameof(WinFspText));
            return ok;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or TaskCanceledException)
        {
            await _dialogs.AlertAsync(Loc.Get("WinFsp_Title"), Loc.Format("WinFsp_Failed", ex.Message));
            return false;
        }
    }

    public string WinFspText => WinFspSetup.InstalledVersion is { } v ? Loc.Format("WinFsp_Installed", v) : Loc.Get("WinFsp_NotFound");

    // ------------------------------------------------------------------ e2fsck

    /// <summary>
    /// Runs e2fsck on a partition that is not open. On a disk the Windows volumes of the partition stay locked
    /// meanwhile, so that nothing remounts it.
    /// </summary>
    public async Task<FsckResult> RunFsckAsync(PartitionItem partition, FsckMode mode, IProgress<FsckProgress>? progress, Action<string>? output, CancellationToken cancellationToken)
    {
        if (partition.OpenVolume is { } open)
        {
            await CloseAsync(open, silent: true);
        }

        VolumeLock? volumeLock = null;
        try
        {
            if (!partition.Source.IsImage && OperatingSystem.IsWindows() && mode != FsckMode.CheckOnly)
            {
                var source = partition.Source;
                var lck = await Task.Run(() => WindowsDisks.LockVolumes(source.DiskNumber, source.Offset, source.Length));
                if (lck.Failed.Count > 0)
                {
                    lck.Dispose();
                    throw new IOException(Loc.Get("Fsck_VolumeBusy"));
                }

                volumeLock = lck;
            }

            return await Task.Run(() => E2fsck.RunAsync(partition.Source, mode, progress, output, cancellationToken: cancellationToken), cancellationToken);
        }
        finally
        {
            volumeLock?.Dispose();
        }
    }

    // ------------------------------------------------------------------ safe removal

    public async Task EjectAsync(DeviceItem device)
    {
        if (device.Device.Disk is not { } disk || !OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var volume in Volumes.Where(v => v.Source.DiskNumber == disk.Number && !v.Source.IsImage).ToList())
        {
            await CloseAsync(volume, silent: true);
        }

        string? error = await Task.Run(() => WindowsDisks.Eject(disk.Number));
        if (error is null)
        {
            await _dialogs.AlertAsync(Loc.Get("Eject_Title"), Loc.Format("Eject_Done", device.Title));
        }
        else
        {
            await _dialogs.AlertAsync(Loc.Get("Eject_Title"), Loc.Format("Eject_Failed", error));
        }

        await RescanAsync();
    }

    public void Dispose()
    {
        foreach (var volume in Volumes.ToList())
        {
            try
            {
                volume.Mount?.Dispose();
                volume.Volume.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        Volumes.Clear();
        _scanGate.Dispose();
    }
}
