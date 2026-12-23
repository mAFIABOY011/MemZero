using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MemZero.Models;
using MemZero.Services;
using Point = System.Windows.Point;

namespace MemZero.ViewModels;

public class RelayCommand : ICommand
{
    private readonly Action<object?> _execute;
    private readonly Predicate<object?>? _canExecute;

    public RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => _execute(parameter);
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

public class MainViewModel : ObservableObject, IDisposable
{
    private const int HistoryCapacity = 60;
    private readonly ConfigService _configService;
    private readonly TelemetryService _telemetryService;
    private readonly MemoryOptimizerService _optimizerService;
    private readonly StartupSentinelService _startupService;
    private readonly DebloatService _debloatService;
    private readonly StorageAnalyzerService _storageService;
    private readonly JunkCleanerService _junkService;
    private readonly BoostModeService _boostService;
    private readonly DispatcherTimer _pollTimer;

    private DateTime _lastAutoOptimize = DateTime.UtcNow;
    private int _isPolling;
    private int _isOptimizing;
    private int _isBoosting;
    private int _isJunkBusy;
    private CancellationTokenSource? _storageCts;

    private readonly Queue<double> _ramHistory = new();
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _gpuHistory = new();
    private readonly Queue<double> _diskHistory = new();
    private readonly Queue<double> _netHistory = new();

    private SystemMetrics _system = new();
    private string _activeTab = "Dashboard";
    private string _searchQuery = string.Empty;
    private string _newExclusionName = string.Empty;
    private List<ProcessMetric> _allProcesses = new();

    private PointCollection _ramSparkline = new();
    private PointCollection _cpuSparkline = new();
    private PointCollection _gpuSparkline = new();
    private PointCollection _diskSparkline = new();
    private PointCollection _netSparkline = new();

    private bool _isBoostActive;
    private string _selectedDrive = "C:\\";
    private bool _isScanningStorage;
    private string _storageScanStatus = "Select a drive or folder and click Scan.";
    private StorageNode? _currentTreemapRoot;
    private StorageNode? _selectedStorageNode;
    private string _junkStatusSummary = "Click Scan to inspect reclaimable space.";

    public SystemMetrics System { get => _system; set => SetProperty(ref _system, value); }
    public string ActiveTab
    {
        get => _activeTab;
        set
        {
            if (SetProperty(ref _activeTab, value))
            {
                if (value != "Storage")
                {
                    DuplicateGroups.Clear();
                    EmptyFolders.Clear();
                }
                if (value != "Junk")
                    JunkPreviewFiles.Clear();
                if (value != "Processes")
                    IsInspectorOpen = false;

                if (value == "Processes") ApplyProcessFilter();
                else if (value == "GpuVram")
                {
                    RefreshGpuAndVramCollections();
                    _ = RefreshGpuVramAsync();
                }
            }
        }
    }
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
                ApplyProcessFilter();
        }
    }
    public string NewExclusionName { get => _newExclusionName; set => SetProperty(ref _newExclusionName, value); }

    public PointCollection RamSparkline { get => _ramSparkline; set => SetProperty(ref _ramSparkline, value); }
    public PointCollection CpuSparkline { get => _cpuSparkline; set => SetProperty(ref _cpuSparkline, value); }
    public PointCollection GpuSparkline { get => _gpuSparkline; set => SetProperty(ref _gpuSparkline, value); }
    public PointCollection DiskSparkline { get => _diskSparkline; set => SetProperty(ref _diskSparkline, value); }
    public PointCollection NetSparkline { get => _netSparkline; set => SetProperty(ref _netSparkline, value); }

    public bool IsBoostActive
    {
        get => _isBoostActive;
        set
        {
            if (SetProperty(ref _isBoostActive, value))
                OnPropertyChanged(nameof(BoostButtonText));
        }
    }
    public string BoostButtonText => IsBoostActive ? "Boost Mode: ON" : "Game / Focus Boost";

    public string SelectedDrive { get => _selectedDrive; set => SetProperty(ref _selectedDrive, value); }
    public bool IsScanningStorage { get => _isScanningStorage; set => SetProperty(ref _isScanningStorage, value); }
    public string StorageScanStatus { get => _storageScanStatus; set => SetProperty(ref _storageScanStatus, value); }
    public StorageNode? CurrentTreemapRoot { get => _currentTreemapRoot; set => SetProperty(ref _currentTreemapRoot, value); }
    public StorageNode? SelectedStorageNode { get => _selectedStorageNode; set => SetProperty(ref _selectedStorageNode, value); }
    public string JunkStatusSummary { get => _junkStatusSummary; set => SetProperty(ref _junkStatusSummary, value); }

    public AppConfig Config => _configService.Config;

    public ObservableCollection<ProcessMetric> FilteredProcesses { get; } = new();
    public ObservableCollection<ProcessMetric> ActiveGpuApps { get; } = new();
    public ObservableCollection<ProcessMetric> VramConsumers { get; } = new();

    private string _gpuVramSummary = "0.00 GB Dedicated VRAM  |  0 Active GPU";
    public string GpuVramSummary { get => _gpuVramSummary; set => SetProperty(ref _gpuVramSummary, value); }
    public ObservableCollection<ProcessMetric> TopRamConsumers { get; } = new();
    public ObservableCollection<StartupItem> StartupItems { get; } = new();
    public ObservableCollection<DebloatFeature> DebloatFeatures { get; } = new();
    public ObservableCollection<string> ExclusionList { get; } = new();
    public ObservableCollection<ActivityLogEntry> ActivityLogs { get; } = new();
    public ObservableCollection<string> AvailableDrives { get; } = new();
    public ObservableCollection<StorageNode> StorageRoots { get; } = new();
    public ObservableCollection<ExtensionStat> ExtensionStats { get; } = new();
    public ObservableCollection<JunkCategoryItem> JunkCategories { get; } = new();

    public ICommand NavigateCommand { get; }
    public event Action<int, bool>? TrayRamPercentChanged;
    public event Action<bool>? BasicModeChanged;

    private bool _isTrayIdleSleep;
    private bool _isBasicMode;
    public bool IsBasicMode
    {
        get => _isBasicMode;
        set
        {
            if (SetProperty(ref _isBasicMode, value))
            {
                OnPropertyChanged(nameof(ModeBadgeText));
                ApplyBasicModeState(value);
            }
        }
    }
    public string ModeBadgeText => IsBasicMode ? "Basic (Zero-GPU)" : "Liquid Glass";

    private string _processFooterSummary = "Processes: 0  |  Total Working Set: 0.0 MB";
    public string ProcessFooterSummary { get => _processFooterSummary; set => SetProperty(ref _processFooterSummary, value); }

    private string _diagnosticsSummary = "Latency: -- ms  |  MemZero RAM: -- MB  |  Handles: --";
    public string DiagnosticsSummary { get => _diagnosticsSummary; set => SetProperty(ref _diagnosticsSummary, value); }

    private string _selfTestOutput = string.Empty;
    public string SelfTestOutput { get => _selfTestOutput; set => SetProperty(ref _selfTestOutput, value); }

    private readonly ActiveResponsivenessGovernor _governor = new();
    private DateTime _lastIslcPurgeUtc = DateTime.MinValue;
    public double LastTickLatencyMs { get; private set; }

    private Views.MiniMonitorWindow? _miniMonitor;

    // Process Inspector Drawer, Flat|Grouped|Tree View & Leak Watch
    private string _processViewMode = "Flat";
    public string ProcessViewMode
    {
        get => _processViewMode;
        set
        {
            if (SetProperty(ref _processViewMode, value))
            {
                OnPropertyChanged(nameof(ProcessViewModeLabel));
                ApplyProcessFilter();
            }
        }
    }
    public string ProcessViewModeLabel => $"View: {ProcessViewMode}";

    private bool _isInspectorOpen;
    public bool IsInspectorOpen { get => _isInspectorOpen; set => SetProperty(ref _isInspectorOpen, value); }

    private ProcessMetric? _selectedProcess;
    public ProcessMetric? SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (SetProperty(ref _selectedProcess, value) && value != null && ActiveTab == "Processes")
                InspectSelectedProcess(value);
        }
    }

    private ProcessInspectorInfo? _inspectedProcess;
    public ProcessInspectorInfo? InspectedProcess { get => _inspectedProcess; set => SetProperty(ref _inspectedProcess, value); }

    private string _softRamCapInput = "512";
    public string SoftRamCapInput { get => _softRamCapInput; set => SetProperty(ref _softRamCapInput, value); }

    private int _selectedIoPriority = 2;
    public int SelectedIoPriority { get => _selectedIoPriority; set => SetProperty(ref _selectedIoPriority, value); }

    private string _affinityHexInput = string.Empty;
    public string AffinityHexInput { get => _affinityHexInput; set => SetProperty(ref _affinityHexInput, value); }

    private int _leakCount;
    public int LeakCount
    {
        get => _leakCount;
        set
        {
            if (SetProperty(ref _leakCount, value))
                OnPropertyChanged(nameof(LeakBadgeText));
        }
    }
    public string LeakBadgeText => LeakCount > 0 ? $"{LeakCount} Leak(s)" : "0 Leaks";

    // Sparkline Tooltips
    private string _ramTooltip = "RAM telemetry";
    public string RamTooltip { get => _ramTooltip; set => SetProperty(ref _ramTooltip, value); }
    private string _cpuTooltip = "CPU telemetry";
    public string CpuTooltip { get => _cpuTooltip; set => SetProperty(ref _cpuTooltip, value); }
    private string _gpuTooltip = "GPU telemetry";
    public string GpuTooltip { get => _gpuTooltip; set => SetProperty(ref _gpuTooltip, value); }
    private string _diskTooltip = "Disk I/O telemetry";
    public string DiskTooltip { get => _diskTooltip; set => SetProperty(ref _diskTooltip, value); }
    private string _netTooltip = "Network telemetry";
    public string NetTooltip { get => _netTooltip; set => SetProperty(ref _netTooltip, value); }

    public ObservableCollection<StorageNode> LargestFiles { get; } = new();
    public ObservableCollection<DuplicateFileGroup> DuplicateGroups { get; } = new();
    public ObservableCollection<StorageNode> EmptyFolders { get; } = new();
    public ObservableCollection<string> JunkPreviewFiles { get; } = new();
    public ObservableCollection<StorageNode> StagedDeleteItems { get; } = new();

    private readonly List<StartupItem> _allStartupItems = new();
    private CancellationTokenSource? _winSxsCts;

    private bool _hideMicrosoftSigned;
    public bool HideMicrosoftSigned
    {
        get => _hideMicrosoftSigned;
        set { if (SetProperty(ref _hideMicrosoftSigned, value)) ApplyStartupFilter(); }
    }

    private bool _winSxSResetBase;
    public bool WinSxSResetBase
    {
        get => _winSxSResetBase;
        set => SetProperty(ref _winSxSResetBase, value);
    }

    private string _winSxSStatus = "Official DISM /StartComponentCleanup (safe, non-destructive)";
    public string WinSxSStatus { get => _winSxSStatus; set => SetProperty(ref _winSxSStatus, value); }

    public ICommand RunWinSxSCleanupCommand { get; }
    public ICommand CancelWinSxSCommand { get; }
    public ICommand RestoreStartupCommand { get; }

    private string _storageViewMode = "Treemap";
    public string StorageViewMode
    {
        get => _storageViewMode;
        set
        {
            if (SetProperty(ref _storageViewMode, value))
            {
                OnPropertyChanged(nameof(IsTreemapView));
                OnPropertyChanged(nameof(IsSunburstView));
            }
        }
    }
    public bool IsTreemapView => StorageViewMode == "Treemap";
    public bool IsSunburstView => StorageViewMode == "Sunburst";

    private string _storageScanEngineBadge = "Ready";
    public string StorageScanEngineBadge { get => _storageScanEngineBadge; set => SetProperty(ref _storageScanEngineBadge, value); }

    private string _referenceFolder = string.Empty;
    public string ReferenceFolder { get => _referenceFolder; set => SetProperty(ref _referenceFolder, value); }

    public string StagedSummary => StagedDeleteItems.Count == 0
        ? "0 staged · 0 B"
        : $"{StagedDeleteItems.Count} staged · {StorageNode.FormatBytes(StagedDeleteItems.Sum(n => n.SizeBytes))}";

    public ICommand SetStorageViewModeCommand { get; }
    public ICommand StageStorageItemCommand { get; }
    public ICommand UnstageStorageItemCommand { get; }
    public ICommand ClearStagedCommand { get; }
    public ICommand RecycleStagedCommand { get; }
    public ICommand DeleteStagedCommand { get; }
    public ICommand BrowseReferenceFolderCommand { get; }
    public ICommand DeduplicateHardlinkCommand { get; }

    public ICommand SetProcessViewModeCommand { get; }
    public ICommand ToggleEfficiencyModeCommand { get; }
    public ICommand CleanMemoryRegionsCommand { get; }
    public ICommand CloseInspectorCommand { get; }
    public ICommand ApplyAffinityCommand { get; }
    public ICommand ApplyIoPriorityCommand { get; }
    public ICommand ApplySoftRamCapCommand { get; }
    public ICommand FindDuplicatesCommand { get; }
    public ICommand FindEmptyFoldersCommand { get; }
    public ICommand ExportStorageCsvCommand { get; }
    public ICommand PreviewJunkCommand { get; }
    public ICommand CreateRestorePointCommand { get; }
    public ICommand ApplyDebloatProfileCommand { get; }
    public ICommand ExportDebloatProfileCommand { get; }
    public ICommand ImportDebloatProfileCommand { get; }

    public ICommand QuickOptimizeCommand { get; }
    public ICommand PurgeStandbyCommand { get; }
    public ICommand SuspendProcessCommand { get; }
    public ICommand ResumeProcessCommand { get; }
    public ICommand RestartExplorerCommand { get; }
    public ICommand ToggleMiniMonitorCommand { get; }
    public ICommand ToggleRenderModeCommand { get; }
    public ICommand ExecutePaletteItemCommand { get; }

    private bool _isCommandPaletteOpen;
    public bool IsCommandPaletteOpen
    {
        get => _isCommandPaletteOpen;
        set
        {
            if (SetProperty(ref _isCommandPaletteOpen, value) && value)
            {
                CommandPaletteQuery = string.Empty;
                FilterPaletteCommands();
            }
        }
    }

    private string _commandPaletteQuery = string.Empty;
    public string CommandPaletteQuery
    {
        get => _commandPaletteQuery;
        set
        {
            if (SetProperty(ref _commandPaletteQuery, value))
                FilterPaletteCommands();
        }
    }

    public ObservableCollection<CommandPaletteItem> FilteredPaletteCommands { get; } = new();
    private readonly List<CommandPaletteItem> _allPaletteCommands = new();
    public ICommand RunApiSelfTestCommand { get; }
    public ICommand RunFunctionDebuggerCommand { get; }
    public ICommand OpenLogFolderCommand { get; }
    public ICommand CloseAllActiveGpuAppsCommand { get; }
    public ICommand SafeGpuOptimizeCommand { get; }
    public ICommand RefreshGpuVramCommand { get; }
    public ICommand FindFileLockCommand { get; }
    public ICommand ToggleBoostCommand { get; }
    public ICommand TrimProcessCommand { get; }
    public ICommand KillProcessCommand { get; }
    public ICommand ExcludeProcessCommand { get; }
    public ICommand SetProcessPriorityCommand { get; }
    public ICommand OpenProcessLocationCommand { get; }
    public ICommand RefreshStartupCommand { get; }
    public ICommand DisableStartupCommand { get; }
    public ICommand ToggleDebloatCommand { get; }
    public ICommand AddExclusionCommand { get; }
    public ICommand RemoveExclusionCommand { get; }
    public ICommand SaveSettingsCommand { get; }
    public ICommand ScanStorageCommand { get; }
    public ICommand CancelStorageScanCommand { get; }
    public ICommand DrillUpStorageCommand { get; }
    public ICommand OpenStorageItemCommand { get; }
    public ICommand RecycleStorageItemCommand { get; }
    public ICommand DeleteStorageItemCommand { get; }
    public ICommand ScanJunkCommand { get; }
    public ICommand CleanJunkCommand { get; }

    public MainViewModel(ConfigService? configService = null)
    {
        _configService = configService ?? new ConfigService();
        _isBasicMode = _configService.Config.IsBasicMode;
        _telemetryService = new TelemetryService(_configService);
        _optimizerService = new MemoryOptimizerService(_configService);
        _startupService = new StartupSentinelService(_configService);
        _debloatService = new DebloatService(_configService);
        _storageService = new StorageAnalyzerService();
        _junkService = new JunkCleanerService();
        _boostService = new BoostModeService(_optimizerService);

        NavigateCommand = new RelayCommand(p => ActiveTab = p?.ToString() ?? "Dashboard");
        QuickOptimizeCommand = new RelayCommand(_ => RunQuickOptimize("Manual / Hotkey"));
        PurgeStandbyCommand = new RelayCommand(_ => RunPurgeStandby());
        SuspendProcessCommand = new RelayCommand(p => SetProcessSuspended(p as ProcessMetric, true));
        ResumeProcessCommand = new RelayCommand(p => SetProcessSuspended(p as ProcessMetric, false));
        RestartExplorerCommand = new RelayCommand(_ => RestartExplorer());
        ToggleMiniMonitorCommand = new RelayCommand(_ => ToggleMiniMonitor());
        ToggleRenderModeCommand = new RelayCommand(_ => IsBasicMode = !IsBasicMode);
        ExecutePaletteItemCommand = new RelayCommand(p =>
        {
            if (p is CommandPaletteItem item)
            {
                IsCommandPaletteOpen = false;
                if (item.Command.CanExecute(item.Parameter))
                    item.Command.Execute(item.Parameter);
            }
        });
        RunApiSelfTestCommand = new RelayCommand(_ => RunApiSelfTest());
        RunFunctionDebuggerCommand = new RelayCommand(_ => _ = RunFunctionDebuggerAsync());
        OpenLogFolderCommand = new RelayCommand(_ => OpenLogFolder());
        CloseAllActiveGpuAppsCommand = new RelayCommand(_ => CloseGpuTargets(ActiveGpuApps.ToList(), "Close Active GPU Apps"));
        SafeGpuOptimizeCommand = new RelayCommand(_ => CloseGpuTargets(VramConsumers.ToList(), "Safe GPU Optimize"));
        RefreshGpuVramCommand = new RelayCommand(_ => _ = RefreshGpuVramAsync());
        FindFileLockCommand = new RelayCommand(_ => FindFileLockInteractive());
        ToggleBoostCommand = new RelayCommand(_ => _ = ToggleBoostModeAsync());
        TrimProcessCommand = new RelayCommand(p => TrimSingleProcess(p as ProcessMetric));
        KillProcessCommand = new RelayCommand(p => KillSingleProcess(p as ProcessMetric));
        ExcludeProcessCommand = new RelayCommand(p => ExcludeSingleProcess(p as ProcessMetric));
        SetProcessPriorityCommand = new RelayCommand(p => SetPriorityFromParameter(p));
        OpenProcessLocationCommand = new RelayCommand(p => OpenProcessLocation(p as ProcessMetric));
        RefreshStartupCommand = new RelayCommand(_ => LoadStartupItems());
        DisableStartupCommand = new RelayCommand(p => DisableStartupItem(p as StartupItem));
        ToggleDebloatCommand = new RelayCommand(p => ToggleDebloatFeature(p as DebloatFeature));
        AddExclusionCommand = new RelayCommand(_ => AddManualExclusion());
        RemoveExclusionCommand = new RelayCommand(p => RemoveExclusion(p?.ToString()));
        SaveSettingsCommand = new RelayCommand(_ =>
        {
            Config.FreeRamThresholdPercent = Math.Clamp(Config.FreeRamThresholdPercent, 5, 95);
            Config.AutoOptimizeIntervalMinutes = Math.Max(1, Config.AutoOptimizeIntervalMinutes);
            _configService.SaveConfig();
            ApplyStartupTask(Config.StartWithWindows);
            Log("SETTINGS", "Configuration saved to %ProgramData%\\MemZero\\config.json.");
        });

        ScanStorageCommand = new RelayCommand(_ => StartStorageScan());
        CancelStorageScanCommand = new RelayCommand(_ => _storageCts?.Cancel());
        DrillUpStorageCommand = new RelayCommand(_ =>
        {
            if (CurrentTreemapRoot?.Parent != null)
                CurrentTreemapRoot = CurrentTreemapRoot.Parent;
        });
        OpenStorageItemCommand = new RelayCommand(p =>
        {
            var node = (p as StorageNode) ?? SelectedStorageNode;
            if (node != null) StorageAnalyzerService.OpenInExplorer(node.FullPath);
        });
        RecycleStorageItemCommand = new RelayCommand(p => RecycleStorageItem((p as StorageNode) ?? SelectedStorageNode));
        DeleteStorageItemCommand = new RelayCommand(p => PermanentDeleteStorageItem((p as StorageNode) ?? SelectedStorageNode));

        ScanJunkCommand = new RelayCommand(_ => ScanJunkAsync());
        CleanJunkCommand = new RelayCommand(_ => CleanJunkAsync());
        RunWinSxSCleanupCommand = new RelayCommand(_ => RunWinSxSCleanupAsync());
        CancelWinSxSCommand = new RelayCommand(_ => _winSxsCts?.Cancel());
        RestoreStartupCommand = new RelayCommand(p => RestoreStartupItem(p as StartupItem));

        SetProcessViewModeCommand = new RelayCommand(p => ProcessViewMode = p?.ToString() ?? "Flat");
        ToggleEfficiencyModeCommand = new RelayCommand(p => ToggleInspectorEfficiencyMode(p is bool b ? b : true));
        CleanMemoryRegionsCommand = new RelayCommand(_ => RunCleanMemoryRegions());
        CloseInspectorCommand = new RelayCommand(_ => IsInspectorOpen = false);
        ApplyAffinityCommand = new RelayCommand(_ => ApplyAffinity());
        ApplyIoPriorityCommand = new RelayCommand(_ => ApplyIoPriority());
        ApplySoftRamCapCommand = new RelayCommand(_ => ApplySoftRamCap());
        FindDuplicatesCommand = new RelayCommand(_ => RunDuplicateScanAsync());
        FindEmptyFoldersCommand = new RelayCommand(_ => RunEmptyFolderScan());
        ExportStorageCsvCommand = new RelayCommand(_ => ExportStorageCsv());
        SetStorageViewModeCommand = new RelayCommand(p => StorageViewMode = p?.ToString() ?? "Treemap");
        StageStorageItemCommand = new RelayCommand(p => StageStorageItem(p as StorageNode ?? SelectedStorageNode));
        UnstageStorageItemCommand = new RelayCommand(p => UnstageStorageItem(p as StorageNode));
        ClearStagedCommand = new RelayCommand(_ => { StagedDeleteItems.Clear(); OnPropertyChanged(nameof(StagedSummary)); });
        RecycleStagedCommand = new RelayCommand(_ => ExecuteStagedDeleteAsync(permanent: false));
        DeleteStagedCommand = new RelayCommand(_ => ExecuteStagedDeleteAsync(permanent: true));
        BrowseReferenceFolderCommand = new RelayCommand(_ => BrowseReferenceFolder());
        DeduplicateHardlinkCommand = new RelayCommand(p => DeduplicateWithHardlinkAsync(p as DuplicateFileGroup));
        PreviewJunkCommand = new RelayCommand(_ => PreviewJunkFiles());
        CreateRestorePointCommand = new RelayCommand(_ => CreateRestorePointAsync());
        ApplyDebloatProfileCommand = new RelayCommand(p => ApplyDebloatProfile(p?.ToString() ?? "Balanced"));
        ExportDebloatProfileCommand = new RelayCommand(_ => ExportDebloatProfile());
        ImportDebloatProfileCommand = new RelayCommand(_ => ImportDebloatProfile());

        _allPaletteCommands.AddRange(new[]
        {
            new CommandPaletteItem("Go to Dashboard", "System metrics, RAM composition & sparklines", NavigateCommand, "Dashboard"),
            new CommandPaletteItem("Go to Processes", "Process Explorer, Inspector & File Lock Finder", NavigateCommand, "Processes"),
            new CommandPaletteItem("Go to GPU & VRAM", "Per-process GPU % & Dedicated/Shared VRAM", NavigateCommand, "GpuVram"),
            new CommandPaletteItem("Go to Storage Analyzer", "Treemap, Duplicates, Empty Folders & CSV", NavigateCommand, "Storage"),
            new CommandPaletteItem("Go to Junk Cleaner", "Caches, Browser Cache-Only & Dry-Run Preview", NavigateCommand, "Junk"),
            new CommandPaletteItem("Go to Startup Sentinel", "Reversible StartupApproved & active PIDs", NavigateCommand, "Startup"),
            new CommandPaletteItem("Go to Debloat & Services", "Safe telemetry/widgets/restore point & profiles", NavigateCommand, "Debloat"),
            new CommandPaletteItem("Go to Settings & Logs", "Auto-optimize, exclusions & API self-test", NavigateCommand, "Settings"),
            new CommandPaletteItem("Quick Optimize", "Trim working sets & purge standby list", QuickOptimizeCommand, null),
            new CommandPaletteItem("Purge Standby List", "Free standby pages without trimming active apps", PurgeStandbyCommand, null),
            new CommandPaletteItem("Toggle Basic Mode", "Switch between Liquid Glass & Zero-GPU Basic Mode", ToggleRenderModeCommand, null),
            new CommandPaletteItem("Toggle Mini Monitor", "Show/hide always-on-top floating RAM pill", ToggleMiniMonitorCommand, null),
            new CommandPaletteItem("Run API Self-Test", "Verify Win32 privileges, PDH & Restart Manager", RunApiSelfTestCommand, null)
        });
        FilterPaletteCommands();

        var privs = PrivilegeService.EnableRequiredPrivileges();
        foreach (var kv in privs)
            Log("PRIVILEGE", $"{kv.Key}: {(kv.Value ? "Enabled" : "Denied")}");

        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
            AvailableDrives.Add(d.RootDirectory.FullName);
        if (AvailableDrives.Count > 0)
            SelectedDrive = AvailableDrives[0];

        foreach (var jc in _junkService.GetCategories())
            JunkCategories.Add(jc);

        SyncExclusions();
        LoadStartupItems();
        LoadDebloatFeatures();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_isBasicMode ? 3 : 1) };
        _pollTimer.Tick += async (_, _) => await PollTickAsync();
        _pollTimer.Start();
    }

    private void ApplyBasicModeState(bool isBasic)
    {
        Config.IsBasicMode = isBasic;
        _configService.SaveConfig();

        if (!_isTrayIdleSleep)
            _pollTimer.Interval = TimeSpan.FromSeconds(isBasic ? 3 : 1);

        if (isBasic)
            SelfTrim();

        BasicModeChanged?.Invoke(isBasic);
        Log("MODE", isBasic ? "Switched to Basic (Zero-GPU) Mode." : "Switched to Liquid Glass Mode.");
    }

    private bool _isMainHiddenInTray;

    public void SetTrayIdleSleep(bool hideToTray)
    {
        _isMainHiddenInTray = hideToTray;
        bool shouldSleep = hideToTray && (_miniMonitor == null || !_miniMonitor.IsVisible);
        if (_isTrayIdleSleep == shouldSleep) return;
        _isTrayIdleSleep = shouldSleep;

        if (shouldSleep)
        {
            SelfTrim();
            if (!Config.AutoOptimizeByThreshold && !Config.AutoOptimizeByInterval)
            {
                _pollTimer.Stop();
            }
            else
            {
                _pollTimer.Interval = TimeSpan.FromSeconds(5);
                if (!_pollTimer.IsEnabled) _pollTimer.Start();
            }
        }
        else
        {
            _pollTimer.Interval = TimeSpan.FromSeconds(IsBasicMode ? 3 : 1);
            if (!_pollTimer.IsEnabled) _pollTimer.Start();
            _ = PollTickAsync();
        }
    }

    public static void SelfTrim()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, false);
            using var proc = Process.GetCurrentProcess();
            Native.Win32Api.EmptyWorkingSet(proc.Handle);
        }
        catch { }
    }

    private void ApplyStartupTask(bool enable)
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return;

            var psi = new ProcessStartInfo("schtasks.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                Arguments = enable
                    ? $"/Create /TN \"MemZeroAutoStart\" /TR \"\\\"{exePath}\\\"\" /SC ONLOGON /RL HIGHEST /F"
                    : "/Delete /TN \"MemZeroAutoStart\" /F"
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
        }
        catch (Exception ex)
        {
            Log("WARN", $"Startup task update failed: {ex.Message}");
        }
    }

    private async Task PollTickAsync()
    {
        if (Interlocked.Exchange(ref _isPolling, 1) == 1) return;
        try
        {
            if (_isTrayIdleSleep)
            {
                var lightSys = await Task.Run(() => _telemetryService.PollLightMemoryOnly());
                System = lightSys;
                TrayRamPercentChanged?.Invoke((int)Math.Round(lightSys.RamPercent), Config.UseLiveRamTrayIcon);
                CheckAutoOptimization(lightSys);
                return;
            }

            var sw = Stopwatch.StartNew();
            bool includePdh = !IsBasicMode || ActiveTab == "GpuVram";
            var (sys, procs) = await Task.Run(() => _telemetryService.PollSnapshot(includePdh));
            sw.Stop();
            System = sys;
            _allProcesses = procs;

            TrayRamPercentChanged?.Invoke((int)Math.Round(sys.RamPercent), Config.UseLiveRamTrayIcon);

            var (selfMb, handles, gdi) = DiagnosticsService.GetSelfMetrics();
            LastTickLatencyMs = sw.ElapsedMilliseconds;
            DiagnosticsSummary = $"Latency: {sw.ElapsedMilliseconds} ms  |  MemZero RAM: {selfMb:F1} MB  |  Handles: {handles}  |  GDI: {gdi}";

            if (Config.IslcEnabled &&
                MemoryOptimizerService.ShouldTriggerIslcStandbyPurge(
                    _telemetryService.LatestMemoryListInfo,
                    _telemetryService.PageSizeBytes,
                    Config.IslcMinStandbyMb,
                    Config.IslcMaxFreeRamMb,
                    _lastIslcPurgeUtc,
                    TimeSpan.FromSeconds(Math.Max(5, Config.IslcCooldownSeconds))))
            {
                _lastIslcPurgeUtc = DateTime.UtcNow;
                _ = Task.Run(() =>
                {
                    if (_optimizerService.PurgeStandbyList(out string reason))
                        global::System.Windows.Application.Current.Dispatcher.Invoke(() => Log("ISLC", reason));
                });
            }

            if (Config.ResponsivenessGovernorEnabled)
            {
                _governor.EvaluateTick(
                    sys.CpuPercent,
                    procs,
                    (pid, name) => MemoryOptimizerService.IsProtectedProcess(name, pid) || _configService.IsExcluded(name),
                    Config.GovernorEcoQosEscalation);
            }

            UpdateSparklines(sys);
            UpdateTopRamConsumers(procs);
            LeakCount = procs.Count(p => p.IsLeakWarning);
            if (ActiveTab == "Processes")
                ApplyProcessFilter();
            else if (ActiveTab == "GpuVram")
                RefreshGpuAndVramCollections();
            CheckAutoOptimization(sys);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Telemetry poll failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private void UpdateSparklines(SystemMetrics sys)
    {
        PushSample(_ramHistory, sys.RamPercent);
        PushSample(_cpuHistory, sys.CpuPercent);
        PushSample(_gpuHistory, sys.GpuPercent);
        PushSample(_diskHistory, sys.DiskIoMbPerSec);
        PushSample(_netHistory, sys.NetworkKbPerSec);

        UpdateSparklineBuffer(_ramSparkline, _ramHistory, 100);
        UpdateSparklineBuffer(_cpuSparkline, _cpuHistory, 100);
        UpdateSparklineBuffer(_gpuSparkline, _gpuHistory, 100);
        UpdateSparklineBuffer(_diskSparkline, _diskHistory, Math.Max(10, _diskHistory.Max()));
        UpdateSparklineBuffer(_netSparkline, _netHistory, Math.Max(100, _netHistory.Max()));

        string ts = DateTime.Now.ToString("HH:mm:ss");
        var topRam = _allProcesses.OrderByDescending(p => p.RamMb).FirstOrDefault();
        var topCpu = _allProcesses.OrderByDescending(p => p.CpuPercent).FirstOrDefault();
        var topGpu = _allProcesses.OrderByDescending(p => p.GpuPercent).FirstOrDefault();
        RamTooltip = $"{ts}  •  {sys.RamPercent:F0}% ({sys.UsedRamGb:F1} GB)  •  Top: {topRam?.Name ?? "-"} ({topRam?.RamMb ?? 0:F0} MB)";
        CpuTooltip = $"{ts}  •  {sys.CpuPercent:F1}%  •  Top: {topCpu?.Name ?? "-"} ({topCpu?.CpuPercent ?? 0:F1}%)";
        GpuTooltip = $"{ts}  •  {sys.GpuPercent:F1}% ({sys.UsedVramGb:F2} GB VRAM)  •  Top: {topGpu?.Name ?? "-"}";
        DiskTooltip = $"{ts}  •  {sys.DiskIoMbPerSec:F2} MB/s total disk I/O";
        NetTooltip = $"{ts}  •  {sys.NetworkKbPerSec:F1} KB/s across active NICs";
    }

    private static void PushSample(Queue<double> q, double val)
    {
        q.Enqueue(val);
        while (q.Count > HistoryCapacity) q.Dequeue();
    }

    private static void UpdateSparklineBuffer(PointCollection pts, Queue<double> samples, double maxScale)
    {
        const double width = 160;
        const double height = 28;
        pts.Clear();
        if (samples.Count == 0) return;

        int i = 0;
        int count = Math.Max(1, samples.Count - 1);
        foreach (double v in samples)
        {
            double x = (i / (double)count) * width;
            double norm = Math.Clamp(v / Math.Max(0.001, maxScale), 0, 1);
            double y = height - (norm * (height - 2)) - 1;
            pts.Add(new Point(x, y));
            i++;
        }
    }

    private void UpdateTopRamConsumers(List<ProcessMetric> procs)
    {
        var top5 = procs.Where(p => !p.IsProtected).Take(5).ToList();
        TopRamConsumers.Clear();
        foreach (var item in top5)
            TopRamConsumers.Add(item);
    }

    private void ApplyProcessFilter()
    {
        string q = SearchQuery.Trim();
        var baseDesired = string.IsNullOrEmpty(q)
            ? _allProcesses
            : _allProcesses.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Pid.ToString().Contains(q)).ToList();

        List<ProcessMetric> desired;
        if (ProcessViewMode == "Grouped")
        {
            desired = baseDesired
                .GroupBy(p => ConfigService.NormalizeName(p.Name), StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    var first = g.First();
                    int count = g.Count();
                    return new ProcessMetric
                    {
                        Pid = first.Pid,
                        Name = count > 1 ? $"{g.Key} ({count})" : g.Key,
                        InstanceCount = count,
                        RamMb = Math.Round(g.Sum(x => x.RamMb), 1),
                        CpuPercent = Math.Round(Math.Clamp(g.Sum(x => x.CpuPercent), 0, 100), 1),
                        GpuPercent = Math.Round(Math.Clamp(g.Sum(x => x.GpuPercent), 0, 100), 1),
                        DedicatedVramMb = Math.Round(g.Sum(x => x.DedicatedVramMb), 1),
                        SharedVramMb = Math.Round(g.Sum(x => x.SharedVramMb), 1),
                        DiskIoMbPerSec = Math.Round(g.Sum(x => x.DiskIoMbPerSec), 2),
                        TcpUdpCount = g.Sum(x => x.TcpUdpCount),
                        IsProtected = g.Any(x => x.IsProtected),
                        IsExcluded = g.All(x => x.IsExcluded),
                        IsLeakWarning = g.Any(x => x.IsLeakWarning)
                    };
                })
                .OrderByDescending(p => p.RamMb)
                .ToList();

            FilteredProcesses.Clear();
            foreach (var item in desired) FilteredProcesses.Add(item);
        }
        else if (ProcessViewMode == "Tree")
        {
            desired = BuildProcessTree(baseDesired);
            FilteredProcesses.Clear();
            foreach (var item in desired) FilteredProcesses.Add(item);
        }
        else
        {
            desired = baseDesired;
            var desiredByPid = desired.ToDictionary(p => p.Pid);

            for (int i = FilteredProcesses.Count - 1; i >= 0; i--)
            {
                if (!desiredByPid.ContainsKey(FilteredProcesses[i].Pid) || FilteredProcesses[i].InstanceCount > 1 || FilteredProcesses[i].TreeDepth > 0)
                    FilteredProcesses.RemoveAt(i);
            }

            var existingByPid = FilteredProcesses.ToDictionary(p => p.Pid);
            foreach (var fresh in desired)
            {
                if (existingByPid.TryGetValue(fresh.Pid, out var existing))
                {
                    existing.Name = fresh.Name;
                    existing.RamMb = fresh.RamMb;
                    existing.CpuPercent = fresh.CpuPercent;
                    existing.GpuPercent = fresh.GpuPercent;
                    existing.DedicatedVramMb = fresh.DedicatedVramMb;
                    existing.SharedVramMb = fresh.SharedVramMb;
                    existing.TcpUdpCount = fresh.TcpUdpCount;
                    existing.DiskIoMbPerSec = fresh.DiskIoMbPerSec;
                    existing.NetworkKbPerSec = fresh.NetworkKbPerSec;
                    existing.IsProtected = fresh.IsProtected;
                    existing.IsExcluded = fresh.IsExcluded;
                    existing.IsLeakWarning = fresh.IsLeakWarning;
                    existing.TreeDepth = 0;
                }
                else
                {
                    FilteredProcesses.Add(fresh);
                }
            }
        }

        double totalMb = baseDesired.Sum(p => p.RamMb);
        ProcessFooterSummary = $"Processes: {baseDesired.Count} ({desired.Count} rows)  |  Total Working Set: {totalMb:N1} MB  |  {LeakBadgeText}";
    }

    public void ToggleMiniMonitor()
    {
        if (_miniMonitor == null)
        {
            _miniMonitor = new Views.MiniMonitorWindow(this);
            _miniMonitor.IsVisibleChanged += (_, _) => SetTrayIdleSleep(_isMainHiddenInTray);
            _miniMonitor.Show();
        }
        else if (_miniMonitor.IsVisible)
        {
            _miniMonitor.Hide();
        }
        else
        {
            _miniMonitor.Show();
        }
    }

    public void RunApiSelfTest() => SelfTestOutput = DiagnosticsService.RunApiSelfTest();

    public async Task<bool> RunFunctionDebuggerAsync()
    {
        SelfTestOutput = "Running step-by-step Function Debugger across all tabs...";
        var dbg = new FunctionDebuggerService();
        var (allPassed, results, summary) = await dbg.RunAllAsync(this, _configService);
        var lines = new List<string> { summary };
        foreach (var r in results)
            lines.Add($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Area}: {r.FunctionName} — {r.Observed}");
        SelfTestOutput = string.Join(Environment.NewLine, lines);
        return allPassed;
    }

    public void OpenLogFolder() => DiagnosticsService.OpenLogFolder();

    public async Task RefreshGpuVramAsync()
    {
        bool acquired = false;
        for (int i = 0; i < 15; i++)
        {
            if (Interlocked.Exchange(ref _isPolling, 1) == 0) { acquired = true; break; }
            await Task.Delay(100);
        }
        if (!acquired)
        {
            RefreshGpuAndVramCollections();
            return;
        }
        try
        {
            var (sys, procs) = await Task.Run(() => _telemetryService.PollSnapshot(includePdhGpu: true, forcePdhRefresh: true));
            System = sys;
            _allProcesses = procs;
            RefreshGpuAndVramCollections();
            Log("GPU", $"Refreshed GPU & VRAM: {sys.GpuAdapterName} | {sys.UsedVramGb:F2} GB Dedicated | {ActiveGpuApps.Count} Active");
        }
        catch (Exception ex)
        {
            Log("ERROR", $"GPU refresh failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    public void RefreshGpuAndVramCollections()
    {
        var active = _allProcesses
            .Where(p => p.GpuPercent > 0)
            .OrderByDescending(p => p.GpuPercent)
            .ThenByDescending(p => p.DedicatedVramMb)
            .ToList();

        ActiveGpuApps.Clear();
        foreach (var item in active) ActiveGpuApps.Add(item);

        var vram = _allProcesses
            .Where(p => p.DedicatedVramMb > 0 || p.SharedVramMb > 0)
            .OrderByDescending(p => p.DedicatedVramMb)
            .ThenByDescending(p => p.SharedVramMb)
            .ToList();

        VramConsumers.Clear();
        foreach (var item in vram) VramConsumers.Add(item);

        GpuVramSummary = $"{System.UsedVramGb:F2} GB Dedicated VRAM  |  {ActiveGpuApps.Count} Active GPU";
    }

    private void CloseGpuTargets(List<ProcessMetric> targets, string mode)
    {
        var eligible = targets
            .Where(p => !p.IsProtected && !p.IsExcluded)
            .ToList();

        if (eligible.Count == 0)
        {
            Log("GPU", $"[{mode}] No closable non-protected, non-excluded GPU/VRAM processes found.");
            return;
        }

        double totalMb = eligible.Sum(p => p.DedicatedVramMb);
        string preview = string.Join("\n", eligible.Take(12).Select(p => $"• {p.Name} (PID {p.Pid}) — {p.DedicatedVramMb:F1} MB VRAM, {p.GpuPercent:F1}% GPU"));
        if (eligible.Count > 12)
            preview += $"\n...and {eligible.Count - 12} more";

        var confirm = global::System.Windows.MessageBox.Show(
            $"Close {eligible.Count} non-critical process(es) to reclaim ~{totalMb:F1} MB Dedicated VRAM?\n\n{preview}",
            mode,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        _ = Task.Run(() =>
        {
            var (_, _, details) = _optimizerService.CloseNonCriticalGpuApps(eligible, mode);
            global::System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                foreach (var line in details) Log("GPU", line);
                RefreshGpuAndVramCollections();
            });
        });
    }

    private void FindFileLockInteractive()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select a locked file to inspect locking processes",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;

        var locks = new FileLockService().FindLockingProcesses(dlg.FileName);
        if (locks.Count == 0)
        {
            global::System.Windows.MessageBox.Show($"No active file locks found on:\n{dlg.FileName}", "Find File Lock", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string msg = string.Join("\n", locks.Select(l => $"• {l.AppName} (PID {l.Pid}) [{(l.IsProtected ? "Protected" : "Closable")}]"));
        Log("LOCK", $"Locks on {Path.GetFileName(dlg.FileName)}: {locks.Count} process(es).");
        global::System.Windows.MessageBox.Show($"Locking processes for {Path.GetFileName(dlg.FileName)}:\n\n{msg}", "Find File Lock", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    public void RunPurgeStandby()
    {
        if (_optimizerService.PurgeStandbyList(out string reason))
            Log("MEMORY", reason);
        else
            Log("WARN", reason);
    }

    private void SetProcessSuspended(ProcessMetric? proc, bool suspend)
    {
        if (proc == null) return;
        if (_optimizerService.SetProcessSuspended(proc.Pid, proc.Name, suspend, out string reason))
            Log("PROCESS", reason);
        else
            Log("WARN", reason);
    }

    private void RestartExplorer()
    {
        _ = Task.Run(() =>
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("explorer"))
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                Log("SYSTEM", "Restarted Windows Explorer (explorer.exe).");
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Failed to restart Explorer: {ex.Message}");
            }
        });
    }

    private void CheckAutoOptimization(SystemMetrics sys)
    {
        if (sys.TotalRamGb <= 0) return;
        double freePct = (sys.FreeRamGb / sys.TotalRamGb) * 100.0;
        int threshold = Math.Clamp(Config.FreeRamThresholdPercent, 5, 95);
        int intervalMin = Math.Max(1, Config.AutoOptimizeIntervalMinutes);
        var elapsed = DateTime.UtcNow - _lastAutoOptimize;

        if (Config.AutoOptimizeByThreshold && freePct < threshold && elapsed.TotalSeconds >= 60)
        {
            RunQuickOptimize($"Auto-Threshold (Free RAM {freePct:F1}% < {threshold}%)");
        }
        else if (Config.AutoOptimizeByInterval && elapsed.TotalMinutes >= intervalMin)
        {
            RunQuickOptimize($"Auto-Interval ({intervalMin}m)");
        }
    }

    public void RunQuickOptimize(string trigger) => _ = RunQuickOptimizeAsync(trigger);

    public async Task RunQuickOptimizeAsync(string trigger)
    {
        if (Interlocked.Exchange(ref _isOptimizing, 1) == 1) return;
        try
        {
            _lastAutoOptimize = DateTime.UtcNow;
            var (freedMb, details) = await Task.Run(() => _optimizerService.QuickOptimize());
            Log("OPTIMIZE", $"[{trigger}] Freed {freedMb:F1} MB physical RAM.");
            foreach (var d in details)
                Log("DETAIL", d);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Optimization failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isOptimizing, 0);
        }
    }

    public async Task ToggleBoostModeAsync()
    {
        if (Interlocked.Exchange(ref _isBoosting, 1) == 1) return;
        try
        {
            var (_, msg) = await Task.Run(() =>
                _boostService.IsBoostActive ? _boostService.DisableBoost() : _boostService.EnableBoost());
            IsBoostActive = _boostService.IsBoostActive;
            Log("BOOST", msg);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Boost toggle failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _isBoosting, 0);
        }
    }

    private void TrimSingleProcess(ProcessMetric? proc)
    {
        if (proc == null) return;
        _optimizerService.TrimProcessWorkingSet(proc.Pid, proc.Name, out string msg);
        Log("TRIM", msg);
    }

    private void KillSingleProcess(ProcessMetric? proc)
    {
        if (proc == null) return;
        var confirm = global::System.Windows.MessageBox.Show(
            $"Terminate '{proc.Name}' (PID {proc.Pid})?",
            "Confirm Process Termination",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        _optimizerService.KillProcessSafely(proc.Pid, proc.Name, out string msg);
        Log("KILL", msg);
    }

    private void ExcludeSingleProcess(ProcessMetric? proc)
    {
        if (proc == null) return;
        _configService.AddExclusion(proc.Name);
        SyncExclusions();
        Log("EXCLUSION", $"Added {proc.Name} to Exclusion List.");
    }

    private void SetPriorityFromParameter(object? parameter)
    {
        if (parameter is not object[] args || args.Length != 2) return;
        if (args[0] is not ProcessMetric proc || args[1] is not string prioStr) return;
        if (!Enum.TryParse<ProcessPriorityClass>(prioStr, out var priority)) return;

        _optimizerService.SetProcessPriority(proc.Pid, proc.Name, priority, out string msg);
        Log("PRIORITY", msg);
    }

    private void OpenProcessLocation(ProcessMetric? proc)
    {
        if (proc == null) return;
        string? path = MemoryOptimizerService.TryGetProcessImagePath(proc.Pid);
        if (!string.IsNullOrEmpty(path))
            StorageAnalyzerService.OpenInExplorer(path);
        else
            Log("INFO", $"Cannot resolve executable path for {proc.Name} (PID {proc.Pid}).");
    }

    private void AddManualExclusion()
    {
        if (string.IsNullOrWhiteSpace(NewExclusionName)) return;
        _configService.AddExclusion(NewExclusionName);
        NewExclusionName = string.Empty;
        SyncExclusions();
        Log("EXCLUSION", "Updated exclusion list.");
    }

    private void RemoveExclusion(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        _configService.RemoveExclusion(name);
        SyncExclusions();
        Log("EXCLUSION", $"Removed {name} from Exclusion List.");
    }

    private void SyncExclusions()
    {
        ExclusionList.Clear();
        foreach (var item in Config.ExclusionList)
            ExclusionList.Add(item);
    }

    private async void StartStorageScan()
    {
        if (IsScanningStorage || string.IsNullOrWhiteSpace(SelectedDrive)) return;

        _storageCts?.Cancel();
        _storageCts?.Dispose();
        _storageCts = new CancellationTokenSource();
        var ct = _storageCts.Token;

        IsScanningStorage = true;
        StorageScanStatus = $"Scanning {SelectedDrive}...";
        StorageRoots.Clear();
        ExtensionStats.Clear();
        CurrentTreemapRoot = null;

        var progress = new Progress<ScanProgress>(p =>
        {
            StorageScanStatus = $"Scanning {SelectedDrive} — {p.FilesScanned:N0} files, {p.FoldersScanned:N0} folders ({StorageNode.FormatBytes(p.TotalBytes)})";
        });

        try
        {
            var (root, exts) = await _storageService.ScanDirectoryAsync(SelectedDrive, progress, ct);
            StorageRoots.Add(root);
            CurrentTreemapRoot = root;
            SelectedStorageNode = root;
            foreach (var ext in exts) ExtensionStats.Add(ext);
            LargestFiles.Clear();
            foreach (var lf in StorageAnalyzerService.GetTopLargestFiles(root, 100))
                LargestFiles.Add(lf);
            StorageScanEngineBadge = $"{_storageService.LastScanEngine} · {_storageService.LastScanElapsedMs:F0} ms";
            StorageScanStatus = $"Completed ({_storageService.LastScanEngine}): {root.FileCount:N0} files in {root.FolderCount:N0} folders ({root.FormattedSize})";
            Log("STORAGE", $"Scanned {SelectedDrive} via {_storageService.LastScanEngine} in {_storageService.LastScanElapsedMs:F0} ms: {root.FormattedSize} across {root.FileCount:N0} files.");
        }
        catch (OperationCanceledException)
        {
            StorageScanStatus = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StorageScanStatus = $"Scan failed: {ex.Message}";
            Log("ERROR", $"Storage scan failed: {ex.Message}");
        }
        finally
        {
            IsScanningStorage = false;
        }
    }

    private async void RecycleStorageItem(StorageNode? node)
    {
        await DeleteStorageItemAsync(node, permanent: false);
    }

    private async void PermanentDeleteStorageItem(StorageNode? node)
    {
        await DeleteStorageItemAsync(node, permanent: true);
    }

    private async Task DeleteStorageItemAsync(StorageNode? node, bool permanent)
    {
        if (node == null) return;
        string title = permanent ? "Confirm Permanent Delete" : "Confirm Recycle";
        string prompt = permanent
            ? $"PERMANENTLY delete '{node.FullPath}' ({node.FormattedSize})?\nThis cannot be undone."
            : $"Move '{node.FullPath}' ({node.FormattedSize}) to the Recycle Bin?";
        var icon = permanent ? MessageBoxImage.Warning : MessageBoxImage.Question;

        var confirm = global::System.Windows.MessageBox.Show(prompt, title, MessageBoxButton.YesNo, icon);
        if (confirm != MessageBoxResult.Yes) return;

        var (ok, msg) = await Task.Run(() => permanent
            ? StorageAnalyzerService.PermanentDelete(node.FullPath)
            : StorageAnalyzerService.SendToRecycleBin(node.FullPath));
        Log("STORAGE", msg);
        if (!ok || node.Parent == null) return;

        node.Parent.Children.Remove(node);
        long deltaBytes = node.SizeBytes;
        long deltaFiles = node.FileCount;
        long deltaFolders = node.IsDirectory ? node.FolderCount + 1 : 0;

        var cur = node.Parent;
        while (cur != null)
        {
            cur.SizeBytes = Math.Max(0, cur.SizeBytes - deltaBytes);
            cur.FileCount = Math.Max(0, cur.FileCount - deltaFiles);
            cur.FolderCount = Math.Max(0, cur.FolderCount - deltaFolders);
            cur = cur.Parent;
        }

        if (StorageRoots.Count > 0)
            StorageAnalyzerService.RecomputePercentages(StorageRoots[0]);

        var refreshRoot = CurrentTreemapRoot == node ? node.Parent : CurrentTreemapRoot;
        CurrentTreemapRoot = null;
        CurrentTreemapRoot = refreshRoot;
    }

    private async void ScanJunkAsync()
    {
        if (Interlocked.Exchange(ref _isJunkBusy, 1) == 1) return;
        try
        {
            JunkStatusSummary = "Scanning caches...";
            var results = await Task.Run(() => _junkService.ScanCategories(JunkCategories, CancellationToken.None));
            foreach (var r in results)
            {
                r.Category.ReclaimableBytes = r.Bytes;
                r.Category.FileCount = r.FileCount;
                r.Category.StatusText = r.StatusText;
            }
            long total = JunkCategories.Sum(c => c.ReclaimableBytes);
            JunkStatusSummary = $"Reclaimable space detected: {StorageNode.FormatBytes(total)}";
            Log("CLEANER", JunkStatusSummary);
        }
        catch (Exception ex)
        {
            JunkStatusSummary = $"Scan error: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _isJunkBusy, 0);
        }
    }

    private async void CleanJunkAsync()
    {
        if (Interlocked.Exchange(ref _isJunkBusy, 1) == 1) return;
        try
        {
            var selectedCount = JunkCategories.Count(c => c.IsSelected);
            if (selectedCount == 0)
            {
                JunkStatusSummary = "No categories selected.";
                return;
            }

            var confirm = global::System.Windows.MessageBox.Show(
                $"Clean {selectedCount} selected cache/junk categories (including Recycle Bin if checked)?",
                "Confirm Junk Cleanup",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;

            JunkStatusSummary = "Cleaning selected categories...";
            var (freed, files, skipped, updates) = await Task.Run(() => _junkService.CleanSelected(JunkCategories, CancellationToken.None));
            foreach (var u in updates)
            {
                u.Category.ReclaimableBytes = u.Bytes;
                u.Category.FileCount = u.FileCount;
                u.Category.StatusText = u.StatusText;
            }
            JunkStatusSummary = _junkService.LastLockedDetails.Count > 0
                ? $"Freed {StorageNode.FormatBytes(freed)} ({files:N0} removed, {skipped:N0} locked: {string.Join("; ", _junkService.LastLockedDetails.Take(3))})"
                : $"Freed {StorageNode.FormatBytes(freed)} ({files:N0} files removed, {skipped:N0} locked files skipped).";
            Log("CLEANER", JunkStatusSummary);
        }
        catch (Exception ex)
        {
            JunkStatusSummary = $"Clean error: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _isJunkBusy, 0);
        }
    }

    private async void RunWinSxSCleanupAsync()
    {
        if (_winSxsCts != null) return;
        if (WinSxSResetBase)
        {
            var confirm = global::System.Windows.MessageBox.Show(
                "Running DISM with /ResetBase permanently removes superseded component backups.\n" +
                "Existing Windows Updates can NO LONGER be uninstalled afterward (future updates remain uninstallable).\n\nProceed?",
                "Confirm WinSxS /ResetBase",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        _winSxsCts = new CancellationTokenSource();
        WinSxSStatus = "Running DISM WinSxS Component Store Cleanup...";
        var prog = new Progress<(int Percent, string Line)>(p =>
        {
            WinSxSStatus = p.Percent >= 0 ? $"DISM {p.Percent}% — {p.Line}" : p.Line;
        });

        try
        {
            var (_, summary) = await _junkService.RunWinSxSCleanupAsync(WinSxSResetBase, prog, _winSxsCts.Token);
            WinSxSStatus = summary;
            Log("CLEANER", summary);
        }
        catch (OperationCanceledException)
        {
            WinSxSStatus = "DISM WinSxS cleanup cancelled.";
        }
        catch (Exception ex)
        {
            WinSxSStatus = $"DISM error: {ex.Message}";
        }
        finally
        {
            _winSxsCts?.Dispose();
            _winSxsCts = null;
        }
    }

    private async void LoadStartupItems()
    {
        try
        {
            var items = await Task.Run(() => _startupService.ScanAllStartupItems());
            _allStartupItems.Clear();
            _allStartupItems.AddRange(items);
            ApplyStartupFilter();
            _ = StartupSentinelService.VerifyStartupSignaturesAsync(items, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Startup scan failed: {ex.Message}");
        }
    }

    private void ApplyStartupFilter()
    {
        StartupItems.Clear();
        foreach (var item in _allStartupItems)
        {
            if (HideMicrosoftSigned && item.IsMicrosoftSigned) continue;
            StartupItems.Add(item);
        }
    }

    private async void RestoreStartupItem(StartupItem? item)
    {
        if (item == null) return;
        var (ok, msg) = await Task.Run(() => _startupService.RestorePriorState(item));
        Log("SENTINEL", msg);
        if (ok) LoadStartupItems();
    }

    private async void DisableStartupItem(StartupItem? item)
    {
        if (item == null) return;
        var confirm = global::System.Windows.MessageBox.Show(
            $"Disable startup entry '{item.Name}' and terminate active processes?",
            "Confirm Disable & Kill",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var (ok, msg) = await Task.Run(() => _startupService.DisableAndTerminate(item));
            Log("SENTINEL", msg);
            if (ok) LoadStartupItems();
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Startup disable failed: {ex.Message}");
        }
    }

    private void LoadDebloatFeatures()
    {
        DebloatFeatures.Clear();
        foreach (var f in _debloatService.GetFeatures())
            DebloatFeatures.Add(f);
    }

    private async void ToggleDebloatFeature(DebloatFeature? feature)
    {
        if (feature == null) return;
        bool targetDisableState = !feature.IsDebloated;
        try
        {
            string msg = await Task.Run(() => _debloatService.SetFeatureState(feature.Id, targetDisableState));
            Log("DEBLOAT", msg);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Debloat toggle failed: {ex.Message}");
        }
        finally
        {
            LoadDebloatFeatures();
        }
    }

    public void RefreshActiveView()
    {
        switch (ActiveTab)
        {
            case "Startup": LoadStartupItems(); break;
            case "Debloat": LoadDebloatFeatures(); break;
            case "Junk": ScanJunkAsync(); break;
            case "Storage": StartStorageScan(); break;
        }
    }

    public void InspectSelectedProcess(ProcessMetric proc)
    {
        _ = Task.Run(() =>
        {
            var info = TelemetryService.InspectProcess(proc.Pid, proc.Name);
            global::System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                InspectedProcess = info;
                AffinityHexInput = $"0x{info.AffinityMask:X}";
                IsInspectorOpen = true;
            });
        });
    }

    private void ApplyAffinity()
    {
        if (InspectedProcess == null) return;
        string raw = AffinityHexInput.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase);
        if (!ulong.TryParse(raw, global::System.Globalization.NumberStyles.HexNumber, null, out ulong mask) || mask == 0)
        {
            Log("WARN", "Invalid hex CPU affinity mask.");
            return;
        }
        if (_optimizerService.SetProcessAffinity(InspectedProcess.Pid, InspectedProcess.Name, mask, out string reason))
            Log("PROCESS", reason);
        else
            Log("WARN", reason);
    }

    private void ApplyIoPriority()
    {
        if (InspectedProcess == null) return;
        if (_optimizerService.SetProcessIoPriority(InspectedProcess.Pid, InspectedProcess.Name, SelectedIoPriority, out string reason))
            Log("PROCESS", reason);
        else
            Log("WARN", reason);
    }

    private void ApplySoftRamCap()
    {
        if (InspectedProcess == null) return;
        if (!double.TryParse(SoftRamCapInput, out double capMb))
        {
            Log("WARN", "Invalid Soft RAM Cap MB value.");
            return;
        }
        if (_optimizerService.SetProcessSoftRamCap(InspectedProcess.Pid, InspectedProcess.Name, capMb, out string reason))
            Log("PROCESS", reason);
        else
            Log("WARN", reason);
    }

    private async void RunDuplicateScanAsync()
    {
        if (StorageRoots.Count == 0) { Log("STORAGE", "Run a Storage Scan first."); return; }
        var root = StorageRoots[0];
        string? refDir = string.IsNullOrWhiteSpace(ReferenceFolder) ? null : ReferenceFolder;
        Log("STORAGE", "Scanning for duplicate files (>1 MB, 4-stage Czkawka pipeline)...");
        var dups = await Task.Run(() => StorageAnalyzerService.FindDuplicates(root, 1_048_576, refDir));
        DuplicateGroups.Clear();
        foreach (var d in dups) DuplicateGroups.Add(d);
        Log("STORAGE", $"Found {dups.Count} duplicate file group(s).");
        SelfTrim();
    }

    public void StageStorageItem(StorageNode? node)
    {
        if (node == null || node.Parent == null) return;
        if (StorageAnalyzerService.IsProtectedSystemPath(node.FullPath))
        {
            Log("WARN", $"Blocked staging protected system path: {node.FullPath}");
            return;
        }
        if (!StagedDeleteItems.Contains(node))
        {
            StagedDeleteItems.Add(node);
            OnPropertyChanged(nameof(StagedSummary));
        }
    }

    public void UnstageStorageItem(StorageNode? node)
    {
        if (node == null) return;
        if (StagedDeleteItems.Remove(node))
            OnPropertyChanged(nameof(StagedSummary));
    }

    private async void ExecuteStagedDeleteAsync(bool permanent)
    {
        if (StagedDeleteItems.Count == 0) return;
        var items = StagedDeleteItems.ToList();
        long totalBytes = items.Sum(i => i.SizeBytes);
        string title = permanent ? "Confirm Permanent Delete (Staged)" : "Confirm Recycle (Staged)";
        string prompt = permanent
            ? $"PERMANENTLY delete {items.Count} staged item(s) ({StorageNode.FormatBytes(totalBytes)})?\nThis cannot be undone."
            : $"Move {items.Count} staged item(s) ({StorageNode.FormatBytes(totalBytes)}) to the Recycle Bin?";
        var confirm = global::System.Windows.MessageBox.Show(prompt, title, MessageBoxButton.YesNo,
            permanent ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        int deletedCount = 0;
        foreach (var node in items)
        {
            var (ok, msg) = await Task.Run(() => permanent
                ? StorageAnalyzerService.PermanentDelete(node.FullPath)
                : StorageAnalyzerService.SendToRecycleBin(node.FullPath));
            Log("STORAGE", msg);
            if (!ok) continue;

            deletedCount++;
            StagedDeleteItems.Remove(node);
            ApplyInPlaceDeletion(node);
        }

        OnPropertyChanged(nameof(StagedSummary));
        if (deletedCount > 0 && StorageRoots.Count > 0)
        {
            StorageAnalyzerService.RecomputePercentages(StorageRoots[0]);
            var refreshRoot = CurrentTreemapRoot;
            CurrentTreemapRoot = null;
            CurrentTreemapRoot = refreshRoot ?? StorageRoots[0];
        }
    }

    private void ApplyInPlaceDeletion(StorageNode node)
    {
        if (node.Parent == null) return;
        node.Parent.Children.Remove(node);
        long deltaBytes = node.SizeBytes;
        long deltaFiles = node.FileCount;
        long deltaFolders = node.IsDirectory ? node.FolderCount + 1 : 0;

        var cur = node.Parent;
        while (cur != null)
        {
            cur.SizeBytes = Math.Max(0, cur.SizeBytes - deltaBytes);
            cur.FileCount = Math.Max(0, cur.FileCount - deltaFiles);
            cur.FolderCount = Math.Max(0, cur.FolderCount - deltaFolders);
            cur = cur.Parent;
        }
    }

    private void BrowseReferenceFolder()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Select Protected Reference Folder" };
        if (dlg.ShowDialog() == true)
            ReferenceFolder = dlg.FolderName;
    }

    private async void DeduplicateWithHardlinkAsync(DuplicateFileGroup? group)
    {
        if (group == null || group.RemovablePaths.Count == 0)
        {
            Log("STORAGE", "No non-reference duplicate paths available to hardlink.");
            return;
        }

        string keeper = group.KeeperPath;
        var targets = group.RemovablePaths.ToList();
        var confirm = global::System.Windows.MessageBox.Show(
            $"Replace {targets.Count} duplicate file(s) ({group.FormattedWasted} savings) with NTFS hardlinks to:\n{keeper}\n\n" +
            "WARNING: Hardlinked paths share ONE underlying file on disk. Editing either path modifies both.",
            "Confirm NTFS Hardlink Deduplication",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        int linked = 0;
        foreach (var dup in targets)
        {
            var (ok, msg) = await Task.Run(() => DuplicateDeduplicator.TryReplaceDuplicateWithHardLink(keeper, dup));
            Log("STORAGE", msg);
            if (ok) linked++;
        }

        if (linked > 0)
        {
            DuplicateGroups.Remove(group);
            Log("STORAGE", $"Hardlink deduplication complete: {linked} file(s) linked to {keeper}.");
        }
    }

    private void RunEmptyFolderScan()
    {
        if (StorageRoots.Count == 0) { Log("STORAGE", "Run a Storage Scan first."); return; }
        var empty = StorageAnalyzerService.FindEmptyFolders(StorageRoots[0]);
        EmptyFolders.Clear();
        foreach (var e in empty) EmptyFolders.Add(e);
        Log("STORAGE", $"Found {empty.Count} empty folder(s).");
    }

    private void ExportStorageCsv()
    {
        if (StorageRoots.Count == 0) { Log("STORAGE", "Run a Storage Scan first."); return; }
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "CSV Files|*.csv", FileName = "MemZero_Storage_Report.csv" };
        if (dlg.ShowDialog() != true) return;
        StorageAnalyzerService.ExportCsv(StorageRoots[0], dlg.FileName);
        Log("STORAGE", $"Exported CSV report to {dlg.FileName}");
    }

    private void PreviewJunkFiles()
    {
        var files = _junkService.PreviewFiles(JunkCategories, 200);
        JunkPreviewFiles.Clear();
        foreach (var (fp, sz) in files)
            JunkPreviewFiles.Add($"{StorageNode.FormatBytes(sz),10}  {fp}");
        Log("JUNK", $"Dry-run preview: {files.Count} file(s) matched.");
    }

    private async void CreateRestorePointAsync()
    {
        Log("DEBLOAT", "Creating Windows System Restore Point...");
        var (ok, msg) = await Task.Run(() => DebloatService.CreateSystemRestorePoint());
        Log(ok ? "DEBLOAT" : "WARN", msg);
    }

    private void ApplyDebloatProfile(string profileName)
    {
        var logs = _debloatService.ApplyProfile(profileName);
        foreach (var l in logs) Log("DEBLOAT", l);
        LoadDebloatFeatures();
    }

    private void ExportDebloatProfile()
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { Filter = "JSON Profile|*.json", FileName = "memzero_debloat_profile.json" };
        if (dlg.ShowDialog() != true) return;
        File.WriteAllText(dlg.FileName, _debloatService.ExportProfileJson());
        Log("DEBLOAT", $"Exported debloat profile to {dlg.FileName}");
    }

    private void ImportDebloatProfile()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "JSON Profile|*.json", CheckFileExists = true };
        if (dlg.ShowDialog() != true) return;
        var map = _debloatService.ParseProfileJson(File.ReadAllText(dlg.FileName));
        if (map == null) { Log("WARN", "Invalid JSON profile."); return; }
        foreach (var kv in map)
            Log("DEBLOAT", _debloatService.SetFeatureState(kv.Key, kv.Value));
        LoadDebloatFeatures();
    }

    private void FilterPaletteCommands()
    {
        string q = CommandPaletteQuery.Trim();
        FilteredPaletteCommands.Clear();
        foreach (var item in _allPaletteCommands)
        {
            if (string.IsNullOrEmpty(q) ||
                item.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPaletteCommands.Add(item);
            }
        }
    }

    public void Log(string category, string message)
    {
        DiagnosticsService.LogInfo(category, message);
        var app = global::System.Windows.Application.Current;
        if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(() => AppendUiLog(category, message));
            return;
        }
        AppendUiLog(category, message);
    }

    private void AppendUiLog(string category, string message)
    {
        ActivityLogs.Insert(0, new ActivityLogEntry { Category = category, Message = message });
        while (ActivityLogs.Count > 200)
            ActivityLogs.RemoveAt(ActivityLogs.Count - 1);
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        _storageCts?.Cancel();
        _storageCts?.Dispose();
        _governor.Dispose();
        if (_boostService.IsBoostActive)
            _boostService.DisableBoost();
        _telemetryService.Dispose();
    }

    private static List<ProcessMetric> BuildProcessTree(List<ProcessMetric> flat)
    {
        var byPid = flat.ToDictionary(p => p.Pid);
        var children = new Dictionary<int, List<ProcessMetric>>();
        var roots = new List<ProcessMetric>();

        foreach (var p in flat)
        {
            if (p.ParentPid > 0 && p.ParentPid != p.Pid &&
                byPid.TryGetValue(p.ParentPid, out var parent) &&
                parent.CreateTime <= p.CreateTime)
            {
                if (!children.TryGetValue(parent.Pid, out var list))
                    children[parent.Pid] = list = new List<ProcessMetric>();
                list.Add(p);
            }
            else
            {
                roots.Add(p);
            }
        }

        var ordered = new List<ProcessMetric>(flat.Count);
        var visited = new HashSet<int>();
        foreach (var r in roots.OrderByDescending(x => x.RamMb))
            TraverseTree(r, 0, children, visited, ordered);
        return ordered;
    }

    private static void TraverseTree(
        ProcessMetric node,
        int depth,
        Dictionary<int, List<ProcessMetric>> children,
        HashSet<int> visited,
        List<ProcessMetric> output)
    {
        if (!visited.Add(node.Pid)) return;
        node.TreeDepth = depth;
        output.Add(node);
        if (children.TryGetValue(node.Pid, out var kids))
        {
            foreach (var k in kids.OrderByDescending(x => x.RamMb))
                TraverseTree(k, depth + 1, children, visited, output);
        }
    }

    private void ToggleInspectorEfficiencyMode(bool enable)
    {
        if (InspectedProcess == null) return;
        if (_optimizerService.SetProcessEfficiencyMode(InspectedProcess.Pid, InspectedProcess.Name, enable, out string reason))
            Log("PROCESS", reason);
        else
            Log("WARN", reason);
    }

    public void RunCleanMemoryRegions() => _ = RunCleanMemoryRegionsAsync();

    public async Task RunCleanMemoryRegionsAsync()
    {
        await Task.Run(() =>
        {
            var res = _optimizerService.CleanMemoryRegions(Config.CleanMask);
            double freedMb = Math.Round(res.FreedBytes / (1024.0 * 1024.0), 1);
            Log("MEMORY", $"6-Region Clean ({res.StepsSucceeded} steps): Freed {freedMb:F1} MB, Combined {res.PagesCombined} pages.");
        });
    }
}
