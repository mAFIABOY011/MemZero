using System.Collections.Concurrent;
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
    private const string StartupApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string StartupApprovedRun32Path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string StartupApprovedFolderPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    private static readonly ConcurrentDictionary<string, (string Badge, bool IsMs)> _sigCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConfigService _configService;

    public StartupSentinelService(ConfigService configService)
    {
        _configService = configService;
    }

    public List<StartupItem> ScanAllStartupItems()
    {
        var items = new List<StartupItem>();
        var runningProcesses = SnapshotRunningProcesses();
        var journal = StartupApprovedCodec.LoadJournal();

        ScanRegistryKey(RegistryHive.CurrentUser, RegistryView.Default, RunKeyPath, StartupApprovedRunPath, StartupSourceType.RegistryHKCU, "HKCU\\Run", items, runningProcesses, journal);
        ScanRegistryKey(RegistryHive.LocalMachine, RegistryView.Registry64, RunKeyPath, StartupApprovedRunPath, StartupSourceType.RegistryHKLM, "HKLM\\Run", items, runningProcesses, journal);
        ScanRegistryKey(RegistryHive.LocalMachine, RegistryView.Registry64, WowRunKeyPath, StartupApprovedRun32Path, StartupSourceType.RegistryHKLM32, "HKLM\\WOW6432\\Run", items, runningProcesses, journal);

        ScanStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.Startup), RegistryHive.CurrentUser, StartupSourceType.StartupFolderUser, "User Startup Folder", items, runningProcesses, journal);
        ScanStartupFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), RegistryHive.LocalMachine, StartupSourceType.StartupFolderCommon, "Common Startup Folder", items, runningProcesses, journal);

        ScanScheduledTasks(items, runningProcesses, journal);

        return items;
    }

    public static bool ReadStartupApprovedEnabled(RegistryHive hive, string name, string subKeyPath = StartupApprovedRunPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, false);
            var raw = key?.GetValue(name) as byte[];
            var (state, _) = StartupApprovedCodec.Decode(raw);
            return state != StartupApprovalState.Disabled;
        }
        catch { }
        return true;
    }

    public static byte[]? ReadStartupApprovedRaw(RegistryHive hive, string name, string subKeyPath)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(subKeyPath, false);
            return key?.GetValue(name) as byte[];
        }
        catch { return null; }
    }

    public static void SetStartupApprovedBlob(RegistryHive hive, string subKeyPath, string name, byte[] blob)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = baseKey.CreateSubKey(subKeyPath, true);
        key?.SetValue(name, blob, RegistryValueKind.Binary);
    }

    private static string GetJournalKey(StartupItem item) => $"{item.SourceType}:{item.Name}";

    private static (RegistryHive Hive, string ApprovedSubKey)? GetApprovedLocation(StartupSourceType sourceType) => sourceType switch
    {
        StartupSourceType.RegistryHKCU => (RegistryHive.CurrentUser, StartupApprovedRunPath),
        StartupSourceType.RegistryHKLM => (RegistryHive.LocalMachine, StartupApprovedRunPath),
        StartupSourceType.RegistryHKLM32 => (RegistryHive.LocalMachine, StartupApprovedRun32Path),
        StartupSourceType.StartupFolderUser => (RegistryHive.CurrentUser, StartupApprovedFolderPath),
        StartupSourceType.StartupFolderCommon => (RegistryHive.LocalMachine, StartupApprovedFolderPath),
        _ => null
    };

    public (bool Success, string Message) DisableAndTerminate(StartupItem item)
    {
        string jKey = GetJournalKey(item);
        bool nextEnable = !item.IsStartupEnabled;

        var loc = GetApprovedLocation(item.SourceType);
        if (loc.HasValue)
        {
            var (hive, subKey) = loc.Value;
            try
            {
                byte[]? prior = ReadStartupApprovedRaw(hive, item.Name, subKey);
                StartupApprovedCodec.SnapshotPriorBlob(jKey, item.SourceLabel, prior);

                byte[] nextBlob = StartupApprovedCodec.Encode(nextEnable);
                SetStartupApprovedBlob(hive, subKey, item.Name, nextBlob);
                item.IsStartupEnabled = nextEnable;
                item.HasJournalSnapshot = true;

                int killed = nextEnable ? 0 : TerminateMatchingProcess(item.ExecutablePath);
                return (true, nextEnable
                    ? $"Re-enabled '{item.Name}' ({item.SourceLabel}) via StartupApproved."
                    : $"Disabled '{item.Name}' ({item.SourceLabel}) via StartupApproved and terminated {killed} active process(es).");
            }
            catch (Exception ex)
            {
                return (false, $"StartupApproved update failed for '{item.Name}': {ex.Message}");
            }
        }

        if (item.SourceType == StartupSourceType.ScheduledTask)
        {
            try
            {
                StartupApprovedCodec.SnapshotPriorTaskState(jKey, item.SourceLabel, item.IsStartupEnabled);
                bool verified = SetScheduledTaskEnabled(item.Name, nextEnable);
                if (!verified)
                    return (false, $"Scheduled task '{item.Name}' read-back verification failed.");

                item.IsStartupEnabled = nextEnable;
                item.HasJournalSnapshot = true;
                int killed = nextEnable ? 0 : TerminateMatchingProcess(item.ExecutablePath);
                return (true, nextEnable
                    ? $"Re-enabled Scheduled Task '{item.Name}'."
                    : $"Disabled Scheduled Task '{item.Name}' and terminated {killed} active process(es).");
            }
            catch (Exception ex)
            {
                return (false, $"Scheduled Task toggle failed for '{item.Name}': {ex.Message}");
            }
        }

        return (false, $"Unsupported startup scope for '{item.Name}'.");
    }

    public (bool Success, string Message) RestorePriorState(StartupItem item)
    {
        string jKey = GetJournalKey(item);
        if (!StartupApprovedCodec.TryPopJournalEntry(jKey, out var entry) || entry == null)
            return (false, $"No saved journal snapshot for '{item.Name}'.");

        try
        {
            var loc = GetApprovedLocation(item.SourceType);
            if (loc.HasValue)
            {
                var (hive, subKey) = loc.Value;
                if (string.IsNullOrEmpty(entry.PriorBlobBase64))
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                    using var key = baseKey.OpenSubKey(subKey, true);
                    key?.DeleteValue(item.Name, throwOnMissingValue: false);
                    item.IsStartupEnabled = true;
                }
                else
                {
                    byte[] raw = Convert.FromBase64String(entry.PriorBlobBase64);
                    SetStartupApprovedBlob(hive, subKey, item.Name, raw);
                    var (state, _) = StartupApprovedCodec.Decode(raw);
                    item.IsStartupEnabled = state != StartupApprovalState.Disabled;
                }
                item.HasJournalSnapshot = false;
                return (true, $"Restored verbatim prior StartupApproved state for '{item.Name}'.");
            }

            if (item.SourceType == StartupSourceType.ScheduledTask && entry.PriorTaskEnabled.HasValue)
            {
                bool ok = SetScheduledTaskEnabled(item.Name, entry.PriorTaskEnabled.Value);
                if (ok) item.IsStartupEnabled = entry.PriorTaskEnabled.Value;
                item.HasJournalSnapshot = false;
                return (ok, ok ? $"Restored Scheduled Task '{item.Name}'." : $"Failed restoring '{item.Name}'.");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Undo failed for '{item.Name}': {ex.Message}");
        }

        return (false, $"Unable to restore '{item.Name}'.");
    }

    public static async Task VerifyStartupSignaturesAsync(IEnumerable<StartupItem> items, CancellationToken ct)
    {
        var snapshot = items.ToList();
        await Task.Run(() =>
        {
            foreach (var item in snapshot)
            {
                if (ct.IsCancellationRequested) break;
                string path = item.ExecutablePath;
                if (string.IsNullOrWhiteSpace(path))
                {
                    item.SignatureBadge = "Unresolved";
                    continue;
                }

                if (IsMissingOnFixedLocalDrive(path))
                {
                    item.IsMissingTarget = true;
                    item.IsMicrosoftSigned = false;
                    item.SignatureBadge = "Missing Target";
                    continue;
                }

                if (!File.Exists(path))
                {
                    item.SignatureBadge = "Unresolved";
                    continue;
                }

                if (_sigCache.TryGetValue(path, out var cached))
                {
                    item.SignatureBadge = cached.Badge;
                    item.IsMicrosoftSigned = cached.IsMs;
                    continue;
                }

                SignatureStatus trust = TelemetryService.VerifyExecutableTrust(path);
                bool isVerified = trust is SignatureStatus.ValidEmbedded or SignatureStatus.ValidCatalog;
                bool isMs = false;
                if (isVerified)
                {
                    try
                    {
                        var fvi = FileVersionInfo.GetVersionInfo(path);
                        if (!string.IsNullOrEmpty(fvi.CompanyName) &&
                            fvi.CompanyName.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                        {
                            isMs = true;
                        }
                    }
                    catch { }
                }

                string badge = isMs ? "Microsoft Signed" : (isVerified ? trust.ToString() : "Unsigned");
                _sigCache[path] = (badge, isMs);
                item.SignatureBadge = badge;
                item.IsMicrosoftSigned = isMs;
            }
        }, ct);
    }

    public static bool IsMissingOnFixedLocalDrive(string path)
    {
        try
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathRooted(path))
                return false;
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            var di = new DriveInfo(root);
            if (di.DriveType != DriveType.Fixed) return false;
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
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

    private static void ScanRegistryKey(
        RegistryHive hive,
        RegistryView view,
        string subKeyPath,
        string approvedSubKeyPath,
        StartupSourceType sourceType,
        string label,
        List<StartupItem> items,
        Dictionary<string, int> runningProcesses,
        Dictionary<string, StartupJournalEntry> journal)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var key = baseKey.OpenSubKey(subKeyPath, writable: false);
            if (key == null) return;

            foreach (string valueName in key.GetValueNames())
            {
                string cmd = key.GetValue(valueName)?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(cmd)) continue;

                string exePath = ExtractExecutablePath(cmd);
                int? pid = FindMatchingPid(exePath, runningProcesses);
                bool approvedEnabled = ReadStartupApprovedEnabled(hive, valueName, approvedSubKeyPath);

                items.Add(new StartupItem
                {
                    Name = valueName,
                    Command = cmd,
                    ExecutablePath = exePath,
                    SourceType = sourceType,
                    SourceLabel = label,
                    IsRunning = pid.HasValue,
                    IsStartupEnabled = approvedEnabled,
                    HasJournalSnapshot = journal.ContainsKey($"{sourceType}:{valueName}"),
                    ActivePid = pid
                });
            }
        }
        catch { }
    }

    private static void ScanStartupFolder(
        string folderPath,
        RegistryHive hive,
        StartupSourceType sourceType,
        string label,
        List<StartupItem> items,
        Dictionary<string, int> runningProcesses,
        Dictionary<string, StartupJournalEntry> journal)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
            foreach (string file in Directory.GetFiles(folderPath))
            {
                if (file.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                string name = Path.GetFileName(file);
                int? pid = FindMatchingPid(file, runningProcesses);
                bool approvedEnabled = ReadStartupApprovedEnabled(hive, name, StartupApprovedFolderPath);

                items.Add(new StartupItem
                {
                    Name = name,
                    Command = file,
                    ExecutablePath = file,
                    SourceType = sourceType,
                    SourceLabel = label,
                    IsRunning = pid.HasValue,
                    IsStartupEnabled = approvedEnabled,
                    HasJournalSnapshot = journal.ContainsKey($"{sourceType}:{name}"),
                    ActivePid = pid
                });
            }
        }
        catch { }
    }

    private static void ScanScheduledTasks(
        List<StartupItem> items,
        Dictionary<string, int> runningProcesses,
        Dictionary<string, StartupJournalEntry> journal)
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
            EnumerateTaskFolder(rootFolder, items, runningProcesses, journal);
        }
        catch { }
        finally
        {
            ReleaseCom(rootFolder);
            ReleaseCom(service);
        }
    }

    private static void EnumerateTaskFolder(
        dynamic folder,
        List<StartupItem> items,
        Dictionary<string, int> runningProcesses,
        Dictionary<string, StartupJournalEntry> journal)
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
                    string xml = task.Xml;
                    if (!HasLogonOrBootTrigger(xml)) continue;
                    string exePath = ExtractCommandFromTaskXml(xml);
                    if (string.IsNullOrWhiteSpace(exePath)) continue;

                    bool enabled = (bool)task.Enabled;
                    string taskPath = task.Path;
                    int? pid = FindMatchingPid(exePath, runningProcesses);
                    items.Add(new StartupItem
                    {
                        Name = taskPath,
                        Command = exePath,
                        ExecutablePath = exePath,
                        SourceType = StartupSourceType.ScheduledTask,
                        SourceLabel = "Scheduled Task",
                        IsRunning = pid.HasValue,
                        IsStartupEnabled = enabled,
                        HasJournalSnapshot = journal.ContainsKey($"{StartupSourceType.ScheduledTask}:{taskPath}"),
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
                    EnumerateTaskFolder(sub, items, runningProcesses, journal);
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

    private static bool HasLogonOrBootTrigger(string xml)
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
            return doc.Descendants().Any(e => e.Name.LocalName is "LogonTrigger" or "BootTrigger");
        }
        catch { return false; }
    }

    private static bool SetScheduledTaskEnabled(string taskPath, bool enable)
    {
        dynamic? service = null;
        dynamic? rootFolder = null;
        dynamic? task = null;
        try
        {
            Type? type = Type.GetTypeFromProgID("Schedule.Service");
            if (type == null) return false;

            service = Activator.CreateInstance(type)!;
            service.Connect();
            rootFolder = service.GetFolder("\\");

            string normalized = taskPath.TrimStart('\\');
            task = rootFolder.GetTask(normalized);
            task.Enabled = enable;
            return (bool)task.Enabled == enable;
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
