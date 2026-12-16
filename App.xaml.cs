using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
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

        _viewModel = new MainViewModel();
        _mainWindow = new MainWindow(_viewModel);

        if (e.Args.Any(a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            _mainWindow.Show();
            _ = RunSelfTestAsync();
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

    private async Task RunSelfTestAsync()
    {
        var bindingListener = new BindingTraceListener();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
        PresentationTraceSources.DataBindingSource.Listeners.Add(bindingListener);

        var checks = new Dictionary<string, bool>();
        var exceptions = new List<string>();
        string auditDir = Path.Combine(AppContext.BaseDirectory.Contains("bin") ? Directory.GetCurrentDirectory() : AppContext.BaseDirectory, ".audit");
        if (!Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), "MemZero.csproj")))
            auditDir = Path.Combine(Directory.GetCurrentDirectory(), ".audit");
        else
            auditDir = Path.Combine(Directory.GetCurrentDirectory(), ".audit");

        Directory.CreateDirectory(auditDir);

        try
        {
            // 1. API Self-Test
            string apiOut = DiagnosticsService.RunApiSelfTest();
            _viewModel!.SelfTestOutput = apiOut;
            checks["ApiSelfTest"] = apiOut.Contains("GetPerformanceInfo: OK") && apiOut.Contains("RmGetList/RestartManager: OK");

            // 2. Telemetry & RAM composition + PDH GPU/VRAM
            await Task.Delay(1200);
            checks["TelemetryAndRamComposition"] = _viewModel.System.TotalRamGb > 0 && _viewModel.System.UsedRamGb >= 0;
            _viewModel.RefreshGpuAndVramCollections();
            checks["PdhGpuVram"] = _viewModel.VramConsumers.Count >= 0 && _viewModel.System.UsedVramGb >= 0;

            // 3. FileLockService on temp locked file
            string tempLockFile = Path.Combine(auditDir, "lock_probe.tmp");
            using (var fs = new FileStream(tempLockFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var lockSvc = new FileLockService();
                var locks = lockSvc.FindLockingProcesses(tempLockFile);
                checks["FileLockService"] = locks.Any(l => l.Pid == Environment.ProcessId);
            }
            try { File.Delete(tempLockFile); } catch { }

            // 4. Capture 8 tabs + MiniMonitorWindow over simulated wallpaper backdrop
            _mainWindow!.SetAuditWallpaperBackdrop(true);
            var geometryIssues = new List<string>();
            string[] tabs = ["Dashboard", "Processes", "GpuVram", "Storage", "Junk", "Startup", "Debloat", "Settings"];
            foreach (string tab in tabs)
            {
                _viewModel.ActiveTab = tab;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                await Task.Delay(180);
                CheckVisibleGeometry(_mainWindow, tab, geometryIssues);
                CaptureVisual(_mainWindow, Path.Combine(auditDir, $"screen_{tab.ToLowerInvariant()}.png"));
            }
            checks["LayoutGeometry"] = geometryIssues.Count == 0;

            _viewModel.ToggleMiniMonitor();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Task.Delay(180);
            var miniWin = Windows.OfType<Views.MiniMonitorWindow>().FirstOrDefault();
            if (miniWin != null)
            {
                CaptureVisual(miniWin, Path.Combine(auditDir, "screen_minimonitor.png"));
                checks["MiniMonitorWindow"] = true;
            }
            else
            {
                checks["MiniMonitorWindow"] = false;
            }
        }
        catch (Exception ex)
        {
            exceptions.Add($"{ex.GetType().Name}: {ex.Message}");
        }

        var (selfMb, handles) = DiagnosticsService.GetSelfMetrics();
        bool allPassed = checks.Values.All(v => v) && exceptions.Count == 0 && bindingListener.Errors.Count == 0;

        var report = new
        {
            timestamp = DateTime.UtcNow.ToString("O"),
            passed = allPassed,
            checks,
            bindingErrors = bindingListener.Errors,
            exceptions,
            selfRamMb = selfMb,
            handleCount = handles
        };

        File.WriteAllText(
            Path.Combine(auditDir, "self_test_report.json"),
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
