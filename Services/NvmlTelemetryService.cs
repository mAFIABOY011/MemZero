using System;
using System.Runtime.InteropServices;

namespace MemZero.Services
{
    public sealed class NvmlTelemetryService : IDisposable
    {
        private const uint LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800;
        private const uint NVML_TEMPERATURE_GPU = 0;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr hModule);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlInitV2Delegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlShutdownDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetHandleByIndexV2Delegate(uint index, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetTemperatureDelegate(IntPtr device, uint sensorType, out uint temp);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetPowerUsageDelegate(IntPtr device, out uint powerMw);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int NvmlDeviceGetFanSpeedDelegate(IntPtr device, out uint speedPct);

        private IntPtr _nvmlHandle;
        private IntPtr _deviceHandle;
        private bool _initialized;
        private bool _disposed;

        private NvmlShutdownDelegate? _shutdown;
        private NvmlDeviceGetTemperatureDelegate? _getTemp;
        private NvmlDeviceGetPowerUsageDelegate? _getPower;
        private NvmlDeviceGetFanSpeedDelegate? _getFan;

        public bool IsAvailable { get; private set; }

        public NvmlTelemetryService()
        {
            TryInitialize();
        }

        private void TryInitialize()
        {
            try
            {
                _nvmlHandle = LoadLibraryExW("nvml.dll", IntPtr.Zero, LOAD_LIBRARY_SEARCH_SYSTEM32);
                if (_nvmlHandle == IntPtr.Zero) return;

                if (!NativeLibrary.TryGetExport(_nvmlHandle, "nvmlInit_v2", out IntPtr pInit) ||
                    !NativeLibrary.TryGetExport(_nvmlHandle, "nvmlShutdown", out IntPtr pShutdown) ||
                    !NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetHandleByIndex_v2", out IntPtr pGetHandle) ||
                    !NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetTemperature", out IntPtr pGetTemp))
                {
                    CleanupNative();
                    return;
                }

                var init = Marshal.GetDelegateForFunctionPointer<NvmlInitV2Delegate>(pInit);
                _shutdown = Marshal.GetDelegateForFunctionPointer<NvmlShutdownDelegate>(pShutdown);
                var getHandle = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetHandleByIndexV2Delegate>(pGetHandle);
                _getTemp = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetTemperatureDelegate>(pGetTemp);

                if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetPowerUsage", out IntPtr pGetPower))
                    _getPower = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetPowerUsageDelegate>(pGetPower);
                if (NativeLibrary.TryGetExport(_nvmlHandle, "nvmlDeviceGetFanSpeed", out IntPtr pGetFan))
                    _getFan = Marshal.GetDelegateForFunctionPointer<NvmlDeviceGetFanSpeedDelegate>(pGetFan);

                if (init() != 0)
                {
                    CleanupNative();
                    return;
                }
                _initialized = true;

                if (getHandle(0, out _deviceHandle) != 0 || _deviceHandle == IntPtr.Zero)
                {
                    CleanupNative();
                    return;
                }

                IsAvailable = true;
            }
            catch
            {
                CleanupNative();
            }
        }

        public (bool Ok, int TempC, double PowerW, int FanPercent) SampleSensors()
        {
            if (_disposed || !IsAvailable || _deviceHandle == IntPtr.Zero || _getTemp == null)
                return (false, 0, 0, 0);

            try
            {
                int tempC = 0;
                double powerW = 0;
                int fanPct = 0;
                bool anyOk = false;

                if (_getTemp(_deviceHandle, NVML_TEMPERATURE_GPU, out uint t) == 0)
                {
                    tempC = (int)t;
                    anyOk = true;
                }
                if (_getPower != null && _getPower(_deviceHandle, out uint mw) == 0)
                {
                    powerW = Math.Round(mw / 1000.0, 1);
                    anyOk = true;
                }
                if (_getFan != null && _getFan(_deviceHandle, out uint f) == 0)
                {
                    fanPct = (int)f;
                    anyOk = true;
                }

                return (anyOk, tempC, powerW, fanPct);
            }
            catch
            {
                return (false, 0, 0, 0);
            }
        }

        private void CleanupNative()
        {
            IsAvailable = false;
            _deviceHandle = IntPtr.Zero;
            if (_initialized && _shutdown != null)
            {
                try { _shutdown(); } catch { }
                _initialized = false;
            }
            if (_nvmlHandle != IntPtr.Zero)
            {
                try { FreeLibrary(_nvmlHandle); } catch { }
                _nvmlHandle = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CleanupNative();
        }
    }
}
