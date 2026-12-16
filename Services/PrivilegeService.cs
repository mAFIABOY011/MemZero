using System.Diagnostics;
using System.Runtime.InteropServices;
using MemZero.Native;

namespace MemZero.Services;

public static class PrivilegeService
{
    public static readonly string[] RequiredPrivileges =
    {
        "SeProfileSingleProcessPrivilege",
        "SeIncreaseQuotaPrivilege"
    };

    public static Dictionary<string, bool> EnableRequiredPrivileges()
    {
        var results = new Dictionary<string, bool>();
        using var currentProcess = Process.GetCurrentProcess();

        if (!Win32Api.OpenProcessToken(currentProcess.Handle, Win32Api.TOKEN_ADJUST_PRIVILEGES | Win32Api.TOKEN_QUERY, out IntPtr hToken))
        {
            foreach (var p in RequiredPrivileges) results[p] = false;
            return results;
        }

        try
        {
            foreach (string privilege in RequiredPrivileges)
            {
                results[privilege] = EnablePrivilege(hToken, privilege);
            }
        }
        finally
        {
            Win32Api.CloseHandle(hToken);
        }

        return results;
    }

    private static bool EnablePrivilege(IntPtr hToken, string privilegeName)
    {
        if (!Win32Api.LookupPrivilegeValue(null, privilegeName, out Win32Api.LUID luid))
            return false;

        var tp = new Win32Api.TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Privileges = new Win32Api.LUID_AND_ATTRIBUTES
            {
                Luid = luid,
                Attributes = Win32Api.SE_PRIVILEGE_ENABLED
            }
        };

        bool ok = Win32Api.AdjustTokenPrivileges(hToken, false, ref tp, (uint)Marshal.SizeOf(tp), IntPtr.Zero, IntPtr.Zero);
        return ok && Marshal.GetLastWin32Error() == 0;
    }
}
