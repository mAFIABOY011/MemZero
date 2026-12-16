using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using MemZero.Models;
using MemZero.Native;

namespace MemZero.Services
{
    public sealed class DuplicateDeduplicator
    {
        private const int PrehashChunkBytes = 4096;
        private const int StreamChunkBytes = 65536;
        private const uint MaxNtfsHardlinks = 1022;

        public sealed record FileIdentity(uint VolumeSerial, ulong FileIndex, uint NumberOfLinks);

        public static List<DuplicateFileGroup> FindDuplicates(
            StorageNode root,
            long minSizeBytes = 1_048_576,
            string? referenceFolder = null,
            CancellationToken ct = default)
        {
            var allFiles = new List<StorageNode>();
            CollectFiles(root, allFiles);

            string? normRef = null;
            if (!string.IsNullOrWhiteSpace(referenceFolder))
            {
                normRef = Path.GetFullPath(referenceFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
            }

            // Stage 1: Exact byte size grouping
            var sizeGroups = allFiles
                .Where(f => f.SizeBytes >= minSizeBytes)
                .GroupBy(f => f.SizeBytes)
                .Where(g => g.Count() > 1);

            var results = new List<DuplicateFileGroup>();

            foreach (var sizeGroup in sizeGroups)
            {
                ct.ThrowIfCancellationRequested();

                // Stage 2: Hardlink identity pre-filter (VolumeSerialNumber, FileIndex)
                var uniqueInodes = new Dictionary<(uint Vol, ulong Idx), StorageNode>();
                foreach (var node in sizeGroup)
                {
                    ct.ThrowIfCancellationRequested();
                    if (TryGetFileIdentity(node.FullPath, out var id))
                    {
                        var key = (id.VolumeSerial, id.FileIndex);
                        if (!uniqueInodes.ContainsKey(key))
                            uniqueInodes[key] = node;
                    }
                    else
                    {
                        // If handle query fails, keep with a synthetic unique key so we don't silently drop
                        uniqueInodes[(0u, (ulong)uniqueInodes.Count + 1_000_000_000UL)] = node;
                    }
                }

                if (uniqueInodes.Count < 2)
                    continue;

                // Stage 3: Fast 4 KB head + 4 KB tail prehash
                var prehashGroups = new Dictionary<string, List<StorageNode>>(StringComparer.Ordinal);
                foreach (var node in uniqueInodes.Values)
                {
                    ct.ThrowIfCancellationRequested();
                    string? prehash = ComputeHeadTailPrehash(node.FullPath, sizeGroup.Key);
                    if (prehash == null) continue;
                    if (!prehashGroups.TryGetValue(prehash, out var list))
                    {
                        list = new List<StorageNode>();
                        prehashGroups[prehash] = list;
                    }
                    list.Add(node);
                }

                // Stage 4: Cancellable full SHA-256 verification
                foreach (var preGroup in prehashGroups.Values)
                {
                    if (preGroup.Count < 2) continue;

                    var fullHashGroups = new Dictionary<string, List<StorageNode>>(StringComparer.Ordinal);
                    foreach (var node in preGroup)
                    {
                        ct.ThrowIfCancellationRequested();
                        string? sha = ComputeFullSha256(node.FullPath, ct);
                        if (sha == null) continue;
                        if (!fullHashGroups.TryGetValue(sha, out var list))
                        {
                            list = new List<StorageNode>();
                            fullHashGroups[sha] = list;
                        }
                        list.Add(node);
                    }

                    foreach (var kv in fullHashGroups)
                    {
                        if (kv.Value.Count < 2) continue;

                        var ordered = kv.Value
                            .OrderByDescending(f => IsInReferenceFolder(f.FullPath, normRef))
                            .ThenBy(f => f.FullPath, StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var refPaths = ordered
                            .Where(f => IsInReferenceFolder(f.FullPath, normRef))
                            .Select(f => f.FullPath)
                            .ToList();

                        results.Add(new DuplicateFileGroup(
                            kv.Key,
                            sizeGroup.Key,
                            ordered.Select(f => f.FullPath).ToList(),
                            refPaths.Count > 0 ? refPaths : null));
                    }
                }
            }

            return results.OrderByDescending(g => g.WastedBytes).ToList();
        }

        public static bool TryGetFileIdentity(string path, out FileIdentity identity)
        {
            identity = default!;
            try
            {
                string ext = StorageAnalyzerService.ToExtendedPath(path);
                using var handle = Win32Api.CreateFileW(
                    ext,
                    Win32Api.GENERIC_READ,
                    Win32Api.FILE_SHARE_READ | Win32Api.FILE_SHARE_WRITE | Win32Api.FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    Win32Api.OPEN_EXISTING,
                    0,
                    IntPtr.Zero);

                if (handle.IsInvalid) return false;
                if (!Win32Api.GetFileInformationByHandle(handle, out var info)) return false;

                ulong fileIndex = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                identity = new FileIdentity(info.VolumeSerialNumber, fileIndex, info.NumberOfLinks);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static (bool Success, string Message) TryReplaceDuplicateWithHardLink(
            string keeperPath,
            string duplicatePath,
            CancellationToken ct = default)
        {
            try
            {
                if (string.Equals(Path.GetFullPath(keeperPath), Path.GetFullPath(duplicatePath), StringComparison.OrdinalIgnoreCase))
                    return (false, "Keeper and duplicate paths are identical.");

                if (StorageAnalyzerService.IsProtectedSystemPath(keeperPath) || StorageAnalyzerService.IsProtectedSystemPath(duplicatePath))
                    return (false, "Blocked: Protected system path.");

                if (!File.Exists(keeperPath) || !File.Exists(duplicatePath))
                    return (false, "File does not exist.");

                var keeperAttr = File.GetAttributes(keeperPath);
                var dupAttr = File.GetAttributes(duplicatePath);
                if (keeperAttr.HasFlag(FileAttributes.ReparsePoint) || dupAttr.HasFlag(FileAttributes.ReparsePoint))
                    return (false, "Blocked: NTFS reparse points are not allowed.");

                if (!TryGetFileIdentity(keeperPath, out var keeperId) || !TryGetFileIdentity(duplicatePath, out var dupId))
                    return (false, "Failed to query NTFS file identity.");

                if (keeperId.VolumeSerial != dupId.VolumeSerial)
                    return (false, "Files must reside on the same NTFS volume.");

                if (keeperId.FileIndex == dupId.FileIndex)
                    return (false, "Files are already hardlinked to the same inode.");

                if (keeperId.NumberOfLinks >= MaxNtfsHardlinks)
                    return (false, $"Keeper exceeds safe NTFS hardlink limit ({MaxNtfsHardlinks}).");

                // Full SHA-256 verification before replacing
                var kLen = new FileInfo(keeperPath).Length;
                var dLen = new FileInfo(duplicatePath).Length;
                if (kLen != dLen)
                    return (false, "File sizes do not match.");

                string? kHash = ComputeFullSha256(keeperPath, ct);
                string? dHash = ComputeFullSha256(duplicatePath, ct);
                if (kHash == null || dHash == null || !string.Equals(kHash, dHash, StringComparison.Ordinal))
                    return (false, "SHA-256 content mismatch; hardlink aborted.");

                string dupDir = Path.GetDirectoryName(duplicatePath) ?? string.Empty;
                string suffix = Guid.NewGuid().ToString("N")[..8];
                string tmpLink = Path.Combine(dupDir, $".mz_hl_{suffix}");
                string bakPath = Path.Combine(dupDir, $".mz_bak_{suffix}");

                string keeperExt = StorageAnalyzerService.ToExtendedPath(keeperPath);
                string dupExt = StorageAnalyzerService.ToExtendedPath(duplicatePath);
                string tmpExt = StorageAnalyzerService.ToExtendedPath(tmpLink);
                string bakExt = StorageAnalyzerService.ToExtendedPath(bakPath);

                if (!Win32Api.CreateHardLinkW(tmpExt, keeperExt, IntPtr.Zero))
                {
                    int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                    return (false, $"CreateHardLinkW failed (Win32 error {err}).");
                }

                try
                {
                    File.Move(dupExt, bakExt);
                    try
                    {
                        File.Move(tmpExt, dupExt);
                    }
                    catch
                    {
                        if (File.Exists(bakExt) && !File.Exists(dupExt))
                            File.Move(bakExt, dupExt);
                        throw;
                    }

                    if (File.Exists(bakExt))
                        File.Delete(bakExt);

                    return (true, $"Hardlinked {Path.GetFileName(duplicatePath)} -> {Path.GetFileName(keeperPath)}");
                }
                catch (Exception ex)
                {
                    if (File.Exists(tmpExt))
                    {
                        try { File.Delete(tmpExt); } catch { }
                    }
                    return (false, $"Hardlink swap failed safely: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private static bool IsInReferenceFolder(string filePath, string? normRefWithSep)
        {
            if (string.IsNullOrEmpty(normRefWithSep)) return false;
            try
            {
                string full = Path.GetFullPath(filePath);
                return full.StartsWith(normRefWithSep, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string? ComputeHeadTailPrehash(string path, long fileSize)
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(PrehashChunkBytes * 2);
            try
            {
                using var fs = new FileStream(
                    StorageAnalyzerService.ToExtendedPath(path),
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite, PrehashChunkBytes, FileOptions.None);

                int headRead = fs.Read(buf, 0, (int)Math.Min(PrehashChunkBytes, fileSize));
                int totalLen = headRead;

                if (fileSize > PrehashChunkBytes)
                {
                    long tailOffset = Math.Max(headRead, fileSize - PrehashChunkBytes);
                    fs.Seek(tailOffset, SeekOrigin.Begin);
                    int tailToRead = (int)Math.Min(PrehashChunkBytes, fileSize - tailOffset);
                    int tailRead = fs.Read(buf, headRead, tailToRead);
                    totalLen += tailRead;
                }

                byte[] hash = SHA256.HashData(buf.AsSpan(0, totalLen));
                return Convert.ToHexString(hash);
            }
            catch
            {
                return null;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static string? ComputeFullSha256(string path, CancellationToken ct)
        {
            byte[] buf = ArrayPool<byte>.Shared.Rent(StreamChunkBytes);
            try
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var fs = new FileStream(
                    StorageAnalyzerService.ToExtendedPath(path),
                    FileMode.Open, FileAccess.Read, FileShare.ReadWrite, StreamChunkBytes, FileOptions.SequentialScan);

                int read;
                while ((read = fs.Read(buf, 0, StreamChunkBytes)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hasher.AppendData(buf, 0, read);
                }

                return Convert.ToHexString(hasher.GetHashAndReset());
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return null;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private static void CollectFiles(StorageNode node, List<StorageNode> acc)
        {
            if (!node.IsDirectory)
            {
                acc.Add(node);
                return;
            }
            foreach (var child in node.Children)
                CollectFiles(child, acc);
        }
    }
}
