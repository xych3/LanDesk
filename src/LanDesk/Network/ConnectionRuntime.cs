using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using LanDesk.Protocol;
using Microsoft.Win32;

namespace LanDesk;

internal enum ConnectionPhase { Idle, Authorizing, Waiting, Pairing, Connected, Reconnecting, Failed }

internal enum PeerLinkStatus { Offline, Connecting, Connected, Reconnecting, Failed }

internal sealed record PeerRuntimeInfo(
    string Pin,
    string Name,
    bool Connected,
    PeerLinkStatus LinkStatus,
    bool ActiveFocus,
    string? Endpoint,
    string StatusText, string? Quality = null);

internal sealed record ConnectionState(
    ConnectionPhase Phase,
    string Text,
    string? Code = null,
    string? Peer = null,
    string? PeerName = null,
    int ConnectedCount = 0,
    int TrustedCount = 0,
    IReadOnlyDictionary<string, PeerRuntimeInfo>? Peers = null,
    InputPrivilegeMode? PrivilegeMode = null,
    string? PrivilegeNotice = null,
    int PairingAttemptsLeft = 3,
    long? PairingExpiresTick = null);

internal sealed record LocalBinding(
    string Interface,
    string Description,
    IPAddress Address,
    IPAddress? Broadcast,
    IPAddress? Mask,
    bool IsHotspot,
    bool IsDirectEthernet,
    bool IsWiredEthernet,
    bool IsVirtual, bool IsWireless = false)
{
    public override string ToString() => IsDirectEthernet
        ? $"{Interface}（网线直连） · {Address}"
        : IsWiredEthernet
            ? $"{Interface}（有线网口） · {Address}"
            : IsHotspot
                ? $"{Interface}（移动热点） · {Address}"
                : $"{Interface} · {Address}";
}

internal sealed record MeshRequest(
    int Port,
    string DisplayName,
    string PermissionMode,
    bool RequireElevated,
    InputLiveConfig InitialInputConfig,
    DeviceTopology InitialTopology);

/// <summary>
/// Live control handle shared between DesktopShell UI and the decentralized 12-device MeshRuntime.
/// </summary>
internal sealed class LiveSessionHandle
{
    private volatile InputAgent? activeAgent;
    private volatile MeshCoordinator? coordinator;
    private volatile bool lockLocal;
    private volatile bool confirmedLockLocal;
    private volatile int currentNeighborMask;

    internal event Action<bool, bool>? LockConfirmed; // (lockLocal, succeeded)
    internal event Action<DeviceTopology>? TopologyChanged;
    internal event Action<string, string>? PeerEndpointLearned; // (pin, "ip:port")
    internal event Action<string, string>? PeerNameLearned;     // (pin, name)
    internal event Action<string, byte, long, long>? ClipboardLimitAlert; // (peerPin, kind, actualBytes, limitBytes)

    internal string? LocalPinHex => coordinator?.LocalPin;
    internal DeviceTopology? CurrentTopology => coordinator?.CurrentTopology;
    internal int LocalNeighborMask => coordinator?.AppliedNeighborMask ?? 0;
    internal bool ConfirmedLockLocal => confirmedLockLocal;
    internal bool LockLocal => lockLocal;

    internal void Attach(InputAgent agent, MeshCoordinator mesh, bool initialLock)
    {
        activeAgent = agent;
        coordinator = mesh;
        lockLocal = initialLock;
        confirmedLockLocal = initialLock;
    }

    internal void Detach()
    {
        coordinator = null;
        activeAgent = null;
    }

    internal void RaiseTopologyChanged(DeviceTopology topology) => TopologyChanged?.Invoke(topology);
    internal void RaisePeerEndpointLearned(string pin, string endpoint) => PeerEndpointLearned?.Invoke(pin, endpoint);
    internal void RaisePeerNameLearned(string pin, string name) => PeerNameLearned?.Invoke(pin, name);
    internal void RaiseClipboardLimitAlert(string pin, byte kind, long actual, long limit) =>
        ClipboardLimitAlert?.Invoke(pin, kind, actual, limit);

    internal async Task ApplyLiveConfigAsync(DesktopPreferences prefs, bool? overrideLock = null)
    {
        if (overrideLock is { } nextLock) lockLocal = nextLock;
        var mask = coordinator?.LocalNeighborMask ?? currentNeighborMask;
        currentNeighborMask = mask;
        var cfg = prefs.ToInputConfig(lockLocal, mask);
        if (lockLocal) coordinator?.ReleaseAllFocus();
        if (activeAgent is { } agent)
        {
            var ok = false;
            try { ok = await agent.ConfigureAsync(cfg, CancellationToken.None).ConfigureAwait(false); }
            catch { }
            if (ok) confirmedLockLocal = cfg.LockLocal;
            else lockLocal = confirmedLockLocal;
            LockConfirmed?.Invoke(confirmedLockLocal, ok);
        }
        else
        {
            confirmedLockLocal = lockLocal;
            LockConfirmed?.Invoke(confirmedLockLocal, true);
        }
    }

    internal void UpdateTopologyFromUi(DeviceTopology next, DesktopPreferences prefs)
    {
        coordinator?.SetLocalTopology(next, prefs);
    }

    internal void ReloadTrustedPeers() => coordinator?.ReloadTrustedPeers();

    internal Task RefreshLocalConnectionsAsync() =>
        coordinator is { } mesh ? mesh.RefreshLocalConnectionsAsync() : Task.CompletedTask;

    internal bool TryForgetPeer(string pinHex) => coordinator is { } mesh && mesh.ForgetPeer(pinHex);

    internal Task<(string Pin, string Name)> StartPairingOfferAsync(Action<ConnectionState> pairReport, CancellationToken token) =>
        coordinator is { } mesh
            ? mesh.AcceptPairingWindowAsync(pairReport, token)
            : throw new InvalidOperationException("请先启动设备互联网络后再进行配对。");

    internal Task<(string Pin, string Name)> JoinPairingAsync(IPAddress address, int port, string code,
        Action<ConnectionState> pairReport, CancellationToken token) =>
        coordinator is { } mesh
            ? mesh.JoinPairingAsync(address, port, code, pairReport, token)
            : throw new InvalidOperationException("请先启动设备互联网络后再进行配对。");
}

internal static class ConnectionRuntime
{
    internal const int Port = DesktopPreferences.DefaultPort;

    internal static bool IsApipa(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    internal static LocalBinding[] LocalBindings()
    {
        var list = new List<LocalBinding>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var desc = adapter.Description ?? "";
            var name = adapter.Name ?? "";
            var isHotspot = desc.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("本地连接*", StringComparison.OrdinalIgnoreCase) ||
                            name.StartsWith("Local Area Connection*", StringComparison.OrdinalIgnoreCase);
            var isVirtual = !isHotspot && (
                desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Docker", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("TAP-", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Clash", StringComparison.OrdinalIgnoreCase) ||
                desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase));
            var isEthernet = !isVirtual && !isHotspot && (
                adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or
                    NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT);

            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address))
                    continue;
                var bytes = unicast.Address.GetAddressBytes();
                var isApipa = bytes[0] == 169 && bytes[1] == 254;
                // Allow 169.254.x.x (APIPA) ONLY on physical Ethernet adapters for zero-router Direct Ethernet links!
                if (isApipa && !isEthernet) continue;

                IPAddress? bcast = null;
                if (unicast.IPv4Mask?.GetAddressBytes() is { Length: 4 } mask)
                {
                    var b = new byte[4];
                    for (var i = 0; i < 4; i++) b[i] = (byte)(bytes[i] | ~mask[i]);
                    bcast = new IPAddress(b);
                }
                list.Add(new LocalBinding(name, desc, unicast.Address, bcast, unicast.IPv4Mask,
                    isHotspot, IsDirectEthernet: isApipa && isEthernet, IsWiredEthernet: isEthernet && !isApipa, isVirtual, adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211));
            }
        }
        return list
            .DistinctBy(item => item.Address)
            .OrderBy(item => item.IsVirtual)
            .ThenByDescending(item => item.IsDirectEthernet)
            .ThenByDescending(item => item.IsWiredEthernet)
            .ThenByDescending(item => item.IsHotspot)
            .ThenBy(item => item.Interface, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static LocalBinding? FindBestBindingForTarget(IPAddress target)
    {
        if (target.AddressFamily != AddressFamily.InterNetwork) return null;
        var bindings = LocalBindings();
        if (IsApipa(target))
            return bindings.FirstOrDefault(b => b.IsDirectEthernet);
        var remoteBytes = target.GetAddressBytes();
        foreach (var b in bindings)
        {
            if (b.Mask is null) continue;
            var localBytes = b.Address.GetAddressBytes();
            var maskBytes = b.Mask.GetAddressBytes();
            var same = true;
            for (var i = 0; i < 4; i++)
            {
                if ((localBytes[i] & maskBytes[i]) != (remoteBytes[i] & maskBytes[i])) { same = false; break; }
            }
            if (same) return b;
        }
        return null;
    }

    internal static int EndpointPriority(IPAddress address)
    {
        if (IsApipa(address)) return 0; // Direct Ethernet cable (1 Gbps, <1ms, zero router)
        var binding = FindBestBindingForTarget(address);
        if (binding is { IsWiredEthernet: true }) return 1; // Wired LAN Ethernet
        if (binding is { IsHotspot: true }) return 2;       // Mobile Hotspot
        return 3;                                           // Wi-Fi / other
    }

    internal static TcpClient CreateTcpClientForTarget(IPAddress target)
    {
        TcpClient tcp;
        // Bind the physical Ethernet IPv4 explicitly for 169.254.x.x so Windows never routes out a virtual Wi-Fi Direct APIPA adapter!
        if (IsApipa(target) && FindBestBindingForTarget(target) is { } ethBinding)
            tcp = new TcpClient(new IPEndPoint(ethBinding.Address, 0));
        else
            tcp = new TcpClient(target.AddressFamily);
        ConfigureKeepAlive(tcp);
        return tcp;
    }

    internal static void ConfigureKeepAlive(TcpClient client)
    {
        client.NoDelay = true;
        try
        {
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
        }
        catch { }
    }

    internal static async Task RunMeshAsync(MeshRequest request, TransferOptions options, LiveSessionHandle live,
        Action<ConnectionState> report, CancellationToken token)
    {
        using var identity = new Identity();
        report(new(ConnectionPhase.Authorizing, request.PermissionMode == "uac"
            ? "正在申请管理员输入授权，请在本机确认 UAC…"
            : "正在初始化本机输入代理…"));

        await using var agent = await InputAgent.StartAsync(
            request.PermissionMode, request.InitialInputConfig, request.RequireElevated, token).ConfigureAwait(false);

        var baseNotify = report;
        Action<ConnectionState> enrichedReport = st =>
        {
            var next = st with { PrivilegeMode = agent.PrivilegeMode, PrivilegeNotice = agent.Notice };
            baseNotify(next);
        };

        await using var coordinator = new MeshCoordinator(identity, agent, request, options, live, enrichedReport);
        live.Attach(agent, coordinator, request.InitialInputConfig.LockLocal);
        try
        {
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(token);
            var meshWork = coordinator.RunAsync(scope.Token);
            await Task.WhenAny(meshWork, agent.Failure).ConfigureAwait(false);
            if (agent.Failure.IsCompletedSuccessfully && !token.IsCancellationRequested)
            {
                await scope.CancelAsync().ConfigureAwait(false);
                try { await meshWork.ConfigureAwait(false); }
                catch (Exception error) when (IsConnectionFailure(error)) { }
                throw new InvalidOperationException("本机输入代理已意外退出，请重新启动连接。", await agent.Failure);
            }
            await meshWork.ConfigureAwait(false);
        }
        finally
        {
            live.Detach();
        }
    }

    internal static bool IsConnectionFailure(Exception error) =>
        error is IOException or InvalidDataException or TimeoutException or SocketException or AuthenticationException or OperationCanceledException or System.Threading.Channels.ChannelClosedException;
}

/// <summary>
/// Decentralized peer-to-peer mesh coordinator supporting up to 12 devices (self + 11 simultaneous peers)
/// across Wi-Fi, Hotspot, Static LAN, and Direct Ethernet (APIPA 169.254.x.x).
/// </summary>
internal sealed class MeshCoordinator : IMeshFocusCallbacks, IAsyncDisposable
{
    private sealed class PeerConnectionState
    {
        internal required string Pin;
        internal required string Name;
        internal string? Endpoint;
        internal string? SavedDirect;
        internal string? SavedLan;
        internal Task? UpgradeTask;
        internal long NextUpgrade;
        internal string? LastQuality;
        internal IPEndPoint[]? DiscoveredEndpoints;
        internal long DiscoveredTick;
        internal long SessionToken;
        internal readonly ControlOwnership Ownership = new();
        internal volatile ControlSession? Control;
        internal bool Inbound;
        internal Task? DialTask;
        internal CancellationTokenSource? Cancel;
        internal int BackoffMs = 500;
        internal int ConsecutiveFailures;
        internal bool EverConnected;
        internal bool IsDirectEthernet;
        internal long ConnectedTick;
        internal long NextRetryTick;
        internal volatile bool Connecting;
        internal string Status = "等待连接";
    }

    private sealed class ActivePairingWindow
    {
        internal required string Code;
        internal required long ExpiresTick;
        internal required Action<ConnectionState> Report;
        internal required TaskCompletionSource<(string Pin, string Name)> Completion;
        internal required CancellationTokenSource Cancel;
        internal required CancellationToken Token;
        internal void Stop()
        {
            try { Cancel.Cancel(); }
            catch (ObjectDisposedException) { } // Completion may have already retired this window.
        }
        internal readonly object Gate = new();
        internal int Attempts;
        internal int FailedAttempts;
    }

    private readonly Identity identity;
    private readonly InputAgent agent;
    private readonly MeshRequest request;
    private readonly TransferOptions options;
    private readonly LiveSessionHandle live;
    private readonly Action<ConnectionState> report;
    private readonly DataAuthorizations authorizations = new();
    private readonly ConcurrentDictionary<string, PeerConnectionState> peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim wakeReconnect = new(0, 1);
    private readonly SemaphoreSlim maskGate = new(1, 1);
    private readonly object focusGate = new();
    private readonly object topoGate = new();

    private DeviceTopology topology;
    private string? activeFocusPeerPin;
    private long nextSessionToken;
    private volatile ActivePairingWindow? pairingWindow;
    private volatile int lastAppliedMask = -1;
    internal int AppliedNeighborMask => Math.Max(0, lastAppliedMask) & LocalNeighborMask;
    private int forceDiscoveryFlag;

    internal MeshCoordinator(Identity identity, InputAgent agent, MeshRequest request,
        TransferOptions options, LiveSessionHandle live, Action<ConnectionState> report)
    {
        this.identity = identity;
        this.agent = agent;
        this.request = request;
        this.options = options;
        this.live = live;
        this.report = report;
        LocalPin = identity.FingerprintHex;
        topology = request.InitialTopology;
        ReloadTrustedPeersInternal(notify: false);
    }

    public string LocalPin { get; }

    public DeviceTopology CurrentTopology
    {
        get { lock (topoGate) return topology; }
    }

    public int LocalNeighborMask
    {
        get
        {
            var online = GetOnlinePins();
            return CurrentTopology.ComputeNeighborMask(LocalPin, online);
        }
    }

    public int ComputeNeighborMaskForPeer(string peerPin)
    {
        var online = GetOnlinePins();
        online.Add(LocalPin);
        return CurrentTopology.ComputeNeighborMask(peerPin, online);
    }

    internal async Task RunAsync(CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Any, request.Port);
        listener.ExclusiveAddressUse = true;
        listener.Start(backlog: 16);

        using var discovery = LanDiscovery.StartResponder(
            request.Port,
            () => options.Desktop.EffectiveDisplayName,
            identity.Fingerprint,
            () => pairingWindow is not null,
            () => identity.LoadPeers(),
            () => options.Desktop.EnableLanDiscovery);

        void OnNetChange(object? s, EventArgs e) => SignalReconnectNow();
        void OnPowerChange(object? s, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) SignalReconnectNow();
        }
        NetworkChange.NetworkAddressChanged += OnNetChange;
        SystemEvents.PowerModeChanged += OnPowerChange;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        token = lifetime.Token;
        try
        {
            await RefreshAgentMaskAsync(token).ConfigureAwait(false);
            PublishSummary();

            var agentRouter = Task.Run(() => RouteLocalAgentEventsAsync(token), token);
            var connector = Task.Run(() => MaintainPeerConnectionsAsync(token), token);
            var acceptor = BoundedListener.RunEstablishedAsync(listener, AdmitIncomingAsync, token);

            await Task.WhenAny(acceptor, connector, agentRouter).ConfigureAwait(false);
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(acceptor, connector, agentRouter).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            foreach (var p in peers.Values)
                if (p.DialTask is { } dial)
                    try { await dial.ConfigureAwait(false); }
                    catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error)) { }
            foreach (var p in peers.Values)
                if (p.UpgradeTask is { } upgrade) await upgrade.ConfigureAwait(false);
            NetworkChange.NetworkAddressChanged -= OnNetChange;
            SystemEvents.PowerModeChanged -= OnPowerChange;
            var pw = Interlocked.Exchange(ref pairingWindow, null);
            pw?.Stop();
            foreach (var p in peers.Values)
            {
                try { p.Cancel?.Cancel(); } catch { }
            }
        }
    }

    internal void ReloadTrustedPeers()
    {
        ReloadTrustedPeersInternal(notify: true);
        SignalReconnectNow();
    }

    internal bool ForgetPeer(string pinHex)
    {
        try
        {
            var removed = identity.ForgetPeer(Convert.FromHexString(pinHex));
            if (removed)
            {
                ReloadTrustedPeersInternal(notify: true);
            }
            return removed;
        }
        catch { return false; }
    }

    private void ReloadTrustedPeersInternal(bool notify)
    {
        var trusted = identity.LoadPeers().Select(Convert.ToHexString).ToArray();
        var trustedSet = new HashSet<string>(trusted, StringComparer.OrdinalIgnoreCase);

        foreach (var existing in peers.Keys.ToArray())
        {
            if (!trustedSet.Contains(existing) && peers.TryRemove(existing, out var removed))
            {
                try { removed.Cancel?.Cancel(); } catch { }
            }
        }
        foreach (var pin in trusted)
        {
            peers.GetOrAdd(pin, p => new PeerConnectionState
            {
                Pin = p,
                Name = options.Desktop.GetPeerDisplayName(p),
                Endpoint = options.Desktop.PeerEndpoints?.GetValueOrDefault(p),
                SavedLan = options.Desktop.PeerEndpoints?.GetValueOrDefault(p),
                SavedDirect = options.Desktop.DirectEndpoints?.GetValueOrDefault(p)
            });
        }

        DeviceTopology updated;
        lock (topoGate)
        {
            topology = topology.EnsureDevices(LocalPin, trusted);
            updated = topology;
        }
        if (notify)
        {
            live.RaiseTopologyChanged(updated);
            _ = RefreshAgentMaskAsync(CancellationToken.None);
            PublishSummary();
        }
    }

    internal void SetLocalTopology(DeviceTopology next, DesktopPreferences prefs)
    {
        DeviceTopology normalized;
        lock (topoGate)
        {
            var trusted = peers.Keys.ToArray();
            topology = next.EnsureDevices(LocalPin, trusted);
            normalized = topology;
        }
        foreach (var peer in peers.Values)
            peer.Control?.RequestTopologyBroadcast(normalized);
        _ = RefreshAgentMaskAsync(CancellationToken.None);
    }

    internal void ReleaseAllFocus()
    {
        ControlSession? active = null;
        lock (focusGate)
        {
            if (activeFocusPeerPin is { } pin && peers.TryGetValue(pin, out var st))
                active = st.Control;
            activeFocusPeerPin = null;
        }
        active?.RequestForceReleaseLocal();
    }

    /// <summary>
    /// Refreshes ONLY THIS device's own connections to its paired peers (never disrupts connections between other peers).
    /// Also re-syncs the local native input hook configuration and triggers an immediate LAN discovery + reconnect sweep.
    /// </summary>
    internal async Task RefreshLocalConnectionsAsync()
    {
        ReleaseAllFocus();
        foreach (var peer in peers.Values)
        {
            peer.ConsecutiveFailures = 0;
            peer.BackoffMs = 300;
            peer.NextRetryTick = 0;
            peer.Status = "正在刷新连接…";
            var oldCancel = peer.Cancel;
            if (oldCancel is not null)
            {
                try { await oldCancel.CancelAsync().ConfigureAwait(false); }
                catch { }
            }
        }
        Interlocked.Exchange(ref forceDiscoveryFlag, 1);
        PublishSummary();
        await RefreshAgentMaskAsync(CancellationToken.None, force: true).ConfigureAwait(false);
        SignalReconnectNow();
    }

    private void SignalReconnectNow()
    {
        foreach (var p in peers.Values)
        {
            p.BackoffMs = 400;
            p.NextRetryTick = 0;
        }
        try { if (wakeReconnect.CurrentCount == 0) wakeReconnect.Release(); } catch { }
    }

    internal async Task<(string Pin, string Name)> AcceptPairingWindowAsync(Action<ConnectionState> pairReport, CancellationToken token)
    {
        var code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        var expires = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 300;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromMinutes(5));
        var win = new ActivePairingWindow
        {
            Code = code,
            ExpiresTick = expires,
            Report = pairReport,
            Completion = new(TaskCreationOptions.RunContinuationsAsynchronously),
            Cancel = cts,
            Token = cts.Token
        };
        var previous = Interlocked.Exchange(ref pairingWindow, win);
        previous?.Stop();

        pairReport(new(ConnectionPhase.Pairing, "请在新设备上输入下方 8 位配对码（有效期 5 分钟）。",
            Code: code, PairingAttemptsLeft: 3, PairingExpiresTick: expires));
        try
        {
            using var reg = win.Token.Register(() =>
            {
                lock (win.Gate) win.Completion.TrySetCanceled(win.Token);
            });
            var result = await win.Completion.Task.ConfigureAwait(false);
            ReloadTrustedPeers();
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new AuthenticationException(win.Attempts >= 3
                ? "配对尝试次数已用完，请重新生成配对码。"
                : "5 分钟配对窗口已过期，请重新开启配对。");
        }
        finally
        {
            Interlocked.CompareExchange(ref pairingWindow, null, win);
            win.Stop();
            cts.Dispose();
        }
    }

    internal async Task<(string Pin, string Name)> JoinPairingAsync(IPAddress address, int port, string code,
        Action<ConnectionState> pairReport, CancellationToken token)
    {
        if (code.Length != 8 || !code.All(char.IsAsciiDigit))
            throw new ArgumentException("请输入 8 位数字配对码。");
        pairReport(new(ConnectionPhase.Pairing, $"正在向 {address}:{port} 验证配对码…"));
        using var tcp = await DialAsync(address, port, token).ConfigureAwait(false);
        var candidate = await Pairing.ExchangeAsync(tcp.GetStream(), false, identity.Fingerprint, code, token).ConfigureAwait(false);
        using var secured = await PinnedTls.ConnectAsync(tcp.GetStream(), identity.Certificate, candidate, token).ConfigureAwait(false);
        var hello = await HelloAsync(secured, options.Desktop.EffectiveDisplayName, CurrentTopology, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        identity.SavePeer(candidate);
        var pinHex = Convert.ToHexString(candidate);
        live.RaisePeerNameLearned(pinHex, hello.RemoteName);
        live.RaisePeerEndpointLearned(pinHex, $"{address}:{port}");
        if (hello.RemoteTopology is { } remoteTopo && remoteTopo.Revision > CurrentTopology.Revision)
            OnTopologyReceived(remoteTopo, pinHex);
        ReloadTrustedPeers();
        pairReport(new(ConnectionPhase.Connected, $"已成功与「{hello.RemoteName}」完成配对！", Peer: pinHex, PeerName: hello.RemoteName));
        return (pinHex, hello.RemoteName);
    }

    private async Task<BoundedListener.AdmittedConnection?> AdmitIncomingAsync(TcpClient accepted, CancellationToken token)
    {
        NetworkStream stream;
        // Peek 1 byte with SocketFlags.Peek so SPAKE2+ pairing and TLS coexist on the same TCP port.
        var peekBuf = new byte[1];
        try
        {
            ConnectionRuntime.ConfigureKeepAlive(accepted);
            stream = accepted.GetStream();
            using var peekCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            peekCts.CancelAfter(TimeSpan.FromSeconds(5));
            var n = await accepted.Client.ReceiveAsync(peekBuf, SocketFlags.Peek, peekCts.Token).ConfigureAwait(false);
            if (n == 0) return null;
        }
        catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error) || error is ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }

        // TLS ClientHello record header starts with 0x16; SPAKE2+ pairing does not.
        if (peekBuf[0] != 0x16)
        {
            if (pairingWindow is { } win)
                await HandleIncomingPairingAsync(accepted, win, token).ConfigureAwait(false);
            return null;
        }

        SslStream? secured = null;
        try
        {
            var trustedPins = identity.LoadPeers();
            if (trustedPins.Length == 0) return null;
            secured = await PinnedTls.AcceptAsync(stream, identity.Certificate, trustedPins,
                [PinnedTls.ControlProtocol, PinnedTls.DataProtocol, PinnedTls.UpgradeProtocol], token).ConfigureAwait(false);
            var peerBytes = PinnedTls.PeerPin(secured);
            var peerHex = Convert.ToHexString(peerBytes);

            if (secured.NegotiatedApplicationProtocol == PinnedTls.DataProtocol)
            {
                accepted.SendBufferSize = 256 * 1024;
                accepted.ReceiveBufferSize = 256 * 1024;
                var runData = await authorizations.AuthorizeAsync(secured, peerBytes, token).ConfigureAwait(false);
                return new BoundedListener.AdmittedConnection(secured, runData);
            }

            if (accepted.Client.RemoteEndPoint is not IPEndPoint remoteEp ||
                accepted.Client.LocalEndPoint is not IPEndPoint localEp)
                throw new IOException("无法获取入站连接端点。");
            var localIp = localEp.Address;
            var upgrade = secured.NegotiatedApplicationProtocol == PinnedTls.UpgradeProtocol;
            var previousControl = upgrade ? peers.GetValueOrDefault(peerHex)?.Control : null;
            if (upgrade && (!options.Desktop.EnableLanDiscovery || !ConnectionRuntime.IsApipa(remoteEp.Address) ||
                !ConnectionRuntime.LocalBindings().Any(b => b.IsDirectEthernet && b.Address.Equals(localIp)) ||
                !peers.TryGetValue(peerHex, out var prior) || !CanPromote(prior)))
                throw new IOException("当前链路暂不切换。");
            var hello = await HelloAsync(secured, options.Desktop.EffectiveDisplayName, CurrentTopology, token).ConfigureAwait(false);
            if (upgrade && !await ConfirmSwitchAsync(secured, () => options.Desktop.EnableLanDiscovery &&
                peers.TryGetValue(peerHex, out var p) && ReferenceEquals(previousControl, p.Control) && CanPromote(p), token).ConfigureAwait(false))
                throw new IOException("对端暂缓切换。");
            return new BoundedListener.AdmittedConnection(secured, lifetime =>
                RunPeerSessionAsync(peerBytes, peerHex, hello, remoteEp, isInbound: true, lifetime, localIp));
        }
        catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error) || error is ObjectDisposedException or InvalidOperationException)
        {
            secured?.Dispose();
            return null;
        }
    }

    private async Task HandleIncomingPairingAsync(TcpClient accepted, ActivePairingWindow win, CancellationToken token)
    {
        var spent = false;
        bool ReserveAttempt()
        {
            lock (win.Gate)
            {
                if (win.Attempts >= 3 || win.Completion.Task.IsCompleted || win.Token.IsCancellationRequested || pairingWindow != win) return false;
                win.Attempts++;
                win.Report(new(ConnectionPhase.Pairing, "正在验证对端配对码…",
                    Code: win.Code, PairingAttemptsLeft: 3 - win.Attempts, PairingExpiresTick: win.ExpiresTick));
                return spent = true;
            }
        }
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, win.Token);
        try
        {
            var candidate = await Pairing.ExchangeAsync(accepted.GetStream(), true, identity.Fingerprint, win.Code,
                scope.Token, ReserveAttempt).ConfigureAwait(false);
            using var secured = await PinnedTls.AcceptAsync(accepted.GetStream(), identity.Certificate, candidate, scope.Token).ConfigureAwait(false);
            var hello = await HelloAsync(secured, options.Desktop.EffectiveDisplayName, CurrentTopology, scope.Token).ConfigureAwait(false);
            var pinHex = Convert.ToHexString(candidate);
            if (accepted.Client.RemoteEndPoint is not IPEndPoint remoteEp)
                throw new IOException("无法获取配对对端地址。");
            var remoteIp = remoteEp.Address;
            lock (win.Gate)
            {
                if (scope.IsCancellationRequested || win.Completion.Task.IsCompleted || pairingWindow != win) return;
                try { identity.SavePeer(candidate); }
                catch (Exception e) when (e is UnauthorizedAccessException or InvalidOperationException or IOException)
                {
                    win.Completion.TrySetException(e);
                    return;
                }
                live.RaisePeerNameLearned(pinHex, hello.RemoteName);
                live.RaisePeerEndpointLearned(pinHex, $"{remoteIp}:{hello.ListenPort}");
                win.Completion.TrySetResult((pinHex, hello.RemoteName));
            }
            win.Report(new(ConnectionPhase.Connected, $"已与「{hello.RemoteName}」完成配对！", Peer: pinHex, PeerName: hello.RemoteName));
        }
        catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error) && !token.IsCancellationRequested)
        {
            if (spent && !win.Completion.Task.IsCompleted)
            {
                var left = Math.Max(0, 3 - win.Attempts);
                win.Report(new(ConnectionPhase.Pairing, $"配对验证未通过（剩余 {left} 次机会），请核对 8 位码。",
                    Code: win.Code, PairingAttemptsLeft: left, PairingExpiresTick: win.ExpiresTick));
                // A valid third attempt might still be negotiating when another fails.
                if (Interlocked.Increment(ref win.FailedAttempts) == 3) win.Stop();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException && !token.IsCancellationRequested)
        {
            win.Report(new(ConnectionPhase.Failed, error.Message,
                Code: win.Code, PairingAttemptsLeft: Math.Max(0, 3 - win.Attempts), PairingExpiresTick: win.ExpiresTick));
            win.Completion.TrySetException(error);
        }
    }

    private async Task MaintainPeerConnectionsAsync(CancellationToken token)
    {
        var lastDiscovery = 0L;
        var lastCheck = 0L;
        var lastMetrics = 0L;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (lastAppliedMask < 0 && !agent.Failure.IsCompleted)
                    await RefreshAgentMaskAsync(token).ConfigureAwait(false);
                if (Stopwatch.GetElapsedTime(lastMetrics).TotalSeconds >= 3)
                {
                    lastMetrics = Stopwatch.GetTimestamp();
                    var changed = false;
                    foreach (var p in peers.Values)
                    {
                        var quality = p.Control?.LinkQuality;
                        if (p.LastQuality == quality) continue;
                        p.LastQuality = quality;
                        changed = true;
                    }
                    if (changed) PublishSummary();
                }
                if (options.Desktop.EnableLanDiscovery && Stopwatch.GetElapsedTime(lastCheck).TotalSeconds >= 10)
                {
                    lastCheck = Stopwatch.GetTimestamp();
                    var eligible = peers.Values.Where(p => CanPromote(p) && p.NextUpgrade <= lastCheck &&
                        p.UpgradeTask?.IsCompleted != false && string.CompareOrdinal(LocalPin, p.Pin) < 0).ToArray();
                    if (eligible.Length > 0 && ConnectionRuntime.LocalBindings().Any(b => b.IsDirectEthernet))
                    {
                        var found = await LanDiscovery.DiscoverTrustedPeersAsync(identity.Fingerprint,
                            eligible.Select(p => Convert.FromHexString(p.Pin)).ToArray(), token, directOnly: true).ConfigureAwait(false);
                        foreach (var p in eligible)
                        {
                            if (!CanPromote(p) || !options.Desktop.EnableLanDiscovery) continue;
                            IPEndPoint target;
                            if (found.TryGetValue(p.Pin, out var endpoints) && endpoints.Count > 0)
                                target = new IPEndPoint(endpoints[0].Address, endpoints[0].Port);
                            else if (!TryParseEndpoint(p.SavedDirect, out target) || !ConnectionRuntime.IsApipa(target.Address))
                                continue;
                            p.NextUpgrade = Stopwatch.GetTimestamp() + 45 * Stopwatch.Frequency;
                            p.UpgradeTask = UpgradeAsync(p, target, token);
                        }
                    }
                }
                var offlinePeers = peers.Values
                    .Where(p => p.Control is null && !p.Connecting && Stopwatch.GetTimestamp() >= p.NextRetryTick)
                    .ToArray();

                if (offlinePeers.Length > 0)
                {
                    var hasCable = ConnectionRuntime.LocalBindings().Any(b => b.IsDirectEthernet);
                    // Run 1 lightweight multi-interface UDP sweep every 3s (or immediately on manual refresh) when any peer is offline
                    Dictionary<string, List<(IPAddress Address, int Port)>> discovered = [];
                    var forcedSweep = Interlocked.Exchange(ref forceDiscoveryFlag, 0) != 0;
                    if (options.Desktop.EnableLanDiscovery &&
                        (forcedSweep || offlinePeers.Any(p => p.ConsecutiveFailures > 0 || !TryParseEndpoint(p.Endpoint, out _)) ||
                         (hasCable && offlinePeers.Any(p => p.SavedDirect is null))) &&
                        (forcedSweep || lastDiscovery == 0 || Stopwatch.GetElapsedTime(lastDiscovery) >= TimeSpan.FromMilliseconds(3000)))
                    {
                        lastDiscovery = Stopwatch.GetTimestamp();
                        var targetBytes = offlinePeers.Select(p => Convert.FromHexString(p.Pin)).ToArray();
                        discovered = await LanDiscovery.DiscoverTrustedPeersAsync(identity.Fingerprint, targetBytes, token).ConfigureAwait(false);
                    }

                    var dialing = false;
                    foreach (var peer in offlinePeers)
                    {
                        if (discovered.TryGetValue(peer.Pin, out var freshList) && freshList.Count > 0)
                        {
                            peer.DiscoveredEndpoints = freshList.Select(x => new IPEndPoint(x.Address, x.Port)).ToArray();
                            peer.DiscoveredTick = Stopwatch.GetTimestamp();
                        }

                        var candidates = new List<IPEndPoint>();
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        void AddCandidate(IPAddress ip, int port)
                        {
                            if (!hasCable && ConnectionRuntime.IsApipa(ip)) return;
                            var key = $"{ip}:{port}";
                            if (seen.Add(key)) candidates.Add(new IPEndPoint(ip, port));
                        }

                        // Reuse recent discovery results (< 15s) so simultaneous-dial spacing never discards Direct Ethernet endpoints!
                        if (peer.DiscoveredEndpoints is { Length: > 0 } cached &&
                            Stopwatch.GetElapsedTime(peer.DiscoveredTick) < TimeSpan.FromSeconds(15))
                        {
                            foreach (var ep in cached) AddCandidate(ep.Address, ep.Port);
                        }
                        foreach (var address in new[] { peer.Endpoint, peer.SavedDirect, peer.SavedLan })
                            if (TryParseEndpoint(address, out var saved))
                                AddCandidate(saved.Address, saved.Port);

                        if (candidates.Count == 0)
                        {
                            peer.Status = "正在局域网寻找设备…";
                            peer.NextRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                            continue;
                        }

                        // Always prioritize Direct Ethernet (169.254.x.x) > Wired Ethernet > Hotspot > Wi-Fi, with instant failover!
                        candidates.Sort((a, b) => ConnectionRuntime.EndpointPriority(a.Address)
                            .CompareTo(ConnectionRuntime.EndpointPriority(b.Address)));

                        // Deterministic simultaneous-dial spacing: lower pin dials immediately, higher pin waits slightly so inbound connects cleanly first!
                        var isLowerPin = string.CompareOrdinal(LocalPin, peer.Pin) < 0;
                        if (!isLowerPin && peer.BackoffMs <= 500)
                        {
                            peer.BackoffMs = 1100;
                            peer.NextRetryTick = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.25);
                            continue;
                        }

                        peer.Connecting = true;
                        peer.Status = $"正在连接 {candidates[0].Address}:{candidates[0].Port}…";
                        var candidateArray = candidates.ToArray();
                        dialing = true;
                        peer.DialTask = Task.Run(() => DialPeerCandidatesAsync(peer, candidateArray, token), token);
                    }
                    if (dialing) PublishSummary();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                if (options.Desktop.SaveDiagnostics)
                    identity.WriteMeasurement($"reconnect: {error.GetType().Name}");
            }

            try { await wakeReconnect.WaitAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }

    private static bool CanPromote(PeerConnectionState peer) =>
        peer.Control is { CanMigrate: true } && !peer.IsDirectEthernet;

    // Both peers verify the new TLS channel before retiring the current one.
    // A refused upgrade, busy peer or old client leaves the original channel intact.
    internal static async Task<bool> ConfirmSwitchAsync(Stream stream, Func<bool> idle, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var local = idle();
        var packet = new byte[] { local ? (byte)1 : (byte)0 };
        await stream.WriteAsync(packet, deadline.Token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(packet, deadline.Token).ConfigureAwait(false);
        return local && packet[0] == 1;
    }

    private async Task UpgradeAsync(PeerConnectionState peer, IPEndPoint target, CancellationToken token)
    {
        var original = peer.Control;
        try
        {
            var pin = Convert.FromHexString(peer.Pin);
            using var tcp = await DialAsync(target.Address, target.Port, token, 900).ConfigureAwait(false);
            var local = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
            if (!ConnectionRuntime.LocalBindings().Any(b => b.IsDirectEthernet && b.Address.Equals(local))) return;
            using var secured = await PinnedTls.ConnectAsync(tcp.GetStream(), identity.Certificate, [pin],
                PinnedTls.UpgradeProtocol, token).ConfigureAwait(false);
            var hello = await HelloAsync(secured, options.Desktop.EffectiveDisplayName, CurrentTopology, token).ConfigureAwait(false);
            if (!await ConfirmSwitchAsync(secured, () => ReferenceEquals(peer.Control, original) &&
                CanPromote(peer) && options.Desktop.EnableLanDiscovery, token).ConfigureAwait(false)) return;
            await RunPeerSessionAsync(pin, peer.Pin, hello, target, false, token, local).ConfigureAwait(false);
        }
        catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error) || error is ObjectDisposedException or NetworkInformationException)
        {
            if (options.Desktop.SaveDiagnostics && !token.IsCancellationRequested)
                identity.WriteMeasurement($"upgrade: {error.GetType().Name}");
        }
    }

    private async Task DialPeerCandidatesAsync(PeerConnectionState peer, IPEndPoint[] candidates, CancellationToken token)
    {
        var lastTried = candidates[0];
        var anyAttemptFailed = false;
        try
        {
            for (var i = 0; i < candidates.Length; i++)
            {
                if (peer.Control is not null || token.IsCancellationRequested) return;
                var target = candidates[i];
                lastTried = target;
                var hasFallback = i + 1 < candidates.Length;
                if (i > 0)
                {
                    peer.Status = $"尝试备用链路 {target.Address}:{target.Port}…";
                    PublishSummary();
                }
                try
                {
                    using var tcp = await DialAsync(target.Address, target.Port, token,
                        timeoutMs: hasFallback ? 950 : 1800).ConfigureAwait(false);
                    var pinBytes = Convert.FromHexString(peer.Pin);
                    using var secured = await PinnedTls.ConnectAsync(tcp.GetStream(), identity.Certificate, [pinBytes],
                        PinnedTls.ControlProtocol, token).ConfigureAwait(false);
                    var hello = await HelloAsync(secured, options.Desktop.EffectiveDisplayName, CurrentTopology, token).ConfigureAwait(false);
                    peer.BackoffMs = 500;
                    peer.ConsecutiveFailures = 0;

                    await RunPeerSessionAsync(pinBytes, peer.Pin, hello, target, isInbound: false, token, ((IPEndPoint)tcp.Client.LocalEndPoint!).Address).ConfigureAwait(false);
                    return;
                }
                catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error) && !token.IsCancellationRequested)
                {
                    if (options.Desktop.SaveDiagnostics)
                        identity.WriteMeasurement($"dial: {error.GetType().Name} 0x{error.HResult:X8}");
                    anyAttemptFailed = true;
                    if (peer.Control is not null) return; // Inbound connection already succeeded while dialing!
                }
            }

            if (anyAttemptFailed && peer.Control is null && !token.IsCancellationRequested)
            {
                peer.ConsecutiveFailures++;
                peer.Status = peer.ConsecutiveFailures >= 3
                    ? $"连接超时 · {lastTried.Address}"
                    : $"重连中 · {lastTried.Address}";
                peer.BackoffMs = Math.Min(3000, Math.Max(400, peer.BackoffMs * 2));
                peer.NextRetryTick = Stopwatch.GetTimestamp() +
                    (long)(Stopwatch.Frequency * (peer.BackoffMs + Random.Shared.Next(0, 250)) / 1000.0);
            }
        }
        finally
        {
            peer.Connecting = false;
            PublishSummary();
        }
    }

    private async Task RunPeerSessionAsync(byte[] peerBytes, string peerHex, HelloResult hello,
        IPEndPoint remoteEp, bool isInbound, CancellationToken token, IPAddress localIp)
    {
        if (!peers.TryGetValue(peerHex, out var state)) return;
        var binding = ConnectionRuntime.LocalBindings().FirstOrDefault(b => b.Address.Equals(localIp));
        var direct = binding?.IsDirectEthernet == true && ConnectionRuntime.IsApipa(remoteEp.Address);
        // The lower fingerprint's outgoing connection wins simultaneous dials on BOTH ends.
        // A new authenticated connection in the same direction replaces a half-open old one.
        await state.Ownership.RunAsync(peerHex, async ownerToken =>
        {
            if (!peers.TryGetValue(peerHex, out var current) || !ReferenceEquals(current, state)) return;
            await RunOwnedSessionAsync(state, peerBytes, peerHex, hello, remoteEp, isInbound, ownerToken, binding, direct)
                .ConfigureAwait(false);
        }, token, () =>
        {
            if (state.Control is null) return true;
            if (direct != state.IsDirectEthernet) return direct;
            return state.Inbound == isInbound || isInbound == (string.CompareOrdinal(LocalPin, peerHex) > 0);
        }).ConfigureAwait(false);
    }

    private async Task RunOwnedSessionAsync(PeerConnectionState state, byte[] peerBytes, string peerHex,
        HelloResult hello, IPEndPoint remoteEp, bool isInbound, CancellationToken token, LocalBinding? binding, bool newIsDirect)
    {

        var myToken = Interlocked.Increment(ref nextSessionToken);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        state.Inbound = isInbound;
        state.Name = hello.RemoteName;
        state.Endpoint = $"{remoteEp.Address}:{hello.ListenPort}";
        live.RaisePeerNameLearned(peerHex, hello.RemoteName);
        live.RaisePeerEndpointLearned(peerHex, state.Endpoint);

        if (hello.RemoteTopology is { } remoteTopo)
            OnTopologyReceived(remoteTopo, peerHex);

        var dataRemote = new IPEndPoint(remoteEp.Address, hello.ListenPort);
        await using var files = new FileTransferSession(identity, options, isInbound ? authorizations : null, dataRemote, peerBytes);
        var control = new ControlSession(peerHex, hello.Channel, agent, this,
            msg => { if (options.Desktop.SaveDiagnostics) identity.WriteMeasurement($"[link {myToken}] {msg}"); },
            files);

        var linkKind = newIsDirect ? "网线直连"
            : binding?.IsWiredEthernet == true ? "有线局域网"
            : binding?.IsHotspot == true ? "热点"
            : binding?.IsWireless == true ? "Wi-Fi" : binding?.IsVirtual == true ? "虚拟网卡" : "局域网";

        state.SessionToken = myToken;
        state.Cancel = sessionCts;
        state.IsDirectEthernet = newIsDirect;
        state.ConnectedTick = Stopwatch.GetTimestamp();
        state.ConsecutiveFailures = 0;
        state.Status = "正在确认双向通道…";
        state.BackoffMs = 500;
        state.Control = control;
        try
        {
            PublishSummary();

            if (hello.RemoteTopology is null || CurrentTopology.Revision > hello.RemoteTopology.Revision ||
                (CurrentTopology.Revision == hello.RemoteTopology.Revision && CurrentTopology.Revision > 0 &&
                 string.CompareOrdinal(LocalPin, peerHex) < 0))
                control.RequestTopologyBroadcast(CurrentTopology);

            var run = control.RunAsync(sessionCts.Token);
            try
            {
                if (await Task.WhenAny(control.Ready, run).WaitAsync(TimeSpan.FromSeconds(4), sessionCts.Token)
                    .ConfigureAwait(false) == control.Ready && !run.IsCompleted)
                {
                    state.EverConnected = true;
                    if (newIsDirect) state.SavedDirect = state.Endpoint;
                    else state.SavedLan = state.Endpoint;
                    state.Status = linkKind;
                    files.ConnectionChanged(true);
                    await RefreshAgentMaskAsync(sessionCts.Token, force: true).ConfigureAwait(false);
                    PublishSummary();
                }
                await run.ConfigureAwait(false);
            }
            finally
            {
                await sessionCts.CancelAsync().ConfigureAwait(false);
                if (!run.IsCompleted) await run.ConfigureAwait(false);
            }
        }
        finally
        {
            files.ConnectionChanged(false);
            if (state.SessionToken == myToken)
            {
                state.Control = null;
                state.Cancel = null;
                state.Status = "已断开，自动重连中…";
                state.NextRetryTick = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.6);
            }
            PublishSummary();
            await RefreshAgentMaskAsync(CancellationToken.None).ConfigureAwait(false);
            if (!token.IsCancellationRequested) SignalReconnectNow();
        }
    }

    private async Task RouteLocalAgentEventsAsync(CancellationToken token)
    {
        await foreach (var packet in agent.Incoming.ReadAllAsync(token).ConfigureAwait(false))
        {
            if (packet.Operation == AgentOp.Event && packet.Event.Kind == InputKind.Edge)
            {
                var exitDir = (EdgeDirection)(packet.Event.B & 3);
                var neighborPin = CurrentTopology.GetNeighbor(LocalPin, exitDir);
                if (neighborPin is not null && peers.TryGetValue(neighborPin, out var peer) && peer.Control is { } ctrl)
                    ctrl.PostLocalEdgeCross(exitDir, packet.Event.A, packet.Event.Captured);
                else
                    _ = agent.CommandAsync(AgentOp.Release, -1, CancellationToken.None);
                continue;
            }

            ControlSession? target = null;
            lock (focusGate)
            {
                if (activeFocusPeerPin is { } pin && peers.TryGetValue(pin, out var p))
                    target = p.Control;
            }
            target?.PostLocalInput(packet);
        }
    }

    private bool IsActiveFocusLiveLocked()
    {
        if (activeFocusPeerPin is null) return false;
        if (!peers.TryGetValue(activeFocusPeerPin, out var peer) || peer.Control is not { } ctrl || !ctrl.HasActiveFocus)
        {
            activeFocusPeerPin = null;
            return false;
        }
        return true;
    }

    // IMeshFocusCallbacks implementation (self-healing: stale expired focus can NEVER block future edge crossings!)
    public bool TryClaimControlOut(string targetPeerPin, EdgeDirection exitDir, int pos)
    {
        lock (focusGate)
        {
            if (IsActiveFocusLiveLocked() &&
                !string.Equals(activeFocusPeerPin, targetPeerPin, StringComparison.OrdinalIgnoreCase))
                return false;
            activeFocusPeerPin = targetPeerPin;
            return true;
        }
    }

    public bool TryClaimControlIn(string controllerPeerPin)
    {
        lock (focusGate)
        {
            if (IsActiveFocusLiveLocked() &&
                !string.Equals(activeFocusPeerPin, controllerPeerPin, StringComparison.OrdinalIgnoreCase))
                return false;
            activeFocusPeerPin = controllerPeerPin;
            return true;
        }
    }

    public void ReleaseControl(string peerPin)
    {
        lock (focusGate)
        {
            if (string.Equals(activeFocusPeerPin, peerPin, StringComparison.OrdinalIgnoreCase))
            {
                activeFocusPeerPin = null;
            }
        }
    }

    public string? ResolveNextHop(string currentTargetPin, EdgeDirection exitDir)
    {
        var neighbor = CurrentTopology.GetNeighbor(currentTargetPin, exitDir);
        if (neighbor is null) return null;
        if (string.Equals(neighbor, LocalPin, StringComparison.OrdinalIgnoreCase)) return LocalPin;
        return peers.TryGetValue(neighbor, out var p) && p.Control is not null ? neighbor : null;
    }

    public Task<bool> TryHandoffToPeerAsync(string nextPeerPin, EdgeDirection entryDir, int pos, CancellationToken token)
    {
        if (peers.TryGetValue(nextPeerPin, out var peer) && peer.Control is { } ctrl)
        {
            ctrl.PostLocalEdgeCross(entryDir.Opposite(), pos, Stopwatch.GetTimestamp());
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public void OnTopologyReceived(DeviceTopology incoming, string fromPeerPin)
    {
        DeviceTopology? accepted = null;
        lock (topoGate)
        {
            var accept = incoming.Revision > topology.Revision ||
                (incoming.Revision == topology.Revision && incoming.Revision > 0 && string.CompareOrdinal(fromPeerPin, LocalPin) < 0);
            if (accept)
            {
                topology = incoming.EnsureDevices(LocalPin, peers.Keys);
                accepted = topology;
            }
        }
        if (accepted is not null)
        {
            live.RaiseTopologyChanged(accepted);
            foreach (var peer in peers.Values)
            {
                if (!string.Equals(peer.Pin, fromPeerPin, StringComparison.OrdinalIgnoreCase))
                    peer.Control?.RequestTopologyBroadcast(accepted);
            }
            _ = RefreshAgentMaskAsync(CancellationToken.None);
        }
    }

    public void OnCursorEnteredPeer(string peerPin)
    {
        options.ActivePeerPin = peerPin;
    }

    public void OnClipboardLimitNotice(string peerPin, byte kind, long actualBytes, long limitBytes)
    {
        live.RaiseClipboardLimitAlert(peerPin, kind, actualBytes, limitBytes);
    }

    private HashSet<string> GetOnlinePins()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in peers.Values)
            if (p.Control?.Ready.IsCompletedSuccessfully == true) set.Add(p.Pin);
        return set;
    }

    private async Task RefreshAgentMaskAsync(CancellationToken token, bool force = false)
    {
        await maskGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var mask = LocalNeighborMask;
            if (!force && mask == lastAppliedMask) return;
            try
            {
                var ok = await agent.ConfigureAsync(options.Desktop.ToInputConfig(live.LockLocal, mask), token).ConfigureAwait(false);
                lastAppliedMask = ok ? mask : -1;
            }
            catch
            {
                lastAppliedMask = -1;
            }
        }
        finally { maskGate.Release(); }
    }

    private readonly object summaryGate = new();

    private void PublishSummary()
    {
        lock (summaryGate) PublishCurrentSummary();
    }

    private void PublishCurrentSummary()
    {
        var snap = new Dictionary<string, PeerRuntimeInfo>(StringComparer.OrdinalIgnoreCase);
        var onlineCount = 0;
        string? firstOnlinePin = null;
        string? firstOnlineName = null;
        foreach (var p in peers.Values)
        {
            var isUp = p.Control?.Ready.IsCompletedSuccessfully == true;
            if (isUp)
            {
                onlineCount++;
                firstOnlinePin ??= p.Pin;
                firstOnlineName ??= p.Name;
            }
            var linkStatus = isUp ? PeerLinkStatus.Connected
                : p.Connecting || p.Control is not null ? PeerLinkStatus.Connecting
                : p.ConsecutiveFailures >= 3 ? PeerLinkStatus.Failed
                : p.EverConnected || p.ConsecutiveFailures > 0 || p.Status.Contains("刷新") || p.Status.Contains("重连")
                    ? PeerLinkStatus.Reconnecting
                    : PeerLinkStatus.Offline;
            var activeFocus = p.Control is { HasActiveFocus: true };
            snap[p.Pin] = new PeerRuntimeInfo(p.Pin, p.Name, isUp, linkStatus, activeFocus, p.Endpoint, p.Status, isUp ? p.Control?.LinkQuality : null);
        }
        var total = peers.Count;
        options.Connected = onlineCount > 0;
        if (onlineCount == 0) options.ActivePeerPin = null;
        if (onlineCount > 0 && (options.ActivePeerPin is null || !snap.TryGetValue(options.ActivePeerPin, out var ap) || !ap.Connected))
            options.ActivePeerPin = firstOnlinePin;
        var phase = onlineCount > 0 ? ConnectionPhase.Connected
            : total == 0 ? ConnectionPhase.Waiting
            : ConnectionPhase.Reconnecting;
        var text = onlineCount > 0
            ? (onlineCount == 1 ? $"已与「{firstOnlineName}」安全互联" : $"已与 {onlineCount}/{total} 台设备安全互联")
            : total == 0
                ? $"互联服务已就绪（端口 {request.Port}），点击「+ 添加设备」完成配对"
                : $"正在自动重连 {total} 台已配对设备…";
        report(new(phase, text, Peer: firstOnlinePin, PeerName: firstOnlineName,
            ConnectedCount: onlineCount, TrustedCount: total, Peers: snap));
    }

    private static async Task<TcpClient> DialAsync(IPAddress address, int port, CancellationToken token, int timeoutMs = 4500)
    {
        var tcp = ConnectionRuntime.CreateTcpClientForTarget(address);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));
        try
        {
            await tcp.ConnectAsync(address, port, deadline.Token).ConfigureAwait(false);
            return tcp;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new IOException($"连接 {address}:{port} 超时。");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal sealed record HelloResult(ControlChannel Channel, string RemoteName, DeviceTopology? RemoteTopology, int ListenPort);

    private Task<HelloResult> HelloAsync(SslStream secured, string localName, DeviceTopology localTopology,
        CancellationToken token) => ExchangeHelloAsync(secured, localName, localTopology, request.Port, token);

    internal static async Task<HelloResult> ExchangeHelloAsync(SslStream secured, string localName,
        DeviceTopology localTopology, int localPort, CancellationToken token)
    {
        if (localPort is < 1024 or > 65535) throw new ArgumentOutOfRangeException(nameof(localPort));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var channel = new ControlChannel(secured);
        var nameBytes = Encoding.UTF8.GetBytes(DesktopPreferences.SanitizeName(localName));
        if (nameBytes.Length > 128) nameBytes = nameBytes[..128];
        var topoBytes = localTopology.Encode();

        // [version][name length][name][topology length][topology][listening port].
        // A TCP client's ephemeral source port is not its listening port.
        var hello = new byte[7 + nameBytes.Length + topoBytes.Length];
        hello[0] = 4;
        BinaryPrimitives.WriteUInt16BigEndian(hello.AsSpan(hello.Length - 2), (ushort)localPort);
        BinaryPrimitives.WriteUInt16BigEndian(hello.AsSpan(1), (ushort)nameBytes.Length);
        nameBytes.CopyTo(hello, 3);
        BinaryPrimitives.WriteUInt16BigEndian(hello.AsSpan(3 + nameBytes.Length), (ushort)topoBytes.Length);
        topoBytes.CopyTo(hello, 5 + nameBytes.Length);
        // Read and write concurrently. Two peers must not depend on the transport
        // buffering both greetings before either side starts to read.
        var read = channel.ReadAsync(deadline.Token).AsTask();
        var write = channel.WriteAsync(ControlMessage.Hello, hello, deadline.Token).AsTask();
        var first = await Task.WhenAny(read, write).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully || (first == read && read.Result is null))
            await deadline.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(read, write).ConfigureAwait(false);
        var peer = await read.ConfigureAwait(false);
        if (peer is not { Message: ControlMessage.Hello, Payload.Length: >= 7 } || peer.Value.Payload.Span[0] != 4)
            throw new AuthenticationException("对端协议版本不兼容，请确保两端均升级至新版 LanDesk。");
        var span = peer.Value.Payload.Span;
        var nameLen = BinaryPrimitives.ReadUInt16BigEndian(span[1..]);
        if (nameLen > 128 || 5 + nameLen > span.Length)
            throw new AuthenticationException("对端设备名称载荷无效。");
        var peerName = nameLen == 0
            ? "已配对设备"
            : DesktopPreferences.SanitizeName(Encoding.UTF8.GetString(span.Slice(3, nameLen)));
        var topoLen = BinaryPrimitives.ReadUInt16BigEndian(span[(3 + nameLen)..]);
        if (7 + nameLen + topoLen != span.Length)
            throw new AuthenticationException("对端拓扑载荷无效。");
        var remoteTopo = topoLen >= 9 ? DeviceTopology.Decode(span.Slice(5 + nameLen, topoLen)) : null;
        var listenPort = BinaryPrimitives.ReadUInt16BigEndian(span[^2..]);
        if (listenPort < 1024) throw new AuthenticationException("对端监听端口无效。");
        return new HelloResult(channel, peerName, remoteTopo, listenPort);
    }

    private static bool TryParseEndpoint(string? text, out IPEndPoint ep)
    {
        ep = default!;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var sep = text.LastIndexOf(':');
        if (sep <= 0 || sep >= text.Length - 1) return false;
        if (!IPAddress.TryParse(text[..sep], out var ip) || !int.TryParse(text[(sep + 1)..], out var port)) return false;
        if (port is < 1024 or > 65535 || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) return false;
        ep = new IPEndPoint(ip, port);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        wakeReconnect.Dispose();
        maskGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
