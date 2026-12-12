namespace LanDesk;

internal sealed record ReceivedFile(string Path, long Length)
{
    internal string Name => System.IO.Path.GetFileName(Path);
}

internal sealed class FileReceipt(
    IReadOnlyList<ReceivedFile> files,
    bool copiedToClipboard,
    int missing = 0,
    IReadOnlyList<string>? clipboardPaths = null,
    bool isManual = false)
{
    internal CoreReceipt? ViewData { get; private init; }
    internal static FileReceipt FromPreview(CoreReceipt c) =>
        new([], c.Copied, c.Missing, [], c.Manual) { ViewData = c };
    internal bool HasFiles => ViewData?.HasFiles ?? (Files.Count > 0);
    internal bool CanCopy => ViewData?.CanCopy ?? (ClipboardPaths.Count > 0);
    private static readonly string[] Units = ["KiB", "MiB", "GiB", "TiB"];
    internal IReadOnlyList<ReceivedFile> Files => files;
    internal IReadOnlyList<string> ClipboardPaths => clipboardPaths ?? files.Select(f => f.Path).ToArray();
    internal bool CopiedToClipboard => copiedToClipboard;
    internal int Missing => missing;
    internal bool IsManual => isManual;
    internal string NameLines(int limit)
    {
        if (ViewData is { } ui) return limit == 1 ? ui.Short : ui.Detail;
        var names = Files.Count > 0
            ? Files.Select(file => file.Name)
            : ClipboardPaths.Select(path => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)));
        var count = Files.Count > 0 ? Files.Count : ClipboardPaths.Count;
        var rows = names.Take(limit).Select(name =>
        {
            var extension = Files.Count == 0 ? "文件夹" :
                Path.GetExtension(name) is { Length: > 1 } ext && ext.Length < name.Length
                    ? ext[1..].ToUpperInvariant() : "无扩展名";
            return $"{extension}  ·  {name}";
        });
        return string.Join("\n", rows) + (count > limit ? $"  另有 {count - limit} 项" : "");
    }

    internal string Summary => ViewData?.Summary ?? (missing == 0 ? SavedSummary : $"{SavedSummary} · {missing} 项未完成");
    private string SavedSummary
    {
        get
        {
            var totalBytes = files.Sum(file => file.Length);
            var folderRoots = ClipboardPaths.Count > 0 && files.Count == 0 ? ClipboardPaths.Count : 0;
            if (folderRoots > 0 && files.Count == 0)
                return $"{folderRoots} 个空文件夹";
            return $"{files.Count} 个文件，共 {FormatSize(totalBytes)}";
        }
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes:N0} 字节";
        var size = bytes / 1024.0;
        var unit = 0;
        while (size >= 1024 && unit < Units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {Units[unit]}";
    }
}
