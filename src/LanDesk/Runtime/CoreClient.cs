using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Threading.Channels;

namespace LanDesk;

// UI projection. One bounded queue and at most one in-flight exchange. The core
// never queues progress behind a blocked window or waits for an acknowledgement.
internal sealed class CoreClient
{
    internal sealed record Request(CoreCommand Command, TaskCompletionSource<bool> Done);
    private sealed record PairWait(Guid Id, Action<ConnectionState> Report,
        TaskCompletionSource<(string Pin, string Name)> Done);

    private volatile Channel<Request>? requests;
    private volatile PairWait? pair;
    private volatile CoreReply? snapshot;
    private volatile DesktopPreferences desktop = new();
    private string? lastRemoteNotice;
    private Guid? lastClipboardId;
    private int historyRevision;
    private int clipRevision;

    internal event Action<bool, bool>? LockConfirmed;
    internal event Action<DeviceTopology>? TopologyChanged;
    internal event Action<string, string>? PeerEndpointLearned;
    internal event Action<string, string>? PeerNameLearned;
    internal event Action<string, byte, long, long>? ClipboardLimitAlert;
    internal event Action? Changed;
    internal event Action<bool>? HistoryChanged;

    internal string? LocalPinHex => snapshot?.Pin;
    internal DeviceTopology? CurrentTopology { get; private set; }
    internal int LocalNeighborMask => snapshot?.Mask ?? 0;
    internal bool Connected => snapshot?.State.Phase == ConnectionPhase.Connected;
    internal bool ClipboardReady => !Paused && snapshot?.Ready == true;
    internal int QueuedBatchCount => snapshot?.Queued ?? 0;
    internal string? PendingTargetPeerPin => snapshot?.Target;
    internal bool HasPeerMismatch => snapshot is { ActivePeer: { } peer, Target: { } target } && peer != target;
    internal string Status => snapshot?.Status ?? "等待连接";
    internal string Inbox => desktop.Inbox ?? DesktopPreferences.DefaultInbox;
    internal string? Notice { get; set; }
    internal bool SendPaused => snapshot?.SendPaused == true;
    internal bool Paused { get; private set; }
    internal TransferProgress? Sending { get; private set; }
    internal TransferProgress? Receiving { get; private set; }
    internal ClipboardFileCopy? Confirmation { get; private set; }
    internal FileReceipt? LastReceipt { get; private set; }
    internal ClipboardToastNotice? LastClipboardNotice { get; private set; }

    internal void PublishClipboardNotice(string title, string detail, bool isWarning) =>
        LastClipboardNotice = new(Guid.NewGuid(), title, detail, isWarning, isWarning ? NoticeKind.Warning : NoticeKind.Text);

    internal async Task RunAsync(MeshRequest request, Action<ConnectionState> report, CancellationToken token)
    {
        var id = Guid.NewGuid();
        using var pipe = new NamedPipeServerStream($"LanDesk.Core.{id:N}", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 16384, 16384);
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { "--core", id.ToString("N"), Environment.ProcessId.ToString() }
        }) ?? throw new IOException("无法启动通信核心。");
        var queue = Channel.CreateBounded<Request>(new BoundedChannelOptions(48) { SingleReader = true });
        historyRevision = clipRevision = 0;
        lastRemoteNotice = null;
        requests = queue;
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
            startup.CancelAfter(TimeSpan.FromSeconds(12));
            await pipe.WaitForConnectionAsync(startup.Token).ConfigureAwait(false);
            CoreProtocol.Verify(pipe, child);
            var start = new CoreCommand(CoreOp.Start, desktop, Paused, Strict: request.RequireElevated,
                Elevated: request.PermissionMode != "standard", LockLocal: request.InitialInputConfig.LockLocal,
                UserProfile: PortableData.InUserProfile, AlternateInbox: PortableData.AlternateInbox);
            Request? pending = new(start, new(TaskCreationOptions.RunContinuationsAsynchronously));
            while (true)
            {
                var command = pending?.Command ?? new CoreCommand(CoreOp.Poll);
                var previous = snapshot;
                try
                {
                    await CoreProtocol.WriteAsync(pipe, command, token).ConfigureAwait(false);
                    var reply = await CoreProtocol.ReadAsync<CoreReply>(pipe, token).ConfigureAwait(false);
                    if (reply.Terminal) throw new IOException(reply.Error ?? "通信核心意外停止。");
                    Update(reply);
                    if (previous is null || command.Op != CoreOp.Poll || previous.State.Phase != reply.State.Phase ||
                        previous.State.Text != reply.State.Text || previous.State.PrivilegeMode != reply.State.PrivilegeMode ||
                        previous.Mask != reply.Mask || previous.Ready != reply.Ready || previous.Sending != reply.Sending ||
                        previous.Receiving != reply.Receiving || previous.Confirmation != reply.Confirmation ||
                        previous.Receipt != reply.Receipt || previous.Clipboard != reply.Clipboard ||
                        previous.Status != reply.Status || previous.Notice != reply.Notice || reply.Alert is not null ||
                        previous.State.Peers?.Count != reply.State.Peers?.Count ||
                        reply.State.Peers?.Any(p => p.Value != previous.State.Peers?.GetValueOrDefault(p.Key)) == true)
                        report(reply.State);
                    if (!reply.Accepted && command.Op is not CoreOp.EndPair)
                        Notice = reply.Error ?? "操作未执行，请检查连接、任务状态或确认时限。";
                    pending?.Done.TrySetResult(reply.Accepted);
                }
                finally { pending?.Done.TrySetResult(false); }

                using var interval = CancellationTokenSource.CreateLinkedTokenSource(token);
                interval.CancelAfter(pair is not null || TransferPresentation.Active(Sending) ||
                    TransferPresentation.Active(Receiving) ? 150 : 350);
                try { await queue.Reader.WaitToReadAsync(interval.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                token.ThrowIfCancellationRequested();
                queue.Reader.TryRead(out pending);
            }
        }
        finally
        {
            requests = null;
            queue.Writer.TryComplete();
            while (queue.Reader.TryRead(out var abandoned)) abandoned.Done.TrySetResult(false);
            pair?.Done.TrySetCanceled();
            pipe.Dispose();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().ConfigureAwait(false);
            }
            snapshot = null;
            CurrentTopology = null;
            Sending = Receiving = null;
            Confirmation = null;
            LastReceipt = null;
            HistoryChanged?.Invoke(true);
            HistoryChanged?.Invoke(false);
        }
    }

    private void Update(CoreReply next)
    {
        var old = snapshot;
        snapshot = next;
        if (next.Topology is { } encoded &&
            (old?.Topology is null || !old.Topology.AsSpan().SequenceEqual(encoded)))
        {
            CurrentTopology = DeviceTopology.Decode(encoded);
            TopologyChanged?.Invoke(CurrentTopology);
        }
        if (next.State.Peers is { } peers)
        {
            foreach (var (pin, info) in peers)
            {
                if (!info.Connected) continue;
                var previous = old?.State.Peers?.GetValueOrDefault(pin);
                if (previous?.Name != info.Name || !previous.Connected) PeerNameLearned?.Invoke(pin, info.Name);
                if (info.Endpoint is { } endpoint && (previous?.Endpoint != endpoint || !previous.Connected))
                    PeerEndpointLearned?.Invoke(pin, endpoint);
            }
        }
        Sending = next.Sending?.View();
        Receiving = next.Receiving?.View();
        if (next.Notice != lastRemoteNotice) Notice = lastRemoteNotice = next.Notice;
        if (next.Confirmation?.Id != Confirmation?.RequestId)
            Confirmation = next.Confirmation is { } prompt ? ClipboardFileCopy.View(prompt) : null;
        if (next.Receipt is { } receipt && LastReceipt?.ViewData?.Id != receipt.Id)
            LastReceipt = FileReceipt.FromPreview(receipt);
        if (next.Clipboard is { } clip && lastClipboardId != clip.Id)
        {
            lastClipboardId = clip.Id;
            LastClipboardNotice = clip;
        }
        if (next.Alert is { } a) ClipboardLimitAlert?.Invoke(a.Peer, a.Kind, a.Actual, a.Limit);
        if (pair is { } pairing && next.Pairing is { } p && pairing.Id == p.Id)
        {
            if (p.Finished)
            {
                if (p.Error is not null) pairing.Done.TrySetException(new IOException(p.Error));
                else pairing.Done.TrySetResult((p.Pin!, p.Name!));
            }
            else if (p.Status is not null && p.Status != old?.Pairing?.Status) pairing.Report(p.Status);
        }
        if (next.HistoryRevision != historyRevision)
        {
            historyRevision = next.HistoryRevision;
            HistoryChanged?.Invoke(false);
        }
        if (next.ClipRevision != clipRevision)
        {
            clipRevision = next.ClipRevision;
            HistoryChanged?.Invoke(true);
        }
    }

    internal Task<bool> SendAsync(CoreCommand command)
    {
        if (command.Paths is { } paths && paths.Sum(p => (long)p.Length * 6 + 4) > CoreProtocol.MaxBytes - 4096)
        {
            Notice = "所选路径过多，请选中父文件夹或分批发送。";
            return Task.FromResult(false);
        }
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = requests;
        if (queue is not null)
        {
            var request = new Request(command, completion);
            if (queue.Writer.TryWrite(request)) return completion.Task;
            // Cancellation must also reach the core when the command queue is saturated.
            if (command.Op == CoreOp.EndPair) return FinishPairAsync(queue.Writer, request);
        }
        if (command.Op != CoreOp.EndPair)
        {
            Notice = "本机通信尚未就绪或操作过于频繁，请稍后重试。";
            Changed?.Invoke();
        }
        return Task.FromResult(false);
    }

    private static async Task<bool> FinishPairAsync(ChannelWriter<Request> writer, Request end)
    {
        try { await writer.WriteAsync(end).ConfigureAwait(false); }
        catch (ChannelClosedException) { return false; }
        return await end.Done.Task.ConfigureAwait(false);
    }

    internal void UpdateDesktop(DesktopPreferences prefs)
    {
        desktop = prefs;
        if (requests is not null) _ = SendAsync(new(CoreOp.Settings, prefs));
    }

    internal async Task ApplyLiveConfigAsync(DesktopPreferences prefs, bool? desired = null)
    {
        if (requests is null)
        {
            if (desired.HasValue) LockConfirmed?.Invoke(desired.Value, true);
            return;
        }
        var ok = await SendAsync(new(CoreOp.Input, prefs, desired)).ConfigureAwait(false);
        LockConfirmed?.Invoke(snapshot?.Locked ?? false, ok);
    }

    internal async Task SetPausedAsync(bool value)
    {
        if (requests is null || await SendAsync(new(CoreOp.PauseClipboard, Flag: value))) Paused = value;
    }

    internal void UpdateTopologyFromUi(DeviceTopology next, DesktopPreferences prefs)
    {
        CurrentTopology = next;
        if (requests is not null) _ = SendAsync(new(CoreOp.Topology, prefs));
    }

    internal Task<bool> RefreshLocalConnectionsAsync() => SendAsync(new(CoreOp.Refresh));
    internal Task<bool> ForgetAsync(string pin) => SendAsync(new(CoreOp.Forget, Peer: pin));
    internal Task<bool> QueueFilesAsync(string[] paths) =>
        SendAsync(new(CoreOp.Enqueue, Peer: snapshot?.ActivePeer, Paths: paths));
    internal void ReassignQueuedToActivePeer() => QueueAction(CoreOp.Reassign);
    internal void DiscardMismatchedBatches() => QueueAction(CoreOp.Discard);
    private void QueueAction(CoreOp action)
    {
        if (snapshot is { BatchId: { } id, ActivePeer: { } pin }) _ = SendAsync(new(action, Peer: pin, Id: id));
    }

    internal Task<(string Pin, string Name)> StartPairingOfferAsync(Action<ConnectionState> report, CancellationToken token) =>
        PairAsync(new(CoreOp.Pair, Id: Guid.NewGuid()), report, token);

    internal Task<(string Pin, string Name)> JoinPairingAsync(IPAddress address, int port, string code,
        Action<ConnectionState> report, CancellationToken token) =>
        PairAsync(new(CoreOp.Pair, Id: Guid.NewGuid(), Address: address.ToString(), Port: port, Code: code), report, token);

    private async Task<(string Pin, string Name)> PairAsync(CoreCommand cmd, Action<ConnectionState> report, CancellationToken token)
    {
        var pending = new PairWait(cmd.Id, report, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.CompareExchange(ref pair, pending, null) is not null) throw new IOException("已有配对正在进行。");
        try
        {
            if (!await SendAsync(cmd).WaitAsync(token).ConfigureAwait(false)) throw new IOException("无法开始配对，请稍后重试。");
            return await pending.Done.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            try { await SendAsync(new(CoreOp.EndPair, Id: cmd.Id)).ConfigureAwait(false); }
            finally { Interlocked.CompareExchange(ref pair, null, pending); }
        }
    }
}
