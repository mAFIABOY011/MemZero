using System.Runtime.InteropServices;
using MemZero.Native;

namespace MemZero.Services;

public class BoostModeService
{
    private static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private readonly MemoryOptimizerService _optimizerService;
    private readonly object _sync = new();
    private Guid? _previousPowerScheme;

    public bool IsBoostActive { get; private set; }

    public BoostModeService(MemoryOptimizerService optimizerService)
    {
        _optimizerService = optimizerService;
    }

    public (bool Success, string Message) EnableBoost()
    {
        lock (_sync)
        {
            if (IsBoostActive)
                return (true, "Game / Focus Boost Mode is already active.");

            if (Win32Api.PowerGetActiveScheme(IntPtr.Zero, out IntPtr activePtr) == 0 && activePtr != IntPtr.Zero)
            {
                try
                {
                    _previousPowerScheme = Marshal.PtrToStructure<Guid>(activePtr);
                }
                finally
                {
                    Win32Api.LocalFree(activePtr);
                }
            }

            Guid hp = HighPerformanceGuid;
            uint powerResult = Win32Api.PowerSetActiveScheme(IntPtr.Zero, ref hp);
            IsBoostActive = true;

            var (freedMb, _) = _optimizerService.QuickOptimize();
            string powerMsg = powerResult == 0 ? "High Performance power plan activated" : "Power plan unchanged";
            return (true, $"Boost Mode ON: {powerMsg}; freed {freedMb:F1} MB RAM.");
        }
    }

    public (bool Success, string Message) DisableBoost()
    {
        lock (_sync)
        {
            if (!IsBoostActive)
                return (true, "Game / Focus Boost Mode is already off.");

            string powerMsg = "Previous power plan not captured";
            if (_previousPowerScheme.HasValue)
            {
                Guid prev = _previousPowerScheme.Value;
                uint res = Win32Api.PowerSetActiveScheme(IntPtr.Zero, ref prev);
                powerMsg = res == 0 ? "Previous power plan restored" : $"Power restore returned {res}";
                _previousPowerScheme = null;
            }

            IsBoostActive = false;
            return (true, $"Boost Mode OFF: {powerMsg}.");
        }
    }
}
