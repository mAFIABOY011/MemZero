using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MemZero.Models;
using MemZero.Native;
using MemZero.Services;
using MemZero.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace MemZero;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly HotkeyService _hotkeyService;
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

        _hotkeyService = new HotkeyService(() => _viewModel.RunQuickOptimize("Global Hotkey Ctrl+Shift+M"));

        Loaded += (_, _) =>
        {
            ApplyRenderMode(_viewModel.IsBasicMode);
            if (!_hotkeyService.Register(this))
                _viewModel.Log("HOTKEY", "Failed to register Ctrl+Shift+M (may be in use by another app).");
        };

        _viewModel.BasicModeChanged += isBasic => Dispatcher.Invoke(() => ApplyRenderMode(isBasic));
        IsVisibleChanged += (_, _) => _viewModel.SetTrayIdleSleep(!IsVisible);

        TreemapControl.NodeDoubleClicked += node =>
        {
            if (node.IsDirectory)
                _viewModel.CurrentTreemapRoot = node;
        };

        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    public void ApplyRenderMode(bool isBasic)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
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
                    int acrylic = Win32Api.DWMSBT_TRANSIENTWINDOW;
                    int hr = Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, Marshal.SizeOf<int>());
                    if (hr != 0)
                        SetAcrylicAccent(hwnd, Win32Api.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND, 0x990A0F1A);
                }
            }

            var res = System.Windows.Application.Current.Resources;
            if (isBasic)
            {
                res["WindowGlassTint"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF111318"));
                res["GlassChromeBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF151820"));
                res["GlassContentBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF14171F"));
                res["GlassCardBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF181B22"));
                res["GlassSpecularRim"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FF2A2F3A"));
                if (DiagonalSheenLayer != null)
                    DiagonalSheenLayer.Background = System.Windows.Media.Brushes.Transparent;
            }
            else
            {
                res["WindowGlassTint"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#280A0F1A"));
                res["GlassChromeBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#56101828"));
                res["GlassContentBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C20E1524"));
                res["GlassCardBg"] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#B4121A2B"));
                var rim = new LinearGradientBrush { StartPoint = new System.Windows.Point(0, 0), EndPoint = new System.Windows.Point(1, 1) };
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#78FFFFFF"), 0.0));
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22FFFFFF"), 0.45));
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#14FFFFFF"), 0.72));
                rim.GradientStops.Add(new GradientStop((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#4438BDF8"), 1.0));
                res["GlassSpecularRim"] = rim;
                if (DiagonalSheenLayer != null)
                    DiagonalSheenLayer.Background = (System.Windows.Media.Brush)res["DiagonalGlassSheen"];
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
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _viewModel.ActiveTab = "Processes";
            ProcessSearchBox.Focus();
            ProcessSearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            _viewModel.RefreshActiveView();
            e.Handled = true;
        }
    }

    private void StorageTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is StorageNode node)
            _viewModel.SelectedStorageNode = node;
    }

    private void PriorityMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem mi && mi.Tag is string prio && ProcessGrid.SelectedItem is ProcessMetric proc)
        {
            _viewModel.SetProcessPriorityCommand.Execute(new object[] { proc, prio });
        }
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
        _hotkeyService.Dispose();
        base.OnClosed(e);
    }
}
