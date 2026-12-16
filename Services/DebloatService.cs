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

    public List<DebloatFeature> GetFeatures()
    {
        return new List<DebloatFeature>
        {
            new()
            {
                Id = "telemetry",
                Title = "Windows Telemetry (DiagTrack)",
                Description = "Stops and disables Connected User Experiences and Telemetry service.",
                Category = "Privacy & Telemetry",
                IsDebloated = IsServiceDisabledOrMissing("DiagTrack")
            },
            new()
            {
                Id = "widgets",
                Title = "Windows 11 Widgets",
                Description = "Disables Taskbar Widgets policy and terminates Widgets.exe.",
                Category = "Desktop Shell",
                IsDebloated = IsRegistryDwordZero(@"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests")
            },
            new()
            {
                Id = "copilot_ai",
                Title = "Copilot / Recall / AI Services",
                Description = "Disables WSAIFabricSvc (when present), Windows Copilot, and Recall AI background analysis.",
                Category = "AI & Background",
                IsDebloated = IsServiceDisabledOrMissing("WSAIFabricSvc") &&
                              IsRegistryDwordOne(@"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot")
            },
            new()
            {
                Id = "xbox",
                Title = "Xbox Background Services",
                Description = "Disables XblAuthManager, XblGameSave, XboxNetApiSvc, and XboxGipSvc.",
                Category = "Gaming Services",
                IsDebloated = XboxServices.All(IsServiceDisabledOrMissing)
            },
            new()
            {
                Id = "taskbar_end_task",
                Title = "Taskbar Right-Click End Task",
                Description = "Enables Windows 11 Taskbar developer End Task option on right-click.",
                Category = "Desktop Shell",
                IsDebloated = IsHkcuDwordOne(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings", "TaskbarEndTask")
            },
            new()
            {
                Id = "start_ads",
                Title = "Disable Start Menu Ads / ConsumerFeatures",
                Description = "Disables Windows Consumer Features & suggested Start apps.",
                Category = "Privacy & Telemetry",
                IsDebloated = IsRegistryDwordOne(@"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures")
            },
            new()
            {
                Id = "do_p2p",
                Title = "Disable Delivery Optimization P2P",
                Description = "Sets Delivery Optimization DODownloadMode=0 (HTTP only, no P2P upload).",
                Category = "Network & Updates",
                IsDebloated = IsRegistryDwordZero(@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode")
            }
        };
    }

    public string SetFeatureState(string featureId, bool disableFeature)
    {
        return featureId switch
        {
            "telemetry" => ToggleTelemetry(disableFeature),
            "widgets" => ToggleWidgets(disableFeature),
            "copilot_ai" => ToggleCopilotAi(disableFeature),
            "xbox" => ToggleXbox(disableFeature),
            "taskbar_end_task" => ToggleTaskbarEndTask(disableFeature),
            "start_ads" => ToggleStartAds(disableFeature),
            "do_p2p" => ToggleDeliveryOptP2p(disableFeature),
            _ => "Unknown feature ID."
        };
    }

    public static (bool Success, string Message) CreateSystemRestorePoint(string description = "MemZero Pre-Debloat Restore Point")
    {
        try
        {
            var info = new Win32Api.RESTOREPOINTINFOW
            {
                dwEventType = 100, // BEGIN_SYSTEM_CHANGE
                dwRestorePtType = 12, // MODIFY_SETTINGS
                szDescription = description
            };
            bool ok = Win32Api.SRSetRestorePointW(ref info, out var status);
            return ok
                ? (true, $"Created System Restore Point (seq {status.llSequenceNumber}).")
                : (false, $"SRSetRestorePointW returned status {status.nStatus} (may require System Protection enabled).");
        }
        catch (Exception ex)
        {
            return (false, $"Restore Point failed: {ex.Message}");
        }
    }

    public List<string> ApplyProfile(string profileName)
    {
        var ids = profileName switch
        {
            "Minimal" => new[] { "telemetry", "start_ads" },
            "Balanced" => new[] { "telemetry", "widgets", "start_ads", "do_p2p", "taskbar_end_task" },
            "Aggressive" => new[] { "telemetry", "widgets", "copilot_ai", "xbox", "taskbar_end_task", "start_ads", "do_p2p" },
            _ => Array.Empty<string>()
        };
        var logs = new List<string>();
        foreach (string id in ids)
            logs.Add(SetFeatureState(id, true));
        return logs;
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
        if (disable)
        {
            BackupServiceStartType("DiagTrack");
            bool ok = SetServiceStartType("DiagTrack", Win32Api.SERVICE_DISABLED);
            StopService("DiagTrack");
            return ok
                ? "Telemetry (DiagTrack) stopped and disabled (backup saved)."
                : "Telemetry (DiagTrack) not present or access denied.";
        }
        else
        {
            uint orig = RestoreServiceStartType("DiagTrack", Win32Api.SERVICE_AUTO_START);
            SetServiceStartType("DiagTrack", orig);
            StartService("DiagTrack");
            return "Telemetry (DiagTrack) restored to original state.";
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

    private void BackupRegistryValue(string path, string name)
    {
        string key = $"{path}\\{name}";
        using var reg = Registry.LocalMachine.OpenSubKey(path, false);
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

    private void RestoreRegistryValue(RegistryKey root, string path, string name)
    {
        string key = $"{path}\\{name}";
        using var reg = root.OpenSubKey(path, true);
        if (reg == null) return;

        if (_configService.BackupState.RegistryOriginalValues.TryGetValue(key, out var entry) && entry != null)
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
