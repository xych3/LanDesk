using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using LanDesk;
using LanDesk.Transfer;

internal static partial class TestSuiteProgram
{
    private static int RunResilience()
    {
        RunSync("Pairing: EndPair survives saturated IPC queue",
            () => TestPairBackpressureAsync().GetAwaiter().GetResult());
        RunSync("Resilience: UDP discovery disables WSAECONNRESET and survives transient socket errors",
            () => TestUdpDiscoveryResilienceAsync().GetAwaiter().GetResult());
        RunSync("Resilience: BoundedListener isolates per-connection admission faults",
            () => TestBoundedListenerFaultIsolationAsync().GetAwaiter().GetResult());
        RunSync("Resilience: PairingDialog regeneration and tab switching serialize EndPair before next Pair",
            TestPairingDialogRegeneration);
        RunSync("Resilience: WindowsInbox commits >MAX_PATH nested folders, preserves ZoneId=3 and rejects junctions",
            TestLongNestedPathAndJunctionRejection);
        return failed == 0 ? 0 : 1;
    }

    private static async Task TestPairBackpressureAsync()
    {
        var queue = Channel.CreateBounded<CoreClient.Request>(1);
        var client = new CoreClient();
        typeof(CoreClient).GetField("requests", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, queue);
        var poll = client.SendAsync(new(CoreOp.Poll));
        var id = Guid.NewGuid();
        var end = client.SendAsync(new(CoreOp.EndPair, Id: id));
        Assert(!end.IsCompleted, "pair cancellation was discarded when queue filled");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var first = await queue.Reader.ReadAsync(deadline.Token);
        first.Done.SetResult(true);
        var second = await queue.Reader.ReadAsync(deadline.Token);
        Assert(second.Command.Op == CoreOp.EndPair && second.Command.Id == id, "wrong pairing session stopped");
        second.Done.SetResult(true);
        Assert(await poll && await end, "end acknowledgement lost");
        var pending = client.SendAsync(new(CoreOp.Poll));
        var canceled = client.SendAsync(new(CoreOp.EndPair, Id: id));
        queue.Writer.TryComplete();
        (await queue.Reader.ReadAsync(deadline.Token)).Done.SetResult(false);
        Assert(!await pending && !await canceled.WaitAsync(deadline.Token), "closed queue left a stuck pair");
    }

    private static async Task TestUdpDiscoveryResilienceAsync()
    {
        Assert(LanDiscovery.IsTransientUdpError(SocketError.ConnectionReset), "ConnectionReset must be transient");
        Assert(LanDiscovery.IsTransientUdpError(SocketError.MessageSize), "MessageSize must be transient");
        Assert(LanDiscovery.IsTransientUdpError(SocketError.NetworkReset), "NetworkReset must be transient");
        Assert(!LanDiscovery.IsTransientUdpError(SocketError.OperationAborted), "OperationAborted must stop responder");
        Assert(!LanDiscovery.IsTransientUdpError(SocketError.Interrupted), "Interrupted must stop responder");

        using var server = new UdpClient(AddressFamily.InterNetwork);
        LanDiscovery.IgnoreUdpConnReset(server);
        server.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        server.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));

        IPEndPoint closedPeer;
        using (var ephemeral = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            closedPeer = (IPEndPoint)ephemeral.Client.LocalEndPoint!;

        // Replying to an already-closed ephemeral port triggers ICMP Port Unreachable on Windows.
        // With SIO_UDP_CONNRESET disabled, the next ReceiveAsync must remain alive instead of throwing 10054.
        await server.SendAsync(new byte[] { 1, 2, 3, 4 }, closedPeer);
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await Task.Delay(50);
        await sender.SendAsync("PING"u8.ToArray(), (IPEndPoint)server.Client.LocalEndPoint!);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var received = await server.ReceiveAsync(cts.Token);
        Assert(received.Buffer.SequenceEqual("PING"u8.ToArray()), "UDP socket failed to receive after closed-peer send");
    }

    private static async Task TestBoundedListenerFaultIsolationAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var attempts = 0;
        var secondServed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = BoundedListener.RunEstablishedAsync(listener, (client, token) =>
        {
            var n = Interlocked.Increment(ref attempts);
            if (n == 1)
                throw new InvalidOperationException("Simulated pairing cap failure on single inbound client");
            var stream = client.GetStream();
            return Task.FromResult<BoundedListener.AdmittedConnection?>(new BoundedListener.AdmittedConnection(stream, async ct =>
            {
                await stream.WriteAsync("OK"u8.ToArray(), ct);
                secondServed.TrySetResult();
            }));
        }, cts.Token);

        // Connection 1 causes an unhandled InvalidOperationException inside admit; listener must survive.
        using (var bad = new TcpClient())
        {
            await bad.ConnectAsync(endpoint, cts.Token);
            var buf = new byte[1];
            try
            {
                var n = await bad.GetStream().ReadAsync(buf, cts.Token);
                Assert(n == 0, "Faulting inbound admission should close the bad client without sending data");
            }
            catch (IOException) { }
        }

        // Connection 2 must still be accepted and served cleanly.
        using (var good = new TcpClient())
        {
            await good.ConnectAsync(endpoint, cts.Token);
            var reply = new byte[2];
            await good.GetStream().ReadExactlyAsync(reply, cts.Token);
            Assert(reply.SequenceEqual("OK"u8.ToArray()), "Healthy connection did not receive reply after earlier fault");
        }

        await secondServed.Task.WaitAsync(cts.Token);
        await cts.CancelAsync();
        await run;
        Assert(attempts == 2, $"Expected 2 inbound admissions, got {attempts}");
    }

    private static void TestPairingDialogRegeneration()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var client = new CoreClient();
        var reqField = typeof(CoreClient).GetField("requests", flags)!;
        var reqType = typeof(CoreClient).GetNestedType("Request", flags)!;
        var cmdProp = reqType.GetProperty("Command")!;
        var doneProp = reqType.GetProperty("Done")!;
        var pairField = typeof(CoreClient).GetField("pair", flags)!;

        // Wire a synthetic CoreClient request pump enforcing CoreHost's exact invariant:
        // only one active pairing at a time, and EndPair takes a brief async teardown window.
        var chCreate = typeof(Channel).GetMethods()
            .First(m => m.Name == "CreateUnbounded" && m.GetParameters().Length == 0)
            .MakeGenericMethod(reqType);
        var queue = chCreate.Invoke(null, null)!;
        var reader = queue.GetType().GetProperty("Reader")!.GetValue(queue)!;
        var writer = queue.GetType().GetProperty("Writer")!.GetValue(queue)!;
        reqField.SetValue(client, queue);

        var log = new List<string>();
        Guid? hostActiveId = null;
        var codeSeq = 10000000;
        var pumpStop = new CancellationTokenSource();
        var pump = Task.Run(async () =>
        {
            var waitMethod = reader.GetType().GetMethod("WaitToReadAsync")!;
            var tryReadMethod = reader.GetType().GetMethod("TryRead")!;
            while (!pumpStop.IsCancellationRequested)
            {
                bool hasMore;
                try
                {
                    var vt = (ValueTask<bool>)waitMethod.Invoke(reader, [pumpStop.Token])!;
                    hasMore = await vt;
                }
                catch (OperationCanceledException) { break; }
                if (!hasMore) break;
                var args = new object?[] { null };
                while ((bool)tryReadMethod.Invoke(reader, args)!)
                {
                    var req = args[0]!;
                    var cmd = (CoreCommand)cmdProp.GetValue(req)!;
                    var done = (TaskCompletionSource<bool>)doneProp.GetValue(req)!;
                    if (cmd.Op == CoreOp.Pair)
                    {
                        if (hostActiveId is not null)
                        {
                            lock (log) log.Add("REJECT_OVERLAP");
                            done.TrySetResult(false);
                            continue;
                        }
                        hostActiveId = cmd.Id;
                        var nextCode = (++codeSeq).ToString("D8");
                        lock (log) log.Add("PAIR:" + nextCode);
                        done.TrySetResult(true);
                        // Push simulated pairing code callback back into CoreClient.pair.Report
                        var activeWait = pairField.GetValue(client);
                        if (activeWait is not null)
                        {
                            var report = (Action<ConnectionState>)activeWait.GetType().GetProperty("Report")!.GetValue(activeWait)!;
                            report(new ConnectionState(ConnectionPhase.Pairing, "等待输入配对码",
                                Code: nextCode, PairingAttemptsLeft: 3,
                                PairingExpiresTick: Stopwatch.GetTimestamp() + Stopwatch.Frequency * 300));
                        }
                    }
                    else if (cmd.Op == CoreOp.EndPair)
                    {
                        await Task.Delay(20); // Simulate CoreHost awaiting pairingTask teardown
                        if (hostActiveId == cmd.Id) hostActiveId = null;
                        lock (log) log.Add("END");
                        done.TrySetResult(true);
                    }
                    else
                    {
                        done.TrySetResult(true);
                    }
                }
            }
        });

        try
        {
            using var dlg = new PairingDialog(client, IPAddress.Parse("192.0.2.10"), 44821, lanDiscoveryEnabled: false);
            dlg.StartPosition = FormStartPosition.Manual;
            dlg.Location = new Point(-2400, -2400);
            dlg.Show();

            var codeLabel = (Label)typeof(PairingDialog).GetField("codeLabel", flags)!.GetValue(dlg)!;
            var statusLabel = (Label)typeof(PairingDialog).GetField("offerStatusLabel", flags)!.GetValue(dlg)!;
            var modeSeg = (DeskSegmented)typeof(PairingDialog).GetField("modeSeg", flags)!.GetValue(dlg)!;
            var startOffer = typeof(PairingDialog).GetMethod("StartOfferAsync", flags)!;

            void PumpUntil(Func<bool> cond, int ms, string err)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < ms)
                {
                    Application.DoEvents();
                    if (cond()) return;
                    Thread.Sleep(10);
                }
                Assert(cond(), err);
            }

            PumpUntil(() => codeLabel.Text == "1000  0001", 2000, $"Initial pairing code missing: '{codeLabel.Text}'");

            // Click "重新生成" three times back-to-back on the UI thread!
            startOffer.Invoke(dlg, null);
            startOffer.Invoke(dlg, null);
            startOffer.Invoke(dlg, null);

            PumpUntil(() => codeLabel.Text == "1000  0002" && !statusLabel.Text.Contains("已有配对"), 3000,
                $"Regeneration failed: code='{codeLabel.Text}', status='{statusLabel.Text}'");

            // Switch to Join tab and back to Offer tab rapidly
            modeSeg.SelectedIndex = 1;
            Application.DoEvents();
            modeSeg.SelectedIndex = 0;

            PumpUntil(() => codeLabel.Text == "1000  0003" && !statusLabel.Text.Contains("已有配对") && !statusLabel.Text.Contains("无法开始"),
                3000, $"Tab switch back failed: code='{codeLabel.Text}', status='{statusLabel.Text}'");

            dlg.Close();
            PumpUntil(() => hostActiveId is null, 2000, "Closing dialog did not end active pairing on host");

            lock (log)
            {
                Assert(!log.Contains("REJECT_OVERLAP"), $"Host saw overlapping Pair before EndPair: {string.Join(", ", log)}");
            }
        }
        finally
        {
            pumpStop.Cancel();
            writer.GetType().GetMethod("TryComplete")!.Invoke(writer, [null]);
            try { pump.Wait(2000); } catch { }
            pumpStop.Dispose();
        }
    }

    private static void TestLongNestedPathAndJunctionRejection()
    {
        var root = Directory.CreateTempSubdirectory("ld-long-inbox-").FullName;
        var inboxDir = Directory.CreateDirectory(Path.Combine(root, "inbox")).FullName;
        var outsideDir = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        try
        {
            var peer = RandomNumberGenerator.GetBytes(32);
            var payload = Encoding.UTF8.GetBytes("Long nested NTFS payload with Mark of the Web " + new string('Z', 2048));
            var relPath = string.Join('/', Enumerable.Range(1, 8).Select(i => $"deep_segment_{i:D2}_abcdefghijklmno")) + "/report_final.pdf";
            var fullExpected = Path.Combine(inboxDir, relPath.Replace('/', '\\'));
            Assert(fullExpected.Length > 300, $"Expected >300 char path, got {fullExpected.Length}");

            var offer = new FileOffer(Guid.NewGuid(), relPath, payload.Length, SHA256.HashData(payload),
                ZoneId: 3, BatchId: Guid.NewGuid(), BatchIndex: 0, BatchCount: 2);
            offer.Validate();

            using var inbox = new WindowsInbox(inboxDir);
            foreach (var invalid in new[] { "a/../b", "a//b", "a/b.", @"a\b", "a/b:stream" })
            {
                try { inbox.EnsureDirectory(invalid); throw new Exception("invalid directory accepted"); }
                catch (InvalidDataException) { }
            }
            Assert(!Directory.Exists(Path.Combine(inboxDir, "a")), "invalid path created a partial hierarchy");
            var rootMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 1. First commit of >300-char nested path with ZoneId=3
            string committed1;
            using (var partial1 = inbox.OpenPartial(offer, peer))
            {
                partial1.Write(payload);
                partial1.Flush(true);
                committed1 = inbox.Commit(partial1, offer, peer, rootMap);
            }
            var full1 = @"\\?\" + Path.Combine(inboxDir, committed1);
            Assert(File.Exists(full1) && File.ReadAllBytes(full1).SequenceEqual(payload), "Long nested file commit content mismatch");
            var zone1 = File.ReadAllText(full1 + ":Zone.Identifier");
            Assert(zone1.Contains("ZoneId=3", StringComparison.Ordinal), $"ZoneId=3 lost on long nested commit: {zone1}");

            // 2. Second commit to same >300-char nested directory collides safely -> "report_final (1).pdf"
            var offer2 = offer with { Id = Guid.NewGuid(), BatchIndex = 1 };
            string committed2;
            using (var partial2 = inbox.OpenPartial(offer2, peer))
            {
                partial2.Write(payload);
                partial2.Flush(true);
                committed2 = inbox.Commit(partial2, offer2, peer, rootMap);
            }
            Assert(committed2.EndsWith("report_final (1).pdf", StringComparison.OrdinalIgnoreCase),
                $"Expected collision suffix on long nested path, got '{committed2}'");
            var full2 = @"\\?\" + Path.Combine(inboxDir, committed2);
            Assert(File.Exists(full2) && File.ReadAllBytes(full2).SequenceEqual(payload), "Long nested collision file missing");

            // 3. Reparse point / NTFS junction inside Inbox must be rejected by EnsureDirectory & Commit
            var junctionParent = Directory.CreateDirectory(Path.Combine(inboxDir, "RealRoot")).FullName;
            var junctionPath = Path.Combine(junctionParent, "LinkEscape");
            var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{outsideDir}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            });
            mklink!.WaitForExit(5000);
            Assert(mklink.ExitCode == 0 && Directory.Exists(junctionPath), "Failed to create test NTFS junction");

            var blocked = false;
            try { inbox.EnsureDirectory("RealRoot/LinkEscape/Sub"); }
            catch (IOException) { blocked = true; }
            Assert(blocked, "EnsureDirectory traversed an NTFS junction!");

            var escapeOffer = new FileOffer(Guid.NewGuid(), "RealRoot/LinkEscape/pwn.txt", payload.Length, SHA256.HashData(payload));
            var commitBlocked = false;
            using (var partial3 = inbox.OpenPartial(escapeOffer, peer))
            {
                partial3.Write(payload);
                partial3.Flush(true);
                try { inbox.Commit(partial3, escapeOffer, peer); }
                catch (IOException) { commitBlocked = true; }
            }
            Assert(commitBlocked && !File.Exists(Path.Combine(outsideDir, "pwn.txt")), "Commit escaped Inbox through NTFS junction!");
        }
        finally
        {
            try
            {
                var junction = Path.Combine(inboxDir, "RealRoot", "LinkEscape");
                if (Directory.Exists(junction)) Directory.Delete(junction, recursive: false);
            }
            catch { }
            try { Directory.Delete(@"\\?\" + root, recursive: true); } catch { }
        }
    }
}
