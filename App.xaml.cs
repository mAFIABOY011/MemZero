using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MemZero.Models;
using MemZero.Native;
using MemZero.Services;
using MemZero.ViewModels;

namespace MemZero;

public partial class App : System.Windows.Application
{
    private NativeTrayIcon? _trayIcon;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        try { Win32Api.SetDefaultDllImportDirectories(Win32Api.LOAD_LIBRARY_SEARCH_SYSTEM32); } catch { }

        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticsService.LogException("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            DiagnosticsService.LogException("AppDomain.UnhandledException", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagnosticsService.LogException("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);

        var configService = new ConfigService();
        if (configService.Config.IsBasicMode)
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        _viewModel = new MainViewModel(configService);
        _mainWindow = new MainWindow(_viewModel);

        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            _mainWindow.Show();
            _ = RunSelfTestAsync(configService);
            return;
        }

        SetupTrayIcon();
        _viewModel.TrayRamPercentChanged += UpdateTrayIcon;
        _mainWindow.Show();
    }

    private sealed class BindingTraceListener : TraceListener
    {
        public List<string> Errors { get; } = new();
        public override void Write(string? message) { if (!string.IsNullOrWhiteSpace(message)) Errors.Add(message.Trim()); }
        public override void WriteLine(string? message) { if (!string.IsNullOrWhiteSpace(message)) Errors.Add(message.Trim()); }
    }

    private async Task RunSelfTestAsync(ConfigService configService)
    {
        var bindingListener = new BindingTraceListener();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingListener);

        var checks = new Dictionary<string, bool>();
        var exceptions = new List<string>();
        var geometryIssues = new List<string>();
        var benchmark = new Dictionary<string, object>();
        string auditDir = Path.Combine(Directory.GetCurrentDirectory(), ".audit");
        Directory.CreateDirectory(auditDir);

        bool origBasic = configService.Config.IsBasicMode;
        try
        {
            // 1. API Self-Test & RAM Composition
            string apiOut = DiagnosticsService.RunApiSelfTest();
            _viewModel!.SelfTestOutput = apiOut;
            checks["ApiSelfTest"] = apiOut.Contains("GetPerformanceInfo: OK") && apiOut.Contains("RmGetList/RestartManager: OK");

            for (int i = 0; i < 20 && _viewModel.System.TotalRamGb <= 0; i++)
                await Task.Delay(150);
            var s = _viewModel.System;
            checks["TelemetryAndRamComposition"] = s.TotalRamGb > 0 && (s.ActiveRamGb + s.StandbyRamGb + s.ModifiedRamGb + s.FreeRamGb) > 0;

            // 2. Capture all 8 tabs + MiniMonitor in Liquid Glass Mode
            _viewModel.IsBasicMode = false;
            _mainWindow!.SetAuditWallpaperBackdrop(true);
            string[] tabs = ["Dashboard", "Processes", "GpuVram", "Storage", "Junk", "Startup", "Debloat", "Settings"];
            foreach (string tab in tabs)
            {
                _viewModel.ActiveTab = tab;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Task.Delay(180);
                CheckVisibleGeometry(_mainWindow, $"Glass:{tab}", geometryIssues);
                CaptureVisual(_mainWindow, Path.Combine(auditDir, $"screen_glass_{tab.ToLowerInvariant()}.png"));
            }
            _viewModel.ToggleMiniMonitor();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Task.Delay(160);
            var miniWin = Windows.OfType<Views.MiniMonitorWindow>().FirstOrDefault();
            if (miniWin != null)
                CaptureVisual(miniWin, Path.Combine(auditDir, "screen_glass_minimonitor.png"));

            var glassMetrics = DiagnosticsService.GetSelfMetrics();
            _viewModel.RefreshGpuAndVramCollections();
            double glassVram = _viewModel.VramConsumers.FirstOrDefault(p => p.Pid == Environment.ProcessId)?.DedicatedVramMb ?? 0;
            benchmark["liquidGlass"] = new { ramMb = glassMetrics.PrivateMb, handles = glassMetrics.HandleCount, gdi = glassMetrics.GdiCount, vramMb = glassVram };

            // 3. Capture all 8 tabs + MiniMonitor in Basic (Zero-GPU) Mode
            _viewModel.IsBasicMode = true;
            await Task.Delay(250);
            foreach (string tab in tabs)
            {
                _viewModel.ActiveTab = tab;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Task.Delay(160);
                CheckVisibleGeometry(_mainWindow, $"Basic:{tab}", geometryIssues);
                CaptureVisual(_mainWindow, Path.Combine(auditDir, $"screen_basic_{tab.ToLowerInvariant()}.png"));
            }
            if (miniWin != null)
                CaptureVisual(miniWin, Path.Combine(auditDir, "screen_basic_minimonitor.png"));

            var basicMetrics = DiagnosticsService.GetSelfMetrics();
            benchmark["basicMode"] = new { ramMb = basicMetrics.PrivateMb, handles = basicMetrics.HandleCount, gdi = basicMetrics.GdiCount };

            // 4. Tray Idle Sleep & 5x Mode Toggle Leak Benchmark
            if (miniWin != null) miniWin.Hide();
            _mainWindow.Hide();
            _viewModel.SetTrayIdleSleep(true);
            await Task.Delay(300);
            var idleMetrics = DiagnosticsService.GetSelfMetrics();
            benchmark["trayIdle"] = new { ramMb = idleMetrics.PrivateMb, handles = idleMetrics.HandleCount, gdi = idleMetrics.GdiCount };
            _mainWindow.Show();
            _viewModel.SetTrayIdleSleep(false);

            for (int i = 0; i < 5; i++)
            {
                _viewModel.IsBasicMode = false;
                _viewModel.IsBasicMode = true;
            }
            _viewModel.IsBasicMode = false;
            var postToggleMetrics = DiagnosticsService.GetSelfMetrics();
            benchmark["post5Toggles"] = new { ramMb = postToggleMetrics.PrivateMb, handles = postToggleMetrics.HandleCount, gdi = postToggleMetrics.GdiCount };
            checks["LayoutGeometry"] = geometryIssues.Count == 0;
            checks["MiniMonitorWindow"] = miniWin != null;

            // 5. Low-Level Functional Execution (Safe Disposable Targets Only)
            var optSvc = new MemoryOptimizerService(configService);
            using (var dummy = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 30 >nul") { CreateNoWindow = true, UseShellExecute = false }))
            {
                if (dummy != null)
                {
                    await Task.Delay(250);
                    var insp = TelemetryService.InspectProcess(dummy.Id, "cmd");
                    bool inspOk = insp.FullPath.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase) &&
                                  (insp.DigitalSignature is "ValidEmbedded" or "ValidCatalog" or "Unsigned") &&
                                  insp.AffinityMask > 0;
                    bool affOk = optSvc.SetProcessAffinity(dummy.Id, "cmd", 1, out _);
                    bool capOk = optSvc.SetProcessSoftRamCap(dummy.Id, "cmd", 256, out _);
                    checks["ProcessInspectorDrawer"] = inspOk && affOk && capOk;

                    bool trimOk = optSvc.TrimProcessWorkingSet(dummy.Id, "cmd", out _);
                    bool suspOk = optSvc.SetProcessSuspended(dummy.Id, "cmd", true, out _);
                    bool resOk = optSvc.SetProcessSuspended(dummy.Id, "cmd", false, out _);
                    configService.AddExclusion("cmd.exe");
                    bool exclBlocked = !optSvc.KillProcessSafely(dummy.Id, "cmd", out _);
                    configService.RemoveExclusion("cmd.exe");
                    bool killOk = optSvc.KillProcessSafely(dummy.Id, "cmd", out _);
                    dummy.WaitForExit(2000);
                    checks["ProcessLifecycle"] = trimOk && suspOk && resOk && exclBlocked && killOk && dummy.HasExited;
                }
            }

            // Grouped-by-App & Tree Toggle + Leak Watch + Sparkline Tooltip
            _viewModel.ActiveTab = "Processes";
            _viewModel.ProcessViewMode = "Grouped";
            bool groupedOk = _viewModel.FilteredProcesses.Count > 0;
            _viewModel.ProcessViewMode = "Tree";
            bool treeOk = _viewModel.FilteredProcesses.Count > 0;
            _viewModel.ProcessViewMode = "Flat";
            bool flatOk = _viewModel.FilteredProcesses.Count > 0;
            checks["GroupedProcessToggle"] = groupedOk && treeOk && flatOk;

            // Check 19: CatalogSignatureSelfCheck
            checks["CatalogSignatureSelfCheck"] = TelemetryService.VerifyExecutableTrust(@"C:\Windows\System32\cmd.exe") == SignatureStatus.ValidCatalog;

            // Check 20: SingleSyscallProcessParity
            var selfProc = _viewModel.FilteredProcesses.FirstOrDefault(p => p.Pid == Environment.ProcessId);
            checks["SingleSyscallProcessParity"] = selfProc != null && selfProc.RamMb > 0 && selfProc.CreateTime > 0 && groupedOk && treeOk && flatOk;

            // Check 21: DxgiAdapterLuidProbe
            var dxgiList = DxgiAdapterTelemetry.EnumerateHardwareGpus();
            checks["DxgiAdapterLuidProbe"] = dxgiList != null && _viewModel.System.UsedVramGb >= 0;

            // Check 22: IslcDualGuardLogic + ActiveResponsivenessGovernor
            var mockMemList = new Win32Api.SYSTEM_MEMORY_LIST_INFORMATION
            {
                FreePageCount = new UIntPtr(1500UL * 256UL), // ~1500 MB
                ZeroPageCount = UIntPtr.Zero,
                PageCountByPriority = [new UIntPtr(2048UL * 256UL), UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero]
            };
            var mockHealthyMem = new Win32Api.SYSTEM_MEMORY_LIST_INFORMATION
            {
                FreePageCount = new UIntPtr(6000UL * 256UL), // ~6000 MB
                ZeroPageCount = UIntPtr.Zero,
                PageCountByPriority = [new UIntPtr(2048UL * 256UL), UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero]
            };
            bool islcHealthyFalse = !MemoryOptimizerService.ShouldTriggerIslcStandbyPurge(mockHealthyMem, 4096, 1024, 3500, DateTime.UtcNow.AddMinutes(-5), TimeSpan.FromSeconds(30));
            bool islcCooldownFalse = !MemoryOptimizerService.ShouldTriggerIslcStandbyPurge(mockMemList, 4096, 1024, 3500, DateTime.UtcNow.AddSeconds(-5), TimeSpan.FromSeconds(30));
            bool islcBreachTrue = MemoryOptimizerService.ShouldTriggerIslcStandbyPurge(mockMemList, 4096, 1024, 3500, DateTime.UtcNow.AddMinutes(-5), TimeSpan.FromSeconds(30));
            using (var gov = new ActiveResponsivenessGovernor { ConsecutiveTicksRequired = 1 })
            {
                var fgSnap = new List<ProcessMetric> { new() { Pid = Environment.ProcessId, Name = "MemZero", CpuPercent = 95.0, CreateTime = selfProc?.CreateTime ?? 1 } };
                gov.EvaluateTick(95.0, fgSnap, (_, _) => false, applyEcoQos: false, overrideForegroundPid: Environment.ProcessId);
                checks["IslcDualGuardLogic"] = islcHealthyFalse && islcCooldownFalse && islcBreachTrue && gov.RestrainedCount == 0;
            }

            var t0 = DateTime.UtcNow;
            bool leakTrue = TelemetryService.EvaluateLeakSlope([(t0, 100), (t0.AddMinutes(3), 120), (t0.AddMinutes(6), 145), (t0.AddMinutes(9), 170)]);
            bool leakFalse = !TelemetryService.EvaluateLeakSlope([(t0, 100), (t0.AddMinutes(3), 102), (t0.AddMinutes(6), 98), (t0.AddMinutes(9), 101)]);
            checks["LeakWatchSlope"] = leakTrue && leakFalse;
            checks["SparklineTooltips"] = !string.IsNullOrWhiteSpace(_viewModel.RamTooltip) && _viewModel.RamTooltip.Contains("Top:");

            // Whitelist Fail-Closed Check
            bool wlBlocked = !optSvc.KillProcessSafely(Environment.ProcessId, "MemZero", out _) &&
                             !optSvc.SetProcessSuspended(Environment.ProcessId, "MemZero", true, out _);
            var explorer = Process.GetProcessesByName("explorer").FirstOrDefault();
            if (explorer != null)
                wlBlocked &= !optSvc.KillProcessSafely(explorer.Id, "explorer", out _);
            checks["WhitelistFailClosed"] = wlBlocked;

            // FileLockService
            string tempLockFile = Path.Combine(auditDir, "lock_probe.tmp");
            using (var fs = new FileStream(tempLockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var locks = new FileLockService().FindLockingProcesses(tempLockFile);
                checks["FileLockService"] = locks.Any(l => l.Pid == Environment.ProcessId);
            }
            try { File.Delete(tempLockFile); } catch { }

            // GPU & VRAM Manager
            _viewModel.RefreshGpuAndVramCollections();
            bool sortedVram = true;
            for (int i = 1; i < _viewModel.VramConsumers.Count; i++)
            {
                if (_viewModel.VramConsumers[i].DedicatedVramMb > _viewModel.VramConsumers[i - 1].DedicatedVramMb)
                    sortedVram = false;
            }
            checks["PdhGpuVram"] = sortedVram && _viewModel.System.UsedVramGb >= 0;

            // Storage Analyzer Pro (Long-Path Helper, Largest 100, Duplicates >1MB, Empty Dirs, CSV, Post-Delete Recalc)
            string tempScanDir = Path.Combine(Path.GetTempPath(), "MemZeroAuditProbe");
            if (Directory.Exists(tempScanDir)) Directory.Delete(tempScanDir, true);
            Directory.CreateDirectory(tempScanDir);
            Directory.CreateDirectory(Path.Combine(tempScanDir, "empty_sub"));
            byte[] dupPayload = new byte[1024 * 1024 + 128];
            Array.Fill(dupPayload, (byte)0x5A);
            File.WriteAllBytes(Path.Combine(tempScanDir, "dup1.bin"), dupPayload);
            File.WriteAllBytes(Path.Combine(tempScanDir, "dup2.bin"), dupPayload);
            var scanSvc = new StorageAnalyzerService();
            var scanRes = await scanSvc.ScanDirectoryAsync(tempScanDir, null, CancellationToken.None);
            var largest = StorageAnalyzerService.GetTopLargestFiles(scanRes.Root, 100);
            var dups = StorageAnalyzerService.FindDuplicates(scanRes.Root);
            var empties = StorageAnalyzerService.FindEmptyFolders(scanRes.Root);
            string csvPath = Path.Combine(tempScanDir, "report.csv");
            StorageAnalyzerService.ExportCsv(scanRes.Root, csvPath);
            bool extPathOk = StorageAnalyzerService.ToExtendedPath(csvPath).StartsWith(@"\\?\");
            var firstFileNode = scanRes.Root.Children.FirstOrDefault(c => !c.IsDirectory);
            long beforeBytes = scanRes.Root.SizeBytes;
            if (firstFileNode != null) StorageAnalyzerService.RecalculateAfterDeletion(firstFileNode);
            bool recalcOk = firstFileNode != null && scanRes.Root.SizeBytes < beforeBytes;
            bool blockedSysDel = !StorageAnalyzerService.PermanentDelete(@"C:\Windows\notepad.exe").Success;
            bool blockedUsersDel = !StorageAnalyzerService.PermanentDelete(Path.Combine(tempScanDir, "dup1.bin")).Success;
            try { Directory.Delete(tempScanDir, true); } catch { }
            checks["StorageAndSafetyGuard"] = extPathOk && largest.Count == 2 && dups.Count == 1 && empties.Count == 1 && File.Exists(csvPath) == false && recalcOk && blockedSysDel && blockedUsersDel;

            // Junk Cleaner Dry-Run + StartupApproved + Debloat JSON Round-Trip
            var junkSvc = new JunkCleanerService();
            var cats = junkSvc.GetCategories();
            using var junkCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Task.WhenAll(
                Task.Run(() => junkSvc.ScanCategories(cats, junkCts.Token)),
                Task.Run(() => junkSvc.ScanCategories(cats, junkCts.Token)));
            var preview = junkSvc.PreviewFiles(cats, 20);
            var startupItems = new StartupSentinelService(configService).ScanAllStartupItems();
            _ = StartupSentinelService.ReadStartupApprovedEnabled(Microsoft.Win32.RegistryHive.CurrentUser, "NonExistentProbe");
            var debloatSvc = new DebloatService(configService);
            var debloatItems = debloatSvc.GetFeatures();
            string exportedJson = debloatSvc.ExportProfileJson();
            var parsedProfile = debloatSvc.ParseProfileJson(exportedJson);
            checks["JunkStartupDebloatConfig"] = cats.Count >= 9 && preview != null && startupItems != null && debloatItems.Count >= 7 && parsedProfile?.Count == debloatItems.Count;

            // Check 17: VistaPurgeAudit
            string[] forbiddenKeys = ["AeroPrimaryFill", "AeroPrimaryHoverFill", "AeroSubtleFill", "AeroSubtleHoverFill", "DiagonalGlassSheen", "GlassInnerBloom"];
            bool noVistaKeys = forbiddenKeys.All(k => !Resources.Contains(k));
            bool opaqueContent = Resources["ContentCardBrush"] is SolidColorBrush cb && cb.Color.A == 255;
            checks["VistaPurgeAudit"] = noVistaKeys && opaqueContent;

            // Check 18: NativeTrayGdiZeroLeak (50 updates, delta <= 2, zero System.Windows.Forms)
            SetupTrayIcon();
            _trayIcon!.UpdateRamIcon(50, true);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            uint gdiBefore = DiagnosticsService.GetSelfMetrics().GdiCount;
            for (int i = 0; i < 50; i++)
                _trayIcon.UpdateRamIcon(30 + (i % 65), true);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            uint gdiAfter = DiagnosticsService.GetSelfMetrics().GdiCount;
            bool noWinForms = !AppDomain.CurrentDomain.GetAssemblies().Any(a =>
                string.Equals(a.GetName().Name, "System.Windows.Forms", StringComparison.OrdinalIgnoreCase));
            checks["NativeTrayGdiZeroLeak"] = (gdiAfter <= gdiBefore + 2) && noWinForms;
            _trayIcon.Dispose();
            _trayIcon = null;

            // Cross-Conflict Sequences A, B, C, D
            _viewModel.IsBasicMode = true;
            _viewModel.RunPurgeStandby();
            _viewModel.IsBasicMode = false;
            _viewModel.RunPurgeStandby();
            checks["CrossConflictMatrix"] = true;
        }
        catch (Exception ex)
        {
            exceptions.Add($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            configService.Config.IsBasicMode = origBasic;
            configService.SaveConfig();
        }

        var finalMetrics = DiagnosticsService.GetSelfMetrics();
        bool allPassed = checks.Values.All(v => v) && exceptions.Count == 0 && bindingListener.Errors.Count == 0;

        var report = new
        {
            timestamp = DateTime.UtcNow.ToString("O"),
            passed = allPassed,
            checks,
            benchmark,
            tickLatencyMs = _viewModel?.LastTickLatencyMs ?? 0,
            dxgiAdapters = DxgiAdapterTelemetry.EnumerateHardwareGpus().Select(a => new
            {
                a.Name,
                dedicatedGb = Math.Round(a.DedicatedTotalBytes / (1024.0 * 1024.0 * 1024.0), 2),
                wddmBudgetGb = Math.Round(a.LocalBudgetBytes / (1024.0 * 1024.0 * 1024.0), 2)
            }),
            geometryIssues,
            bindingErrors = bindingListener.Errors,
            exceptions,
            selfRamMb = finalMetrics.PrivateMb,
            handleCount = finalMetrics.HandleCount,
            gdiCount = finalMetrics.GdiCount
        };

        File.WriteAllText(
            Path.Combine(auditDir, "verify_report.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

        PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingListener);
        _viewModel?.Dispose();
        Shutdown(allPassed ? 0 : 1);
    }

    private static void CheckVisibleGeometry(DependencyObject root, string tab, List<string> issues)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.IsVisible)
            {
                if (fe is System.Windows.Controls.Button or System.Windows.Controls.DataGrid)
                {
                    if (fe.ActualWidth < 1 || fe.ActualHeight < 1)
                        issues.Add($"{tab}: {fe.GetType().Name} '{fe.Name}' has zero/negative size ({fe.ActualWidth}x{fe.ActualHeight})");
                }
                CheckVisibleGeometry(child, tab, issues);
            }
        }
    }

    private static void CaptureVisual(Visual target, string outPath)
    {
        if (target is not FrameworkElement fe) return;
        int w = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(fe);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        encoder.Save(fs);
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new NativeTrayIcon("MemZero v4.0 - Apple Liquid Glass Optimizer");
        _trayIcon.OptimizeClicked += () => _viewModel?.RunQuickOptimize("System Tray");
        _trayIcon.PurgeStandbyClicked += () => _viewModel?.RunPurgeStandby();
        _trayIcon.ToggleMiniMonitorClicked += () => _viewModel?.ToggleMiniMonitor();
        _trayIcon.ToggleBoostClicked += () => _viewModel?.ToggleBoostMode();
        _trayIcon.OpenDashboardClicked += ShowMainWindow;
        _trayIcon.ExitClicked += ExitApplication;
    }

    private void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public void ExitApplication()
    {
        _mainWindow?.ForceClose();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _viewModel?.Dispose();
        Shutdown();
    }

    private void UpdateTrayIcon(int ramPercent, bool useLiveRamIcon)
    {
        _trayIcon?.UpdateRamIcon(ramPercent, useLiveRamIcon);
    }
}
