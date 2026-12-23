using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanDesk;
using LanDesk.Protocol;

internal static partial class TestSuiteProgram
{
    // Run twice, swapping the two explicit endpoints. No desktop hooks, clipboard,
    // stored peer identities, shell paths or general network discovery.
    private static async Task<int> WiredAsync(string role, IPAddress local, IPAddress remote, int port)
    {
        var listen = role == "receive";
        if (!listen && role != "send") return 2;
        var code = Console.ReadLine() ?? "";
        if (code.Length != 8 || !code.All(char.IsAsciiDigit)) return 2;
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timer.Token;
        var root = Directory.CreateTempSubdirectory("ld-direct-").FullName;
        try
        {
            using var identity = new Identity(MakeCert("CN=LanDeskTest"));
            using var listener = new TcpListener(local, port);
            if (listen) { listener.ExclusiveAddressUse = true; listener.Start(); Console.WriteLine("ready"); }
            using var tcp = listen ? await listener.AcceptTcpClientAsync(ct) : new TcpClient(new IPEndPoint(local, 0));
            if (!listen) await tcp.ConnectAsync(remote, port, ct);
            Assert(((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.Equals(remote), "unexpected peer");
            ConnectionRuntime.ConfigureKeepAlive(tcp);
            var pin = await Pairing.ExchangeAsync(tcp.GetStream(), listen, identity.Fingerprint, code, ct);
            using var tls = listen ? await PinnedTls.AcceptAsync(tcp.GetStream(), identity.Certificate, pin, ct) :
                await PinnedTls.ConnectAsync(tcp.GetStream(), identity.Certificate, pin, ct);
            Console.WriteLine($"authenticated {tls.SslProtocol}");
            // Keep the initial authenticated stream until a second connection
            // has completed the same ALPN, hello and consent as a promotion.
            using var replacement = listen ? await listener.AcceptTcpClientAsync(ct) : new TcpClient(new IPEndPoint(local, 0));
            if (!listen) await replacement.ConnectAsync(remote, port, ct);
            Assert(((IPEndPoint)replacement.Client.RemoteEndPoint!).Address.Equals(remote), "unexpected replacement peer");
            ConnectionRuntime.ConfigureKeepAlive(replacement);
            using var upgraded = listen
                ? await PinnedTls.AcceptAsync(replacement.GetStream(), identity.Certificate, [pin],
                    [PinnedTls.ControlProtocol, PinnedTls.DataProtocol, PinnedTls.UpgradeProtocol], ct)
                : await PinnedTls.ConnectAsync(replacement.GetStream(), identity.Certificate, [pin], PinnedTls.UpgradeProtocol, ct);
            Assert(upgraded.NegotiatedApplicationProtocol == PinnedTls.UpgradeProtocol, "wrong replacement protocol");
            var auth = new DataAuthorizations();
            var data = listen ? BoundedListener.RunEstablishedAsync(listener, async (client, token) =>
            {
                if (!((IPEndPoint)client.Client.RemoteEndPoint!).Address.Equals(remote)) return null;
                var stream = await PinnedTls.AcceptAsync(client.GetStream(), identity.Certificate, [pin],
                    [PinnedTls.DataProtocol], token);
                return new BoundedListener.AdmittedConnection(stream, await auth.AuthorizeAsync(stream, pin, token));
            }, ct) : Task.CompletedTask;
            var options = new TransferOptions(new DesktopPreferences
            {
                Inbox = root, ClipboardSyncOnCross = false, InputLimit = 16, IdleLimit = 48
            }, new TransferHistory(Path.Combine(root,"journal.json")), new ClipboardHistory(root));
            var clip = new VirtualClipboard();
            var agent = new MockEndpoint();
            var remoteId = Convert.ToHexString(pin);
            var topo = DeviceTopology.Empty.EnsureDevices(identity.FingerprintHex, [remoteId]);
            await using var files = new FileTransferSession(identity, options, listen ? auth : null,
                new IPEndPoint(remote, port), pin, clip.ReadSnapshot, () => clip.CurrentStamp,
                clip.PublishText, clip.PublishImage, clip.PublishFiles);
            var hello = await MeshCoordinator.ExchangeHelloAsync(upgraded, role, topo, port, ct);
            Assert(await MeshCoordinator.ConfirmSwitchAsync(upgraded, () => true, ct), "switch refused");
            tls.Dispose();
            Console.WriteLine($"upgraded {upgraded.SslProtocol}");
            Assert(hello.ListenPort == port && hello.RemoteName == (listen ? "send" : "receive"), "peer hello");
            var control = new ControlSession(remoteId, hello.Channel, agent,
                new MockMesh(identity.FingerprintHex, topo), Console.WriteLine, files);
            agent.OnInject = ev => control.PostLocalInput(new AgentPacket(AgentOp.Event,
                new InputEvent(InputKind.Applied, 0, 0, 0, ev.Sequence, Stopwatch.GetTimestamp())));
            files.ConnectionChanged(true);
            var run = control.RunAsync(ct);
            try
            {
                await WaitUntilAsync(() => options.ClipboardReady, 5000, "channels unavailable");
                var path = Path.Combine(root, "payload.bin");
                if (!listen)
                {
                    var random = RandomNumberGenerator.GetBytes(1024 * 1024);
                    using (var f = File.Create(path))
                        for (int i = 0; i < 128; i++) f.Write(random);
                    using var input = File.OpenRead(path);
                    var digest = Convert.ToHexString(SHA256.HashData(input));
                    clip.SetLocalText(digest);
                    await WaitUntilAsync(() => clip.LastPublishedText == "ready", 4000, "reverse clipboard");
                    var elapsed = Stopwatch.StartNew();
                    Assert(options.QueueFiles([path], manual: true, targetPeerPin: remoteId), "queue failed");
                    await WaitUntilAsync(() => options.Sending?.Stage == TransferStage.Transferring, 5000, "transfer not started");
                    control.PostLocalEdgeCross(EdgeDirection.Right, 30000, Stopwatch.GetTimestamp());
                    await WaitUntilAsync(() => agent.ActivateCount > 0, 1500, "activation");
                    int events = 0;
                    while (clip.LastPublishedText != "verified" && !ct.IsCancellationRequested && !run.IsCompleted)
                    {
                        control.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Motion, 3, -2, 0, 0, Stopwatch.GetTimestamp())));
                        events++;
                        await Task.Delay(8, ct);
                        Assert(control.HasActiveFocus, "input unexpectedly released under load");
                    }
                    Assert(clip.LastPublishedText == "verified" && events > 80, "no integrity acknowledgement");
                    Assert(!control.CanMigrate && control.LinkQuality != null, "active session migration or missing RTT");
                    Console.WriteLine(control.LinkQuality);
                    Console.WriteLine($"128 MiB, {elapsed.Elapsed.TotalSeconds:F2}s, {events} input samples");
                    await run.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert(agent.ReleaseCount != 0 && !control.HasActiveFocus, "disconnect did not release input");
                }
                else
                {
                    await WaitUntilAsync(() => clip.LastPublishedText?.Length == 64, 5000, "missing digest");
                    clip.SetLocalText("ready");
                    await WaitUntilAsync(() => options.LastReceipt is not null || run.IsCompleted, 55000, "no receipt");
                    using var result = File.OpenRead(path);
                    Assert(result.Length == 128L * 1024 * 1024 &&
                        Convert.ToHexString(SHA256.HashData(result)) == clip.LastPublishedText, "file integrity failure");
                    Assert(agent.InjectCount > 80, "no motion during transfer");
                    Console.WriteLine($"verified 128 MiB with SHA256 and {agent.InjectCount} synthetic motions");
                    clip.SetLocalText("verified");
                    await Task.Delay(600, ct);
                }
            }
            finally
            {
                await timer.CancelAsync();
                try { await Task.WhenAll(data, run); } catch (OperationCanceledException) { }
                await options.ClipboardHistory.FlushAsync();
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.ToString()); return 1; }
        finally { TryDeleteDir(root); }
    }
}
