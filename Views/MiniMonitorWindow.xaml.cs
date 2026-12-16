using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using MemZero.Native;
using MemZero.ViewModels;

namespace MemZero.Views;

public partial class MiniMonitorWindow : Window
{
    public MiniMonitorWindow(object dataContext)
    {
        InitializeComponent();
        DataContext = dataContext;
        Left = SystemParameters.WorkArea.Right - Width - 18;
        Top = SystemParameters.WorkArea.Bottom - Height - 18;
        Loaded += (_, _) =>
        {
            if (DataContext is MainViewModel vm)
            {
                ApplyRenderMode(vm.IsBasicMode);
                vm.BasicModeChanged += isBasic => Dispatcher.Invoke(() => ApplyRenderMode(isBasic));
            }
            else
            {
                ApplyRenderMode(false);
            }
        };
    }

    public void ApplyRenderMode(bool isBasic)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            var accent = new Win32Api.ACCENT_POLICY
            {
                AccentState = isBasic ? Win32Api.AccentState.ACCENT_DISABLED : Win32Api.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = isBasic ? 0u : 0xAA0C121E
            };
            int size = Marshal.SizeOf(accent);
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new Win32Api.WINDOWCOMPOSITIONATTRIBDATA
                {
                    Attribute = Win32Api.WCA_ACCENT_POLICY,
                    Data = ptr,
                    SizeOfData = size
                };
                Win32Api.SetWindowCompositionAttribute(hwnd, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Hide();
}
