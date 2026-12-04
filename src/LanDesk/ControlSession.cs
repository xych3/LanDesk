using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading.Channels;
using LanDesk.Core.Focus;
using LanDesk.Core.Protocol;

namespace LanDesk;

internal sealed class ControlSession(ControlChannel channel, IInputEndpoint agent, Action<string> writeMeasurement, bool host)
{
    private readonly FocusSession focus = new(TimeProvider.System);
    private readonly Channel<Work> incoming = Channel.CreateBounded<Work>(384);
    private readonly (ulong Id, long Captured)[] sent = new (ulong, long)[2048];
    private readonly LatencyWindow latency = new();
    private readonly Channel<string> reports = Channel.CreateBounded<string>(
        new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = true });
    private long remoteActivity = Stopwatch.GetTimestamp();
    private long lastProbe;
    private long handoffStarted;
    private long lastSummary = Stopwatch.GetTimestamp();
    private ulong sequence;
    private ulong receivedInput;
    private ulong receivedAck;
    private int handoffY;

    internal async Task RunAsync(CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var reporting = Task.Run(async () =>
        {
            await foreach (var result in reports.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                Console.WriteLine(result);
                try { writeMeasurement(result); }
                catch (IOException) { Console.Error.WriteLine("本次时延记录仅显示在终端。"); }
                catch (UnauthorizedAccessException) { Console.Error.WriteLine("本次时延记录仅显示在终端。"); }
            }
        });
        var network = RunPump(async () =>
        {
            while (await channel.ReadAsync(stop.Token).ConfigureAwait(false) is { } frame)
                Publish(new Work(frame, null, false));
        }, stop);
        var local = RunPump(async () =>
        {
            await foreach (var item in agent.Incoming.ReadAllAsync(stop.Token).ConfigureAwait(false))
                Publish(new Work(null, item, false));
        }, stop);
        var timer = RunPump(async () =>
        {
            using var ticks = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            while (await ticks.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                Publish(new Work(null, null, true));
        }, stop);

        try
        {
            await foreach (var work in incoming.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
            {
                if (work.Tick)
                    await TickAsync(stop.Token).ConfigureAwait(false);
                else if (work.Remote is { } frame)
                {
                    remoteActivity = Stopwatch.GetTimestamp();
                    await OnRemoteAsync(frame, stop.Token).ConfigureAwait(false);
                }
                else if (work.Agent is { } item)
                    await OnLocalAsync(item, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            var releaseStarted = Stopwatch.GetTimestamp();
            focus.ForceLocal();
            try
            {
                if (await agent.CommandAsync(AgentOp.Release, -1, CancellationToken.None).ConfigureAwait(false))
                    Report($"会话终止到本机代理释放确认 {Stopwatch.GetElapsedTime(releaseStarted).TotalMilliseconds:F1} ms");
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ChannelClosedException)
            {
                Console.WriteLine("代理连接已结束。本机原生输入租期独立到期。");
            }
            ReportLatency();
            reports.Writer.TryComplete();
            await Task.WhenAll(network, local, timer, reporting).ConfigureAwait(false);
        }
    }

    private async Task RunPump(Func<Task> run, CancellationTokenSource stop)
    {
        try { await run().ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            Console.WriteLine($"会话输入结束。{error.Message}");
        }
        finally { await stop.CancelAsync().ConfigureAwait(false); }
    }

    private void Publish(Work work)
    {
        if (!incoming.Writer.TryWrite(work))
            throw new IOException("输入队列积压，已释放控制。");
    }

    private async ValueTask TickAsync(CancellationToken token)
    {
        if (Stopwatch.GetElapsedTime(remoteActivity) >= TimeSpan.FromMilliseconds(1750))
            throw new IOException("控制通道心跳超时。");

        var previous = focus.Phase;
        if (focus.CheckExpiry() == FocusPhase.Local && previous != FocusPhase.Local)
        {
            var start = Stopwatch.GetTimestamp();
            await agent.CommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
            if (previous is FocusPhase.Entering or FocusPhase.Armed)
                Report("穿屏交接超时，控制已留在本机。");
            else
                Report($"焦点租期到期后提醒本机代理释放 {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
        }

        if (Stopwatch.GetElapsedTime(lastProbe) >= FocusSession.PingInterval)
        {
            var active = focus.Phase == FocusPhase.RemoteActive;
            await SendAsync(ControlMessage.Ping, Words(active ? focus.Epoch : 0,
                active ? focus.BeginProbe() : 0), token).ConfigureAwait(false);
            lastProbe = Stopwatch.GetTimestamp();
        }
        if (Stopwatch.GetElapsedTime(lastSummary) >= TimeSpan.FromSeconds(5))
        {
            ReportLatency();
            lastSummary = Stopwatch.GetTimestamp();
        }
    }

    private async ValueTask OnLocalAsync(AgentPacket packet, CancellationToken token)
    {
        var item = packet.Event;
        if (packet.Operation == AgentOp.Fault)
        {
            var cause = FaultText(item.A);
            if (item.Captured > 0)
            {
                var elapsed = Math.Max(0, Environment.TickCount64 - item.Captured);
                var releasedAt = DateTimeOffset.Now.AddMilliseconds(-elapsed);
                Report($"原生代理释放控制 ({cause})。本机原生时间 {releasedAt:O}");
            }
            else
                Report($"原生代理释放控制 ({cause})。");
            if (focus.TryBeginRelease())
                await SendAsync(ControlMessage.FocusRelease, FocusBody(focus.Epoch, -1), token).ConfigureAwait(false);
            return;
        }
        if (packet.Operation != AgentOp.Event)
            throw new InvalidDataException("未识别的原生代理消息。");

        switch (item.Kind)
        {
            case InputKind.Edge when host && focus.CheckExpiry() == FocusPhase.Local:
                var epoch = focus.BeginEnter();
                handoffY = item.A;
                handoffStarted = item.Captured;
                await SendAsync(ControlMessage.FocusEnter, FocusBody(epoch, handoffY), token).ConfigureAwait(false);
                break;
            case InputKind.Motion or InputKind.Key or InputKind.Button or InputKind.Wheel
                when host && focus.CanApplyInput(focus.Epoch):
                var id = checked(++sequence);
                sent[(int)(id % (ulong)sent.Length)] = (id, item.Captured);
                var payload = new byte[8 + AgentPacket.Length];
                BinaryPrimitives.WriteUInt64BigEndian(payload, focus.Epoch);
                new AgentPacket(AgentOp.Inject, item with { Sequence = id, Captured = 0 })
                    .Encode().CopyTo(payload, 8);
                await SendAsync(ControlMessage.Input, payload, token).ConfigureAwait(false);
                break;
            case InputKind.Returned when !host && focus.TryBeginRelease():
                handoffStarted = item.Captured;
                await SendAsync(ControlMessage.FocusRelease, FocusBody(focus.Epoch, item.A), token).ConfigureAwait(false);
                break;
            case InputKind.Applied when !host && focus.CanApplyInput(focus.Epoch):
                await SendAsync(ControlMessage.InputAck, Words(focus.Epoch, item.Sequence), token).ConfigureAwait(false);
                break;
        }
    }

    private async ValueTask OnRemoteAsync(ControlFrame frame, CancellationToken token)
    {
        var data = frame.Payload;
        var required = frame.Message switch
        {
            ControlMessage.Input when !host => 8 + AgentPacket.Length,
            ControlMessage.InputAck when host => 16,
            ControlMessage.Ping or ControlMessage.Pong => 16,
            ControlMessage.FocusEnter or ControlMessage.FocusActivate when !host => 12,
            ControlMessage.FocusReady or ControlMessage.FocusEntered or ControlMessage.FocusUnavailable when host => 12,
            ControlMessage.FocusRelease or ControlMessage.FocusReleased => 12,
            _ => throw new InvalidDataException("当前角色不接受此控制消息。")
        };
        if (data.Length != required)
            throw new InvalidDataException("控制消息长度无效。");

        var epoch = BinaryPrimitives.ReadUInt64BigEndian(data.Span);
        var position = required == 12 ? BinaryPrimitives.ReadInt32BigEndian(data.Span[8..]) : 0;
        if (required == 12 && (position < -1 || position > 65535 || epoch == 0))
            throw new InvalidDataException("焦点消息坐标或纪元无效。");
        switch (frame.Message)
        {
            case ControlMessage.Ping:
                if (epoch == 0 || focus.CanApplyInput(epoch))
                    await SendAsync(ControlMessage.Pong, data, token).ConfigureAwait(false);
                break;
            case ControlMessage.Pong:
                if (focus.TryAcceptProbeReply(epoch, BinaryPrimitives.ReadUInt64BigEndian(data.Span[8..])) &&
                    !await TryFocusCommandAsync(AgentOp.Renew, 0, token).ConfigureAwait(false))
                    await RollBackFocusAsync(epoch, -1, ControlMessage.FocusRelease, "原生代理的控制租期已到期。", token)
                        .ConfigureAwait(false);
                break;
            case ControlMessage.FocusEnter:
                if (position >= 0 && focus.TryPrepareTarget(epoch))
                {
                    if (await TryFocusCommandAsync(AgentOp.Prepare, 0, token).ConfigureAwait(false))
                        await SendAsync(ControlMessage.FocusReady, data, token).ConfigureAwait(false);
                    else
                    {
                        focus.TryRelease(epoch);
                        await SendAsync(ControlMessage.FocusUnavailable, data, token).ConfigureAwait(false);
                    }
                }
                break;
            case ControlMessage.FocusUnavailable:
                if (position == handoffY && focus.TryRelease(epoch))
                {
                    handoffStarted = 0;
                    await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
                    Report("副机暂时无法接收输入，控制已回到主机。");
                }
                break;
            case ControlMessage.FocusReady:
                if (position == handoffY && focus.TryAcceptReady(epoch))
                {
                    if (!await TryFocusCommandAsync(AgentOp.Activate, position, token).ConfigureAwait(false) ||
                        !focus.TryActivate(epoch))
                        await RollBackFocusAsync(epoch, -1, ControlMessage.FocusRelease,
                            "主机无法开始捕获。请松开键鼠后重新穿屏。", token).ConfigureAwait(false);
                    else
                        await SendAsync(ControlMessage.FocusActivate, data, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.FocusActivate:
                if (position >= 0 && focus.TryActivate(epoch))
                {
                    if (!await TryFocusCommandAsync(AgentOp.Activate, position, token).ConfigureAwait(false))
                        await RollBackFocusAsync(epoch, position, ControlMessage.FocusUnavailable,
                            "副机桌面暂时无法接收输入。", token).ConfigureAwait(false);
                    else
                        await SendAsync(ControlMessage.FocusEntered, data, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.FocusEntered:
                if (focus.CanApplyInput(epoch) && handoffStarted != 0)
                {
                    Report($"主屏 → 副屏交接确认 {Stopwatch.GetElapsedTime(handoffStarted).TotalMilliseconds:F1} ms");
                    handoffStarted = 0;
                }
                break;
            case ControlMessage.FocusRelease:
                if (focus.TryRelease(epoch))
                    await agent.CommandAsync(AgentOp.Release, position, token).ConfigureAwait(false);
                // An epoch that has already become local can acknowledge its own release.
                if (focus.Epoch == epoch && focus.Phase == FocusPhase.Local)
                    await SendAsync(ControlMessage.FocusReleased, data, token).ConfigureAwait(false);
                break;
            case ControlMessage.FocusReleased:
                if (focus.Phase == FocusPhase.Releasing && focus.TryRelease(epoch) && !host && handoffStarted != 0)
                {
                    Report($"副屏 → 主屏交接确认 {Stopwatch.GetElapsedTime(handoffStarted).TotalMilliseconds:F1} ms");
                    handoffStarted = 0;
                }
                break;
            case ControlMessage.Input:
                if (focus.CanApplyInput(epoch))
                {
                    var input = AgentPacket.Decode(data.Span[8..]);
                    if (input.Operation != AgentOp.Inject || !IsValidInput(input.Event) ||
                        input.Event.Sequence <= receivedInput)
                        throw new InvalidDataException("输入事件无效或重复。");
                    receivedInput = input.Event.Sequence;
                    await agent.InjectAsync(input.Event, token).ConfigureAwait(false);
                }
                break;
            case ControlMessage.InputAck:
                if (focus.CanApplyInput(epoch))
                    RecordAck(BinaryPrimitives.ReadUInt64BigEndian(data.Span[8..]));
                break;
        }
    }

    private async ValueTask<bool> TryFocusCommandAsync(AgentOp operation, int argument, CancellationToken token)
    {
        try { return await agent.CommandAsync(operation, argument, token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    private async ValueTask RollBackFocusAsync(ulong epoch, int position, ControlMessage message, string reason,
        CancellationToken token)
    {
        focus.ForceLocal();
        handoffStarted = 0;
        await TryFocusCommandAsync(AgentOp.Release, -1, token).ConfigureAwait(false);
        await SendAsync(message, FocusBody(epoch, position), token).ConfigureAwait(false);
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
        if (id <= receivedAck || id > sequence)
            return;
        var entry = sent[(int)(id % (ulong)sent.Length)];
        if (entry.Id == id)
            latency.Add(Stopwatch.GetElapsedTime(entry.Captured).TotalMilliseconds);
        receivedAck = id;
    }

    private async ValueTask SendAsync(ControlMessage message, ReadOnlyMemory<byte> data, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
        await channel.WriteAsync(message, data, deadline.Token).ConfigureAwait(false);
    }

    private static byte[] FocusBody(ulong epoch, int y)
    {
        var body = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(body, epoch);
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(8), y);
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
        if (latency.Drain() is { } measurement)
            Report(measurement);
    }

    private void Report(string result) => reports.Writer.TryWrite(result);

    private static string FaultText(int code) => code switch
    {
        1 => "连接或本机消费超时",
        2 or 7 => "输入队列溢出",
        3 => "本地操作取回",
        4 => "前台窗口变化，普通权限代理不再满足输入条件",
        6 => "桌面会话、显示器或电源状态改变",
        8 => "鼠标钩子看门狗已重建",
        9 => "键盘钩子看门狗已重建",
        10 => "Windows 未接受输入注入",
        _ => "未知代理错误"
    };

    private readonly record struct Work(ControlFrame? Remote, AgentPacket? Agent, bool Tick);
}

internal sealed class LatencyWindow
{
    private readonly double[] entries = new double[8192];
    private int length;
    internal void Add(double value)
    {
        if (length < entries.Length)
            entries[length++] = value;
    }

    internal string? Drain()
    {
        if (length == 0)
            return null;
        Array.Sort(entries, 0, length);
        var result = $"捕获 → 注入 ACK n={length} p50={At(.50):F1} p95={At(.95):F1} p99={At(.99):F1} max={At(1):F1} ms";
        length = 0;
        return result;
    }

    private double At(double p) => entries[(int)Math.Ceiling(length * p) - 1];
}
