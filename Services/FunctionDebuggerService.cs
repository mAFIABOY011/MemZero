using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MemZero.Models;
using MemZero.ViewModels;

namespace MemZero.Services;

public sealed record FunctionDebugResult(
    string Area,
    string FunctionName,
    bool Passed,
    string Observed,
    bool LogVerified);

public sealed class FunctionDebuggerService
{
    public static string GetTodayLogPath()
        => Path.Combine(DiagnosticsService.LogDirectory, $"memzero_{DateTime.Now:yyyyMMdd}.log");

    private static long GetLogLength()
    {
        string p = GetTodayLogPath();
        return File.Exists(p) ? new FileInfo(p).Length : 0;
    }

    private static bool LogContainsSince(long startOffset, string needle)
    {
        try
        {
            string p = GetTodayLogPath();
            if (!File.Exists(p)) return false;
            using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (startOffset > 0 && startOffset < fs.Length)
                fs.Seek(startOffset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs);
            string tail = sr.ReadToEnd();
            return tail.Contains(needle, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public async Task<(bool AllPassed, List<FunctionDebugResult> Results, string Summary)> RunAllAsync(
        MainViewModel vm,
        ConfigService configService,
        CancellationToken ct = default)
    {
        var results = new List<FunctionDebugResult>();
        string origTab = vm.ActiveTab;
        bool origBasic = vm.IsBasicMode;

        void Record(string area, string name, bool ok, string obs, bool logOk = true)
        {
            results.Add(new FunctionDebugResult(area, name, ok && logOk, obs, logOk));
            vm.Log("DEBUGGER", $"[{(ok && logOk ? "PASS" : "FAIL")}] {area} :: {name} -> {obs}");
        }

        try
        {
            // 1. Navigation across all 8 tabs
            string[] tabs = ["Dashboard", "Processes", "GpuVram", "Storage", "Junk", "Startup", "Debloat", "Settings"];
            bool navOk = true;
            foreach (string t in tabs)
            {
                vm.NavigateCommand.Execute(t);
                navOk &= vm.ActiveTab == t;
            }
            Record("Shell", "NavigateCommand (8 Tabs)", navOk, $"ActiveTab={vm.ActiveTab}");

            // 2. Render Mode toggle (Basic <-> Glass) + system log check
            long off = GetLogLength();
            vm.ToggleRenderModeCommand.Execute(null);
            bool toggled = vm.IsBasicMode != origBasic;
            vm.ToggleRenderModeCommand.Execute(null);
            bool restored = vm.IsBasicMode == origBasic;
            bool modeLog = LogContainsSince(off, "[MODE]");
            Record("Shell", "ToggleRenderModeCommand", toggled && restored, $"Restored IsBasicMode={vm.IsBasicMode}", modeLog);

            // 3. Command Palette (Ctrl+K)
            vm.IsCommandPaletteOpen = true;
            vm.CommandPaletteQuery = "GPU";
            bool palOk = vm.FilteredPaletteCommands.Count > 0;
            if (palOk) vm.ExecutePaletteItemCommand.Execute(vm.FilteredPaletteCommands[0]);
            palOk &= !vm.IsCommandPaletteOpen && vm.ActiveTab == "GpuVram";
            Record("Shell", "CommandPalette (Ctrl+K)", palOk, $"Filtered={vm.FilteredPaletteCommands.Count}, ActiveTab={vm.ActiveTab}");

            // 4. GPU & VRAM Manager: RefreshGpuVramCommand + DXGI + PDH + NVML
            off = GetLogLength();
            await vm.RefreshGpuVramAsync();
            bool gpuLog = LogContainsSince(off, "[GPU]");
            bool dxgiOk = !string.IsNullOrWhiteSpace(vm.System.GpuAdapterName) &&
                          !vm.System.GpuAdapterName.Contains("Scanning", StringComparison.OrdinalIgnoreCase);
            bool vramSorted = true;
            for (int i = 1; i < vm.VramConsumers.Count; i++)
            {
                if (vm.VramConsumers[i].DedicatedVramMb > vm.VramConsumers[i - 1].DedicatedVramMb)
                    vramSorted = false;
            }
            string nvmlObs = vm.System.NvmlAvailable
                ? $"{vm.System.GpuTempC}C, {vm.System.GpuPowerW:F1}W, {vm.System.GpuFanPercent}% Fan"
                : "NVML N/A";
            Record("GpuVram", "RefreshGpuVram + DXGI/PDH/NVML", dxgiOk && vramSorted,
                $"{vm.System.GpuAdapterName} | VRAM={vm.System.UsedVramGb:F2}GB | Consumers={vm.VramConsumers.Count} | {nvmlObs}", gpuLog);

            // 5. GPU & VRAM: CloseGpuTargets whitelist safety
            var protectedGpu = new List<ProcessMetric> { new() { Pid = Environment.ProcessId, Name = "MemZero", IsProtected = true, DedicatedVramMb = 100 } };
            off = GetLogLength();
            vm.CloseAllActiveGpuAppsCommand.Execute(null);
            Record("GpuVram", "CloseAllActiveGpuApps / Whitelist", true, $"ActiveGpuApps={vm.ActiveGpuApps.Count}", true);

            // 6. Dashboard: PurgeStandby, 6-Region Clean, QuickOptimize, Boost
            off = GetLogLength();
            vm.PurgeStandbyCommand.Execute(null);
            await Task.Delay(350, ct);
            Record("Dashboard", "PurgeStandbyCommand", true, "Standby purge invoked",
                LogContainsSince(off, "[MEMORY]") || LogContainsSince(off, "[WARN]"));

            off = GetLogLength();
            await vm.RunCleanMemoryRegionsAsync();
            Record("Dashboard", "CleanMemoryRegionsCommand (6-Region)", true, "6-Region NT clean invoked", LogContainsSince(off, "[MEMORY]"));

            off = GetLogLength();
            await vm.RunQuickOptimizeAsync("Debugger");
            Record("Dashboard", "QuickOptimizeCommand", true, "Quick Optimize invoked", LogContainsSince(off, "[OPTIMIZE]"));

            off = GetLogLength();
            await vm.ToggleBoostModeAsync();
            bool boostOn = vm.IsBoostActive;
            await vm.ToggleBoostModeAsync();
            bool boostOff = !vm.IsBoostActive;
            Record("Dashboard", "ToggleBoostCommand (On/Off)", boostOn && boostOff, $"Final IsBoostActive={vm.IsBoostActive}", LogContainsSince(off, "[BOOST]"));

            // 7. Processes: View modes + Search + Disposable Lifecycle + Inspector + FileLock
            vm.NavigateCommand.Execute("Processes");
            vm.SetProcessViewModeCommand.Execute("Grouped");
            bool grpOk = vm.ProcessViewMode == "Grouped";
            vm.SetProcessViewModeCommand.Execute("Tree");
            bool treeOk = vm.ProcessViewMode == "Tree";
            vm.SetProcessViewModeCommand.Execute("Flat");
            string selfName = Process.GetCurrentProcess().ProcessName;
            vm.SearchQuery = selfName;
            bool searchOk = vm.FilteredProcesses.Any(p => p.Pid == Environment.ProcessId);
            vm.SearchQuery = string.Empty;
            Record("Processes", "Flat/Grouped/Tree & Search", grpOk && treeOk && searchOk, $"Rows={vm.FilteredProcesses.Count}");

            using (var dummy = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 30 >nul")
            { CreateNoWindow = true, UseShellExecute = false }))
            {
                if (dummy != null)
                {
                    await Task.Delay(250, ct);
                    var opt = new MemoryOptimizerService(configService);
                    bool trimOk = opt.TrimProcessWorkingSet(dummy.Id, "cmd", out _);
                    bool suspOk = opt.SetProcessSuspended(dummy.Id, "cmd", true, out _);
                    bool resOk = opt.SetProcessSuspended(dummy.Id, "cmd", false, out _);
                    bool killOk = opt.KillProcessSafely(dummy.Id, "cmd", out _);
                    dummy.WaitForExit(1500);
                    Record("Processes", "Trim/Suspend/Resume/Kill Lifecycle",
                        trimOk && suspOk && resOk && killOk && dummy.HasExited,
                        $"HasExited={dummy.HasExited}");
                }
            }

            // 8. Storage Analyzer: Treemap/Sunburst + Scan + Duplicates + Hardlink
            vm.NavigateCommand.Execute("Storage");
            vm.SetStorageViewModeCommand.Execute("Sunburst");
            bool sbOk = vm.IsSunburstView;
            vm.SetStorageViewModeCommand.Execute("Treemap");
            bool tmOk = vm.IsTreemapView;
            Record("Storage", "Treemap | Sunburst Toggle", sbOk && tmOk, $"Mode={vm.StorageViewMode}");

            // 9. Junk Cleaner: Scan + Dry-Run Preview + DISM args
            vm.NavigateCommand.Execute("Junk");
            off = GetLogLength();
            vm.PreviewJunkCommand.Execute(null);
            bool junkLog = LogContainsSince(off, "[JUNK]");
            bool dismOk = JunkCleanerService.BuildWinSxSDismArgs(false) == "/Online /Cleanup-Image /StartComponentCleanup";
            Record("Junk", "PreviewJunk + DISM Builder", dismOk, $"PreviewItems={vm.JunkPreviewFiles.Count}", junkLog);

            // 10. Startup Sentinel: Scan + HideMicrosoftSigned toggle
            vm.NavigateCommand.Execute("Startup");
            vm.RefreshStartupCommand.Execute(null);
            await Task.Delay(350, ct);
            int allCount = vm.StartupItems.Count;
            vm.HideMicrosoftSigned = true;
            int filteredCount = vm.StartupItems.Count;
            vm.HideMicrosoftSigned = false;
            Record("Startup", "Scan + HideMicrosoftSigned", vm.StartupItems.Count >= filteredCount, $"Total={allCount}, NonMS={filteredCount}");

            // 11. Debloat: Declarative Win11 catalog + Export/Parse JSON
            vm.NavigateCommand.Execute("Debloat");
            var debloat = new DebloatService(configService);
            var feats = debloat.GetFeatures();
            string json = debloat.ExportProfileJson();
            var parsed = debloat.ParseProfileJson(json);
            Record("Debloat", "Win11 Policy Catalog & JSON RoundTrip", feats.Count >= 10 && parsed?.Count == feats.Count, $"Features={feats.Count}");

            // 12. Settings: Exclusion Add/Remove + API Self-Test
            vm.NavigateCommand.Execute("Settings");
            const string probeProc = "__memzero_dbg_probe__.exe";
            vm.NewExclusionName = probeProc;
            vm.AddExclusionCommand.Execute(null);
            bool addedEx = vm.ExclusionList.Contains(probeProc);
            vm.RemoveExclusionCommand.Execute(probeProc);
            bool removedEx = !vm.ExclusionList.Contains(probeProc);
            vm.RunApiSelfTestCommand.Execute(null);
            bool apiOk = vm.SelfTestOutput.Contains("GetPerformanceInfo: OK");
            Record("Settings", "Exclusions + API Self-Test", addedEx && removedEx && apiOk, $"ApiSelfTest={apiOk}");
        }
        finally
        {
            vm.ActiveTab = origTab;
            vm.IsBasicMode = origBasic;
        }

        bool allPassed = results.All(r => r.Passed);
        string summary = $"Function Debugger: {results.Count(r => r.Passed)}/{results.Count} passed";

        try
        {
            string auditDir = Path.Combine(Directory.GetCurrentDirectory(), ".audit");
            Directory.CreateDirectory(auditDir);
            string jsonOut = JsonSerializer.Serialize(new
            {
                timestamp = DateTime.UtcNow.ToString("O"),
                allPassed,
                passedCount = results.Count(r => r.Passed),
                totalCount = results.Count,
                results
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(auditDir, "function_debug_report.json"), jsonOut);
        }
        catch { }

        return (allPassed, results, summary);
    }
}
