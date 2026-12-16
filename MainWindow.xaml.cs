using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MemZero.Controls;
using MemZero.Models;
using MemZero.Native;
using MemZero.ViewModels;
using Microsoft.Win32;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace MemZero;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly Services.HotkeyService _hotkeyService;
    private bool _isExiting;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        try
        {
            var iconStream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/MemZero.ico"))?.Stream;
            if (iconStream != null)
                Icon = BitmapFrame.Create(iconStream);
        }
        catch { }

        _hotkeyService = new Services.HotkeyService(() => _viewModel.RunQuickOptimize("Global Hotkey Ctrl+Shift+M"));

        Loaded += (_, _) =>
        {
            CheckSystemAccessibilityTransparency();
            ApplyRenderMode(_viewModel.IsBasicMode);
            if (!_hotkeyService.Register(this))
                _viewModel.Log("HOTKEY", "Failed to register Ctrl+Shift+M (may be in use by another app).");
        };

        _viewModel.BasicModeChanged += isBasic => Dispatcher.Invoke(() => ApplyRenderMode(isBasic));
        IsVisibleChanged += (_, _) => _viewModel.SetTrayIdleSleep(!IsVisible);
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
            source.AddHook(WndProc);
        ApplyRenderMode(_viewModel.IsBasicMode);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == Win32Api.WM_SETTINGCHANGE)
            CheckSystemAccessibilityTransparency();
        return IntPtr.Zero;
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            CheckSystemAccessibilityTransparency();
    }

    private void CheckSystemAccessibilityTransparency()
    {
        try
        {
            bool transparencyDisabled = false;
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
            {
                if (key?.GetValue("EnableTransparency") is int val && val == 0)
                    transparencyDisabled = true;
            }
            if ((transparencyDisabled || SystemParameters.HighContrast) && !_viewModel.IsBasicMode)
                _viewModel.IsBasicMode = true;
        }
        catch { }
    }

    public void ApplyRenderMode(bool isBasic)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                // Set DWMWA_USE_IMMERSIVE_DARK_MODE (20) BEFORE DWMWA_SYSTEMBACKDROP_TYPE (38)
                int darkMode = 1;
                Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, Marshal.SizeOf<int>());

                int cornerPref = Win32Api.DWMWCP_ROUND;
                Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, Marshal.SizeOf<int>());

                if (isBasic)
                {
                    int none = Win32Api.DWMSBT_NONE;
                    Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_SYSTEMBACKDROP_TYPE, ref none, Marshal.SizeOf<int>());
                    SetAcrylicAccent(hwnd, Win32Api.AccentState.ACCENT_DISABLED, 0);
                }
                else
                {
                    var fullMargins = new Win32Api.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
                    Win32Api.DwmExtendFrameIntoClientArea(hwnd, ref fullMargins);
                    int micaAlt = Win32Api.DWMSBT_TABBEDWINDOW;
                    int hr = Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_SYSTEMBACKDROP_TYPE, ref micaAlt, Marshal.SizeOf<int>());
                    if (hr != 0)
                        SetAcrylicAccent(hwnd, Win32Api.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND, 0xCC121214);
                }
            }

            var res = System.Windows.Application.Current.Resources;
            if (isBasic)
            {
                res["WindowBackdropTint"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF121214"));
                res["LiquidGlassChromeBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF18181A"));
                res["LiquidGlassFresnelRim"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1FFFFFFF"));
            }
            else
            {
                res["WindowBackdropTint"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C8121214"));
                res["LiquidGlassChromeBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A61C1C22"));
                var rim = new LinearGradientBrush { StartPoint = new System.Windows.Point(0.5, 0), EndPoint = new System.Windows.Point(0.5, 1) };
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#38FFFFFF"), 0.0));
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10FFFFFF"), 0.5));
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#20FFFFFF"), 1.0));
                res["LiquidGlassFresnelRim"] = rim;
            }
        }
        catch { }
    }

    private static void SetAcrylicAccent(IntPtr hwnd, Win32Api.AccentState state, uint gradientColor)
    {
        var accent = new Win32Api.ACCENT_POLICY { AccentState = state, AccentFlags = 2, GradientColor = gradientColor };
        int size = Marshal.SizeOf(accent);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new Win32Api.WINDOWCOMPOSITIONATTRIBDATA { Attribute = Win32Api.WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
            Win32Api.SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    public void SetAuditWallpaperBackdrop(bool enable)
    {
        if (AuditBackdropLayer != null)
            AuditBackdropLayer.Visibility = enable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _viewModel.IsCommandPaletteOpen = !_viewModel.IsCommandPaletteOpen;
            if (_viewModel.IsCommandPaletteOpen)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    CommandPaletteBox?.Focus();
                    CommandPaletteBox?.SelectAll();
                });
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel.IsCommandPaletteOpen)
        {
            _viewModel.IsCommandPaletteOpen = false;
            e.Handled = true;
        }
        else if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _viewModel.ActiveTab = "Processes";
            Dispatcher.BeginInvoke(() =>
            {
                var box = FindVisualChild<System.Windows.Controls.TextBox>(TabContentHost, "ProcessSearchBox");
                box?.Focus();
                box?.SelectAll();
            });
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            _viewModel.RefreshActiveView();
            e.Handled = true;
        }
    }

    private void TreemapControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is CushionTreemapControl ctrl)
        {
            ctrl.NodeDoubleClicked -= OnStorageNodeDrillDown;
            ctrl.NodeDoubleClicked += OnStorageNodeDrillDown;
        }
    }

    private void SunburstControl_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is SunburstDiskControl ctrl)
        {
            ctrl.NodeDoubleClicked -= OnStorageNodeDrillDown;
            ctrl.NodeDoubleClicked += OnStorageNodeDrillDown;
            ctrl.CenterHubClicked -= OnSunburstCenterHubClicked;
            ctrl.CenterHubClicked += OnSunburstCenterHubClicked;
        }
    }

    private void OnStorageNodeDrillDown(object? sender, StorageNode node)
    {
        if (node.IsDirectory)
            _viewModel.CurrentTreemapRoot = node;
    }

    private void OnStorageNodeDrillDown(StorageNode node)
    {
        if (node.IsDirectory)
            _viewModel.CurrentTreemapRoot = node;
    }

    private void OnSunburstCenterHubClicked(object? sender, EventArgs e)
    {
        if (_viewModel.CurrentTreemapRoot?.Parent != null)
            _viewModel.CurrentTreemapRoot = _viewModel.CurrentTreemapRoot.Parent;
    }

    private void StorageTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is StorageNode node)
            _viewModel.SelectedStorageNode = node;
    }

    private void PriorityMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string prio)
        {
            var grid = FindVisualChild<DataGrid>(TabContentHost, "ProcessGrid");
            if (grid?.SelectedItem is ProcessMetric proc)
                _viewModel.SetProcessPriorityCommand.Execute(new object[] { proc, prio });
        }
    }

    private void MainWindow_OpenPaletteClick(object sender, RoutedEventArgs e)
    {
        _viewModel.IsCommandPaletteOpen = true;
        Dispatcher.BeginInvoke(() => { CommandPaletteBox?.Focus(); CommandPaletteBox?.SelectAll(); });
    }

    private void CommandPalette_BackdropClick(object sender, MouseButtonEventArgs e) =>
        _viewModel.IsCommandPaletteOpen = false;

    private void CommandPalette_StopProp(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void CommandPalette_ItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (CommandPaletteList.SelectedItem is CommandPaletteItem item)
            _viewModel.ExecutePaletteItemCommand.Execute(item);
    }

    private static T? FindVisualChild<T>(DependencyObject parent, string? name = null) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T fe && (name == null || fe.Name == name))
                return fe;
            var nested = FindVisualChild<T>(child, name);
            if (nested != null) return nested;
        }
        return null;
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    public void ForceClose()
    {
        _isExiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExiting && _viewModel.Config.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
        if (!_isExiting)
        {
            _isExiting = true;
            ((App)System.Windows.Application.Current).ExitApplication();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _hotkeyService.Dispose();
        base.OnClosed(e);
    }
}
