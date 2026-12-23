using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanDesk;
using LanDesk.Protocol;

internal static partial class TestSuiteProgram
{
    private static void LinkPolicy()
    {
        const string lan = "192.0.2.10:44821", direct = "169.254.1.2:44821";
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new DesktopPreferences().WithPeerEndpoint(id, direct).WithPeerEndpoint(id, lan)
                .WithPeerEndpoint(id, direct).Save(path, validateInbox: false);
            var saved = DesktopPreferences.Load(path);
            Assert(saved.PeerEndpoints?[id] == lan && saved.DirectEndpoints?[id] == direct, "lost a route on fallback");
            var removed = saved.WithoutPeer(id);
            Assert(removed.PeerEndpoints?.Count == 0 && removed.DirectEndpoints?.Count == 0, "stale route after unpair");
        }
        finally { File.Delete(path); }
        var samples = new LinkSamples();
        for (int i = 1; i <= 4; i++)
        {
            long tick = i * Stopwatch.Frequency;
            samples.Track(7, (ulong)i, tick);
            samples.Accept(8, (ulong)i, tick);
            samples.Accept(7, (ulong)i, tick + Stopwatch.Frequency * (i == 4 ? 60 : 2) / 1000);
            samples.Accept(7, (ulong)i, tick);
        }
        Assert(samples.Summary == "RTT 2 ms · P95 60 ms", "out of order or duplicate RTT");
        Assert(FirewallHelper.IncludesPort("80,44820-44822", 44821) &&
            !FirewallHelper.IncludesPort("44822", 44821) && FirewallHelper.AllSources("*") &&
            !FirewallHelper.AllSources("192.0.2.10"), "firewall port or source filter");
    }

    private static async Task UpgradeHandshakeAsync()
    {
        using var a = MakeCert("CN=Source");
        using var b = MakeCert("CN=Destination");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var live = await PairedLoopbackSession.CreateAsync(syncOnCross: false);
        await WaitUntilAsync(() => live.CtrlA.CanMigrate && live.CtrlB.CanMigrate, 6500, "idle route never became eligible");
        foreach (var (left, right) in new[] { (false,true), (true,false), (true,true) })
        {
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            using var accepted = await listener.AcceptTcpClientAsync(token);
            var server = PinnedTls.AcceptAsync(accepted.GetStream(), b, [a.GetCertHash(HashAlgorithmName.SHA256)],
                [PinnedTls.ControlProtocol, PinnedTls.DataProtocol, PinnedTls.UpgradeProtocol], token);
            using var tx = await PinnedTls.ConnectAsync(client.GetStream(), a, [b.GetCertHash(HashAlgorithmName.SHA256)],
                PinnedTls.UpgradeProtocol, token);
            using var rx = await server;
            var topo = DeviceTopology.Empty.EnsureDevices(live.PinAHex, [live.PinBHex]);
            await Task.WhenAll(MeshCoordinator.ExchangeHelloAsync(tx, "sender", topo, 46211, token),
                MeshCoordinator.ExchangeHelloAsync(rx, "receiver", topo, 46212, token));
            var results = await Task.WhenAll(MeshCoordinator.ConfirmSwitchAsync(tx, () => left, token),
                MeshCoordinator.ConfirmSwitchAsync(rx, () => right, token));
            Assert(results.All(ok => ok == (left && right)), "unilateral or declined upgrade");
            if (!results[0])
            {
                var marker = Guid.NewGuid().ToString("N");
                live.ClipA.SetLocalText(marker);
                await WaitUntilAsync(() => live.ClipB.LastPublishedText == marker, 2500, "refusal interrupted original clipboard");
            }
        }
    }
}
