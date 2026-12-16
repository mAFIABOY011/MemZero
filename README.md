# MemZero v4.0.0 — Pure Apple Liquid Glass & Native Windows Optimizer

**MemZero** is a lightweight, zero-NuGet `.NET 8` WPF Windows 11/10 **RAM, GPU/VRAM, Process, Storage, Junk/WinSxS, Startup, and Safe Debloat** utility engineered with a pure Apple Liquid Glass shell and sector-leading native Win32/NT engines.

| Property | Value |
|---|---|
| **Version / Branch** | `v4.0.0` on `master` |
| **Framework** | `.NET 8.0` (`net8.0-windows`), `C#` (`Nullable=enable`, `ImplicitUsings=enable`) |
| **UI & Tray Stack** | Pure WPF (`UseWPF=true`, zero WinForms) + native `Shell_NotifyIconW` (`Services\NativeTrayIcon.cs`) |
| **Modes** | **Liquid Glass** (Mica Alt + Fresnel rims, `Ctrl+K` palette) & **Basic (Zero-GPU)** (`SoftwareOnly`) |
| **Release Profiles** | **Installed R2R (Recommended)**: `MemZero-v4.0.0-win-x64-installer.zip` (`61.91 MB` ZIP / `145.75 MB` installed) <br> **Portable Single-File (Low-RAM)**: `MemZero-v4.0.0-portable.exe` (`138.97 MB`, uncompressed mmap) |
| **Runtime Footprint** | `87.7 MB` Private RAM in Liquid Glass (`0.0 MB` Dedicated VRAM in Basic/Idle), `17 ms` tick latency |
| **Verification** | `25/25` automated `--self-test` checks passing (`0` warnings, `0` binding errors, `0` geometry issues) |
| **Privileges & DPI** | `app.manifest`: `requireAdministrator` + `PerMonitorV2` DPI awareness |

## 9 Sector-Leading Native Engines (v4.0.0)
1. **6-Region NT Memory Engine & ISLC Dual-Guard**: `NtSetSystemInformation` across File Cache, Working Sets, Modified List, Low-Priority/Full Standby, Registry Reconciliation, and Physical Memory Combine + macOS-style Memory Pressure arc.
2. **Single-Syscall Process Engine**: `NtQuerySystemInformation(SystemProcessInformation)` `0x100` x64 buffer, Flat/Grouped/Tree views, catalog-aware PE256 `WinVerifyTrust`, graceful `SendMessageTimeoutW(WM_CLOSE)`, EcoQoS & I/O Priority.
3. **Active Responsiveness Governor**: Foreground-safe background CPU restraint (`BELOW_NORMAL_PRIORITY_CLASS`) with deterministic priority restoration.
4. **Zero-NuGet DXGI 1.4 + PDH GPU/VRAM Telemetry**: `IDXGIAdapter3::QueryVideoMemoryInfo` LUID-correlated with PDH per-process Dedicated/Shared VRAM & GPU %.
5. **Hardened Direct NTFS `$MFT` Scanner**: Read-only `FSCTL_GET_NTFS_VOLUME_DATA` + bounds-checked MFT parser, OneDrive placeholder zeroing, and automatic `\\?\` fallback.
6. **DaisyDisk-Style `SunburstDiskControl` & Staged Delete Queue**: Multi-ring radial chart + `CushionTreemapControl` + in-place post-delete recalculation.
7. **Czkawka-Grade 4-Stage Duplicate & NTFS Hardlink Engine**: Exact size -> `(VolumeSerial, FileIndex)` hardlink pre-filter -> 4 KB head/tail prehash -> cancellable `IncrementalHash` SHA-256 -> atomic `CreateHardLinkW` swap.
8. **Official WinSxS DISM, Multi-Profile Browser & Shader Cleaner**: `%SystemRoot%\System32\Dism.exe /Online /Cleanup-Image /StartComponentCleanup` (opt-in `/ResetBase`), multi-profile Chromium/Firefox cache-only paths, and 10 opt-in shader paths with `FileLockService` attribution.
9. **Autoruns-Class 6-Scope Startup Sentinel & Win11 24H2/25H2 Debloat**: 12-byte `StartupApprovedCodec` + `startup_journal.json` verbatim undo, `Schedule.Service` COM logon/boot tasks, "Hide Microsoft Signed", declarative WindowsAI Recall/Click-to-Do policies, and `SRSetRestorePointW` 24-hour throttle bypass.

## Quick Download & Install
1. **Installed R2R (Recommended — Lowest RAM & Instant Startup):** Download `MemZero-v4.0.0-win-x64-installer.zip` from [GitHub Releases](../../releases), verify against `SHA256SUMS.txt`, extract, and run `Install-MemZero.cmd` as Administrator.
2. **Portable Single-File (Low-RAM):** Download `MemZero-v4.0.0-portable.exe`, verify against `SHA256SUMS.txt`, and run directly.
3. **Uninstall:** Run `Uninstall-MemZero.cmd` or uninstall from Windows **Apps & Features**.

---

## 2. Repository & File-by-File Map

```text
FreeRam/
├── MemZero.csproj                  # .NET 8 single-file build config + embedded Assets\MemZero.ico
├── app.manifest                    # requireAdministrator + PerMonitorV2 DPI manifest
├── App.xaml                        # Global theme resources, Liquid Glass & Vista Aero control styles
├── App.xaml.cs                     # Startup, Zero-GPU check, crash handlers, Tray Icon, --self-test runner
├── MainWindow.xaml                 # Main shell: Titlebar, Floating Sidebar, 8 Tabs
├── MainWindow.xaml.cs              # DWM/Acrylic/Basic Mode switching, Mica/corners, Ctrl+F / F5, Tray sleep
├── Assets/
│   ├── MemZero_raw.png             # 3D render source image
│   └── MemZero.ico                 # Multi-res icon (16, 24, 32, 48, 64, 128, 256 px)
├── Controls/
│   └── CushionTreemapControl.cs    # Squarified cushion treemap with frozen DrawingGroup geometry cache
├── Models/
│   ├── Models.cs                   # SystemMetrics, ProcessMetric, StartupItem, DebloatFeature, AppConfig, etc.
│   └── StorageModels.cs            # StorageNode, FileCategory, ExtensionStat
├── Native/
│   └── Win32Api.cs                 # All P/Invokes ([DefaultDllImportSearchPaths(System32)])
├── Services/
│   ├── TelemetryService.cs         # GetSystemTimes, PDH GPU/VRAM, iphlpapi TCP/UDP, RAM breakdown
│   ├── MemoryOptimizerService.cs   # Working set trim, Standby purge, NtSuspend/Resume, Safe GPU/Kill
│   ├── DiagnosticsService.cs       # 7-day rotating logs (%ProgramData%\MemZero\logs), self-metrics, API test
│   ├── FileLockService.cs          # Restart Manager (rstrtmgr.dll) file-lock detector
│   ├── StorageAnalyzerService.cs   # Async disk scanner + protected-path & reparse-point delete guards
│   ├── JunkCleanerService.cs       # Temp/Cache/Shader/RecycleBin scanner & cleaner
│   ├── StartupSentinelService.cs   # Registry Run/RunOnce scanner & disable-and-kill
│   ├── DebloatService.cs           # Safe service/policy toggles with JSON backup restore
│   ├── BoostModeService.cs         # High-performance power scheme toggle + background trim
│   ├── ConfigService.cs            # Atomic JSON persistence (%ProgramData%\MemZero\config.json)
│   ├── HotkeyService.cs            # Global Ctrl+Shift+M hotkey registration
│   └── PrivilegeService.cs         # SeDebug / SeProfileSingleProcess / SeIncreaseQuota token privileges
├── ViewModels/
│   └── MainViewModel.cs            # Central MVVM coordinator, 1s/3s/5s poll timer, commands, collections
├── Views/
│   ├── MiniMonitorWindow.xaml      # Always-on-top draggable translucent RAM/CPU/Optimize pill
│   └── MiniMonitorWindow.xaml.cs   # Acrylic/Basic mode sync for the Mini Monitor pill
├── release/
│   ├── MemZero.exe                 # Slim single-file release executable
│   ├── Install-MemZero.cmd/.ps1    # Self-elevating installer (Program Files, shortcuts, Apps & Features)
│   └── Uninstall-MemZero.cmd/.ps1  # Clean uninstaller (removes task, shortcuts, files, registry)
└── .audit/
    ├── verify_report.json          # Latest --self-test benchmark & 12-check pass/fail report
    ├── contact_glass.png           # 3x3 visual contact sheet (Liquid Glass Mode)
    └── contact_basic.png           # 3x3 visual contact sheet (Basic Zero-GPU Mode)
```

---

## 3. End-to-End Runtime Workflow

1. **Startup & Elevation (`App.xaml.cs` -> `OnStartup`)**:
   - Calls `Win32Api.SetDefaultDllImportDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` to block DLL hijacking.
   - Attaches global crash handlers (`DispatcherUnhandledException`, `AppDomain.UnhandledException`, `TaskScheduler.UnobservedTaskException`) that log stack traces to `%ProgramData%\MemZero\logs\memzero_yyyyMMdd.log` (with 7-day rotation).
   - Loads `ConfigService` **before** any window is created. If `Config.IsBasicMode` is `true`, sets `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` so WPF never allocates a Direct3D surface or GPU VRAM.
   - If `--self-test` is passed on the command line, runs the automated audit suite and exits.
   - Otherwise, instantiates `MainViewModel(configService)` and `MainWindow`, sets up the WinForms `NotifyIcon` (with `Ctrl+Shift+M` global hotkey), and shows the window.

2. **Telemetry Loop & Threading (`MainViewModel.cs` + `TelemetryService.cs`)**:
   - A `DispatcherTimer` ticks every **1s** (Liquid Glass) or **3s** (Basic Mode), guarded by `Interlocked.Exchange(ref _isPolling, 1)` to prevent overlapping ticks.
   - `Task.Run(() => _telemetryService.PollSnapshot(includePdh))` runs off the UI thread:
     - **CPU %**: `Win32Api.GetSystemTimes` delta (zero startup delay).
     - **RAM Breakdown**: `GlobalMemoryStatusEx` + `GetPerformanceInfo` + `NtQuerySystemInformation(SystemMemoryListInformation)` -> `ActiveRamGb`, `StandbyRamGb`, `ModifiedRamGb`, `FreeRamGb`.
     - **GPU & VRAM (PDH)**: Single persistent `pdh.dll` query polling `\GPU Engine(*)\Utilization Percentage`, `\GPU Process Memory(*)\Dedicated Usage`, `\GPU Process Memory(*)\Shared Usage`, and `\GPU Adapter Memory(*)\Dedicated Usage`, parsing `pid_<PID>_` from instance names. Skipped in Basic Mode unless `ActiveTab == "GpuVram"`.
     - **Network**: Active NIC IPv4 bytes/sec + per-PID active socket counts via `GetExtendedTcpTable` / `GetExtendedUdpTable`.
   - Back on the UI thread:
     - Updates sparkline `PointCollection` buffers **in-place** (`UpdateSparklineBuffer`, zero per-second allocations).
     - Updates `TopRamConsumers` (Top 5 non-protected).
     - **Tab-gated UI diffing**: Only diffs `FilteredProcesses` when `ActiveTab == "Processes"`, and only rebuilds `ActiveGpuApps` / `VramConsumers` when `ActiveTab == "GpuVram"`.

3. **True Zero-Load Tray Idle Sleep**:
   - When `MainWindow` is hidden/minimized to the System Tray and `MiniMonitorWindow` is not visible, `SetTrayIdleSleep(true)` runs `SelfTrim()` (`GC.Collect(2, Optimized)` + `EmptyWorkingSet`).
   - If Auto-Optimize is **disabled**, `_pollTimer.Stop()` runs (0% CPU, 0% GPU).
   - If Auto-Optimize is **enabled**, `_pollTimer.Interval = 5s` and `PollTickAsync` calls `PollLightMemoryOnly()` (`GlobalMemoryStatusEx` only — zero process enumeration, zero PDH).
   - Restoring the window immediately resumes full telemetry with an instant snapshot.

4. **UI Modes: Liquid Glass vs. Basic (Zero-GPU)**:
   - Toggled via the top-right titlebar pill (`ToggleRenderModeCommand`) and persisted in `AppConfig.IsBasicMode`.
   - **Liquid Glass**: `DwmExtendFrameIntoClientArea(-1)` + `DWMSBT_TRANSIENTWINDOW` (`3`, Acrylic) / `SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)` fallback, directional 1px specular rims (`GlassSpecularRim`), diagonal reflection sheen, and Vista Aero glossy capsule controls.
   - **Basic Mode**: Sets `DWMSBT_NONE (1)` + `ACCENT_DISABLED (0)`, swaps `{DynamicResource}` glass brushes to flat high-contrast solid surfaces (`#111318`, `#181B22`, `#2A2F3A`), hides sparklines & diagonal sheen, throttles polling to 3s, skips PDH when not on GPU tab, and runs `SelfTrim()`.

---

## 4. Security & Safety Invariants (CRITICAL — Do Not Break)
- **DLL Search Order**: `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` in `Native\Win32Api.cs` + `SetDefaultDllImportDirectories` in `App.xaml.cs`.
- **ImmutableWhitelist (`MemoryOptimizerService.cs`)**: Protects core Windows, shell, security, and GPU driver processes (`System`, `csrss.exe`, `wininit.exe`, `winlogon.exe`, `services.exe`, `lsass.exe`, `svchost.exe`, `dwm.exe`, `explorer.exe`, `StartMenuExperienceHost.exe`, `ShellExperienceHost.exe`, `SearchHost.exe`, `TextInputHost.exe`, `ApplicationFrameHost.exe`, `WidgetBoard.exe`, `NVDisplay.Container.exe`, `nvcontainer.exe`, `atiesrxx.exe`, `atieclxx.exe`, `igfxCUIService.exe`, `igfxEM.exe`, `conhost.exe`, `RuntimeBroker.exe`, `MemZero.exe`, etc.).
- **Fail-Closed Verification**: `IsProtectedProcess` verifies the full image path via `QueryFullProcessImageName` and fails closed (`true`) if unreadable. `KillProcessSafely` also checks live `ProcessName` to prevent PID-reuse races.
- **Storage Safety (`StorageAnalyzerService.cs`)**: `IsProtectedSystemPath` blocks `Windows`, `ProgramFiles`, `ProgramFilesX86`, `ProgramData`, `Users`, `Recovery`, `$Recycle.Bin`, `System Volume Information`, `Boot`, `EFI`, UNC/device paths, and any NTFS `ReparsePoint` in the hierarchy.
- **GDI / Handle Cleanup**: `App.xaml.cs` strictly calls `Win32Api.DestroyIcon(hIcon)` after cloning the dynamic Live RAM % tray icon; `FileLockService` always calls `RmEndSession` in `finally`; `TelemetryService` disposes `_pdhQuery` via `PdhCloseQuery`.

---

## 5. Build, Verification (`--self-test`) & Release Commands

> **Important**: Never enable `PublishTrimmed` — it breaks WPF XAML reflection.

```powershell
# 1. Build Release (must be 0 warnings, 0 errors)
dotnet build MemZero.csproj -c Release --no-restore

# 2. Run automated non-destructive audit (writes .audit\verify_report.json + screenshots)
dotnet bin\Release\net8.0-windows\win-x64\MemZero.dll --self-test

# 3. Publish slim single-file executable (~67.4 MB)
dotnet publish MemZero.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true --no-restore -o ./release
```

### Installer Bundle (`.\release\`)
- `Install-MemZero.cmd` / `Install-MemZero.ps1`: Self-elevates, stops any running instance, installs `MemZero.exe` to `C:\Program Files\MemZero\`, creates Desktop & Start Menu shortcuts, and registers `HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\MemZero`.
- `Uninstall-MemZero.cmd` / `Uninstall-MemZero.ps1`: Removes `MemZeroAutoStart` scheduled task, shortcuts, `Program Files\MemZero`, and Uninstall registry entry (prompts before removing `%ProgramData%\MemZero`).

---

## 6. Implemented v3.1 Pro Capabilities
- **Process Explorer Pro**: Collapsible right-hand **Process Inspector Drawer** (`QueryFullProcessImageName`, `NtQueryInformationProcess` command line, `WinVerifyTrust` Authenticode, live TCP/UDP endpoints, CPU affinity mask, I/O priority, Soft RAM Cap), **Flat / Grouped-by-App** toggle, **10-Minute Memory Leak Watch** (`>50 MB` monotonic slope), and **File Lock Finder** (`rstrtmgr.dll`).
- **Dashboard Sparkline Tooltips**: Timestamp, metric value, and top consumer name on hover in Liquid Glass mode (hidden in Basic Mode).
- **Storage Analyzer Pro**: `\\?\` extended-length path helper, Top 100 Largest Files, Duplicate File Finder (`>1 MB` size -> 64 KB head+tail -> SHA-256), Empty Folder Finder, CSV Export, and in-place post-delete treemap recalculation.
- **Junk Cleaner Pro**: Delivery Optimization Cache, Browser Cache-Only (never touches Cookies/Logins/History), Developer Caches (`NuGet`/`npm`/`pip`), and **Dry-Run Preview**.
- **Startup Sentinel & Debloat Pro**: Reversible Windows 11 `StartupApproved\Run` binary toggle (Disable & Kill / Re-Enable), **Create System Restore Point** (`SRSetRestorePointW`), Taskbar End Task, Start Menu Ads, Delivery Optimization P2P, Preset Profiles (`Minimal`/`Balanced`/`Aggressive`), and JSON Profile Export/Import.
- **Verification**: `--self-test` passes **16/16** checks (`0` XAML binding errors, `0` exceptions, `0` geometry issues).
