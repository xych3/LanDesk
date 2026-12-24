using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using LanDesk.Protocol;

namespace LanDesk;

internal interface IMeshFocusCallbacks
{
    string LocalPin { get; }
    DeviceTopology CurrentTopology { get; }
    int LocalNeighborMask { get; }
    int ComputeNeighborMaskForPeer(string peerPin);
    bool TryClaimControlOut(string targetPeerPin, EdgeDirection exitDir, int pos);
    bool TryClaimControlIn(string controllerPeerPin);
    void ReleaseControl(string peerPin);
    string? ResolveNextHop(string currentTargetPin, EdgeDirection exitDir);
    Task<bool> TryHandoffToPeerAsync(string nextPeerPin, EdgeDirection entryDir, int pos, CancellationToken token);
    void OnTopologyReceived(DeviceTopology incoming, string fromPeerPin);
    void OnCursorEnteredPeer(string peerPin);
    void OnClipboardLimitNotice(string peerPin, byte kind, long actualBytes, long limitBytes);
}

/// <summary>
/// Symmetric peer-to-peer control session: either peer can control the other seamlessly across all 4 edges.
/// Hardened for low-spec PCs and Wi-Fi jitter: motion coalescing, adaptive ping.
/// </summary>
internal sealed class ControlSession(
    string peerPin,
    ControlChannel channel,
    IInputEndpoint agent,
    IMeshFocusCallbacks router,
    Action<string> writeMeasurement,
    FileTransferSession? transfers = null)
{
    private static readonly TimeSpan HeartbeatWarning = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(5);

    // Disk, shell clipboard APIs, hashing and data grants never run in the input event loop.
    private readonly Channel<ControlFrame> transferFrames = Channel.CreateBounded<ControlFrame>(
        new BoundedChannelOptions(128) { SingleReader = true, SingleWriter = true });
    private readonly SemaphoreSlim transferWake = new(0, 1);
    private readonly FocusSession focus = new(TimeProvider.System);
    private readonly Channel<Work> incoming = Channel.CreateBounded<Work>(
        new BoundedChannelOptions(1024) { SingleReader = true, SingleWriter = false });
    private readonly (ulong Id, long Captured)[] sent = new (ulong, long)[2048];
    private readonly LatencyWindow latency = new();
    private readonly Channel<string> reports = Channel.CreateBounded<string>(
        new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });

    private long remoteActivity = Stopwatch.GetTimestamp();
    private long lastTick = Stopwatch.GetTimestamp();
    private bool waitingForPeer;
    private long lastProbe;
    private readonly LinkSamples samples = new();
    internal bool WaitingForPeer => Volatile.Read(ref waitingForPeer);
    internal string? LinkQuality => WaitingForPeer ? "等待对端响应" : samples.Summary;
    internal bool CanMigrate => Ready.IsCompletedSuccessfully && !WaitingForPeer && !HasActiveFocus &&
        transfers?.BusyForMigration != true && Stopwatch.GetElapsedTime(Volatile.Read(ref lastBusy)) >= TimeSpan.FromSeconds(3);
    private long lastBusy = Stopwatch.GetTimestamp();
    private long handoffStarted;
    private long lastSummary = Stopwatch.GetTimestamp();
    private ulong sequence;
    private ulong receivedInput;
    private ulong receivedAck;
    private int handoffPos;
    private EdgeDirection handoffExitDir;
    private EdgeDirection handoffEntryDir;
    private bool isControllerOfCurrentFocus;
    private int motionPending;
    private int pendingDx;
    private int pendingDy;
    private long pendingMotionCaptured;
    private readonly object motionGate = new();
    private readonly object pendingSendGate = new();
    private byte[]? pendingTopologyPayload;

    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Ready => ready.Task;
    internal string PeerPin => peerPin;
    internal bool HasActiveFocus => focus.Phase != FocusPhase.Local;
    internal bool IsControllingRemote => isControllerOfCurrentFocus && focus.Phase != FocusPhase.Local;
    internal bool IsControlledByRemote => !isControllerOfCurrentFocus && focus.Phase != FocusPhase.Local;

    internal void RequestTopologyBroadcast(DeviceTopology topology)
    {
        var encoded = topology.Encode();
        lock (pendingSendGate) pendingTopologyPayload = encoded;
        incoming.Writer.TryWrite(new Work(WorkKind.FlushControl));
    }

    internal void NotifyCursorEntered()
    {
        transfers?.OnCursorEnteredPeer();
        WakeTransfers();
    }

    private void WakeTransfers()
    {
        try { if (transferWake.CurrentCount == 0) transferWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private static bool IsTransfer(ControlMessage msg) => msg is
        ControlMessage.FileOffer or ControlMessage.FileAccepted or ControlMessage.FileChannel or
        ControlMessage.FileRejected or ControlMessage.FileBusy or ControlMessage.FileCancel or
        ControlMessage.ClipboardShare or ControlMessage.ClipboardBatch or ControlMessage.ClipboardText or
        ControlMessage.ClipboardBatchResult or ControlMessage.ClipboardBlobOffer or
        ControlMessage.ClipboardBlobAccepted or ControlMessage.ClipboardBlobRejected or ControlMessage.ClipboardBlobBusy;

    private async Task RunTransfersAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var tickStart = Stopwatch.GetTimestamp();
            for (int i = 0; i < 16 && transferFrames.Reader.TryRead(out var frame); i++)
                if (!await transfers!.HandleAsync(channel, frame, token).ConfigureAwait(false))
                    throw new InvalidDataException("无法识别传输消息。");
            await transfers!.PollAsync(channel, token).ConfigureAwait(false);
            var duration = Stopwatch.GetElapsedTime(tickStart);
            if (duration.TotalMilliseconds >= 150) Report($"传输消息处理 {duration.TotalMilliseconds:F0} ms");
            if (transfers.Negotiated && ready.TrySetResult()) Report("双向控制通道已就绪。");
            if (transfers.BusyForMigration) Volatile.Write(ref lastBusy, Stopwatch.GetTimestamp());
            if (!transferFrames.Reader.TryPeek(out _))
                await transferWake.WaitAsync(40, token).ConfigureAwait(false);
        }
    }

    internal void PostLocalEdgeCross(EdgeDirection exitDir, int pos, long captured)
    {
        Volatile.Write(ref lastBusy, Stopwatch.GetTimestamp());
        incoming.Writer.TryWrite(new Work(WorkKind.LocalEdge, EdgeDir: exitDir, Pos: pos, Captured: captured));
    }

    internal void PostLocalInput(AgentPacket packet)
    {
        if (packet.Operation == AgentOp.Event && packet.Event.Kind == InputKind.Motion)
        {
            lock (motionGate)
            {
                pendingDx = Math.Clamp(pendingDx + packet.Event.A, -65535, 65535);
                pendingDy = Math.Clamp(pendingDy + packet.Event.B, -65535, 65535);
                if (pendingMotionCaptured == 0) pendingMotionCaptured = packet.Event.Captured;
            }
            if (Interlocked.Exchange(ref motionPending, 1) == 0)
                if (!incoming.Writer.TryWrite(new Work(WorkKind.CoalescedMotion)))
                    Interlocked.Exchange(ref motionPending, 0);
            return;
        }
        if (!incoming.Writer.TryWrite(new Work(WorkKind.LocalAgent, Agent: packet)))
            incoming.Writer.TryComplete(new IOException("输入队列积压，已停止转发。"));
    }

    internal void RequestForceReleaseLocal()
    {
        incoming.Writer.TryWrite(new Work(WorkKind.ForceRelease));
    }

    internal async Task RunAsync(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reporting = Task.Run(async () =>
        {
            await foreach (var result in reports.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { writeMeasurement(result); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
        if (transfers is not null) transfers.Measure = Report;
        var transferPump = transfers is null ? Task.CompletedTask :
            Task.Run(async () => await RunPump(() => RunTransfersAsync(stop.Token), stop).ConfigureAwait(false));
        var network = RunPump(async () =>
        {
            while (await channel.ReadAsync(stop.Token).ConfigureAwait(false) is { } frame)
            {
                if (transfers is not null && IsTransfer(frame.Message))
                {
                    Volatile.Write(ref lastBusy, Stopwatch.GetTimestamp());
                    if (!transferFrames.Writer.TryWrite(frame))
                        throw new IOException("传输消息积压，重新建立会话。");
                    WakeTransfers();
                    continue;
                }
                // Timestamp receipt, not dispatch. A delayed tick may already
                // have a fresh heartbeat behind it in the control queue.
                Volatile.Write(ref remoteActivity, Stopwatch.GetTimestamp());
                if (!incoming.Writer.TryWrite(new Work(WorkKind.RemoteFrame, Remote: frame)))
                    await incoming.Writer.WriteAsync(new Work(WorkKind.RemoteFrame, Remote: frame), stop.Token).ConfigureAwait(false);
            }
        }, stop);
        var timer = RunPump(async () =>
        {
            using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            while (await ticks.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                incoming.Writer.TryWrite(new Work(WorkKind.Tick));
        }, stop);

        try
        {
            await foreach (var work in incoming.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (focus.Expired)
                {
                    var previous = focus.Phase;
                    await ForceReleaseCurrentFocusAsync(stop.Token).ConfigureAwait(false);
                    Report(previous is FocusPhase.Entering or FocusPhase.Armed
                        ? "穿屏交接超时，控制已留在本机。"
                        : "焦点租期到期，已释放本机代理。");
                }
                await FlushPendingTopologyAsync(stop.Token).ConfigureAwait(false);
                switch (work.Kind)
                {
                    case WorkKind.FlushControl:
                        break;
                    case WorkKind.Tick:
                        await TickAsync(stop.Token).ConfigureAwait(false);
                        break;
                    case WorkKind.RemoteFrame when work.Remote is { } frame:
                        await OnRemoteAsync(frame, stop.Token).ConfigureAwait(false);
                        break;
                    case WorkKind.LocalEdge:
                        await BeginOutgoingCrossingAsync(work.EdgeDir, work.Pos, work.Captured, stop.Token).ConfigureAwait(false);
                        break;
                    case WorkKind.CoalescedMotion:
                        await FlushCoalescedMotionAsync(stop.Token).ConfigureAwait(false);
                        break;
                    case WorkKind.LocalAgent when work.Agent is { } pkt:
                        await OnLocalAgentPacketAsync(pkt, stop.Token).ConfigureAwait(false);
                        break;
                    case WorkKind.ForceRelease:
                        await ForceReleaseCurrentFocusAsync(stop.Token).ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            Report("控制连接关闭，正在释放输入。");
            var hadFocus = focus.Phase != FocusPhase.Local;
            focus.ForceLocal();
            isControllerOfCurrentFocus = false;
            if (hadFocus)
            {
                router.ReleaseControl(peerPin);
                try { await agent.CommandAsync(AgentOp.Release, -1, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or OperationCanceledException or ChannelClosedException) { }
            }
            ReportLatency();
            reports.Writer.TryComplete();
            await Task.WhenAll(network.AsTask(), timer.AsTask(), transferPump, reporting).ConfigureAwait(false);
        }
    }

    private async ValueTask FlushPendingTopologyAsync(CancellationToken token)
    {
        byte[]? payload;
        lock (pendingSendGate)
        {
            payload = pendingTopologyPayload;
            pendingTopologyPayload = null;
        }
        if (payload is not null)
            await SendAsync(ControlMessage.TopologyUpdate, payload, token).ConfigureAwait(false);
    }

    private async ValueTask ForceReleaseCurrentFocusAsync(CancellationToken token)
    {
        if (focus.Phase == FocusPhase.Local) return;
        var epoch = focus.Epoch;
        focus.ForceLocal();
        isControllerOfCurrentFocus = false;
        router.ReleaseControl(peerPin);
        await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
        if (epoch != 0)
            await SendAsync(ControlMessage.FocusRelease, FocusBody(epoch, -1, EdgeDirection.Left, 0), token).ConfigureAwait(false);
    }

    private async ValueTask BeginOutgoingCrossingAsync(EdgeDirection exitDir, int pos, long captured, CancellationToken token)
    {
        if (focus.Phase != FocusPhase.Local || WaitingForHeartbeat() || !router.TryClaimControlOut(peerPin, exitDir, pos))
        {
            await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
            return;
        }

        isControllerOfCurrentFocus = true;
        var epoch = focus.BeginEnter();
        handoffPos = Math.Clamp(pos, 0, 65535);
        handoffExitDir = exitDir;
        handoffEntryDir = exitDir.Opposite();
        handoffStarted = captured;
        await SignalInputPressureAsync(token).ConfigureAwait(false);
        var targetExitMask = router.ComputeNeighborMaskForPeer(peerPin);
        await SendAsync(ControlMessage.FocusEnter, FocusBody(epoch, handoffPos, handoffEntryDir, (byte)targetExitMask), token).ConfigureAwait(false);
    }

    private async ValueTask FlushCoalescedMotionAsync(CancellationToken token)
    {
        Interlocked.Exchange(ref motionPending, 0);
        int dx, dy;
        long cap;
        lock (motionGate)
        {
            dx = pendingDx; dy = pendingDy; cap = pendingMotionCaptured;
            pendingDx = pendingDy = 0; pendingMotionCaptured = 0;
        }
        if ((dx == 0 && dy == 0) || !isControllerOfCurrentFocus || !focus.CanApplyInput(focus.Epoch)) return;
        await SendInputEventAsync(new InputEvent(InputKind.Motion, dx, dy, 0, 0, cap), token).ConfigureAwait(false);
    }

    private async ValueTask SendInputEventAsync(InputEvent item, CancellationToken token)
    {
        transfers?.InputActivity();
        var id = checked(++sequence);
        sent[(int)(id % (ulong)sent.Length)] = (id, item.Captured);
        var payload = new byte[8 + AgentPacket.Length];
        BinaryPrimitives.WriteUInt64BigEndian(payload, focus.Epoch);
        new AgentPacket(AgentOp.Inject, item with { Sequence = id, Captured = 0 }).Encode().CopyTo(payload, 8);
        await SendAsync(ControlMessage.Input, payload, token).ConfigureAwait(false);
    }

    private async ValueTask RunPump(Func<Task> run, CancellationTokenSource stop)
    {
        try { await run().ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (!stop.IsCancellationRequested)
        {
            Report($"会话工作循环终止 · {error.GetType().Name} · 0x{error.HResult:X8}");
        }
        finally { await stop.CancelAsync().ConfigureAwait(false); }
    }

    private bool WaitingForHeartbeat() => Stopwatch.GetElapsedTime(Volatile.Read(ref remoteActivity)) >= HeartbeatWarning;

    private async ValueTask TickAsync(CancellationToken token)
    {
        var now = Stopwatch.GetTimestamp();
        var gap = Stopwatch.GetElapsedTime(lastTick, now);
        lastTick = now;
        var silence = Stopwatch.GetElapsedTime(Volatile.Read(ref remoteActivity), now);
        if (gap.TotalMilliseconds >= 500)
            Report($"本机控制循环间隔 {gap.TotalMilliseconds:F0} ms，接收间隔 {Math.Max(0, silence.TotalMilliseconds):F0} ms。");
        // The native and managed 1.8 s input leases stay independent of TLS.
        // Keep probing during a short scheduling stall, never replay focus.
        if (silence >= HeartbeatTimeout)
        {
            Report("控制通道连续 6 秒无响应，重新连接。");
            throw new IOException("控制通道心跳超时。");
        }
        if (waitingForPeer != (silence >= HeartbeatWarning))
        {
            Volatile.Write(ref waitingForPeer, silence >= HeartbeatWarning);
            Report(waitingForPeer ? "控制通道 3 秒无响应，继续探测。" : "控制通道已恢复响应。");
        }

        // BOTH controller and target probe symmetrically while RemoteActive so neither side's FocusSession lease can expire mid-use!
        var active = focus.Phase == FocusPhase.RemoteActive;
        if (HasActiveFocus || transfers?.BusyForMigration == true) Volatile.Write(ref lastBusy, Stopwatch.GetTimestamp());
        var interval = active ? FocusSession.PingInterval : FocusSession.IdlePingInterval;
        if (Stopwatch.GetElapsedTime(lastProbe) >= interval)
        {
            var probeEpoch = active ? focus.Epoch : 0UL;
            var probeNonce = (ulong)Stopwatch.GetTimestamp();
            if (active && !focus.TryBeginProbe(out probeNonce)) return;
            samples.Track(probeEpoch, probeNonce, Stopwatch.GetTimestamp());
            await SendAsync(ControlMessage.Ping, Words(probeEpoch, probeNonce), token).ConfigureAwait(false);
            lastProbe = Stopwatch.GetTimestamp();
        }
        if (Stopwatch.GetElapsedTime(lastSummary) >= TimeSpan.FromSeconds(10))
        {
            ReportLatency();
            lastSummary = Stopwatch.GetTimestamp();
        }

    }

    private async ValueTask OnLocalAgentPacketAsync(AgentPacket packet, CancellationToken token)
    {
        var item = packet.Event;
        if (packet.Operation == AgentOp.Fault)
        {
            var wasControlledByRemote = !isControllerOfCurrentFocus && focus.Phase != FocusPhase.Local;
            transfers?.ReportInputFault(item.A);
            Report($"原生代理释放控制 ({FaultText(item.A)})。");
            var hadFocus = focus.TryBeginRelease();
            var epoch = focus.Epoch;
            focus.ForceLocal();
            isControllerOfCurrentFocus = false;
            router.ReleaseControl(peerPin);
            if (hadFocus && epoch != 0)
            {
                var release = FocusBody(epoch, -1, EdgeDirection.Left, 0);
                if (item.A == 11) release[14] = 1;
                await SendAsync(ControlMessage.FocusRelease, release, token).ConfigureAwait(false);
            }
            if (wasControlledByRemote && item.A is not (6 or 11) && transfers is not null)
            {
                NotifyCursorEntered();
            }
            return;
        }
        if (packet.Operation != AgentOp.Event) return;

        switch (item.Kind)
        {
            case InputKind.Key or InputKind.Button or InputKind.Wheel
                when isControllerOfCurrentFocus && focus.CanApplyInput(focus.Epoch):
                await SendInputEventAsync(item, token).ConfigureAwait(false);
                break;
            case InputKind.Returned when !isControllerOfCurrentFocus && focus.TryBeginRelease():
                handoffStarted = item.Captured;
                var exitDir = (EdgeDirection)(item.B & 3);
                await SignalInputPressureAsync(token).ConfigureAwait(false);
                await SendAsync(ControlMessage.FocusRelease, FocusBody(focus.Epoch, item.A, exitDir, 0), token).ConfigureAwait(false);
                focus.ForceLocal();
                router.ReleaseControl(peerPin);
                if (transfers is not null)
                {
                    NotifyCursorEntered();
                }
                break;
            case InputKind.Applied when !isControllerOfCurrentFocus && focus.CanApplyInput(focus.Epoch):
                await SendAsync(ControlMessage.InputAck, Words(focus.Epoch, item.Sequence), token).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask OnRemoteAsync(ControlFrame frame, CancellationToken token)
    {
        if (frame.Message == ControlMessage.InputPressure)
        {
            transfers?.InputActivity();
            return;
        }
        if (frame.Message == ControlMessage.TopologyUpdate)
        {
            var next = DeviceTopology.Decode(frame.Payload.Span);
            router.OnTopologyReceived(next, peerPin);
            return;
        }
        if (frame.Message == ControlMessage.ClipboardLimitNotice)
        {
            if (frame.Payload.Length != 17) throw new InvalidDataException("剪贴板上限提醒格式无效。");
            var kind = frame.Payload.Span[0];
            var actual = BinaryPrimitives.ReadInt64BigEndian(frame.Payload.Span[1..]);
            var limit = BinaryPrimitives.ReadInt64BigEndian(frame.Payload.Span[9..]);
            router.OnClipboardLimitNotice(peerPin, kind, actual, limit);
            return;
        }


        var data = frame.Payload;
        var required = frame.Message switch
        {
            ControlMessage.Input => 8 + AgentPacket.Length,
            ControlMessage.InputAck => 16,
            ControlMessage.Ping or ControlMessage.Pong => 16,
            ControlMessage.FocusEnter or ControlMessage.FocusActivate or
            ControlMessage.FocusReady or ControlMessage.FocusEntered or
            ControlMessage.FocusUnavailable or ControlMessage.FocusRelease or
            ControlMessage.FocusReleased => 16,
            _ => throw new InvalidDataException("未识别的控制消息类型。")
        };
        if (data.Length != required) throw new InvalidDataException("控制消息长度无效。");

        var epoch = BinaryPrimitives.ReadUInt64BigEndian(data.Span);
        var isFocusMsg = frame.Message is ControlMessage.FocusEnter or ControlMessage.FocusActivate or
            ControlMessage.FocusReady or ControlMessage.FocusEntered or ControlMessage.FocusUnavailable or
            ControlMessage.FocusRelease or ControlMessage.FocusReleased;
        var position = isFocusMsg ? BinaryPrimitives.ReadInt32BigEndian(data.Span[8..]) : 0;
        var edgeDir = isFocusMsg ? (EdgeDirection)(data.Span[12] & 3) : EdgeDirection.Left;
        var exitMask = isFocusMsg ? data.Span[13] & 15 : 0;
        if (isFocusMsg && (position < -1 || position > 65535 || epoch == 0))
            throw new InvalidDataException("焦点消息坐标或纪元无效。");
        if (isFocusMsg)
        {
            Volatile.Write(ref lastBusy, Stopwatch.GetTimestamp());
            transfers?.InputActivity();
        }

        switch (frame.Message)
        {
            case ControlMessage.Ping:
                if (epoch == 0 || focus.CanApplyInput(epoch))
                {
                    if (epoch != 0)
                    {
                        focus.TryRenew(epoch);
                        _ = await TryFocusCommandAsync(AgentOp.Renew, 0, token).ConfigureAwait(false);
                    }
                    await SendAsync(ControlMessage.Pong, data, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.Pong:
                samples.Accept(epoch, BinaryPrimitives.ReadUInt64BigEndian(data.Span[8..]), Stopwatch.GetTimestamp());
                if (focus.TryAcceptProbeReply(epoch, BinaryPrimitives.ReadUInt64BigEndian(data.Span[8..])) &&
                    !await TryFocusCommandAsync(AgentOp.Renew, 0, token).ConfigureAwait(false))
                    await RollBackFocusAsync(epoch, -1, EdgeDirection.Left, ControlMessage.FocusRelease, "本机输入代理租期已到期。", token)
                        .ConfigureAwait(false);
                break;
            case ControlMessage.FocusEnter:
                if (position >= 0 && focus.Phase == FocusPhase.Local && router.TryClaimControlIn(peerPin))
                {
                    isControllerOfCurrentFocus = false;
                    if (focus.TryPrepareTarget(epoch) && await TryFocusCommandAsync(AgentOp.Prepare, 0, token).ConfigureAwait(false))
                    {
                        await SendAsync(ControlMessage.FocusReady, data, token).ConfigureAwait(false);
                    }
                    else
                    {
                        focus.ForceLocal();
                        router.ReleaseControl(peerPin);
                        await SendAsync(ControlMessage.FocusUnavailable, data, token).ConfigureAwait(false);
                    }
                }
                else
                {
                    await SendAsync(ControlMessage.FocusUnavailable, data, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.FocusUnavailable:
                if (isControllerOfCurrentFocus && focus.TryRelease(epoch))
                {
                    isControllerOfCurrentFocus = false;
                    handoffStarted = 0;
                    router.ReleaseControl(peerPin);
                    await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
                    Report("对端暂时无法接收输入，控制已留在本机。");
                }
                break;
            case ControlMessage.FocusReady:
                if (isControllerOfCurrentFocus && position == handoffPos && focus.TryAcceptReady(epoch))
                {
                    var capturePacked = InputAgent.PackCaptureActivate(handoffExitDir, handoffPos);
                    if (!await TryFocusCommandAsync(AgentOp.Activate, capturePacked, token).ConfigureAwait(false) ||
                        !focus.TryActivate(epoch))
                    {
                        await RollBackFocusAsync(epoch, -1, handoffExitDir, ControlMessage.FocusRelease,
                            "本机无法开始捕获。请松开键鼠后重新穿屏。", token).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendAsync(ControlMessage.FocusActivate, data, token).ConfigureAwait(false);
                        router.OnCursorEnteredPeer(peerPin);
                        NotifyCursorEntered();
                    }
                }
                break;
            case ControlMessage.FocusActivate:
                if (!isControllerOfCurrentFocus && position >= 0 && focus.TryActivate(epoch))
                {
                    var fullExitMask = (exitMask | router.LocalNeighborMask | (1 << (int)edgeDir)) & 15;
                    var injectPacked = InputAgent.PackInjectActivate(edgeDir, position, fullExitMask);
                    if (!await TryFocusCommandAsync(AgentOp.Activate, injectPacked, token).ConfigureAwait(false))
                        await RollBackFocusAsync(epoch, position, edgeDir, ControlMessage.FocusUnavailable,
                            "本机桌面暂时无法接收输入。", token).ConfigureAwait(false);
                    else
                        await SendAsync(ControlMessage.FocusEntered, data, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.FocusEntered:
                if (isControllerOfCurrentFocus && focus.CanApplyInput(epoch) && handoffStarted != 0)
                {
                    Report($"穿屏交接确认 {Stopwatch.GetElapsedTime(handoffStarted).TotalMilliseconds:F1} ms");
                    handoffStarted = 0;
                }
                break;
            case ControlMessage.FocusRelease:
                var wasController = isControllerOfCurrentFocus;
                if (focus.TryRelease(epoch))
                {
                    isControllerOfCurrentFocus = false;
                    if (wasController && position >= 0)
                    {
                        // Check if cursor exited into a 3rd adjacent peer on the 3x4 grid!
                        var nextHop = router.ResolveNextHop(peerPin, edgeDir);
                        if (nextHop is not null && !string.Equals(nextHop, router.LocalPin, StringComparison.OrdinalIgnoreCase))
                        {
                            router.ReleaseControl(peerPin);
                            await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
                            await SendAsync(ControlMessage.FocusReleased, data, token).ConfigureAwait(false);
                            _ = await router.TryHandoffToPeerAsync(nextHop, edgeDir.Opposite(), position, token).ConfigureAwait(false);
                            break;
                        }
                        router.ReleaseControl(peerPin);
                        var returnDir = string.Equals(nextHop, router.LocalPin, StringComparison.OrdinalIgnoreCase)
                            ? edgeDir.Opposite()
                            : handoffExitDir;
                        await TryFocusCommandAsync(AgentOp.Release, InputAgent.PackRelease(returnDir, position), token).ConfigureAwait(false);
                    }
                    else
                    {
                        router.ReleaseControl(peerPin);
                        await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
                        if (data.Span[14] == 1)
                        {
                            transfers?.ReportDesktopSwitch();
                            Report("对端切换桌面，释放输入并保持连接。");
                        }
                        else if (transfers is not null)
                        {
                            NotifyCursorEntered();
                        }
                    }
                }
                if (focus.Epoch == epoch && focus.Phase == FocusPhase.Local)
                    await SendAsync(ControlMessage.FocusReleased, data, token).ConfigureAwait(false);
                break;
            case ControlMessage.FocusReleased:
                if (focus.Phase == FocusPhase.Releasing && focus.TryRelease(epoch))
                {
                    isControllerOfCurrentFocus = false;
                    router.ReleaseControl(peerPin);
                }
                break;
            case ControlMessage.Input:
                if (!isControllerOfCurrentFocus && focus.CanApplyInput(epoch))
                {
                    var input = AgentPacket.Decode(data.Span[8..]);
                    if (input.Operation != AgentOp.Inject || !IsValidInput(input.Event) ||
                        input.Event.Sequence <= receivedInput)
                        break; // Tolerate minor reorder/stale input instead of killing connection!
                    transfers?.InputActivity();
                    receivedInput = input.Event.Sequence;
                    await agent.InjectAsync(input.Event, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.InputAck:
                if (isControllerOfCurrentFocus && focus.CanApplyInput(epoch))
                    RecordAck(BinaryPrimitives.ReadUInt64BigEndian(data.Span[8..]));
                break;
        }
    }

    private async ValueTask SignalInputPressureAsync(CancellationToken token)
    {
        if (transfers is null) return;
        transfers.InputActivity();
        await SendAsync(ControlMessage.InputPressure, ReadOnlyMemory<byte>.Empty, token).ConfigureAwait(false);
    }

    private async ValueTask<bool> TryFocusCommandAsync(AgentOp operation, int argument, CancellationToken token)
    {
        try { return await agent.CommandAsync(operation, argument, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private async ValueTask RollBackFocusAsync(ulong epoch, int position, EdgeDirection dir, ControlMessage message,
        string reason, CancellationToken token)
    {
        focus.ForceLocal();
        isControllerOfCurrentFocus = false;
        handoffStarted = 0;
        router.ReleaseControl(peerPin);
        await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
        await SendAsync(message, FocusBody(epoch, position, dir, 0), token).ConfigureAwait(false);
        Report(reason);
    }

    private static bool IsValidInput(InputEvent input) => input.C == 0 && input.Captured == 0 && input.Sequence > 0 &&
        (input.Kind switch
        {
            InputKind.Motion => input.A is >= -65535 and <= 65535 && input.B is >= -65535 and <= 65535,
            InputKind.Button => input.A is >= 0 and < 5 && input.B is 0 or 1,
            InputKind.Key => input.A is > 0 and < 512 && (input.A & 255) != 0 && input.B is 0 or 1,
            InputKind.Wheel => input.A is >= short.MinValue and <= short.MaxValue && input.B is 0 or 1,
            _ => false
        });

    private void RecordAck(ulong id)
    {
        if (id <= receivedAck || id > sequence) return;
        var entry = sent[(int)(id % (ulong)sent.Length)];
        if (entry.Id == id) latency.Add(Stopwatch.GetElapsedTime(entry.Captured).TotalMilliseconds);
        receivedAck = id;
    }

    private async ValueTask SendAsync(ControlMessage message, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(WriteTimeout);
        await channel.WriteAsync(message, data, deadline.Token).ConfigureAwait(false);
    }

    private static byte[] FocusBody(ulong epoch, int pos, EdgeDirection dir, byte exitMask)
    {
        var body = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(body, epoch);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(8), pos);
        body[12] = (byte)dir;
        body[13] = exitMask;
        return body;
    }

    private static byte[] Words(ulong first, ulong second)
    {
        var body = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(body, first);
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(8), second);
        return body;
    }

    private void ReportLatency()
    {
        if (latency.Drain() is { } measurement) Report(measurement);
    }

    private void Report(string result) => reports.Writer.TryWrite(result);

    private static string FaultText(int code) => code switch
    {
        1 => "连接或本机消费超时",
        2 or 7 => "输入队列溢出",
        3 => "本地操作取回",
        6 => "桌面会话、显示器或电源状态改变",
        8 => "鼠标钩子看门狗已重建",
        9 => "键盘钩子看门狗已重建",
        10 => "Windows 拒绝输入注入（目标可能为管理员窗口）",
        11 => "交互桌面暂不可用",
        _ => "未知代理错误"
    };

    private enum WorkKind { Tick, RemoteFrame, LocalEdge, CoalescedMotion, LocalAgent, FlushControl, ForceRelease }
    private readonly record struct Work(WorkKind Kind, ControlFrame? Remote = null, AgentPacket? Agent = null,
        EdgeDirection EdgeDir = EdgeDirection.Left, int Pos = 0, long Captured = 0);

    private sealed class LatencyWindow
    {
        private readonly List<double> samples = new(256);
        internal void Add(double milliseconds) { if (samples.Count < 4096) samples.Add(milliseconds); }
        internal string? Drain()
        {
            if (samples.Count == 0) return null;
            samples.Sort();
            var p50 = samples[samples.Count / 2];
            var p95 = samples[Math.Min(samples.Count - 1, (int)(samples.Count * 0.95))];
            var count = samples.Count;
            samples.Clear();
            return $"输入往返样本 {count}：P50 {p50:F1} ms · P95 {p95:F1} ms";
        }
    }
}
