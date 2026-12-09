using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ExtDrive.App.Localization;
using ExtDrive.Core.Ext;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.SquashFs;
using ExtDrive.Core.Volumes;
using ExtDrive.Core.Windows;
using ExtDrive.Mount;

namespace ExtDrive.App.ViewModels;

/// <summary>A file system opened in ExtDrive (and possibly mounted as a drive).</summary>
public sealed partial class OpenVolume : LocalizedViewModel
{
    public OpenVolume(OpenedVolume volume, string title)
    {
        Volume = volume;
        Title = title;
    }

    public OpenedVolume Volume { get; }

    /// <summary>The editor while a SquashFS image is being edited, otherwise the opened file system.</summary>
    public IFileSystem FileSystem => (IFileSystem?)Editor ?? Volume.FileSystem;

    /// <summary>Changes to a SquashFS image staged on the PC (null when not editing).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(CanEdit), nameof(HasChanges), nameof(IsReadOnly), nameof(AccessText), nameof(SpaceText), nameof(EditInfoText))]
    private SquashFsEditor? _editor;

    /// <summary>Where the edited image goes and how large it may become.</summary>
    public SquashFsTarget? EditTarget { get; set; }

    public bool IsSquash => Volume.FileSystem is SquashFsFileSystem;

    public bool IsEditing => Editor is not null;

    public bool CanEdit => IsSquash && !IsEditing && !Source.IsSystemDisk;

    public bool HasChanges => Editor?.IsModified == true;

    private int _notifiedChanges = -1;

    partial void OnEditorChanged(SquashFsEditor? value) => _notifiedChanges = -1;

    /// <summary>Called by the editor (any thread) after a change; the UI hears only when "has changes" flips.</summary>
    public void NotifyEdited()
    {
        int state = HasChanges ? 1 : 0;
        if (Interlocked.Exchange(ref _notifiedChanges, state) == state)
        {
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(EditInfoText));
        }
        else
        {
            dispatcher.BeginInvoke(() =>
            {
                OnPropertyChanged(nameof(HasChanges));
                OnPropertyChanged(nameof(EditInfoText));
            });
        }
    }

    public string EditInfoText
    {
        get
        {
            if (Editor is not { } editor || EditTarget is not { } target)
            {
                return string.Empty;
            }

            string room = target switch
            {
                { IsWholeFile: true } => Loc.Get("SquashEdit_RoomFile"),
                { OverlayOffset: { } overlay } => Loc.Format("SquashEdit_RoomOverlay", target.OverlayKind ?? "?", Formatting.Size(overlay)),
                _ when target.MaxLength > target.Length => Loc.Format("SquashEdit_RoomGrow", Formatting.Size(target.Length), Formatting.Size(target.MaxLength)),
                _ => Loc.Format("SquashEdit_RoomFixed", Formatting.Size(target.Length)),
            };
            string state = editor.IsModified ? Loc.Get("SquashEdit_Pending") : Loc.Get("SquashEdit_NoChanges");
            return $"{state} {room}";
        }
    }

    public VolumeSource Source => Volume.Source;

    /// <summary>"SD card #2 · rootfs".</summary>
    public string Title { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DriveLetter), nameof(IsMounted), nameof(DisplayName))]
    private IMountedDrive? _mount;

    public string? DriveLetter => Mount?.MountPoint;

    public bool IsMounted => Mount is not null;

    public bool IsReadOnly => FileSystem.IsReadOnly;

    public string DisplayName => DriveLetter is null ? Title : $"{Title} ({DriveLetter})";

    public string KindText => FileSystem.Kind switch
    {
        FsKind.Ext2 => "ext2",
        FsKind.Ext3 => "ext3",
        FsKind.Ext4 => "ext4",
        FsKind.SquashFs => "SquashFS",
        _ => FileSystem.Kind.ToString(),
    };

    public string AccessText => IsReadOnly ? Loc.Get("Volume_ReadOnly") : Loc.Get("Volume_ReadWrite");

    /// <summary>Opened read-only although the journal was not replayed: recent changes may be missing.</summary>
    public bool JournalPending => FileSystem is ExtFileSystem { JournalPending: true } or ExtReader { JournalPending: true };

    public bool JournalReplayed => FileSystem is ExtFileSystem { JournalReplayed: true };

    public string SpaceText => Volume.FileSystem is SquashFsFileSystem sq
        ? Loc.Format("Volume_SquashInfo", sq.Compression, Formatting.Size(sq.BytesUsed)) + (IsEditing ? " · " + Loc.Get("SquashEdit_Editing") : string.Empty)
        : Loc.Format("Volume_Space", Formatting.Size(FileSystem.FreeBytes), Formatting.Size(FileSystem.TotalBytes));

    public void RefreshSpace() => OnPropertyChanged(nameof(SpaceText));

    public override string ToString() => DisplayName;
}

/// <summary>A partition in the list of the Disks page.</summary>
public sealed partial class PartitionItem : LocalizedViewModel
{
    public PartitionItem(DeviceItem device, ScannedPartition partition)
    {
        Device = device;
        Partition = partition;
    }

    public DeviceItem Device { get; }

    public ScannedPartition Partition { get; }

    public VolumeSource Source => Partition.Source;

    public FsProbeResult Probe => Partition.Probe;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpen), nameof(CanOpen), nameof(CanCheck), nameof(OpenText))]
    private OpenVolume? _openVolume;

    public bool IsOpen => OpenVolume is not null;

    public bool IsSupported => Probe.IsSupported;

    public bool IsExt => Probe.IsExt;

    public bool CanOpen => IsSupported && !IsOpen && (Probe.Ext?.CanOpen ?? true);

    public bool CanCheck => IsExt && !IsOpen;

    public string Title => Source.PartitionNumber > 0
        ? Loc.Format("Disk_Partition", Source.PartitionNumber)
        : Loc.Get("Disk_WholeDevice");

    public string FsText
    {
        get
        {
            string kind = Probe.Kind == FsKind.Unknown
                ? (Partition.Entry is { } e ? Loc.Format("Disk_UnknownType", e.TypeName) : Loc.Get("Disk_Empty"))
                : Probe.KindName;
            string label = Probe.Label.Length > 0 ? Probe.Label : Partition.Entry?.Name ?? string.Empty;
            return label.Length > 0 ? $"{kind} · {label}" : kind;
        }
    }

    public string SizeText => Formatting.Size(Source.Length);

    public string? WindowsDrive => Partition.WindowsDrive;

    public string OpenText => IsOpen ? Loc.Format("Disk_OpenedAs", OpenVolume!.DisplayName) : string.Empty;

    /// <summary>Health of the file system as recorded in its superblock.</summary>
    public PartitionState State
    {
        get
        {
            if (Probe.Ext is { } sb)
            {
                if (!sb.CanOpen)
                {
                    return PartitionState.Unsupported;
                }

                if (sb.NeedsRecovery)
                {
                    return PartitionState.NeedsRecovery;
                }

                if (sb.HasErrors)
                {
                    return PartitionState.Errors;
                }

                return sb.IsClean ? PartitionState.Clean : PartitionState.NotClean;
            }

            return Probe.Kind == FsKind.SquashFs ? PartitionState.ReadOnly : PartitionState.None;
        }
    }

    public string StateText => State switch
    {
        PartitionState.Clean => Loc.Get("State_Clean"),
        PartitionState.NotClean => Loc.Get("State_NotClean"),
        PartitionState.NeedsRecovery => Loc.Get("State_NeedsRecovery"),
        PartitionState.Errors => Loc.Get("State_Errors"),
        PartitionState.Unsupported => Loc.Format("State_Unsupported", string.Join(", ", Probe.Ext?.UnsupportedFeatures ?? [])),
        PartitionState.ReadOnly => Loc.Format("State_Squash", Probe.Squash?.Compression ?? "?"),
        _ => string.Empty,
    };

    public bool HasWarning => State is PartitionState.NeedsRecovery or PartitionState.Errors or PartitionState.NotClean or PartitionState.Unsupported;

    public string DetailsText
    {
        get
        {
            if (Probe.Ext is not { } sb)
            {
                return string.Empty;
            }

            var lines = new List<string>
            {
                Loc.Format("Details_Blocks", sb.BlockSize, Formatting.Size(sb.FreeBlocks * sb.BlockSize)),
                Loc.Format("Details_Uuid", sb.Uuid),
            };
            if (sb.LastMountedOn.Length > 0)
            {
                lines.Add(Loc.Format("Details_LastMountedOn", sb.LastMountedOn));
            }

            if (sb.LastWritten > DateTime.UnixEpoch)
            {
                lines.Add(Loc.Format("Details_LastWritten", sb.LastWritten.ToLocalTime()));
            }

            if (sb.ReadOnlyFeatures.Count > 0)
            {
                lines.Add(Loc.Format("Details_ReadOnlyFeatures", string.Join(", ", sb.ReadOnlyFeatures)));
            }

            lines.Add(Loc.Format("Details_Features", string.Join(" ", sb.FeatureNames)));
            return string.Join(Environment.NewLine, lines);
        }
    }
}

public enum PartitionState
{
    None,
    Clean,
    NotClean,
    NeedsRecovery,
    Errors,
    Unsupported,
    ReadOnly,
}

/// <summary>A disk or image in the list of the Disks page.</summary>
public sealed class DeviceItem : LocalizedViewModel
{
    public DeviceItem(ScannedDevice device)
    {
        Device = device;
        Partitions = new ObservableCollection<PartitionItem>(device.Partitions.Select(p => new PartitionItem(this, p)));
    }

    public ScannedDevice Device { get; }

    public ObservableCollection<PartitionItem> Partitions { get; }

    public bool IsImage => Device.ImagePath is not null;

    public bool CanEject => Device.Disk is { IsExternal: true };

    public string Title => Device.Title;

    public string Subtitle
    {
        get
        {
            var parts = new List<string> { Formatting.Size(Device.Size) };
            if (Device.Disk is { } disk)
            {
                parts.Add(BusText(disk));
                parts.Add(disk.Path);
                if (disk.IsSystem)
                {
                    parts.Add(Loc.Get("Disk_System"));
                }
            }
            else if (Device.ImagePath is { } path)
            {
                parts.Add(Loc.Get("Disk_Image"));
                parts.Add(path);
            }

            if (Device.Scheme != Core.Partitions.PartitionScheme.None)
            {
                parts.Add(Device.Scheme.ToString().ToUpperInvariant());
            }

            return string.Join(" · ", parts);
        }
    }

    public string? Error => Device.Error;

    public bool HasNoPartitions => Partitions.Count == 0 && Error is null;

    public string Icon => IsImage ? "DocumentCopy24" : Device.Disk?.BusType switch
    {
        StorageBusType.Sd or StorageBusType.Mmc => "Sim24",
        StorageBusType.Usb => "UsbStick24",
        _ => "HardDrive20",
    };

    private static string BusText(WindowsDisk disk) => disk.BusType switch
    {
        StorageBusType.Sd or StorageBusType.Mmc => Loc.Get("Bus_Sd"),
        StorageBusType.Usb => Loc.Get("Bus_Usb"),
        StorageBusType.Nvme => "NVMe",
        StorageBusType.Sata or StorageBusType.Ata => "SATA",
        StorageBusType.Virtual or StorageBusType.FileBackedVirtual => Loc.Get("Bus_Virtual"),
        _ => disk.BusType.ToString(),
    };
}
