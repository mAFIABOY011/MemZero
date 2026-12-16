using System.Runtime.InteropServices;
using MemZero.Native;

namespace MemZero.Services;

public sealed record FileLockInfo(int Pid, string AppName, string ServiceShortName, bool IsProtected);

public sealed class FileLockService
{
    public List<FileLockInfo> FindLockingProcesses(string filePath)
    {
        var results = new List<FileLockInfo>();
        if (string.IsNullOrWhiteSpace(filePath)) return results;

        string sessionKey = Guid.NewGuid().ToString("N");
        int err = Win32Api.RmStartSession(out uint sessionHandle, 0, sessionKey);
        if (err != 0) return results;

        try
        {
            string[] resources = [filePath];
            err = Win32Api.RmRegisterResources(sessionHandle, (uint)resources.Length, resources, 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (err != 0) return results;

            uint pnProcInfoNeeded = 0;
            uint pnProcInfo = 0;
            uint lpdwRebootReasons = 0;

            err = Win32Api.RmGetList(sessionHandle, out pnProcInfoNeeded, ref pnProcInfo, null, ref lpdwRebootReasons);
            if (err == Win32Api.ERROR_MORE_DATA && pnProcInfoNeeded > 0)
            {
                var processInfo = new Win32Api.RM_PROCESS_INFO[pnProcInfoNeeded];
                pnProcInfo = pnProcInfoNeeded;
                err = Win32Api.RmGetList(sessionHandle, out pnProcInfoNeeded, ref pnProcInfo, processInfo, ref lpdwRebootReasons);
                if (err == 0)
                {
                    for (int i = 0; i < pnProcInfo; i++)
                    {
                        var info = processInfo[i];
                        int pid = info.Process.dwProcessId;
                        string name = string.IsNullOrWhiteSpace(info.strAppName) ? $"PID {pid}" : info.strAppName;
                        bool isProtected = MemoryOptimizerService.IsProtectedProcess(name, pid);
                        results.Add(new FileLockInfo(pid, name, info.strServiceShortName ?? string.Empty, isProtected));
                    }
                }
            }
        }
        finally
        {
            Win32Api.RmEndSession(sessionHandle);
        }

        return results;
    }
}
