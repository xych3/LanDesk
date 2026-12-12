using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace LanDesk;

internal enum InputPrivilegeMode { ElevatedUac, Standard }

internal enum EdgeDirection : byte
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3
}

[Flags]
internal enum EdgeMask : int
{
    None = 0,
    Left = 1 << 0,
    Right = 1 << 1,
    Top = 1 << 2,
    Bottom = 1 << 3
}

internal static class EdgeDirectionExtensions
{
    internal static EdgeDirection Opposite(this EdgeDirection dir) => (EdgeDirection)(((int)dir & 3) ^ 1);
    internal static EdgeMask ToMask(this EdgeDirection dir) => (EdgeMask)(1 << ((int)dir & 3));
}

internal readonly record struct InputLiveConfig(
    int NeighborMask,
    bool LockLocal,
    int EdgeDelayMs,
    int CornerDeadzoneDip,
    int MouseSensitivity,
    int RecoveryHotkey);

internal interface IInputEndpoint
{
    ChannelReader<AgentPacket> Incoming { get; }
    ValueTask<bool> CommandAsync(AgentOp operation, int argument, CancellationToken token);
    ValueTask<bool> ConfigureAsync(InputLiveConfig config, CancellationToken token);
    ValueTask InjectAsync(InputEvent input, CancellationToken token);
}

// Symmetric peer input broker client. Serializes commands cleanly across up to 11 peer connections.
internal sealed class InputAgent : IInputEndpoint, IAsyncDisposable
{
    private readonly Process? child;
    private readonly Stream commands;
    private readonly Stream events;
    private readonly CancellationTokenSource closing = new();
    private readonly Channel<AgentPacket> incoming = Channel.CreateBounded<AgentPacket>(
        new BoundedChannelOptions(1024) { SingleWriter = true, SingleReader = false });
    private readonly TaskCompletionSource<bool> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AgentReplies replies = new();
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly SemaphoreSlim commandGate = new(1, 1);
    private readonly Task read;

    private InputAgent(Process? child, Stream protectedPipe, InputPrivilegeMode privilegeMode, string? notice)
    {
        this.child = child;
        commands = protectedPipe;
        events = protectedPipe;
        PrivilegeMode = privilegeMode;
        Notice = notice;
        read = PumpAsync();
    }

    internal static int PackCaptureActivate(EdgeDirection exitDir, int pos) =>
        (1 << 20) | (((int)exitDir & 3) << 16) | (Math.Clamp(pos, 0, 65535) & 0xFFFF);

    internal static int PackInjectActivate(EdgeDirection entryDir, int pos, int exitMask) =>
        (2 << 20) | ((exitMask & 15) << 24) | (((int)entryDir & 3) << 16) | (Math.Clamp(pos, 0, 65535) & 0xFFFF);

    internal static int PackRelease(EdgeDirection dir, int pos) =>
        pos < 0 ? -1 : (((int)dir & 3) << 16) | (Math.Clamp(pos, 0, 65535) & 0xFFFF);

    internal static string BrokerPath => Path.Combine(AppContext.BaseDirectory, "LanDeskInputBroker.exe");

    internal static async Task<InputAgent> StartAsync(string permissionMode,
        InputLiveConfig initialConfig, bool requireElevated, CancellationToken token)
    {
        var strict = requireElevated;
        var mask = initialConfig.NeighborMask & 15;
        InputAgent agent;
        if (permissionMode == "standard" && !strict)
        {
            agent = await StartStandardAsync(mask, "以用户身份运行", token).ConfigureAwait(false);
        }
        else
        {
            try
            {
                agent = await StartViaUacAsync(mask, token).ConfigureAwait(false);
            }
            catch (Exception error) when (!strict && !token.IsCancellationRequested &&
                error is System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException or InvalidOperationException or OperationCanceledException)
            {
                const string detail = "以用户身份运行";
                agent = await StartStandardAsync(mask, detail, token).ConfigureAwait(false);
            }
        }
        try
        {
            if (!await agent.ConfigureAsync(initialConfig, token).ConfigureAwait(false))
                throw new IOException("无法应用输入代理配置。");
            return agent;
        }
        catch
        {
            await agent.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<InputAgent> StartViaUacAsync(int initialMask, CancellationToken token)
    {
        var brokerPath = BrokerPath;
        if (!File.Exists(brokerPath) || new Uri(brokerPath).IsUnc)
            throw new InvalidOperationException("管理员输入代理需要本地文件。");
        var pipeName = "LanDesk.Input." + Guid.NewGuid().ToString("N");
        var pipe = CreatePrivatePipe(pipeName);
        Process? child = null;
        InputAgent? agent = null;
        try
        {
            var info = new ProcessStartInfo(brokerPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"{pipeName} {Environment.ProcessId} peer {initialMask & 15}"
            };
            child = Process.Start(info) ?? throw new InvalidOperationException("未启动高完整性输入代理。");
            return await ConnectBrokerAsync(child, pipe, InputPrivilegeMode.ElevatedUac, null, token).ConfigureAwait(false);
        }
        catch
        {
            if (agent is not null) await agent.DisposeAsync().ConfigureAwait(false);
            else { pipe.Dispose(); child?.Dispose(); }
            throw;
        }
    }

    internal static async Task<InputAgent> StartStandardAsync(int initialMask, string? notice, CancellationToken token)
    {
        var brokerPath = BrokerPath;
        if (!File.Exists(brokerPath))
            throw new FileNotFoundException("未找到本机输入代理程序 LanDeskInputBroker.exe。", brokerPath);
        var pipeName = "LanDesk.Input." + Guid.NewGuid().ToString("N");
        var pipe = CreatePrivatePipe(pipeName);
        Process? child = null;
        try
        {
            var info = new ProcessStartInfo(brokerPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(brokerPath)!,
                Arguments = $"{pipeName} {Environment.ProcessId} peer {initialMask & 15} --standard"
            };
            child = Process.Start(info) ?? throw new InvalidOperationException("未能启动本机输入代理。");
            return await ConnectBrokerAsync(child, pipe, InputPrivilegeMode.Standard, notice, token).ConfigureAwait(false);
        }
        catch
        {
            pipe.Dispose();
            child?.Dispose();
            throw;
        }
    }

    private static async Task<InputAgent> ConnectBrokerAsync(Process child, NamedPipeServerStream pipe,
        InputPrivilegeMode mode, string? notice, CancellationToken token)
    {
        InputAgent? agent = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var exitMonitor = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var connection = pipe.WaitForConnectionAsync(deadline.Token);
        var exited = WatchExitSafelyAsync(child, exitMonitor.Token);
        try
        {
            if (await Task.WhenAny(connection, exited).ConfigureAwait(false) == exited)
            {
                var exitCode = await exited.ConfigureAwait(false);
                if (exitCode is { } code)
                {
                    throw code == 3
                        ? new UnauthorizedAccessException("输入代理拒绝了当前用户或桌面会话（跨管理员账户不匹配）。")
                        : new IOException($"输入代理在连接前已退出（代码 {code}）。");
                }
            }
            await connection.ConfigureAwait(false);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != child.Id)
                throw new UnauthorizedAccessException("输入代理进程身份不匹配。");
            agent = new InputAgent(child, pipe, mode, notice);
            agent.HasRegisteredRecoveryHotkey = await agent.started.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            return agent;
        }
        catch
        {
            if (agent is not null) await agent.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            exitMonitor.Cancel();
            try { await exited.ConfigureAwait(false); }
            catch { }
            if (!connection.IsCompleted)
            {
                deadline.Cancel();
                try { await connection.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private static async Task<int?> WatchExitSafelyAsync(Process process, CancellationToken token)
    {
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (Exception error) when (error is OperationCanceledException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            return null;
        }
    }

    private static NamedPipeServerStream CreatePrivatePipe(string pipeName)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 8192, 8192, security);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcess);

    public ChannelReader<AgentPacket> Incoming => incoming.Reader;
    internal Task<Exception> Failure => failed.Task;
    internal InputPrivilegeMode PrivilegeMode { get; }
    internal bool IsElevated => PrivilegeMode != InputPrivilegeMode.Standard;
    internal string? Notice { get; }
    internal bool HasRegisteredRecoveryHotkey { get; private set; }

    public async ValueTask<bool> CommandAsync(AgentOp operation, int argument, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
        await commandGate.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            var pending = replies.Begin();
            try
            {
                await WriteAsync(new AgentPacket(operation, new InputEvent(0, argument, 0, 0, pending.Id, 0)),
                    deadline.Token).ConfigureAwait(false);
                return (await pending.Result.Task.WaitAsync(deadline.Token).ConfigureAwait(false)).Status == 1;
            }
            finally { replies.End(pending.Id); }
        }
        finally { commandGate.Release(); }
    }

    public async ValueTask<bool> ConfigureAsync(InputLiveConfig config, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
        await commandGate.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            var pending = replies.Begin();
            try
            {
                var a = (config.NeighborMask & 15) |
                        (config.LockLocal ? 16 : 0) |
                        ((Math.Clamp(config.RecoveryHotkey, 0, 3) & 7) << 5);
                var b = (Math.Clamp(config.EdgeDelayMs, 0, 500) & 0xFFFF) |
                        ((Math.Clamp(config.CornerDeadzoneDip, 0, 160) & 0xFFFF) << 16);
                var c = Math.Clamp(config.MouseSensitivity, 25, 300);
                await WriteAsync(new AgentPacket(AgentOp.Configure, new InputEvent(0, a, b, c, pending.Id, 0)),
                    deadline.Token).ConfigureAwait(false);
                var reply = await pending.Result.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                HasRegisteredRecoveryHotkey = reply.Extra == 1;
                return reply.Status == 1;
            }
            finally { replies.End(pending.Id); }
        }
        finally { commandGate.Release(); }
    }

    public async ValueTask InjectAsync(InputEvent input, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1200));
        await WriteAsync(new AgentPacket(AgentOp.Inject, input), deadline.Token).ConfigureAwait(false);
    }

    private async ValueTask WriteAsync(AgentPacket packet, CancellationToken token)
    {
        if (failed.Task.IsCompletedSuccessfully)
            throw new IOException("本机输入代理连接已关闭。", failed.Task.Result);
        token.ThrowIfCancellationRequested();
        await writeGate.WaitAsync(token).ConfigureAwait(false);
        try { await commands.WriteAsync(packet.Encode(), token).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException)
        {
            var failure = new IOException("无法完整写入本机输入代理命令。", error);
            Fail(failure);
            throw failure;
        }
        finally { writeGate.Release(); }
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
                        replies.Receive(packet.Event.Sequence, packet.Event.A, packet.Event.B);
                        break;
                    case AgentOp.Event or AgentOp.Fault when started.Task.IsCompletedSuccessfully:
                        if (!incoming.Writer.TryWrite(packet))
                        {
                            // Never fatally crash broker on momentary burst; drop oldest motion if full
                            if (packet.Operation == AgentOp.Event && packet.Event.Kind == InputKind.Motion)
                                break;
                            await incoming.Writer.WriteAsync(packet, closing.Token).ConfigureAwait(false);
                        }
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
        try { commands.Dispose(); }
        catch (IOException) { }
        incoming.Writer.TryComplete(error);
        if (!started.Task.IsCompleted) started.TrySetException(error);
        replies.Fail(error);
    }

    public async ValueTask DisposeAsync()
    {
        commands.Dispose();
        if (child is not null)
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await child.WaitForExitAsync(wait.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        await closing.CancelAsync().ConfigureAwait(false);
        events.Dispose();
        await read.ConfigureAwait(false);
        closing.Dispose();
        writeGate.Dispose();
        commandGate.Dispose();
        child?.Dispose();
    }
}

internal sealed class AgentReplies
{
    internal readonly record struct Reply(int Status, int Extra);
    internal sealed record Pending(ulong Id, TaskCompletionSource<Reply> Result);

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

    internal void Receive(ulong id, int status, int extra)
    {
        lock (gate)
        {
            if (id == 0 || id > issued || status is not (0 or 1))
                throw new IOException("本机输入代理返回了无效的命令回复。");
            if (current?.Id == id) current.Result.TrySetResult(new Reply(status, extra));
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

internal enum AgentOp : int { Started = 1, Result, Event, Fault, Activate, Renew, Release, Inject, Prepare, Configure }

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
