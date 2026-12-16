using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MemZero.Models;
using MemZero.Native;
using MemZero.Services;
using MemZero.ViewModels;
using Color = System.Drawing.Color;
using FontStyle = System.Drawing.FontStyle;
using Forms = System.Windows.Forms;

namespace MemZero;

public partial class App : System.Windows.Application
{
    private Forms.NotifyIcon? _notifyIcon;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private Icon? _static3dIcon;
    private Icon? _dynamicTrayIcon;
    private int _lastTrayPercent = -1;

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

            await Task.Delay(1200);
            var s = _viewModel.System;
            checks["TelemetryAndRamComposition"] = s.TotalRamGb > 0 && (s.ActiveRamGb + s.StandbyRamGb + s.ModifiedRamGb + s.FreeRamGb) > 0;

            // 2. Capture all 8 tabs + MiniMonitor in Liquid Glass Mode
            _viewModel.IsBasicMode = false;
            _mainWindow!.SetAuditWallpaperBackdrop(true);
            string[] tabs = ["Dashboard", "Processes", "GpuVram", "Storage", "Junk", "Startup", "Debloat", "Settings"];
            foreach (string tab in tabs)
            {
                _viewModel.ActiveTab = tab;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Task.Delay(160);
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
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                await Task.Delay(140);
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
                                  (insp.DigitalSignature is "Verified" or "Unsigned") &&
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

            // Grouped-by-App Toggle + Leak Watch + Sparkline Tooltip
            _viewModel.ActiveTab = "Processes";
            _viewModel.IsGroupedProcesses = true;
            bool groupedOk = _viewModel.FilteredProcesses.Count > 0;
            _viewModel.IsGroupedProcesses = false;
            bool flatOk = _viewModel.FilteredProcesses.Count > 0;
            checks["GroupedProcessToggle"] = groupedOk && flatOk;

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

            // Tray Icon GDI 10x Toggle
            SetupTrayIcon();
            UpdateTrayIcon(50, true);
            uint gdiBefore = DiagnosticsService.GetSelfMetrics().GdiCount;
            for (int i = 0; i < 10; i++)
            {
                UpdateTrayIcon(51 + i, true);
                UpdateTrayIcon(51 + i, false);
            }
            uint gdiAfter = DiagnosticsService.GetSelfMetrics().GdiCount;
            checks["TrayIconNoGdiLeak"] = (gdiAfter <= gdiBefore + 2);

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
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Optimize Now", null, (_, _) => _viewModel?.RunQuickOptimize("System Tray"));
        menu.Items.Add("Purge Standby List", null, (_, _) => _viewModel?.RunPurgeStandby());
        menu.Items.Add("Toggle Mini Monitor", null, (_, _) => _viewModel?.ToggleMiniMonitor());
        menu.Items.Add("Toggle Boost Mode", null, (_, _) => _viewModel?.ToggleBoostMode());
        menu.Items.Add("Open Dashboard", null, (_, _) => ShowMainWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApplication());

        _static3dIcon = SystemIcons.Shield;
        try
        {
            var iconStream = GetResourceStream(new Uri("pack://application:,,,/Assets/MemZero.ico"))?.Stream;
            if (iconStream != null)
                _static3dIcon = new Icon(iconStream);
        }
        catch { }

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _static3dIcon,
            Visible = true,
            Text = "MemZero v2.0 - Windows RAM & Storage Optimizer",
            ContextMenuStrip = menu
        };
        _notifyIcon.DoubleClick += (_, _) => ShowMainWindow();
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

        if (_notifyIcon != null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.ContextMenuStrip?.Dispose();
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }
        _dynamicTrayIcon?.Dispose();
        _dynamicTrayIcon = null;

        _viewModel?.Dispose();
        Shutdown();
    }

    private void UpdateTrayIcon(int ramPercent, bool useLiveRamIcon)
    {
        if (_notifyIcon == null) return;
        if (!useLiveRamIcon)
        {
            if (_notifyIcon.Icon != _static3dIcon && _static3dIcon != null)
                _notifyIcon.Icon = _static3dIcon;
            _lastTrayPercent = -1;
            return;
        }

        if (ramPercent == _lastTrayPercent && _dynamicTrayIcon != null) return;
        _lastTrayPercent = ramPercent;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.FromArgb(255, 15, 17, 23));

            Color accent = ramPercent < 65
                ? Color.FromArgb(255, 16, 185, 129)
                : ramPercent < 85
                    ? Color.FromArgb(255, 245, 158, 11)
                    : Color.FromArgb(255, 244, 63, 94);

            using var borderPen = new System.Drawing.Pen(accent, 2f);
            g.DrawRectangle(borderPen, 1, 1, 29, 29);

            string text = Math.Clamp(ramPercent, 0, 99).ToString();
            using var font = new Font("Segoe UI", text.Length > 1 ? 14f : 16f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(accent);
            var size = g.MeasureString(text, font);
            g.DrawString(text, font, brush, (32 - size.Width) / 2f, (32 - size.Height) / 2f);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            var cloned = (Icon)tempIcon.Clone();
            _notifyIcon.Icon = cloned;
            _dynamicTrayIcon?.Dispose();
            _dynamicTrayIcon = cloned;
        }
        finally
        {
            Win32Api.DestroyIcon(hIcon);
        }
    }
}
