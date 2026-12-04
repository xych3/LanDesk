using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Channels;
using LanDesk.Core.Protocol;
using LanDesk;

const int Port = 44821;
if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
{
    Console.Error.WriteLine("LanDesk 需要 Windows x64。");
    return 2;
}
using var windowsUser = WindowsIdentity.GetCurrent();
if (new WindowsPrincipal(windowsUser).IsInRole(WindowsBuiltInRole.Administrator))
{
    Console.Error.WriteLine("请从普通权限终端运行 LanDesk。");
    return 2;
}
if (args is ["input-agent", "host" or "guest", "right" or "left"])
{
    try { return InputAgent.RunChild(args[1] == "host", args[2] == "right"); }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

Console.OutputEncoding = new UTF8Encoding(false);
using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

try
{
    if (args.Length == 0)
    {
        Console.Write("选择 1 主机或 2 副机，再按回车。");
        var role = Console.ReadLine() switch
        {
            "1" => "host",
            "2" => "guest",
            _ => throw new ArgumentException("请输入 1 或 2。")
        };
        Console.Write("输入主机局域网 IPv4，再按回车。");
        var ip = Console.ReadLine()?.Trim() ?? "";
        Console.Write("按回车沿用配对，或输入 P 强制重新配对。");
        var force = string.Equals(Console.ReadLine()?.Trim(), "P", StringComparison.OrdinalIgnoreCase);
        args = force ? [role, ip, "--pair"] : [role, ip];
    }
    if (args.Length < 2 || args[0] is not ("host" or "guest") ||
        args.Skip(2).Any(value => value is not ("--pair" or "--left" or "--admin-input")))
    {
        Console.WriteLine("LanDesk host <本机局域网 IPv4> [--pair] [--left] [--admin-input]");
        Console.WriteLine("LanDesk guest <主机局域网 IPv4> [--pair] [--left] [--admin-input]");
        return 2;
    }
    var host = args[0] == "host";
    var address = ParseAddress(args[1]);
    var pair = args.Contains("--pair");
    var useGrantedInput = args.Contains("--admin-input");
    using var identity = new Identity(host);
    Console.WriteLine("LanDesk。按 Ctrl+Alt+F12 取回控制，终端 Ctrl+C 退出。");
    Console.WriteLine($"本机证书 SHA-256 {Convert.ToHexString(identity.Fingerprint)}");
    var right = !args.Contains("--left");
    await using var grantedAgent = useGrantedInput
        ? await InputAgent.StartGrantedAsync(host, right, shutdown.Token)
        : null;
    if (grantedAgent is not null)
        Console.WriteLine("本会话已授权管理员窗口输入。退出 LanDesk 即撤销授权。");
    using var network = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
    var session = host
        ? HostAsync(address, identity, pair, right, grantedAgent, network.Token)
        : GuestAsync(address, identity, pair, right, grantedAgent, network.Token);
    if (grantedAgent is not null)
    {
        await Task.WhenAny(session, grantedAgent.Failure);
        if (grantedAgent.Failure.IsCompletedSuccessfully && !shutdown.IsCancellationRequested)
        {
            await network.CancelAsync();
            try { await session; }
            catch (Exception error) when (IsConnectionFailure(error)) { }
            throw new InvalidOperationException("高完整性输入代理已断开，已停止远控。请重新启动并在本机授权。",
                await grantedAgent.Failure);
        }
    }
    await session;
    return 0;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { return 0; }
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

async Task HostAsync(IPAddress bind, Identity identity, bool pair, bool right, InputAgent? grantedAgent,
    CancellationToken token)
{
    if (!NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
        adapter.OperationalStatus == OperationalStatus.Up &&
        adapter.GetIPProperties().UnicastAddresses.Any(item => item.Address.Equals(bind))))
        throw new InvalidOperationException("该地址不属于主机的活动接口。");
    var pin = pair ? null : identity.LoadPin();
    using var listener = new TcpListener(bind, Port);
    listener.Start(backlog: 4);
    Console.WriteLine($"主机监听 {bind}:{Port}");
    if (pin is null)
        pin = await AcceptPairingAsync(listener, identity, right, grantedAgent, token);

    var activeSession = 0;
    Console.WriteLine("等待已配对副机。");
    await BoundedListener.RunAsync(listener, async (accepted, connectionToken) =>
    {
        try
        {
            using var secured = await PinnedTls.AcceptAsync(accepted.GetStream(), identity.Certificate, pin,
                connectionToken);
            var control = await HelloAsync(secured, true, right, connectionToken);
            if (Interlocked.CompareExchange(ref activeSession, 1, 0) != 0) return;
            try
            {
                await OperateAsync(control.Channel, identity, true, right, grantedAgent, connectionToken);
            }
            finally { Volatile.Write(ref activeSession, 0); }
        }
        catch (Exception error) when (IsConnectionFailure(error) && !connectionToken.IsCancellationRequested)
        {
            Console.WriteLine($"连接结束。{Describe(error)}");
        }
    }, token);
}

async Task<byte[]> AcceptPairingAsync(TcpListener listener, Identity identity, bool right,
    InputAgent? grantedAgent, CancellationToken token)
{
    var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    Console.WriteLine($"请输入一次性配对码 {code}，有效期 5 分钟。");
    using var window = CancellationTokenSource.CreateLinkedTokenSource(token);
    window.CancelAfter(TimeSpan.FromMinutes(5));
    byte[]? winner = null;
    var pairingGate = new object();
    var attempts = 0;
    var activeAttempts = 0;
    await BoundedListener.RunAsync(listener, async (accepted, pairingToken) =>
    {
        var spent = false;
        bool ReserveAttempt()
        {
            lock (pairingGate)
            {
                if (attempts == 3 || winner is not null || pairingToken.IsCancellationRequested) return false;
                attempts++;
                activeAttempts++;
                return spent = true;
            }
        }
        try
        {
            var candidate = await Pairing.ExchangeAsync(accepted.GetStream(), true, identity.Fingerprint, code,
                pairingToken, ReserveAttempt);
            using var secured = await PinnedTls.AcceptAsync(accepted.GetStream(), identity.Certificate, candidate,
                pairingToken);
            var control = await HelloAsync(secured, true, right, pairingToken);
            lock (pairingGate)
            {
                if (winner is not null || pairingToken.IsCancellationRequested) return;
                identity.SavePin(candidate);
                winner = candidate;
            }
            await window.CancelAsync();
            Console.WriteLine($"配对完成，副机证书 SHA-256 {Convert.ToHexString(candidate)}");
            await OperateAsync(control.Channel, identity, true, right, grantedAgent, token);
        }
        catch (Exception error) when (IsConnectionFailure(error) && !token.IsCancellationRequested)
        {
            if (spent && (!pairingToken.IsCancellationRequested || ReferenceEquals(winner, null)))
                Console.WriteLine($"配对或输入会话结束。{Describe(error)}");
        }
        finally
        {
            if (spent)
            {
                bool exhausted;
                lock (pairingGate) exhausted = --activeAttempts == 0 && attempts == 3 && winner is null;
                if (exhausted) await window.CancelAsync();
            }
        }
    }, window.Token);
    token.ThrowIfCancellationRequested();
    return winner ?? throw new AuthenticationException(attempts == 3
        ? "配对尝试次数已用完。请重新开启配对窗口。"
        : "5 分钟配对窗口已关闭。请重新开启配对窗口。");
}

async Task GuestAsync(IPAddress host, Identity identity, bool pair,
    bool localRight, InputAgent? grantedAgent, CancellationToken token)
{
    var pin = pair ? null : identity.LoadPin();
    if (pin is null)
    {
        var code = ReadCode();
        Console.WriteLine($"正在连接主机 {host}:{Port}。");
        using var accepted = await ConnectAsync(host, token);
        var candidate = await DuringAsync("SPAKE2+ 配对确认", () =>
            Pairing.ExchangeAsync(accepted.GetStream(), false, identity.Fingerprint, code, token), token);
        using var secured = await DuringAsync("TLS 设备证书验证", () =>
            PinnedTls.ConnectAsync(accepted.GetStream(), identity.Certificate, candidate, token), token);
        var control = await DuringAsync("控制协议握手", () => HelloAsync(secured, false, false, token), token);
        identity.SavePin(candidate);
        pin = candidate;
        Console.WriteLine($"配对完成，主机证书 SHA-256 {Convert.ToHexString(pin)}");
        try { await RunGuestSessionAsync(control, identity, localRight, grantedAgent, token); }
        catch (Exception error) when (IsConnectionFailure(error) && !token.IsCancellationRequested)
        {
            Console.WriteLine($"连接结束。{error.Message}");
        }
    }

    var backoff = 250;
    while (!token.IsCancellationRequested)
    {
        try
        {
            Console.WriteLine($"连接主机 {host}:{Port}");
            using var connection = await ConnectAsync(host, token);
            using var secured = await PinnedTls.ConnectAsync(connection.GetStream(), identity.Certificate, pin, token);
            var control = await HelloAsync(secured, false, false, token);
            backoff = 250;
            await RunGuestSessionAsync(control, identity, localRight, grantedAgent, token);
        }
        catch (Exception error) when (IsConnectionFailure(error) && !token.IsCancellationRequested)
        {
            Console.WriteLine($"当前未连接。{error.Message}");
        }
        await Task.Delay(backoff + Random.Shared.Next(0, 125), token);
        backoff = Math.Min(8000, backoff * 2);
    }
}

static async Task<TcpClient> ConnectAsync(IPAddress address, CancellationToken token)
{
    var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
    deadline.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
        await tcp.ConnectAsync(address, Port, deadline.Token);
        return tcp;
    }
    catch (OperationCanceledException) when (!token.IsCancellationRequested)
    {
        tcp.Dispose();
        throw new IOException($"TCP 连接 {address}:{Port} 超过 5 秒。请确认本轮主机窗口和热点防火墙规则。");
    }
    catch
    {
        tcp.Dispose();
        throw;
    }
}

static async Task<(ControlChannel Channel, bool Right)> HelloAsync(SslStream secured, bool host, bool right,
    CancellationToken token)
{
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
    deadline.CancelAfter(TimeSpan.FromSeconds(5));
    var channel = new ControlChannel(secured);
    var hello = new byte[] { host ? (byte)1 : (byte)2, right ? (byte)1 : (byte)0 };
    await channel.WriteAsync(ControlMessage.Hello, hello, deadline.Token);
    var peer = await channel.ReadAsync(deadline.Token);
    if (peer is not { Message: ControlMessage.Hello, Payload.Length: 2 } ||
        peer.Value.Payload.Span[0] != (host ? 2 : 1) || peer.Value.Payload.Span[1] > 1)
        throw new AuthenticationException("设备角色或控制协议不匹配。");
    return (channel, host ? right : peer.Value.Payload.Span[1] == 1);
}

static Task RunGuestSessionAsync((ControlChannel Channel, bool Right) control, Identity identity,
    bool localRight, InputAgent? grantedAgent, CancellationToken token)
{
    if (grantedAgent is not null && localRight != control.Right)
        throw new InvalidOperationException("管理员窗口测试的屏幕方向必须两端一致。副屏在左侧时，两端都加 --left。");
    return OperateAsync(control.Channel, identity, false, control.Right, grantedAgent, token);
}

static async Task OperateAsync(ControlChannel channel, Identity identity, bool host, bool right,
    InputAgent? grantedAgent, CancellationToken token)
{
    await using var ordinaryAgent = grantedAgent is null ? await InputAgent.StartAsync(host, right, token) : null;
    var agent = grantedAgent ?? ordinaryAgent!;
    while (agent.Incoming.TryRead(out _)) { } // Do not replay edge alerts from a disconnected session.
    var ready = new byte[] { host ? (byte)1 : (byte)2 };
    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
    {
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await channel.WriteAsync(ControlMessage.Hello, ready, deadline.Token);
        var remote = await channel.ReadAsync(deadline.Token);
        if (remote is not { Message: ControlMessage.Hello, Payload.Length: 1 } ||
            remote.Value.Payload.Span[0] != (host ? 2 : 1))
            throw new IOException("另一端的输入代理未就绪。");
    }
    Console.WriteLine($"两端输入代理就绪。副屏位于主屏{(right ? "右侧" : "左侧")}。");
    try { await new ControlSession(channel, agent, identity.WriteMeasurement, host).RunAsync(token); }
    finally { Console.WriteLine("本轮远控已结束。"); }
}

static IPAddress ParseAddress(string text) =>
    IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork &&
        !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.Broadcast) && (ip.GetAddressBytes()[0] < 224)
            ? ip : throw new ArgumentException("请填写点分十进制 IPv4 地址。");

static bool IsConnectionFailure(Exception error) =>
    error is IOException or SocketException or AuthenticationException or OperationCanceledException or ChannelClosedException;

static async Task<T> DuringAsync<T>(string stage, Func<Task<T>> run, CancellationToken token)
{
    try { return await run(); }
    catch (Exception error) when (IsConnectionFailure(error) && !token.IsCancellationRequested)
    {
        throw new IOException($"{stage}未完成。{Describe(error)}", error);
    }
}

static string Describe(Exception error) => error is OperationCanceledException
    ? "本阶段等待超时。"
    : error.GetBaseException().Message;

static string ReadCode()
{
    Console.Write("输入主机显示的八位配对码后回车。");
    Span<char> digits = stackalloc char[8];
    var length = 0;
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter && length == digits.Length)
        {
            Console.WriteLine();
            return new string(digits);
        }
        if (key.Key == ConsoleKey.Escape)
            throw new InvalidOperationException("已取消首次配对。");
        if (key.Key == ConsoleKey.Backspace && length != 0)
        {
            --length;
            Console.Write("\b \b");
        }
        if (length < digits.Length && key.KeyChar is >= '0' and <= '9')
        {
            digits[length++] = key.KeyChar;
            Console.Write('*');
        }
    }
}
