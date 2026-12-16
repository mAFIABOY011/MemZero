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

                    var sample = _samples.GetOrAdd(pid, _ => new ProcessSample());
                    if (sample.LastTimestamp != default)
                    {
                        double dt = Math.Max(0.1, (now - sample.LastTimestamp).TotalSeconds);
                        double cpuDeltaMs = (currentCpu - sample.LastCpuTime).TotalMilliseconds;
                        cpuPct = Math.Clamp((cpuDeltaMs / (dt * 1000.0 * _processorCount)) * 100.0, 0, 100);

                        ulong diskDelta = currentDiskIo >= sample.LastDiskBytes ? currentDiskIo - sample.LastDiskBytes : 0;
                        diskMbSec = (diskDelta / (1024.0 * 1024.0)) / dt;

                        ulong otherDelta = currentOtherIo >= sample.LastOtherIoBytes ? currentOtherIo - sample.LastOtherIoBytes : 0;
                        netOtherKbSec = (otherDelta / 1024.0) / dt;
                    }

                    sample.LastCpuTime = currentCpu;
                    sample.LastDiskBytes = currentDiskIo;
                    sample.LastOtherIoBytes = currentOtherIo;
                    sample.LastTimestamp = now;

                    if (sample.RamHistory.Count == 0 || (now - sample.LastRamSampleTime).TotalSeconds >= 30)
                    {
                        sample.LastRamSampleTime = now;
                        sample.RamHistory.Enqueue((now, ramMb));
                        while (sample.RamHistory.Count > 20) sample.RamHistory.Dequeue();
                    }

                    bool isProtected = MemoryOptimizerService.IsProtectedProcess(name, pid, imagePath);
                    bool isLeak = !isProtected && EvaluateLeakSlope(sample.RamHistory.ToList());

                    totalDiskMbSec += diskMbSec;

                    procMetrics.Add(new ProcessMetric
                    {
                        Pid = pid,
                        Name = name,
                        ImagePath = imagePath,
                        RamMb = ramMb,
                        CpuPercent = Math.Round(cpuPct, 1),
                        GpuPercent = perPidGpu.TryGetValue(pid, out double gPct) ? Math.Round(Math.Clamp(gPct, 0, 100), 1) : 0,
                        DedicatedVramMb = perPidDedicatedVramMb.TryGetValue(pid, out double dVram) ? Math.Round(dVram, 1) : 0,
                        SharedVramMb = perPidSharedVramMb.TryGetValue(pid, out double sVram) ? Math.Round(sVram, 1) : 0,
                        TcpUdpCount = perPidTcpUdp.TryGetValue(pid, out int sockCount) ? sockCount : 0,
                        DiskIoMbPerSec = Math.Round(diskMbSec, 2),
                        NetworkKbPerSec = Math.Round(netOtherKbSec, 1),
                        IsProtected = isProtected,
                        IsExcluded = _configService.IsExcluded(name),
                        IsLeakWarning = isLeak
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
            sig = VerifyAuthenticode(fullPath);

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

    private static string VerifyAuthenticode(string filePath)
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
                    dwUIChoice = 2, // WTD_UI_NONE
                    fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                    dwUnionChoice = 1, // WTD_CHOICE_FILE
                    pFile = pFile,
                    dwStateAction = 1, // WTD_STATEACTION_VERIFY
                    dwProvFlags = 0x00000010 // WTD_SAFER_FLAG
                };
                var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
                int res = Win32Api.WinVerifyTrust(IntPtr.Zero, action, ref wvt);
                wvt.dwStateAction = 2; // WTD_STATEACTION_CLOSE
                Win32Api.WinVerifyTrust(IntPtr.Zero, action, ref wvt);
                return res == 0 ? "Verified" : "Unsigned";
            }
            finally { Marshal.FreeHGlobal(pFile); }
        }
        catch { return "Unsigned"; }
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
            if (_pdhQuery != IntPtr.Zero)
            {
                Win32Api.PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
        }
    }
}
