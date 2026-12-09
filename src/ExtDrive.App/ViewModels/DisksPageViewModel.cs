using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ExtDrive.App.Localization;
using ExtDrive.App.Services;
using Microsoft.Win32;

namespace ExtDrive.App.ViewModels;

/// <summary>Disks page: cards, USB drives and images with their partitions.</summary>
public sealed partial class DisksPageViewModel : LocalizedViewModel
{
    private readonly DialogService _dialogs;

    public DisksPageViewModel(VolumeService volumes, DialogService dialogs)
    {
        Volumes = volumes;
        _dialogs = dialogs;
        volumes.Devices.CollectionChanged += (_, _) => OnPropertyChanged(nameof(IsEmpty));
        volumes.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(VolumeService.IsScanning))
            {
                OnPropertyChanged(nameof(IsEmpty));
            }
        };
    }

    public VolumeService Volumes { get; }

    public bool IsEmpty => Volumes.Devices.Count == 0 && !Volumes.IsScanning;

    public bool NotAdministrator => !VolumeService.IsAdministrator;

    public bool NativeMissing => !VolumeService.NativeAvailable;

    public string EmptyText => Volumes.ShowInternalDisks ? Loc.Get("Disks_EmptyAll") : Loc.Get("Disks_Empty");

    [RelayCommand]
    private Task RefreshAsync() => Volumes.RescanAsync();

    [RelayCommand]
    private async Task OpenImageAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.Get("Disks_OpenImage"),
            Filter = Loc.Get("Disks_ImageFilter") + "|*.img;*.ext2;*.ext3;*.ext4;*.sqfs;*.squashfs;*.bin;*.raw;*.iso|" + Loc.Get("Disks_AllFiles") + "|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() == true)
        {
            await Volumes.AddImageAsync(dialog.FileName);
        }
    }

    [RelayCommand]
    private Task RemoveImageAsync(DeviceItem? device) => device is null ? Task.CompletedTask : Volumes.RemoveImageAsync(device);

    [RelayCommand]
    private async Task OpenAsync(PartitionItem? partition)
    {
        if (partition is not null)
        {
            await Volumes.OpenAsync(partition);
        }
    }

    [RelayCommand]
    private async Task OpenReadOnlyAsync(PartitionItem? partition)
    {
        if (partition is not null)
        {
            await Volumes.OpenAsync(partition, readOnly: true);
        }
    }

    [RelayCommand]
    private async Task MountAsync(PartitionItem? partition)
    {
        if (partition is null)
        {
            return;
        }

        var volume = partition.OpenVolume ?? await Volumes.OpenAsync(partition, browse: false);
        if (volume is not null && await Volumes.MountAsync(volume) && volume.DriveLetter is { } letter)
        {
            OpenInExplorer(letter);
        }
    }

    [RelayCommand]
    private async Task CloseAsync(PartitionItem? partition)
    {
        if (partition?.OpenVolume is { } volume)
        {
            await Volumes.CloseAsync(volume);
        }
    }

    [RelayCommand]
    private void Check(PartitionItem? partition)
    {
        if (partition is not null)
        {
            Volumes.RequestCheck(partition);
        }
    }

    [RelayCommand]
    private async Task DetailsAsync(PartitionItem? partition)
    {
        if (partition is not null)
        {
            string text = $"{partition.FsText}\n{partition.SizeText} · {Loc.Format("Disk_Offset", partition.Source.Offset)}\n{partition.StateText}\n\n{partition.DetailsText}";
            await _dialogs.AlertAsync(partition.Title, text.Trim());
        }
    }

    [RelayCommand]
    private async Task EjectAsync(DeviceItem? device)
    {
        if (device is not null && await _dialogs.ConfirmAsync(Loc.Get("Eject_Title"), Loc.Format("Eject_Confirm", device.Title), Loc.Get("Eject_Button")))
        {
            await Volumes.EjectAsync(device);
        }
    }

    public static void OpenInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", path.EndsWith(':') ? path + "\\" : path) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
