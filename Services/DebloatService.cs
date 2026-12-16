using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using MemZero.Models;
using MemZero.Native;
using Microsoft.Win32;

namespace MemZero.Services;

public class DebloatService
{
    private readonly ConfigService _configService;

    private static readonly string[] XboxServices =
    {
        "XblAuthManager",
        "XblGameSave",
        "XboxNetApiSvc",
        "XboxGipSvc"
    };

    public DebloatService(ConfigService configService)
    {
        _configService = configService;
    }

    public sealed record DebloatPolicySpec(string Id, string Hive, string Path, string ValueName, int ApplyValue);

    public static readonly DebloatPolicySpec[] Win11PolicyCatalog =
    {
        new("recall_ai", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "AllowRecallEnablement", 0),
        new("recall_ai", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
        new("recall_ai", "HKCU", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1),
        new("click_to_do", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo", 1),
        new("paint_cocreator", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableCocreator", 1),
        new("telemetry", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
        new("consumer_apps", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
        new("do_p2p", "HKLM", @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
        new("start_ads", "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations", 0),
        new("taskbar_end_task", "HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask", 1),
        new("widgets", "HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0)
    };

    public List<DebloatFeature> GetFeatures()
    {
        return new List<DebloatFeature>
        {
            new()
            {
                Id = "recall_ai",
                Title = "Disable Windows Recall & Snapshots",
                Description = "Sets WindowsAI AllowRecallEnablement=0 and DisableAIDataAnalysis=1 (HKLM & HKCU).",
                Category = "Essential Privacy",
                IsDebloated = IsRegistryDwordZero(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "AllowRecallEnablement") &&
                              IsRegistryDwordOne(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis")
            },
            new()
            {
                Id = "click_to_do",
                Title = "Disable Click to Do Screen Analysis",
                Description = "Sets WindowsAI Policy CSP DisableClickToDo=1 (Windows 11 24H2/25H2).",
                Category = "Privacy & AI",
                IsDebloated = IsRegistryDwordOne(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableClickToDo")
            },
            new()
            {
                Id = "paint_cocreator",
                Title = "Disable Paint Cocreator (Advanced)",
                Description = "Sets WindowsAI DisableCocreator=1 policy.",
                Category = "AI & Background",
                IsDebloated = IsRegistryDwordOne(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableCocreator")
            },
            new()
            {
                Id = "telemetry",
                Title = "Diagnostic Telemetry Minimum (AllowTelemetry=0 + DiagTrack)",
                Description = "Sets AllowTelemetry=0 policy and disables DiagTrack service.",
                Category = "Essential Privacy",
                IsDebloated = IsServiceDisabledOrMissing("DiagTrack") &&
                              IsRegistryDwordZero(@"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry")
            },
            new()
            {
                Id = "consumer_apps",
                Title = "Block Promoted Consumer Apps",
                Description = "Sets CloudContent DisableWindowsConsumerFeatures=1.",
                Category = "Essential Debloat",
                IsDebloated = IsRegistryDwordOne(@"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures")
            },
            new()
            {
                Id = "do_p2p",
                Title = "Disable Delivery Optimization P2P",
                Description = "Sets DeliveryOptimization DODownloadMode=0 (HTTP only, no P2P upload).",
                Category = "Essential Network",
                IsDebloated = IsRegistryDwordZero(@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode")
            },
            new()
            {
                Id = "start_ads",
                Title = "Disable Start Menu Recommendations",
                Description = "Sets Explorer\\Advanced Start_IrisRecommendations=0.",
                Category = "UX Polish",
                IsDebloated = IsHkcuDwordZero(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Start_IrisRecommendations")
            },
            new()
            {
                Id = "taskbar_end_task",
                Title = "Enable Taskbar Right-Click End Task",
                Description = "Sets TaskbarDeveloperSettings TaskbarEndTask=1.",
                Category = "UX Polish",
                IsDebloated = IsHkcuDwordOne(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask")
            },
            new()
            {
                Id = "widgets",
                Title = "Disable Widgets / News & Interests",
                Description = "Sets Dsh AllowNewsAndInterests=0 policy and terminates Widgets.exe.",
                Category = "UX Debloat",
                IsDebloated = IsRegistryDwordZero(@"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests")
            },
            new()
            {
                Id = "xbox",
                Title = "Xbox Background Services (Advanced)",
                Description = "Disables XblAuthManager, XblGameSave, XboxNetApiSvc, and XboxGipSvc.",
                Category = "Gaming Services",
                IsDebloated = XboxServices.All(IsServiceDisabledOrMissing)
            }
        };
    }

    public string SetFeatureState(string featureId, bool disableFeature)
    {
        return featureId switch
        {
            "recall_ai" => TogglePolicyGroup("recall_ai", "Windows Recall & AI Data Analysis", disableFeature),
            "click_to_do" => TogglePolicyGroup("click_to_do", "Click to Do Screen Analysis", disableFeature),
            "paint_cocreator" => TogglePolicyGroup("paint_cocreator", "Paint Cocreator", disableFeature),
            "telemetry" => ToggleTelemetry(disableFeature),
            "consumer_apps" => TogglePolicyGroup("consumer_apps", "Promoted Consumer Apps", disableFeature),
            "do_p2p" => TogglePolicyGroup("do_p2p", "Delivery Optimization P2P", disableFeature),
            "start_ads" => TogglePolicyGroup("start_ads", "Start Menu Recommendations", disableFeature),
            "taskbar_end_task" => TogglePolicyGroup("taskbar_end_task", "Taskbar Right-Click End Task", disableFeature),
            "widgets" => ToggleWidgets(disableFeature),
            "xbox" => ToggleXbox(disableFeature),
            _ => "Unknown feature ID."
        };
    }

    public static (bool Success, string Message) CreateSystemRestorePoint(string description = "MemZero Pre-Debloat Restore Point")
    {
        const string srKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
        const string freqName = "SystemRestorePointCreationFrequency";
        bool hadPrior = false;
        object? priorVal = null;

        try
        {
            try
            {
                using var srKey = Registry.LocalMachine.OpenSubKey(srKeyPath, writable: true);
                if (srKey != null)
                {
                    priorVal = srKey.GetValue(freqName);
                    hadPrior = priorVal != null;
                    srKey.SetValue(freqName, 0, RegistryValueKind.DWord);
                }
            }
            catch { }

            var info = new Win32Api.RESTOREPOINTINFOW
            {
                dwEventType = 100, // BEGIN_SYSTEM_CHANGE
                dwRestorePtType = 12, // MODIFY_SETTINGS
                szDescription = description
            };
            bool ok = Win32Api.SRSetRestorePointW(ref info, out var status);
            return ok && status.nStatus == 0
                ? (true, $"Created System Restore Point (seq {status.llSequenceNumber}).")
                : (false, $"SRSetRestorePointW returned status {status.nStatus} (may require elevation & System Protection enabled).");
        }
        catch (Exception ex)
        {
            return (false, $"Restore Point failed: {ex.Message}");
        }
        finally
        {
            try
            {
                using var srKey = Registry.LocalMachine.OpenSubKey(srKeyPath, writable: true);
                if (srKey != null)
                {
                    if (hadPrior && priorVal != null)
                        srKey.SetValue(freqName, priorVal, RegistryValueKind.DWord);
                    else
                        srKey.DeleteValue(freqName, throwOnMissingValue: false);
                }
            }
            catch { }
        }
    }

    public List<string> ApplyProfile(string profileName)
    {
        var ids = profileName switch
        {
            "Minimal" => new[] { "telemetry", "consumer_apps", "recall_ai" },
            "Balanced" => new[] { "telemetry", "recall_ai", "click_to_do", "consumer_apps", "do_p2p", "start_ads", "taskbar_end_task", "widgets" },
            "Aggressive" => new[] { "telemetry", "recall_ai", "click_to_do", "paint_cocreator", "consumer_apps", "do_p2p", "start_ads", "taskbar_end_task", "widgets", "xbox" },
            _ => Array.Empty<string>()
        };
        var logs = new List<string>();
        foreach (string id in ids)
            logs.Add(SetFeatureState(id, true));
        return logs;
    }

    private string TogglePolicyGroup(string featureId, string label, bool apply)
    {
        var specs = Win11PolicyCatalog.Where(s => s.Id == featureId).ToList();
        foreach (var s in specs)
        {
            var root = s.Hive == "HKCU" ? Registry.CurrentUser : Registry.LocalMachine;
            if (apply)
            {
                BackupRegistryValue(root, s.Path, s.ValueName);
                SetRegistryDword(root, s.Path, s.ValueName, s.ApplyValue);
            }
            else
            {
                RestoreRegistryValue(root, s.Path, s.ValueName);
            }
        }
        return apply ? $"{label} policy applied (backup saved)." : $"{label} restored to prior state.";
    }

    public string ExportProfileJson()
    {
        var dict = GetFeatures().ToDictionary(f => f.Id, f => f.IsDebloated);
        return JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true });
    }

    public Dictionary<string, bool>? ParseProfileJson(string json)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, bool>>(json); }
        catch { return null; }
    }

    private string ToggleTelemetry(bool disable)
    {
        const string dcPath = @"SOFTWARE\Policies\Microsoft\Windows\DataCollection";
        if (disable)
        {
            BackupRegistryValue(Registry.LocalMachine, dcPath, "AllowTelemetry");
            SetRegistryDword(Registry.LocalMachine, dcPath, "AllowTelemetry", 0);
            BackupServiceStartType("DiagTrack");
            bool ok = SetServiceStartType("DiagTrack", Win32Api.SERVICE_DISABLED);
            StopService("DiagTrack");
            return ok
                ? "Telemetry (AllowTelemetry=0 & DiagTrack) disabled (backup saved)."
                : "AllowTelemetry=0 applied; DiagTrack not present or access denied.";
        }
        else
        {
            RestoreRegistryValue(Registry.LocalMachine, dcPath, "AllowTelemetry");
            uint orig = RestoreServiceStartType("DiagTrack", Win32Api.SERVICE_AUTO_START);
            SetServiceStartType("DiagTrack", orig);
            StartService("DiagTrack");
            return "Telemetry (AllowTelemetry & DiagTrack) restored to original state.";
        }
    }

    private string ToggleWidgets(bool disable)
    {
        const string keyPath = @"SOFTWARE\Policies\Microsoft\Dsh";
        if (disable)
        {
            BackupRegistryValue(keyPath, "AllowNewsAndInterests");
            SetRegistryDword(Registry.LocalMachine, keyPath, "AllowNewsAndInterests", 0);
            KillByName("Widgets");
            KillByName("WidgetService");
            return "Windows Widgets disabled via policy and active processes terminated.";
        }
        else
        {
            RestoreRegistryValue(Registry.LocalMachine, keyPath, "AllowNewsAndInterests");
            return "Windows Widgets policy restored.";
        }
    }

    private string ToggleCopilotAi(bool disable)
    {
        const string copilotKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot";
        const string recallKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI";

        if (disable)
        {
            bool hasService = GetServiceStartType("WSAIFabricSvc") != null;
            if (hasService)
            {
                BackupServiceStartType("WSAIFabricSvc");
                SetServiceStartType("WSAIFabricSvc", Win32Api.SERVICE_DISABLED);
                StopService("WSAIFabricSvc");
            }

            BackupRegistryValue(copilotKey, "TurnOffWindowsCopilot");
            SetRegistryDword(Registry.LocalMachine, copilotKey, "TurnOffWindowsCopilot", 1);

            BackupRegistryValue(recallKey, "DisableAIDataAnalysis");
            SetRegistryDword(Registry.LocalMachine, recallKey, "DisableAIDataAnalysis", 1);

            return hasService
                ? "Copilot, Recall, and WSAIFabricSvc disabled (backup saved)."
                : "Copilot and Recall policies disabled (WSAIFabricSvc not present on this build).";
        }
        else
        {
            if (GetServiceStartType("WSAIFabricSvc") != null)
            {
                uint orig = RestoreServiceStartType("WSAIFabricSvc", Win32Api.SERVICE_DEMAND_START);
                SetServiceStartType("WSAIFabricSvc", orig);
            }
            RestoreRegistryValue(Registry.LocalMachine, copilotKey, "TurnOffWindowsCopilot");
            RestoreRegistryValue(Registry.LocalMachine, recallKey, "DisableAIDataAnalysis");
            return "Copilot / AI services restored to original configuration.";
        }
    }

    private string ToggleXbox(bool disable)
    {
        if (disable)
        {
            int count = 0;
            foreach (string svc in XboxServices)
            {
                if (GetServiceStartType(svc) == null) continue;
                BackupServiceStartType(svc);
                if (SetServiceStartType(svc, Win32Api.SERVICE_DISABLED)) count++;
                StopService(svc);
            }
            return $"Disabled {count} Xbox background service(s) (backup saved).";
        }
        else
        {
            foreach (string svc in XboxServices)
            {
                if (GetServiceStartType(svc) == null) continue;
                uint orig = RestoreServiceStartType(svc, Win32Api.SERVICE_DEMAND_START);
                SetServiceStartType(svc, orig);
            }
            return "Xbox background services restored to original start types.";
        }
    }

    private void BackupServiceStartType(string serviceName)
    {
        uint? current = GetServiceStartType(serviceName);
        if (!current.HasValue) return;

        _configService.WithBackupLock(state =>
        {
            if (!state.ServiceOriginalStartTypes.ContainsKey(serviceName))
                state.ServiceOriginalStartTypes[serviceName] = current.Value;
        });
    }

    private uint RestoreServiceStartType(string serviceName, uint fallback)
    {
        if (_configService.BackupState.ServiceOriginalStartTypes.TryGetValue(serviceName, out uint orig) &&
            orig is Win32Api.SERVICE_AUTO_START or Win32Api.SERVICE_DEMAND_START or Win32Api.SERVICE_DISABLED)
        {
            return orig;
        }
        return fallback;
    }

    private void BackupRegistryValue(RegistryKey root, string path, string name)
    {
        string key = $"{root.Name}\\{path}\\{name}";
        using var reg = root.OpenSubKey(path, false);
        object? raw = reg?.GetValue(name);
        RegistryBackupValue? entry = raw switch
        {
            int i => new RegistryBackupValue((int)RegistryValueKind.DWord, i, null),
            string s => new RegistryBackupValue((int)RegistryValueKind.String, null, s),
            _ => null
        };

        _configService.WithBackupLock(state =>
        {
            if (!state.RegistryOriginalValues.ContainsKey(key))
                state.RegistryOriginalValues[key] = entry;
        });
    }

    private void BackupRegistryValue(string path, string name) => BackupRegistryValue(Registry.LocalMachine, path, name);

    private void RestoreRegistryValue(RegistryKey root, string path, string name)
    {
        string key = $"{root.Name}\\{path}\\{name}";
        string legacyKey = $"{path}\\{name}";
        using var reg = root.OpenSubKey(path, true);
        if (reg == null) return;

        if ((_configService.BackupState.RegistryOriginalValues.TryGetValue(key, out var entry) ||
             _configService.BackupState.RegistryOriginalValues.TryGetValue(legacyKey, out entry)) && entry != null)
        {
            if (entry.DwordValue.HasValue)
                reg.SetValue(name, entry.DwordValue.Value, RegistryValueKind.DWord);
            else if (entry.StringValue != null)
                reg.SetValue(name, entry.StringValue, RegistryValueKind.String);
        }
        else
        {
            reg.DeleteValue(name, false);
        }
    }

    private static bool IsServiceDisabledOrMissing(string serviceName)
    {
        uint? startType = GetServiceStartType(serviceName);
        return startType == null || startType == Win32Api.SERVICE_DISABLED;
    }

    private static uint? GetServiceStartType(string serviceName)
    {
        IntPtr scm = Win32Api.OpenSCManager(null, null, Win32Api.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return null;
        try
        {
            IntPtr svc = Win32Api.OpenService(scm, serviceName, Win32Api.SERVICE_QUERY_CONFIG);
            if (svc == IntPtr.Zero) return null;
            try
            {
                Win32Api.QueryServiceConfig(svc, IntPtr.Zero, 0, out uint needed);
                if (needed == 0) return null;
                IntPtr buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (Win32Api.QueryServiceConfig(svc, buffer, needed, out _))
                    {
                        var cfg = Marshal.PtrToStructure<Win32Api.QUERY_SERVICE_CONFIG>(buffer);
                        return cfg.dwStartType;
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { Win32Api.CloseServiceHandle(svc); }
        }
        finally { Win32Api.CloseServiceHandle(scm); }
        return null;
    }

    private static bool SetServiceStartType(string serviceName, uint startType)
    {
        IntPtr scm = Win32Api.OpenSCManager(null, null, Win32Api.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = Win32Api.OpenService(scm, serviceName, Win32Api.SERVICE_CHANGE_CONFIG);
            if (svc == IntPtr.Zero) return false;
            try
            {
                return Win32Api.ChangeServiceConfig(svc, Win32Api.SERVICE_NO_CHANGE, startType,
                    Win32Api.SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null);
            }
            finally { Win32Api.CloseServiceHandle(svc); }
        }
        finally { Win32Api.CloseServiceHandle(scm); }
    }

    private static void StopService(string serviceName)
    {
        IntPtr scm = Win32Api.OpenSCManager(null, null, Win32Api.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return;
        try
        {
            IntPtr svc = Win32Api.OpenService(scm, serviceName, Win32Api.SERVICE_STOP | Win32Api.SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return;
            try
            {
                Win32Api.ControlService(svc, Win32Api.SERVICE_CONTROL_STOP, out _);
            }
            finally { Win32Api.CloseServiceHandle(svc); }
        }
        finally { Win32Api.CloseServiceHandle(scm); }
    }

    private static void StartService(string serviceName)
    {
        IntPtr scm = Win32Api.OpenSCManager(null, null, Win32Api.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return;
        try
        {
            IntPtr svc = Win32Api.OpenService(scm, serviceName, Win32Api.SERVICE_START);
            if (svc == IntPtr.Zero) return;
            try
            {
                Win32Api.StartService(svc, 0, null);
            }
            finally { Win32Api.CloseServiceHandle(svc); }
        }
        finally { Win32Api.CloseServiceHandle(scm); }
    }

    private static void SetRegistryDword(RegistryKey root, string path, string name, int value)
    {
        using var key = root.CreateSubKey(path, true);
        key?.SetValue(name, value, RegistryValueKind.DWord);
    }

    private string ToggleTaskbarEndTask(bool enable)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, true);
        key?.SetValue("TaskbarEndTask", enable ? 1 : 0, RegistryValueKind.DWord);
        return enable ? "Enabled Taskbar Right-Click End Task." : "Disabled Taskbar Right-Click End Task.";
    }

    private string ToggleStartAds(bool disable)
    {
        const string path = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";
        if (disable)
        {
            BackupRegistryValue(path, "DisableWindowsConsumerFeatures");
            SetRegistryDword(Registry.LocalMachine, path, "DisableWindowsConsumerFeatures", 1);
            return "Disabled Start Menu Ads / ConsumerFeatures (backup saved).";
        }
        RestoreRegistryValue(Registry.LocalMachine, path, "DisableWindowsConsumerFeatures");
        return "Restored Start Menu ConsumerFeatures.";
    }

    private string ToggleDeliveryOptP2p(bool disable)
    {
        const string path = @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization";
        if (disable)
        {
            BackupRegistryValue(path, "DODownloadMode");
            SetRegistryDword(Registry.LocalMachine, path, "DODownloadMode", 0);
            return "Disabled Delivery Optimization P2P (DODownloadMode=0, backup saved).";
        }
        RestoreRegistryValue(Registry.LocalMachine, path, "DODownloadMode");
        return "Restored Delivery Optimization P2P.";
    }

    private static bool IsHkcuDwordZero(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path, false);
        return key?.GetValue(name) is int val && val == 0;
    }

    private static bool IsHkcuDwordOne(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path, false);
        return key?.GetValue(name) is int val && val == 1;
    }

    private static bool IsRegistryDwordZero(string path, string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path, false);
        return key?.GetValue(name) is int val && val == 0;
    }

    private static bool IsRegistryDwordOne(string path, string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path, false);
        return key?.GetValue(name) is int val && val == 1;
    }

    private void KillByName(string processName)
    {
        foreach (var p in Process.GetProcessesByName(processName))
        {
            try
            {
                if (!MemoryOptimizerService.IsProtectedProcess(p.ProcessName, p.Id) &&
                    !_configService.IsExcluded(p.ProcessName))
                {
                    p.Kill(false);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }
}
