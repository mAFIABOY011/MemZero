using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using MemZero.Models;
using MemZero.Native;

namespace MemZero.Services;

public class TelemetryService : IDisposable
{
    private sealed class ProcessSample
    {
        public TimeSpan LastCpuTime;
        public ulong LastDiskBytes;
        public DateTime LastTimestamp;
        public DateTime LastRamSampleTime;
        public readonly Queue<(DateTime Time, double RamMb)> RamHistory = new();
    }

    private readonly ConfigService _configService;
    private readonly ConcurrentDictionary<int, ProcessSample> _samples = new();
    private readonly object _pollLock = new();
    private IntPtr _pdhQuery;
    private IntPtr _pdhGpuEngine;
    private IntPtr _pdhProcDedicatedVram;
    private IntPtr _pdhProcSharedVram;
    private IntPtr _pdhAdapterDedicatedVram;
    private IntPtr _processBuffer = Marshal.AllocHGlobal(512 * 1024);
    private int _processBufferSize = 512 * 1024;
    private List<GpuAdapterSnapshot>? _cachedDxgiAdapters;
    private HashSet<string>? _hardwareLuidTags;
    private DateTime _lastPdhRefreshUtc = DateTime.UtcNow;
    private NvmlTelemetryService? _nvml;
    public Win32Api.SYSTEM_MEMORY_LIST_INFORMATION LatestMemoryListInfo { get; private set; }
    public long PageSizeBytes { get; private set; } = 4096;
    private long _lastIdleTime;
    private long _lastKernelTime;
    private long _lastUserTime;
    private long _lastTotalNetBytes;
    private DateTime _lastNetSampleTime = DateTime.UtcNow;
    private readonly int _processorCount = Environment.ProcessorCount;
    private bool _disposed;

    public TelemetryService(ConfigService configService)
    {
        _configService = configService;
        Win32Api.GetSystemTimes(out _lastIdleTime, out _lastKernelTime, out _lastUserTime);
        _lastTotalNetBytes = ReadTotalNetworkBytes();
        InitPdhQuery();
    }

    private void InitPdhQuery()
    {
        try
        {
            if (Win32Api.PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) == 0 && _pdhQuery != IntPtr.Zero)
            {
                Win32Api.PdhAddEnglishCounterW(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _pdhGpuEngine);
                Win32Api.PdhAddEnglishCounterW(_pdhQuery, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out _pdhProcDedicatedVram);
                Win32Api.PdhAddEnglishCounterW(_pdhQuery, @"\GPU Process Memory(*)\Shared Usage", IntPtr.Zero, out _pdhProcSharedVram);
                Win32Api.PdhAddEnglishCounterW(_pdhQuery, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out _pdhAdapterDedicatedVram);
                Win32Api.PdhCollectQueryData(_pdhQuery);
            }
        }
        catch { }
    }

    public SystemMetrics PollLightMemoryOnly()
    {
        var sys = new SystemMetrics();
        var memStatus = new Win32Api.MEMORYSTATUSEX();
        if (Win32Api.GlobalMemoryStatusEx(memStatus))
        {
            double totalGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double availGb = memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            sys.TotalRamGb = Math.Round(totalGb, 2);
            sys.FreeRamGb = Math.Round(availGb, 2);
            sys.UsedRamGb = Math.Round(totalGb - availGb, 2);
            sys.RamPercent = memStatus.dwMemoryLoad;
        }
        return sys;
    }

    public (SystemMetrics System, List<ProcessMetric> Processes) PollSnapshot(bool includePdhGpu = true, bool forcePdhRefresh = false)
    {
        lock (_pollLock)
        {
            if (_disposed) return (new SystemMetrics(), new List<ProcessMetric>());

            var sys = new SystemMetrics();
            var memStatus = new Win32Api.MEMORYSTATUSEX();
            if (Win32Api.GlobalMemoryStatusEx(memStatus))
            {
                double totalGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                double availGb = memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                sys.TotalRamGb = Math.Round(totalGb, 2);
                sys.UsedRamGb = Math.Round(totalGb - availGb, 2);
                sys.RamPercent = memStatus.dwMemoryLoad;

                PopulateRamBreakdown(sys, totalGb, availGb, out var memList, out long pageSize);
                LatestMemoryListInfo = memList;
                PageSizeBytes = pageSize;
            }

            if (Win32Api.GetSystemTimes(out long idle, out long kernel, out long user))
            {
                long idleDelta = idle - _lastIdleTime;
                long kernelDelta = kernel - _lastKernelTime;
                long userDelta = user - _lastUserTime;
                long totalDelta = kernelDelta + userDelta;
                if (totalDelta > 0)
                    sys.CpuPercent = Math.Round(Math.Clamp((totalDelta - idleDelta) * 100.0 / totalDelta, 0, 100), 1);
                _lastIdleTime = idle;
                _lastKernelTime = kernel;
                _lastUserTime = user;
            }

            double totalGpuPct = 0;
            double totalDedicatedVramGb = 0;
            var perPidGpu = new Dictionary<int, double>();
            var perPidDedicatedVramMb = new Dictionary<int, double>();
            var perPidSharedVramMb = new Dictionary<int, double>();

            if (includePdhGpu)
            {
                _cachedDxgiAdapters = DxgiAdapterTelemetry.EnumerateHardwareGpus();
                if (_cachedDxgiAdapters.Count > 0)
                {
                    var primary = _cachedDxgiAdapters[0];
                    sys.GpuAdapterName = primary.Name;
                    sys.GpuHardwareDedicatedGb = Math.Round(primary.DedicatedTotalBytes / (1024.0 * 1024.0 * 1024.0), 2);
                    sys.GpuWddmBudgetGb = Math.Round(primary.LocalBudgetBytes / (1024.0 * 1024.0 * 1024.0), 2);
                    _hardwareLuidTags = _cachedDxgiAdapters
                        .Select(a => a.PdhLuidKey)
                        .Where(k => !string.IsNullOrEmpty(k))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                }

                if (forcePdhRefresh || (DateTime.UtcNow - _lastPdhRefreshUtc).TotalSeconds >= 10)
                {
                    RefreshPdhQuery();
                }

                CollectPdhGpuAndVram(
                    out totalGpuPct,
                    out totalDedicatedVramGb,
                    out perPidGpu,
                    out perPidDedicatedVramMb,
                    out perPidSharedVramMb);

                _nvml ??= new NvmlTelemetryService();
                if (_nvml.IsAvailable)
                {
                    var (ok, tempC, powerW, fanPct) = _nvml.SampleSensors();
                    if (ok)
                    {
                        sys.NvmlAvailable = true;
                        sys.GpuTempC = tempC;
                        sys.GpuPowerW = powerW;
                        sys.GpuFanPercent = fanPct;
                    }
                }
            }

            sys.GpuPercent = totalGpuPct;
            sys.UsedVramGb = totalDedicatedVramGb;
            var perPidTcpUdp = ReadPerPidTcpUdpCounts();

            var now = DateTime.UtcNow;
            long currentNetBytes = ReadTotalNetworkBytes();
            double netElapsed = Math.Max(0.1, (now - _lastNetSampleTime).TotalSeconds);
            long netDelta = Math.Max(0, currentNetBytes - _lastTotalNetBytes);
            sys.NetworkKbPerSec = Math.Round((netDelta / 1024.0) / netElapsed, 1);
            _lastTotalNetBytes = currentNetBytes;
            _lastNetSampleTime = now;

            var procMetrics = new List<ProcessMetric>();
            double totalDiskMbSec = 0;
            var activePids = new HashSet<int>();

            int spiStatus;
            while ((spiStatus = Win32Api.NtQuerySystemInformation(Win32Api.SystemProcessInformation, _processBuffer, _processBufferSize, out int needed)) == Win32Api.STATUS_INFO_LENGTH_MISMATCH)
            {
                int nextSize = Math.Max(_processBufferSize * 2, needed + 65536);
                Marshal.FreeHGlobal(_processBuffer);
                _processBuffer = Marshal.AllocHGlobal(nextSize);
                _processBufferSize = nextSize;
            }

            if (spiStatus == 0)
            {
                int offset = 0;
                while (true)
                {
                    IntPtr entryPtr = IntPtr.Add(_processBuffer, offset);
                    var spi = Marshal.PtrToStructure<Win32Api.SYSTEM_PROCESS_INFORMATION_X64>(entryPtr);

                    int pid = spi.UniqueProcessId.ToInt32();
                    activePids.Add(pid);

                    string name = pid == 0
                        ? "System Idle Process"
                        : (spi.ImageNameLength > 0 && spi.ImageNameBuffer != IntPtr.Zero
                            ? Marshal.PtrToStringUni(spi.ImageNameBuffer, spi.ImageNameLength / 2) ?? $"PID_{pid}"
                            : (pid == 4 ? "System" : $"PID_{pid}"));

                    double ramMb = Math.Round(spi.WorkingSetPrivateSize / (1024.0 * 1024.0), 1);
                    if (ramMb <= 0)
                        ramMb = Math.Round(spi.WorkingSetSize.ToUInt64() / (1024.0 * 1024.0), 1);

                    TimeSpan currentCpu = TimeSpan.FromTicks(spi.UserTime + spi.KernelTime);
                    ulong currentDiskIo = (ulong)Math.Max(0, spi.ReadTransferCount) + (ulong)Math.Max(0, spi.WriteTransferCount);

                    double cpuPct = 0;
                    double diskMbSec = 0;
                    var sample = _samples.GetOrAdd(pid, _ => new ProcessSample());
                    if (sample.LastTimestamp != default)
                    {
                        double dt = Math.Max(0.1, (now - sample.LastTimestamp).TotalSeconds);
                        double cpuDeltaMs = (currentCpu - sample.LastCpuTime).TotalMilliseconds;
                        cpuPct = Math.Clamp((cpuDeltaMs / (dt * 1000.0 * _processorCount)) * 100.0, 0, 100);

                        ulong diskDelta = currentDiskIo >= sample.LastDiskBytes ? currentDiskIo - sample.LastDiskBytes : 0;
                        diskMbSec = (diskDelta / (1024.0 * 1024.0)) / dt;
                    }

                    sample.LastCpuTime = currentCpu;
                    sample.LastDiskBytes = currentDiskIo;
                    sample.LastTimestamp = now;

                    if (sample.RamHistory.Count == 0 || (now - sample.LastRamSampleTime).TotalSeconds >= 30)
                    {
                        sample.LastRamSampleTime = now;
                        sample.RamHistory.Enqueue((now, ramMb));
                        while (sample.RamHistory.Count > 20) sample.RamHistory.Dequeue();
                    }

                    bool isProtected = MemoryOptimizerService.IsProtectedProcess(name, pid);
                    bool isLeak = !isProtected && EvaluateLeakSlope(sample.RamHistory.ToList());

                    totalDiskMbSec += diskMbSec;

                    procMetrics.Add(new ProcessMetric
                    {
                        Pid = pid,
                        ParentPid = spi.InheritedFromUniqueProcessId.ToInt32(),
                        CreateTime = spi.CreateTime,
                        HandleCount = spi.HandleCount,
                        Name = name,
                        RamMb = ramMb,
                        CpuPercent = Math.Round(cpuPct, 1),
                        GpuPercent = perPidGpu.TryGetValue(pid, out double gPct) ? Math.Round(Math.Clamp(gPct, 0, 100), 1) : 0,
                        DedicatedVramMb = perPidDedicatedVramMb.TryGetValue(pid, out double dVram) ? Math.Round(dVram, 1) : 0,
                        SharedVramMb = perPidSharedVramMb.TryGetValue(pid, out double sVram) ? Math.Round(sVram, 1) : 0,
                        TcpUdpCount = perPidTcpUdp.TryGetValue(pid, out int sockCount) ? sockCount : 0,
                        DiskIoMbPerSec = Math.Round(diskMbSec, 2),
                        IsProtected = isProtected,
                        IsExcluded = _configService.IsExcluded(name),
                        IsLeakWarning = isLeak
                    });

                    if (spi.NextEntryOffset == 0) break;
                    offset += (int)spi.NextEntryOffset;
                }
            }

            foreach (int trackedPid in _samples.Keys)
            {
                if (!activePids.Contains(trackedPid))
                    _samples.TryRemove(trackedPid, out _);
            }

            sys.DiskIoMbPerSec = Math.Round(totalDiskMbSec, 2);
            return (sys, procMetrics.OrderByDescending(p => p.RamMb).ToList());
        }
    }

    private void RefreshPdhQuery()
    {
        if (_pdhQuery != IntPtr.Zero)
        {
            try { Win32Api.PdhCloseQuery(_pdhQuery); } catch { }
            _pdhQuery = IntPtr.Zero;
            _pdhGpuEngine = IntPtr.Zero;
            _pdhProcDedicatedVram = IntPtr.Zero;
            _pdhProcSharedVram = IntPtr.Zero;
            _pdhAdapterDedicatedVram = IntPtr.Zero;
        }
        InitPdhQuery();
        _lastPdhRefreshUtc = DateTime.UtcNow;
    }

    private bool MatchesHardwareLuid(string instanceName)
    {
        if (_hardwareLuidTags == null || _hardwareLuidTags.Count == 0) return true;
        foreach (var tag in _hardwareLuidTags)
        {
            if (instanceName.Contains(tag, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void CollectPdhGpuAndVram(
        out double totalGpuPct,
        out double totalDedicatedVramGb,
        out Dictionary<int, double> perPidGpu,
        out Dictionary<int, double> perPidDedicatedVramMb,
        out Dictionary<int, double> perPidSharedVramMb)
    {
        totalGpuPct = 0;
        totalDedicatedVramGb = 0;
        perPidGpu = new Dictionary<int, double>();
        perPidDedicatedVramMb = new Dictionary<int, double>();
        perPidSharedVramMb = new Dictionary<int, double>();

        if (_pdhQuery == IntPtr.Zero) return;
        if (Win32Api.PdhCollectQueryData(_pdhQuery) != 0) return;

        double gpuSum = 0;
        if (_pdhGpuEngine != IntPtr.Zero)
        {
            foreach (var (name, val) in ReadPdhArray(_pdhGpuEngine))
            {
                if (val <= 0 || !MatchesHardwareLuid(name)) continue;
                gpuSum += val;
                if (TryParsePid(name, out int pid))
                    perPidGpu[pid] = perPidGpu.TryGetValue(pid, out double cur) ? cur + val : val;
            }
        }
        totalGpuPct = Math.Round(Math.Clamp(gpuSum, 0, 100), 1);

        const double mbDiv = 1024.0 * 1024.0;
        if (_pdhProcDedicatedVram != IntPtr.Zero)
        {
            foreach (var (name, val) in ReadPdhArray(_pdhProcDedicatedVram))
            {
                if (val <= 0 || !MatchesHardwareLuid(name) || !TryParsePid(name, out int pid)) continue;
                double mb = val / mbDiv;
                perPidDedicatedVramMb[pid] = perPidDedicatedVramMb.TryGetValue(pid, out double cur) ? cur + mb : mb;
            }
        }

        if (_pdhProcSharedVram != IntPtr.Zero)
        {
            foreach (var (name, val) in ReadPdhArray(_pdhProcSharedVram))
            {
                if (val <= 0 || !MatchesHardwareLuid(name) || !TryParsePid(name, out int pid)) continue;
                double mb = val / mbDiv;
                perPidSharedVramMb[pid] = perPidSharedVramMb.TryGetValue(pid, out double cur) ? cur + mb : mb;
            }
        }

        if (_pdhAdapterDedicatedVram != IntPtr.Zero)
        {
            double bytes = 0;
            foreach (var (name, val) in ReadPdhArray(_pdhAdapterDedicatedVram))
            {
                if (val > 0 && MatchesHardwareLuid(name)) bytes += val;
            }
            totalDedicatedVramGb = Math.Round(bytes / (1024.0 * 1024.0 * 1024.0), 2);
        }
    }

    private static List<(string Name, double Value)> ReadPdhArray(IntPtr hCounter)
    {
        var items = new List<(string, double)>();
        uint bufSize = 0;
        uint status = Win32Api.PdhGetFormattedCounterArrayW(hCounter, Win32Api.PDH_FMT_DOUBLE, ref bufSize, out uint count, IntPtr.Zero);
        if (status != Win32Api.PDH_MORE_DATA || bufSize == 0) return items;

        IntPtr buffer = Marshal.AllocHGlobal((int)bufSize);
        try
        {
            status = Win32Api.PdhGetFormattedCounterArrayW(hCounter, Win32Api.PDH_FMT_DOUBLE, ref bufSize, out count, buffer);
            if (status != 0) return items;

            int stride = Marshal.SizeOf<Win32Api.PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>();
            for (int i = 0; i < count; i++)
            {
                var item = Marshal.PtrToStructure<Win32Api.PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>(IntPtr.Add(buffer, i * stride));
                string? name = Marshal.PtrToStringUni(item.szName);
                if (!string.IsNullOrEmpty(name) && item.FmtValue.CStatus == 0)
                    items.Add((name, item.FmtValue.doubleValue));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return items;
    }

    private static bool TryParsePid(string instanceName, out int pid)
    {
        pid = 0;
        int idx = instanceName.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        int start = idx + 4;
        int end = instanceName.IndexOf('_', start);
        if (end < 0) end = instanceName.Length;
        return int.TryParse(instanceName.AsSpan(start, end - start), out pid);
    }

    private static Dictionary<int, int> ReadPerPidTcpUdpCounts()
    {
        var counts = new Dictionary<int, int>();
        try
        {
            int size = 0;
            Win32Api.GetExtendedTcpTable(IntPtr.Zero, ref size, false, Win32Api.AF_INET, Win32Api.TCP_TABLE_OWNER_PID_ALL, 0);
            if (size > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (Win32Api.GetExtendedTcpTable(buf, ref size, false, Win32Api.AF_INET, Win32Api.TCP_TABLE_OWNER_PID_ALL, 0) == 0)
                    {
                        int num = Marshal.ReadInt32(buf);
                        int rowSize = Marshal.SizeOf<Win32Api.MIB_TCPROW_OWNER_PID>();
                        IntPtr ptr = IntPtr.Add(buf, 4);
                        for (int i = 0; i < num; i++)
                        {
                            var row = Marshal.PtrToStructure<Win32Api.MIB_TCPROW_OWNER_PID>(IntPtr.Add(ptr, i * rowSize));
                            int pid = (int)row.dwOwningPid;
                            counts[pid] = counts.TryGetValue(pid, out int c) ? c + 1 : 1;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }

            size = 0;
            Win32Api.GetExtendedUdpTable(IntPtr.Zero, ref size, false, Win32Api.AF_INET, Win32Api.UDP_TABLE_OWNER_PID, 0);
            if (size > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (Win32Api.GetExtendedUdpTable(buf, ref size, false, Win32Api.AF_INET, Win32Api.UDP_TABLE_OWNER_PID, 0) == 0)
                    {
                        int num = Marshal.ReadInt32(buf);
                        int rowSize = Marshal.SizeOf<Win32Api.MIB_UDPROW_OWNER_PID>();
                        IntPtr ptr = IntPtr.Add(buf, 4);
                        for (int i = 0; i < num; i++)
                        {
                            var row = Marshal.PtrToStructure<Win32Api.MIB_UDPROW_OWNER_PID>(IntPtr.Add(ptr, i * rowSize));
                            int pid = (int)row.dwOwningPid;
                            counts[pid] = counts.TryGetValue(pid, out int c) ? c + 1 : 1;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        catch { }
        return counts;
    }

    private static long ReadTotalNetworkBytes()
    {
        long total = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                var stats = ni.GetIPv4Statistics();
                total += stats.BytesReceived + stats.BytesSent;
            }
        }
        catch { }
        return total;
    }

    private static void PopulateRamBreakdown(
        SystemMetrics sys,
        double totalGb,
        double availGb,
        out Win32Api.SYSTEM_MEMORY_LIST_INFORMATION outMemList,
        out long pageSizeBytes)
    {
        outMemList = default;
        pageSizeBytes = 4096;
        double standbyGb = 0;
        double modifiedGb = 0;
        double freeOnlyGb = availGb;
        double commitRatio = 0;

        try
        {
            var perf = new Win32Api.PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<Win32Api.PERFORMANCE_INFORMATION>() };
            if (Win32Api.GetPerformanceInfo(out perf, perf.cb))
            {
                pageSizeBytes = Math.Max(4096, (long)perf.PageSize);
                if (perf.CommitLimit != UIntPtr.Zero)
                    commitRatio = (double)perf.CommitTotal / (double)perf.CommitLimit;
            }

            int listSize = Marshal.SizeOf<Win32Api.SYSTEM_MEMORY_LIST_INFORMATION>();
            IntPtr listPtr = Marshal.AllocHGlobal(listSize);
            try
            {
                if (Win32Api.NtQuerySystemInformation(Win32Api.SystemMemoryListInformation, listPtr, listSize, out _) == 0)
                {
                    var memList = Marshal.PtrToStructure<Win32Api.SYSTEM_MEMORY_LIST_INFORMATION>(listPtr);
                    outMemList = memList;
                    ulong standbyPages = 0;
                    if (memList.PageCountByPriority != null)
                    {
                        foreach (var p in memList.PageCountByPriority)
                            standbyPages += (ulong)p;
                    }
                    ulong modifiedPages = (ulong)memList.ModifiedPageCount + (ulong)memList.ModifiedNoWritePageCount;
                    ulong freePages = (ulong)memList.FreePageCount + (ulong)memList.ZeroPageCount;

                    const double gbDiv = 1024.0 * 1024.0 * 1024.0;
                    standbyGb = (standbyPages * (double)pageSizeBytes) / gbDiv;
                    modifiedGb = (modifiedPages * (double)pageSizeBytes) / gbDiv;
                    freeOnlyGb = (freePages * (double)pageSizeBytes) / gbDiv;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(listPtr);
            }
        }
        catch { }

        double activeGb = Math.Max(0, totalGb - standbyGb - modifiedGb - freeOnlyGb);
        sys.ActiveRamGb = Math.Round(activeGb, 2);
        sys.StandbyRamGb = Math.Round(standbyGb, 2);
        sys.ModifiedRamGb = Math.Round(modifiedGb, 2);
        sys.FreeRamGb = Math.Round(freeOnlyGb, 2);

        double availRatio = totalGb > 0 ? availGb / totalGb : 1.0;
        if (availRatio < 0.12 || commitRatio > 0.90 || modifiedGb > 2.0)
        {
            sys.MemoryPressure = "Critical";
            sys.MemoryPressureColor = "#FF453A";
        }
        else if (availRatio < 0.28 || commitRatio > 0.72 || modifiedGb > 1.0)
        {
            sys.MemoryPressure = "Moderate";
            sys.MemoryPressureColor = "#FF9F0A";
        }
        else
        {
            sys.MemoryPressure = "Healthy";
            sys.MemoryPressureColor = "#30D158";
        }
    }

    public static bool EvaluateLeakSlope(IReadOnlyList<(DateTime Time, double RamMb)> samples)
    {
        if (samples.Count < 4) return false;
        double delta = samples[^1].RamMb - samples[0].RamMb;
        if (delta <= 50.0) return false;

        int risingOrFlat = 0;
        for (int i = 1; i < samples.Count; i++)
        {
            double step = samples[i].RamMb - samples[i - 1].RamMb;
            if (step < -10.0) return false;
            if (step >= -2.0) risingOrFlat++;
        }
        return risingOrFlat >= (samples.Count - 1) * 0.75;
    }

    public static ProcessInspectorInfo InspectProcess(int pid, string name)
    {
        string fullPath = "Protected / Unavailable";
        string cmdLine = "Protected / Unavailable";
        string sig = "Unknown";
        ulong affinity = 0;
        ulong sysAffinity = 0;

        IntPtr hProc = Win32Api.OpenProcess(Win32Api.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc != IntPtr.Zero)
        {
            try
            {
                fullPath = MemoryOptimizerService.TryGetProcessImagePath(hProc) ?? "Protected / Unavailable";
                if (Win32Api.GetProcessAffinityMask(hProc, out var pMask, out var sMask))
                {
                    affinity = pMask.ToUInt64();
                    sysAffinity = sMask.ToUInt64();
                }

                // Command line via NtQueryInformationProcess (ProcessCommandLineInformation = 60)
                IntPtr cmdBuf = Marshal.AllocHGlobal(4096);
                try
                {
                    if (Win32Api.NtQueryInformationProcess(hProc, Win32Api.ProcessCommandLineInformation, cmdBuf, 4096, out _) == 0)
                    {
                        ushort len = (ushort)Marshal.ReadInt16(cmdBuf);
                        IntPtr strPtr = Marshal.ReadIntPtr(cmdBuf, IntPtr.Size);
                        if (len > 0 && strPtr != IntPtr.Zero)
                            cmdLine = Marshal.PtrToStringUni(strPtr, len / 2) ?? "Unavailable";
                    }
                }
                finally { Marshal.FreeHGlobal(cmdBuf); }
            }
            finally { Win32Api.CloseHandle(hProc); }
        }

        if (!string.Equals(fullPath, "Protected / Unavailable", StringComparison.Ordinal))
            sig = VerifyExecutableTrust(fullPath).ToString();

        var endpoints = ReadProcessEndpoints(pid);
        bool isProtected = MemoryOptimizerService.IsProtectedProcess(name, pid, fullPath == "Protected / Unavailable" ? null : fullPath);

        return new ProcessInspectorInfo
        {
            Pid = pid,
            Name = name,
            FullPath = fullPath,
            CommandLine = cmdLine,
            DigitalSignature = sig,
            Endpoints = endpoints,
            AffinityMask = affinity,
            SystemAffinityMask = sysAffinity,
            IsProtected = isProtected
        };
    }

    public static SignatureStatus VerifyExecutableTrust(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            return SignatureStatus.Missing;

        uint embeddedHr = WinVerifyTrustEmbedded(fullPath);
        if (embeddedHr == 0) return SignatureStatus.ValidEmbedded;
        if (embeddedHr != 0x800B0100u) return SignatureStatus.InvalidOrUntrusted;

        IntPtr hCatAdmin = IntPtr.Zero;
        IntPtr hCatInfo = IntPtr.Zero;
        try
        {
            if (!Win32Api.CryptCATAdminAcquireContext2(out hCatAdmin, IntPtr.Zero, "SHA256", IntPtr.Zero, 0))
                return SignatureStatus.Unsigned;

            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            uint hashLen = 0;
            _ = Win32Api.CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, fs.SafeFileHandle.DangerousGetHandle(), ref hashLen, null, 0);
            if (hashLen == 0) return SignatureStatus.Unsigned;

            byte[] hash = new byte[hashLen];
            if (!Win32Api.CryptCATAdminCalcHashFromFileHandle2(hCatAdmin, fs.SafeFileHandle.DangerousGetHandle(), ref hashLen, hash, 0))
                return SignatureStatus.Unsigned;

            hCatInfo = Win32Api.CryptCATAdminEnumCatalogFromHash(hCatAdmin, hash, hashLen, 0, IntPtr.Zero);
            if (hCatInfo == IntPtr.Zero) return SignatureStatus.Unsigned;

            var catInfo = new Win32Api.CATALOG_INFO { cbStruct = (uint)Marshal.SizeOf<Win32Api.CATALOG_INFO>() };
            if (!Win32Api.CryptCATCatalogInfoFromContext(hCatInfo, ref catInfo, 0))
                return SignatureStatus.Unsigned;

            string memberTag = Convert.ToHexString(hash);
            return Win32Api.WinVerifyTrustCatalog(catInfo.wszCatalogFile, memberTag, fullPath, fs.SafeFileHandle.DangerousGetHandle()) == 0
                ? SignatureStatus.ValidCatalog
                : SignatureStatus.InvalidOrUntrusted;
        }
        catch { return SignatureStatus.Unsigned; }
        finally
        {
            if (hCatInfo != IntPtr.Zero) Win32Api.CryptCATAdminReleaseCatalogContext(hCatAdmin, hCatInfo, 0);
            if (hCatAdmin != IntPtr.Zero) Win32Api.CryptCATAdminReleaseContext(hCatAdmin, 0);
        }
    }

    private static uint WinVerifyTrustEmbedded(string filePath)
    {
        try
        {
            var fileInfo = new Win32Api.WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<Win32Api.WINTRUST_FILE_INFO>(),
                pcwszFilePath = filePath
            };
            IntPtr pFile = Marshal.AllocHGlobal(Marshal.SizeOf(fileInfo));
            try
            {
                Marshal.StructureToPtr(fileInfo, pFile, false);
                var wvt = new Win32Api.WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<Win32Api.WINTRUST_DATA>(),
                    dwUIChoice = 2,
                    fdwRevocationChecks = 0,
                    dwUnionChoice = 1,
                    pFile = pFile,
                    dwStateAction = 1,
                    dwProvFlags = 0x00000010
                };
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                uint res = unchecked((uint)Win32Api.WinVerifyTrust(IntPtr.Zero, action, ref wvt));
                wvt.dwStateAction = 2;
                Win32Api.WinVerifyTrust(IntPtr.Zero, action, ref wvt);
                return res;
            }
            finally { Marshal.FreeHGlobal(pFile); }
        }
        catch { return 0x800B0100u; }
    }

    private static List<string> ReadProcessEndpoints(int targetPid)
    {
        var list = new List<string>();
        try
        {
            int size = 0;
            Win32Api.GetExtendedTcpTable(IntPtr.Zero, ref size, true, Win32Api.AF_INET, Win32Api.TCP_TABLE_OWNER_PID_ALL, 0);
            if (size > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (Win32Api.GetExtendedTcpTable(buf, ref size, true, Win32Api.AF_INET, Win32Api.TCP_TABLE_OWNER_PID_ALL, 0) == 0)
                    {
                        int num = Marshal.ReadInt32(buf);
                        int rowSize = Marshal.SizeOf<Win32Api.MIB_TCPROW_OWNER_PID>();
                        IntPtr ptr = IntPtr.Add(buf, 4);
                        for (int i = 0; i < num && list.Count < 40; i++)
                        {
                            var row = Marshal.PtrToStructure<Win32Api.MIB_TCPROW_OWNER_PID>(IntPtr.Add(ptr, i * rowSize));
                            if ((int)row.dwOwningPid != targetPid) continue;
                            var lip = new System.Net.IPAddress(row.dwLocalAddr);
                            var rip = new System.Net.IPAddress(row.dwRemoteAddr);
                            int lp = System.Net.IPAddress.NetworkToHostOrder((short)row.dwLocalPort) & 0xFFFF;
                            int rp = System.Net.IPAddress.NetworkToHostOrder((short)row.dwRemotePort) & 0xFFFF;
                            list.Add($"TCP {lip}:{lp} -> {rip}:{rp}");
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }

            size = 0;
            Win32Api.GetExtendedUdpTable(IntPtr.Zero, ref size, true, Win32Api.AF_INET, Win32Api.UDP_TABLE_OWNER_PID, 0);
            if (size > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (Win32Api.GetExtendedUdpTable(buf, ref size, true, Win32Api.AF_INET, Win32Api.UDP_TABLE_OWNER_PID, 0) == 0)
                    {
                        int num = Marshal.ReadInt32(buf);
                        int rowSize = Marshal.SizeOf<Win32Api.MIB_UDPROW_OWNER_PID>();
                        IntPtr ptr = IntPtr.Add(buf, 4);
                        for (int i = 0; i < num && list.Count < 60; i++)
                        {
                            var row = Marshal.PtrToStructure<Win32Api.MIB_UDPROW_OWNER_PID>(IntPtr.Add(ptr, i * rowSize));
                            if ((int)row.dwOwningPid != targetPid) continue;
                            var lip = new System.Net.IPAddress(row.dwLocalAddr);
                            int lp = System.Net.IPAddress.NetworkToHostOrder((short)row.dwLocalPort) & 0xFFFF;
                            list.Add($"UDP {lip}:{lp}");
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        catch { }
        return list;
    }

    public void Dispose()
    {
        lock (_pollLock)
        {
            _disposed = true;
            _nvml?.Dispose();
            _nvml = null;
            if (_pdhQuery != IntPtr.Zero)
            {
                Win32Api.PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
            if (_processBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_processBuffer);
                _processBuffer = IntPtr.Zero;
            }
        }
    }
}
