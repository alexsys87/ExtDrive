using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ExtDrive.App.Localization;
using ExtDrive.App.Services;
using ExtDrive.Core.Fsck;

namespace ExtDrive.App.ViewModels;

/// <summary>Check and repair of ext2/3/4 with e2fsck, journal replay after an unsafe removal.</summary>
public sealed partial class CheckPageViewModel : LocalizedViewModel
{
    private readonly VolumeService _volumes;
    private readonly DialogService _dialogs;
    private readonly StringBuilder _log = new();
    private CancellationTokenSource? _cts;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand))]
    [NotifyPropertyChangedFor(nameof(SelectedInfo))]
    private PartitionItem? _selected;

    [ObservableProperty]
    private LocalizedOption<FsckMode> _mode;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunCommand), nameof(CancelCommand))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isRunning;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _output = string.Empty;

    [ObservableProperty]
    private string _resultText = string.Empty;

    [ObservableProperty]
    private bool _resultOk;

    [ObservableProperty]
    private bool _hasResult;

    public CheckPageViewModel(VolumeService volumes, DialogService dialogs)
    {
        _volumes = volumes;
        _dialogs = dialogs;
        Modes =
        [
            new LocalizedOption<FsckMode>(FsckMode.CheckOnly, "Fsck_ModeCheck"),
            new LocalizedOption<FsckMode>(FsckMode.Repair, "Fsck_ModeRepair"),
            new LocalizedOption<FsckMode>(FsckMode.ReplayJournal, "Fsck_ModeJournal"),
        ];
        _mode = Modes[0];
        volumes.Devices.CollectionChanged += (_, _) => RefreshPartitions();
        volumes.CheckRequested += (_, p) =>
        {
            RefreshPartitions();
            Selected = Partitions.FirstOrDefault(x => x.Source.Key == p.Source.Key);
            Mode = p.State == PartitionState.NeedsRecovery ? Modes[2] : p.HasWarning ? Modes[1] : Modes[0];
        };
        RefreshPartitions();
    }

    public IReadOnlyList<LocalizedOption<FsckMode>> Modes { get; }

    /// <summary>ext2/3/4 partitions of all disks and images.</summary>
    public ObservableCollection<PartitionItem> Partitions { get; } = [];

    public bool IsIdle => !IsRunning;

    public bool FsckMissing => !VolumeService.FsckAvailable;

    public string SelectedInfo => Selected is null
        ? string.Empty
        : $"{Selected.Device.Title} · {Selected.Title} · {Selected.FsText} · {Selected.SizeText}\n{Selected.StateText}";

    private void RefreshPartitions()
    {
        var key = Selected?.Source.Key;
        Partitions.Clear();
        foreach (var p in _volumes.Devices.SelectMany(d => d.Partitions).Where(p => p.IsExt))
        {
            Partitions.Add(p);
        }

        Selected = Partitions.FirstOrDefault(p => p.Source.Key == key) ?? Partitions.FirstOrDefault();
    }

    private bool CanRun() => Selected is not null && !IsRunning && !FsckMissing;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RunAsync()
    {
        if (Selected is not { } partition)
        {
            return;
        }

        var mode = Mode.Value;
        if (partition.IsOpen && !await _dialogs.ConfirmAsync(Loc.Get("Fsck_Title"), Loc.Get("Fsck_CloseFirst"), Loc.Get("Fsck_CloseAndRun")))
        {
            return;
        }

        if (mode == FsckMode.Repair && !await _dialogs.ConfirmAsync(Loc.Get("Fsck_Title"), Loc.Get("Fsck_RepairWarning"), Loc.Get("Fsck_Run")))
        {
            return;
        }

        _cts = new CancellationTokenSource();
        IsRunning = true;
        HasResult = false;
        Progress = 0;
        _log.Clear();
        Output = string.Empty;
        string key = partition.Source.Key;
        var progress = new Progress<FsckProgress>(p => Progress = p.Overall * 100);
        var dispatcher = System.Windows.Application.Current.Dispatcher;
        void Line(string line) => dispatcher.InvokeAsync(() =>
        {
            _log.AppendLine(line);
            Output = _log.ToString();
        });

        try
        {
            Line("e2fsck " + string.Join(' ', E2fsck.Arguments(partition.Source, mode, OperatingSystem.IsWindows())));
            var result = await _volumes.RunFsckAsync(partition, mode, progress, Line, _cts.Token);
            Progress = 100;
            ResultOk = !result.Failed && !result.Uncorrected;
            ResultText = result switch
            {
                { Failed: true } => Loc.Format("Fsck_ResultFailed", result.ExitCode),
                { Uncorrected: true } when mode == FsckMode.CheckOnly => Loc.Get("Fsck_ResultErrorsFound"),
                { Uncorrected: true } => Loc.Format("Fsck_ResultUncorrected", result.ExitCode),
                { Corrected: true } => Loc.Get("Fsck_ResultCorrected"),
                _ => mode == FsckMode.ReplayJournal ? Loc.Get("Fsck_ResultJournal") : Loc.Get("Fsck_ResultClean"),
            };
            HasResult = true;
        }
        catch (OperationCanceledException)
        {
            ResultOk = false;
            ResultText = Loc.Get("Fsck_Canceled");
            HasResult = true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            ResultOk = false;
            ResultText = ex.Message;
            HasResult = true;
        }
        finally
        {
            IsRunning = false;
            _cts.Dispose();
            _cts = null;
        }

        await _volumes.RescanAsync();
        RefreshPartitions();
        Selected = Partitions.FirstOrDefault(p => p.Source.Key == key) ?? Selected;
    }

    private bool CanCancel() => IsRunning;

    /// <summary>Only offered for a check: stopping a repair midway can leave the file system worse.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private async Task CancelAsync()
    {
        if (Mode.Value == FsckMode.CheckOnly
            || await _dialogs.ConfirmAsync(Loc.Get("Fsck_Title"), Loc.Get("Fsck_CancelRepair"), Loc.Get("Fsck_Stop"), destructive: true))
        {
            _cts?.Cancel();
        }
    }
}
