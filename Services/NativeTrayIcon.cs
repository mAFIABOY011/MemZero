using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MemZero.Native;

namespace MemZero.Services;

public sealed class NativeTrayIcon : IDisposable
{
    private const uint TrayCallbackMsg = Win32Api.WM_APP + 1;
    private const uint CmdOptimize = 1001;
    private const uint CmdPurgeStandby = 1002;
    private const uint CmdMiniMonitor = 1003;
    private const uint CmdBoost = 1004;
    private const uint CmdOpen = 1005;
    private const uint CmdExit = 1006;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private readonly string _tooltip;
    private IntPtr _currentIcon;
    private IntPtr _staticIcon;
    private int _lastPercent = -1;
    private bool _disposed;

    public event Action? OptimizeClicked;
    public event Action? PurgeStandbyClicked;
    public event Action? ToggleMiniMonitorClicked;
    public event Action? ToggleBoostClicked;
    public event Action? OpenDashboardClicked;
    public event Action? ExitClicked;

    public NativeTrayIcon(string tooltip)
    {
        _tooltip = tooltip;
        var parameters = new HwndSourceParameters("MemZeroNativeTrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _taskbarCreatedMsg = Win32Api.RegisterWindowMessageW("TaskbarCreated");
        _staticIcon = LoadEmbeddedIcon(new Uri("pack://application:,,,/Assets/MemZero.ico"));
        AddOrUpdateTrayIcon(_staticIcon, add: true);
    }

    public void UpdateRamIcon(int ramPercent, bool useLiveRamIcon)
    {
        if (_disposed) return;

        if (!useLiveRamIcon)
        {
            _lastPercent = -1;
            if (_currentIcon != _staticIcon && _staticIcon != IntPtr.Zero)
            {
                IntPtr old = _currentIcon;
                AddOrUpdateTrayIcon(_staticIcon, add: false);
                if (old != IntPtr.Zero && old != _staticIcon)
                    Win32Api.DestroyIcon(old);
            }
            return;
        }

        if (ramPercent == _lastPercent && _currentIcon != IntPtr.Zero && _currentIcon != _staticIcon)
            return;

        _lastPercent = ramPercent;
        IntPtr nextIcon = RenderRamBadgeIcon(ramPercent);
        if (nextIcon == IntPtr.Zero) return;

        IntPtr prev = _currentIcon;
        AddOrUpdateTrayIcon(nextIcon, add: false);
        if (prev != IntPtr.Zero && prev != _staticIcon)
            Win32Api.DestroyIcon(prev);
    }

    private void AddOrUpdateTrayIcon(IntPtr hIcon, bool add)
    {
        _currentIcon = hIcon;
        var nid = new Win32Api.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Api.NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = 1,
            uFlags = Win32Api.NIF_MESSAGE | Win32Api.NIF_ICON | Win32Api.NIF_TIP,
            uCallbackMessage = TrayCallbackMsg,
            hIcon = hIcon,
            szTip = _tooltip
        };
        Win32Api.Shell_NotifyIconW(add ? Win32Api.NIM_ADD : Win32Api.NIM_MODIFY, ref nid);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            AddOrUpdateTrayIcon(_currentIcon != IntPtr.Zero ? _currentIcon : _staticIcon, add: true);
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == TrayCallbackMsg)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == Win32Api.WM_LBUTTONDBLCLK)
            {
                OpenDashboardClicked?.Invoke();
                handled = true;
            }
            else if (mouseMsg == Win32Api.WM_RBUTTONUP)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        IntPtr hMenu = Win32Api.CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_STRING, new UIntPtr(CmdOptimize), "Optimize Now");
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_STRING, new UIntPtr(CmdPurgeStandby), "Purge Standby List");
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_STRING, new UIntPtr(CmdMiniMonitor), "Toggle Mini Monitor");
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_STRING, new UIntPtr(CmdBoost), "Toggle Boost Mode");
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_STRING, new UIntPtr(CmdOpen), "Open Dashboard");
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_SEPARATOR, UIntPtr.Zero, null);
            Win32Api.AppendMenuW(hMenu, Win32Api.MF_STRING, new UIntPtr(CmdExit), "Exit");

            Win32Api.GetCursorPos(out var pt);
            Win32Api.SetForegroundWindow(_hwndSource.Handle);
            uint cmd = Win32Api.TrackPopupMenuEx(
                hMenu,
                Win32Api.TPM_RETURNCMD | Win32Api.TPM_RIGHTBUTTON,
                pt.X, pt.Y,
                _hwndSource.Handle,
                IntPtr.Zero);
            Win32Api.PostMessageW(_hwndSource.Handle, Win32Api.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdOptimize: OptimizeClicked?.Invoke(); break;
                case CmdPurgeStandby: PurgeStandbyClicked?.Invoke(); break;
                case CmdMiniMonitor: ToggleMiniMonitorClicked?.Invoke(); break;
                case CmdBoost: ToggleBoostClicked?.Invoke(); break;
                case CmdOpen: OpenDashboardClicked?.Invoke(); break;
                case CmdExit: ExitClicked?.Invoke(); break;
            }
        }
        finally
        {
            Win32Api.DestroyMenu(hMenu);
        }
    }

    private static IntPtr LoadEmbeddedIcon(Uri packUri)
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(packUri);
            if (streamInfo?.Stream == null) return IntPtr.Zero;
            using var stream = streamInfo.Stream;
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.OrderBy(f => Math.Abs(f.PixelWidth - 32)).FirstOrDefault();
            if (frame == null) return IntPtr.Zero;

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            byte[] png = ms.ToArray();
            return Win32Api.CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, 32, 32, 0);
        }
        catch { return IntPtr.Zero; }
    }

    private static IntPtr RenderRamBadgeIcon(int ramPercent)
    {
        Color accent = ramPercent < 65
            ? Color.FromRgb(48, 209, 88)   // Apple Dark Green #30D158
            : ramPercent < 85
                ? Color.FromRgb(255, 159, 10)  // Apple Dark Orange #FF9F0A
                : Color.FromRgb(255, 69, 58);  // Apple Dark Red #FF453A

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(Color.FromRgb(28, 28, 30));
            var pen = new Pen(new SolidColorBrush(accent), 2.0);
            dc.DrawRoundedRectangle(bg, pen, new Rect(1, 1, 30, 30), 7, 7);

            string text = Math.Clamp(ramPercent, 0, 99).ToString(CultureInfo.InvariantCulture);
            var ft = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI Variable Display, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                text.Length > 1 ? 14.5 : 16.5,
                new SolidColorBrush(accent),
                1.0);
            dc.DrawText(ft, new System.Windows.Point((32 - ft.Width) / 2.0, (32 - ft.Height) / 2.0));
        }

        var rtb = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        byte[] png = ms.ToArray();
        return Win32Api.CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, 32, 32, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var nid = new Win32Api.NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<Win32Api.NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = 1
        };
        Win32Api.Shell_NotifyIconW(Win32Api.NIM_DELETE, ref nid);

        if (_currentIcon != IntPtr.Zero && _currentIcon != _staticIcon)
            Win32Api.DestroyIcon(_currentIcon);
        if (_staticIcon != IntPtr.Zero)
            Win32Api.DestroyIcon(_staticIcon);
        _currentIcon = IntPtr.Zero;
        _staticIcon = IntPtr.Zero;

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
