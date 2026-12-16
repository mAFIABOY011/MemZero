using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MemZero.Native;

namespace MemZero.Services;

public class MemoryOptimizerService
{
    private readonly ConfigService _configService;

    public static readonly HashSet<string> ImmutableWhitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "System.exe",
        "Registry",
        "Registry.exe",
        "smss.exe",
        "csrss.exe",
        "wininit.exe",
        "winlogon.exe",
        "services.exe",
        "lsass.exe",
        "LsaIso.exe",
        "svchost.exe",
        "fontdrvhost.exe",
        "dwm.exe",
        "explorer.exe",
        "sihost.exe",
        "ctfmon.exe",
        "MsMpEng.exe",
        "NisSrv.exe",
        "SecurityHealthService.exe",
        "MpDefenderCoreService.exe",
        "MemZero.exe",
        "StartMenuExperienceHost.exe",
        "ShellExperienceHost.exe",
        "SearchHost.exe",
        "TextInputHost.exe",
        "ApplicationFrameHost.exe",
        "WidgetBoard.exe",
        "NVDisplay.Container.exe",
        "nvcontainer.exe",
        "atiesrxx.exe",
        "atieclxx.exe",
        "igfxCUIService.exe",
        "igfxEM.exe",
        "conhost.exe",
        "RuntimeBroker.exe"
    };

    public MemoryOptimizerService(ConfigService configService)
    {
        _configService = configService;
    }

    public static string? TryGetProcessImagePath(IntPtr hProcess)
    {
        var sb = new StringBuilder(512);
        int size = sb.Capacity;
        return Win32Api.QueryFullProcessImageName(hProcess, 0, sb, ref size) ? sb.ToString(0, size) : null;
    }

    public static string? TryGetProcessImagePath(int pid)
    {
        IntPtr hProc = Win32Api.OpenProcess(Win32Api.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            return TryGetProcessImagePath(hProc);
        }
        finally
        {
            Win32Api.CloseHandle(hProc);
        }
    }

    public static bool IsProtectedProcess(string processName, int pid, string? imagePath = null)
    {
        if (pid <= 4 || pid == Environment.ProcessId) return true;
        string normalized = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName
            : $"{processName}.exe";
        if (!ImmutableWhitelist.Contains(processName) && !ImmutableWhitelist.Contains(normalized))
            return false;

        string? resolvedPath = imagePath ?? TryGetProcessImagePath(pid);
        if (string.IsNullOrEmpty(resolvedPath))
            return true; // Fail closed if path cannot be verified

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string defenderDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows Defender");
        return resolvedPath.StartsWith(winDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               resolvedPath.StartsWith(progFiles + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrEmpty(progFilesX86) && resolvedPath.StartsWith(progFilesX86 + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
               resolvedPath.StartsWith(defenderDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    public bool TrimProcessWorkingSet(int pid, string expectedProcessName, out string reason)
    {
        IntPtr hProcess = Win32Api.OpenProcess(
            Win32Api.PROCESS_QUERY_LIMITED_INFORMATION | Win32Api.PROCESS_SET_QUOTA, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            reason = $"Access denied opening PID {pid} ({expectedProcessName}).";
            return false;
        }

        try
        {
            string? imagePath = TryGetProcessImagePath(hProcess);
            string liveName = !string.IsNullOrEmpty(imagePath)
                ? Path.GetFileNameWithoutExtension(imagePath)
                : expectedProcessName;

            if (!string.Equals(liveName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Skipped: PID {pid} identity changed ({liveName}).";
                return false;
            }

            if (IsProtectedProcess(liveName, pid, imagePath))
            {
                reason = $"Blocked: {liveName} (PID {pid}) is on the immutable Windows whitelist.";
                return false;
            }

            if (_configService.IsExcluded(liveName))
            {
                reason = $"Skipped: {liveName} is on the user Exclusion List.";
                return false;
            }

            bool emptyOk = Win32Api.EmptyWorkingSet(hProcess);
            bool setOk = Win32Api.SetProcessWorkingSetSize(hProcess, new IntPtr(-1), new IntPtr(-1));
            if (emptyOk || setOk)
            {
                reason = $"Trimmed working set for {liveName} (PID {pid}).";
                return true;
            }
            reason = $"Failed to trim {liveName} (Win32 error {Marshal.GetLastWin32Error()}).";
            return false;
        }
        finally
        {
            Win32Api.CloseHandle(hProcess);
        }
    }

    public bool KillProcessSafely(int pid, string expectedProcessName, out string reason)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            string liveName = proc.ProcessName;
            string? imagePath = TryGetProcessImagePath(pid);

            if (!string.Equals(liveName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Blocked: PID {pid} identity changed to {liveName} (PID reuse detected).";
                return false;
            }

            if (IsProtectedProcess(liveName, pid, imagePath))
            {
                reason = $"Blocked: Cannot kill protected Windows process {liveName} (PID {pid}).";
                return false;
            }

            if (_configService.IsExcluded(liveName))
            {
                reason = $"Blocked: {liveName} is in your Exclusion List.";
                return false;
            }

            proc.Kill(entireProcessTree: false);
            reason = $"Terminated {liveName} (PID {pid}).";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Failed to kill {expectedProcessName} (PID {pid}): {ex.Message}";
            return false;
        }
    }

    public bool SetProcessPriority(int pid, string expectedProcessName, ProcessPriorityClass priority, out string reason)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            string liveName = proc.ProcessName;
            string? imagePath = TryGetProcessImagePath(pid);

            if (!string.Equals(liveName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Blocked: PID {pid} identity changed to {liveName}.";
                return false;
            }

            if (IsProtectedProcess(liveName, pid, imagePath))
            {
                reason = $"Blocked: Cannot alter priority of protected process {liveName} (PID {pid}).";
                return false;
            }

            proc.PriorityClass = priority;
            reason = $"Set {liveName} (PID {pid}) priority to {priority}.";
            return true;
        }
        catch (Exception ex)
        {
            reason = $"Failed to set priority for {expectedProcessName} (PID {pid}): {ex.Message}";
            return false;
        }
    }

    public (double FreedMb, List<string> Details) QuickOptimize()
    {
        var details = new List<string>();
        ulong beforeAvail = GetAvailablePhysicalBytes();

        int trimmedCount = 0;
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (!IsProtectedProcess(proc.ProcessName, proc.Id) && !_configService.IsExcluded(proc.ProcessName))
                {
                    if (TrimProcessWorkingSet(proc.Id, proc.ProcessName, out _))
                        trimmedCount++;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
        details.Add($"Trimmed working sets of {trimmedCount} non-excluded processes.");

        if (ExecuteSystemMemoryListCommand(Win32Api.SYSTEM_MEMORY_LIST_COMMAND.MemoryEmptyWorkingSets))
            details.Add("Purged system working sets via NtSetSystemInformation.");

        if (ExecuteSystemMemoryListCommand(Win32Api.SYSTEM_MEMORY_LIST_COMMAND.MemoryFlushModifiedList))
            details.Add("Flushed Modified Page List.");

        if (ExecuteSystemMemoryListCommand(Win32Api.SYSTEM_MEMORY_LIST_COMMAND.MemoryPurgeStandbyList))
            details.Add("Purged Standby List.");

        if (FlushSystemFileCache())
            details.Add("Trimmed System File Cache working set.");

        ulong afterAvail = GetAvailablePhysicalBytes();
        double freedMb = afterAvail > beforeAvail
            ? (afterAvail - beforeAvail) / (1024.0 * 1024.0)
            : 0.0;

        return (Math.Round(freedMb, 1), details);
    }

    private static ulong GetAvailablePhysicalBytes()
    {
        var mem = new Win32Api.MEMORYSTATUSEX();
        return Win32Api.GlobalMemoryStatusEx(mem) ? mem.ullAvailPhys : 0;
    }

    private static bool ExecuteSystemMemoryListCommand(Win32Api.SYSTEM_MEMORY_LIST_COMMAND cmd)
    {
        int commandValue = (int)cmd;
        IntPtr ptr = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(ptr, commandValue);
            int status = Win32Api.NtSetSystemInformation(Win32Api.SystemMemoryListInformation, ptr, sizeof(int));
            return status == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static bool FlushSystemFileCache()
    {
        var info = new Win32Api.SYSTEM_FILECACHE_INFORMATION
        {
            MinimumWorkingSet = new IntPtr(-1),
            MaximumWorkingSet = new IntPtr(-1)
        };
        int size = Marshal.SizeOf(info);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            int status = Win32Api.NtSetSystemInformation(Win32Api.SystemFileCacheInformation, ptr, size);
            return status == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public bool PurgeStandbyList(out string reason)
    {
        if (ExecuteSystemMemoryListCommand(Win32Api.SYSTEM_MEMORY_LIST_COMMAND.MemoryPurgeStandbyList))
        {
            reason = "Purged Standby List without trimming active working sets.";
            return true;
        }
        reason = "Failed to purge Standby List (requires SeProfileSingleProcessPrivilege / Administrator).";
        return false;
    }

    public bool SetProcessSuspended(int pid, string expectedProcessName, bool suspend, out string reason)
    {
        if (IsProtectedProcess(expectedProcessName, pid))
        {
            reason = $"Blocked: {expectedProcessName} (PID {pid}) is protected by ImmutableWhitelist.";
            return false;
        }

        IntPtr hProcess = Win32Api.OpenProcess((int)Win32Api.PROCESS_SUSPEND_RESUME, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            reason = $"Failed to open {expectedProcessName} (PID {pid}) with suspend/resume access.";
            return false;
        }

        try
        {
            int status = suspend ? Win32Api.NtSuspendProcess(hProcess) : Win32Api.NtResumeProcess(hProcess);
            if (status == 0)
            {
                reason = $"{(suspend ? "Suspended" : "Resumed")} {expectedProcessName} (PID {pid}).";
                return true;
            }
            reason = $"Nt{(suspend ? "Suspend" : "Resume")}Process returned NTSTATUS 0x{status:X8}.";
            return false;
        }
        finally
        {
            Win32Api.CloseHandle(hProcess);
        }
    }

    public (int ClosedCount, double VramFreedMb, List<string> Details) CloseNonCriticalGpuApps(
        IEnumerable<Models.ProcessMetric> targets,
        string mode)
    {
        var details = new List<string>();
        int closed = 0;
        double vramBeforeMb = 0;

        var eligible = targets
            .Where(p => !IsProtectedProcess(p.Name, p.Pid) && !_configService.IsExcluded(p.Name))
            .ToList();

        foreach (var proc in eligible)
        {
            vramBeforeMb += proc.DedicatedVramMb;
            if (KillProcessSafely(proc.Pid, proc.Name, out string reason))
            {
                closed++;
                details.Add($"{proc.Name} (PID {proc.Pid}, {proc.DedicatedVramMb:F1} MB VRAM)");
            }
            else
            {
                details.Add(reason);
            }
        }

        if (closed > 0)
            Thread.Sleep(500);

        details.Insert(0, $"[{mode}] Closed {closed} GPU/VRAM process(es), reclaimed ~{vramBeforeMb:F1} MB Dedicated VRAM.");
        return (closed, Math.Round(vramBeforeMb, 1), details);
    }

    public bool SetProcessAffinity(int pid, string expectedProcessName, ulong mask, out string reason)
    {
        if (IsProtectedProcess(expectedProcessName, pid))
        {
            reason = $"Blocked: {expectedProcessName} is protected by ImmutableWhitelist.";
            return false;
        }
        IntPtr hProc = Win32Api.OpenProcess(Win32Api.PROCESS_SET_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            reason = $"Failed to open {expectedProcessName} (PID {pid}) for affinity update.";
            return false;
        }
        try
        {
            bool ok = Win32Api.SetProcessAffinityMask(hProc, new UIntPtr(mask));
            reason = ok ? $"Updated CPU affinity mask to 0x{mask:X} for {expectedProcessName}." : "SetProcessAffinityMask failed.";
            return ok;
        }
        finally { Win32Api.CloseHandle(hProc); }
    }

    public bool SetProcessIoPriority(int pid, string expectedProcessName, int ioPriority, out string reason)
    {
        if (IsProtectedProcess(expectedProcessName, pid))
        {
            reason = $"Blocked: {expectedProcessName} is protected by ImmutableWhitelist.";
            return false;
        }
        IntPtr hProc = Win32Api.OpenProcess(Win32Api.PROCESS_SET_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            reason = $"Failed to open {expectedProcessName} (PID {pid}) for I/O priority update.";
            return false;
        }
        try
        {
            int val = Math.Clamp(ioPriority, 0, 3);
            int status = Win32Api.NtSetInformationProcess(hProc, Win32Api.ProcessIoPriority, ref val, sizeof(int));
            reason = status == 0 ? $"Set I/O priority to {val} for {expectedProcessName}." : $"NtSetInformationProcess returned 0x{status:X8}.";
            return status == 0;
        }
        finally { Win32Api.CloseHandle(hProc); }
    }

    public bool SetProcessSoftRamCap(int pid, string expectedProcessName, double capMb, out string reason)
    {
        if (IsProtectedProcess(expectedProcessName, pid))
        {
            reason = $"Blocked: {expectedProcessName} is protected by ImmutableWhitelist.";
            return false;
        }
        IntPtr hProc = Win32Api.OpenProcess(Win32Api.PROCESS_SET_QUOTA, false, pid);
        if (hProc == IntPtr.Zero)
        {
            reason = $"Failed to open {expectedProcessName} (PID {pid}) for RAM cap.";
            return false;
        }
        try
        {
            if (capMb <= 0)
            {
                bool cleared = Win32Api.SetProcessWorkingSetSizeEx(hProc, new IntPtr(-1), new IntPtr(-1), 0);
                reason = cleared ? $"Cleared soft RAM cap for {expectedProcessName}." : "Failed to clear soft RAM cap.";
                return cleared;
            }
            long maxBytes = (long)(capMb * 1024 * 1024);
            long minBytes = Math.Min(1024L * 1024L * 4L, maxBytes / 2);
            bool ok = Win32Api.SetProcessWorkingSetSizeEx(hProc, new IntPtr(minBytes), new IntPtr(maxBytes), 0);
            reason = ok ? $"Applied soft RAM cap ({capMb:F0} MB) to {expectedProcessName}." : "SetProcessWorkingSetSizeEx failed.";
            return ok;
        }
        finally { Win32Api.CloseHandle(hProc); }
    }
}
