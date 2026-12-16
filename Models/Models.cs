using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MemZero.Models;

public class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public class SystemMetrics : ObservableObject
{
    private double _totalRamGb;
    private double _usedRamGb;
    private double _freeRamGb;
    private double _ramPercent;
    private double _cpuPercent;
    private double _gpuPercent;
    private double _diskIoMbPerSec;
    private double _networkKbPerSec;
    private double _activeRamGb;
    private double _standbyRamGb;
    private double _modifiedRamGb;
    private double _usedVramGb;
    private double _totalVramGb;
    private string _memoryPressure = "Healthy";
    private string _memoryPressureColor = "#30D158";
    private string _gpuAdapterName = "Scanning DXGI...";
    private double _gpuWddmBudgetGb;
    private double _gpuHardwareDedicatedGb;
    private bool _nvmlAvailable;
    private int _gpuTempC;
    private double _gpuPowerW;
    private int _gpuFanPercent;

    public double TotalRamGb { get => _totalRamGb; set => SetProperty(ref _totalRamGb, value); }
    public double UsedRamGb { get => _usedRamGb; set => SetProperty(ref _usedRamGb, value); }
    public double FreeRamGb { get => _freeRamGb; set => SetProperty(ref _freeRamGb, value); }
    public double RamPercent { get => _ramPercent; set => SetProperty(ref _ramPercent, value); }
    public double CpuPercent { get => _cpuPercent; set => SetProperty(ref _cpuPercent, value); }
    public double GpuPercent { get => _gpuPercent; set => SetProperty(ref _gpuPercent, value); }
    public double DiskIoMbPerSec { get => _diskIoMbPerSec; set => SetProperty(ref _diskIoMbPerSec, value); }
    public double NetworkKbPerSec { get => _networkKbPerSec; set => SetProperty(ref _networkKbPerSec, value); }
    public double ActiveRamGb { get => _activeRamGb; set => SetProperty(ref _activeRamGb, value); }
    public double StandbyRamGb { get => _standbyRamGb; set => SetProperty(ref _standbyRamGb, value); }
    public double ModifiedRamGb { get => _modifiedRamGb; set => SetProperty(ref _modifiedRamGb, value); }
    public double UsedVramGb { get => _usedVramGb; set => SetProperty(ref _usedVramGb, value); }
    public double TotalVramGb { get => _totalVramGb; set => SetProperty(ref _totalVramGb, value); }
    public string MemoryPressure { get => _memoryPressure; set => SetProperty(ref _memoryPressure, value); }
    public string MemoryPressureColor { get => _memoryPressureColor; set => SetProperty(ref _memoryPressureColor, value); }
    public string GpuAdapterName { get => _gpuAdapterName; set => SetProperty(ref _gpuAdapterName, value); }
    public double GpuWddmBudgetGb { get => _gpuWddmBudgetGb; set => SetProperty(ref _gpuWddmBudgetGb, value); }
    public double GpuHardwareDedicatedGb { get => _gpuHardwareDedicatedGb; set => SetProperty(ref _gpuHardwareDedicatedGb, value); }
    public bool NvmlAvailable { get => _nvmlAvailable; set => SetProperty(ref _nvmlAvailable, value); }
    public int GpuTempC { get => _gpuTempC; set => SetProperty(ref _gpuTempC, value); }
    public double GpuPowerW { get => _gpuPowerW; set => SetProperty(ref _gpuPowerW, value); }
    public int GpuFanPercent { get => _gpuFanPercent; set => SetProperty(ref _gpuFanPercent, value); }
}

public class ProcessMetric : ObservableObject
{
    private int _pid;
    private string _name = string.Empty;
    private double _ramMb;
    private double _cpuPercent;
    private double _gpuPercent;
    private double _diskIoMbPerSec;
    private double _networkKbPerSec;
    private bool _isProtected;
    private bool _isExcluded;
    private bool _isLeakWarning;
    private int _tcpUdpCount;
    private double _dedicatedVramMb;
    private double _sharedVramMb;
    private int _instanceCount = 1;
    private string? _imagePath;
    private long _createTime;
    private int _parentPid;
    private uint _handleCount;
    private int _treeDepth;
    private bool _isEcoQos;
    public bool IsLeakWarning { get => _isLeakWarning; set { if (SetProperty(ref _isLeakWarning, value)) OnPropertyChanged(nameof(GpuStatusLabel)); } }
    public int TcpUdpCount { get => _tcpUdpCount; set => SetProperty(ref _tcpUdpCount, value); }
    public int InstanceCount { get => _instanceCount; set => SetProperty(ref _instanceCount, value); }
    public string? ImagePath { get => _imagePath; set => SetProperty(ref _imagePath, value); }
    public long CreateTime { get => _createTime; set => SetProperty(ref _createTime, value); }
    public int ParentPid { get => _parentPid; set => SetProperty(ref _parentPid, value); }
    public uint HandleCount { get => _handleCount; set => SetProperty(ref _handleCount, value); }
    public int TreeDepth { get => _treeDepth; set { if (SetProperty(ref _treeDepth, value)) OnPropertyChanged(nameof(TreeDisplayName)); } }
    public bool IsEcoQos { get => _isEcoQos; set => SetProperty(ref _isEcoQos, value); }
    public string TreeDisplayName => TreeDepth > 0 ? $"{new string(' ', TreeDepth * 2)}└─ {Name}" : Name;
    public double DedicatedVramMb { get => _dedicatedVramMb; set { if (SetProperty(ref _dedicatedVramMb, value)) OnPropertyChanged(nameof(TotalVramMb)); } }
    public double SharedVramMb { get => _sharedVramMb; set { if (SetProperty(ref _sharedVramMb, value)) OnPropertyChanged(nameof(TotalVramMb)); } }
    public double TotalVramMb => Math.Round(_dedicatedVramMb + _sharedVramMb, 1);
    public string GpuStatusLabel => IsLeakWarning ? "Leak" : IsProtected ? "Protected" : IsExcluded ? "Excluded" : "Closable";

    public int Pid { get => _pid; set => SetProperty(ref _pid, value); }
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public double RamMb { get => _ramMb; set => SetProperty(ref _ramMb, value); }
    public double CpuPercent { get => _cpuPercent; set => SetProperty(ref _cpuPercent, value); }
    public double GpuPercent { get => _gpuPercent; set => SetProperty(ref _gpuPercent, value); }
    public double DiskIoMbPerSec { get => _diskIoMbPerSec; set => SetProperty(ref _diskIoMbPerSec, value); }
    public double NetworkKbPerSec { get => _networkKbPerSec; set => SetProperty(ref _networkKbPerSec, value); }
    public bool IsProtected
    {
        get => _isProtected;
        set
        {
            if (SetProperty(ref _isProtected, value))
                OnPropertyChanged(nameof(ProtectionBadge));
        }
    }
    public bool IsExcluded
    {
        get => _isExcluded;
        set
        {
            if (SetProperty(ref _isExcluded, value))
                OnPropertyChanged(nameof(ProtectionBadge));
        }
    }

    public string ProtectionBadge => IsProtected ? "Protected" : IsExcluded ? "Excluded" : "Standard";
}

public enum StartupSourceType
{
    RegistryHKCU,
    RegistryHKLM,
    RegistryHKLM32,
    StartupFolderUser,
    StartupFolderCommon,
    ScheduledTask
}

public class StartupItem : ObservableObject
{
    private string _name = string.Empty;
    private string _command = string.Empty;
    private string _executablePath = string.Empty;
    private StartupSourceType _sourceType;
    private string _sourceLabel = string.Empty;
    private bool _isRunning;
    private bool _isStartupEnabled = true;
    private int? _activePid;
    private string _signatureBadge = "Checking...";
    private bool _isMicrosoftSigned;
    private bool _isMissingTarget;
    private bool _hasJournalSnapshot;

    public bool IsStartupEnabled
    {
        get => _isStartupEnabled;
        set
        {
            if (SetProperty(ref _isStartupEnabled, value))
                OnPropertyChanged(nameof(StartupToggleLabel));
        }
    }
    public string StartupToggleLabel => IsStartupEnabled ? "Disable & Kill" : "Re-Enable";

    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string Command { get => _command; set => SetProperty(ref _command, value); }
    public string ExecutablePath { get => _executablePath; set => SetProperty(ref _executablePath, value); }
    public StartupSourceType SourceType { get => _sourceType; set => SetProperty(ref _sourceType, value); }
    public string SourceLabel { get => _sourceLabel; set => SetProperty(ref _sourceLabel, value); }
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (SetProperty(ref _isRunning, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }
    public int? ActivePid { get => _activePid; set => SetProperty(ref _activePid, value); }
    public string StatusText => IsRunning ? $"Running (PID {ActivePid})" : "Stopped";
    public string SignatureBadge { get => _signatureBadge; set => SetProperty(ref _signatureBadge, value); }
    public bool IsMicrosoftSigned { get => _isMicrosoftSigned; set => SetProperty(ref _isMicrosoftSigned, value); }
    public bool IsMissingTarget { get => _isMissingTarget; set => SetProperty(ref _isMissingTarget, value); }
    public bool HasJournalSnapshot { get => _hasJournalSnapshot; set => SetProperty(ref _hasJournalSnapshot, value); }
}

public class DebloatFeature : ObservableObject
{
    private string _id = string.Empty;
    private string _title = string.Empty;
    private string _description = string.Empty;
    private string _category = string.Empty;
    private bool _isDebloated;

    public string Id { get => _id; set => SetProperty(ref _id, value); }
    public string Title { get => _title; set => SetProperty(ref _title, value); }
    public string Description { get => _description; set => SetProperty(ref _description, value); }
    public string Category { get => _category; set => SetProperty(ref _category, value); }
    public bool IsDebloated { get => _isDebloated; set => SetProperty(ref _isDebloated, value); }
}

public class AppConfig
{
    public List<string> ExclusionList { get; set; } = new()
    {
        "devenv.exe",
        "code.exe"
    };
    public bool AutoOptimizeByThreshold { get; set; } = false;
    public int FreeRamThresholdPercent { get; set; } = 20;
    public bool AutoOptimizeByInterval { get; set; } = false;
    public int AutoOptimizeIntervalMinutes { get; set; } = 15;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool UseLiveRamTrayIcon { get; set; } = true;
    public bool IsBasicMode { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool IslcEnabled { get; set; } = false;
    public long IslcMinStandbyMb { get; set; } = 1024;
    public long IslcMaxFreeRamMb { get; set; } = 3500;
    public int IslcCooldownSeconds { get; set; } = 30;
    public bool ResponsivenessGovernorEnabled { get; set; } = false;
    public bool GovernorEcoQosEscalation { get; set; } = false;
    public MemoryCleanMask CleanMask { get; set; } = MemoryCleanMask.DefaultSafe;
}

[Flags]
public enum MemoryCleanMask
{
    None = 0,
    SystemFileCache = 1 << 0,
    WorkingSets = 1 << 1,
    ModifiedPageList = 1 << 2,
    StandbyPriority0 = 1 << 3,
    FullStandbyList = 1 << 4,
    RegistryCache = 1 << 5,
    CombineMemoryPages = 1 << 6,
    DefaultSafe = SystemFileCache | WorkingSets | StandbyPriority0 | RegistryCache | CombineMemoryPages
}

public sealed record MemoryCleanResult(long FreedBytes, ulong PagesCombined, int StepsSucceeded);

public enum SignatureStatus
{
    Missing,
    ValidEmbedded,
    ValidCatalog,
    Unsigned,
    InvalidOrUntrusted
}

public sealed record SparklineSample(DateTime Timestamp, double Value, string TopConsumer);

public sealed class ProcessInspectorInfo
{
    public int Pid { get; init; }
    public string Name { get; init; } = string.Empty;
    public string FullPath { get; init; } = "Protected / Unavailable";
    public string CommandLine { get; init; } = "Protected / Unavailable";
    public string DigitalSignature { get; init; } = "Unknown";
    public List<string> Endpoints { get; init; } = new();
    public ulong AffinityMask { get; init; }
    public ulong SystemAffinityMask { get; init; }
    public int IoPriority { get; init; } = 2;
    public bool IsProtected { get; init; }
}

public sealed record CommandPaletteItem(string Title, string Subtitle, System.Windows.Input.ICommand Command, object? Parameter);

public record RegistryBackupValue(int Kind, int? DwordValue, string? StringValue);

public class DebloatBackupState
{
    public Dictionary<string, uint> ServiceOriginalStartTypes { get; set; } = new();
    public Dictionary<string, RegistryBackupValue?> RegistryOriginalValues { get; set; } = new();
}

public class ActivityLogEntry
{
    public string Timestamp { get; set; } = DateTime.Now.ToString("HH:mm:ss");
    public string Category { get; set; } = "INFO";
    public string Message { get; set; } = string.Empty;
}
