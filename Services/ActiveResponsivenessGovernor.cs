using MemZero.Models;
using MemZero.Native;

namespace MemZero.Services;

public sealed class ActiveResponsivenessGovernor : IDisposable
{
    private readonly record struct RestrainedEntry(int Pid, long CreateTime, uint OriginalPriority, DateTime RestrainedAtUtc);
    private readonly Dictionary<int, RestrainedEntry> _restrained = new();
    private readonly Dictionary<int, int> _consecutiveHighTicks = new();

    public double AggregateCpuTriggerPercent { get; set; } = 70.0;
    public double SingleProcessCpuTriggerPercent { get; set; } = 18.0;
    public int ConsecutiveTicksRequired { get; set; } = 3;

    public int RestrainedCount => _restrained.Count;

    public static int GetForegroundPid()
    {
        IntPtr hwnd = Win32Api.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return 0;
        _ = Win32Api.GetWindowThreadProcessId(hwnd, out uint pid);
        return (int)pid;
    }

    public void EvaluateTick(
        double totalCpuPercent,
        IReadOnlyList<ProcessMetric> processes,
        Func<int, string, bool> isExcludedOrProtected,
        bool applyEcoQos = false,
        int? overrideForegroundPid = null)
    {
        int fgPid = overrideForegroundPid ?? GetForegroundPid();
        var liveByPid = new Dictionary<int, ProcessMetric>(processes.Count);
        foreach (var p in processes) liveByPid[p.Pid] = p;

        foreach (var entry in _restrained.Values.ToArray())
        {
            bool exited = !liveByPid.TryGetValue(entry.Pid, out var proc) || proc.CreateTime != entry.CreateTime;
            bool becameForeground = entry.Pid == fgPid;
            bool systemCalm = totalCpuPercent < 50.0 || (proc != null && proc.CpuPercent < 8.0);

            if (exited)
            {
                _restrained.Remove(entry.Pid);
            }
            else if (becameForeground || systemCalm)
            {
                RestorePriority(entry, applyEcoQos);
                _restrained.Remove(entry.Pid);
            }
        }

        if (totalCpuPercent < AggregateCpuTriggerPercent)
        {
            _consecutiveHighTicks.Clear();
            return;
        }

        foreach (var proc in processes)
        {
            if (proc.Pid <= 4 || proc.Pid == fgPid || _restrained.ContainsKey(proc.Pid)) continue;
            if (proc.CpuPercent < SingleProcessCpuTriggerPercent)
            {
                _consecutiveHighTicks.Remove(proc.Pid);
                continue;
            }
            if (isExcludedOrProtected(proc.Pid, proc.Name)) continue;

            int streak = _consecutiveHighTicks.GetValueOrDefault(proc.Pid) + 1;
            _consecutiveHighTicks[proc.Pid] = streak;
            if (streak < ConsecutiveTicksRequired) continue;

            IntPtr hProc = Win32Api.OpenProcess((int)(Win32Api.PROCESS_SET_INFORMATION | Win32Api.PROCESS_QUERY_LIMITED_INFORMATION), false, proc.Pid);
            if (hProc == IntPtr.Zero) continue;
            try
            {
                uint currentPrio = Win32Api.GetPriorityClass(hProc);
                if (currentPrio != 0x00000020u) continue; // Only restrain NORMAL_PRIORITY_CLASS

                if (Win32Api.SetPriorityClass(hProc, 0x00004000u)) // BELOW_NORMAL_PRIORITY_CLASS
                {
                    if (applyEcoQos)
                    {
                        var state = new Win32Api.PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 0x1u, StateMask = 0x1u };
                        _ = Win32Api.SetProcessInformation(hProc, 4, ref state, System.Runtime.InteropServices.Marshal.SizeOf<Win32Api.PROCESS_POWER_THROTTLING_STATE>());
                    }
                    _restrained[proc.Pid] = new RestrainedEntry(proc.Pid, proc.CreateTime, currentPrio, DateTime.UtcNow);
                }
            }
            finally { Win32Api.CloseHandle(hProc); }
        }
    }

    private static void RestorePriority(RestrainedEntry entry, bool hadEcoQos)
    {
        IntPtr hProc = Win32Api.OpenProcess((int)Win32Api.PROCESS_SET_INFORMATION, false, entry.Pid);
        if (hProc == IntPtr.Zero) return;
        try
        {
            _ = Win32Api.SetPriorityClass(hProc, entry.OriginalPriority);
            if (hadEcoQos)
            {
                var state = new Win32Api.PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = 0, StateMask = 0 };
                _ = Win32Api.SetProcessInformation(hProc, 4, ref state, System.Runtime.InteropServices.Marshal.SizeOf<Win32Api.PROCESS_POWER_THROTTLING_STATE>());
            }
        }
        finally { Win32Api.CloseHandle(hProc); }
    }

    public void Dispose()
    {
        foreach (var entry in _restrained.Values)
            RestorePriority(entry, hadEcoQos: true);
        _restrained.Clear();
        _consecutiveHighTicks.Clear();
    }
}
