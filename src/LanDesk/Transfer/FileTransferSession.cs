using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LanDesk.Protocol;
using LanDesk.Transfer;

namespace LanDesk;

[Flags]
internal enum ClipboardChannels : byte { None = 0, Text = 1, Files = 2, Images = 4, All = 7 }

internal enum NoticeKind { Text, Image, File, Warning }
internal sealed record ClipboardToastNotice(Guid Id, string Title, string Detail, bool IsWarning, NoticeKind Kind);

internal sealed class TransferOptions(DesktopPreferences preferences, TransferHistory? history = null,
    ClipboardHistory? clipboardHistory = null)
{
    private readonly object queueGate = new();
    private readonly Queue<OutgoingBatch> batches = new();
    private readonly List<(string PeerPin, Guid Batch, uint Failed)> pendingResults = [];
    private readonly Dictionary<(string Peer, Guid Id), ClipboardBatch> receivedBatches = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ClipboardChannels> negotiated = new();
    internal bool ClipboardReady => Channels != ClipboardChannels.None &&
        negotiated.Values.Any(flags => (flags & Channels) != 0);
    internal void SetNegotiated(string peer, ClipboardChannels? flags)
    {
        if (flags is null) negotiated.TryRemove(peer, out _);
        else negotiated[peer] = flags.Value;
        Notify();
    }
    private volatile DesktopPreferences desktop = preferences;
    private volatile bool paused;
    private volatile bool sendPaused;
    private volatile bool connected;
    private volatile string? activePeerPin;
    private volatile string status = "等待连接";
    private volatile FileReceipt? lastReceipt;
    private volatile ClipboardToastNotice? lastClipboardNotice;
    private volatile string? notice;
    private volatile TransferProgress? cancelSending;
    private string? failure;

    internal TransferHistory History { get; } = history ?? new TransferHistory();
    internal ClipboardHistory ClipboardHistory { get; } = clipboardHistory ?? new ClipboardHistory();
    internal event Action? Changed;

    internal string Inbox => desktop.Inbox ?? DesktopPreferences.DefaultInbox;
    internal DesktopPreferences Desktop => desktop;
    internal volatile TransferProgress? Sending;
    internal volatile TransferProgress? Receiving;
    internal volatile ClipboardFileCopy? Confirmation;

    internal bool Paused { get => paused; set { paused = value; Notify(); } }
    internal bool SendPaused { get => sendPaused; set { sendPaused = value; Notify(); } }
    internal ClipboardChannels Channels => paused ? ClipboardChannels.None :
        (desktop.SyncText ? ClipboardChannels.Text : ClipboardChannels.None) |
        (desktop.SyncFiles ? ClipboardChannels.Files : ClipboardChannels.None) |
        (desktop.SyncImages ? ClipboardChannels.Images : ClipboardChannels.None);
    internal bool Connected { get => connected; set { connected = value; Notify(); } }
    internal string? ActivePeerPin { get => activePeerPin; set { activePeerPin = value; Notify(); } }
    internal string Status { get => status; set { status = value; Notify(); } }
    internal FileReceipt? LastReceipt => lastReceipt;
    internal ClipboardToastNotice? LastClipboardNotice => lastClipboardNotice;
    internal string? Notice { get => notice; set { notice = value; Notify(); } }
    internal TransferProgress? CancelSending { get => cancelSending; set { cancelSending = value; Notify(); } }

    internal int QueuedBatchCount
    {
        get { lock (queueGate) return batches.Count; }
    }

    internal bool HasPeerMismatch
    {
        get
        {
            var current = activePeerPin;
            if (string.IsNullOrEmpty(current)) return false;
            lock (queueGate)
                return batches.TryPeek(out var batch) &&
                    !string.Equals(batch.TargetPeerPin, current, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal string? PendingTargetPeerPin
    {
        get { lock (queueGate) return batches.TryPeek(out var batch) ? batch.TargetPeerPin : null; }
    }

    internal void Notify() => Changed?.Invoke();

    internal void UpdateDesktop(DesktopPreferences next)
    {
        desktop = next;
        Notify();
    }

    internal void PublishClipboardNotice(string title, string detail, bool isWarning = false, NoticeKind kind = NoticeKind.Text)
    {
        if (isWarning) kind = NoticeKind.Warning;
        if (!Desktop.ShouldNotify(kind)) return;
        lastClipboardNotice = new ClipboardToastNotice(Guid.NewGuid(), title, detail, isWarning, kind);
        Notify();
    }

    internal void ShowReceipt(ReceivedFile[] files, string[] clipboardPaths, bool copiedToClipboard, int missing, bool isManual)
    {
        lastReceipt = new FileReceipt(files, copiedToClipboard, missing, clipboardPaths, isManual);
        if (missing == 0) notice = null;
        if (files.Length == 0 && clipboardPaths.Length > 0)
        {
            foreach (var dirPath in clipboardPaths)
            {
                History.Add(new TransferHistoryItem(
                    Guid.NewGuid(), DateTimeOffset.Now, Outgoing: false,
                    Path.GetFileName(dirPath) + "（空文件夹）", null, dirPath, 0,
                    copiedToClipboard ? "可粘贴" : "已保存", null));
            }
        }
        else
        {
            foreach (var file in files.Take(25))
            {
                History.Add(new TransferHistoryItem(
                    Guid.NewGuid(), DateTimeOffset.Now, Outgoing: false,
                    file.Name, null, file.Path, file.Length,
                    copiedToClipboard ? "可粘贴" : "已保存",
                    missing > 0 ? $"同批有 {missing} 项未完成" : null));
            }
        }
        Notify();
    }

    internal OutgoingBatch? NextBatch
    {
        get { lock (queueGate) return batches.TryPeek(out var batch) ? batch : null; }
    }

    internal TransferEntry? NextEntry => NextBatch?.Current;

    internal bool QueueEntries(TransferEntry[] entries, bool manual = false, string? targetPeerPin = null)
    {
        if (entries.Length == 0) return false;
        var target = targetPeerPin ?? activePeerPin;
        if (string.IsNullOrWhiteSpace(target) || target.Length != 64)
        {
            Notice = "尚未连接到目标设备，无法入队发送。";
            return false;
        }
        lock (queueGate)
        {
            if (batches.Count >= 16) return false;
            batches.Enqueue(new OutgoingBatch(entries, target, manual));
        }
        if (manual) sendPaused = false;
        Notify();
        return true;
    }

    /// <summary>Queues top-level files and/or folders. Manual mode has ZERO file count and size caps!</summary>
    internal bool QueueFiles(string[] paths, long?[]? lengths = null, bool manual = false, string? targetPeerPin = null)
    {
        if (paths.Length == 0) return false;
        var target = targetPeerPin ?? activePeerPin;
        if (string.IsNullOrWhiteSpace(target) || target.Length != 64)
        {
            Notice = "尚未连接到目标设备，无法入队发送。";
            return false;
        }
        // Check if paths actually exist on disk (real files/folders) vs synthetic unit-test paths
        var anyExists = paths.Any(p => File.Exists(p) || Directory.Exists(p));
        TransferEntry[] entries;
        if (anyExists)
        {
            var inspected = ClipboardFileCopy.Inspect(paths, ClipboardFiles.Current, target,
                maxFiles: manual ? null : Math.Clamp(desktop.ClipboardMaxFiles, 1, 100));
            if (inspected.Entries.Length == 0)
            {
                Notice = "所选内容为空或不可读取。";
                return false;
            }
            if (!manual && inspected.ExceedsFileLimit)
            {
                Notice = $"剪贴板最多同时同步 {desktop.ClipboardMaxFiles} 个文件，请通过「传输中心」拖放发送。";
                return false;
            }
            entries = inspected.Entries;
        }
        else
        {
            entries = paths.Select((p, i) => new TransferEntry(p, Path.GetFileName(p), false,
                lengths is not null && i < lengths.Length ? lengths[i] : null)).ToArray();
        }
        return QueueEntries(entries, manual, target);
    }

    internal bool ReassignQueuedToActivePeer()
    {
        var current = activePeerPin;
        if (string.IsNullOrWhiteSpace(current) || current.Length != 64) return false;
        var changed = false;
        lock (queueGate)
        {
            if (!batches.TryPeek(out var head) ||
                string.Equals(head.TargetPeerPin, current, StringComparison.OrdinalIgnoreCase))
                return false;
            var oldTarget = head.TargetPeerPin;
            foreach (var batch in batches)
            {
                if (string.Equals(batch.TargetPeerPin, oldTarget, StringComparison.OrdinalIgnoreCase))
                {
                    batch.ReassignTarget(current);
                    changed = true;
                }
            }
        }
        if (changed)
        {
            sendPaused = false;
            Status = "已按用户确认改发给当前连接设备。";
            Notify();
        }
        return changed;
    }

    internal void DiscardMismatchedBatches()
    {
        var current = activePeerPin;
        lock (queueGate)
        {
            if (string.IsNullOrWhiteSpace(current) || batches.Count == 0) return;
            var kept = new List<OutgoingBatch>();
            while (batches.Count > 0)
            {
                var batch = batches.Dequeue();
                if (string.Equals(batch.TargetPeerPin, current, StringComparison.OrdinalIgnoreCase))
                    kept.Add(batch);
            }
            foreach (var batch in kept) batches.Enqueue(batch);
            failure = null;
            Status = "已取消原设备的待发文件队列。";
        }
        Notify();
    }

    internal bool TryPeekResult(string peerPin, out (string PeerPin, Guid Batch, uint Failed) result)
    {
        lock (queueGate)
        {
            for (var i = 0; i < pendingResults.Count; i++)
            {
                if (string.Equals(pendingResults[i].PeerPin, peerPin, StringComparison.OrdinalIgnoreCase))
                {
                    result = pendingResults[i];
                    return true;
                }
            }
            result = default;
            return false;
        }
    }

    internal void RemoveResult((string PeerPin, Guid Batch, uint Failed) sent)
    {
        lock (queueGate)
        {
            for (var i = 0; i < pendingResults.Count; i++)
            {
                if (pendingResults[i].Batch == sent.Batch &&
                    string.Equals(pendingResults[i].PeerPin, sent.PeerPin, StringComparison.OrdinalIgnoreCase))
                {
                    pendingResults.RemoveAt(i);
                    return;
                }
            }
        }
    }

    internal void FinishEntry(bool success, long length = 0, string? errorDetail = null)
    {
        OutgoingBatch batch;
        TransferEntry entry;
        lock (queueGate)
        {
            batch = batches.Peek();
            entry = batch.Current;
            if (!success)
            {
                failure = entry.RelativePath;
                batch.Failed++;
            }
            batch.Index++;
            if (batch.Index == batch.Count)
            {
                batches.Dequeue();
                Status = failure is null ? "发送完成" : $"批次有 {batch.Failed} 项未完成 · {failure}";
                if (failure is null) notice = null;
                pendingResults.Add((batch.TargetPeerPin, batch.Id, batch.Failed));
                failure = null;
            }
        }
        if (!entry.IsDirectory || !success)
        {
            History.Add(new TransferHistoryItem(
                Guid.NewGuid(), DateTimeOffset.Now, Outgoing: true,
                entry.RelativePath, null, entry.SourcePath, length,
                success ? "已发送" : "发送失败", errorDetail));
        }
        Notify();
    }

    internal void DiscardQueuedFiles(Guid announced, string peerPin)
    {
        lock (queueGate)
        {
            var kept = new List<OutgoingBatch>();
            while (batches.Count > 0)
            {
                var batch = batches.Dequeue();
                if (!string.Equals(batch.TargetPeerPin, peerPin, StringComparison.OrdinalIgnoreCase))
                {
                    kept.Add(batch);
                    continue;
                }
                if (batch.Id == announced)
                    pendingResults.Add((batch.TargetPeerPin, batch.Id, batch.Failed + (uint)(batch.Count - batch.Index)));
            }
            foreach (var batch in kept) batches.Enqueue(batch);
            failure = null;
        }
        Notify();
    }

    internal void CancelBatch()
    {
        string? cancelledName = null;
        lock (queueGate)
        {
            if (batches.Count == 0) return;
            var batch = batches.Dequeue();
            cancelledName = batch.Index < batch.Count ? batch.Current.RelativePath : null;
            pendingResults.Add((batch.TargetPeerPin, batch.Id, batch.Failed + (uint)(batch.Count - batch.Index)));
            Status = "已取消发送。对端已保存的文件与校验过的暂存块会保留。";
            failure = null;
        }
        if (cancelledName is not null)
        {
            History.Add(new TransferHistoryItem(
                Guid.NewGuid(), DateTimeOffset.Now, Outgoing: true,
                cancelledName, null, null, 0, "已取消", "用户取消了发送"));
        }
        sendPaused = false;
        Notify();
    }

    internal FileOffer WithBatch(FileOffer offer)
    {
        lock (queueGate)
        {
            var batch = batches.Peek();
            var flags = offer.Flags | (batch.Manual ? FileOfferFlags.IsManual : FileOfferFlags.None);
            return offer with
            {
                BatchId = batch.Id,
                BatchIndex = (uint)batch.Index,
                BatchCount = (uint)batch.Count,
                Flags = flags
            };
        }
    }

    internal ClipboardBatch ObserveBatch(string peer, FileOffer offer, ClipboardFiles.Stamp stamp)
    {
        var id = offer.BatchId == Guid.Empty ? offer.Id : offer.BatchId;
        var batch = ObserveBatch(peer, id, offer.BatchCount, stamp);
        if (offer.IsManual) batch.IsManual = true;
        return batch;
    }

    internal ClipboardBatch ObserveBatch(string peer, Guid id, uint count, ClipboardFiles.Stamp stamp, Guid? active = null)
    {
        lock (queueGate)
        {
            if (!receivedBatches.TryGetValue((peer, id), out var batch))
            {
                var previous = receivedBatches.Keys.Where(k => k.Peer == peer).ToArray();
                foreach (var key in previous)
                    if (key.Id != active) receivedBatches[key].Ended = true;
                if (previous.Length >= 8)
                    receivedBatches.Remove(previous.First(k => k.Id != active));
                batch = new ClipboardBatch(id, count, stamp, Inbox);
                receivedBatches.Add((peer, id), batch);
            }
            if (batch.Count != count || batch.Ended)
                throw new InvalidDataException("文件报价与接收批次不一致。");
            return batch;
        }
    }

    internal void FinishIncoming(string peer, Guid batch, uint failed)
    {
        lock (queueGate)
        {
            if (!receivedBatches.TryGetValue((peer, batch), out var current)) return;
            if (failed > current.Count) throw new InvalidDataException("批次结果无效。");
            current.Ended = true;
        }
    }

    internal ClipboardBatch? TakeCompletedBatch(string peer, Guid? busy)
    {
        lock (queueGate)
        {
            var completed = receivedBatches.FirstOrDefault(p => p.Key.Peer == peer && p.Value.Ended && p.Key.Id != busy).Value;
            if (completed is not null) receivedBatches.Remove((peer, completed.Id));
            return completed;
        }
    }
}

internal sealed class OutgoingBatch(TransferEntry[] entries, string targetPeerPin, bool manual = false)
{
    private string targetPin = targetPeerPin;
    internal TransferEntry Current => entries[Index];
    internal int Count => entries.Length;
    internal bool Manual => manual;
    internal string TargetPeerPin => targetPin;
    internal int Index { get; set; }
    internal Guid Id { get; } = Guid.NewGuid();
    internal uint Failed { get; set; }
    internal void ReassignTarget(string nextPeerPin) => targetPin = nextPeerPin;
}

internal sealed class ClipboardBatch(Guid id, uint count, ClipboardFiles.Stamp stamp, string? inbox = null, bool isManual = false)
{
    private readonly SortedDictionary<uint, ReceivedFile> files = new();
    private readonly List<string> topLevelOrder = [];
    private readonly HashSet<string> topLevelSeen = new(StringComparer.OrdinalIgnoreCase);

    internal Guid Id => id;
    internal uint Count => count;
    internal ClipboardFiles.Stamp Stamp => stamp;
    internal string? Inbox => inbox;
    internal bool IsManual { get; set; } = isManual;
    internal bool Ended { get; set; }
    internal Dictionary<string, string> RootFolderMap { get; } = new(StringComparer.OrdinalIgnoreCase);

    internal void RecordFile(uint index, ReceivedFile file, string topLevelPath)
    {
        files[index] = file;
        AddTopLevel(topLevelPath);
    }

    private readonly HashSet<uint> emptyDirectories = [];
    internal void RecordEmptyDirectory(uint index, string topLevelPath)
    {
        emptyDirectories.Add(index);
        AddTopLevel(topLevelPath);
    }

    private void AddTopLevel(string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && topLevelSeen.Add(path))
            topLevelOrder.Add(path);
    }

    internal ReceivedFile[] SavedFiles() => files.Values.ToArray();
    internal string[] TopLevelPaths() => topLevelOrder.ToArray();
    internal int CompletedEntries => files.Count + emptyDirectories.Count;
}

internal sealed class FileTransferSession(Identity identity, TransferOptions options, DataAuthorizations? authorizations,
    IPEndPoint remote, byte[] peer,
    Func<ClipboardChannels, ClipboardFiles.Snapshot?>? snapshotReader = null,
    Func<ClipboardFiles.Stamp>? stampProvider = null,
    Func<string, ClipboardFiles.Stamp, bool>? textPublisher = null,
    Func<byte[], ClipboardFiles.Stamp, bool>? imagePublisher = null,
    Func<IReadOnlyList<string>, ClipboardFiles.Stamp, bool>? filesPublisher = null,
    Func<CancellationToken, Task<Stream>>? dataTransportConnector = null) : IAsyncDisposable
{
    private static readonly TimeSpan OfferTimeout = TimeSpan.FromSeconds(25);
    private static readonly UTF8Encoding ClipboardEncoding = new(false, true);
    private static readonly byte[] EmptySha256 = SHA256.HashData(Array.Empty<byte>());
    private const long TotalClipboardMemoryBudget = 128L * 1024 * 1024;

    private ClipboardFiles.Stamp CurrentStamp => stampProvider is not null ? stampProvider() : ClipboardFiles.Current;
    private bool PublishText(string text, ClipboardFiles.Stamp stamp) =>
        textPublisher is not null ? textPublisher(text, stamp) : ClipboardFiles.TryPublishText(text, stamp);
    private bool PublishImage(byte[] png, ClipboardFiles.Stamp stamp) =>
        imagePublisher is not null ? imagePublisher(png, stamp) : ClipboardFiles.TryPublishImage(png, stamp);
    private bool PublishFiles(IReadOnlyList<string> paths, ClipboardFiles.Stamp stamp) =>
        filesPublisher is not null ? filesPublisher(paths, stamp) : ClipboardFiles.TryPublish(paths, stamp);

    private readonly string peerHex = Convert.ToHexString(peer);
    private readonly CancellationTokenSource stop = new();
    private readonly ClipboardMemoryBudget clipboardBudget = new(TotalClipboardMemoryBudget);
    private readonly ClipboardPublishWorker publisher = new();

    private CancellationTokenSource? outgoingStop;
    private Task<ProtectedSource>? preparing;
    private Transfer? outgoing;
    private Transfer? incoming;
    private BlobTransferState? outgoingBlob;
    private BlobTransferState? incomingBlob;
    private (ClipboardBlobKind Kind, byte[] Payload, ulong Generation, long Reserved)? pendingOutgoingBlob;
    private ulong outgoingClipboardGen;
    private ulong highestRemoteClipboardGen;
    private long lastInput = -1;
    private readonly object paceGate = new();
    private long paceDue;
    private long lastRetry = -1;
    private int attempts;
    private int busyAttempts;
    private ClipboardChannels? advertisedClipboard;
    private ClipboardChannels remoteClipboard;
    private bool remoteNegotiated;
    internal bool BusyForMigration => Volatile.Read(ref preparing) is not null ||
        Volatile.Read(ref outgoing) is not null || Volatile.Read(ref incoming) is not null ||
        Volatile.Read(ref outgoingBlob) is not null || Volatile.Read(ref incomingBlob) is not null ||
        Volatile.Read(ref readingClipboard) is not null || Volatile.Read(ref stagedOnCross) is not null ||
        pendingOutgoingBlob.HasValue || pendingText.HasValue;
    internal bool Negotiated => remoteNegotiated && advertisedClipboard.HasValue;
    private ClipboardChannels watchingClipboard;
    private ClipboardFiles.Stamp observedClipboard;
    private Task<(ClipboardFiles.Snapshot? Snapshot, ClipboardFileCopy? Copy)>? readingClipboard;
    private long captureStarted;
    private long nextBusyReport;
    internal Action<string>? Measure { get; set; }
    private (string Text, ClipboardFiles.Stamp Stamp, ulong Generation)? pendingText;
    private Guid announcedBatch;
    private int paceLimit;

    // Deduplication & On-Cross Lazy Clipboard Sync
    private ClipboardFiles.Stamp stagedStamp;
    private readonly ClipboardFiles.Stamp initialStamp = stampProvider is null ? ClipboardFiles.Current : stampProvider();
    private PendingOnCrossItem? stagedOnCross;
    private long flushOnCrossUntil;

    private sealed record PendingOnCrossItem(
        string? Text = null,
        byte[]? ImagePng = null,
        ClipboardFileCopy? FileCopy = null,
        byte OverflowKind = 0,
        long OverflowActual = 0,
        long OverflowLimit = 0);

    private ClipboardChannels Allowed => options.Channels & remoteClipboard;
    private bool IsFlushOnCrossActive => Stopwatch.GetTimestamp() <= Volatile.Read(ref flushOnCrossUntil);

    internal void InputActivity() => Volatile.Write(ref lastInput, Stopwatch.GetTimestamp());
    internal void OnCursorEnteredPeer() =>
        Volatile.Write(ref flushOnCrossUntil, Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 1.5));

    internal void ReportDesktopSwitch() => options.PublishClipboardNotice(
        "对端暂时切换了桌面", "连接保持中。请在对端本机处理系统提示，再从屏幕边缘切入。", isWarning: true);

    internal void ReportInputFault(int code)
    {
        if (code == 10)
            options.Status = "目标可能为管理员窗口 · 本地控制已恢复";
    }

    internal void ConnectionChanged(bool connected)
    {
        if (connected)
        {
            options.Connected = true;
            options.ActivePeerPin ??= peerHex;
            options.Status = options.HasPeerMismatch
                ? "待发文件绑定其他设备，已暂停发送"
                : "键鼠与剪贴板已连接";
        }
        else
        {
            if (string.Equals(options.ActivePeerPin, peerHex, StringComparison.OrdinalIgnoreCase))
                options.ActivePeerPin = null;
            options.SetNegotiated(peerHex, null);
            if (options.Confirmation?.TargetPeerPin == peerHex) options.Confirmation = null;
            foreach (var item in new[] { outgoing?.Progress, incoming?.Progress })
                if (item is not null && item.Stage is not (TransferStage.Completed or TransferStage.Partial or TransferStage.Failed or TransferStage.Cancelled or TransferStage.Paused))
                    item.Stage = TransferStage.Reconnecting;
        }
    }

    internal async ValueTask PollAsync(ControlChannel control, CancellationToken token)
    {
        var cancelling = await TryCancelOutgoingAsync(control, token).ConfigureAwait(false);
        var pausing = !cancelling && await TryPauseOutgoingAsync(control, token).ConfigureAwait(false);
        await FinishCompletedAsync(cancelling || pausing).ConfigureAwait(false);
        await FinishBlobsAsync().ConfigureAwait(false);
        PublishCompletedBatch();

        while (options.TryPeekResult(peerHex, out var result))
        {
            var payload = new byte[20];
            result.Batch.TryWriteBytes(payload);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(16), result.Failed);
            await WriteAsync(control, ControlMessage.ClipboardBatchResult, payload, token).ConfigureAwait(false);
            options.RemoveResult(result);
        }

        await PollClipboardAsync(control, token).ConfigureAwait(false);
        await PollOutgoingBlobAsync(control, token).ConfigureAwait(false);
        if (cancelling || pausing) return;

        var nextBatch = options.NextBatch;
        if (nextBatch is not null && !string.Equals(nextBatch.TargetPeerPin, peerHex, StringComparison.OrdinalIgnoreCase))
        {
            if (preparing is not null)
            {
                if (outgoingStop is { IsCancellationRequested: false } cts) await cts.CancelAsync().ConfigureAwait(false);
                if (!preparing.IsCompleted) return;
                try { await using var unused = await preparing.ConfigureAwait(false); }
                catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or
                    ArgumentException or InvalidDataException) { }
                preparing = null;
                EndAttempt();
            }
            return;
        }

        var filesPermitted = (Allowed & ClipboardChannels.Files) != 0 || (nextBatch?.Manual == true);
        if (!filesPermitted && outgoing is null)
        {
            if (preparing is { IsCompleted: false }) return;
            if (preparing is not null)
            {
                try { await using var unused = await preparing.ConfigureAwait(false); }
                catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or
                    ArgumentException or InvalidDataException) { }
                preparing = null;
                EndAttempt();
            }
            if (nextBatch is not null && options.Sending is { } cancelled)
                cancelled.Stage = TransferStage.Partial;
            if (remoteNegotiated || (options.Channels & ClipboardChannels.Files) == 0)
                options.DiscardQueuedFiles(announcedBatch, peerHex);
            return;
        }
        if (options.SendPaused) return;
        var retryInterval = busyAttempts > 0 ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromMilliseconds(750);
        if (outgoing is not null || options.NextEntry is not { } entry ||
            (lastRetry >= 0 && Stopwatch.GetElapsedTime(lastRetry) < retryInterval)) return;

        var running = options.NextBatch!;
        if (!string.Equals(running.TargetPeerPin, peerHex, StringComparison.OrdinalIgnoreCase)) return;

        if (announcedBatch != running.Id)
        {
            var start = new byte[20];
            running.Id.TryWriteBytes(start);
            BinaryPrimitives.WriteUInt32BigEndian(start.AsSpan(16), (uint)running.Count);
            await WriteAsync(control, ControlMessage.ClipboardBatch, start, token).ConfigureAwait(false);
            announcedBatch = running.Id;
        }

        // Empty folder entry: no file handle or data stream needed — send IsDirectory offer and await instant FileAccepted!
        if (entry.IsDirectory)
        {
            var dirOffer = options.WithBatch(new FileOffer(Guid.NewGuid(), entry.RelativePath, 0, EmptySha256,
                Flags: FileOfferFlags.IsDirectory | (running.Manual ? FileOfferFlags.IsManual : FileOfferFlags.None)));
            var dirProg = new TransferProgress(running.Id, entry.RelativePath, running.Index + 1, running.Count, running.Manual)
                { Stage = TransferStage.Waiting };
            options.Sending = dirProg;
            outgoingStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            outgoing = new Transfer(dirOffer, null, dirProg, running.TargetPeerPin)
                { CancelSource = outgoingStop, IsDirectoryEntry = true };
            await WriteAsync(control, ControlMessage.FileOffer, dirOffer.Encode(), token).ConfigureAwait(false);
            return;
        }

        if (preparing is null)
        {
            options.Status = $"正在发送 {running.Index + 1}/{running.Count} · {entry.RelativePath}";
            var progress = new TransferProgress(running.Id, entry.RelativePath, running.Index + 1, running.Count, running.Manual)
                { Stage = TransferStage.Preparing };
            options.Sending = progress;
            options.Notify();
            attempts++;
            var expectedLen = entry.Length;
            var relName = entry.RelativePath;
            var flags = running.Manual ? FileOfferFlags.IsManual : FileOfferFlags.None;
            outgoingStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var attemptToken = outgoingStop.Token;
            preparing = Task.Run(() => ProtectedSource.OpenAsync(entry.SourcePath, attemptToken,
                (bytes, total) => progress.Report(TransferStage.Preparing, bytes, total), expectedLen, relName, flags));
        }
        if (!preparing.IsCompleted) return;
        try
        {
            var source = await preparing.ConfigureAwait(false);
            var currentBatch = options.NextBatch;
            if (currentBatch is null || !string.Equals(currentBatch.TargetPeerPin, peerHex, StringComparison.OrdinalIgnoreCase))
            {
                await source.DisposeAsync().ConfigureAwait(false);
                return;
            }
            var progress = options.Sending!;
            progress.Report(TransferStage.Waiting, 0, source.Offer.Length);
            outgoing = new Transfer(options.WithBatch(source.Offer), source, progress, currentBatch.TargetPeerPin)
                { CancelSource = outgoingStop! };
            await WriteAsync(control, ControlMessage.FileOffer, outgoing.Offer.Encode(), token).ConfigureAwait(false);
        }
        catch (Exception error) when (outgoing is null && error is (IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException))
        {
            var problem = FileProblem(error);
            options.Notice = $"{entry.RelativePath} · {problem}";
            if (error is IOException io && (io.HResult & 0xffff) is 32 or 33 && ScheduleRetry(busy: false))
            {
                if (options.Sending is { } retry) retry.Stage = TransferStage.Retrying;
                return;
            }
            if (options.Sending is { } failed) failed.Stage = TransferStage.Failed;
            Advance(false, 0, problem);
        }
        finally
        {
            preparing = null;
            if (outgoing is null) EndAttempt();
        }
    }

    private async ValueTask<bool> TryPauseOutgoingAsync(ControlChannel control, CancellationToken token)
    {
        if (!options.SendPaused || options.NextBatch?.TargetPeerPin != peerHex) return false;
        if (preparing is null && outgoing is null)
        {
            if (options.Sending is { } current && options.NextBatch?.Id == current.Batch &&
                current.Stage != TransferStage.Paused && TransferPresentation.Active(current))
                current.Stage = TransferStage.Paused;
            return true;
        }
        if (outgoing is { CancelNotified: false } active)
        {
            active.CancelNotified = true;
            await TryNotifyCancelAsync(control, active.Offer.Id, token).ConfigureAwait(false);
        }
        if (outgoingStop is { IsCancellationRequested: false } cts) await cts.CancelAsync().ConfigureAwait(false);
        if (outgoing?.Ticket is { } ticket)
        {
            authorizations!.Revoke(ticket);
            ticket.CancelBeforeStart();
        }
        if (preparing is { IsCompleted: false } || outgoing?.Work is { IsCompleted: false }) return true;
        if (preparing is { } hashing)
        {
            try { await using var source = await hashing.ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or
                ArgumentException or InvalidDataException) { }
            preparing = null;
        }
        if (outgoing is { } sending)
        {
            if (await ReleaseAsync(sending, cancelled: true).ConfigureAwait(false) == Outcome.Success)
                options.FinishEntry(true, sending.Offer.Length);
            outgoing = null;
        }
        EndAttempt();
        attempts = 0;
        busyAttempts = 0;
        lastRetry = -1;
        if (options.Sending is { } progress && options.NextBatch?.Id == progress.Batch)
        {
            progress.Stage = TransferStage.Paused;
            options.Status = "发送已暂停，源文件已解锁。点击继续后将从已校验位置续传。";
        }
        return true;
    }

    private async ValueTask<bool> TryCancelOutgoingAsync(ControlChannel control, CancellationToken token)
    {
        if (options.CancelSending is not { } requested || options.NextBatch?.TargetPeerPin != peerHex) return false;
        if (options.NextBatch?.Id != requested.Batch)
        {
            options.CancelSending = null;
            return false;
        }
        if (outgoing is { CancelNotified: false } active)
        {
            active.CancelNotified = true;
            await TryNotifyCancelAsync(control, active.Offer.Id, token).ConfigureAwait(false);
        }
        if (outgoingStop is { IsCancellationRequested: false } current) await current.CancelAsync().ConfigureAwait(false);
        if (outgoing?.Ticket is { } ticket)
        {
            authorizations!.Revoke(ticket);
            ticket.CancelBeforeStart();
        }
        if (preparing is { IsCompleted: false } || outgoing?.Work is { IsCompleted: false }) return true;
        if (preparing is { } hashing)
        {
            try { await using var source = await hashing.ConfigureAwait(false); }
            catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or
                ArgumentException or InvalidDataException) { }
            preparing = null;
        }
        if (outgoing is { } sending)
        {
            if (await ReleaseAsync(sending, cancelled: true).ConfigureAwait(false) == Outcome.Success)
                options.FinishEntry(true, sending.Offer.Length);
            outgoing = null;
        }
        EndAttempt();
        options.CancelSending = null;
        if (options.NextBatch?.Id == requested.Batch)
        {
            options.CancelBatch();
            requested.Stage = TransferStage.Cancelled;
            attempts = 0;
            busyAttempts = 0;
            lastRetry = -1;
        }
        else requested.Stage = TransferStage.Completed;
        return false;
    }

    private static async ValueTask TryNotifyCancelAsync(ControlChannel control, Guid offerId, CancellationToken token)
    {
        try { await WriteAsync(control, ControlMessage.FileCancel, offerId.ToByteArray(), token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or InvalidOperationException) { }
    }

    internal async ValueTask<bool> HandleAsync(ControlChannel control, ControlFrame frame, CancellationToken token)
    {
        if (frame.Message is ControlMessage.ClipboardBatch or ControlMessage.ClipboardBatchResult)
        {
            await FinishCompletedAsync().ConfigureAwait(false);
            PublishCompletedBatch();
        }
        if (HandleClipboard(frame)) return true;
        if (frame.Message is ControlMessage.ClipboardBlobOffer or ControlMessage.ClipboardBlobAccepted or
            ControlMessage.ClipboardBlobRejected or ControlMessage.ClipboardBlobBusy)
        {
            await HandleBlobControlAsync(control, frame, token).ConfigureAwait(false);
            return true;
        }
        if (frame.Message is not (ControlMessage.FileOffer or ControlMessage.FileAccepted or ControlMessage.FileChannel or
            ControlMessage.FileRejected or ControlMessage.FileBusy or ControlMessage.FileCancel))
            return false;

        await FinishCompletedAsync().ConfigureAwait(false);
        await FinishBlobsAsync().ConfigureAwait(false);
        switch (frame.Message)
        {
            case ControlMessage.FileCancel:
                if (frame.Payload.Length != 16) throw new InvalidDataException("Invalid file cancel.");
                var cancelId = new Guid(frame.Payload.Span);
                if (incoming is { } active && active.Offer.Id == cancelId)
                {
                    active.Progress.Stage = TransferStage.Paused;
                    if (active.CancelSource is { IsCancellationRequested: false } incCancel)
                        await incCancel.CancelAsync().ConfigureAwait(false);
                    if (active.Ticket is { } incTicket)
                    {
                        authorizations!.Revoke(incTicket);
                        incTicket.CancelBeforeStart();
                    }
                    if (active.Work is null || active.Work.IsCompleted)
                    {
                        await ReleaseAsync(active, cancelled: true).ConfigureAwait(false);
                        active.DisposeCancelSource();
                        incoming = null;
                    }
                }
                break;
            case ControlMessage.FileOffer:
                var offer = FileOffer.Decode(frame.Payload.Span);
                if (incoming is { Work: null } stale &&
                    stale.Offer.BatchId != Guid.Empty &&
                    stale.Offer.BatchId == offer.BatchId &&
                    stale.Offer.BatchIndex == offer.BatchIndex)
                {
                    if (stale.CancelSource is { IsCancellationRequested: false } staleCts)
                        await staleCts.CancelAsync().ConfigureAwait(false);
                    await ReleaseAsync(stale, cancelled: true).ConfigureAwait(false);
                    incoming = null;
                }
                var allowReceive = offer.IsManual || (Allowed & ClipboardChannels.Files) != 0;
                if (!allowReceive)
                {
                    await WriteAsync(control, ControlMessage.FileRejected, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    break;
                }

                // Empty folder entry: create directory immediately inside Inbox and acknowledge!
                if (offer.IsDirectory)
                {
                    var dirBatch = options.ObserveBatch(peerHex, offer, CurrentStamp);
                    try
                    {
                        using var inbox = new WindowsInbox(dirBatch.Inbox!);
                        inbox.EnsureDirectory(offer.Name, dirBatch.RootFolderMap);
                        var topSeg = offer.Name.Split('/')[0];
                        var mappedRoot = dirBatch.RootFolderMap.TryGetValue(topSeg, out var mapped) ? mapped : topSeg;
                        dirBatch.RecordEmptyDirectory(offer.BatchIndex, Path.Combine(inbox.Path, mappedRoot));
                        await WriteAsync(control, ControlMessage.FileAccepted, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        options.Notice = $"{offer.Name} · {FileProblem(error)}";
                        await WriteAsync(control, ControlMessage.FileRejected, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    }
                    break;
                }

                if (incoming is not null)
                {
                    await WriteAsync(control, ControlMessage.FileBusy, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    break;
                }
                var progress = new TransferProgress(offer.BatchId == Guid.Empty ? offer.Id : offer.BatchId, offer.Name,
                    (int)offer.BatchIndex + 1, (int)offer.BatchCount, offer.IsManual);
                progress.Report(TransferStage.Waiting, 0, offer.Length);
                var clipboard = options.ObserveBatch(peerHex, offer, CurrentStamp);
                var incCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                incoming = new Transfer(offer, null, progress, peerHex)
                    { Clipboard = clipboard, Inbox = clipboard.Inbox, CancelSource = incCts, OwnsCancelSource = true };
                options.Receiving = progress;
                options.Status = $"正在接收 {offer.BatchIndex + 1}/{offer.BatchCount} · {offer.Name}";
                if (authorizations is not null)
                {
                    if (!await TryIssueAsync(control, incoming, token).ConfigureAwait(false))
                    {
                        progress.Stage = TransferStage.Retrying;
                        incoming.DisposeCancelSource();
                        incoming = null;
                    }
                }
                else await WriteAsync(control, ControlMessage.FileAccepted, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                break;
            case ControlMessage.FileAccepted:
                if (frame.Payload.Length != 16) throw new InvalidDataException("Invalid file acceptance.");
                var accId = new Guid(frame.Payload.Span);
                if (outgoing is { IsDirectoryEntry: true } dirSending && accId == dirSending.Offer.Id)
                {
                    FinishOutgoing(dirSending, Outcome.Success);
                    break;
                }
                if (authorizations is null) throw new InvalidDataException("Unexpected file acceptance on client.");
                if (outgoing is { Work: null } sending && accId == sending.Offer.Id)
                {
                    if (!await TryIssueAsync(control, sending, token).ConfigureAwait(false))
                        await FinishOutgoingAsync(Outcome.Busy).ConfigureAwait(false);
                }
                break;
            case ControlMessage.FileRejected:
            case ControlMessage.FileBusy:
                if (frame.Payload.Length != 16) throw new InvalidDataException("Invalid file response.");
                var responseId = new Guid(frame.Payload.Span);
                if (outgoing is { Work: null } refused && responseId == refused.Offer.Id)
                {
                    await FinishOutgoingAsync(frame.Message == ControlMessage.FileBusy ? Outcome.Busy : Outcome.Rejected)
                        .ConfigureAwait(false);
                }
                else if (incoming is { Work: null } waiting && responseId == waiting.Offer.Id)
                {
                    waiting.Progress.Stage = TransferStage.Retrying;
                    waiting.DisposeCancelSource();
                    incoming = null;
                }
                break;
            case ControlMessage.FileChannel:
                if (authorizations is not null || frame.Payload.Length != DataAuthorizations.ProofSize)
                    throw new InvalidDataException("Invalid data channel announcement.");
                var id = new Guid(frame.Payload.Span[..16]);
                var transfer = outgoing?.Offer.Id == id ? outgoing : incoming?.Offer.Id == id ? incoming : null;
                if (transfer is { Work: null })
                {
                    transfer.Work = Task.Run(() => ConnectAsync(transfer, frame.Payload));
                    break;
                }
                var blob = outgoingBlob?.Offer.Id == id ? outgoingBlob : incomingBlob?.Offer.Id == id ? incomingBlob : null;
                if (blob is { Work: null })
                    blob.Work = Task.Run(() => ConnectBlobAsync(blob, frame.Payload));
                break;
        }
        return true;
    }

    private async Task HandleBlobControlAsync(ControlChannel control, ControlFrame frame, CancellationToken token)
    {
        await FinishBlobsAsync().ConfigureAwait(false);
        switch (frame.Message)
        {
            case ControlMessage.ClipboardBlobOffer:
                var offer = ClipboardBlobOffer.Decode(frame.Payload.Span);
                var kindAllowed = offer.Kind == ClipboardBlobKind.Utf8Text
                    ? (Allowed & ClipboardChannels.Text) != 0
                    : (Allowed & ClipboardChannels.Images) != 0 &&
                      offer.Length <= Math.Clamp(options.Desktop.MaxImageMiB, 1, 24) * 1024L * 1024;
                if (!kindAllowed || offer.Generation < highestRemoteClipboardGen)
                {
                    await WriteAsync(control, ControlMessage.ClipboardBlobRejected, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    break;
                }
                if (incomingBlob is not null)
                {
                    await WriteAsync(control, ControlMessage.ClipboardBlobBusy, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    break;
                }
                var budgetNeed = EstimateIncomingBlobMemory(offer);
                if (!clipboardBudget.TryReserve(budgetNeed))
                {
                    await WriteAsync(control, ControlMessage.ClipboardBlobBusy, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                    break;
                }
                highestRemoteClipboardGen = offer.Generation;
                incomingBlob = new BlobTransferState(offer, null, CurrentStamp, budgetNeed,
                    CancellationTokenSource.CreateLinkedTokenSource(stop.Token));
                if (authorizations is not null)
                {
                    if (!await TryIssueBlobAsync(control, incomingBlob, token).ConfigureAwait(false))
                    {
                        ReleaseBlobBudget(incomingBlob);
                        incomingBlob.DisposeCancel();
                        incomingBlob = null;
                    }
                }
                else
                {
                    await WriteAsync(control, ControlMessage.ClipboardBlobAccepted, offer.Id.ToByteArray(), token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.ClipboardBlobAccepted:
                if (authorizations is null || frame.Payload.Length != 16) throw new InvalidDataException("Invalid blob acceptance.");
                if (outgoingBlob is { Work: null } sending && new Guid(frame.Payload.Span) == sending.Offer.Id)
                {
                    if (!await TryIssueBlobAsync(control, sending, token).ConfigureAwait(false))
                    {
                        ReleaseBlobBudget(sending);
                        sending.DisposeCancel();
                        outgoingBlob = null;
                    }
                }
                break;
            case ControlMessage.ClipboardBlobRejected:
            case ControlMessage.ClipboardBlobBusy:
                if (frame.Payload.Length != 16) throw new InvalidDataException("Invalid blob response.");
                var id = new Guid(frame.Payload.Span);
                if (outgoingBlob is { Work: null } refused && id == refused.Offer.Id)
                {
                    ReleaseBlobBudget(refused);
                    refused.DisposeCancel();
                    outgoingBlob = null;
                }
                else if (incomingBlob is { Work: null } waiting && id == waiting.Offer.Id)
                {
                    ReleaseBlobBudget(waiting);
                    waiting.DisposeCancel();
                    incomingBlob = null;
                }
                break;
        }
    }

    private static long EstimateIncomingBlobMemory(ClipboardBlobOffer offer) => offer.Kind == ClipboardBlobKind.Utf8Text
        ? Math.Min(TotalClipboardMemoryBudget, offer.Length * 2)
        : Math.Min(TotalClipboardMemoryBudget, offer.Length + 32L * 1024 * 1024);

    private void ReleaseBlobBudget(BlobTransferState blob)
    {
        var amount = Interlocked.Exchange(ref blob.ReservedBytes, 0);
        if (amount > 0) clipboardBudget.Release(amount);
    }

    private void ClearPendingOutgoingBlob()
    {
        if (pendingOutgoingBlob is { } prev)
        {
            pendingOutgoingBlob = null;
            clipboardBudget.Release(prev.Reserved);
        }
    }

    private async ValueTask PollOutgoingBlobAsync(ControlChannel control, CancellationToken token)
    {
        if (outgoingBlob is not null || pendingOutgoingBlob is not { } next) return;
        pendingOutgoingBlob = null;
        var allowed = next.Kind == ClipboardBlobKind.Utf8Text
            ? (Allowed & ClipboardChannels.Text) != 0
            : (Allowed & ClipboardChannels.Images) != 0;
        if (!allowed)
        {
            clipboardBudget.Release(next.Reserved);
            return;
        }
        var offer = new ClipboardBlobOffer(Guid.NewGuid(), next.Kind, next.Payload.Length,
            SHA256.HashData(next.Payload), next.Generation);
        outgoingBlob = new BlobTransferState(offer, next.Payload, CurrentStamp, next.Reserved,
            CancellationTokenSource.CreateLinkedTokenSource(stop.Token));
        await WriteAsync(control, ControlMessage.ClipboardBlobOffer, offer.Encode(), token).ConfigureAwait(false);
    }

    private async Task<bool> TryIssueBlobAsync(ControlChannel control, BlobTransferState blob, CancellationToken token)
    {
        DataAuthorizations.Ticket ticket;
        try
        {
            ticket = authorizations!.Issue(blob.Offer.Id, peer, (stream, transportToken) =>
                RunBlobAsync(blob, stream, transportToken));
        }
        catch (IOException)
        {
            await WriteAsync(control, ControlMessage.ClipboardBlobBusy, blob.Offer.Id.ToByteArray(), token).ConfigureAwait(false);
            return false;
        }
        blob.Ticket = ticket;
        blob.Work = ticket.Completion;
        await WriteAsync(control, ControlMessage.FileChannel, ticket.Proof, token).ConfigureAwait(false);
        return true;
    }

    private async Task ConnectBlobAsync(BlobTransferState blob, ReadOnlyMemory<byte> proof)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, blob.CancelToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        if (dataTransportConnector is not null)
        {
            await using var raw = await dataTransportConnector(deadline.Token).ConfigureAwait(false);
            using var tls = await PinnedTls.ConnectAsync(raw, identity.Certificate, [peer],
                PinnedTls.DataProtocol, deadline.Token).ConfigureAwait(false);
            await tls.WriteAsync(proof, deadline.Token).ConfigureAwait(false);
            await RunBlobAsync(blob, tls, blob.CancelToken).ConfigureAwait(false);
            return;
        }
        using var tcp = ConnectionRuntime.CreateTcpClientForTarget(remote.Address);
        tcp.SendBufferSize = 256 * 1024;
        tcp.ReceiveBufferSize = 256 * 1024;
        await tcp.ConnectAsync(remote, deadline.Token).ConfigureAwait(false);
        using var secured = await PinnedTls.ConnectAsync(tcp.GetStream(), identity.Certificate, [peer],
            PinnedTls.DataProtocol, deadline.Token).ConfigureAwait(false);
        await secured.WriteAsync(proof, deadline.Token).ConfigureAwait(false);
        await RunBlobAsync(blob, secured, blob.CancelToken).ConfigureAwait(false);
    }

    private async Task RunBlobAsync(BlobTransferState blob, Stream stream, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token, blob.CancelToken);
        if (blob.OutgoingPayload is { } data)
        {
            await BlobTransfer.SendAsync(stream, data, PaceAsync, lifetime.Token).ConfigureAwait(false);
            return;
        }
        blob.ReceivedPayload = await BlobTransfer.ReceiveAsync(stream, blob.Offer, lifetime.Token).ConfigureAwait(false);
    }

    private async Task FinishBlobsAsync()
    {
        if (outgoingBlob is { } sent && IsBlobFinished(sent))
        {
            await ReleaseBlobAsync(sent).ConfigureAwait(false);
            ReleaseBlobBudget(sent);
            sent.DisposeCancel();
            outgoingBlob = null;
        }
        if (incomingBlob is { } received && IsBlobFinished(received))
        {
            var ok = await ReleaseBlobAsync(received).ConfigureAwait(false);
            received.DisposeCancel();
            incomingBlob = null;
            if (ok && received.ReceivedPayload is { } bytes &&
                received.Offer.Generation >= Volatile.Read(ref highestRemoteClipboardGen))
            {
                var stamp = received.Stamp;
                var kind = received.Offer.Kind;
                var generation = received.Offer.Generation;
                var reserved = Interlocked.Exchange(ref received.ReservedBytes, 0);
                publisher.EnqueueLatestClipboard(
                    () =>
                    {
                        try
                        {
                            if (stop.IsCancellationRequested || generation < Volatile.Read(ref highestRemoteClipboardGen))
                                return;
                            if (kind == ClipboardBlobKind.Utf8Text && (options.Channels & ClipboardChannels.Text) != 0)
                            {
                                var text = ClipboardEncoding.GetString(bytes);
                                if (text.Length > 0 && !text.Contains('\0'))
                                {
                                    Interlocked.Exchange(ref stagedOnCross, null);
                                    if (PublishText(text, stamp))
                                        options.PublishClipboardNotice("剪贴板文本已同步", $"共 {text.Length:N0} 字符（{FileReceipt.FormatSize(bytes.Length)}），可直接 Ctrl+V 粘贴");
                                    options.ClipboardHistory.RecordText(text, outgoing: false, bytes.Length);
                                }
                            }
                            else if (kind == ClipboardBlobKind.PngImage && (options.Channels & ClipboardChannels.Images) != 0)
                            {
                                Interlocked.Exchange(ref stagedOnCross, null);
                                if (PublishImage(bytes, stamp))
                                    options.PublishClipboardNotice("截图已同步", $"PNG  ·  剪贴板截图\n{FileReceipt.FormatSize(bytes.Length)}  ·  可直接 Ctrl+V 粘贴", kind: NoticeKind.Image);
                                options.ClipboardHistory.RecordImage(bytes, outgoing: false);
                            }
                        }
                        catch (Exception error) when (error is IOException or DecoderFallbackException or ArgumentException)
                        {
                            options.Notice = $"未能将收到的剪贴板内容写入本机：{error.Message}";
                        }
                    },
                    () => { if (reserved > 0) clipboardBudget.Release(reserved); });
            }
            else
            {
                ReleaseBlobBudget(received);
            }
        }
    }

    private bool IsBlobFinished(BlobTransferState blob)
    {
        if (blob.Work?.IsCompleted == true) return true;
        if (blob.Work is null) return Stopwatch.GetElapsedTime(blob.Created) >= OfferTimeout || blob.CancelToken.IsCancellationRequested;
        if (blob.Ticket is { Expired: true } ticket)
        {
            authorizations!.Revoke(ticket);
            ticket.CancelBeforeStart();
        }
        return blob.Work.IsCompleted;
    }

    private async Task<bool> ReleaseBlobAsync(BlobTransferState blob)
    {
        if (blob.Ticket is { } ticket)
        {
            authorizations!.Revoke(ticket);
            ticket.CancelBeforeStart();
        }
        try
        {
            if (blob.Work is not { } task) return false;
            await task.ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or
            System.Security.Authentication.AuthenticationException or InvalidDataException)
        {
            return false;
        }
    }

    private bool HandleClipboard(ControlFrame frame)
    {
        switch (frame.Message)
        {
            case ControlMessage.ClipboardShare:
                if (frame.Payload.Length != 1 || frame.Payload.Span[0] > (byte)ClipboardChannels.All)
                    throw new InvalidDataException("剪贴板授权消息无效。");
                remoteClipboard = (ClipboardChannels)frame.Payload.Span[0];
                remoteNegotiated = true;
                options.SetNegotiated(peerHex, remoteClipboard);
                return true;
            case ControlMessage.ClipboardBatch:
                if (frame.Payload.Length != 20)
                    throw new InvalidDataException("剪贴板批次消息无效。");
                var batchCount = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload.Span[16..]);
                if (batchCount == 0) throw new InvalidDataException("批次数量无效。");
                var id = new Guid(frame.Payload.Span[..16]);
                options.ObserveBatch(peerHex, id, batchCount, CurrentStamp, incoming?.Clipboard?.Id);
                if (options.Receiving?.Batch != id)
                {
                    options.Receiving = new TransferProgress(id, "等待对端准备文件", 0, (int)Math.Min(batchCount, int.MaxValue));
                    options.Notify();
                }
                return true;
            case ControlMessage.ClipboardBatchResult:
                if (frame.Payload.Length != 20) throw new InvalidDataException("剪贴板批次结果无效。");
                var endedBatch = new Guid(frame.Payload.Span[..16]);
                var failedCount = BinaryPrimitives.ReadUInt32BigEndian(frame.Payload.Span[16..]);
                options.FinishIncoming(peerHex, endedBatch, failedCount);
                if (incoming is { } receiving && receiving.Clipboard?.Id == endedBatch)
                {
                    if (receiving.Ticket is { } ticket) ticket.CancelBeforeStart();
                    if (receiving.Work is null)
                    {
                        receiving.DisposeCancelSource();
                        incoming = null;
                    }
                }
                return true;
            case ControlMessage.ClipboardText:
                if ((Allowed & ClipboardChannels.Text) != 0)
                {
                    if (frame.Payload.Length <= 8) throw new InvalidDataException("剪贴板文本格式无效。");
                    var gen = BinaryPrimitives.ReadUInt64BigEndian(frame.Payload.Span);
                    if (gen == 0) throw new InvalidDataException("剪贴板代次无效。");
                    if (gen < Volatile.Read(ref highestRemoteClipboardGen)) return true;
                    Volatile.Write(ref highestRemoteClipboardGen, gen);
                    if (incomingBlob is { } older && older.Offer.Generation < gen)
                        older.RequestCancel();
                    try
                    {
                        var text = ClipboardEncoding.GetString(frame.Payload.Span[8..]);
                        if (text.Length > 0 && !text.Contains('\0'))
                            pendingText = (text, CurrentStamp, gen);
                    }
                    catch (DecoderFallbackException) { }
                }
                return true;
            default:
                return false;
        }
    }

    private async ValueTask PollClipboardAsync(ControlChannel control, CancellationToken token)
    {
        var enabled = options.Channels;
        if (enabled != advertisedClipboard)
        {
            await WriteAsync(control, ControlMessage.ClipboardShare, new byte[] { (byte)enabled }, token)
                .ConfigureAwait(false);
            advertisedClipboard = enabled;
        }
        var allowed = Allowed;
        if (options.Confirmation is { } pending && pending.TargetPeerPin == peerHex)
        {
            var decision = pending.Decision;
            if ((allowed & ClipboardChannels.Files) == 0 ||
                !string.Equals(pending.TargetPeerPin, peerHex, StringComparison.OrdinalIgnoreCase) ||
                pending.Stamp.Sequence != CurrentStamp.Sequence ||
                (decision == 0 && pending.Expired))
            {
                options.Confirmation = null;
                options.Notify();
            }
            else if (decision != 0)
            {
                options.Confirmation = null;
                if (decision > 0) QueueProposal(pending);
                options.Notify();
            }
        }
        if ((allowed & ClipboardChannels.Text) == 0) pendingText = null;
        if (allowed == ClipboardChannels.None)
        {
            if (watchingClipboard != ClipboardChannels.None) Interlocked.Exchange(ref stagedOnCross, null);
            watchingClipboard = ClipboardChannels.None;
            if (remoteNegotiated) observedClipboard = CurrentStamp;
            return;
        }
        if (pendingText is { } remoteText)
        {
            pendingText = null;
            publisher.EnqueueLatestClipboard(() =>
            {
                if (stop.IsCancellationRequested || (options.Channels & ClipboardChannels.Text) == 0 ||
                    remoteText.Generation < Volatile.Read(ref highestRemoteClipboardGen))
                    return;
                try
                {
                    var utf8 = Encoding.UTF8.GetBytes(remoteText.Text);
                    Interlocked.Exchange(ref stagedOnCross, null);
                    if (PublishText(remoteText.Text, remoteText.Stamp))
                    {
                        options.PublishClipboardNotice("文本已同步", $"{remoteText.Text.Length:N0} 字符  ·  可直接 Ctrl+V 粘贴");
                    }
                    options.ClipboardHistory.RecordText(remoteText.Text, outgoing: false, utf8.Length);
                }
                catch (IOException) { }
            });
        }

        // Flush staged on-cross clipboard item immediately when cursor crosses/returns to peer!
        if ((!options.Desktop.ClipboardSyncOnCross || IsFlushOnCrossActive) && Interlocked.Exchange(ref stagedOnCross, null) is { } staged)
        {
            if (stagedStamp.Sequence == CurrentStamp.Sequence)
                await DispatchOutgoingClipboardAsync(control, staged, token).ConfigureAwait(false);
        }

        if (watchingClipboard != allowed)
        {
            if (readingClipboard is not null)
            {
                if (!readingClipboard.IsCompleted) return;
                await readingClipboard.ConfigureAwait(false);
                readingClipboard = null;
            }
            if (observedClipboard == default) observedClipboard = initialStamp;
            else if (watchingClipboard != ClipboardChannels.None) observedClipboard = CurrentStamp;
            watchingClipboard = allowed;
        }
        if (readingClipboard is null && CurrentStamp.Sequence != observedClipboard.Sequence)
        {
            var maxImg = Math.Clamp(options.Desktop.MaxImageMiB, 1, 24);
            var maxClipFiles = Math.Clamp(options.Desktop.ClipboardMaxFiles, 1, 100);
            var targetPin = peerHex;
            captureStarted = Stopwatch.GetTimestamp();
            readingClipboard = Task.Run(() =>
            {
                var value = snapshotReader is not null
                    ? snapshotReader(allowed)
                    : ClipboardFiles.ReadForSync(allowed, maxImg);
                var proposal = value?.Files is { } files
                    ? ClipboardFileCopy.Inspect(files, value.Stamp, targetPin, maxFiles: maxClipFiles)
                    : null;
                return (value, proposal);
            });
        }
        if (readingClipboard?.IsCompleted != true) return;
        var (snapshot, copy) = await readingClipboard.ConfigureAwait(false);
        readingClipboard = null;
        var elapsed = Stopwatch.GetElapsedTime(captureStarted);
        if (elapsed.TotalMilliseconds >= 200 || snapshot is null)
        {
            var now = Stopwatch.GetTimestamp();
            if (now >= nextBusyReport)
            {
                Measure?.Invoke($"剪贴板采集 {elapsed.TotalMilliseconds:F0} ms · {(snapshot is null ? "占用，稍后重试" : "完成")}");
                nextBusyReport = now + Stopwatch.Frequency * 2;
            }
        }
        if (snapshot is null) return;
        if (snapshot.Stamp.Sequence != CurrentStamp.Sequence) return;
        observedClipboard = snapshot.Stamp;
        Interlocked.Exchange(ref stagedOnCross, null);
        if (snapshot.Message is { } message)
            options.Notice = message;

        // The sequence identifies a copy action. A deliberate second Ctrl+C must repair a missed
        // paste even for identical bytes. Only history deduplicates content. The marker prevents echo.
        PendingOnCrossItem? candidate = null;
        if (snapshot.TextOverflowBytes > 0)
        {
            candidate = new PendingOnCrossItem(
                OverflowKind: 1, OverflowActual: snapshot.TextOverflowBytes, OverflowLimit: ClipboardBlobOffer.MaxTextBytes);
        }
        else if ((Allowed & ClipboardChannels.Files) != 0 && copy is not null && copy.Stamp.Sequence == CurrentStamp.Sequence)
        {
            if (copy.ExceedsFileLimit)
            {
                var cap = Math.Clamp(options.Desktop.ClipboardMaxFiles, 1, 100);
                options.Notice = $"复制的文件超过 {cap} 个剪贴板上限，请通过「传输中心」拖放发送。";
                candidate = new PendingOnCrossItem(
                    OverflowKind: 2, OverflowActual: copy.FileCount, OverflowLimit: cap);
            }
            else if (copy.Entries.Length > 0)
            {
                candidate = new PendingOnCrossItem(FileCopy: copy);
            }
        }
        else if ((Allowed & ClipboardChannels.Text) != 0 && snapshot.Text is { Length: > 0 } text)
        {
            options.ClipboardHistory.RecordText(text, outgoing: true, Encoding.UTF8.GetByteCount(text));
            candidate = new PendingOnCrossItem(Text: text);
        }
        else if ((Allowed & ClipboardChannels.Images) != 0 && snapshot.ImagePng is { Length: > 0 } png &&
                 png.Length <= ClipboardBlobOffer.MaxImageBytes)
        {
            options.ClipboardHistory.RecordImage(png, outgoing: true);
            candidate = new PendingOnCrossItem(ImagePng: png);
        }

        if (candidate is null) return;

        if (options.Desktop.ClipboardSyncOnCross && !IsFlushOnCrossActive)
        {
            // Default mode: stage locally and sync immediately when mouse crosses/returns onto peer!
            stagedStamp = snapshot.Stamp;
            Volatile.Write(ref stagedOnCross, candidate);
            return;
        }
        await DispatchOutgoingClipboardAsync(control, candidate, token).ConfigureAwait(false);
    }

    private async ValueTask DispatchOutgoingClipboardAsync(ControlChannel control, PendingOnCrossItem item, CancellationToken token)
    {

        if (item.OverflowKind != 0)
        {
            var payload = new byte[17];
            payload[0] = item.OverflowKind;
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(1), item.OverflowActual);
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(9), item.OverflowLimit);
            await WriteAsync(control, ControlMessage.ClipboardLimitNotice, payload, token).ConfigureAwait(false);
            return;
        }
        if (item.FileCopy is { } copy && (Allowed & ClipboardChannels.Files) != 0)
        {
            if (copy.NeedsConfirmation(options.Desktop.AutomaticFileMiB))
            {
                copy.MarkShown();
                options.Confirmation = copy;
                options.Notify();
            }
            else QueueProposal(copy);
            return;
        }
        if (item.Text is { Length: > 0 } text && (Allowed & ClipboardChannels.Text) != 0)
        {
            var utf8 = Encoding.UTF8.GetBytes(text);
            var gen = ++outgoingClipboardGen;
            if (utf8.Length <= ControlChannel.MaximumPayload - 8)
            {
                ClearPendingOutgoingBlob();
                outgoingBlob?.RequestCancel();
                var payload = new byte[8 + utf8.Length];
                BinaryPrimitives.WriteUInt64BigEndian(payload, gen);
                utf8.CopyTo(payload, 8);
                await WriteAsync(control, ControlMessage.ClipboardText, payload, token).ConfigureAwait(false);
            }
            else if (utf8.Length <= ClipboardBlobOffer.MaxTextBytes)
            {
                EnqueueBlob(ClipboardBlobKind.Utf8Text, utf8, gen);
            }
            return;
        }
        if (item.ImagePng is { Length: > 0 } png && (Allowed & ClipboardChannels.Images) != 0)
        {
            EnqueueBlob(ClipboardBlobKind.PngImage, png, ++outgoingClipboardGen);
        }
    }

    private void QueueProposal(ClipboardFileCopy proposal)
    {
        if (!options.QueueEntries(proposal.Entries, manual: false, targetPeerPin: proposal.TargetPeerPin))
            options.Notice = "发送队列已满，请稍后重新复制。";
    }

    private void EnqueueBlob(ClipboardBlobKind kind, byte[] data, ulong generation)
    {
        ClearPendingOutgoingBlob();
        outgoingBlob?.RequestCancel();
        if (!clipboardBudget.TryReserve(data.Length))
        {
            options.Notice = "剪贴板缓存忙碌，请稍后再试。";
            return;
        }
        pendingOutgoingBlob = (kind, data, generation, data.Length);
    }

    private async Task<bool> TryIssueAsync(ControlChannel control, Transfer transfer, CancellationToken token)
    {
        if (transfer.Source is not null && !string.Equals(transfer.TargetPeerPin, peerHex, StringComparison.OrdinalIgnoreCase))
            return false;
        DataAuthorizations.Ticket ticket;
        try
        {
            ticket = authorizations!.Issue(transfer.Offer.Id, peer, (stream, transportToken) =>
                RunTransferAsync(transfer, stream, transportToken));
        }
        catch (IOException)
        {
            await WriteAsync(control, ControlMessage.FileBusy, transfer.Offer.Id.ToByteArray(), token).ConfigureAwait(false);
            return false;
        }
        transfer.Ticket = ticket;
        transfer.Work = ticket.Completion;
        await WriteAsync(control, ControlMessage.FileChannel, ticket.Proof, token).ConfigureAwait(false);
        return true;
    }

    private async Task ConnectAsync(Transfer transfer, ReadOnlyMemory<byte> proof)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, transfer.Cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        if (dataTransportConnector is not null)
        {
            await using var raw = await dataTransportConnector(deadline.Token).ConfigureAwait(false);
            using var tls = await PinnedTls.ConnectAsync(raw, identity.Certificate, [peer],
                PinnedTls.DataProtocol, deadline.Token).ConfigureAwait(false);
            await tls.WriteAsync(proof, deadline.Token).ConfigureAwait(false);
            await RunTransferAsync(transfer, tls, stop.Token).ConfigureAwait(false);
            return;
        }
        using var tcp = ConnectionRuntime.CreateTcpClientForTarget(remote.Address);
        tcp.SendBufferSize = 256 * 1024;
        tcp.ReceiveBufferSize = 256 * 1024;
        await tcp.ConnectAsync(remote, deadline.Token).ConfigureAwait(false);
        using var secured = await PinnedTls.ConnectAsync(tcp.GetStream(), identity.Certificate, [peer],
            PinnedTls.DataProtocol, deadline.Token).ConfigureAwait(false);
        await secured.WriteAsync(proof, deadline.Token).ConfigureAwait(false);
        await RunTransferAsync(transfer, secured, stop.Token).ConfigureAwait(false);
    }

    private async Task RunTransferAsync(Transfer transfer, Stream stream, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, token, transfer.Cancel);
        if (transfer.Source is { } source)
        {
            await BlockTransfer.SendAsync(stream, source, PaceAsync, lifetime.Token, UpdateProgress).ConfigureAwait(false);
            return;
        }
        using var inbox = new WindowsInbox(transfer.Inbox!);
        var rootMap = transfer.Clipboard?.RootFolderMap;
        var name = await inbox.AcknowledgeIfPresentAsync(stream, transfer.Offer, peer, lifetime.Token).ConfigureAwait(false);
        if (name is null)
        {
            await using var staged = inbox.OpenPartial(transfer.Offer, peer);
            await BlockTransfer.ReceiveAsync(stream, transfer.Offer, staged, () =>
            {
                name = inbox.Commit(staged, transfer.Offer, peer, rootMap);
                SaveReceived(name);
            }, lifetime.Token, UpdateProgress).ConfigureAwait(false);
        }
        else
        {
            SaveReceived(name);
            transfer.Progress.Report(TransferStage.Verifying, transfer.Offer.Length, transfer.Offer.Length);
        }

        void SaveReceived(string savedRelName)
        {
            var fullPath = Path.Combine(inbox.Path, savedRelName);
            var topSeg = savedRelName.Split(['\\', '/'])[0];
            transfer.TopLevelPath = Path.Combine(inbox.Path, topSeg);
            transfer.Received = new ReceivedFile(fullPath, transfer.Offer.Length);
        }

        void UpdateProgress(long bytes, long total) =>
            transfer.Progress.Report(bytes == total ? TransferStage.Verifying : TransferStage.Transferring, bytes, total);
    }

    private async ValueTask PaceAsync(int bytes, CancellationToken token)
    {
        var stamp = Volatile.Read(ref lastInput);
        var preferences = options.Desktop;
        var limit = preferences.IdleLimit;
        if (stamp > 0 && Stopwatch.GetElapsedTime(stamp) < TimeSpan.FromMilliseconds(225))
            limit = limit == 0 ? preferences.InputLimit : Math.Min(limit, preferences.InputLimit);

        long delay;
        lock (paceGate)
        {
            var now = Stopwatch.GetTimestamp();
            if (limit != paceLimit)
            {
                paceDue = now;
                paceLimit = limit;
            }
            if (limit == 0) return;
            // Keep credit for one Windows scheduler quantum. Discarding it after each
            // 16 KiB slice can accidentally throttle a fast connection to a few MiB/s.
            var ticks = (long)Math.Ceiling(bytes * (double)Stopwatch.Frequency / (limit * 1024d * 1024));
            paceDue = Math.Max(paceDue, now - Stopwatch.Frequency / 50) + ticks;
            delay = paceDue - now;
        }
        if (delay >= Stopwatch.Frequency / 250)
            await Task.Delay(TimeSpan.FromSeconds(delay / (double)Stopwatch.Frequency), token).ConfigureAwait(false);
    }

    private async Task FinishCompletedAsync(bool cancellingOrPausing = false)
    {
        if (!cancellingOrPausing && outgoing is { } sent && !sent.IsDirectoryEntry &&
            options.CancelSending?.Batch != sent.Progress.Batch && IsFinished(sent))
        {
            var outcome = await ReleaseAsync(sent).ConfigureAwait(false);
            FinishOutgoing(sent, outcome);
        }
        else if (!cancellingOrPausing && outgoing is { IsDirectoryEntry: true } dirSent &&
                 Stopwatch.GetElapsedTime(dirSent.Created) >= OfferTimeout)
        {
            FinishOutgoing(dirSent, Outcome.Retry);
        }
        if (incoming is { } received && IsFinished(received))
        {
            await ReleaseAsync(received, received.Progress.Stage == TransferStage.Paused).ConfigureAwait(false);
            if (received.Received is { } file)
            {
                received.Clipboard?.RecordFile(received.Offer.BatchIndex, file, received.TopLevelPath ?? file.Path);
                received.Progress.Report(TransferStage.Completed, received.Offer.Length, received.Offer.Length);
            }
            else if (received.Cancel.IsCancellationRequested) received.Progress.Stage = TransferStage.Paused;
            else if (received.Progress.Stage != TransferStage.Paused)
            {
                received.Progress.Stage = TransferStage.Failed;
            }
            received.DisposeCancelSource();
            incoming = null;
        }
    }

    private void PublishCompletedBatch()
    {
        if (options.TakeCompletedBatch(peerHex, incoming?.Clipboard?.Id) is not { } batch) return;
        var files = batch.SavedFiles();
        var topPaths = batch.TopLevelPaths();
        var missing = Math.Max(0, (int)batch.Count - batch.CompletedEntries);
        if (missing > 0 && options.Receiving is { } progress && progress.Batch == batch.Id)
            progress.Stage = topPaths.Length == 0 ? TransferStage.Failed : TransferStage.Partial;
        publisher.EnqueueReceipt(() =>
        {
            var published = false;
            try
            {
                if (topPaths.Length != 0 && !stop.IsCancellationRequested &&
                    options.Desktop.PasteReceivedFiles && (batch.IsManual || (options.Channels & ClipboardChannels.Files) != 0))
                    published = PublishFiles(topPaths, batch.Stamp);
            }
            catch (IOException) { }
            options.ShowReceipt(files, topPaths, published, missing, batch.IsManual);
        });
    }

    private bool IsFinished(Transfer transfer)
    {
        if (transfer.Work?.IsCompleted == true) return true;
        if (transfer.Work is null) return Stopwatch.GetElapsedTime(transfer.Created) >= OfferTimeout || transfer.Cancel.IsCancellationRequested;
        if (transfer.Ticket is { Expired: true } ticket)
        {
            authorizations!.Revoke(ticket);
            ticket.CancelBeforeStart();
        }
        return transfer.Work.IsCompleted;
    }

    private async Task FinishOutgoingAsync(Outcome outcome)
    {
        var sent = outgoing!;
        await ReleaseAsync(sent).ConfigureAwait(false);
        FinishOutgoing(sent, outcome);
    }

    private void FinishOutgoing(Transfer transfer, Outcome outcome)
    {
        outgoing = null;
        EndAttempt();
        if (outcome is Outcome.Retry or Outcome.Busy && ScheduleRetry(outcome == Outcome.Busy))
        {
            transfer.Progress.Stage = TransferStage.Retrying;
            return;
        }
        if (outcome == Outcome.Success)
            transfer.Progress.Report(TransferStage.Completed, transfer.Offer.Length, transfer.Offer.Length);
        else
            transfer.Progress.Stage = TransferStage.Failed;
        Advance(outcome == Outcome.Success, transfer.Offer.Length, outcome == Outcome.Success ? null : options.Notice);
    }

    private bool ScheduleRetry(bool busy)
    {
        if (busy)
        {
            if (busyAttempts >= 8) return false;
            busyAttempts++;
            attempts = Math.Max(0, attempts - 1);
            lastRetry = Stopwatch.GetTimestamp();
            return true;
        }
        if (attempts >= 2) return false;
        lastRetry = Stopwatch.GetTimestamp();
        return true;
    }

    private void Advance(bool success, long length, string? detail)
    {
        options.FinishEntry(success, length, detail);
        if (!success && options.Sending is { } sending && options.NextBatch?.Id != sending.Batch)
            sending.Stage = TransferStage.Partial;
        attempts = 0;
        busyAttempts = 0;
        lastRetry = -1;
    }

    private void EndAttempt()
    {
        outgoingStop?.Dispose();
        outgoingStop = null;
    }

    private async Task<Outcome> ReleaseAsync(Transfer transfer, bool cancelled = false)
    {
        if (transfer.Ticket is { } ticket)
        {
            authorizations!.Revoke(ticket);
            ticket.CancelBeforeStart();
        }
        try
        {
            if (transfer.Work is not { } task) return Outcome.Retry;
            await task.ConfigureAwait(false);
            return Outcome.Success;
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or
            System.Security.Authentication.AuthenticationException or UnauthorizedAccessException or InvalidDataException)
        {
            if (!stop.IsCancellationRequested && !cancelled && !transfer.Cancel.IsCancellationRequested)
                options.Notice = $"{transfer.Offer.Name} · {FileProblem(error)}";
            return error is InvalidDataException or System.Security.Authentication.AuthenticationException or UnauthorizedAccessException
                ? Outcome.Rejected : Outcome.Retry;
        }
        finally
        {
            if (transfer.Source is not null) await transfer.Source.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async ValueTask WriteAsync(ControlChannel channel, ControlMessage message, ReadOnlyMemory<byte> data,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await channel.WriteAsync(message, data, deadline.Token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync().ConfigureAwait(false);
        ClearPendingOutgoingBlob();
        try
        {
            if (outgoing is not null && !outgoing.IsDirectoryEntry && await ReleaseAsync(outgoing).ConfigureAwait(false) == Outcome.Success)
                options.FinishEntry(true, outgoing.Offer.Length);
            if (incoming is { } receiving)
            {
                await ReleaseAsync(receiving).ConfigureAwait(false);
                if (receiving.Received is { } saved)
                    receiving.Clipboard?.RecordFile(receiving.Offer.BatchIndex, saved, receiving.TopLevelPath ?? saved.Path);
                receiving.DisposeCancelSource();
                incoming = null;
            }
            if (outgoingBlob is not null)
            {
                await ReleaseBlobAsync(outgoingBlob).ConfigureAwait(false);
                ReleaseBlobBudget(outgoingBlob);
                outgoingBlob.DisposeCancel();
            }
            if (incomingBlob is not null)
            {
                await ReleaseBlobAsync(incomingBlob).ConfigureAwait(false);
                ReleaseBlobBudget(incomingBlob);
                incomingBlob.DisposeCancel();
            }
            await publisher.DrainAsync().ConfigureAwait(false);
            PublishCompletedBatch();
            if (preparing is not null)
            {
                try { await using var unused = await preparing.ConfigureAwait(false); }
                catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or
                    ArgumentException or InvalidDataException) { }
            }
            await publisher.DrainAsync().ConfigureAwait(false);
        }
        finally
        {
            EndAttempt();
            stop.Dispose();
        }
    }

    private sealed record Transfer(FileOffer Offer, ProtectedSource? Source, TransferProgress Progress, string TargetPeerPin)
    {
        internal long Created { get; } = Stopwatch.GetTimestamp();
        internal DataAuthorizations.Ticket? Ticket { get; set; }
        internal Task? Work { get; set; }
        internal ClipboardBatch? Clipboard { get; init; }
        internal string? Inbox { get; init; }
        internal ReceivedFile? Received { get; set; }
        internal string? TopLevelPath { get; set; }
        internal CancellationTokenSource? CancelSource { get; init; }
        internal bool OwnsCancelSource { get; init; }
        internal bool CancelNotified { get; set; }
        internal bool IsDirectoryEntry { get; init; }
        internal CancellationToken Cancel => CancelSource?.Token ?? CancellationToken.None;
        internal void DisposeCancelSource() { if (OwnsCancelSource) CancelSource?.Dispose(); }
    }

    private sealed class BlobTransferState(ClipboardBlobOffer offer, byte[]? outgoingPayload, ClipboardFiles.Stamp stamp,
        long reservedBytes, CancellationTokenSource cancel)
    {
        internal ClipboardBlobOffer Offer => offer;
        internal byte[]? OutgoingPayload => outgoingPayload;
        internal ClipboardFiles.Stamp Stamp => stamp;
        internal long ReservedBytes = reservedBytes;
        internal long Created { get; } = Stopwatch.GetTimestamp();
        internal DataAuthorizations.Ticket? Ticket { get; set; }
        internal Task? Work { get; set; }
        internal byte[]? ReceivedPayload { get; set; }
        internal CancellationToken CancelToken => cancel.Token;
        internal void RequestCancel() { try { cancel.Cancel(); } catch (ObjectDisposedException) { } }
        internal void DisposeCancel() => cancel.Dispose();
    }

    private sealed class ClipboardMemoryBudget(long limitBytes)
    {
        private long used;
        internal bool TryReserve(long bytes)
        {
            if (bytes <= 0) return true;
            while (true)
            {
                var current = Volatile.Read(ref used);
                if (current + bytes > limitBytes) return false;
                if (Interlocked.CompareExchange(ref used, current + bytes, current) == current) return true;
            }
        }
        internal void Release(long bytes)
        {
            if (bytes <= 0) return;
            while (true)
            {
                var current = Volatile.Read(ref used);
                var next = Math.Max(0, current - bytes);
                if (Interlocked.CompareExchange(ref used, next, current) == current) return;
            }
        }
    }

    private sealed class ClipboardPublishWorker
    {
        private readonly object gate = new();
        private readonly Queue<Action> receipts = new();
        private (Action Work, Action? OnDropOrDone)? pendingClipboard;
        private Task? worker;

        internal void EnqueueLatestClipboard(Action work, Action? onRelease = null)
        {
            Action? droppedRelease = null;
            lock (gate)
            {
                if (pendingClipboard is { } prev) droppedRelease = prev.OnDropOrDone;
                pendingClipboard = (work, onRelease);
                EnsureWorkerLocked();
            }
            droppedRelease?.Invoke();
        }

        internal void EnqueueReceipt(Action work)
        {
            lock (gate)
            {
                if (receipts.Count >= 8) receipts.Dequeue();
                receipts.Enqueue(work);
                EnsureWorkerLocked();
            }
        }

        internal async Task DrainAsync()
        {
            Task? current;
            lock (gate) current = worker;
            if (current is not null) await current.ConfigureAwait(false);
        }

        private void EnsureWorkerLocked()
        {
            if (worker is { IsCompleted: false }) return;
            worker = Task.Run(RunLoop);
        }

        private void RunLoop()
        {
            while (true)
            {
                Action? receipt = null;
                (Action Work, Action? Release)? clip = null;
                lock (gate)
                {
                    if (receipts.Count > 0) receipt = receipts.Dequeue();
                    else if (pendingClipboard is { } next) { clip = next; pendingClipboard = null; }
                    else
                    {
                        // Publish idle while holding the same lock as Enqueue. Otherwise the next
                        // item can see a running task that has already decided to return.
                        worker = null;
                        return;
                    }
                }
                try
                {
                    if (receipt is not null) receipt();
                    else if (clip is { } item)
                    {
                        try { item.Work(); }
                        finally { item.Release?.Invoke(); }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                    ArgumentException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
                {
                    System.Diagnostics.Trace.WriteLine($"Clipboard publish: {ex.GetType().Name}");
                }
            }
        }
    }

    private static string FileProblem(Exception error) => error switch
    {
        IOException io when (io.HResult & 0xffff) is 32 or 33 => "文件正在被占用，请保存并关闭后重试。",
        EndOfStreamException => "数据连接提前结束，可重新发送尝试续传。",
        UnauthorizedAccessException => "没有权限读写此文件。",
        OperationCanceledException => "传输等待时间过长。",
        _ => error.Message
    };

    private enum Outcome { Success, Retry, Busy, Rejected }
}
