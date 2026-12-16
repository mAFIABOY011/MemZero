using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MemZero.Models;
using MemZero.Native;
using Microsoft.Win32.SafeHandles;

namespace MemZero.Services;

public sealed class NtfsMftScanner
{
    private const uint MFT_SIGNATURE_FILE = 0x454C4946; // "FILE"
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
    private const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000;
    private const ulong NTFS_ROOT_FRN = 5;

    [StructLayout(LayoutKind.Sequential)]
    public struct NTFS_VOLUME_DATA_BUFFER
    {
        public long VolumeSerialNumber;
        public long NumberSectors;
        public long TotalClusters;
        public long FreeClusters;
        public long TotalReserved;
        public uint BytesPerSector;
        public uint BytesPerCluster;
        public uint BytesPerFileRecordSegment;
        public uint ClustersPerFileRecordSegment;
        public long MftValidDataLength;
        public long MftStartLcn;
        public long Mft2StartLcn;
        public long MftZoneStart;
        public long MftZoneEnd;
    }

    public readonly record struct MftEntry(
        ulong Frn,
        ulong ParentFrn,
        string Name,
        ulong LogicalSize,
        ulong AllocatedSize,
        bool IsDirectory,
        bool IsReparsePoint,
        bool IsCloudPlaceholder);

    public static bool TryQueryNtfsVolumeGeometry(string driveRoot, out NTFS_VOLUME_DATA_BUFFER volData)
    {
        volData = default;
        string? root = Path.GetPathRoot(driveRoot)?.TrimEnd('\\');
        if (string.IsNullOrEmpty(root) || root.Length != 2 || root[1] != ':')
            return false;

        using SafeFileHandle hVol = Win32Api.CreateFileW(
            $@"\\.\{root}",
            Win32Api.GENERIC_READ,
            Win32Api.FILE_SHARE_READ | Win32Api.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Api.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (hVol.IsInvalid) return false;

        int size = Marshal.SizeOf<NTFS_VOLUME_DATA_BUFFER>();
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!Win32Api.DeviceIoControl(hVol, Win32Api.FSCTL_GET_NTFS_VOLUME_DATA, IntPtr.Zero, 0, buf, (uint)size, out _, IntPtr.Zero))
                return false;
            volData = Marshal.PtrToStructure<NTFS_VOLUME_DATA_BUFFER>(buf);
            return volData.BytesPerSector >= 512 && volData.BytesPerFileRecordSegment >= 512;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public bool TryParseRecord(Span<byte> record, ulong frn, uint bytesPerSector, out MftEntry entry) =>
        TryParseRecord(record, frn, bytesPerSector, out entry, out _);

    public bool TryParseRecord(Span<byte> record, ulong frn, uint bytesPerSector, out MftEntry entry, out ulong baseFrn)
    {
        entry = default;
        baseFrn = 0;
        if (record.Length < 48) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(record) != MFT_SIGNATURE_FILE) return false;

        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(22, 2));
        if ((flags & 0x0001) == 0) return false;
        bool isDir = (flags & 0x0002) != 0;

        // 1. Bounds-checked USN Fixup Array application
        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(4, 2));
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(6, 2));
        if (usaCount < 2 || bytesPerSector < 512) return false;
        long usaEnd = (long)usaOffset + (long)usaCount * 2L;
        if (usaOffset < 42 || usaEnd > record.Length) return false;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset, 2));
        for (int s = 1; s < usaCount; s++)
        {
            long sectorEndOffset = (long)s * bytesPerSector - 2L;
            if (sectorEndOffset + 2L > record.Length) return false;
            int idx = (int)sectorEndOffset;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(idx, 2)) != usn) return false;
            record[idx] = record[usaOffset + s * 2];
            record[idx + 1] = record[usaOffset + s * 2 + 1];
        }

        // Base File Record Reference (lower 48 bits at 0x20)
        baseFrn = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(0x20, 8)) & 0x0000FFFFFFFFFFFFUL;

        // 2. Walk attribute chain with 64-bit bounds checks
        int attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(20, 2));
        string? bestName = null;
        byte bestNamespace = 2;
        ulong parentFrn = 0;
        uint fileAttrs = 0;
        ulong logicalSize = 0, allocatedSize = 0;

        while (attrOffset >= 42 && attrOffset + 8 <= record.Length)
        {
            uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset, 4));
            if (attrType == 0xFFFFFFFF) break;

            uint attrLen = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 4, 4));
            if (attrLen < 16 || (long)attrOffset + attrLen > record.Length) break;

            byte nonResident = record[attrOffset + 8];
            byte nameLen = record[attrOffset + 9];

            if (attrType == 0x30 && nonResident == 0 && attrOffset + 22 <= record.Length)
            {
                ushort contentOff = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(attrOffset + 20, 2));
                int valOff = attrOffset + contentOff;
                if (valOff + 66 <= attrOffset + (int)attrLen)
                {
                    byte ns = record[valOff + 65];
                    byte fnChars = record[valOff + 64];
                    int fnBytes = fnChars * 2;
                    if ((bestName == null || (bestNamespace == 2 && ns != 2)) && valOff + 66 + fnBytes <= attrOffset + (int)attrLen)
                    {
                        parentFrn = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(valOff, 8)) & 0x0000FFFFFFFFFFFFUL;
                        fileAttrs = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(valOff + 56, 4));
                        bestName = Encoding.Unicode.GetString(record.Slice(valOff + 66, fnBytes));
                        bestNamespace = ns;
                    }
                }
            }
            else if (attrType == 0x80 && nameLen == 0)
            {
                if (nonResident == 0 && attrOffset + 20 <= record.Length)
                {
                    logicalSize = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 16, 4));
                    allocatedSize = 0;
                }
                else if (nonResident != 0 && attrOffset + 56 <= record.Length)
                {
                    allocatedSize = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(attrOffset + 40, 8));
                    logicalSize = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(attrOffset + 48, 8));
                }
            }

            attrOffset += (int)attrLen;
        }

        if (baseFrn != 0 && bestName == null)
        {
            entry = new MftEntry(frn, 0, string.Empty, logicalSize, allocatedSize, false, false, false);
            return true;
        }

        if (bestName == null) return false;
        bool isCloudOnly = (fileAttrs & FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0;
        bool isReparse = (fileAttrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        entry = new MftEntry(
            frn,
            parentFrn,
            bestName,
            logicalSize,
            isCloudOnly ? 0UL : allocatedSize,
            isDir || (fileAttrs & FILE_ATTRIBUTE_DIRECTORY) != 0,
            isReparse,
            isCloudOnly);
        return true;
    }

    public (StorageNode Root, List<ExtensionStat> Extensions)? TryScanVolume(
        string driveRoot,
        IProgress<ScanProgress>? progress,
        CancellationToken ct)
    {
        if (!TryQueryNtfsVolumeGeometry(driveRoot, out var vol))
            return null;

        string rootDrive = Path.GetPathRoot(driveRoot)!.TrimEnd('\\');
        using SafeFileHandle hVol = Win32Api.CreateFileW(
            $@"\\.\{rootDrive}",
            Win32Api.GENERIC_READ,
            Win32Api.FILE_SHARE_READ | Win32Api.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Api.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (hVol.IsInvalid) return null;

        int recSize = (int)vol.BytesPerFileRecordSegment;
        long mftStartByte = vol.MftStartLcn * vol.BytesPerCluster;
        using var volStream = new FileStream(hVol, FileAccess.Read, bufferSize: 65536, isAsync: false);

        byte[] rec0 = new byte[recSize];
        volStream.Seek(mftStartByte, SeekOrigin.Begin);
        if (volStream.Read(rec0, 0, recSize) < recSize)
            return null;

        var runs = ExtractMftDataRuns(rec0, vol.BytesPerSector);
        if (runs.Count == 0)
        {
            long estClusters = Math.Max(1, vol.MftValidDataLength / vol.BytesPerCluster);
            runs.Add((vol.MftStartLcn, estClusters));
        }

        var entries = new Dictionary<ulong, MftEntry>(65536);
        var extAccum = new Dictionary<ulong, (ulong Logical, ulong Alloc)>();
        const int chunkRecords = 2048;
        byte[] chunkBuf = new byte[chunkRecords * recSize];
        ulong currentFrn = 0;
        long filesCount = 0;
        long dirsCount = 0;
        long totalLogicalBytes = 0;

        foreach (var (lcn, clusterCount) in runs)
        {
            ct.ThrowIfCancellationRequested();
            long runBytes = clusterCount * vol.BytesPerCluster;
            long remaining = runBytes;
            volStream.Seek(lcn * vol.BytesPerCluster, SeekOrigin.Begin);

            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(chunkBuf.Length, remaining);
                toRead -= toRead % recSize;
                if (toRead <= 0) break;

                int read = volStream.Read(chunkBuf, 0, toRead);
                if (read <= 0) break;

                int recs = read / recSize;
                for (int r = 0; r < recs; r++)
                {
                    var slice = chunkBuf.AsSpan(r * recSize, recSize);
                    if (TryParseRecord(slice, currentFrn, vol.BytesPerSector, out var parsed, out ulong baseFrn))
                    {
                        if (baseFrn != 0)
                        {
                            extAccum[baseFrn] = extAccum.TryGetValue(baseFrn, out var acc)
                                ? (acc.Logical + parsed.LogicalSize, acc.Alloc + parsed.AllocatedSize)
                                : (parsed.LogicalSize, parsed.AllocatedSize);
                        }
                        else if (!entries.ContainsKey(currentFrn))
                        {
                            entries[currentFrn] = parsed;
                            if (parsed.IsDirectory) dirsCount++;
                            else
                            {
                                filesCount++;
                                totalLogicalBytes += (long)parsed.LogicalSize;
                            }
                        }
                    }
                    currentFrn++;
                }

                remaining -= read;
                if ((currentFrn & 0x3FFF) == 0)
                    progress?.Report(new ScanProgress(filesCount, dirsCount, totalLogicalBytes));
            }
        }

        // Merge extension record $DATA sizes onto base FRNs
        foreach (var (bFrn, extra) in extAccum)
        {
            if (entries.TryGetValue(bFrn, out var baseEntry))
            {
                entries[bFrn] = baseEntry with
                {
                    LogicalSize = baseEntry.LogicalSize + extra.Logical,
                    AllocatedSize = baseEntry.IsCloudPlaceholder ? 0UL : baseEntry.AllocatedSize + extra.Alloc
                };
            }
        }

        // Build StorageNode tree from FRN 5
        var nodes = new Dictionary<ulong, StorageNode>(entries.Count);
        foreach (var (frn, e) in entries)
        {
            if (frn < NTFS_ROOT_FRN && frn != NTFS_ROOT_FRN) continue;
            if (e.Name.StartsWith("$", StringComparison.Ordinal)) continue;

            string ext = e.IsDirectory ? string.Empty : Path.GetExtension(e.Name).ToLowerInvariant();
            nodes[frn] = new StorageNode
            {
                Name = frn == NTFS_ROOT_FRN ? rootDrive + "\\" : e.Name,
                IsDirectory = e.IsDirectory,
                Extension = ext,
                Category = e.IsDirectory ? FileCategory.Other : StorageAnalyzerService.CategorizeExtension(ext),
                SizeBytes = (long)e.LogicalSize,
                FileCount = e.IsDirectory ? 0 : 1,
                FolderCount = 0
            };
        }

        if (!nodes.TryGetValue(NTFS_ROOT_FRN, out var rootNode))
            return null;
        rootNode.FullPath = rootDrive + "\\";

        var extMap = new ConcurrentDictionary<string, (long Bytes, long Count, FileCategory Cat)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (frn, e) in entries)
        {
            if (frn == NTFS_ROOT_FRN || !nodes.TryGetValue(frn, out var child)) continue;
            if (nodes.TryGetValue(e.ParentFrn, out var parent) && parent != child)
            {
                child.Parent = parent;
                parent.Children.Add(child);
            }
            if (!e.IsDirectory)
            {
                string extKey = string.IsNullOrEmpty(child.Extension) ? "(no ext)" : child.Extension;
                extMap.AddOrUpdate(extKey,
                    _ => (child.SizeBytes, 1, child.Category),
                    (_, cur) => (cur.Bytes + child.SizeBytes, cur.Count + 1, cur.Cat));
            }
        }

        var visited = new HashSet<ulong>();
        AccumulateTreeSizes(rootNode, rootNode.FullPath, visited);
        StorageAnalyzerService.RecomputePercentages(rootNode);
        rootNode.PercentOfParent = 100.0;
        rootNode.IsExpanded = true;

        var extensions = extMap
            .Select(kv => new ExtensionStat
            {
                Extension = kv.Key,
                Category = kv.Value.Cat,
                TotalBytes = kv.Value.Bytes,
                FileCount = kv.Value.Count,
                ColorHex = StorageAnalyzerService.GetCategoryColorHex(kv.Value.Cat)
            })
            .OrderByDescending(x => x.TotalBytes)
            .Take(100)
            .ToList();

        return (rootNode, extensions);
    }

    private static void AccumulateTreeSizes(StorageNode node, string currentPath, HashSet<ulong> visited)
    {
        node.FullPath = currentPath;
        if (!node.IsDirectory) return;

        long sumBytes = 0;
        long sumFiles = 0;
        long sumFolders = 0;
        foreach (var child in node.Children)
        {
            string childPath = currentPath.EndsWith('\\') ? currentPath + child.Name : currentPath + "\\" + child.Name;
            if (child.IsDirectory)
            {
                sumFolders++;
                AccumulateTreeSizes(child, childPath, visited);
                sumFolders += child.FolderCount;
            }
            else
            {
                child.FullPath = childPath;
            }
            sumBytes += child.SizeBytes;
            sumFiles += child.FileCount;
        }
        node.SizeBytes = sumBytes;
        node.FileCount = sumFiles;
        node.FolderCount = sumFolders;
    }

    private static List<(long Lcn, long ClusterCount)> ExtractMftDataRuns(Span<byte> rec0, uint bytesPerSector)
    {
        var runs = new List<(long, long)>();
        if (rec0.Length < 48 || BinaryPrimitives.ReadUInt32LittleEndian(rec0) != MFT_SIGNATURE_FILE)
            return runs;

        ushort usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec0.Slice(4, 2));
        ushort usaCount = BinaryPrimitives.ReadUInt16LittleEndian(rec0.Slice(6, 2));
        if (usaCount < 2 || usaOffset < 42 || (long)usaOffset + usaCount * 2L > rec0.Length) return runs;

        ushort usn = BinaryPrimitives.ReadUInt16LittleEndian(rec0.Slice(usaOffset, 2));
        for (int s = 1; s < usaCount; s++)
        {
            int idx = (int)(s * bytesPerSector - 2);
            if (idx + 2 > rec0.Length || BinaryPrimitives.ReadUInt16LittleEndian(rec0.Slice(idx, 2)) != usn) return runs;
            rec0[idx] = rec0[usaOffset + s * 2];
            rec0[idx + 1] = rec0[usaOffset + s * 2 + 1];
        }

        int attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec0.Slice(20, 2));
        while (attrOffset >= 42 && attrOffset + 8 <= rec0.Length)
        {
            uint attrType = BinaryPrimitives.ReadUInt32LittleEndian(rec0.Slice(attrOffset, 4));
            if (attrType == 0xFFFFFFFF) break;
            uint attrLen = BinaryPrimitives.ReadUInt32LittleEndian(rec0.Slice(attrOffset + 4, 4));
            if (attrLen < 16 || (long)attrOffset + attrLen > rec0.Length) break;

            if (attrType == 0x80 && rec0[attrOffset + 8] != 0 && rec0[attrOffset + 9] == 0 && attrOffset + 34 <= rec0.Length)
            {
                ushort runOff = BinaryPrimitives.ReadUInt16LittleEndian(rec0.Slice(attrOffset + 32, 2));
                int pos = attrOffset + runOff;
                int end = attrOffset + (int)attrLen;
                long curLcn = 0;

                while (pos < end && rec0[pos] != 0)
                {
                    byte header = rec0[pos++];
                    int lenBytes = header & 0x0F;
                    int offBytes = (header >> 4) & 0x0F;
                    if (lenBytes == 0 || pos + lenBytes + offBytes > end) break;

                    long count = ReadSignedVarInt(rec0.Slice(pos, lenBytes), unsigned: true);
                    pos += lenBytes;
                    long delta = offBytes > 0 ? ReadSignedVarInt(rec0.Slice(pos, offBytes), unsigned: false) : 0;
                    pos += offBytes;
                    curLcn += delta;
                    if (offBytes > 0 && count > 0)
                        runs.Add((curLcn, count));
                }
                break;
            }
            attrOffset += (int)attrLen;
        }
        return runs;
    }

    private static long ReadSignedVarInt(ReadOnlySpan<byte> bytes, bool unsigned)
    {
        long val = 0;
        for (int i = 0; i < bytes.Length && i < 8; i++)
            val |= ((long)bytes[i]) << (8 * i);
        if (!unsigned && bytes.Length > 0 && bytes.Length < 8 && (bytes[^1] & 0x80) != 0)
            val |= -1L << (8 * bytes.Length);
        return val;
    }
}
