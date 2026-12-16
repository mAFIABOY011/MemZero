using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using MemZero.Models;
using MemZero.Native;

namespace MemZero.Services;

public record JunkCategoryResult(JunkCategoryItem Category, long Bytes, long FileCount, string StatusText);

public class JunkCleanerService
{
    public List<JunkCategoryItem> GetCategories()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string localLow = Path.Combine(userProfile, "AppData", "LocalLow");
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string safeUserTemp = Path.Combine(localAppData, "Temp");

        return new List<JunkCategoryItem>
        {
            new()
            {
                Id = "user_temp",
                Name = "User Temporary Files",
                Description = "Application temp files in %LOCALAPPDATA%\\Temp",
                Paths = new List<string> { safeUserTemp }
            },
            new()
            {
                Id = "win_temp",
                Name = "Windows Temporary Files",
                Description = "System-wide temporary files in C:\\Windows\\Temp",
                Paths = new List<string> { Path.Combine(winDir, "Temp") }
            },
            new()
            {
                Id = "wu_cache",
                Name = "Windows Update Download Cache",
                Description = "Cached installer packages in SoftwareDistribution\\Download",
                Paths = new List<string> { Path.Combine(winDir, "SoftwareDistribution", "Download") }
            },
            new()
            {
                Id = "crash_dumps",
                Name = "Windows Crash Minidumps",
                Description = "Kernel crash dump files in C:\\Windows\\Minidump",
                Paths = new List<string> { Path.Combine(winDir, "Minidump") }
            },
            new()
            {
                Id = "shader_cache",
                Name = "DirectX / NVIDIA / AMD / Intel / Vulkan Shader Caches (Opt-In)",
                Description = "Advisory: Clears D3DSCache, NVIDIA, AMD, Intel & Vulkan shaders. Helps after driver glitches or low disk space, but triggers temporary shader recompilation on next launch.",
                Paths = new List<string>
                {
                    Path.Combine(localAppData, "D3DSCache"),
                    Path.Combine(localAppData, "Microsoft", "DirectX Shader Cache"),
                    Path.Combine(localAppData, "NVIDIA", "DXCache"),
                    Path.Combine(localAppData, "NVIDIA", "GLCache"),
                    Path.Combine(localLow, "NVIDIA", "PerDriverVersion", "DXCache"),
                    Path.Combine(localAppData, "AMD", "DXCache"),
                    Path.Combine(localAppData, "AMD", "VkCache"),
                    Path.Combine(localAppData, "Intel", "ShaderCache"),
                    Path.Combine(localLow, "Intel", "ShaderCache"),
                    Path.Combine(localAppData, "VulkanCache")
                },
                IsSelected = false
            },
            new()
            {
                Id = "delivery_opt",
                Name = "Windows Delivery Optimization Cache",
                Description = "Cached Windows Update peer-delivery chunks in DeliveryOptimization\\Cache",
                Paths = new List<string> { Path.Combine(winDir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache") }
            },
            new()
            {
                Id = "browser_cache",
                Name = "Browser Cache-Only (Chrome / Edge / Brave / Firefox)",
                Description = "Cache_Data, Code Cache, and cache2 entries only (never touches Cookies, Logins, or History)",
                Paths = BuildBrowserCacheOnlyPaths(localAppData),
                IsSelected = false
            },
            new()
            {
                Id = "dev_cache",
                Name = "Developer Caches (NuGet / npm / pip)",
                Description = "Regenerable package HTTP caches (NuGet v3-cache, npm-cache, pip Cache)",
                Paths = new List<string>
                {
                    Path.Combine(localAppData, "NuGet", "v3-cache"),
                    Path.Combine(localAppData, "npm-cache"),
                    Path.Combine(localAppData, "pip", "Cache")
                },
                IsSelected = false
            },
            new()
            {
                Id = "recycle_bin",
                Name = "Windows Recycle Bin",
                Description = "Empty all drives' Recycle Bins via SHEmptyRecycleBin",
                IsRecycleBin = true
            }
        };
    }

    public static List<string> BuildBrowserCacheOnlyPaths(string localAppData)
    {
        var paths = new List<string>();
        string[] chromiumRoots =
        {
            Path.Combine(localAppData, "Google", "Chrome", "User Data"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data")
        };

        foreach (string userData in chromiumRoots)
        {
            if (!Directory.Exists(userData)) continue;
            try
            {
                foreach (string profDir in Directory.EnumerateDirectories(userData))
                {
                    string profName = Path.GetFileName(profDir);
                    if (!string.Equals(profName, "Default", StringComparison.OrdinalIgnoreCase) &&
                        !profName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                        continue;

                    paths.Add(Path.Combine(profDir, "Cache", "Cache_Data"));
                    paths.Add(Path.Combine(profDir, "Code Cache"));
                    paths.Add(Path.Combine(profDir, "GPUCache"));
                }
            }
            catch { }
        }

        try
        {
            string ffProfiles = Path.Combine(localAppData, "Mozilla", "Firefox", "Profiles");
            if (Directory.Exists(ffProfiles))
            {
                foreach (var prof in Directory.EnumerateDirectories(ffProfiles))
                    paths.Add(Path.Combine(prof, "cache2"));
            }
        }
        catch { }
        return paths;
    }

    public static string BuildWinSxSDismArgs(bool resetBase = false)
        => resetBase
            ? "/Online /Cleanup-Image /StartComponentCleanup /ResetBase"
            : "/Online /Cleanup-Image /StartComponentCleanup";

    public async Task<(int ExitCode, string Summary)> RunWinSxSCleanupAsync(
        bool resetBase,
        IProgress<(int Percent, string Line)>? progress,
        CancellationToken ct)
    {
        string dismPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Dism.exe");
        if (!File.Exists(dismPath))
            return (-1, "Dism.exe not found in System32.");

        string args = BuildWinSxSDismArgs(resetBase);
        var psi = new ProcessStartInfo
        {
            FileName = dismPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
            return (-1, "Failed to launch Dism.exe.");

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        var pctRegex = new Regex(@"\b(\d{1,3}(?:\.\d+)?)\s*%", RegexOptions.Compiled);
        string lastLine = string.Empty;

        while (!proc.StandardOutput.EndOfStream)
        {
            ct.ThrowIfCancellationRequested();
            string? line = await proc.StandardOutput.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(line)) continue;
            lastLine = line.Trim();
            var m = pctRegex.Match(lastLine);
            int pct = m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out double d)
                ? Math.Clamp((int)Math.Round(d), 0, 100)
                : -1;
            progress?.Report((pct, lastLine));
        }

        string err = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode == 0)
            return (0, $"DISM {args} completed successfully.");
        string msg = string.IsNullOrWhiteSpace(err) ? lastLine : err.Trim();
        return (proc.ExitCode, $"DISM exited {proc.ExitCode}: {msg}");
    }

    public List<(string FilePath, long SizeBytes)> PreviewFiles(IEnumerable<JunkCategoryItem> categories, int maxFiles = 200)
    {
        var list = new List<(string, long)>();
        foreach (var cat in categories.Where(c => c.IsSelected && !c.IsRecycleBin))
        {
            foreach (string dir in cat.Paths)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var fi = new FileInfo(file);
                            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            list.Add((file, fi.Length));
                            if (list.Count >= maxFiles) return list;
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        return list;
    }

    public List<JunkCategoryResult> ScanCategories(IEnumerable<JunkCategoryItem> categories, CancellationToken ct)
    {
        var results = new List<JunkCategoryResult>();
        foreach (var cat in categories)
        {
            ct.ThrowIfCancellationRequested();
            if (cat.IsRecycleBin)
            {
                results.Add(new JunkCategoryResult(cat, 0, 0, "Ready to empty"));
                continue;
            }

            long bytes = 0;
            long count = 0;
            foreach (string dirPath in cat.Paths)
            {
                if (!Directory.Exists(dirPath)) continue;
                string fullDir = Path.GetFullPath(dirPath);
                if (StorageAnalyzerService.HasReparsePointInHierarchy(fullDir)) continue;

                try
                {
                    foreach (var file in new DirectoryInfo(fullDir).EnumerateFiles("*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    }))
                    {
                        ct.ThrowIfCancellationRequested();
                        bytes += file.Length;
                        count++;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            string status = count > 0 ? $"{count:N0} files ({StorageNode.FormatBytes(bytes)})" : "Clean";
            results.Add(new JunkCategoryResult(cat, bytes, count, status));
        }
        return results;
    }

    public List<string> LastLockedDetails { get; } = new();

    public (long FreedBytes, int FilesRemoved, int SkippedLocked, List<JunkCategoryResult> Updates) CleanSelected(
        IEnumerable<JunkCategoryItem> categories,
        CancellationToken ct)
    {
        long freedBytes = 0;
        int filesRemoved = 0;
        int skipped = 0;
        var updates = new List<JunkCategoryResult>();
        LastLockedDetails.Clear();
        var lockSvc = new FileLockService();

        foreach (var cat in categories.Where(c => c.IsSelected))
        {
            ct.ThrowIfCancellationRequested();

            if (cat.IsRecycleBin)
            {
                int hr = Win32Api.SHEmptyRecycleBin(
                    IntPtr.Zero,
                    null,
                    Win32Api.SHERB_NOCONFIRMATION | Win32Api.SHERB_NOPROGRESSUI | Win32Api.SHERB_NOSOUND);
                updates.Add(new JunkCategoryResult(cat, 0, 0, hr == 0 ? "Emptied" : "Empty or skipped"));
                continue;
            }

            long catFreed = 0;
            int catFiles = 0;

            foreach (string dirPath in cat.Paths)
            {
                if (!Directory.Exists(dirPath)) continue;
                string fullDir = Path.GetFullPath(dirPath);
                if (StorageAnalyzerService.HasReparsePointInHierarchy(fullDir)) continue;

                var rootInfo = new DirectoryInfo(fullDir);
                try
                {
                    foreach (var file in rootInfo.EnumerateFiles("*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    }))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            if (file.DirectoryName != null && StorageAnalyzerService.HasReparsePointInHierarchy(file.DirectoryName)) continue;

                            long len = file.Length;
                            file.IsReadOnly = false;
                            file.Delete();
                            catFreed += len;
                            catFiles++;
                        }
                        catch
                        {
                            skipped++;
                            if (LastLockedDetails.Count < 10)
                            {
                                try
                                {
                                    var lockers = lockSvc.FindLockingProcesses(file.FullName);
                                    string who = lockers.Count > 0
                                        ? string.Join(", ", lockers.Select(l => l.AppName).Distinct())
                                        : "in-use handle";
                                    LastLockedDetails.Add($"{file.Name} (locked by {who})");
                                }
                                catch { }
                            }
                        }
                    }

                    // Bottom-up removal of empty subdirectories
                    var subDirs = rootInfo.EnumerateDirectories("*", new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint
                    }).OrderByDescending(d => d.FullName.Length).ToList();

                    foreach (var sub in subDirs)
                    {
                        try
                        {
                            if ((sub.Attributes & FileAttributes.ReparsePoint) == 0 && !sub.EnumerateFileSystemInfos().Any())
                                sub.Delete(false);
                        }
                        catch { }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            freedBytes += catFreed;
            filesRemoved += catFiles;
            long remaining = Math.Max(0, cat.ReclaimableBytes - catFreed);
            updates.Add(new JunkCategoryResult(cat, remaining, 0, $"Cleaned {catFiles:N0} files ({StorageNode.FormatBytes(catFreed)})"));
        }

        return (freedBytes, filesRemoved, skipped, updates);
    }
}
