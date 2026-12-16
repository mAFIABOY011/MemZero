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
    private readonly List<PerformanceCounter> _gpuCounters = new();
    private readonly object _pollLock = new();
    private readonly object _gpuLock = new();
    private long _lastIdleTime;
    private long _lastKernelTime;
    private long _lastUserTime;
    private long _lastTotalNetBytes;
    private DateTime _lastNetSampleTime = DateTime.UtcNow;
    private DateTime _lastGpuRefresh = DateTime.MinValue;
    private int _gpuRefreshInFlight;
    private readonly int _processorCount = Environment.ProcessorCount;
    private bool _disposed;

    public TelemetryService(ConfigService configService)
    {
        _configService = configService;
        Win32Api.GetSystemTimes(out _lastIdleTime, out _lastKernelTime, out _lastUserTime);
        _lastTotalNetBytes = ReadTotalNetworkBytes();
        ScheduleGpuCounterRefresh();
    }

    private void ScheduleGpuCounterRefresh()
    {
        if (_disposed || Interlocked.CompareExchange(ref _gpuRefreshInFlight, 1, 0) != 0)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                RefreshGpuCounters();
            }
            finally
            {
                _lastGpuRefresh = DateTime.UtcNow;
                Interlocked.Exchange(ref _gpuRefreshInFlight, 0);
            }
        });
    }

    private void RefreshGpuCounters()
    {
        var nextCounters = new List<PerformanceCounter>();
        try
        {
            if (PerformanceCounterCategory.Exists("GPU Engine"))
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                foreach (string instance in category.GetInstanceNames())
                {
                    if (_disposed) break;
                    if (instance.Contains("engtype_3D", StringComparison.OrdinalIgnoreCase) ||
                        instance.Contains("engtype_Copy", StringComparison.OrdinalIgnoreCase))
                    {
                        var counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", instance, true);
                        counter.NextValue();
                        nextCounters.Add(counter);
                    }
                }
            }
        }
        catch { }

        lock (_gpuLock)
        {
            foreach (var c in _gpuCounters) c.Dispose();
            _gpuCounters.Clear();
            if (!_disposed)
                _gpuCounters.AddRange(nextCounters);
            else
                foreach (var c in nextCounters) c.Dispose();
        }
    }

    public (SystemMetrics System, List<ProcessMetric> Processes) PollSnapshot()
    {
        lock (_pollLock)
        {
            if (_disposed) return (new SystemMetrics(), new List<ProcessMetric>());

            if ((DateTime.UtcNow - _lastGpuRefresh).TotalSeconds >= 3)
                ScheduleGpuCounterRefresh();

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

            sys.GpuPercent = ReadTotalGpuUtilization();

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
                        GpuPercent = 0,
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

    private double ReadTotalGpuUtilization()
    {
        lock (_gpuLock)
        {
            if (_gpuCounters.Count == 0) return 0;
            double sum = 0;
            for (int i = _gpuCounters.Count - 1; i >= 0; i--)
            {
                try
                {
                    sum += _gpuCounters[i].NextValue();
                }
                catch
                {
                    _gpuCounters[i].Dispose();
                    _gpuCounters.RemoveAt(i);
                }
            }
            return Math.Round(Math.Clamp(sum, 0, 100), 1);
        }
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
            lock (_gpuLock)
            {
                foreach (var c in _gpuCounters) c.Dispose();
                _gpuCounters.Clear();
            }
        }
    }
}
