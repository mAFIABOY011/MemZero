using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
            ApplyWindows11MicaAndCorners();
            if (!_hotkeyService.Register(this))
                _viewModel.Log("HOTKEY", "Failed to register Ctrl+Shift+M (may be in use by another app).");
        };

        TreemapControl.NodeDoubleClicked += node =>
        {
            if (node.IsDirectory)
                _viewModel.CurrentTreemapRoot = node;
        };

        PreviewKeyDown += MainWindow_PreviewKeyDown;
    }

    private void ApplyWindows11MicaAndCorners()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkMode = 1;
            Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, Marshal.SizeOf<int>());

            int cornerPref = Win32Api.DWMWCP_ROUND;
            Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, Marshal.SizeOf<int>());

            int backdropType = Win32Api.DWMSBT_MAINWINDOW;
            Win32Api.DwmSetWindowAttribute(hwnd, Win32Api.DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType, Marshal.SizeOf<int>());
        }
        catch { }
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
