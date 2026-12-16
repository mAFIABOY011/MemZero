using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MemZero.Models;
using MemZero.Native;

namespace MemZero.Services;

public class StorageAnalyzerService
{
    private static readonly EnumerationOptions SafeEnumOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static FileCategory CategorizeExtension(string ext)
    {
        return ext.ToLowerInvariant() switch
        {
            ".exe" or ".dll" or ".sys" or ".msi" or ".ocx" => FileCategory.Executables,
            ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm" or ".mp3" or ".wav" or ".flac" or ".png" or ".jpg" or ".jpeg" or ".webp" => FileCategory.Media,
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".iso" or ".img" or ".vhdx" or ".vmdk" => FileCategory.Archives,
            ".gguf" or ".safetensors" or ".pt" or ".pth" or ".bin" or ".onnx" or ".ckpt" => FileCategory.AiModels,
            ".cs" or ".ts" or ".tsx" or ".js" or ".py" or ".cpp" or ".h" or ".rs" or ".go" or ".json" or ".xml" or ".xaml" or ".pdb" or ".obj" => FileCategory.CodeDev,
            ".log" or ".dmp" or ".tmp" or ".etl" or ".evtx" or ".bak" => FileCategory.SystemLogs,
            _ => FileCategory.Other
        };
    }

    public static string GetCategoryColorHex(FileCategory cat) => cat switch
    {
        FileCategory.Executables => "#38BDF8",
        FileCategory.Media => "#A855F7",
        FileCategory.Archives => "#F59E0B",
        FileCategory.AiModels => "#F43F5E",
        FileCategory.CodeDev => "#10B981",
        FileCategory.SystemLogs => "#64748B",
        _ => "#475569"
    };

    public async Task<(StorageNode Root, List<ExtensionStat> Extensions)> ScanDirectoryAsync(
        string rootPath,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        string normalizedRoot = Path.GetFullPath(rootPath);
        long filesScanned = 0;
        long foldersScanned = 0;
        long totalBytes = 0;
        var extMap = new ConcurrentDictionary<string, (long Bytes, long Count, FileCategory Cat)>(StringComparer.OrdinalIgnoreCase);

        StorageNode rootNode = await Task.Run(() =>
        {
            var rootInfo = new DirectoryInfo(normalizedRoot);
            return ScanRecursive(rootInfo, null, ref filesScanned, ref foldersScanned, ref totalBytes, extMap, progress, ct);
        }, ct);

        ComputePercentagesAndSort(rootNode);
        rootNode.PercentOfParent = 100.0;
        rootNode.IsExpanded = true;

        var extensions = extMap
            .Select(kv => new ExtensionStat
            {
                Extension = kv.Key,
                Category = kv.Value.Cat,
                TotalBytes = kv.Value.Bytes,
                FileCount = kv.Value.Count,
                ColorHex = GetCategoryColorHex(kv.Value.Cat)
            })
            .OrderByDescending(e => e.TotalBytes)
            .Take(100)
            .ToList();

        return (rootNode, extensions);
    }

    private static StorageNode ScanRecursive(
        DirectoryInfo dir,
        StorageNode? parent,
        ref long filesScanned,
        ref long foldersScanned,
        ref long totalBytes,
        ConcurrentDictionary<string, (long Bytes, long Count, FileCategory Cat)> extMap,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var node = new StorageNode
        {
            Name = string.IsNullOrEmpty(dir.Name) ? dir.FullName : dir.Name,
            FullPath = dir.FullName,
            IsDirectory = true,
            Parent = parent
        };

        try
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                return node;
            node.LastModified = dir.LastWriteTime;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return node;
        }

        long fCount = Interlocked.Increment(ref foldersScanned);
        if (fCount % 25 == 0)
            progress?.Report(new ScanProgress(Interlocked.Read(ref filesScanned), fCount, Interlocked.Read(ref totalBytes)));

        var childNodes = new List<StorageNode>();

        try
        {
            foreach (var file in dir.EnumerateFiles("*", SafeEnumOptions))
            {
                ct.ThrowIfCancellationRequested();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                long len = file.Length;
                string ext = string.IsNullOrEmpty(file.Extension) ? "(no ext)" : file.Extension.ToLowerInvariant();
                var cat = CategorizeExtension(ext);

                childNodes.Add(new StorageNode
                {
                    Name = file.Name,
                    FullPath = file.FullName,
                    SizeBytes = len,
                    FileCount = 1,
                    FolderCount = 0,
                    Extension = ext,
                    LastModified = file.LastWriteTime,
                    IsDirectory = false,
                    Parent = node,
                    Category = cat
                });

                node.SizeBytes += len;
                node.FileCount += 1;

                extMap.AddOrUpdate(ext, (len, 1, cat), (_, prev) => (prev.Bytes + len, prev.Count + 1, cat));

                long fc = Interlocked.Increment(ref filesScanned);
                long tb = Interlocked.Add(ref totalBytes, len);
                if (fc % 200 == 0)
                    progress?.Report(new ScanProgress(fc, Interlocked.Read(ref foldersScanned), tb));
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }

        List<DirectoryInfo> subDirs = new();
        try
        {
            foreach (var sub in dir.EnumerateDirectories("*", SafeEnumOptions))
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                    subDirs.Add(sub);
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }

        if (parent == null && subDirs.Count > 1)
        {
            var bag = new ConcurrentBag<StorageNode>();
            long sharedFiles = filesScanned;
            long sharedFolders = foldersScanned;
            long sharedBytes = totalBytes;

            Parallel.ForEach(subDirs, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, sub =>
            {
                var subNode = ScanRecursive(sub, node, ref sharedFiles, ref sharedFolders, ref sharedBytes, extMap, progress, ct);
                bag.Add(subNode);
            });

            filesScanned = sharedFiles;
            foldersScanned = sharedFolders;
            totalBytes = sharedBytes;

            foreach (var sn in bag)
            {
                childNodes.Add(sn);
                node.SizeBytes += sn.SizeBytes;
                node.FileCount += sn.FileCount;
                node.FolderCount += sn.FolderCount + 1;
            }
        }
        else
        {
            foreach (var sub in subDirs)
            {
                var sn = ScanRecursive(sub, node, ref filesScanned, ref foldersScanned, ref totalBytes, extMap, progress, ct);
                childNodes.Add(sn);
                node.SizeBytes += sn.SizeBytes;
                node.FileCount += sn.FileCount;
                node.FolderCount += sn.FolderCount + 1;
            }
        }

        foreach (var child in childNodes.OrderByDescending(c => c.SizeBytes))
            node.Children.Add(child);

        return node;
    }

    public static void RecomputePercentages(StorageNode node) => ComputePercentagesAndSort(node);

    private static void ComputePercentagesAndSort(StorageNode node)
    {
        if (node.SizeBytes <= 0 || node.Children.Count == 0) return;
        foreach (var child in node.Children)
        {
            child.PercentOfParent = (child.SizeBytes * 100.0) / node.SizeBytes;
            if (child.IsDirectory)
                ComputePercentagesAndSort(child);
        }
    }

    public static bool IsProtectedSystemPath(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath) || targetPath.IndexOf('\0') >= 0) return true;
        if (targetPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            targetPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            return true;

        string full = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar);
        string? root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            return true;

        string sysDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
        string[] protectedRoots =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Path.Combine(sysDrive, "Users"),
            Path.Combine(sysDrive, "Recovery"),
            Path.Combine(sysDrive, "$Recycle.Bin"),
            Path.Combine(sysDrive, "System Volume Information"),
            Path.Combine(sysDrive, "Boot"),
            Path.Combine(sysDrive, "EFI")
        };

        foreach (string pr in protectedRoots)
        {
            if (string.IsNullOrWhiteSpace(pr)) continue;
            string normPr = Path.GetFullPath(pr).TrimEnd(Path.DirectorySeparatorChar);
            if (string.Equals(full, normPr, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(normPr + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return HasReparsePointInHierarchy(full);
    }

    public static bool HasReparsePointInHierarchy(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        var cur = new DirectoryInfo(fullPath);
        while (cur != null && !string.Equals(cur.FullName, root, StringComparison.OrdinalIgnoreCase))
        {
            if (cur.Exists && (cur.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
            cur = cur.Parent;
        }
        return false;
    }

    public static void OpenInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0) return;
        string full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full)) return;

        string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (!File.Exists(explorerPath)) return;

        var psi = new ProcessStartInfo(explorerPath) { UseShellExecute = false };
        psi.ArgumentList.Add($"/select,{full}");
        using var _ = Process.Start(psi);
    }

    public static (bool Success, string Message) SendToRecycleBin(string path)
    {
        if (IsProtectedSystemPath(path))
            return (false, $"Blocked: '{path}' is a protected Windows system path or reparse point.");

        string full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full))
            return (false, $"Path not found: {full}");

        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            return (false, $"Blocked: Refusing to delete reparse point '{full}'.");

        var op = new Win32Api.SHFILEOPSTRUCT
        {
            wFunc = Win32Api.FO_DELETE,
            pFrom = full + "\0\0",
            fFlags = Win32Api.FOF_ALLOWUNDO | Win32Api.FOF_NOCONFIRMATION | Win32Api.FOF_NOERRORUI | Win32Api.FOF_SILENT
        };

        int result = Win32Api.SHFileOperation(ref op);
        return result == 0 && !op.fAnyOperationsAborted
            ? (true, $"Moved '{full}' to Recycle Bin.")
            : (false, $"Recycle Bin operation failed (code {result}).");
    }

    public static (bool Success, string Message) PermanentDelete(string path)
    {
        if (IsProtectedSystemPath(path))
            return (false, $"Blocked: '{path}' is a protected Windows system path or reparse point.");

        string full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full))
            return (false, $"Path not found: {full}");

        if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            return (false, $"Blocked: Refusing to delete reparse point '{full}'.");

        try
        {
            if (Directory.Exists(full))
                Directory.Delete(full, recursive: true);
            else
                File.Delete(full);

            return (true, $"Permanently deleted '{full}'.");
        }
        catch (Exception ex)
        {
            return (false, $"Delete failed: {ex.Message}");
        }
    }

    public static string ToExtendedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        string full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full.Substring(2)
            : @"\\?\" + full;
    }

    public static List<StorageNode> GetTopLargestFiles(StorageNode root, int count = 100)
    {
        var files = new List<StorageNode>();
        CollectFiles(root, files);
        return files.OrderByDescending(f => f.SizeBytes).Take(count).ToList();
    }

    public static List<StorageNode> FindEmptyFolders(StorageNode root)
    {
        var empty = new List<StorageNode>();
        CollectEmptyFolders(root, empty);
        return empty;
    }

    public static List<DuplicateFileGroup> FindDuplicates(StorageNode root, long minBytes = 1024 * 1024)
    {
        var files = new List<StorageNode>();
        CollectFiles(root, files);

        var result = new List<DuplicateFileGroup>();
        var sizeGroups = files.Where(f => f.SizeBytes >= minBytes).GroupBy(f => f.SizeBytes).Where(g => g.Count() > 1);
        foreach (var sg in sizeGroups)
        {
            var quickGroups = sg.GroupBy(f => ComputeQuickHeadTailHash(f.FullPath, sg.Key)).Where(g => g.Key != null && g.Count() > 1);
            foreach (var qg in quickGroups)
            {
                var fullGroups = qg.GroupBy(f => ComputeFullSha256(f.FullPath)).Where(g => g.Key != null && g.Count() > 1);
                foreach (var fg in fullGroups)
                    result.Add(new DuplicateFileGroup(fg.Key!, sg.Key, fg.Select(x => x.FullPath).ToList()));
            }
        }
        return result.OrderByDescending(d => d.SizeBytes * (d.FilePaths.Count - 1)).ToList();
    }

    public static void ExportCsv(StorageNode root, string csvPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Type,Name,SizeBytes,FormattedSize,Path");
        var stack = new Stack<StorageNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            string safeName = n.Name.Replace("\"", "\"\"");
            string safePath = n.FullPath.Replace("\"", "\"\"");
            sb.AppendLine($"{(n.IsDirectory ? "Dir" : "File")},\"{safeName}\",{n.SizeBytes},\"{n.FormattedSize}\",\"{safePath}\"");
            foreach (var c in n.Children) stack.Push(c);
        }
        File.WriteAllText(csvPath, sb.ToString(), Encoding.UTF8);
    }

    public static void RecalculateAfterDeletion(StorageNode deletedNode)
    {
        long removedBytes = deletedNode.SizeBytes;
        var parent = deletedNode.Parent;
        if (parent != null)
        {
            parent.Children.Remove(deletedNode);
            var cur = parent;
            while (cur != null)
            {
                cur.SizeBytes = Math.Max(0, cur.SizeBytes - removedBytes);
                cur = cur.Parent;
            }
            ComputePercentagesAndSort(parent);
        }
    }

    private static void CollectFiles(StorageNode node, List<StorageNode> acc)
    {
        if (!node.IsDirectory) { acc.Add(node); return; }
        foreach (var c in node.Children) CollectFiles(c, acc);
    }

    private static void CollectEmptyFolders(StorageNode node, List<StorageNode> acc)
    {
        if (!node.IsDirectory) return;
        if (node.Children.Count == 0 && node.FileCount == 0 && node.Parent != null)
            acc.Add(node);
        foreach (var c in node.Children) CollectEmptyFolders(c, acc);
    }

    private static string? ComputeQuickHeadTailHash(string path, long size)
    {
        try
        {
            using var fs = new FileStream(ToExtendedPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = SHA256.Create();
            byte[] buf = new byte[Math.Min(65536, size)];
            int readHead = fs.Read(buf, 0, buf.Length);
            sha.TransformBlock(buf, 0, readHead, null, 0);
            if (size > 65536)
            {
                fs.Seek(-65536, SeekOrigin.End);
                int readTail = fs.Read(buf, 0, 65536);
                sha.TransformBlock(buf, 0, readTail, null, 0);
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Convert.ToHexString(sha.Hash!);
        }
        catch { return null; }
    }

    private static string? ComputeFullSha256(string path)
    {
        try
        {
            using var fs = new FileStream(ToExtendedPath(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch { return null; }
    }
}
