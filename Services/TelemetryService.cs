using System.Collections.Concurrent;
using System.Diagnostics;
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
        public ulong LastOtherIoBytes;
        public DateTime LastTimestamp;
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

    public (SystemMetrics System, List<ProcessMetric> Processes) PollSnapshot(bool includePdhGpu = true)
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

                PopulateRamBreakdown(sys, totalGb, availGb);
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
                CollectPdhGpuAndVram(
                    out totalGpuPct,
                    out totalDedicatedVramGb,
                    out perPidGpu,
                    out perPidDedicatedVramMb,
                    out perPidSharedVramMb);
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

            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    int pid = proc.Id;
                    activePids.Add(pid);
                    string name = proc.ProcessName;

                    double ramMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
                    double cpuPct = 0;
                    double diskMbSec = 0;
                    double netOtherKbSec = 0;
                    string? imagePath = null;

                    TimeSpan currentCpu = TimeSpan.Zero;
                    try { currentCpu = proc.TotalProcessorTime; } catch { }

                    ulong currentDiskIo = 0;
                    ulong currentOtherIo = 0;

                    IntPtr hProc = Win32Api.OpenProcess(Win32Api.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (hProc != IntPtr.Zero)
                    {
                        try
                        {
                            imagePath = MemoryOptimizerService.TryGetProcessImagePath(hProc);

                            var memCounters = new Win32Api.PROCESS_MEMORY_COUNTERS_EX2
                            {
                                cb = (uint)Marshal.SizeOf<Win32Api.PROCESS_MEMORY_COUNTERS_EX2>()
                            };
                            if (Win32Api.GetProcessMemoryInfo(hProc, out memCounters, memCounters.cb) &&
                                memCounters.PrivateWorkingSetSize != UIntPtr.Zero)
                            {
                                ramMb = Math.Round(memCounters.PrivateWorkingSetSize.ToUInt64() / (1024.0 * 1024.0), 1);
                            }

                            if (Win32Api.GetProcessIoCounters(hProc, out var io))
                            {
                                currentDiskIo = io.ReadTransferCount + io.WriteTransferCount;
                                currentOtherIo = io.OtherTransferCount;
                            }
                        }
                        finally
                        {
                            Win32Api.CloseHandle(hProc);
                        }
                    }

                    if (_samples.TryGetValue(pid, out var prev))
                    {
                        double dt = Math.Max(0.1, (now - prev.LastTimestamp).TotalSeconds);
                        double cpuDeltaMs = (currentCpu - prev.LastCpuTime).TotalMilliseconds;
                        cpuPct = Math.Clamp((cpuDeltaMs / (dt * 1000.0 * _processorCount)) * 100.0, 0, 100);

                        ulong diskDelta = currentDiskIo >= prev.LastDiskBytes ? currentDiskIo - prev.LastDiskBytes : 0;
                        diskMbSec = (diskDelta / (1024.0 * 1024.0)) / dt;

                        ulong otherDelta = currentOtherIo >= prev.LastOtherIoBytes ? currentOtherIo - prev.LastOtherIoBytes : 0;
                        netOtherKbSec = (otherDelta / 1024.0) / dt;
                    }

                    _samples[pid] = new ProcessSample
                    {
                        LastCpuTime = currentCpu,
                        LastDiskBytes = currentDiskIo,
                        LastOtherIoBytes = currentOtherIo,
                        LastTimestamp = now
                    };

                    totalDiskMbSec += diskMbSec;

                    procMetrics.Add(new ProcessMetric
                    {
                        Pid = pid,
                        Name = name,
                        RamMb = ramMb,
                        CpuPercent = Math.Round(cpuPct, 1),
                        GpuPercent = perPidGpu.TryGetValue(pid, out double gPct) ? Math.Round(Math.Clamp(gPct, 0, 100), 1) : 0,
                        DedicatedVramMb = perPidDedicatedVramMb.TryGetValue(pid, out double dVram) ? Math.Round(dVram, 1) : 0,
                        SharedVramMb = perPidSharedVramMb.TryGetValue(pid, out double sVram) ? Math.Round(sVram, 1) : 0,
                        TcpUdpCount = perPidTcpUdp.TryGetValue(pid, out int sockCount) ? sockCount : 0,
                        DiskIoMbPerSec = Math.Round(diskMbSec, 2),
                        NetworkKbPerSec = Math.Round(netOtherKbSec, 1),
                        IsProtected = MemoryOptimizerService.IsProtectedProcess(name, pid, imagePath),
                        IsExcluded = _configService.IsExcluded(name)
                    });
                }
                catch { }
                finally
                {
                    proc.Dispose();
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
                if (val <= 0) continue;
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
                if (val <= 0 || !TryParsePid(name, out int pid)) continue;
                double mb = val / mbDiv;
                perPidDedicatedVramMb[pid] = perPidDedicatedVramMb.TryGetValue(pid, out double cur) ? cur + mb : mb;
            }
        }

        if (_pdhProcSharedVram != IntPtr.Zero)
        {
            foreach (var (name, val) in ReadPdhArray(_pdhProcSharedVram))
            {
                if (val <= 0 || !TryParsePid(name, out int pid)) continue;
                double mb = val / mbDiv;
                perPidSharedVramMb[pid] = perPidSharedVramMb.TryGetValue(pid, out double cur) ? cur + mb : mb;
            }
        }

        if (_pdhAdapterDedicatedVram != IntPtr.Zero)
        {
            double bytes = 0;
            foreach (var (_, val) in ReadPdhArray(_pdhAdapterDedicatedVram))
            {
                if (val > 0) bytes += val;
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

    private static void PopulateRamBreakdown(SystemMetrics sys, double totalGb, double availGb)
    {
        double standbyGb = 0;
        double modifiedGb = 0;
        double freeOnlyGb = availGb;

        try
        {
            var perf = new Win32Api.PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<Win32Api.PERFORMANCE_INFORMATION>() };
            double pageBytes = Win32Api.GetPerformanceInfo(out perf, perf.cb) ? (double)perf.PageSize : 4096.0;

            int listSize = Marshal.SizeOf<Win32Api.SYSTEM_MEMORY_LIST_INFORMATION>();
            IntPtr listPtr = Marshal.AllocHGlobal(listSize);
            try
            {
                if (Win32Api.NtQuerySystemInformation(Win32Api.SystemMemoryListInformation, listPtr, listSize, out _) == 0)
                {
                    var memList = Marshal.PtrToStructure<Win32Api.SYSTEM_MEMORY_LIST_INFORMATION>(listPtr);
                    ulong standbyPages = 0;
                    if (memList.PageCountByPriority != null)
                    {
                        foreach (var p in memList.PageCountByPriority)
                            standbyPages += (ulong)p;
                    }
                    ulong modifiedPages = (ulong)memList.ModifiedPageCount + (ulong)memList.ModifiedNoWritePageCount;
                    ulong freePages = (ulong)memList.FreePageCount + (ulong)memList.ZeroPageCount;

                    const double gbDiv = 1024.0 * 1024.0 * 1024.0;
                    standbyGb = (standbyPages * pageBytes) / gbDiv;
                    modifiedGb = (modifiedPages * pageBytes) / gbDiv;
                    freeOnlyGb = (freePages * pageBytes) / gbDiv;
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
    }

    public void Dispose()
    {
        lock (_pollLock)
        {
            _disposed = true;
            if (_pdhQuery != IntPtr.Zero)
            {
                Win32Api.PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
        }
    }
}
