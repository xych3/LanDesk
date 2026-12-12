using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LanDesk;

internal enum ClipboardHistoryKind { Text = 1, Image = 2 }

internal sealed record ClipboardHistoryItem(
    Guid Id,
    DateTimeOffset Timestamp,
    bool Outgoing,
    ClipboardHistoryKind Kind,
    bool Pinned,
    string Preview,
    int ByteLength,
    int CharCount,
    int ImageWidth = 0,
    int ImageHeight = 0,
    string? FullText = null,
    string? ImageCachePath = null,
    string? ContentHash = null);

/// <summary>
/// Bounded, pinnable, deduplicated clipboard history persisted atomically per user.
/// Repeated Ctrl+C of identical text or identical image never creates duplicate cards.
/// </summary>
internal sealed class ClipboardHistory
{
    private const int MaxUnpinned = 40;
    private const int MaxPinned = 20;
    private const int MaxInlineTextChars = 256 * 1024;
    private const int MaxCachedImages = 24;
    private static readonly string DefaultRoot = PortableData.Root;

    private readonly object gate = new();
    private readonly string filePath;
    private readonly string cacheDir;
    private readonly List<ClipboardHistoryItem> items = [];
    private int version;
    private int persisted;
    internal int PersistedVersion => Volatile.Read(ref persisted);
    internal void Reload()
    {
        Load();
        Interlocked.Increment(ref version);
        Changed?.Invoke();
    }
    private Task? saving;
    private bool dirty;

    internal Task FlushAsync()
    {
        lock (gate) return saving ?? Task.CompletedTask;
    }

    internal event Action? Changed;

    internal ClipboardHistory(string? rootFolder = null)
    {
        var root = rootFolder ?? DefaultRoot;
        filePath = Path.Combine(root, "clipboard-history.json");
        cacheDir = Path.Combine(root, "ClipCache");
        Load();
    }

    internal int Version => Volatile.Read(ref version);

    internal ClipboardHistoryItem[] Snapshot()
    {
        lock (gate)
        {
            return items
                .OrderByDescending(i => i.Pinned)
                .ThenByDescending(i => i.Timestamp)
                .ToArray();
        }
    }

    internal void RecordText(string text, bool outgoing, int utf8ByteLength)
    {
        if (string.IsNullOrEmpty(text)) return;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var preview = MakePreview(text);
        // An incomplete prefix must never be offered as a copy of the original.
        var full = text.Length <= MaxInlineTextChars ? text : null;
        var item = new ClipboardHistoryItem(
            Guid.NewGuid(), DateTimeOffset.Now, outgoing, ClipboardHistoryKind.Text,
            Pinned: false, preview, utf8ByteLength, text.Length,
            FullText: full, ContentHash: hash);
        InsertDeduplicated(item);
    }

    internal void RecordImage(byte[] pngBytes, bool outgoing)
    {
        if (pngBytes.Length == 0) return;
        var hash = Convert.ToHexString(SHA256.HashData(pngBytes));

        // Strict dedup before writing a duplicate PNG file to ClipCache!
        lock (gate)
        {
            var existingIdx = items.FindIndex(e => e.Kind == ClipboardHistoryKind.Image &&
                string.Equals(e.ContentHash, hash, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0) return;
        }

        int w = 0, h = 0;
        try
        {
            using var ms = new MemoryStream(pngBytes, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            w = img.Width;
            h = img.Height;
        }
        catch { }

        var id = Guid.NewGuid();
        string? savedPath = null;
        try
        {
            Directory.CreateDirectory(cacheDir);
            savedPath = Path.Combine(cacheDir, id.ToString("N") + ".png");
            File.WriteAllBytes(savedPath, pngBytes);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            savedPath = null;
        }

        var dimText = w > 0 && h > 0 ? $"{w} × {h} 像素" : "PNG 截图";
        var item = new ClipboardHistoryItem(
            id, DateTimeOffset.Now, outgoing, ClipboardHistoryKind.Image,
            Pinned: false, $"{dimText}  ·  {FileReceipt.FormatSize(pngBytes.Length)}",
            pngBytes.Length, 0, w, h, ImageCachePath: savedPath, ContentHash: hash);
        InsertDeduplicated(item);
    }

    internal bool TogglePin(Guid id)
    {
        var changed = false;
        lock (gate)
        {
            var idx = items.FindIndex(i => i.Id == id);
            if (idx < 0) return false;
            var current = items[idx];
            if (!current.Pinned && items.Count(i => i.Pinned) >= MaxPinned)
                return false;
            items[idx] = current with { Pinned = !current.Pinned };
            changed = true;
            SaveLocked();
            Interlocked.Increment(ref version);
        }
        if (changed) Changed?.Invoke();
        return true;
    }

    internal void Delete(Guid id)
    {
        string? orphanImage = null;
        var changed = false;
        lock (gate)
        {
            var idx = items.FindIndex(i => i.Id == id);
            if (idx >= 0)
            {
                orphanImage = items[idx].ImageCachePath;
                items.RemoveAt(idx);
                changed = true;
                SaveLocked();
                Interlocked.Increment(ref version);
            }
        }
        TryDeleteFile(orphanImage);
        if (changed) Changed?.Invoke();
    }

    internal void ClearUnpinned()
    {
        List<string?> orphans = [];
        var changed = false;
        lock (gate)
        {
            for (var i = items.Count - 1; i >= 0; i--)
            {
                if (!items[i].Pinned)
                {
                    orphans.Add(items[i].ImageCachePath);
                    items.RemoveAt(i);
                    changed = true;
                }
            }
            if (changed)
            {
                SaveLocked();
                Interlocked.Increment(ref version);
            }
        }
        foreach (var path in orphans) TryDeleteFile(path);
        if (changed) Changed?.Invoke();
    }

    internal byte[]? ReadImageBytes(ClipboardHistoryItem item)
    {
        if (item.Kind != ClipboardHistoryKind.Image || string.IsNullOrWhiteSpace(item.ImageCachePath)) return null;
        try
        {
            if (!OwnsCachePath(item) || !File.Exists(item.ImageCachePath) ||
                new FileInfo(item.ImageCachePath).Length > 24L * 1024 * 1024) return null;
            return File.ReadAllBytes(item.ImageCachePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private void InsertDeduplicated(ClipboardHistoryItem item)
    {
        List<string?> evictedImages = [];
        var changed = false;
        lock (gate)
        {
            var dupIdx = items.FindIndex(existing =>
                existing.Kind == item.Kind &&
                ((!string.IsNullOrEmpty(item.ContentHash) &&
                  string.Equals(existing.ContentHash, item.ContentHash, StringComparison.OrdinalIgnoreCase)) ||
                 (item.Kind == ClipboardHistoryKind.Text && existing.FullText is not null &&
                  string.Equals(existing.FullText, item.FullText, StringComparison.Ordinal))));
            if (dupIdx >= 0)
            {
                // Identical content already exists (pinned or unpinned): count strictly once — do not add a duplicate!
                if (item.Kind == ClipboardHistoryKind.Image && item.ImageCachePath != items[dupIdx].ImageCachePath)
                    evictedImages.Add(item.ImageCachePath);
                // Keep existing entry untouched (no repeated entry spam)
            }
            else
            {
                items.Insert(0, item);
                PruneLocked(evictedImages);
                SaveLocked();
                Interlocked.Increment(ref version);
                changed = true;
            }
        }
        foreach (var path in evictedImages) TryDeleteFile(path);
        if (changed) Changed?.Invoke();
    }

    private void PruneLocked(List<string?> evictedImages)
    {
        var unpinnedCount = 0;
        var imageCount = 0;
        for (var i = 0; i < items.Count;)
        {
            var entry = items[i];
            var drop = false;
            if (!entry.Pinned)
            {
                unpinnedCount++;
                if (unpinnedCount > MaxUnpinned) drop = true;
            }
            if (!drop && entry.Kind == ClipboardHistoryKind.Image)
            {
                imageCount++;
                if (imageCount > MaxCachedImages && !entry.Pinned) drop = true;
            }
            if (drop)
            {
                evictedImages.Add(entry.ImageCachePath);
                items.RemoveAt(i);
            }
            else i++;
        }
    }

    private static string MakePreview(string text)
    {
        var sb = new StringBuilder(220);
        var lines = 0;
        var lastWasSpace = false;
        foreach (var ch in text.Trim())
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                if (++lines >= 3) break;
                sb.Append('\n');
                lastWasSpace = false;
                continue;
            }
            if (char.IsControl(ch)) continue;
            if (ch is ' ' or '\t')
            {
                if (lastWasSpace) continue;
                sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(ch);
                lastWasSpace = false;
            }
            if (sb.Length >= 200)
            {
                sb.Append('…');
                break;
            }
        }
        return sb.Length > 0 ? sb.ToString() : "（空白文本）";
    }

    private bool OwnsCachePath(ClipboardHistoryItem item) =>
        string.Equals(Path.Combine(cacheDir, item.Id.ToString("N") + ".png"), item.ImageCachePath,
            StringComparison.OrdinalIgnoreCase);

    private void Load()
    {
        try
        {
            if (!File.Exists(filePath)) return;
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > 16 * 1024 * 1024) return;
            var loaded = JsonSerializer.Deserialize<List<ClipboardHistoryItem>>(stream);
            if (loaded is null) return;
            lock (gate)
            {
                items.Clear();
                foreach (var stored in loaded)
                {
                    var entry = stored.Kind == ClipboardHistoryKind.Image
                        ? stored with { ImageCachePath = Path.Combine(cacheDir, stored.Id.ToString("N") + ".png") }
                        : stored;
                    if (entry.Kind == ClipboardHistoryKind.Image &&
                        (!OwnsCachePath(entry) || !File.Exists(entry.ImageCachePath)))
                        continue;
                    items.Add(entry);
                }
                PruneLocked([]);
            }
        }
        catch { }
    }

    private void SaveLocked()
    {
        dirty = true;
        saving ??= Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(120).ConfigureAwait(false);
                ClipboardHistoryItem[] snapshot;
                lock (gate)
                {
                    if (!dirty) { saving = null; return; }
                    dirty = false;
                    snapshot = items.ToArray();
                }
                Persist(snapshot);
            }
        });
    }

    private void Persist(ClipboardHistoryItem[] snapshot)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(filePath)!);
            var tmp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, snapshot.Select(item => item with { ImageCachePath = null }));
                stream.Flush();
            }
            File.Move(tmp, filePath, overwrite: true);
            Interlocked.Increment(ref persisted);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
