using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace LanDesk;

internal sealed record DiscoveredHost(IPAddress Address, int Port, string Name, string PinPrefix);

/// <summary>
/// Multi-interface LAN discovery (Direct Ethernet APIPA 169.254.x.x, Wired LAN, Hotspot, and Wi-Fi).
/// Binds per-interface probe sockets so Windows never misroutes 169.254.x.x packets out virtual adapters.
/// Strictly produces untrusted candidate endpoints; all connections verify mutual-TLS SHA-256 pins.
/// </summary>
internal static class LanDiscovery
{
    internal const int DiscoveryPort = 44822;
    private const int SioUdpConnReset = -1744830452; // IOC_IN | IOC_VENDOR | 12 (0x9800000C)
    private const uint Magic = 0x4C444433; // LDD3
    private const byte KindPairQuery = 1;
    private const byte KindPairReply = 2;
    private const byte KindPeerQuery = 3;
    private const byte KindPeerReply = 4;
    internal const int PairQueryLength = 21;  // Magic(4) + Kind(1) + Nonce(16)
    internal const int PeerQueryLength = 53;  // Magic(4) + Kind(1) + Nonce(16) + FilterTag(32)
    internal const int PeerReplyLength = 59;  // Magic(4) + Kind(1) + Port(2) + Ip(4) + Nonce(16) + CandidateTag(32)

    internal static void IgnoreUdpConnReset(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    internal static bool IsTransientUdpError(SocketError error) => error is
        SocketError.ConnectionReset or SocketError.MessageSize or
        SocketError.NetworkReset or SocketError.HostUnreachable or SocketError.NetworkUnreachable;

    internal static IDisposable? StartResponder(int tcpPort, Func<string> displayName,
        byte[] ownPin, Func<bool> isPairing, Func<byte[][]> trustedPeers, Func<bool> isEnabled)
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            IgnoreUdpConnReset(udp);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            var cts = new CancellationTokenSource();
            var task = Task.Run(() => ServeAsync(udp, tcpPort, displayName, ownPin, isPairing, trustedPeers, isEnabled, cts.Token));
            return new ResponderHandle(udp, cts, task);
        }
        catch (SocketException)
        {
            udp?.Dispose();
            return null;
        }
    }

    private static async Task ServeAsync(UdpClient udp, int tcpPort, Func<string> displayName,
        byte[] ownPin, Func<bool> isPairing, Func<byte[][]> trustedPeers, Func<bool> isEnabled, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try { received = await udp.ReceiveAsync(token).ConfigureAwait(false); }
            catch (SocketException error) when (!token.IsCancellationRequested && IsTransientUdpError(error.SocketErrorCode))
            { continue; }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException)
            { break; }

            if (!isEnabled() || received.Buffer.Length < 6 ||
                BinaryPrimitives.ReadUInt32BigEndian(received.Buffer) != Magic)
                continue;

            // Dynamically reply with the physical local IPv4 matching the sender's subnet (avoids virtual APIPA adapters!).
            IPAddress? replyAddress;
            try { replyAddress = FindLocalAddressForRemote(received.RemoteEndPoint.Address); }
            catch (NetworkInformationException) { continue; } // An interface disappeared during enumeration.
            if (replyAddress is null) continue;

            var kind = received.Buffer[4];
            if (kind == KindPairQuery && isPairing() && received.Buffer.Length == PairQueryLength)
            {
                var nameBytes = Encoding.UTF8.GetBytes(DesktopPreferences.SanitizeName(displayName()));
                if (nameBytes.Length > 64) nameBytes = nameBytes[..64];
                var reply = new byte[32 + nameBytes.Length];
                BinaryPrimitives.WriteUInt32BigEndian(reply, Magic);
                reply[4] = KindPairReply;
                BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(5), (ushort)tcpPort);
                replyAddress.GetAddressBytes().CopyTo(reply, 7);
                received.Buffer.AsSpan(5, 16).CopyTo(reply.AsSpan(11));
                ownPin.AsSpan(0, 4).CopyTo(reply.AsSpan(27));
                reply[31] = (byte)nameBytes.Length;
                nameBytes.CopyTo(reply, 32);
                await SendReplyAsync(udp, replyAddress, reply, received.RemoteEndPoint, token).ConfigureAwait(false);
            }
            else if (kind == KindPeerQuery && received.Buffer.Length == PeerQueryLength)
            {
                var nonce = received.Buffer.AsSpan(5, 16);
                var tag = received.Buffer.AsSpan(21, 32);
                byte[][] peers;
                try { peers = trustedPeers(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                { continue; } // A temporarily unavailable trust store must never authorize a reply.
                var matched = false;
                foreach (var pin in peers)
                {
                    var expected = ComputePeerQueryTag(nonce, pin);
                    if (CryptographicOperations.FixedTimeEquals(expected, tag)) { matched = true; break; }
                }
                if (!matched) continue;
                var reply = BuildPeerReply(replyAddress, tcpPort, nonce, ownPin);
                await SendReplyAsync(udp, replyAddress, reply, received.RemoteEndPoint, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task SendReplyAsync(UdpClient listenerUdp, IPAddress replyAddress, byte[] reply,
        IPEndPoint remoteEndPoint, CancellationToken token)
    {
        try
        {
            // For 169.254.x.x (Direct Ethernet), bind an egress socket to the physical Ethernet IP so Windows never routes out a virtual APIPA adapter!
            if (ConnectionRuntime.IsApipa(remoteEndPoint.Address))
            {
                UdpClient? ethSender = null;
                try
                {
                    // Prefer binding (replyAddress, DiscoveryPort) with ReuseAddress so strict stateful firewalls match the outbound port 44822 flow!
                    ethSender = new UdpClient(AddressFamily.InterNetwork);
                    ethSender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    ethSender.Client.Bind(new IPEndPoint(replyAddress, DiscoveryPort));
                }
                catch (SocketException)
                {
                    ethSender?.Dispose();
                    ethSender = new UdpClient(new IPEndPoint(replyAddress, 0));
                }
                using (ethSender)
                {
                    await ethSender.SendAsync(reply, remoteEndPoint, token).ConfigureAwait(false);
                }
            }
            else
            {
                await listenerUdp.SendAsync(reply, remoteEndPoint, token).ConfigureAwait(false);
            }
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    internal static byte[] BuildPeerQuery(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ownPin)
    {
        var query = new byte[PeerQueryLength];
        BinaryPrimitives.WriteUInt32BigEndian(query, Magic);
        query[4] = KindPeerQuery;
        nonce.CopyTo(query.AsSpan(5, 16));
        ComputePeerQueryTag(nonce, ownPin).CopyTo(query.AsSpan(21, 32));
        return query;
    }

    internal static byte[] BuildPeerReply(IPAddress bindAddress, int tcpPort, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ownPin)
    {
        var ipBytes = bindAddress.GetAddressBytes();
        var reply = new byte[PeerReplyLength];
        BinaryPrimitives.WriteUInt32BigEndian(reply, Magic);
        reply[4] = KindPeerReply;
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(5), (ushort)tcpPort);
        ipBytes.CopyTo(reply, 7);
        nonce.CopyTo(reply.AsSpan(11, 16));
        ComputePeerReplyTag(nonce, ownPin, ipBytes, (ushort)tcpPort).CopyTo(reply.AsSpan(27, 32));
        return reply;
    }

    internal static bool TryParsePeerReply(ReadOnlySpan<byte> buf, ReadOnlySpan<byte> expectedNonce,
        ReadOnlySpan<byte> expectedHostPin, out IPAddress address, out int port)
    {
        address = IPAddress.None;
        port = 0;
        if (buf.Length != PeerReplyLength || BinaryPrimitives.ReadUInt32BigEndian(buf) != Magic ||
            buf[4] != KindPeerReply || !buf.Slice(11, 16).SequenceEqual(expectedNonce))
            return false;
        var parsedPort = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(5, 2));
        var ipSpan = buf.Slice(7, 4);
        var expectedTag = ComputePeerReplyTag(expectedNonce, expectedHostPin, ipSpan, parsedPort);
        if (!CryptographicOperations.FixedTimeEquals(buf.Slice(27, 32), expectedTag))
            return false;
        var parsedIp = new IPAddress(ipSpan);
        if (parsedPort < 1024 || IPAddress.IsLoopback(parsedIp))
            return false;
        address = parsedIp;
        port = parsedPort;
        return true;
    }

    internal static async Task<DiscoveredHost[]> DiscoverPairingHostsAsync(CancellationToken token)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        var query = new byte[PairQueryLength];
        BinaryPrimitives.WriteUInt32BigEndian(query, Magic);
        query[4] = KindPairQuery;
        nonce.CopyTo(query, 5);

        var gate = new object();
        var byPin = new Dictionary<string, DiscoveredHost>(StringComparer.OrdinalIgnoreCase);
        var sockets = OpenBoundProbeSockets();
        try
        {
            await SendProbesAsync(sockets, query, token).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(900));

            var readers = sockets.Select(entry => Task.Run(async () =>
            {
                while (!timeout.IsCancellationRequested)
                {
                    try
                    {
                        var received = await entry.Socket.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                        var buf = received.Buffer;
                        if (buf.Length < 32 || BinaryPrimitives.ReadUInt32BigEndian(buf) != Magic ||
                            buf[4] != KindPairReply || !buf.AsSpan(11, 16).SequenceEqual(nonce))
                            continue;
                        var port = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(5));
                        var ip = new IPAddress(buf.AsSpan(7, 4));
                        var prefix = Convert.ToHexString(buf.AsSpan(27, 4));
                        var nameLen = buf[31];
                        if (32 + nameLen != buf.Length) continue;
                        var name = DesktopPreferences.SanitizeName(Encoding.UTF8.GetString(buf, 32, nameLen));
                        var host = new DiscoveredHost(ip, port, name, prefix);
                        lock (gate)
                        {
                            if (!byPin.TryGetValue(prefix, out var existing) ||
                                ConnectionRuntime.EndpointPriority(ip) < ConnectionRuntime.EndpointPriority(existing.Address))
                            {
                                byPin[prefix] = host;
                            }
                        }
                    }
                    catch (SocketException error) when (!timeout.IsCancellationRequested && IsTransientUdpError(error.SocketErrorCode))
                    { continue; }
                    catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
                    { break; }
                }
            }, CancellationToken.None)).ToArray();

            await Task.WhenAll(readers).ConfigureAwait(false);
        }
        finally
        {
            foreach (var entry in sockets) entry.Socket.Dispose();
        }
        return byPin.Values
            .OrderBy(h => ConnectionRuntime.EndpointPriority(h.Address))
            .ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    internal static async Task<Dictionary<string, List<(IPAddress Address, int Port)>>> DiscoverTrustedPeersAsync(
        byte[] ownPin, IReadOnlyList<byte[]> targetPins, CancellationToken token, bool directOnly = false)
    {
        var results = new Dictionary<string, List<(IPAddress Address, int Port)>>(StringComparer.OrdinalIgnoreCase);
        if (targetPins.Count == 0) return results;

        var nonce = RandomNumberGenerator.GetBytes(16);
        var query = BuildPeerQuery(nonce, ownPin);

        var gate = new object();
        var directReady = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sockets = OpenBoundProbeSockets(directOnly);
        try
        {
            await SendProbesAsync(sockets, query, token).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(600));

            var readers = sockets.Select(entry => Task.Run(async () =>
            {
                while (!timeout.IsCancellationRequested)
                {
                    try
                    {
                        var received = await entry.Socket.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                        foreach (var pin in targetPins)
                        {
                            if (!TryParsePeerReply(received.Buffer, nonce, pin, out var ip, out var port) ||
                                !ip.Equals(received.RemoteEndPoint.Address) ||
                                (directOnly && !ConnectionRuntime.IsApipa(ip)))
                                continue;
                            var pinHex = Convert.ToHexString(pin);
                            var allDirect = false;
                            lock (gate)
                            {
                                if (!results.TryGetValue(pinHex, out var list))
                                {
                                    list = [];
                                    results[pinHex] = list;
                                }
                                if (!list.Any(e => e.Address.Equals(ip) && e.Port == port))
                                    list.Add((ip, port));
                                if (ConnectionRuntime.IsApipa(ip))
                                    directReady.Add(pinHex);
                                allDirect = directReady.Count >= targetPins.Count;
                            }
                            if (allDirect) { try { timeout.Cancel(); } catch { } }
                            break;
                        }
                    }
                    catch (SocketException error) when (!timeout.IsCancellationRequested && IsTransientUdpError(error.SocketErrorCode))
                    { continue; }
                    catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
                    { break; }
                }
            }, CancellationToken.None)).ToArray();

            await Task.WhenAll(readers).ConfigureAwait(false);
        }
        finally
        {
            foreach (var entry in sockets) entry.Socket.Dispose();
        }

        // Prioritize Direct Ethernet (169.254.x.x) > Wired LAN > Hotspot > Wi-Fi for every peer!
        foreach (var list in results.Values)
            list.Sort((a, b) => ConnectionRuntime.EndpointPriority(a.Address).CompareTo(ConnectionRuntime.EndpointPriority(b.Address)));

        return results;
    }

    private static List<(UdpClient Socket, IPAddress? Broadcast)> OpenBoundProbeSockets(bool directOnly = false)
    {
        var list = new List<(UdpClient, IPAddress?)>();
        var bindings = ConnectionRuntime.LocalBindings();
        foreach (var binding in bindings)
        {
            if (binding.IsVirtual || (directOnly && !binding.IsDirectEthernet)) continue;
            try
            {
                var udp = new UdpClient(new IPEndPoint(binding.Address, 0)) { EnableBroadcast = true };
                IgnoreUdpConnReset(udp);
                list.Add((udp, binding.Broadcast));
            }
            catch (SocketException) { }
        }
        if (!directOnly && list.Count == 0)
        {
            UdpClient? fallback = null;
            try
            {
                fallback = new UdpClient(AddressFamily.InterNetwork);
                fallback.EnableBroadcast = true;
                IgnoreUdpConnReset(fallback);
                fallback.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
                list.Add((fallback, null));
            }
            catch (SocketException) { fallback?.Dispose(); }
        }
        return list;
    }

    private static async Task SendProbesAsync(List<(UdpClient Socket, IPAddress? Broadcast)> sockets, byte[] query, CancellationToken token)
    {
        foreach (var (udp, bcast) in sockets)
        {
            if (bcast is not null)
            {
                try { await udp.SendAsync(query, new IPEndPoint(bcast, DiscoveryPort), token).ConfigureAwait(false); }
                catch (SocketException) { }
            }
            try { await udp.SendAsync(query, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort), token).ConfigureAwait(false); }
            catch (SocketException) { }
        }
    }

    private static byte[] ComputePeerQueryTag(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> peerPin)
    {
        var prefix = "landesk-peer-query-v3"u8;
        var input = new byte[prefix.Length + nonce.Length + peerPin.Length];
        prefix.CopyTo(input);
        nonce.CopyTo(input.AsSpan(prefix.Length));
        peerPin.CopyTo(input.AsSpan(prefix.Length + nonce.Length));
        return SHA256.HashData(input);
    }

    private static byte[] ComputePeerReplyTag(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> hostPin,
        ReadOnlySpan<byte> ipBytes, ushort port)
    {
        var prefix = "landesk-peer-reply-v3"u8;
        var input = new byte[prefix.Length + nonce.Length + hostPin.Length + 4 + 2];
        var pos = 0;
        prefix.CopyTo(input.AsSpan(pos)); pos += prefix.Length;
        nonce.CopyTo(input.AsSpan(pos)); pos += nonce.Length;
        hostPin.CopyTo(input.AsSpan(pos)); pos += hostPin.Length;
        ipBytes.CopyTo(input.AsSpan(pos)); pos += 4;
        BinaryPrimitives.WriteUInt16BigEndian(input.AsSpan(pos), port);
        return SHA256.HashData(input);
    }

    private static IPAddress? FindLocalAddressForRemote(IPAddress remote)
    {
        // Prefer our filtered physical LocalBindings() first so 169.254.x.x NEVER selects a virtual Wi-Fi Direct adapter!
        if (ConnectionRuntime.FindBestBindingForTarget(remote) is { } matched)
            return matched.Address;

        var remoteBytes = remote.GetAddressBytes();
        if (remoteBytes.Length != 4) return null;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up ||
                adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork ||
                    IPAddress.IsLoopback(unicast.Address) ||
                    unicast.IPv4Mask is not { } mask)
                    continue;
                var localBytes = unicast.Address.GetAddressBytes();
                var maskBytes = mask.GetAddressBytes();
                var match = true;
                for (var i = 0; i < 4; i++)
                {
                    if ((localBytes[i] & maskBytes[i]) != (remoteBytes[i] & maskBytes[i]))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return unicast.Address;
            }
        }
        return null;
    }

    private sealed class ResponderHandle(UdpClient udp, CancellationTokenSource cts, Task loop) : IDisposable
    {
        public void Dispose()
        {
            try { cts.Cancel(); } catch { }
            try { udp.Dispose(); } catch { }
            try { loop.Wait(250); } catch { }
            cts.Dispose();
        }
    }
}
