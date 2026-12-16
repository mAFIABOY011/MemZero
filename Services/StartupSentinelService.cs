using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using MemZero.Models;
using MemZero.Native;
using Microsoft.Win32;

namespace MemZero.Services;

public class StartupSentinelService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string WowRunKeyPath = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private readonly ConfigService _configService;

    public StartupSentinelService(ConfigService configService)
    {
        _configService = configService;
    }

    public List<StartupItem> ScanAllStartupItems()
    {
        var items = new List<StartupItem>();
        var runningProcesses = SnapshotRunningProcesses();

        ScanRegistryKey(Registry.CurrentUser, RunKeyPath, StartupSourceType.RegistryHKCU, "HKCU\\Run", items, runningProcesses);
        ScanRegistryKey(Registry.LocalMachine, RunKeyPath, StartupSourceType.RegistryHKLM, "HKLM\\Run", items, runningProcesses);
        ScanRegistryKey(Registry.LocalMachine, WowRunKeyPath, StartupSourceType.RegistryHKLM32, "HKLM\\WOW6432\\Run", items, runningProcesses);

        ScanStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), StartupSourceType.StartupFolderUser, "User Startup Folder", items, runningProcesses);
        ScanStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupSourceType.StartupFolderCommon, "Common Startup Folder", items, runningProcesses);

        ScanScheduledTasks(items, runningProcesses);

        return items;
    }

    private const string StartupApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static bool ReadStartupApprovedEnabled(RegistryHive hive, string name)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using var key = baseKey.OpenSubKey(StartupApprovedRunPath, false);
            if (key?.GetValue(name) is byte[] bytes && bytes.Length >= 1)
                return bytes[0] == 0x02;
        }
        catch { }
        return true;
    }

    public static void SetStartupApprovedEnabled(RegistryHive hive, string name, bool enable)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
        using var key = baseKey.CreateSubKey(StartupApprovedRunPath, true);
        byte[] data = new byte[12];
        data[0] = enable ? (byte)0x02 : (byte)0x03;
        key?.SetValue(name, data, RegistryValueKind.Binary);
    }

    public (bool Success, string Message) DisableAndTerminate(StartupItem item)
    {
        if (item.SourceType is StartupSourceType.RegistryHKCU or StartupSourceType.RegistryHKLM)
        {
            var hive = item.SourceType == StartupSourceType.RegistryHKCU ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
            bool nextEnable = !item.IsStartupEnabled;
            try
            {
                SetStartupApprovedEnabled(hive, item.Name, nextEnable);
                item.IsStartupEnabled = nextEnable;
                int terminatedCount = nextEnable ? 0 : TerminateMatchingProcess(item.ExecutablePath);
                return (true, nextEnable
                    ? $"Re-enabled '{item.Name}' via StartupApproved."
                    : $"Disabled '{item.Name}' via StartupApproved and terminated {terminatedCount} active process(es).");
            }
            catch (Exception ex)
            {
                return (false, $"StartupApproved update failed for '{item.Name}': {ex.Message}");
            }
        }

        bool entryRemoved = false;

        try
        {
            switch (item.SourceType)
            {
                case StartupSourceType.RegistryHKCU:
                    using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
                        key?.DeleteValue(item.Name, throwOnMissingValue: false);
                    entryRemoved = true;
                    break;

                case StartupSourceType.RegistryHKLM:
                    using (var key = Registry.LocalMachine.OpenSubKey(RunKeyPath, writable: true))
                        key?.DeleteValue(item.Name, throwOnMissingValue: false);
                    entryRemoved = true;
                    break;

                case StartupSourceType.RegistryHKLM32:
                    using (var key = Registry.LocalMachine.OpenSubKey(WowRunKeyPath, writable: true))
                        key?.DeleteValue(item.Name, throwOnMissingValue: false);
                    entryRemoved = true;
                    break;

                case StartupSourceType.StartupFolderUser:
                case StartupSourceType.StartupFolderCommon:
                    DeleteStartupFileSafely(item.Command, item.SourceType);
                    entryRemoved = true;
                    break;

                case StartupSourceType.ScheduledTask:
                    DisableScheduledTask(item.Name);
                    entryRemoved = true;
                    break;
            }
        }
        catch (Exception ex)
        {
            return (false, $"Failed to remove startup entry {item.Name}: {ex.Message}");
        }

        int killed = TerminateMatchingProcess(item.ExecutablePath);

        string details = entryRemoved
            ? $"Disabled '{item.Name}' ({item.SourceLabel}) and terminated {killed} active process(es)."
            : $"Could not remove '{item.Name}'.";
        return (entryRemoved, details);
    }

    private int TerminateMatchingProcess(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return 0;

        string exeName = Path.GetFileNameWithoutExtension(executablePath);
        string? normalizedTarget = null;
        try { normalizedTarget = Path.GetFullPath(executablePath); } catch { }

        int killed = 0;
        foreach (var proc in Process.GetProcessesByName(exeName))
        {
            try
            {
                string? livePath = MemoryOptimizerService.TryGetProcessImagePath(proc.Id);
                if (MemoryOptimizerService.IsProtectedProcess(proc.ProcessName, proc.Id, livePath))
                    continue;
                if (_configService.IsExcluded(proc.ProcessName))
                    continue;

                if (!string.IsNullOrEmpty(normalizedTarget) &&
                    !string.IsNullOrEmpty(livePath) &&
                    File.Exists(normalizedTarget) &&
                    !string.Equals(Path.GetFullPath(livePath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                proc.Kill(entireProcessTree: false);
                killed++;
            }
            catch { }
            finally { proc.Dispose(); }
        }
        return killed;
    }

    private static void DeleteStartupFileSafely(string filePath, StartupSourceType sourceType)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        string expectedRoot = sourceType == StartupSourceType.StartupFolderUser
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Start Menu\Programs\Startup")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Microsoft\Windows\Start Menu\Programs\Startup");

        string fullRoot = Path.GetFullPath(expectedRoot);
        string fullTarget = Path.GetFullPath(filePath);

        if (!fullTarget.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Startup file path escapes expected Startup directory.");

        if ((File.GetAttributes(fullRoot) & FileAttributes.ReparsePoint) != 0 ||
            (File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Refusing to delete through a reparse point.");

        File.Delete(fullTarget);
    }

    private static void ScanRegistryKey(
        RegistryKey root,
        string subKeyPath,
        StartupSourceType sourceType,
        string label,
        List<StartupItem> items,
        Dictionary<string, int> runningProcesses)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            if (key == null) return;

            foreach (string valueName in key.GetValueNames())
            {
                string cmd = key.GetValue(valueName)?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                string exePath = ExtractExecutablePath(cmd);
                int? pid = FindMatchingPid(exePath, runningProcesses);

                bool approvedEnabled = sourceType switch
                {
                    StartupSourceType.RegistryHKCU => ReadStartupApprovedEnabled(RegistryHive.CurrentUser, valueName),
                    StartupSourceType.RegistryHKLM => ReadStartupApprovedEnabled(RegistryHive.LocalMachine, valueName),
                    _ => true
                };

                items.Add(new StartupItem
                {
                    Name = valueName,
                    Command = cmd,
                    ExecutablePath = exePath,
                    SourceType = sourceType,
                    SourceLabel = label,
                    IsRunning = pid.HasValue,
                    IsStartupEnabled = approvedEnabled,
                    ActivePid = pid
                });
            }
        }
        catch { }
    }

    private static void ScanStartupFolder(
        string folderPath,
        StartupSourceType sourceType,
        string label,
        List<StartupItem> items,
        Dictionary<string, int> runningProcesses)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
            foreach (string file in Directory.GetFiles(folderPath))
            {
                if (file.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                int? pid = FindMatchingPid(file, runningProcesses);

                items.Add(new StartupItem
                {
                    Name = Path.GetFileName(file),
                    Command = file,
                    ExecutablePath = file,
                    SourceType = sourceType,
                    SourceLabel = label,
                    IsRunning = pid.HasValue,
                    ActivePid = pid
                });
            }
        }
        catch { }
    }

    private static void ScanScheduledTasks(List<StartupItem> items, Dictionary<string, int> runningProcesses)
    {
        dynamic? service = null;
        dynamic? rootFolder = null;
        try
        {
            Type? type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) return;

            service = Activator.CreateInstance(type)!;
            service.Connect();
            rootFolder = service.GetFolder("\\");
            EnumerateTaskFolder(rootFolder, items, runningProcesses);
        }
        catch { }
        finally
        {
            ReleaseCom(rootFolder);
            ReleaseCom(service);
        }
    }

    private static void EnumerateTaskFolder(dynamic folder, List<StartupItem> items, Dictionary<string, int> runningProcesses)
    {
        dynamic? tasks = null;
        dynamic? subFolders = null;
        try
        {
            string folderPath = folder.Path;
            if (folderPath.StartsWith(@"\Microsoft", StringComparison.OrdinalIgnoreCase))
                return;

            tasks = folder.GetTasks(0);
            foreach (dynamic task in tasks)
            {
                try
                {
                    if (!(bool)task.Enabled) continue;
                    string xml = task.Xml;
                    string exePath = ExtractCommandFromTaskXml(xml);
                    if (string.IsNullOrWhiteSpace(exePath)) continue;

                    int? pid = FindMatchingPid(exePath, runningProcesses);
                    items.Add(new StartupItem
                    {
                        Name = task.Path,
                        Command = exePath,
                        ExecutablePath = exePath,
                        SourceType = StartupSourceType.ScheduledTask,
                        SourceLabel = "Scheduled Task",
                        IsRunning = pid.HasValue,
                        ActivePid = pid
                    });
                }
                catch { }
                finally
                {
                    ReleaseCom(task);
                }
            }

            subFolders = folder.GetFolders(0);
            foreach (dynamic sub in subFolders)
            {
                try
                {
                    EnumerateTaskFolder(sub, items, runningProcesses);
                }
                finally
                {
                    ReleaseCom(sub);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(tasks);
            ReleaseCom(subFolders);
        }
    }

    private static void DisableScheduledTask(string taskPath)
    {
        dynamic? service = null;
        dynamic? rootFolder = null;
        dynamic? task = null;
        try
        {
            Type? type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) return;

            service = Activator.CreateInstance(type)!;
            service.Connect();
            rootFolder = service.GetFolder("\\");

            string normalized = taskPath.TrimStart('\\');
            task = rootFolder.GetTask(normalized);
            task.Enabled = false;
        }
        finally
        {
            ReleaseCom(task);
            ReleaseCom(rootFolder);
            ReleaseCom(service);
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }

    private static string ExtractCommandFromTaskXml(string xml)
    {
        try
        {
            using var sr = new StringReader(xml);
            using var xr = XmlReader.Create(sr, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            var doc = XDocument.Load(xr);
            string? raw = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Command")?.Value;
            return string.IsNullOrWhiteSpace(raw) ? string.Empty : ExtractExecutablePath(raw);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ExtractExecutablePath(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        if (string.IsNullOrEmpty(command)) return string.Empty;

        IntPtr argv = Win32Api.CommandLineToArgvW(command, out int argc);
        if (argv != IntPtr.Zero)
        {
            try
            {
                if (argc > 0)
                {
                    IntPtr firstPtr = Marshal.ReadIntPtr(argv, 0);
                    string? firstArg = Marshal.PtrToStringUni(firstPtr);
                    if (!string.IsNullOrWhiteSpace(firstArg))
                        return firstArg;
                }
            }
            finally
            {
                Win32Api.LocalFree(argv);
            }
        }

        int exeIdx = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exeIdx > 0 ? command[..(exeIdx + 4)].Trim('"') : command;
    }

    private static Dictionary<string, int> SnapshotRunningProcesses()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                map.TryAdd(p.ProcessName, p.Id);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return map;
    }

    private static int? FindMatchingPid(string exePath, Dictionary<string, int> runningProcesses)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        string name = Path.GetFileNameWithoutExtension(exePath);
        return runningProcesses.TryGetValue(name, out int pid) ? pid : null;
    }
}
