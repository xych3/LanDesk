using System.Text.Json;

namespace LanDesk;

internal sealed record TransferHistoryItem(
    Guid Id,
    DateTimeOffset Timestamp,
    bool Outgoing,
    string DisplayName,
    string? OriginalName,
    string? SavedPath,
    long Length,
    string Status,
    string? Detail = null);

internal sealed class TransferHistory
{
    private const int MaxEntries = 50;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static string DefaultPath => Path.Combine(PortableData.Root, "history.json");

    private readonly object gate = new();
    private readonly string filePath;
    private readonly List<TransferHistoryItem> items = [];

    internal TransferHistory(string? path = null)
    {
        filePath = path ?? DefaultPath;
        Load();
    }

    internal TransferHistoryItem[] Snapshot()
    {
        lock (gate) return items.ToArray();
    }

    internal void Add(TransferHistoryItem item)
    {
        lock (gate)
        {
            PruneLocked();
            items.Insert(0, item);
            if (items.Count > MaxEntries) items.RemoveRange(MaxEntries, items.Count - MaxEntries);
            SaveLocked();
        }
    }

    internal void Remove(Guid id)
    {
        lock (gate)
        {
            if (items.RemoveAll(entry => entry.Id == id) > 0) SaveLocked();
        }
    }

    internal void Clear()
    {
        lock (gate)
        {
            items.Clear();
            SaveLocked();
        }
    }

    private void PruneLocked()
    {
        var cutoff = DateTimeOffset.UtcNow - Retention;
        items.RemoveAll(entry => entry.Timestamp < cutoff);
    }

    private int revision;
    internal int Revision => Volatile.Read(ref revision);
    internal void Reload() => Load();
    private void Load()
    {
        try
        {
            if (!File.Exists(filePath)) return;
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 256 * 1024) return;
            var loaded = JsonSerializer.Deserialize<List<TransferHistoryItem>>(stream);
            if (loaded is null) return;
            lock (gate)
            {
                items.Clear();
                foreach (var item in loaded)
                {
                    if (item.SavedPath is not { } path || Path.IsPathFullyQualified(path)) items.Add(item);
                    else if (PortableData.Within(Path.GetFullPath(path, PortableData.ProfileInbox), PortableData.ProfileInbox))
                        items.Add(item with { SavedPath = Path.GetFullPath(path, PortableData.ProfileInbox) });
                }
                PruneLocked();
                if (items.Count > MaxEntries) items.RemoveRange(MaxEntries, items.Count - MaxEntries);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { }
    }

    private void SaveLocked()
    {
        try
        {
            var folder = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            var temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, items.Select(item =>
                        item.SavedPath is { } path && PortableData.Within(path, PortableData.ProfileInbox)
                            ? item with { SavedPath = Path.GetRelativePath(PortableData.ProfileInbox, path) } : item));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, filePath, overwrite: true);
                Interlocked.Increment(ref revision);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
