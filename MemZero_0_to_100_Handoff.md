# MemZero v4.1.0 — 0 to 100% Complete Engineering Handoff & Kernel Reference

> **Purpose of this document**: Give any incoming Windows / C# / systems engineer **100% end-to-end control** over MemZero—from WPF visual architecture and MVVM threading down to every Win32 P/Invoke, NT kernel syscall, NTFS `$MFT` byte offset, security guard, debugging harness, dead-code hygiene rule, and dual-profile release pipeline.

---

## 1. Executive Summary & Quick Facts

| Property | Value (Verified on `master` @ `0a258a9` / `v4.1.0`) |
|---|---|
| **Repository & Release** | [mAFIABOY011/MemZero](https://github.com/mAFIABOY011/MemZero) — Release [v4.1.0](https://github.com/mAFIABOY011/MemZero/releases/tag/v4.1.0) |
| **Stack & Framework** | `.NET 8.0` (`net8.0-windows`), `C# 12`, WPF (`UseWPF=true`), **zero external NuGet packages**, **zero WinForms** (`System.Windows.Forms` is never loaded) |
| **Target Architecture** | `win-x64` (`SYSTEM_PROCESS_INFORMATION_X64` assumes x64 struct offsets; see Section 6) |
| **Manifest & Privileges** | `app.manifest`: `requireAdministrator` + `PerMonitorV2` DPI awareness + `Windows 10/11` compatibility |
| **UI Architecture** | **Apple Liquid Glass** (Layer 1 opaque dark content cards + Layer 2 Mica Alt / Acrylic floating chrome + Fresnel hairline rims, `Ctrl+K` Command Palette) + **Basic (Zero-GPU)** `RenderMode.SoftwareOnly` mode |
| **Build Profiles** | **Installed R2R (Recommended)**: `MemZero-v4.1.0-win-x64-installer.zip` (`PublishSingleFile=false, PublishReadyToRun=true`) <br> **Portable Single-File (Low-RAM)**: `MemZero-v4.1.0-portable.exe` (`PublishSingleFile=true, PublishReadyToRun=false, EnableCompressionInSingleFile=false`) |
| **Why Compression + R2R Is Banned** | Combining `PublishSingleFile=true` + `PublishReadyToRun=true` + `EnableCompressionInSingleFile=true` (used in v3.1) forces .NET 8 to decompress R2R payloads into private working set (`135–149 MB`). Separate profiles drop R2R RAM to `~88–112 MB` (`0.0 MB` VRAM in Basic/Idle). |
| **Verification Gates** | `dotnet build MemZero.csproj -c Release --no-restore`: **0 warnings, 0 errors** <br> `--self-test`: **28/28** checks + **16/16** `FunctionDebuggerService` checks passing (`0` binding errors, `0` geometry issues, `0` exceptions) |

> **Hard Build Rules — NEVER Violate**:
> 1. **NEVER enable `PublishTrimmed`**: WPF XAML reflection/bindings break at runtime.
> 2. **NEVER add `<UseWindowsForms>true</UseWindowsForms>`**: MemZero uses pure Win32 `Shell_NotifyIconW` (`Services\NativeTrayIcon.cs`) and `Microsoft.Win32.OpenFolderDialog` to avoid loading `System.Windows.Forms` + `System.Drawing` into RAM/GDI.
> 3. **NEVER bypass `DllImportSearchPath.System32`**: All P/Invokes and dynamic native loads (`nvml.dll`) enforce System32-only search to block DLL sideloading.

---

## 2. Complete Repository File Map

```text
FreeRam/
├── MemZero.csproj                         # .NET 8 WPF build config, DebugType=none, ServerGC=false, embedded icon
├── app.manifest                           # requireAdministrator UAC + PerMonitorV2 DPI awareness
├── LICENSE                                # MIT License
├── README.md                              # Public user overview & installation guide
├── MemZero_0_to_100_Handoff.md            # This complete developer handoff document
├── App.xaml                               # Apple Dark HIG tokens, Control Layer rims, One-Way/Two-Way styles, BoolToVis
├── App.xaml.cs                            # Startup, Basic Mode software force, crash handlers, --self-test (28 checks)
├── MainWindow.xaml                        # Main shell: Chrome, Sidebar, ContentControl lazy tabs, 8 Templates, Ctrl+K Palette
├── MainWindow.xaml.cs                     # DWM Mica Alt/Acrylic/Basic switching, WM_SETTINGCHANGE, shortcuts, ContextMenu/Tree events
├── Assets/
│   ├── MemZero_raw.png                    # High-res 3D glass torus icon source
│   └── MemZero.ico                        # Multi-res icon (16, 24, 32, 48, 64, 128, 256 px)
├── Models/
│   ├── Models.cs                          # ObservableObject, SystemMetrics, ProcessMetric, StartupItem, DebloatFeature, AppConfig, MemoryCleanMask, ProcessInspectorInfo, DebloatBackupState
│   └── StorageModels.cs                   # StorageNode, ExtensionStat, ScanProgress, JunkCategoryItem, DuplicateFileGroup
├── Native/
│   └── Win32Api.cs                        # All Win32 / NT / PDH / Wintrust / RestartManager / Iphlpapi / Shell P/Invokes & structs
├── Services/
│   ├── PrivilegeService.cs                # AdjustTokenPrivileges: SeProfileSingleProcessPrivilege & SeIncreaseQuotaPrivilege
│   ├── DiagnosticsService.cs              # %ProgramData%\MemZero\logs\memzero_yyyyMMdd.log writer, 7-day rotation, self-metrics, API self-test
│   ├── ConfigService.cs                   # Thread-safe atomic .tmp -> File.Move persistence for config.json & debloat_backup.json
│   ├── MemoryOptimizerService.cs          # 6-region NT memory engine, ISLC dual-guard, ImmutableWhitelist, Kill/Suspend/Affinity/IoPrio/EcoQoS/Cap, Safe GPU close
│   ├── TelemetryService.cs                # Single-syscall SystemProcessInformation (0x100 x64), PDH LUID GPU/VRAM, iphlpapi sockets, RAM breakdown, Leak Watch, Catalog Trust
│   ├── DxgiAdapterTelemetry.cs            # Zero-NuGet COM IDXGIFactory1 / IDXGIAdapter1 / IDXGIAdapter3::QueryVideoMemoryInfo
│   ├── NvmlTelemetryService.cs            # Optional driver-free nvml.dll loader (LOAD_LIBRARY_SEARCH_SYSTEM32) for Temp °C, Power W, Fan %
│   ├── ActiveResponsivenessGovernor.cs    # ProBalance-class foreground-safe background CPU priority + optional EcoQoS governor
│   ├── BoostModeService.cs                # High Performance power scheme switcher (powercfg GUID 8c5e7fda-...) + Governor integration
│   ├── FileLockService.cs                 # Restart Manager (rstrtmgr.dll) locking-PID detector
│   ├── NtfsMftScanner.cs                  # Hardened read-only raw volume (\\.\X:) $MFT parser, OneDrive placeholder zeroing, \\?\ fallback
│   ├── StorageAnalyzerService.cs          # Extended-path \\?\ async scanner, MFT dispatch, IsProtectedSystemPath + ReparsePoint guards, Top 100 / Empty / CSV
│   ├── DuplicateDeduplicator.cs           # Czkawka-grade 4-stage duplicate pipeline + Reference Folders + CreateHardLinkW atomic swap
│   ├── JunkCleanerService.cs              # Official %SystemRoot%\System32\Dism.exe WinSxS cleanup, multi-profile browser cache-only, 10 shader paths + lock attribution
│   ├── StartupApprovedCodec.cs            # Exact 12-byte Task Manager REG_BINARY codec + %ProgramData%\MemZero\startup_journal.json verbatim undo
│   ├── StartupSentinelService.cs          # 6-scope Autoruns sentinel (HKCU/HKLM/Run32/UserFolder/CommonFolder/ITaskService COM) + async PE256 Trust + Hide MS Signed
│   ├── DebloatService.cs                  # Declarative Win11 24H2/25H2 WindowsAI/Telemetry/Policy toggles, Presets, JSON Export/Import, SRSetRestorePointW 24h fix
│   ├── NativeTrayIcon.cs                  # Pure Win32 Shell_NotifyIconW, TaskbarCreated recovery, Win32 popup menu, CreateIconFromResourceEx + DestroyIcon
│   ├── HotkeyService.cs                   # Global Ctrl+Shift+M hotkey via HwndSource hook
│   └── FunctionDebuggerService.cs         # Interactive 16-point UI/button/toggle debugger checking %ProgramData%\MemZero\logs\ after each action
├── Controls/
│   ├── CushionTreemapControl.cs           # Squarified cushion treemap with frozen DrawingGroup cache + lightweight hover overlay
│   └── SunburstDiskControl.cs             # DaisyDisk-style multi-ring radial chart with frozen DrawingGroup cache, <1.5° consolidation & center up-nav
├── ViewModels/
│   └── MainViewModel.cs                   # Master MVVM ViewModel orchestrating timers, Tray Idle Sleep, all 8 tabs, commands & thread-safe Log()
├── Views/
│   ├── MiniMonitorWindow.xaml(.cs)        # Always-on-top compact floating pill (DWMSBT_TRANSIENTWINDOW / SoftwareOnly sync)
├── .github/workflows/ci-release.yml       # GitHub Actions CI (-warnaserror + --self-test) & dual-profile Release publisher on tag v*
├── packaging/                             # winget 1.12.0 manifests (mAFIABOY011.MemZero.*.yaml) + submission README
└── release/                               # Install-MemZero.ps1/.cmd, Uninstall-MemZero.ps1/.cmd, SHA256SUMS.txt & build outputs
```

---

## 3. End-to-End Runtime Architecture & Threading Model

### 3.1 Startup Sequence (`App.xaml.cs -> OnStartup`)
1. **Default DLL Search Enforcement**: `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` runs at assembly load (`Win32Api.cs` / `NvmlTelemetryService.cs`).
2. **Global Crash Handlers**: Attaches `DispatcherUnhandledException`, `AppDomain.UnhandledException`, and `TaskScheduler.UnobservedTaskException` to log full stack traces via `DiagnosticsService.LogException` into `%ProgramData%\MemZero\logs\memzero_yyyyMMdd.log` (with automatic 7-day rotation).
3. **Config Pre-Load & Zero-GPU Early Gate**: Instantiates `ConfigService` (`%ProgramData%\MemZero\config.json`) *before* any WPF window or D3D surface is created. If `configService.Config.IsBasicMode == true`, sets `RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly` immediately so WPF allocates **0 MB Dedicated GPU VRAM**.
4. **CLI Audit Gate (`--self-test`) vs Interactive UI**:
   - In normal mode: initializes `MainViewModel` -> `MainWindow` -> `NativeTrayIcon` -> shows `MainWindow`.
   - In `--self-test` mode: attaches `BindingTraceListener` + calls `PresentationTraceSources.Refresh()`, shows `MainWindow` with audit gradient backdrop, runs all **28** automated checks (including the 16-point `FunctionDebuggerService`), captures Glass/Basic renders into `.audit\screen_*.png`, writes `.audit\verify_report.json` + `.audit\function_debug_report.json`, and exits with `Environment.ExitCode = allPassed ? 0 : 1`.

### 3.2 Rendering & Accessibility Sync (`MainWindow.xaml.cs` / `Views\MiniMonitorWindow.xaml.cs`)
- **2-Layer Apple Liquid Glass Architecture (`App.xaml`)**:
  - **Layer 1 (Content Layer — ALWAYS Opaque)**: `#FF121214` (`ContentBaseBrush`), `#FF1C1C1E` (`ContentCardBrush`), `#FF2C2C2E` (`ContentElevatedBrush`), `#1FFFFFFF` (`ContentHairlineBrush`), `#F2EBEBF5` (`TextPrimary`). Zero drop shadows or translucent glass on `DataGrid` / metric cards.
  - **Layer 2 (Control Layer — Floating `.regular` Chrome)**: Sidebar dock (`CornerRadius=14`, concentric nav pills `CornerRadius=10`), toolbar pills, `MiniMonitorWindow`, and `Ctrl+K` Command Palette using `LiquidGlassChromeBg` + vertical gradient `LiquidGlassFresnelRim`.
- **DWM Ordering & Windows 10 Fallback (`ApplyRenderMode`)**:
  - Sets `DWMWA_USE_IMMERSIVE_DARK_MODE (20)` **BEFORE** `DWMWA_SYSTEMBACKDROP_TYPE (38)`.
  - `MainWindow` requests `DWMSBT_TABBEDWINDOW (4)` (Mica Alt); `MiniMonitorWindow` requests `DWMSBT_TRANSIENTWINDOW (3)` (Acrylic). If `DwmSetWindowAttribute` returns non-zero (Windows 10), falls back to `SetWindowCompositionAttribute(ACCENT_ENABLE_ACRYLICBLURBEHIND)`.
  - Switching to Basic Mode sets `DWMSBT_NONE (1)`, `ACCENT_DISABLED`, opaque brushes, hides sparklines/glass reflections, slows telemetry from 1s -> 3s, skips PDH/NVML (unless on `GpuVram` tab), and triggers `SelfTrim()`.
- **Accessibility Auto-Sync**: Hooks `WM_SETTINGCHANGE` (`WndProc`) and `SystemParameters.StaticPropertyChanged` (`HighContrast`); if `HKCU\...\Themes\Personalize\EnableTransparency == 0` or `SystemParameters.HighContrast == true`, automatically switches into Basic Mode.

### 3.3 Lazy Visual Trees, Threading & Tray Idle Sleep (`MainViewModel.cs`)
- **Lazy Tabs**: `MainWindow.xaml` uses a single `ContentControl x:Name="TabContentHost"` whose `ContentTemplate` swaps via `DataTrigger` on `ActiveTab`. Off-screen tabs consume zero WPF visual tree memory; all `DataGrid`, `ListBox`, and `TreeView` controls enable `VirtualizingPanel.IsVirtualizing="True"`.
- **Background Polling & Re-Entrancy Guards**:
  - `_pollTimer` (`DispatcherTimer`): 1s in Liquid Glass, 3s in Basic Mode, 5s (lightweight `GlobalMemoryStatusEx` only) or **Stopped** (0% CPU, 0% GPU) in Tray Idle Sleep (`SetTrayIdleSleep`).
  - `_isMainHiddenInTray` + `_miniMonitor.IsVisibleChanged` synchronize Tray Idle Sleep when either window opens or hides.
  - `Interlocked.Exchange` guards (`_isPolling`, `_isOptimizing`, `_isBoosting`, `_isJunkBusy`, `_isDebugging`) prevent overlapping concurrent runs.
- **Thread-Safe Logging (`MainViewModel.Log`)**: Writes synchronously to `DiagnosticsService.LogInfo` (disk log) and marshals `ActivityLogs.Insert(0, ...)` onto `Application.Current.Dispatcher` when called from background threads.

---

## 4. Exhaustive Feature & Function Guide (Tab by Tab)

### Tab 1: System Dashboard (`DashboardTemplate`)
- **Telemetry Metrics (`TelemetryService`)**:
  - CPU % via `GetSystemTimes` kernel/user/idle deltas (avoids expensive startup WMI/PerformanceCounter enumeration).
  - Physical RAM composition (`Active`, `Standby`, `Modified`, `Free`) via `GetPerformanceInfo` + `NtQuerySystemInformation(SystemMemoryListInformation = 80)`.
  - **Memory Pressure (`Healthy` `#30D158`, `Moderate` `#FF9F0A`, `Critical` `#FF453A`)**: Derived from available RAM, Standby availability, Modified page load, and Commit Charge ratio.
  - **Network & Disk I/O**: `NetworkInterface.GetAllNetworkInterfaces()` delta (`KB/s`) + summed `SYSTEM_PROCESS_INFORMATION_X64` read/write transfer deltas (`MB/s`).
  - **Interactive Sparklines**: Reuses 5 pre-allocated `PointCollection` buffers in place (zero per-second allocations) + maintains 60 `SparklineSample(Timestamp, Value, TopConsumer)` history points for hover tooltips.
- **Actions**:
  - **Quick Optimize (`QuickOptimizeCommand` / `Ctrl+Shift+M`)**: Calls `MemoryOptimizerService.QuickOptimize()` — trims working sets of all non-protected, non-excluded processes (`EmptyWorkingSet` + `SetProcessWorkingSetSize(-1, -1)`), then executes `MemoryEmptyWorkingSets (2)`, `MemoryFlushModifiedList (3)`, `MemoryPurgeStandbyList (4)`, and `SystemFileCacheInformation (21)`.
  - **Purge Standby List (`PurgeStandbyCommand`)**: Executes `MemoryPurgeStandbyList (4)` *only* (does not touch active app working sets). Requires `SeProfileSingleProcessPrivilege`.
  - **6-Region Clean (`CleanMemoryRegionsCommand`)**: Executes `CleanMemoryRegions(Config.CleanMask)` in safe NT sequence (`SystemFileCacheInformationEx (81)` -> `MemoryEmptyWorkingSets (2)` -> opt-in `MemoryFlushModifiedList (3)` -> `MemoryPurgeLowPriorityStandbyList (5)` or full `MemoryPurgeStandbyList (4)` -> `SystemRegistryReconciliationInformation (155)` -> `SystemCombinePhysicalMemoryInformation (130)` returning `PagesCombined`).
  - **Game / Focus Boost (`ToggleBoostCommand`)**: `BoostModeService` saves active `powercfg` GUID via `PowerGetActiveScheme`, activates High Performance (`8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c`) via `PowerSetActiveScheme`, runs `QuickOptimize()`, and restores the saved scheme on disable/exit.
  - **Restart Explorer (`RestartExplorerCommand`)**: Kills `explorer.exe` and relaunches via shell execution.

### Tab 2: Process Explorer Pro (`ProcessesTemplate`)
- **Single-Syscall Enumeration (`TelemetryService.PollSnapshot`)**: Calls `NtQuerySystemInformation(SystemProcessInformation = 5)` into a persistent unmanaged HGlobal buffer (`_processBuffer`, auto-resizing on `STATUS_INFO_LENGTH_MISMATCH = 0xC0000004`), reading exact `WorkingSetPrivateSize`, `CreateTime`, `UserTime + KernelTime`, `InheritedFromUniqueProcessId`, `HandleCount`, and `Read/WriteTransferCount`.
- **Views (`Flat | Grouped | Tree`)**:
  - `Flat`: Direct PID rows sorted by Private Working Set (`PWS`).
  - `Grouped`: Aggregates multi-process apps (Chrome/Edge/IDE) by normalized name showing instance count, combined PWS/CPU/GPU/VRAM.
  - `Tree`: `MainViewModel.BuildProcessTree` builds hierarchy via `ParentPid` **strictly guarded by `parent.CreateTime <= child.CreateTime` and a visited `HashSet<int>`** to eliminate circular cycles from PID reuse.
- **10-Minute Memory Leak Watch (`EvaluateLeakSlope`)**: Samples PWS every 30s (max 20 samples = 10 min ring buffer per PID) and flags sustained monotonic growth `> 50 MB` (`IsLeakWarning = true` -> rose `Leak` pill + Dashboard badge).
- **Slide-Out Process Inspector Drawer (`InspectSelectedProcess`)**:
  - **Full Path & Command Line**: `QueryFullProcessImageName` + `NtQueryInformationProcess(ProcessCommandLineInformation = 60)` (gracefully returns `"Protected / Unavailable"` on PPL/kernel processes).
  - **Digital Signature (`VerifyExecutableTrust`)**: Runs `WinVerifyTrust` embedded check; on `TRUST_E_NOSIGNATURE (0x800B0100)` falls back to `CryptCATAdminAcquireContext2("SHA256")` -> `CryptCATAdminCalcHashFromFileHandle2` -> `CryptCATAdminEnumCatalogFromHash` -> `WinVerifyTrustCatalog`, returning `ValidEmbedded`, `ValidCatalog`, `Unsigned`, `InvalidOrUntrusted`, or `Missing`.
  - **Live Sockets**: Queries `GetExtendedTcpTable` / `GetExtendedUdpTable` filtered to `targetPid`.
  - **Controls (all `ImmutableWhitelist` guarded)**: CPU Affinity (`SetProcessAffinityMask`), I/O Priority (`NtSetInformationProcess(33)`), Soft RAM Cap (`SetProcessWorkingSetSizeEx`), and Win11 Efficiency Mode / EcoQoS (`SetProcessInformation(ProcessPowerThrottling = 4)` + `IDLE_PRIORITY_CLASS`).
- **Context Menu & Toolbars**:
  - `Trim`, `Suspend` (`NtSuspendProcess`), `Resume` (`NtResumeProcess`), `Kill` (enumerates visible top-level windows -> `SendMessageTimeoutW(WM_CLOSE, SMTO_ABORTIFHUNG, 2000ms)` -> waits 1500ms -> `Process.Kill`; skips wait on windowless console processes), `Open File Location`, `Add to Exclusions`, `Set Priority` submenu, and **Find File Lock (`FileLockService`)** using Restart Manager (`RmStartSession` / `RmRegisterResources` / `RmGetList` / `RmEndSession`).

### Tab 3: GPU & VRAM Manager (`GpuVramTemplate`)
- **Zero-NuGet DXGI 1.4 (`DxgiAdapterTelemetry`)**: Calls `CreateDXGIFactory1` -> `EnumAdapters1` (skipping `DXGI_ADAPTER_FLAG_SOFTWARE = 0x2`) -> `IDXGIAdapter3::QueryVideoMemoryInfo` (slot 14) for `Budget` / `DedicatedVideoMemory` / `AdapterLuid`. (Never creates a D3D device; releases every COM RCW deterministically via `Marshal.ReleaseComObject`).
- **Driver-Free NVIDIA NVML (`NvmlTelemetryService`)**: Loads `nvml.dll` strictly via `LoadLibraryExW(..., LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800)` resolving `nvmlInit_v2`, `nvmlDeviceGetHandleByIndex_v2`, `nvmlDeviceGetTemperature`, `nvmlDeviceGetPowerUsage` (mW -> W), `nvmlDeviceGetFanSpeed` (%), and `nvmlShutdown` in `Dispose()`. Fails silently on AMD/Intel/VMs (`IsAvailable = false`).
- **PDH Per-Process Engine & Memory (`TelemetryService.CollectPdhGpuAndVram`)**: Polls `\GPU Engine(*)\Utilization Percentage`, `\GPU Process Memory(*)\Dedicated Usage`, `\GPU Process Memory(*)\Shared Usage`, and `\GPU Adapter Memory(*)\Dedicated Usage`.
  - **Key Fix in v4.1.0**: Filters PDH instances strictly by hardware `PdhLuidKey` (`MatchesHardwareLuid`) and refreshes PDH wildcard counters every 10s + on manual Refresh (`RefreshGpuVramAsync`), eliminating virtual-adapter VRAM inflation and discovering new processes immediately.
- **Actions**: `Refresh` (live async DXGI + PDH + NVML poll), `Close All Active GPU Apps`, `Safe GPU Optimize` (lists non-protected, non-excluded VRAM consumers and reclaims VRAM after confirmation), and per-row `Close` / `Exclude`.

### Tab 4: Storage Analyzer Pro (`StorageTemplate`)
- **Hardened Direct NTFS `$MFT` Engine (`NtfsMftScanner`)**:
  - For local fixed NTFS drive roots (`X:\`), opens `\\.\X:` **strictly read-only** (`GENERIC_READ`), calls `DeviceIoControl(FSCTL_GET_NTFS_VOLUME_DATA = 0x00090064)`, reads MFT Record 0, decodes non-resident `$DATA (0x80)` mapping-pair runs, and parses records with 64-bit bounds checks on USA fixup arrays (`usaOffset >= 42`, sector end == `usn`) and attributes (`attrLen >= 16`).
  - Handles extension records via Base FRN (`0x20`), prefers Win32/POSIX `$FILE_NAME` over DOS 8.3, and zeroes `AllocatedSize` on OneDrive cloud placeholders (`FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000`).
  - Falls back automatically to `Standard Walk` (`\\?\` extended-length `StorageAnalyzerService.ScanRecursive`) when non-elevated, on subfolders, or on ReFS/exFAT/FAT32/UNC paths.
- **Dual Visualizations (`CushionTreemapControl` & `SunburstDiskControl`)**:
  - Both cache base geometry in frozen `DrawingGroup`s (`MouseMove` repaints *only* the hover highlight overlay).
  - `SunburstDiskControl` draws 4 concentric radial rings, consolidates `< 1.5°` arcs into `"Other small items"`, drills down on folder click, navigates up on center hub click, and syncs with `StorageTree` (`Mode=OneWay` on `Run.Text`).
- **Sub-Views & Staged Delete Queue**:
  - Tabs: `Extensions`, `Largest 100` (with `Stage`), `Duplicates` (`DuplicateDeduplicator`), and `Staged Queue`.
  - **Czkawka-Grade 4-Stage Duplicate Pipeline (`DuplicateDeduplicator`)**: (1) Exact byte size (`>= 1 MB`) -> (2) `GetFileInformationByHandle` `(VolumeSerialNumber, FileIndex)` hardlink pre-filter -> (3) Pooled `4 KB` head + `4 KB` tail `SHA256.HashData` -> (4) Cancellable streaming `IncrementalHash` SHA-256. Supports **Protected Reference Folders** and crash-safe **NTFS Hardlink Swap** (`CreateHardLinkW` with `NumberOfLinks < 1022` guard and warning dialog).
  - `Empty Dirs` & `Export CSV` + `Staged Queue` (`Recycle Staged` via `SHFileOperation(FOF_ALLOWUNDO)` or `Delete Staged`, updating parent `StorageNode` sizes and redrawing Treemap/Sunburst in place).

### Tab 5: Junk Cleaner & Official WinSxS DISM (`JunkTemplate`)
- **Official WinSxS Component Store (`RunWinSxSCleanupAsync`)**: Launches `%SystemRoot%\System32\Dism.exe /Online /Cleanup-Image /StartComponentCleanup` with redirected stdout percentage parsing and cancellation. `/ResetBase` is behind an opt-in switch with a warning that existing updates become permanent. MemZero **never** deletes files inside `C:\Windows\WinSxS` directly.
- **Multi-Profile Browser Cache-Only (`BuildBrowserCacheOnlyPaths`)**: Discovers `Default` and `Profile *` under Chrome, Edge, and Brave (`Cache\Cache_Data`, `Code Cache`, `GPUCache` only) and Firefox `Profiles\*\cache2`. **Strictly never touches `Cookies`, `Login Data`, `History`, `Bookmarks`, or `Extensions`**.
- **10 Opt-In Shader Cache Directories**: Unchecked by default (`D3DSCache`, `Microsoft\DirectX Shader Cache`, `NVIDIA\DXCache`, `GLCache`, `LocalLow\NVIDIA\PerDriverVersion\DXCache`, `AMD\DXCache`, `VkCache`, `Intel\ShaderCache`, `LocalLow\Intel\ShaderCache`, `VulkanCache`). Un-deletable active handles trigger `FileLockService` attribution (`LastLockedDetails`) cleanly without crashing cleanup.
- **Dry-Run Preview (`PreviewJunkCommand`)**: Lists up to 200 matching files and sizes read-only before deletion.

### Tab 6: Autoruns-Class 6-Scope Startup Sentinel (`StartupTemplate`)
- **6 Enumerated Scopes**:
  1. `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (`StartupApproved\Run`)
  2. `HKLM\...\Run` via explicit `RegistryView.Registry64` (`StartupApproved\Run`)
  3. `HKLM\SOFTWARE\WOW6432Node\...\Run` (`StartupApproved\Run32`)
  4. User Startup Folder (`StartupApproved\StartupFolder`)
  5. Common Startup Folder (`StartupApproved\StartupFolder`)
  6. Non-Microsoft Scheduled Tasks with `LogonTrigger` or `BootTrigger` via `Schedule.Service` COM (`IRegisteredTask.Enabled` with read-back verification + strict `Marshal.FinalReleaseComObject`).
- **12-Byte Codec & Verbatim Journal Undo (`StartupApprovedCodec`)**: Implements Windows Task Manager's exact 12-byte `REG_BINARY` schema (`0x02` + 11 zero bytes = enabled; `0x03 00 00 00` + 8-byte little-endian UTC `FILETIME` = disabled; `<12` bytes = `UnknownStub`). Snapshots prior binary blobs or task states into `%ProgramData%\MemZero\startup_journal.json` so **Undo** (`RestoreStartupCommand`) restores the original timestamp/state verbatim without deleting Run values or shortcuts.
- **Signature Verification & Filtering**: Background `VerifyStartupSignaturesAsync` caches catalog-aware trust badges (`Microsoft Signed`, `ValidEmbedded`, `ValidCatalog`, `Unsigned`, `Missing Target` strictly checked on verified fixed local drives) and powers the **Hide Microsoft Signed** toggle.

### Tab 7: Safe Windows 11 24H2/25H2 Debloat & Restore Point (`DebloatTemplate`)
- **Declarative Policy Catalog (`DebloatService.Win11PolicyCatalog`)**: Covers `recall_ai` (`AllowRecallEnablement=0`, `DisableAIDataAnalysis=1`), `click_to_do` (`DisableClickToDo=1`), `paint_cocreator` (`DisableCocreator=1`), `telemetry` (`AllowTelemetry=0` + `DiagTrack`), `consumer_apps` (`DisableWindowsConsumerFeatures=1`), `do_p2p` (`DODownloadMode=0`), `start_ads` (`Start_IrisRecommendations=0`), `taskbar_end_task` (`TaskbarEndTask=1`), `widgets` (`AllowNewsAndInterests=0`), and `xbox`.
- **Presets & Backup**: `Minimal`, `Balanced`, `Aggressive` presets + `Export`/`Import` JSON profile + automatic state backup in `%ProgramData%\MemZero\debloat_backup.json`. Never disables Defender, Security Updates, or Clipboard History (`Win+V`).
- **SRSetRestorePointW 24-Hour Throttle Bypass (`CreateSystemRestorePoint`)**: Temporarily sets `HKLM\...\SystemRestore\SystemRestorePointCreationFrequency = 0`, invokes `SRSetRestorePointW`, verifies `status.nStatus == 0`, and restores/deletes the prior registry value in `finally`.

### Tab 8: Settings, Exclusions, Diagnostics & Installer
- **Auto-Optimization & Guards**: Free RAM % threshold, X-minute interval, ISLC Dual-Guard (`MinStandbyMb >= 1024 && FreePlusZeroMb < 3500`, 30s cooldown), Active Responsiveness Governor toggle, Minimize to Tray, Live RAM % Tray Icon toggle, and **Start with Windows (Elevated, No UAC Prompt)** (`schtasks.exe /Create /TN "MemZeroAutoStart" /RL HIGHEST`).
- **Exclusions (`ConfigService`)**: Process exclusion list persisted atomically in `%ProgramData%\MemZero\config.json` (plus non-elevated `UnauthorizedAccessException` safe handling if `%ProgramData%\MemZero` ACLs restrict a standard user).
- **Diagnostics & Self-Test Card**: Displays real-time tick latency (ms), MemZero Private RAM, Open Handles, and GDI count; buttons for **Open Log Folder**, **Run API Self-Test**, and **Run Function Debugger**.

---

## 5. Security Invariants (Fail-Closed Contracts)

| Invariant | Implementation & Locations |
|---|---|
| **1. System32-Only DLL Loading** | `[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` globally + `LoadLibraryExW("nvml.dll", IntPtr.Zero, LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x800)` in [NvmlTelemetryService.cs](Services/NvmlTelemetryService.cs). |
| **2. Fail-Closed Process Whitelist** | `MemoryOptimizerService.ImmutableWhitelist` protects `System`, `smss`, `csrss`, `wininit`, `winlogon`, `services`, `lsass`, `LsaIso`, `svchost`, `dwm`, `explorer`, `StartMenuExperienceHost`, `ShellExperienceHost`, `SearchHost`, `TextInputHost`, `ApplicationFrameHost`, `WidgetBoard`, `NVDisplay.Container`/`nvcontainer`, `atiesrxx`/`atieclxx`, `igfxCUIService`/`igfxEM`, Defender services, and `MemZero.exe`. If `QueryFullProcessImageName` fails on a whitelisted name, `IsProtectedProcess` **fails closed (`return true`)**. |
| **3. Anti-PID-Reuse Verification** | `KillProcessSafely`, `TrimProcessWorkingSet`, `ActiveResponsivenessGovernor`, and `CloseNonCriticalGpuApps` re-verify live `ProcessName` and `CreateTime` against the snapshot before opening/terminating handles. |
| **4. Destructive Storage Guards** | `StorageAnalyzerService.IsProtectedSystemPath` blocks `\\?\` / `\\.\`, drive roots, `Windows`, `Program Files`, `ProgramData`, `Users`, `Recovery`, `$Recycle.Bin`, `System Volume Information`, `Boot`, and `EFI`. `HasReparsePointInHierarchy` + `FileAttributes.ReparsePoint` checks prevent junction/symlink traversal attacks in Storage, Startup, Junk, and Hardlink deduplication. |
| **5. Zero Handle / GDI / COM Leaks** | `NativeTrayIcon` calls `Win32Api.DestroyIcon` on every replaced dynamic RAM icon; `TelemetryService` frees `_processBuffer` and calls `PdhCloseQuery`; `DxgiAdapterTelemetry` and `StartupSentinelService` call `Marshal.ReleaseComObject` / `Marshal.FinalReleaseComObject` inside `finally`; `VerifyExecutableTrust` releases catalog contexts in `finally`. |

---

## 6. Kernel, NT & Low-Level Reference + Developer Watchlist

### Verified Kernel / NT Constants ([Win32Api.cs](Native/Win32Api.cs))
- **`NtQuerySystemInformation` Class `5`**: `SystemProcessInformation` with `SYSTEM_PROCESS_INFORMATION_X64` (`Size = 0x100`, `NextEntryOffset @ 0x00`, `WorkingSetPrivateSize @ 0x08`, `CreateTime @ 0x20`, `UserTime @ 0x28`, `KernelTime @ 0x30`, `ImageNameLength @ 0x38`, `ImageNameBuffer @ 0x40`, `UniqueProcessId @ 0x50`, `InheritedFromUniqueProcessId @ 0x58`, `HandleCount @ 0x60`, `WorkingSetSize @ 0x90`, `ReadTransferCount @ 0xE8`, `WriteTransferCount @ 0xF0`). Loop expands buffer on `STATUS_INFO_LENGTH_MISMATCH (0xC0000004)`.
- **Memory Cleaning (`NtSetSystemInformation`)**:
  - `21` (`SystemFileCacheInformation`) & `81` (`SystemFileCacheInformationEx`)
  - `80` (`SystemMemoryListInformation`): `MemoryEmptyWorkingSets = 2`, `MemoryFlushModifiedList = 3`, `MemoryPurgeStandbyList = 4`, `MemoryPurgeLowPriorityStandbyList = 5`
  - `130` (`SystemCombinePhysicalMemoryInformation` with `MEMORY_COMBINE_INFORMATION_EX`)
  - `155` (`SystemRegistryReconciliationInformation`)
- **Process Controls**: `NtQueryInformationProcess(60)` (`ProcessCommandLineInformation`), `NtSetInformationProcess(33)` (`ProcessIoPriority`), `SetProcessInformation(..., 4, ...)` (`ProcessPowerThrottling` EcoQoS), `NtSuspendProcess` / `NtResumeProcess`.
- **Direct NTFS IOCTL**: `FSCTL_GET_NTFS_VOLUME_DATA = 0x00090064` (`NtfsMftScanner.cs`).

### Known Kernel / Architectural Caveats for Incoming Developers
1. **Strict `x64` Dependency**: `SYSTEM_PROCESS_INFORMATION_X64` uses hardcoded x64 offsets. Porting MemZero to `win-arm64` is clean because struct layout matches ARM64 pointer widths, whereas 32-bit `win-x86` is **not** supported without separate pointer-sized layouts.
2. **Elevation Boundaries**: Under `dotnet MemZero.dll --self-test` (non-elevated developer shells), `SeProfileSingleProcessPrivilege` and `\\.\C:` raw volume open return `AccessDenied`, triggering expected safe fallbacks (`Standard Walk` in Storage; `WARN` privilege log on Standby Purge). Running `MemZero.exe` elevated exercises kernel paths in full.
3. **PDH vs `D3DKMTQueryStatistics` Upgrade Path**: Current per-process Dedicated VRAM reads PDH `\GPU Process Memory(*)\Dedicated Usage` filtered by hardware DXGI LUID (which reflects per-process WDDM local commitment). For sub-millisecond true WDDM segment residency without 10s PDH wildcard refresh lag, the next clean upgrade is `D3DKMTQueryStatistics` (`gdi32.dll`, `D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT`).
4. **`PPL` (Protected Process Light) Behavior**: Kernel-protected processes (`MsMpEng.exe`, `csrss.exe`, `Registry`, `MemCompression`) deny `PROCESS_SET_QUOTA` / `PROCESS_QUERY_LIMITED_INFORMATION` at the kernel object manager (`ERROR_ACCESS_DENIED = 5`) even for Administrators; `ImmutableWhitelist` blocks them in user-mode beforehand.
5. **Process Termination Before Power-Plan Restore**: If MemZero is force-terminated (`Taskkill /F`) while Game/Focus Boost is active, `Dispose()` cannot run; Windows stays on the High Performance GUID until the user switches back in Settings or toggles Boost off.

---

## 7. Debugging Playbook & Root-Cause Lessons Learned

MemZero includes **two layered verification harnesses** so no bug can hide silently:

### Layer A: Built-In Function-by-Function Debugger (`FunctionDebuggerService`)
- **How to run in UI**: Open **Settings & Logs -> Diagnostics & Self-Test -> Click `Run Function Debugger`**.
- **What it does**: Executes 16 interactive button/toggle/command flows across all 8 tabs (`NavigateCommand`, `ToggleRenderMode`, `Ctrl+K`, `RefreshGpuVramAsync` + DXGI/PDH/NVML, `CloseAllActiveGpuApps` safety, `PurgeStandby`, `CleanMemoryRegions`, `QuickOptimize`, `ToggleBoost`, `Flat/Grouped/Tree` + Search, disposable `cmd.exe` lifecycle `Trim -> Suspend -> Resume -> Kill`, `Treemap | Sunburst`, `PreviewJunk + DISM`, `Startup Scan + HideMS`, `Debloat Catalog + JSON`, `Exclusions + API Self-Test`), **seeks and verifies actual log output in `%ProgramData%\MemZero\logs\memzero_yyyyMMdd.log` after every action**, and outputs `.audit\function_debug_report.json`.

### Layer B: Full Headless Visual & Kernel `--self-test` (`App.xaml.cs`)
- Runs **28 automated assertions** + attaches `BindingTraceListener` with `PresentationTraceSources.Refresh()` + walks every visible visual tree (`CheckVisibleGeometry`) + captures Glass and Basic screenshots (`Screen_*.png`, stitched into `.audit\contact_glass.png` and `.audit\contact_basic.png`) + benchmarks RAM/VRAM/Handles/GDI across Liquid Glass, Basic Mode, Tray Idle, and 5 rapid mode toggles -> outputs `.audit\verify_report.json`.

### Root-Cause Lessons from Recent Bug Hunts (Avoid Repeating These Traps!)
1. **WPF `CheckBox.IsChecked` + `Command` Double-Inversion (`DebloatTemplate`)**: Default `CheckBox.IsChecked` binding is `TwoWay`. When a view uses `Command` to toggle `bool target = !feature.IsDebloated`, `TwoWay` mutates the boolean *before* the command executes, inverting the action! **Always use `Mode=OneWay`** on `IsChecked` when a command controls mutation (`MainWindow.xaml` line 804).
2. **WPF `Run.Text` Default `TwoWay` Crash**: In `HierarchicalDataTemplate`, `<Run Text="{Binding ReadOnlyProp}" />` defaults to `TwoWay` in WPF and crashes layout (`0x0` sibling controls) unless `Mode=OneWay` is explicitly specified (`MainWindow.xaml` line 558).
3. **`PresentationTraceSources.Refresh()` Required**: Attaching a `TraceListener` to `PresentationTraceSources.DataBindingSource` without calling `PresentationTraceSources.Refresh()` hides broken bindings like `Exclusions` vs `ExclusionList`, `JunkStatusText` vs `JunkStatusSummary`, `StorageStatusText` vs `StorageScanStatus`, and `StorageTreeRoots` vs `StorageRoots`.
4. **PDH Multi-Adapter LUID & Wildcard Caching**: Raw `\GPU Process Memory(*)\Dedicated Usage` sums across virtual/software adapters and freezes its instance list at query open unless filtered by `PdhLuidKey` and refreshed periodically (`RefreshPdhQuery`).
5. **`ObservableCollection` Background-Thread Updates**: Never mutate `ActivityLogs` directly inside `Task.Run` (`RestartExplorer`); route through `MainViewModel.Log()`, which marshals via `Dispatcher` and persists to disk.

---

## 8. Build, Verification & GitHub Release Runbook

### 1. Local Build & 28/28 Verification Gate
```powershell
Stop-Process -Name "MemZero*" -Force -ErrorAction SilentlyContinue
dotnet build MemZero.csproj -c Release -warnaserror --no-restore
dotnet .\bin\Release\net8.0-windows\win-x64\MemZero.dll --self-test
# Confirm SELF_TEST_EXIT == 0 and check .audit\verify_report.json & .audit\function_debug_report.json
```

### 2. Dual-Profile Release Packaging (No Compressed-R2R Trap)
```powershell
# Profile 1: Installed R2R (Recommended — Lowest RAM, instant cold start)
dotnet publish MemZero.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:EnableCompressionInSingleFile=false `
  --no-restore -o ./release/installed

# Profile 2: Portable Single-File (Low-RAM uncompressed mmap)
dotnet publish MemZero.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:PublishReadyToRun=false -p:EnableCompressionInSingleFile=false `
  --no-restore -o ./release/portable

# Verify Installed R2R passes --self-test
dotnet .\release\installed\MemZero.dll --self-test

# Package Installer ZIP + Portable EXE + SHA256SUMS.txt
Copy-Item ".\release\portable\MemZero.exe" ".\release\MemZero-v4.1.0-portable.exe" -Force
Compress-Archive -Path ".\release\installed",".\release\Install-MemZero.cmd",".\release\Install-MemZero.ps1",".\release\Uninstall-MemZero.cmd",".\release\Uninstall-MemZero.ps1" `
  -DestinationPath ".\release\MemZero-v4.1.0-win-x64-installer.zip" -Force
Get-FileHash ".\release\MemZero-v4.1.0-win-x64-installer.zip", ".\release\MemZero-v4.1.0-portable.exe" -Algorithm SHA256
```

### 3. CI/CD, Tagging & `winget`
- Pushing to `master` triggers [.github/workflows/ci-release.yml](.github/workflows/ci-release.yml) (`dotnet build -c Release -warnaserror` + `--self-test` + uploads `.audit/verify_report.json`).
- Pushing a `v*` tag triggers automated dual-profile GitHub Release publishing (`MemZero-<tag>-win-x64-installer.zip`, `MemZero-<tag>-portable.exe`, `SHA256SUMS.txt`).
- `winget` manifests live in [packaging/winget/](packaging/winget/) and must contain *only* the three `.yaml` files (keep docs in [packaging/README.md](packaging/README.md)); validate before opening a PR to `microsoft/winget-pkgs` with:
  ```powershell
  winget validate --manifest packaging\winget
  ```
