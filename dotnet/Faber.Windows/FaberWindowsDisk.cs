using System.IO.Enumeration;
using System.Text.Json;

namespace Faber.Windows;

/// <summary>
/// Fast Windows volume capacity queries (<see cref="DriveInfo"/>) and Win32
/// <c>FindFirstFileExW</c>-backed directory size scanning (<see cref="FileSystemEnumerable{TResult}"/>).
/// </summary>
public static class FaberWindowsDisk
{
    public sealed record VolumeStats(
        string Root,
        string Label,
        long TotalBytes,
        long AvailableBytes,
        long FreeBytes,
        long UsedBytes);

    public sealed record DirEntrySize(string Path, string Name, long Bytes, long FileCount);

    /// <summary>Query capacity statistics for the drive hosting <paramref name="path"/> (defaults to system root).</summary>
    public static VolumeStats GetVolumeStats(string? path = null)
    {
        var target = string.IsNullOrWhiteSpace(path)
            ? (OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\" : "/")
            : Path.GetFullPath(path);
        var root = Path.GetPathRoot(target) ?? target;
        var drive = new DriveInfo(root);
        var total = drive.TotalSize;
        var avail = drive.AvailableFreeSpace;
        var free = drive.TotalFreeSpace;
        var used = Math.Max(0L, total - avail);
        var label = "";
        try { label = drive.VolumeLabel; } catch { }
        return new VolumeStats(drive.Name, label, total, avail, free, used);
    }

    public static string GetVolumeStatsJson(string? path = null)
    {
        try
        {
            var stats = GetVolumeStats(path);
            return JsonSerializer.Serialize(new
            {
                root = stats.Root,
                label = stats.Label,
                total_bytes = stats.TotalBytes,
                available_bytes = stats.AvailableBytes,
                free_bytes = stats.FreeBytes,
                used_bytes = stats.UsedBytes,
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Recursively sum bytes under <paramref name="rootDir"/> using .NET's low-allocation
    /// <see cref="FileSystemEnumerable{TResult}"/> (skips reparse points/junctions and inaccessible entries).
    /// </summary>
    public static (long TotalBytes, long FileCount) MeasureDirectory(string rootDir)
    {
        if (!Directory.Exists(rootDir)) return (0L, 0L);

        long totalBytes = 0;
        long fileCount = 0;
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var enumerable = new FileSystemEnumerable<long>(
            rootDir,
            (ref FileSystemEntry entry) => entry.IsDirectory ? -1L : entry.Length,
            opts);
        foreach (var len in enumerable)
        {
            if (len >= 0)
            {
                totalBytes += len;
                fileCount++;
            }
        }
        return (totalBytes, fileCount);
    }

    /// <summary>
    /// Scan immediate child directories of <paramref name="rootDir"/> and return them sorted descending by size.
    /// </summary>
    public static List<DirEntrySize> ScanTopChildren(string rootDir, int maxResults = 20)
    {
        var results = new List<DirEntrySize>();
        if (!Directory.Exists(rootDir)) return results;

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var child in Directory.EnumerateDirectories(rootDir, "*", opts))
        {
            var (bytes, count) = MeasureDirectory(child);
            results.Add(new DirEntrySize(child, Path.GetFileName(child), bytes, count));
        }
        results.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        if (maxResults > 0 && results.Count > maxResults)
        {
            results.RemoveRange(maxResults, results.Count - maxResults);
        }
        return results;
    }

    public static string ScanTopChildrenJson(string rootDir, int maxResults = 20)
    {
        var items = ScanTopChildren(rootDir, maxResults);
        return JsonSerializer.Serialize(items.Select(x => new
        {
            path = x.Path,
            name = x.Name,
            bytes = x.Bytes,
            files = x.FileCount,
        }));
    }
}
