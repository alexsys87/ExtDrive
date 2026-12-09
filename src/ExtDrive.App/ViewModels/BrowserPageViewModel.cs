using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ExtDrive.App.Localization;
using ExtDrive.App.Services;
using ExtDrive.Core.FileSystems;
using ExtDrive.Core.Operations;
using Microsoft.Win32;

namespace ExtDrive.App.ViewModels;

/// <summary>A row of the file list.</summary>
public sealed class BrowserItem
{
    public BrowserItem(FsEntry entry) => Entry = entry;

    public FsEntry Entry { get; }

    public string Name => Entry.Name;

    public bool IsDirectory => Entry.IsDirectory;

    public string Icon => Entry.Type switch
    {
        FsEntryType.Directory => "Folder24",
        FsEntryType.Symlink => "Link24",
        FsEntryType.File => "Document24",
        _ => "DocumentQuestionMark24",
    };

    public string SizeText => Entry.IsFile ? Formatting.Size(Entry.Size) : string.Empty;

    public long SortSize => Entry.IsFile ? Entry.Size : -1;

    public string ModifiedText => Entry.ModifiedUtc > DateTime.UnixEpoch ? Entry.ModifiedUtc.ToLocalTime().ToString("g", Loc.Instance.Culture) : string.Empty;

    public DateTime SortModified => Entry.ModifiedUtc;

    public string ModeText => Entry.ModeText;

    public string OwnerText => $"{Entry.Uid}:{Entry.Gid}";

    /// <summary>Directories first, then by name.</summary>
    public string SortName => (IsDirectory ? "0" : "1") + Name;
}

/// <summary>Internal clipboard: entries copied or cut in ExtDrive.</summary>
public sealed record ClipboardContent(OpenVolume Volume, IReadOnlyList<string> Paths, bool Cut);

/// <summary>File manager over an opened file system.</summary>
public sealed partial class BrowserPageViewModel : LocalizedViewModel
{
    private readonly VolumeService _volumes;
    private readonly DialogService _dialogs;
    private readonly Stack<string> _back = new();
    private CancellationTokenSource? _cts;
    private static ClipboardContent? _clipboard;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVolume), nameof(CanWrite), nameof(VolumeInfoText))]
    [NotifyCanExecuteChangedFor(nameof(UpCommand), nameof(RefreshCommand), nameof(NewFolderCommand), nameof(ImportFilesCommand),
        nameof(ImportFolderCommand), nameof(PasteCommand), nameof(MountCommand), nameof(UnmountCommand), nameof(CloseVolumeCommand),
        nameof(StartEditCommand), nameof(ApplyEditCommand), nameof(DiscardEditCommand))]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(CanStartEdit), nameof(EditInfoText))]
    private OpenVolume? _volume;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpCommand), nameof(BackCommand))]
    private string _currentPath = FsPath.Root;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenameCommand), nameof(DeleteCommand), nameof(ExportCommand), nameof(CopyCommand), nameof(CutCommand), nameof(PropertiesCommand), nameof(OpenCommand))]
    private IReadOnlyList<BrowserItem> _selection = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand), nameof(NewFolderCommand), nameof(RenameCommand), nameof(DeleteCommand),
        nameof(ImportFilesCommand), nameof(ImportFolderCommand), nameof(ExportCommand), nameof(CopyCommand), nameof(CutCommand),
        nameof(PasteCommand), nameof(PropertiesCommand), nameof(OpenCommand), nameof(StartEditCommand), nameof(ApplyEditCommand),
        nameof(DiscardEditCommand), nameof(CloseVolumeCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public BrowserPageViewModel(VolumeService volumes, DialogService dialogs)
    {
        _volumes = volumes;
        _dialogs = dialogs;
        volumes.Volumes.CollectionChanged += OnVolumesChanged;
        volumes.BrowseRequested += (_, v) =>
        {
            if (Volume != v)
            {
                Volume = v;
            }
        };
    }

    public ObservableCollection<OpenVolume> Volumes => _volumes.Volumes;

    public ObservableCollection<BrowserItem> Items { get; } = [];

    public bool HasVolume => Volume is not null;

    public bool CanWrite => Volume is { IsReadOnly: false };

    public bool IsIdle => !IsBusy;

    public string VolumeInfoText => Volume is null
        ? string.Empty
        : $"{Volume.KindText} · {Volume.AccessText} · {Volume.SpaceText}" + (Volume.DriveLetter is { } l ? $" · {Loc.Format("Browser_MountedAt", l)}" : string.Empty);

    public bool JournalPending => Volume?.JournalPending == true;

    private void OnVolumesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Volume is not null && !Volumes.Contains(Volume))
        {
            Volume = Volumes.FirstOrDefault();
        }
        else if (Volume is null && Volumes.Count > 0)
        {
            Volume = Volumes[^1];
        }
    }

    partial void OnVolumeChanged(OpenVolume? oldValue, OpenVolume? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnVolumePropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnVolumePropertyChanged;
        }

        _back.Clear();
        OnPropertyChanged(nameof(JournalPending));
        _ = NavigateAsync(FsPath.Root, remember: false);
    }

    private void OnVolumePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        OnPropertyChanged(nameof(VolumeInfoText));
        MountCommand.NotifyCanExecuteChanged();
        UnmountCommand.NotifyCanExecuteChanged();
        if (e.PropertyName is nameof(OpenVolume.Editor) or nameof(OpenVolume.HasChanges) or nameof(OpenVolume.EditInfoText))
        {
            OnPropertyChanged(nameof(CanWrite));
            OnPropertyChanged(nameof(IsEditing));
            OnPropertyChanged(nameof(CanStartEdit));
            OnPropertyChanged(nameof(EditInfoText));
            foreach (var command in new IRelayCommand[] { NewFolderCommand, ImportFilesCommand, ImportFolderCommand, PasteCommand, RenameCommand, DeleteCommand, CutCommand, PropertiesCommand })
            {
                command.NotifyCanExecuteChanged();
            }

            StartEditCommand.NotifyCanExecuteChanged();
            ApplyEditCommand.NotifyCanExecuteChanged();
            DiscardEditCommand.NotifyCanExecuteChanged();
        }
    }

    // ------------------------------------------------------------------ navigation

    public async Task NavigateAsync(string path, bool remember = true)
    {
        if (Volume is not { } volume)
        {
            Items.Clear();
            CurrentPath = FsPath.Root;
            return;
        }

        path = FsPath.Normalize(path);
        try
        {
            var entries = await Task.Run(() => volume.FileSystem.List(path));
            if (remember && path != CurrentPath)
            {
                _back.Push(CurrentPath);
            }

            CurrentPath = path;
            Items.Clear();
            foreach (var entry in entries.OrderBy(e => e.IsDirectory ? 0 : 1).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                Items.Add(new BrowserItem(entry));
            }

            StatusText = Loc.Format("Browser_Items", Items.Count);
            volume.RefreshSpace();
            OnPropertyChanged(nameof(VolumeInfoText));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            StatusText = ex.Message;
            if (path != FsPath.Root && remember)
            {
                await _dialogs.AlertAsync(Loc.Get("Error_Title"), ex.Message);
            }
        }
    }

    private bool CanGoUp() => HasVolume && CurrentPath != FsPath.Root;

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private Task UpAsync() => NavigateAsync(FsPath.GetParent(CurrentPath));

    private bool CanGoBack() => _back.Count > 0;

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private Task BackAsync() => _back.Count > 0 ? NavigateAsync(_back.Pop(), remember: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(HasVolume))]
    private Task RefreshAsync() => NavigateAsync(CurrentPath, remember: false);

    [RelayCommand]
    private Task GoToAsync(string? path) => NavigateAsync(path ?? FsPath.Root);

    private bool HasSelection() => Selection.Count > 0 && IsIdle;

    private bool HasSingleSelection() => Selection.Count == 1 && IsIdle;

    private bool CanModify() => CanWrite && IsIdle;

    private bool CanModifySelection() => CanWrite && HasSelection();

    /// <summary>Double click: enter a folder, follow a symlink, open a file with its Windows program (a copy).</summary>
    [RelayCommand(CanExecute = nameof(HasSingleSelection))]
    private async Task OpenAsync(BrowserItem? item)
    {
        item ??= Selection.Count > 0 ? Selection[0] : null;
        if (item is null || Volume is not { } volume)
        {
            return;
        }

        var entry = item.Entry;
        if (entry.IsSymlink)
        {
            try
            {
                string target = await Task.Run(() => volume.FileSystem.ReadLink(entry.Path));
                string resolved = target.StartsWith('/') ? target : FsPath.Combine(FsPath.GetParent(entry.Path), target);
                var real = await Task.Run(() => volume.FileSystem.TryStat(resolved));
                if (real is null)
                {
                    await _dialogs.AlertAsync(Loc.Get("Browser_Link"), Loc.Format("Browser_BrokenLink", target));
                    return;
                }

                entry = real;
            }
            catch (IOException ex)
            {
                await _dialogs.AlertAsync(Loc.Get("Error_Title"), ex.Message);
                return;
            }
        }

        if (entry.IsDirectory)
        {
            await NavigateAsync(entry.Path);
            return;
        }

        if (!entry.IsFile)
        {
            await _dialogs.AlertAsync(Loc.Get("Browser_Special"), Loc.Format("Browser_SpecialText", entry.ModeText));
            return;
        }

        // Opened from a temporary copy: changes there do not go back to the card.
        string folder = Path.Combine(Path.GetTempPath(), "ExtDrive", Guid.NewGuid().ToString("N")[..8]);
        bool ok = await RunTransferAsync(Loc.Format("Browser_Opening", entry.Name), t => t.Export(volume.FileSystem, [entry.Path], folder));
        string file = Path.Combine(folder, FileTransfer.WindowsName(entry.Name));
        if (ok && File.Exists(file))
        {
            try
            {
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true });
            }
        }
    }

    // ------------------------------------------------------------------ operations

    /// <summary>Runs a transfer in the background with progress, conflict questions and a report at the end.</summary>
    private async Task<bool> RunTransferAsync(string title, Action<FileTransfer> action, bool refresh = false)
    {
        if (IsBusy)
        {
            return false;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        IsBusy = true;
        Progress = 0;
        StatusText = title;
        ConflictChoice? forAll = null;
        var dispatcher = Application.Current.Dispatcher;
        var progress = new Progress<TransferProgress>(p =>
        {
            Progress = p.Fraction * 100;
            StatusText = $"{title} {p.CurrentPath}";
        });

        ConflictChoice Conflict(string path)
        {
            if (forAll is { } all)
            {
                return all;
            }

            var (choice, applyToAll) = dispatcher.InvokeAsync(() => _dialogs.ConflictAsync(path)).Task.Unwrap().GetAwaiter().GetResult();
            var result = choice switch
            {
                DialogChoice.Primary => ConflictChoice.Overwrite,
                DialogChoice.Secondary => ConflictChoice.Skip,
                _ => ConflictChoice.Cancel,
            };
            if (applyToAll && result != ConflictChoice.Cancel)
            {
                forAll = result;
            }

            return result;
        }

        var transfer = new FileTransfer(Conflict, progress, token)
        {
            ImportOwner = null,
        };
        bool success = true;
        try
        {
            await Task.Run(() => action(transfer), token);
            Volume?.FileSystem.Flush();
        }
        catch (OperationCanceledException)
        {
            success = false;
            StatusText = Loc.Get("Browser_Canceled");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            success = false;
            await _dialogs.AlertAsync(Loc.Get("Error_Title"), ex.Message);
        }
        finally
        {
            IsBusy = false;
            _cts.Dispose();
            _cts = null;
        }

        var report = transfer.Report;
        if (report.Errors.Count > 0 || report.Skipped.Count > 0)
        {
            var lines = new List<string>();
            if (report.Errors.Count > 0)
            {
                lines.Add(Loc.Format("Report_Errors", report.Errors.Count));
                lines.AddRange(report.Errors.Take(30));
            }

            if (report.Skipped.Count > 0)
            {
                lines.Add(Loc.Format("Report_Skipped", report.Skipped.Count));
                lines.AddRange(report.Skipped.Take(30));
            }

            await _dialogs.AlertAsync(title, string.Join(Environment.NewLine, lines));
        }

        if (success)
        {
            StatusText = Loc.Format("Report_Done", report.Files, report.Directories, Formatting.Size(report.Bytes));
        }

        if (refresh)
        {
            string status = StatusText;
            await NavigateAsync(CurrentPath, remember: false);
            StatusText = status;
        }

        return success;
    }

    private bool CanCancel() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task NewFolderAsync()
    {
        if (Volume is not { } volume)
        {
            return;
        }

        var name = await _dialogs.PromptAsync(Loc.Get("Browser_NewFolder"), Loc.Get("Browser_NewFolderName"), Loc.Get("Create"));
        if (name is null)
        {
            return;
        }

        if (!FsPath.IsValidName(name))
        {
            await _dialogs.AlertAsync(Loc.Get("Error_Title"), Loc.Get("Browser_InvalidName"));
            return;
        }

        await Guard(() => volume.FileSystem.CreateDirectory(FsPath.Combine(CurrentPath, name)));
        await NavigateAsync(CurrentPath, remember: false);
    }

    private bool CanRename() => CanWrite && HasSingleSelection();

    [RelayCommand(CanExecute = nameof(CanRename))]
    private async Task RenameAsync()
    {
        if (Volume is not { } volume || Selection.Count == 0 || Selection[0] is not { } item)
        {
            return;
        }

        var name = await _dialogs.PromptAsync(Loc.Get("Browser_Rename"), item.Name, Loc.Get("Browser_Rename"));
        if (name is null || name == item.Name)
        {
            return;
        }

        if (!FsPath.IsValidName(name))
        {
            await _dialogs.AlertAsync(Loc.Get("Error_Title"), Loc.Get("Browser_InvalidName"));
            return;
        }

        await Guard(() => volume.FileSystem.Rename(item.Entry.Path, FsPath.Combine(CurrentPath, name)));
        await NavigateAsync(CurrentPath, remember: false);
    }

    [RelayCommand(CanExecute = nameof(CanModifySelection))]
    private async Task DeleteAsync()
    {
        if (Volume is not { } volume || Selection.Count == 0)
        {
            return;
        }

        string message = Selection.Count == 1
            ? Loc.Format("Browser_DeleteOne", Selection[0].Name)
            : Loc.Format("Browser_DeleteMany", Selection.Count);
        if (!await _dialogs.ConfirmAsync(Loc.Get("Browser_DeleteTitle"), message, Loc.Get("Delete"), destructive: true))
        {
            return;
        }

        var paths = Selection.Select(s => s.Entry.Path).ToList();
        await RunTransferAsync(Loc.Get("Browser_Deleting"), t => t.Delete(volume.FileSystem, paths), refresh: true);
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task ImportFilesAsync()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = Loc.Get("Browser_ImportFiles") };
        if (dialog.ShowDialog() == true)
        {
            await ImportPathsAsync(dialog.FileNames);
        }
    }

    [RelayCommand(CanExecute = nameof(CanModify))]
    private async Task ImportFolderAsync()
    {
        var dialog = new OpenFolderDialog { Multiselect = true, Title = Loc.Get("Browser_ImportFolder") };
        if (dialog.ShowDialog() == true)
        {
            await ImportPathsAsync(dialog.FolderNames);
        }
    }

    /// <summary>Copies Windows files/folders (dialog, drag and drop, clipboard) into the current folder.</summary>
    public async Task ImportPathsAsync(IReadOnlyList<string> paths)
    {
        if (Volume is not { } volume || paths.Count == 0)
        {
            return;
        }

        if (volume.IsReadOnly)
        {
            await _dialogs.AlertAsync(Loc.Get("Error_Title"), Loc.Get("Browser_ReadOnly"));
            return;
        }

        string target = CurrentPath;
        await RunTransferAsync(Loc.Get("Browser_Copying"), t => t.Import(volume.FileSystem, paths, target), refresh: true);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task ExportAsync()
    {
        if (Volume is not { } volume || Selection.Count == 0)
        {
            return;
        }

        var dialog = new OpenFolderDialog { Title = Loc.Get("Browser_ExportTo") };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var paths = Selection.Select(s => s.Entry.Path).ToList();
        string folder = dialog.FolderName;
        if (await RunTransferAsync(Loc.Get("Browser_Exporting"), t => t.Export(volume.FileSystem, paths, folder)))
        {
            DisksPageViewModel.OpenInExplorer(folder);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Copy() => SetClipboard(cut: false);

    [RelayCommand(CanExecute = nameof(CanModifySelection))]
    private void Cut() => SetClipboard(cut: true);

    private void SetClipboard(bool cut)
    {
        if (Volume is { } volume && Selection.Count > 0)
        {
            _clipboard = new ClipboardContent(volume, Selection.Select(s => s.Entry.Path).ToList(), cut);
            StatusText = Loc.Format(cut ? "Browser_Cut" : "Browser_Copied", Selection.Count);
            PasteCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanPaste() => CanModify() && (_clipboard is not null || Clipboard.ContainsFileDropList());

    /// <summary>Pastes entries copied in ExtDrive (same or another volume) or files copied in Explorer.</summary>
    [RelayCommand(CanExecute = nameof(CanPaste))]
    private async Task PasteAsync()
    {
        if (Volume is not { } volume)
        {
            return;
        }

        string target = CurrentPath;
        if (_clipboard is { } clip && Volumes.Contains(clip.Volume))
        {
            if (clip.Cut && clip.Volume == volume)
            {
                await Guard(() =>
                {
                    foreach (var path in clip.Paths)
                    {
                        string destination = FsPath.Combine(target, FsPath.GetName(path));
                        if (destination != path)
                        {
                            volume.FileSystem.Rename(path, destination);
                        }
                    }
                });
                _clipboard = null;
                await NavigateAsync(CurrentPath, remember: false);
                return;
            }

            bool ok = await RunTransferAsync(Loc.Get("Browser_Copying"), t => t.Copy(clip.Volume.FileSystem, clip.Paths, volume.FileSystem, target), refresh: true);
            if (ok && clip.Cut)
            {
                await RunTransferAsync(Loc.Get("Browser_Deleting"), t => t.Delete(clip.Volume.FileSystem, clip.Paths), refresh: true);
                _clipboard = null;
            }

            return;
        }

        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList().Cast<string>().ToList();
            await ImportPathsAsync(files);
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task PropertiesAsync()
    {
        if (Volume is not { } volume || Selection.Count == 0)
        {
            return;
        }

        var first = Selection[0].Entry;
        string title = Selection.Count == 1 ? first.Name : Loc.Format("Browser_Selected", Selection.Count);
        if (first.IsSymlink)
        {
            try
            {
                title += " → " + await Task.Run(() => volume.FileSystem.ReadLink(first.Path));
            }
            catch (IOException)
            {
            }
        }

        bool anyDirectory = Selection.Any(s => s.IsDirectory);
        var result = await _dialogs.PermissionsAsync(title, first, anyDirectory, volume.IsReadOnly);
        if (result is null)
        {
            return;
        }

        var paths = Selection.Select(s => s.Entry.Path).ToList();
        await Guard(() =>
        {
            void Apply(string path, bool recurse)
            {
                var entry = volume.FileSystem.Stat(path);
                if (!entry.IsSymlink)
                {
                    volume.FileSystem.SetMode(path, result.Mode);
                }

                volume.FileSystem.SetOwner(path, result.Uid, result.Gid);
                if (recurse && entry.IsDirectory)
                {
                    foreach (var child in volume.FileSystem.List(path))
                    {
                        Apply(child.Path, true);
                    }
                }
            }

            foreach (var path in paths)
            {
                Apply(path, result.Recursive);
            }

            volume.FileSystem.Flush();
        });
        await NavigateAsync(CurrentPath, remember: false);
    }

    private async Task Guard(Action action)
    {
        try
        {
            await Task.Run(action);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _dialogs.AlertAsync(Loc.Get("Error_Title"), ex.Message);
        }
    }

    // ------------------------------------------------------------------ volume

    private bool CanMount() => Volume is { IsMounted: false };

    [RelayCommand(CanExecute = nameof(CanMount))]
    private async Task MountAsync()
    {
        if (Volume is { } volume && await _volumes.MountAsync(volume) && volume.DriveLetter is { } letter)
        {
            DisksPageViewModel.OpenInExplorer(letter);
        }
    }

    private bool CanUnmount() => Volume is { IsMounted: true };

    [RelayCommand(CanExecute = nameof(CanUnmount))]
    private Task UnmountAsync() => Volume is { } volume ? _volumes.UnmountAsync(volume) : Task.CompletedTask;

    private bool CanClose() => HasVolume && IsIdle;

    [RelayCommand(CanExecute = nameof(CanClose))]
    private Task CloseVolumeAsync() => Volume is { } volume ? _volumes.CloseAsync(volume) : Task.CompletedTask;

    // ------------------------------------------------------------------ SquashFS editing

    public bool IsEditing => Volume?.IsEditing == true;

    public bool CanStartEdit => Volume?.CanEdit == true;

    public string EditInfoText => Volume?.EditInfoText ?? string.Empty;

    private bool CanStartEditNow() => CanStartEdit && IsIdle;

    [RelayCommand(CanExecute = nameof(CanStartEditNow))]
    private async Task StartEditAsync()
    {
        if (Volume is { } volume && await _volumes.StartSquashEditAsync(volume))
        {
            await NavigateAsync(CurrentPath, remember: false);
        }
    }

    private bool CanDiscardEdit() => IsEditing && IsIdle;

    [RelayCommand(CanExecute = nameof(CanDiscardEdit))]
    private async Task DiscardEditAsync()
    {
        if (Volume is { } volume && await _volumes.DiscardSquashEditAsync(volume))
        {
            await NavigateAsync(CurrentPath, remember: false);
        }
    }

    private bool CanApplyEdit() => Volume is { HasChanges: true } && IsIdle;

    [RelayCommand(CanExecute = nameof(CanApplyEdit))]
    private async Task ApplyEditAsync()
    {
        if (Volume is not { } volume)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsBusy = true;
        Progress = 0;
        string path = CurrentPath;
        var progress = new Progress<Core.SquashFs.SquashFsApplyProgress>(p =>
        {
            Progress = p.Total > 0 ? p.Done * 100.0 / p.Total : 0;
            StatusText = p.Stage switch
            {
                "build" => Loc.Get("SquashApply_build"),
                "verify" => Loc.Get("SquashApply_verify"),
                "backup" => Loc.Get("SquashApply_backup"),
                "write" => Loc.Get("SquashApply_write"),
                "check" => Loc.Get("SquashApply_check"),
                "partition" => Loc.Get("SquashApply_partition"),
                _ => p.Stage,
            };
        });
        try
        {
            var reopened = await _volumes.ApplySquashEditAsync(volume, progress, _cts.Token);
            if (reopened is not null)
            {
                Volume = reopened;
                await NavigateAsync(path, remember: false);
            }
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
            _cts.Dispose();
            _cts = null;
            if (Volume is not null)
            {
                StatusText = Loc.Format("Browser_Items", Items.Count);
            }
        }
    }
}
