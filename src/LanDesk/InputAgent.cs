using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace LanDesk;

internal interface IInputEndpoint
{
    ChannelReader<AgentPacket> Incoming { get; }
    ValueTask<bool> CommandAsync(AgentOp operation, int argument, CancellationToken token);
    ValueTask InjectAsync(InputEvent input, CancellationToken token);
}

// The child owns the native input thread. A closed parent pipe releases it even if the network process crashes.
internal sealed class InputAgent : IInputEndpoint, IAsyncDisposable
{
    private readonly Process child;
    private readonly Stream commands;
    private readonly Stream events;
    private readonly CancellationTokenSource closing = new();
    private readonly Channel<AgentPacket> incoming = Channel.CreateBounded<AgentPacket>(256);
    private readonly TaskCompletionSource<bool> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AgentReplies replies = new();
    private readonly Task read;

    private InputAgent(Process child, Stream? protectedPipe = null)
    {
        this.child = child;
        commands = protectedPipe ?? child.StandardInput.BaseStream;
        events = protectedPipe ?? child.StandardOutput.BaseStream;
        read = PumpAsync();
    }

    internal static async Task<InputAgent> StartAsync(bool host, bool right, CancellationToken token)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add("input-agent");
        info.ArgumentList.Add(host ? "host" : "guest");
        info.ArgumentList.Add(right ? "right" : "left");
        var child = Process.Start(info) ?? throw new InvalidOperationException("无法启动原生输入代理。");
        var agent = new InputAgent(child);
        try
        {
            using var start = CancellationTokenSource.CreateLinkedTokenSource(token);
            start.CancelAfter(TimeSpan.FromSeconds(3));
            await agent.WaitForStartAsync(start.Token).ConfigureAwait(false);
            return agent;
        }
        catch
        {
            await agent.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<InputAgent> StartGrantedAsync(bool host, bool right, CancellationToken token)
    {
        var installRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "LanDesk");
        if (!string.Equals(Environment.ProcessPath, Path.Combine(installRoot, "LanDesk.exe"),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("管理员窗口控制须从 Program Files 中受保护的 LanDesk 目录启动。");
        var brokerPath = Path.Combine(installRoot, "LanDeskInputBroker.exe");
        var pipeName = "LanDesk.Input." + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 4096, 4096, security);
        Process? child = null;
        InputAgent? agent = null;
        try
        {
            var info = new ProcessStartInfo(brokerPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = installRoot,
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"{pipeName} {Environment.ProcessId} {(host ? "host" : "guest")} {(right ? "right" : "left")}"
            };
            child = Process.Start(info) ?? throw new InvalidOperationException("未启动高完整性输入代理。");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            await pipe.WaitForConnectionAsync(deadline.Token).ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != child.Id)
                throw new UnauthorizedAccessException("输入代理进程身份不匹配。");
            agent = new InputAgent(child, pipe);
            await agent.WaitForStartAsync(deadline.Token).ConfigureAwait(false);
            return agent;
        }
        catch
        {
            if (agent is not null)
                await agent.DisposeAsync().ConfigureAwait(false);
            else
            {
                pipe.Dispose();
                child?.Dispose();
            }
            throw;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcess);

    public ChannelReader<AgentPacket> Incoming => incoming.Reader;
    internal Task<Exception> Failure => failed.Task;

    private async Task WaitForStartAsync(CancellationToken token)
    {
        if (!await started.Task.WaitAsync(token).ConfigureAwait(false))
            Console.Error.WriteLine("无法注册全局取回快捷键 Ctrl+Alt+F12，原生键盘钩子仍会识别该键组合。");
    }

    public async ValueTask<bool> CommandAsync(AgentOp operation, int argument, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(450));
        var pending = replies.Begin();
        try
        {
            await WriteAsync(new AgentPacket(operation, new InputEvent(0, argument, 0, 0, pending.Id, 0)),
                deadline.Token).ConfigureAwait(false);
            return await pending.Result.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        finally { replies.End(pending.Id); }
    }

    public async ValueTask InjectAsync(InputEvent input, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(450));
        await WriteAsync(new AgentPacket(AgentOp.Inject, input), deadline.Token).ConfigureAwait(false);
    }

    private async ValueTask WriteAsync(AgentPacket packet, CancellationToken token)
    {
        if (failed.Task.IsCompletedSuccessfully)
            throw new IOException("本机输入代理连接已关闭。", failed.Task.Result);
        token.ThrowIfCancellationRequested();
        try { await commands.WriteAsync(packet.Encode(), token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // A cancelled write may have sent a partial frame. Never reuse that pipe.
            var failure = new IOException("无法完整写入本机输入代理命令。", error);
            Fail(failure);
            throw failure;
        }
    }

    private async Task PumpAsync()
    {
        var buffer = new byte[AgentPacket.Length];
        try
        {
            while (!closing.IsCancellationRequested)
            {
                await events.ReadExactlyAsync(buffer, closing.Token).ConfigureAwait(false);
                var packet = AgentPacket.Decode(buffer);
                switch (packet.Operation)
                {
                    case AgentOp.Started when packet.Event.A is 0 or 1 && started.TrySetResult(packet.Event.A == 1):
                        break;
                    case AgentOp.Result when started.Task.IsCompletedSuccessfully:
                        replies.Receive(packet.Event.Sequence, packet.Event.A);
                        break;
                    case AgentOp.Event or AgentOp.Fault when started.Task.IsCompletedSuccessfully:
                        if (!incoming.Writer.TryWrite(packet))
                            throw new IOException("原生输入代理的事件队列已满。");
                        break;
                    default:
                        throw new IOException("原生输入代理返回了意外消息。");
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            Fail(error);
        }
    }

    private void Fail(Exception error)
    {
        if (!failed.TrySetResult(error)) return;
        // Closing the command pipe revokes control even before the network session unwinds.
        try { commands.Dispose(); }
        catch (IOException) { }
        incoming.Writer.TryComplete(error);
        if (!started.Task.IsCompleted) started.TrySetException(error);
        replies.Fail(error);
    }

    public async ValueTask DisposeAsync()
    {
        // Closing the command pipe tells the child to release all input and exit.
        commands.Dispose();
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await child.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { /* The independent native input lease still expires. */ }
        catch (System.ComponentModel.Win32Exception) { /* Closing the channel already revokes authorization. */ }
        await closing.CancelAsync().ConfigureAwait(false);
        events.Dispose();
        await read.ConfigureAwait(false);
        closing.Dispose();
        child.Dispose();
    }

    internal static int RunChild(bool host, bool right)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
            return 2;
        using var pipeIn = Console.OpenStandardInput();
        using var pipeOut = Console.OpenStandardOutput();
        using var native = new NativeInput(host, right);
        using var stopped = new CancellationTokenSource();
        var writerLock = new object();

        void Send(AgentPacket packet)
        {
            lock (writerLock)
                pipeOut.Write(packet.Encode());
        }

        Send(new AgentPacket(AgentOp.Started, new InputEvent(0, native.HotkeyAvailable ? 1 : 0, 0, 0, 0, 0)));
        var pump = new Thread(() =>
        {
            try
            {
                InputEvent? motion = null;
                while (!stopped.IsCancellationRequested)
                {
                    native.Wait(motion.HasValue ? 4u : 20u);
                    var fault = native.TakeFault(out var faultTick);
                    if (fault != 0)
                    {
                        motion = null;
                        Send(new AgentPacket(AgentOp.Fault, new InputEvent(0, fault, 0, 0, 0, faultTick)));
                    }
                    while (native.TryRead(out var input))
                    {
                        if (input.Kind == InputKind.Motion)
                        {
                            var previous = motion;
                            motion = previous is { } move
                                ? move with { A = AddDelta(move.A, input.A), B = AddDelta(move.B, input.B) }
                                : input;
                            continue;
                        }
                        if (motion is { } before)
                            Send(new AgentPacket(AgentOp.Event, before));
                        motion = null;
                        Send(new AgentPacket(AgentOp.Event, input));
                    }
                    if (motion is { } remaining && Stopwatch.GetElapsedTime(remaining.Captured) >= TimeSpan.FromMilliseconds(4))
                    {
                        Send(new AgentPacket(AgentOp.Event, remaining));
                        motion = null;
                    }
                }
            }
            catch (IOException) { native.Release(); }
        }) { IsBackground = true };
        pump.Start();
        try
        {
            var buffer = new byte[AgentPacket.Length];
            while (true)
            {
                pipeIn.ReadExactly(buffer);
                var packet = AgentPacket.Decode(buffer);
                var input = packet.Event;
                if (packet.Operation == AgentOp.Inject)
                {
                    if (!native.AcceptInjection(input))
                    {
                        native.Release();
                        Send(new AgentPacket(AgentOp.Fault, new InputEvent(0, 7, 0, 0, 0, 0)));
                    }
                    continue;
                }
                bool okay;
                switch (packet.Operation)
                {
                    case AgentOp.Prepare:
                        okay = native.CanPrepare();
                        break;
                    case AgentOp.Activate:
                        okay = native.TryActivate(input.A);
                        break;
                    case AgentOp.Renew:
                        okay = native.TryRenew();
                        break;
                    case AgentOp.Release:
                        okay = native.Release(input.A);
                        break;
                    default:
                        return 2;
                }
                Send(new AgentPacket(AgentOp.Result, input with { A = okay ? 1 : 0 }));
            }
        }
        catch (IOException) { return 0; }
        finally
        {
            stopped.Cancel();
            native.Release();
            pump.Join(150);
        }
    }

    private static int AddDelta(int first, int second) => Math.Clamp(first + second, -65535, 65535);
}

internal sealed class AgentReplies
{
    internal sealed record Pending(ulong Id, TaskCompletionSource<bool> Result);

    private readonly object gate = new();
    private ulong issued;
    private Pending? current;
    private Exception? failure;

    internal Pending Begin()
    {
        lock (gate)
        {
            if (failure is not null) throw new IOException("本机输入代理连接已关闭。", failure);
            if (current is not null) throw new InvalidOperationException("同一输入代理已有待回复命令。");
            return current = new Pending(checked(++issued), new(TaskCreationOptions.RunContinuationsAsynchronously));
        }
    }

    internal void Receive(ulong id, int status)
    {
        lock (gate)
        {
            if (id == 0 || id > issued || status is not (0 or 1))
                throw new IOException("本机输入代理返回了无效的命令回复。");
            if (current?.Id == id) current.Result.TrySetResult(status == 1);
        }
    }

    internal void End(ulong id)
    {
        lock (gate)
            if (current?.Id == id) current = null;
    }

    internal void Fail(Exception error)
    {
        lock (gate)
        {
            failure = error;
            current?.Result.TrySetException(new IOException("本机输入代理连接已关闭。", error));
        }
    }
}

internal enum AgentOp : int { Started = 1, Result, Event, Fault, Activate, Renew, Release, Inject, Prepare }

internal readonly record struct AgentPacket(AgentOp Operation, InputEvent Event)
{
    internal const int Length = 40;

    internal byte[] Encode()
    {
        var data = new byte[Length];
        BinaryPrimitives.WriteInt32LittleEndian(data, (int)Operation);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), (int)Event.Kind);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), Event.A);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), Event.B);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), Event.C);
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(24), Event.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(32), Event.Captured);
        return data;
    }

    internal static AgentPacket Decode(ReadOnlySpan<byte> data) => new(
        (AgentOp)BinaryPrimitives.ReadInt32LittleEndian(data),
        new InputEvent((InputKind)BinaryPrimitives.ReadInt32LittleEndian(data[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[8..]), BinaryPrimitives.ReadInt32LittleEndian(data[12..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[16..]), BinaryPrimitives.ReadUInt64LittleEndian(data[24..]),
            BinaryPrimitives.ReadInt64LittleEndian(data[32..])));
}
