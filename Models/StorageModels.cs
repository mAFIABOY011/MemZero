using System.Collections.ObjectModel;

namespace MemZero.Models;

public enum FileCategory
{
    Executables,
    Media,
    Archives,
    AiModels,
    CodeDev,
    SystemLogs,
    Other
}

public class StorageNode : ObservableObject
{
    private bool _isExpanded;
    private bool _isSelected;

    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public long FileCount { get; set; }
    public long FolderCount { get; set; }
    public string Extension { get; set; } = string.Empty;
    public DateTime LastModified { get; set; }
    public double PercentOfParent { get; set; }
    public bool IsDirectory { get; set; }
    public StorageNode? Parent { get; set; }
    public FileCategory Category { get; set; } = FileCategory.Other;
    public ObservableCollection<StorageNode> Children { get; } = new();

    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    public string FormattedSize => FormatBytes(SizeBytes);
    public string PercentText => $"{PercentOfParent:F1}%";

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        double gb = mb / 1024.0;
        if (gb < 1024) return $"{gb:F2} GB";
        return $"{gb / 1024.0:F2} TB";
    }
}

public class ExtensionStat
{
    public string Extension { get; set; } = string.Empty;
    public FileCategory Category { get; set; }
    public long TotalBytes { get; set; }
    public long FileCount { get; set; }
    public string ColorHex { get; set; } = "#64748B";
    public string FormattedSize => StorageNode.FormatBytes(TotalBytes);
}

public record ScanProgress(long FilesScanned, long FoldersScanned, long TotalBytes);

public class JunkCategoryItem : ObservableObject
{
    private bool _isSelected = true;
    private long _reclaimableBytes;
    private long _fileCount;
    private string _statusText = "Ready to scan";

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Paths { get; set; } = new();
    public bool IsRecycleBin { get; set; }

    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }
    public long ReclaimableBytes
    {
        get => _reclaimableBytes;
        set
        {
            if (SetProperty(ref _reclaimableBytes, value))
                OnPropertyChanged(nameof(FormattedSize));
        }
    }
    public long FileCount { get => _fileCount; set => SetProperty(ref _fileCount, value); }
    public string StatusText { get => _statusText; set => SetProperty(ref _statusText, value); }
    public string FormattedSize => StorageNode.FormatBytes(ReclaimableBytes);
}

public sealed record DuplicateFileGroup(string Sha256, long SizeBytes, List<string> FilePaths, List<string>? ReferencePaths = null)
{
    public string FormattedSize => StorageNode.FormatBytes(SizeBytes);
    public long WastedBytes => Math.Max(0, (long)(FilePaths.Count - 1) * SizeBytes);
    public string FormattedWasted => StorageNode.FormatBytes(WastedBytes);
    public string KeeperPath => ReferencePaths?.FirstOrDefault() ?? FilePaths.FirstOrDefault() ?? string.Empty;
    public IReadOnlyList<string> RemovablePaths => FilePaths.Where(p =>
        !string.Equals(p, KeeperPath, StringComparison.OrdinalIgnoreCase) &&
        !(ReferencePaths?.Contains(p, StringComparer.OrdinalIgnoreCase) ?? false)).ToList();
    public string Summary => ReferencePaths is { Count: > 0 }
        ? $"{FilePaths.Count} copies × {FormattedSize} ({ReferencePaths.Count} Reference Protected · {KeeperPath})"
        : $"{FilePaths.Count} copies × {FormattedSize} ({KeeperPath})";
}
