using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace LanDesk;

internal sealed record TransferEntry(string SourcePath, string RelativePath, bool IsDirectory, long? Length);

internal sealed class ClipboardFileCopy
{
    private const long MiB = 1024L * 1024;
    private static readonly TimeSpan ConfirmationWindow = TimeSpan.FromSeconds(12);
    internal Guid RequestId { get; private init; } = Guid.NewGuid();
    internal long Started => Volatile.Read(ref shownAt);
    private CoreConfirmation? display;
    internal static ClipboardFileCopy View(CoreConfirmation c) =>
        new(Array.Empty<string>(), default, Array.Empty<long?>())
        { RequestId = c.Id, display = c, shownAt = c.Started };
    private long shownAt;
    private int decision;

    internal TransferEntry[] Entries { get; }
    internal int FileCount { get; }
    internal int EmptyDirCount { get; }
    internal bool ExceedsFileLimit { get; }
    internal string ContentHashHex { get; }
    internal ClipboardFiles.Stamp Stamp { get; }
    internal string TargetPeerPin { get; }
    internal long? Total { get; }

    internal ClipboardFileCopy(TransferEntry[] entries, int fileCount, int emptyDirCount, bool exceedsFileLimit,
        string contentHashHex, ClipboardFiles.Stamp stamp, string targetPeerPin = "")
    {
        Entries = entries;
        FileCount = fileCount;
        EmptyDirCount = emptyDirCount;
        ExceedsFileLimit = exceedsFileLimit;
        ContentHashHex = contentHashHex;
        Stamp = stamp;
        TargetPeerPin = targetPeerPin;
        var fileEntries = entries.Where(e => !e.IsDirectory).ToArray();
        Total = fileEntries.All(e => e.Length.HasValue) ? fileEntries.Sum(e => e.Length!.Value) : null;
    }

    // Compatibility constructor for automated tests inspecting flat file lists
    internal ClipboardFileCopy(string[] paths, ClipboardFiles.Stamp stamp, long?[] lengths, string targetPeerPin = "")
        : this(
            paths.Select((p, i) => new TransferEntry(p, Path.GetFileName(p), false, i < lengths.Length ? lengths[i] : null)).ToArray(),
            paths.Length, 0, false, ComputeQuickHash(paths, lengths), stamp, targetPeerPin)
    { }

    internal bool Expired => Volatile.Read(ref shownAt) is > 0 and var t && Stopwatch.GetElapsedTime(t) >= ConfirmationWindow;
    internal int Decision => Volatile.Read(ref decision);
    internal void MarkShown() => Interlocked.CompareExchange(ref shownAt, Stopwatch.GetTimestamp(), 0);

    internal double RemainingFraction
    {
        get
        {
            var t = Volatile.Read(ref shownAt);
            if (t <= 0) return 1.0;
            var elapsed = Stopwatch.GetElapsedTime(t).TotalSeconds;
            return Math.Clamp(1.0 - elapsed / ConfirmationWindow.TotalSeconds, 0.0, 1.0);
        }
    }

    internal bool Decide(bool send, out bool wasExpired)
    {
        wasExpired = send && Expired;
        var next = send && !wasExpired ? 1 : -1;
        Interlocked.CompareExchange(ref decision, next, 0);
        return Volatile.Read(ref decision) == 1;
    }

    internal string Summary
    {
        get
        {
            if (display is not null) return display.Summary;
            var itemText = EmptyDirCount > 0 && FileCount == 0
                ? $"{EmptyDirCount} 个空文件夹"
                : EmptyDirCount > 0
                    ? $"{FileCount} 个文件 + {EmptyDirCount} 个空文件夹"
                    : $"{FileCount} 个文件";
            return Total is { } bytes ? $"{itemText} · {FileReceipt.FormatSize(bytes)}" : $"{itemText} · 大小待确定";
        }
    }

    internal string FilePreview => display?.Preview ?? Entries.Length switch
    {
        0 => "",
        1 => Entries[0].RelativePath,
        _ => $"{Entries[0].RelativePath} 等 {Entries.Length} 项"
    };

    internal bool NeedsConfirmation(int automaticMiB) => automaticMiB != -1 &&
        (automaticMiB == 0 || Total is not { } bytes || bytes > automaticMiB * MiB);

    /// <summary>
    /// Recursively expands selected files AND folders into flat relative transfer entries.
    /// Empty folders do NOT count toward maxFiles, while their exact directory structure is preserved!
    /// Pass maxFiles = null for unlimited manual Transfer Center batches.
    /// </summary>
    internal static ClipboardFileCopy Inspect(string[] topPaths, ClipboardFiles.Stamp stamp,
        string targetPeerPin = "", int? maxFiles = 100)
    {
        var entries = new List<TransferEntry>();
        var fileCount = 0;
        var emptyDirCount = 0;
        var exceedsLimit = false;
        var sigLines = new List<string>();
        var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawPath in topPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            var baseName = Path.GetFileName(full);
            if (string.IsNullOrWhiteSpace(baseName)) continue;
            if (!usedRoots.Add(baseName)) continue;

            if (Directory.Exists(full))
            {
                TraverseDirectory(full, baseName, 0);
            }
            else if (File.Exists(full))
            {
                AddFile(full, baseName);
            }
            if (exceedsLimit) break;
        }

        sigLines.Sort(StringComparer.Ordinal);
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', sigLines)));
        var hashHex = Convert.ToHexString(hashBytes);
        return new ClipboardFileCopy(entries.ToArray(), fileCount, emptyDirCount, exceedsLimit, hashHex, stamp, targetPeerPin);

        void AddFile(string filePath, string relPath)
        {
            fileCount++;
            if (maxFiles is { } cap && fileCount > cap)
            {
                exceedsLimit = true;
                return;
            }
            long? len = null;
            long mtime = 0;
            try
            {
                var info = new FileInfo(filePath);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) return;
                len = info.Length;
                mtime = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
            entries.Add(new TransferEntry(filePath, relPath, IsDirectory: false, len));
            sigLines.Add($"F|{relPath}|{len ?? -1}|{mtime}");
        }

        void TraverseDirectory(string dirPath, string relDir, int depth)
        {
            if (depth > 24 || exceedsLimit) return;
            try
            {
                var dirInfo = new DirectoryInfo(dirPath);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) return;
                var childFiles = dirInfo.GetFiles();
                var childDirs = dirInfo.GetDirectories();
                if (childFiles.Length == 0 && childDirs.Length == 0)
                {
                    // Empty folder: does NOT count toward fileCount, preserved intact!
                    emptyDirCount++;
                    entries.Add(new TransferEntry(dirPath, relDir, IsDirectory: true, 0));
                    sigLines.Add($"D|{relDir}");
                    return;
                }
                foreach (var f in childFiles)
                {
                    AddFile(f.FullName, relDir + "/" + f.Name);
                    if (exceedsLimit) return;
                }
                foreach (var sub in childDirs)
                {
                    TraverseDirectory(sub.FullName, relDir + "/" + sub.Name, depth + 1);
                    if (exceedsLimit) return;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    private static string ComputeQuickHash(string[] paths, long?[] lengths)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < paths.Length; i++)
            sb.Append(paths[i]).Append('|').Append(i < lengths.Length ? lengths[i] ?? -1 : -1).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }
}
