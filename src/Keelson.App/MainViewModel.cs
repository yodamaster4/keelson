using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Keelson.Windows;

namespace Keelson;

public enum WorkMode
{
    Clone,
    Save,
    Restore
}

public enum WorkStage
{
    Loading,
    Choose,
    Preview,
    Running,
    Done,
    Failed
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly IMigrationService _service;
    private readonly IOperationLog _log;
    private readonly StartupTrace _trace;
    private MachineSnapshot? _machine;
    private Dictionary<int, ulong> _minimums = new();
    private LayoutResult? _layout;
    private ImageMetadata? _image;
    private CancellationTokenSource? _run;
    private int _measureGeneration;

    public MainViewModel(IMigrationService service, IOperationLog log, StartupTrace trace)
    {
        _service = service;
        _log = log;
        _trace = trace;
        LogPath = log.FilePath;
        RefreshCommand = new RelayCommand(async _ => await LoadAsync(), _ => Stage is WorkStage.Choose or WorkStage.Loading or WorkStage.Done or WorkStage.Failed);
        ReviewCommand = new RelayCommand(async _ => await ReviewAsync(), _ => CanReview);
        StartCommand = new RelayCommand(async _ => await StartAsync(), _ => CanStart);
        CancelCommand = new RelayCommand(_ => _run?.Cancel(), _ => Stage == WorkStage.Running);
        BackCommand = new RelayCommand(_ => Stage = WorkStage.Choose, _ => Stage is WorkStage.Preview or WorkStage.Done or WorkStage.Failed);
        OpenLogCommand = new RelayCommand(_ => OpenLog(), _ => !string.IsNullOrWhiteSpace(LogPath));
        UseSourceCommand = new RelayCommand(card => SetRole((DiskCard)card!, source: true), card => card is DiskCard && Mode != WorkMode.Restore);
        UseTargetCommand = new RelayCommand(card => SetRole((DiskCard)card!, source: false), card => card is DiskCard disk && Mode != WorkMode.Save && !IsProgramDisk(disk));
        SetModeCommand = new RelayCommand(mode => Mode = Enum.Parse<WorkMode>((string)mode!));
        ShowImageCommand = new RelayCommand(_ => { if (Mode == WorkMode.Clone) Mode = WorkMode.Save; });
        GoCommand = new RelayCommand(async _ => await GoAsync(), _ => CanGo);
        BrowseFolderCommand = new RelayCommand(_ => ImageFolder = BrowseFolder?.Invoke() ?? ImageFolder);
        BrowseFileCommand = new RelayCommand(async _ => await PickImageAsync());
    }

    public void BeginLoad()
    {
        if (Interlocked.Exchange(ref _loadOnce, 1) != 0)
            return;
        _ = LoadAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? CloseRequested;

    public Func<string?>? BrowseFolder { get; set; }
    public Func<string?>? BrowseFile { get; set; }
    public bool CloseWhenFinished { get; set; }

    public WorkMode Mode
    {
        get => _mode;
        set
        {
            if (!Set(ref _mode, value))
                return;
            ClearRoles();
            SelectPreferredSource();
            RebuildPreview();
            RaiseAll();
        }
    }
    public WorkStage Stage { get => _stage; private set { if (Set(ref _stage, value)) RaiseAll(); } }
    public ObservableCollection<DiskCard> Disks { get; } = new();
    public ObservableCollection<PreviewLine> PreviewItems { get; } = new();
    public ObservableCollection<LayoutRow> LayoutRows { get; } = new();
    public string Confirmation { get => _confirmation; set { if (Set(ref _confirmation, value)) RebuildPreview(); } }
    public bool BatteryAccepted { get => _battery; set { if (Set(ref _battery, value)) RebuildPreview(); } }
    public bool Compress { get => _compress; set => Set(ref _compress, value); }
    public string ImageFolder { get => _folder; set { if (Set(ref _folder, value)) RaiseAll(); } }
    public string ImageFile { get => _file; private set => Set(ref _file, value); }
    public string ImageSummary { get => _imageSummary; private set => Set(ref _imageSummary, value); }
    public bool IsMeasuring { get => _measuring; private set { if (Set(ref _measuring, value)) RaiseAll(); } }
    public bool ShowBattery { get => _showBattery; private set => Set(ref _showBattery, value); }
    public string ScanError { get => _scanError; private set => Set(ref _scanError, value); }
    public string StartupNote
    {
        get => _startupNote;
        private set
        {
            if (Set(ref _startupNote, value))
                OnPropertyChanged(nameof(HasStartupNote));
        }
    }

    public bool HasStartupNote => !string.IsNullOrWhiteSpace(StartupNote);
    public string Phase { get => _phase; private set => Set(ref _phase, value); }
    public string PercentText { get => _percent; private set => Set(ref _percent, value); }
    public string DetailText { get => _detail; private set => Set(ref _detail, value); }
    public double Fraction { get => _fraction; private set => Set(ref _fraction, value); }
    public string ResultTitle { get => _resultTitle; private set => Set(ref _resultTitle, value); }
    public string ResultBody { get => _resultBody; private set => Set(ref _resultBody, value); }
    public string ErrorTitle { get => _errorTitle; private set => Set(ref _errorTitle, value); }
    public string ErrorBody { get => _errorBody; private set => Set(ref _errorBody, value); }
    public string LogPath { get => _logPath; private set => Set(ref _logPath, value); }
    public string SourceName => Source?.Title ?? "None selected";
    public string TargetName => Target?.Title ?? "None selected";
    public bool CanReview => !IsMeasuring && Stage == WorkStage.Choose && Mode switch
    {
        WorkMode.Clone => Source is not null && Target is not null,
        WorkMode.Save => Source is not null && Directory.Exists(ImageFolder),
        WorkMode.Restore => Target is not null && File.Exists(ImageFile),
        _ => false
    };
    public bool CanStart => Stage is WorkStage.Choose or WorkStage.Preview && _report?.CanProceed == true && !IsMeasuring;
    public bool CanGo => Stage switch
    {
        WorkStage.Loading or WorkStage.Running => false,
        WorkStage.Done or WorkStage.Failed => true,
        _ => !IsMeasuring && _machine is not null
    };
    public string GoText => Stage is WorkStage.Done or WorkStage.Failed ? "Back" : IsMeasuring ? "Checking" : "Start";
    public bool CloneSelected => Mode == WorkMode.Clone;
    public bool ImageSelected => Mode is WorkMode.Save or WorkMode.Restore;
    public bool ShowLoading => Stage == WorkStage.Loading;
    public bool ShowForm => Stage is WorkStage.Choose or WorkStage.Preview or WorkStage.Running;
    public bool ShowDone => Stage == WorkStage.Done;
    public bool ShowFailed => Stage == WorkStage.Failed;
    public bool ShowSaveFields => Mode == WorkMode.Save;
    public bool ShowRestoreFields => Mode == WorkMode.Restore;
    public bool ShowSourceCard => Mode != WorkMode.Restore;
    public bool ShowTargetPicker => Mode != WorkMode.Save;
    public bool ShowRunning => Stage == WorkStage.Running;
    public IEnumerable<DiskCard> SourceChoices => Disks;
    public IEnumerable<DiskCard> TargetChoices => Disks.Where(card => card != Source);
    public DiskCard? SelectedSource
    {
        get => Source;
        set
        {
            if (ReferenceEquals(Source, value))
                return;
            if (value is null)
                return;
            SetRole(value, source: true);
        }
    }

    public DiskCard? SelectedTarget
    {
        get => Target;
        set
        {
            if (ReferenceEquals(Target, value))
                return;
            if (value is null)
            {
                Target = null;
                foreach (var disk in Disks)
                    disk.IsTarget = false;
                OnPropertyChanged(nameof(SelectedTarget));
                RebuildPreview();
                RaiseAll();
                return;
            }

            SetRole(value, source: false);
        }
    }

    public string SourceHeading => Source?.DriveHeading ?? "No source drive selected";
    public string SourceDetail => Source is null ? "" : Source.ChoiceLabel + (Source.Badge.Length > 0 ? "  ·  " + Source.Badge : "");
    public IReadOnlyList<string> SourceVolumes => Source?.VolumeLines ?? Array.Empty<string>();
    public string ElapsedText { get => _elapsed; private set => Set(ref _elapsed, value); }
    public string CopiedText { get => _copied; private set => Set(ref _copied, value); }
    public string RemainingText { get => _remaining; private set => Set(ref _remaining, value); }
    public string Intro => Mode switch
    {
        WorkMode.Save => "Save a disk to an image file on another drive. The image is hashed after it is written.",
        WorkMode.Restore => "Write an image onto a physical disk. That disk is erased.",
        _ => "Copy one physical disk onto another. Windows can stay running. The target is erased."
    };
    public string ReviewText => IsMeasuring ? "Measuring…" : "Review";
    public bool ShowErase => Mode != WorkMode.Save;
    public string ActionText => Mode switch
    {
        WorkMode.Save => "Save image",
        WorkMode.Restore => "Erase target and restore",
        _ => "Erase target and copy"
    };

    public ICommand RefreshCommand { get; }
    public ICommand ReviewCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand BackCommand { get; }
    public ICommand OpenLogCommand { get; }
    public ICommand UseSourceCommand { get; }
    public ICommand UseTargetCommand { get; }
    public ICommand SetModeCommand { get; }
    public ICommand ShowImageCommand { get; }
    public ICommand GoCommand { get; }
    public ICommand BrowseFolderCommand { get; }
    public ICommand BrowseFileCommand { get; }

    public DiskCard? Source { get; private set; }
    public DiskCard? Target { get; private set; }

    public async Task LoadAsync()
    {
        if (_listing is { IsCompleted: false })
        {
            _trace.Mark("disk enumeration skipped because the previous listing is still running");
            ScanError = "The previous disk listing has not finished. Keelson is still open. If this does not change, close Keelson from Task Manager and start it once.";
            return;
        }

        var generation = Interlocked.Increment(ref _generation);
        Stage = WorkStage.Loading;
        ScanError = "";
        var watch = Stopwatch.StartNew();
        _trace.Mark("entering disk enumeration");
        var scan = Task.Run(() => _service.Scan());
        _listing = scan;
        var finished = await Task.WhenAny(scan, Task.Delay(TimeSpan.FromSeconds(20)));
        if (generation != _generation)
            return;
        if (finished != scan)
        {
            _trace.Mark($"disk enumeration still running after {watch.ElapsedMilliseconds} ms. Stopped waiting at 20 seconds. The window stays open.");
            ScanError = "Loading disks took longer than 20 seconds. Keelson is still open. Press Retry when you want to try again.";
            _ = scan.ContinueWith(task =>
            {
                if (task.IsFaulted)
                {
                    _trace.Mark("disk enumeration failed in the background: " + task.Exception?.GetBaseException().Message);
                    return;
                }

                if (!task.IsCompletedSuccessfully)
                    return;
                _trace.Mark($"disk enumeration finished late in {watch.ElapsedMilliseconds} ms, disks={task.Result.Disks.Count}");
                Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (generation != _generation)
                        return;
                    ApplySnapshot(task.Result);
                    Stage = WorkStage.Choose;
                }));
            }, TaskScheduler.Default);
            return;
        }

        try
        {
            ApplySnapshot(await scan);
            _trace.Mark($"left disk enumeration in {watch.ElapsedMilliseconds} ms, disks={_machine?.Disks.Count ?? 0}");
            Stage = WorkStage.Choose;
        }
        catch (Exception ex)
        {
            _trace.Mark($"disk enumeration failed in {watch.ElapsedMilliseconds} ms: {ex.Message}");
            _log.Error("Could not list disks.", ex);
            ScanError = ex.Message;
            Stage = WorkStage.Choose;
        }
    }

    private void ApplySnapshot(MachineSnapshot snapshot)
    {
        _machine = snapshot;
        _applicationDisk = snapshot.ApplicationDiskNumber;
        ShowBattery = snapshot.HasBattery && !snapshot.OnAcPower;
        StartupNote = BuildStartupNote(snapshot);
        Disks.Clear();
        foreach (var disk in snapshot.Disks)
        {
            var card = DiskCard.From(disk);
            if (disk.Number == _applicationDisk)
                card.Note = "Keelson is running from this disk. It can be the source, not the target.";
            Disks.Add(card);
        }

        if (Disks.Count == 0)
            ScanError = "No disks were found. Connect a drive and refresh.";
        ClearRoles();
        SelectPreferredSource();
        RebuildPreview();
    }

    private void SelectPreferredSource()
    {
        if (Mode == WorkMode.Restore || Source is not null)
            return;
        var preferred = Disks.FirstOrDefault(card => card.Disk.IsSystemDisk) ?? Disks.FirstOrDefault();
        if (preferred is not null)
            SetRole(preferred, source: true);
    }

    private async Task GoAsync()
    {
        try
        {
            if (Stage is WorkStage.Done or WorkStage.Failed)
            {
                Stage = WorkStage.Choose;
                RebuildPreview();
                return;
            }

            if (_machine is null || Stage is WorkStage.Loading or WorkStage.Running)
                return;
            if (CanReview)
                await ReviewAsync();
            else
                RebuildPreview();
            if (CanStart)
                await StartAsync();
        }
        catch (Exception ex)
        {
            _log.Error("Could not start.", ex);
            ScanError = ex.Message;
            Stage = WorkStage.Choose;
        }
    }

    private async Task ReviewAsync()
    {
        if (_machine is null || !CanReview)
            return;
        var generation = ++_measureGeneration;
        IsMeasuring = true;
        var measuredSource = Source;
        try
        {
            var minimums = new Dictionary<int, ulong>();
            if (Mode == WorkMode.Clone && measuredSource is not null)
            {
                foreach (var partition in measuredSource.Disk.Partitions.Where(item => item.FileSystem == FileSystemKind.Ntfs))
                {
                    var end = await Task.Run(() => _service.TryMeasureAllocatedEnd(measuredSource.Disk, partition));
                    if (generation != _measureGeneration)
                        return;
                    if (end is ulong value)
                        minimums[partition.Number] = value;
                }
            }
            else if (Mode == WorkMode.Restore && _image is not null)
            {
                foreach (var partition in _image.Partitions)
                    minimums[partition.Number] = partition.HighestUsedExclusive;
            }

            if (generation != _measureGeneration)
                return;
            _minimums = minimums;
            RebuildPreview();
        }
        finally
        {
            if (generation == _measureGeneration)
                IsMeasuring = false;
        }
    }

    private async Task StartAsync()
    {
        if (_machine is null || !CanStart)
            return;
        var mode = Mode;
        var source = Source;
        var target = Target;
        var folder = ImageFolder;
        var imageFile = ImageFile;
        var compress = Compress;
        var confirmation = Confirmation;
        var batteryAccepted = BatteryAccepted;
        if (mode == WorkMode.Save && source is null)
            return;
        if (mode == WorkMode.Restore && (target is null || string.IsNullOrWhiteSpace(imageFile)))
            return;
        if (mode == WorkMode.Clone && (source is null || target is null))
            return;

        _run = new CancellationTokenSource();
        var token = _run.Token;
        _copyClock.Restart();
        Stage = WorkStage.Running;
        Phase = "Starting";
        PercentText = "0%";
        ElapsedText = "Elapsed 0:00";
        CopiedText = "0 MB (0 MB/s)";
        RemainingText = "Remaining —";
        DetailText = "";
        Fraction = 0;
        var progress = new Progress<CopyProgress>(ApplyProgress);
        try
        {
            var result = mode switch
            {
                WorkMode.Save => await Task.Run(() => _service.SaveImage(new ImageSaveRequest(source!.Disk.Number, source.Disk.Serial, source.Disk.SizeBytes, folder, compress), progress, token), token),
                WorkMode.Restore => await Task.Run(() => _service.Restore(new RestoreRequest(imageFile, target!.Disk.Number, target.Disk.Serial, target.Disk.SizeBytes, confirmation, batteryAccepted), progress, token), token),
                _ => await Task.Run(() => _service.Clone(new CloneRequest(source!.Disk.Number, source.Disk.Serial, source.Disk.SizeBytes, target!.Disk.Number, target.Disk.Serial, target.Disk.SizeBytes, confirmation, batteryAccepted), progress, token), token)
            };
            LogPath = result.LogPath;
            ResultTitle = result.CompletedWithWarnings ? "Finished, with warnings" : "The target is ready to move";
            ResultBody = result.Summary;
            if (result.Warnings.Count > 0)
                ResultBody += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, result.Warnings);
            if (mode != WorkMode.Save)
                ResultBody += Environment.NewLine + Environment.NewLine + "Shut down. Boot from the new disk alone the first time: install it, or pick it from the firmware boot menu (F12 on many Dell PCs). Leave the old disk disconnected for that first boot if you can.";
            Stage = WorkStage.Done;
        }
        catch (Exception ex)
        {
            _log.Error("The operation failed.", ex);
            ErrorTitle = ex switch
            {
                CopyCancelledException => "Cancelled",
                OperationRejectedException => "Stopped before writing",
                DiskIoException => "The copy stopped",
                _ => "Something went wrong"
            };
            ErrorBody = ex.Message;
            if (ex is DiskIoException disk && !string.IsNullOrWhiteSpace(disk.LogPath))
                LogPath = disk.LogPath;
            if (ex is CopyCancelledException cancelled && !string.IsNullOrWhiteSpace(cancelled.LogPath))
                LogPath = cancelled.LogPath;
            Stage = WorkStage.Failed;
        }
        finally
        {
            if (CloseWhenFinished)
                CloseRequested?.Invoke();
        }
    }

    private async Task PickImageAsync()
    {
        var path = BrowseFile?.Invoke();
        if (string.IsNullOrWhiteSpace(path))
            return;
        ImageFile = path;
        try
        {
            _image = await Task.Run(() => _service.ReadImage(path));
            ImageSummary = $"{_image.SourceModel} · {Human.Bytes(_image.SourceDiskSize)} · {_image.Partitions.Count} partitions";
        }
        catch (Exception ex)
        {
            _image = null;
            ImageSummary = ex.Message;
        }

        RaiseAll();
    }

    private void RebuildPreview()
    {
        if (_machine is null)
            return;
        PreviewItems.Clear();
        LayoutRows.Clear();
        _layout = null;
        PreflightReport report;
        if (Mode == WorkMode.Save)
        {
            report = OperationGuard.AssessImageSave(_machine, Source?.Disk, ImageFolder);
        }
        else if (Mode == WorkMode.Restore)
        {
            var error = _image is null ? (string.IsNullOrWhiteSpace(ImageSummary) ? "Choose an image file." : ImageSummary) : null;
            if (_image is not null && Target is not null)
                _layout = LayoutPlanner.Plan(DiskImage.ToSourceDisk(_image), Target.Disk, new RandomIds(), _minimums);
            var imageDisk = OperationGuard.DiskOfPath(_machine, ImageFile);
            report = OperationGuard.AssessRestore(_machine, Target?.Disk, Confirmation, BatteryAccepted, _layout, error, imageDisk ?? _machine.ApplicationDiskNumber);
        }
        else
        {
            if (Source is not null && Target is not null)
                _layout = LayoutPlanner.Plan(Source.Disk, Target.Disk, new RandomIds(), _minimums);
            report = OperationGuard.AssessClone(_machine, Source?.Disk, Target?.Disk, Confirmation, BatteryAccepted, _layout, _machine.ApplicationDiskNumber);
        }

        foreach (var item in report.Items)
            PreviewItems.Add(new PreviewLine(item.Text, BrushFor(item.Severity)));
        if (_layout is LayoutResult.Ok ok)
        {
            foreach (var partition in ok.Plan.Partitions)
                LayoutRows.Add(new LayoutRow(partition.Name, Human.Bytes(partition.SourceLength), Human.Bytes(partition.TargetLength)));
        }

        _report = report;
        OnPropertyChanged(nameof(CanStart));
    }

    private void ApplyProgress(CopyProgress progress)
    {
        Phase = progress.Phase;
        Fraction = progress.Fraction;
        PercentText = $"{Math.Clamp(progress.Fraction, 0, 1) * 100:0}%";
        var elapsed = _copyClock.Elapsed;
        ElapsedText = "Elapsed " + (elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"m\:ss"));
        var megabytes = progress.BytesDone / 1048576d;
        var speed = progress.BytesPerSecond is double perSecond ? $"{perSecond / 1048576d:0.0} MB/s" : "0 MB/s";
        CopiedText = $"{megabytes:0} MB ({speed})";
        RemainingText = "Remaining " + Human.Duration(progress.Remaining);
        DetailText = progress.BytesTotal == 0
            ? speed
            : $"{Human.Bytes(progress.BytesDone)} of {Human.Bytes(progress.BytesTotal)}";
    }

    private void SetRole(DiskCard card, bool source)
    {
        if (source)
        {
            if (Target == card)
                Target = null;
            Source = card;
        }
        else
        {
            if (Source == card)
                Source = null;
            Target = card;
        }

        foreach (var disk in Disks)
        {
            disk.IsSource = disk == Source;
            disk.IsTarget = disk == Target;
        }

        OnPropertyChanged(nameof(SourceName));
        OnPropertyChanged(nameof(TargetName));
        OnPropertyChanged(nameof(SelectedSource));
        OnPropertyChanged(nameof(SelectedTarget));
        OnPropertyChanged(nameof(SourceChoices));
        OnPropertyChanged(nameof(TargetChoices));
        OnPropertyChanged(nameof(SourceHeading));
        OnPropertyChanged(nameof(SourceDetail));
        OnPropertyChanged(nameof(SourceVolumes));
        RebuildPreview();
        RaiseAll();
    }

    private void ClearRoles()
    {
        Source = null;
        Target = null;
        Confirmation = "";
        _layout = null;
        _report = null;
        foreach (var disk in Disks)
        {
            disk.IsSource = false;
            disk.IsTarget = false;
        }

        OnPropertyChanged(nameof(SourceName));
        OnPropertyChanged(nameof(TargetName));
        OnPropertyChanged(nameof(SelectedSource));
        OnPropertyChanged(nameof(SelectedTarget));
        OnPropertyChanged(nameof(TargetChoices));
        OnPropertyChanged(nameof(SourceHeading));
        OnPropertyChanged(nameof(SourceDetail));
        OnPropertyChanged(nameof(SourceVolumes));
    }

    private void OpenLog()
    {
        if (string.IsNullOrWhiteSpace(LogPath) || !File.Exists(LogPath))
            return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LogPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Could not open the log.", ex);
            ErrorTitle = "Could not open the log";
            ErrorBody = ex.Message;
            Stage = WorkStage.Failed;
        }
    }

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(CanReview));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(ReviewText));
        OnPropertyChanged(nameof(ShowErase));
        OnPropertyChanged(nameof(Intro));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(SourceName));
        OnPropertyChanged(nameof(TargetName));
        OnPropertyChanged(nameof(HasStartupNote));
        OnPropertyChanged(nameof(CanGo));
        OnPropertyChanged(nameof(GoText));
        OnPropertyChanged(nameof(CloneSelected));
        OnPropertyChanged(nameof(ImageSelected));
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowForm));
        OnPropertyChanged(nameof(ShowDone));
        OnPropertyChanged(nameof(ShowFailed));
        OnPropertyChanged(nameof(ShowSaveFields));
        OnPropertyChanged(nameof(ShowRestoreFields));
        OnPropertyChanged(nameof(ShowSourceCard));
        OnPropertyChanged(nameof(ShowTargetPicker));
        OnPropertyChanged(nameof(ShowRunning));
        OnPropertyChanged(nameof(SourceHeading));
        OnPropertyChanged(nameof(SourceDetail));
        OnPropertyChanged(nameof(SourceVolumes));
        OnPropertyChanged(nameof(TargetChoices));
        (RefreshCommand as RelayCommand)?.Raise();
        (GoCommand as RelayCommand)?.Raise();
        (ReviewCommand as RelayCommand)?.Raise();
        (StartCommand as RelayCommand)?.Raise();
        (CancelCommand as RelayCommand)?.Raise();
        (BackCommand as RelayCommand)?.Raise();
        (UseSourceCommand as RelayCommand)?.Raise();
        (UseTargetCommand as RelayCommand)?.Raise();
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private bool IsProgramDisk(DiskCard card) =>
        _applicationDisk is int number && card.Disk.Number == number;

    private static string BuildStartupNote(MachineSnapshot snapshot)
    {
        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.Notice))
            notes.Add(snapshot.Notice);
        if (IsRemovableExe())
            notes.Add("Keelson is running from a removable drive. That drive cannot be the target. If a previous start showed the permission prompt and then no window, run Keelson.cmd in the same folder. It copies the program onto this PC's temp folder and starts that copy.");
        return string.Join(" ", notes);
    }

    private static bool IsRemovableExe()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(root))
            return false;
        return GetDriveType(root) == 2;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetDriveType(string root);

    private static SolidColorBrush BrushFor(Severity severity) => severity switch
    {
        Severity.Blocker => Freeze("#8C2F2A"),
        Severity.Warning => Freeze("#8C3E16"),
        _ => Freeze("#1F6A45")
    };

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private WorkMode _mode = WorkMode.Clone;
    private WorkStage _stage = WorkStage.Loading;
    private string _confirmation = "";
    private bool _battery;
    private bool _compress = true;
    private string _folder = "";
    private string _file = "";
    private string _imageSummary = "";
    private bool _measuring;
    private bool _showBattery;
    private string _scanError = "";
    private string _startupNote = "";
    private int? _applicationDisk;
    private int _loadOnce;
    private int _generation;
    private Task? _listing;
    private string _phase = "";
    private string _percent = "0%";
    private string _elapsed = "Elapsed 0:00";
    private string _copied = "0 MB (0 MB/s)";
    private string _remaining = "Remaining —";
    private string _detail = "";
    private readonly Stopwatch _copyClock = new();
    private double _fraction;
    private string _resultTitle = "";
    private string _resultBody = "";
    private string _errorTitle = "";
    private string _errorBody = "";
    private string _logPath = "";
    private PreflightReport? _report;
}

public sealed class DiskCard : INotifyPropertyChanged
{
    private bool _source;
    private bool _target;

    private DiskCard(DiskInfo disk) => Disk = disk;

    public DiskInfo Disk { get; }
    public string Title => Disk.DisplayName;
    public string ChoiceLabel => $"Disk {Disk.Number} · {Title} · {Human.Bytes(Disk.SizeBytes)}";
    public string DriveHeading => $"Drive {Disk.Number}  |  {Human.Bytes(Disk.SizeBytes)}";
    public IReadOnlyList<string> VolumeLines => Disk.Partitions.Select(FormatVolume).ToArray();
    public string Meta => $"Disk {Disk.Number}  ·  {BusText(Disk.Bus)}  ·  {Disk.PartitionTable}  ·  {Human.Bytes(Disk.SizeBytes)}";
    public string Badge => Disk.IsSystemDisk ? "Running Windows" : Disk.Bus == BusKind.Usb ? "USB" : "";
    public bool BadgeVisible => Badge.Length > 0;
    public string Note { get; set; } = "";
    public bool NoteVisible => Note.Length > 0;
    public string Lines => string.Join("\n", Disk.Partitions.Select(partition =>
    {
        var letter = string.IsNullOrWhiteSpace(partition.DriveLetter) ? "" : partition.DriveLetter + "  ";
        var used = partition.VolumeBytes is ulong size && partition.FreeBytes is ulong free && size >= free
            ? $"{Human.Bytes(size - free)} used · "
            : "";
        return $"{letter}{partition.Name}  ·  {used}{Human.Bytes(partition.LengthBytes)}  ·  {partition.FileSystem}";
    }));
    public IReadOnlyList<Segment> Segments { get; private set; } = Array.Empty<Segment>();
    public bool IsSource { get => _source; set { _source = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSource))); } }
    public bool IsTarget { get => _target; set { _target = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsTarget))); } }
    public event PropertyChangedEventHandler? PropertyChanged;

    public static DiskCard From(DiskInfo disk)
    {
        var card = new DiskCard(disk);
        card.Segments = Build(disk);
        return card;
    }

    private static IReadOnlyList<Segment> Build(DiskInfo disk)
    {
        const double width = 360;
        if (disk.Partitions.Count == 0 || disk.SizeBytes == 0)
            return new[] { new Segment(width, Color("#C8B9A4"), "No partitions") };
        var parts = disk.Partitions.OrderBy(partition => partition.OffsetBytes).ToArray();
        var minimum = 4d;
        var leftover = Math.Max(0, width - parts.Length * minimum);
        var total = parts.Aggregate(0UL, (sum, part) => sum + part.LengthBytes);
        return parts.Select(part =>
        {
            var share = total == 0 ? 0 : part.LengthBytes / (double)total;
            return new Segment(minimum + leftover * share, Color(RoleColor(part.Role)), $"{part.Name} · {Human.Bytes(part.LengthBytes)}");
        }).ToArray();
    }

    private static string RoleColor(PartitionRole role) => role switch
    {
        PartitionRole.EfiSystem => "#C4622D",
        PartitionRole.MicrosoftReserved => "#8A7E72",
        PartitionRole.Windows => "#1F6A45",
        PartitionRole.Recovery => "#3E5C77",
        PartitionRole.Data => "#8C5A3C",
        _ => "#C8B9A4"
    };

    private static SolidColorBrush Color(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private static string FormatVolume(PartitionInfo partition)
    {
        var letter = string.IsNullOrWhiteSpace(partition.DriveLetter) ? "" : partition.DriveLetter + " ";
        var label = string.IsNullOrWhiteSpace(partition.Label) ? partition.Name : partition.Label;
        if (partition.VolumeBytes is ulong size && partition.FreeBytes is ulong free && size >= free)
            return $"{letter}{label}  {Human.Bytes(size - free)} / {Human.Bytes(size)}";
        return $"{letter}{label}  {Human.Bytes(partition.LengthBytes)}";
    }

    private static string BusText(BusKind bus) => bus switch
    {
        BusKind.Nvme => "NVMe",
        BusKind.Sata => "SATA",
        BusKind.Usb => "USB",
        BusKind.Sas => "SAS",
        BusKind.Virtual => "Virtual",
        BusKind.StorageSpaces => "Storage Spaces",
        BusKind.Unknown => "Unknown bus",
        _ => bus.ToString()
    };
}

public sealed record Segment(double Width, SolidColorBrush Brush, string Tip);
public sealed record PreviewLine(string Text, SolidColorBrush Brush);
public sealed record LayoutRow(string Name, string Before, string After);

public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _run;
    private readonly Func<object?, bool>? _can;

    public RelayCommand(Action<object?> run, Func<object?, bool>? can = null)
    {
        _run = run;
        _can = can;
    }

    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => _can?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _run(parameter);
    public void Raise() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class EnumVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
