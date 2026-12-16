using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using MemZero.Native;

namespace MemZero.Services;

public sealed class DiagnosticsService
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "MemZero", "logs");

    private static readonly object LogLock = new();

    public DiagnosticsService()
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            RotateOldLogs();
        }
        catch { }
    }

    public static string LogDirectory => LogDir;

    public static void LogException(string source, Exception? ex)
    {
        if (ex == null) return;
        try
        {
            Directory.CreateDirectory(LogDir);
            string path = Path.Combine(LogDir, $"memzero_{DateTime.Now:yyyyMMdd}.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] {ex.GetType().FullName}: {ex.Message}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}";
            lock (LogLock)
            {
                File.AppendAllText(path, entry, Encoding.UTF8);
            }
        }
        catch { }
    }

    public static void LogInfo(string source, string message)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            string path = Path.Combine(LogDir, $"memzero_{DateTime.Now:yyyyMMdd}.log");
            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{source}] {message}{Environment.NewLine}";
            lock (LogLock)
            {
                File.AppendAllText(path, entry, Encoding.UTF8);
            }
        }
        catch { }
    }

    private static void RotateOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-7);
            foreach (var file in Directory.EnumerateFiles(LogDir, "memzero_*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    public static (double PrivateMb, uint HandleCount, uint GdiCount) GetSelfMetrics()
    {
        double privateMb = 0;
        uint handles = 0;
        uint gdi = 0;
        try
        {
            using var proc = Process.GetCurrentProcess();
            privateMb = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1);
            Win32Api.GetProcessHandleCount(proc.Handle, out handles);
            gdi = Win32Api.GetGuiResources(proc.Handle, Win32Api.GR_GDIOBJECTS);
        }
        catch { }
        return (privateMb, handles, gdi);
    }

    public static void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            Process.Start(new ProcessStartInfo("explorer.exe", LogDir) { UseShellExecute = true });
        }
        catch { }
    }

    public static string RunApiSelfTest()
    {
        var sb = new StringBuilder();

        // 1. Privileges
        bool isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
        sb.AppendLine($"Admin: {(isAdmin ? "OK" : "MISSING")}");

        // 2. GetPerformanceInfo
        var perf = new Win32Api.PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<Win32Api.PERFORMANCE_INFORMATION>() };
        bool perfOk = Win32Api.GetPerformanceInfo(out perf, perf.cb);
        sb.AppendLine($"GetPerformanceInfo: {(perfOk ? "OK" : "FAIL")}");

        // 3. NtQuerySystemInformation (SystemMemoryListInformation = 80)
        int listSize = Marshal.SizeOf<Win32Api.SYSTEM_MEMORY_LIST_INFORMATION>();
        IntPtr listPtr = Marshal.AllocHGlobal(listSize);
        try
        {
            int status = Win32Api.NtQuerySystemInformation(Win32Api.SystemMemoryListInformation, listPtr, listSize, out _);
            sb.AppendLine($"NtQuerySystemInformation: {(status == 0 ? "OK" : $"0x{status:X8}")}");
        }
        finally
        {
            Marshal.FreeHGlobal(listPtr);
        }

        // 4. Restart Manager (RmStartSession / RmEndSession)
        string sessionKey = Guid.NewGuid().ToString("N");
        int rmErr = Win32Api.RmStartSession(out uint sessionHandle, 0, sessionKey);
        if (rmErr == 0)
        {
            Win32Api.RmEndSession(sessionHandle);
            sb.AppendLine("RmGetList/RestartManager: OK");
        }
        else
        {
            sb.AppendLine($"RmGetList/RestartManager: ERR {rmErr}");
        }

        string result = sb.ToString().TrimEnd();
        LogInfo("SELF-TEST", result.Replace(Environment.NewLine, " | "));
        return result;
    }
}
