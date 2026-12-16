using System.Windows;
using System.Windows.Interop;
using MemZero.Native;

namespace MemZero.Services;

public class HotkeyService : IDisposable
{
    private const int HotkeyId = 9001;
    private HwndSource? _source;
    private IntPtr _hwnd;
    private readonly Action _onHotkeyPressed;

    public HotkeyService(Action onHotkeyPressed)
    {
        _onHotkeyPressed = onHotkeyPressed;
    }

    public bool Register(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        return Win32Api.RegisterHotKey(_hwnd, HotkeyId, Win32Api.MOD_CONTROL | Win32Api.MOD_SHIFT, Win32Api.VK_M);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Api.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            _onHotkeyPressed.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Win32Api.UnregisterHotKey(_hwnd, HotkeyId);
            _hwnd = IntPtr.Zero;
        }
        _source?.RemoveHook(WndProc);
    }
}
