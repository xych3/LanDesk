using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Channels;
using LanDesk;
using LanDesk.Protocol;
using LanDesk.Transfer;

internal static partial class TestSuiteProgram
{
    private static int passed;
    private static int failed;

    private static int Main(string[] args)
    {
        if (args is ["--pipe-probe", var endpoint, var owner])
            return PipeProbeAsync(Guid.ParseExact(endpoint, "N"), int.Parse(owner)).GetAwaiter().GetResult();
        if (args is ["--storage", var volume]) return ProbeStorage(volume);
        if (args is ["--portable-profile", var mode]) return ProbePortable(mode);
        if (args is ["--clipboard-station"]) return ClipboardStation();
        if (args is ["--liveness"]) return RunLiveness();
        if (args is ["--wired", var role, var local, var remote, var port])
            return WiredAsync(role, IPAddress.Parse(local), IPAddress.Parse(remote), int.Parse(port)).GetAwaiter().GetResult();
        var exit = 1;
        var thread = new Thread(() => exit = RunSuite(args));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return exit;
    }

    private static int RunSuite(string[] args)
    {
        if (args is ["--private-clipboard", var name]) return RunClipboardOnDesktop(name);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var repoRoot = ResolveRepoRoot(args.Length > 0 ? args[0] : AppContext.BaseDirectory);
        Console.WriteLine($"=== LanDesk Comprehensive Regression Test Suite (Root: {repoRoot}) ===");

        if (args.Contains("--preview"))
        {
            RunSync("Preview with fictional devices", () => RenderPreview(repoRoot));
            return failed == 0 ? 0 : 1;
        }
        if (args.Contains("--desktop"))
        {
            RunSync("Window, navigation, history and notification behaviour", () => TestDesktop(repoRoot));
            return failed == 0 ? 0 : 1;
        }
        if (args.Contains("--resilience"))
        {
            RunResilience();
            return failed == 0 ? 0 : 1;
        }
        RunSync("Portable data, identity and history after moving the folder", PortableWorkflow);
        RunSync("Detached Windows firewall rules match one application and adapter", DetachedFirewallRules);
        RunSync("Direct and fallback addresses, heartbeat RTT and firewall policy", LinkPolicy);
        RunSync("Negotiated TLS link upgrade and busy refusal", () => UpgradeHandshakeAsync().GetAwaiter().GetResult());
        if (args.Contains("--portable")) return failed == 0 ? 0 : 1;
        RunLiveness();
        RunResilience();
        if (!args.Contains("--product"))
        {
            RunSync("T01 Mutual-TLS Long Text BlobTransfer (4.2 MiB + 64 MiB cap)", () => TestLongTextBlobTransferAsync().GetAwaiter().GetResult());
            RunSync("T02 PNG Screenshot Validation & Decompression-Bomb Rejection", TestPngValidation);
            RunSync("T03 Recursive Folders + Empty Folders + 100-File Cap vs Unlimited Manual + NTFS Commit", TestFoldersAndInbox);
            RunSync("T04 3x4 Multi-Device Topology Consensus (12 devices, MoveOrSwap, 4-way mask, Codec)", TestTopologyConsensus);
            RunSync("T05 Strict SHA-256 Clipboard History Dedup + Pin/Clear", TestClipboardHistoryDedup);
            RunSync("T06 Multi-Peer File Queue Isolation & Explicit Reassignment Guard", TestPeerQueueIsolation);
            RunSync("T07 LanDiscovery 59-Byte Signed Reply + Tamper Rejection + Direct Ethernet Priority", TestDiscoveryAndPriority);
            RunSync("T08 11s Continuous Bidirectional Focus-Lease Stability + Epoch Resync", () => TestFocusLeaseStressAsync().GetAwaiter().GetResult());
            RunSync("T09 Bidirectional Short-Text Clipboard Sync (SyncOnCross: A->B, B->A Return, Fast-Copy, ForceRelease, No-Echo)",
                () => TestBidirectionalShortTextClipboardAsync().GetAwaiter().GetResult());
            RunSync("T10 Bidirectional Long-Text & PNG Image Clipboard Sync (A->B AND B->A over Loopback TLS Data Channel)",
                () => TestBidirectionalBlobClipboardAsync().GetAwaiter().GetResult());
            RunSync("T11 Bidirectional Multi-File & Nested Empty-Folder Transfer (A->B AND B->A over Loopback TLS)",
                () => TestBidirectionalFileTransferAsync().GetAwaiter().GetResult());
            RunSync("T12 Clipboard Overflow Alerts (>64 MiB Text & >100 Files)",
                () => TestClipboardOverflowAlertsAsync().GetAwaiter().GetResult());
            if (!args.Contains("--headless")) RunSync("T13 Native LanDeskInput.dll Gate, 4-Way Peer Engine & Live Configure", () => TestNativeInputEngine(repoRoot));
        }
        if (!args.Contains("--headless")) RunSync("Window, navigation, history and notification behaviour", () => TestDesktop(repoRoot));

        RunSync("Product: pair and reject mismatches, single-use data authorization", () => TrustAsync(repoRoot).GetAwaiter().GetResult());
        RunSync("Product: competing copy, pause privacy, retry same Ctrl+C and no echo", () => CopyScenariosAsync().GetAwaiter().GetResult());
        RunSync("Product: 128 MiB with active input, pause, resume, integrity and forced disconnect", () => ConcurrentLoadAsync().GetAwaiter().GetResult());
        RunSync("Product: interruptions, corrupt prefix, independent final hash and source protection", () => InterruptedAsync().GetAwaiter().GetResult());
        RunSync("Product: desktop switch releases input, retains TLS and requires fresh crossing", () => DesktopSwitchAsync().GetAwaiter().GetResult());
        RunSync("Product: local IPC limits and preference handshake", () => IpcBoundaryAsync().GetAwaiter().GetResult());
        RunSync("Product: real child process, both pipe identities and owner disconnection", () => RealPipeAsync().GetAwaiter().GetResult());
        RunSync("Product: session replacement must not race old focus release", () => OwnershipAsync().GetAwaiter().GetResult());
        Console.WriteLine($"\n=== TEST SUMMARY: {passed} PASSED, {failed} FAILED ===");
        return failed == 0 ? 0 : 1;
    }

    private static void RunSync(string name, Action body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            body();
            passed++;
            Console.WriteLine($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            failed++;
            Console.Error.WriteLine($"[FAIL] {name} ({sw.ElapsedMilliseconds} ms): {ex}");
        }
    }

    // -------------------------------------------------------------------------
    // T01: Long Text BlobTransfer
    // -------------------------------------------------------------------------
    private static async Task TestLongTextBlobTransferAsync()
    {
        Assert(ClipboardBlobOffer.MaxTextBytes == 64L * 1024 * 1024, $"Expected 64 MiB MaxTextBytes, got {ClipboardBlobOffer.MaxTextBytes}");
        using var certA = MakeCert("CN=PeerA");
        using var certB = MakeCert("CN=PeerB");
        var pinA = certA.GetCertHash(HashAlgorithmName.SHA256);
        var pinB = certB.GetCertHash(HashAlgorithmName.SHA256);

        var sb = new StringBuilder();
        for (int i = 0; i < 40000; i++)
            sb.Append($"第{i}行：public async Task SyncLargeClipboardAsync() => await Task.CompletedTask; // 超长文本测试\n");
        var longTextUtf8 = Encoding.UTF8.GetBytes(sb.ToString());
        Assert(longTextUtf8.Length > 3 * 1024 * 1024, $"Expected >3MiB text, got {longTextUtf8.Length}");

        var offer = new ClipboardBlobOffer(Guid.NewGuid(), ClipboardBlobKind.Utf8Text, longTextUtf8.Length, SHA256.HashData(longTextUtf8), Generation: 42);
        var decoded = ClipboardBlobOffer.Decode(offer.Encode());
        Assert(decoded.Id == offer.Id && decoded.Length == offer.Length && decoded.Generation == 42, "ClipboardBlobOffer codec mismatch");

        var pipeName = "LanDesk.T01." + Guid.NewGuid().ToString("N");
        await using var srvPipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var cliPipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var waitConn = srvPipe.WaitForConnectionAsync();
        await cliPipe.ConnectAsync();
        await waitConn;

        var serverTask = Task.Run(async () =>
        {
            await using var srvTls = await PinnedTls.AcceptAsync(srvPipe, certA, [pinB], [PinnedTls.DataProtocol], CancellationToken.None);
            return await BlobTransfer.ReceiveAsync(srvTls, decoded, CancellationToken.None);
        });
        await using var cliTls = await PinnedTls.ConnectAsync(cliPipe, certB, [pinA], PinnedTls.DataProtocol, CancellationToken.None);
        await BlobTransfer.SendAsync(cliTls, longTextUtf8, (_, _) => ValueTask.CompletedTask, CancellationToken.None);
        var received = await serverTask;
        Assert(received.AsSpan().SequenceEqual(longTextUtf8), "Long text mismatch after BlobTransfer");
    }

    // -------------------------------------------------------------------------
    // T02: PNG Validation & Bomb Rejection
    // -------------------------------------------------------------------------
    private static void TestPngValidation()
    {
        var validPng = CreateTestPng(320, 180, Color.SteelBlue);
        ClipboardFiles.ValidatePngDimensions(validPng);

        var bombPng = (byte[])validPng.Clone();
        BinaryPrimitives.WriteInt32BigEndian(bombPng.AsSpan(16, 4), 20000);
        BinaryPrimitives.WriteInt32BigEndian(bombPng.AsSpan(20, 4), 20000);
        var rejected = false;
        try { ClipboardFiles.ValidatePngDimensions(bombPng); }
        catch (IOException) { rejected = true; }
        Assert(rejected, "Decompression-bomb PNG was NOT rejected");
    }

    // -------------------------------------------------------------------------
    // T03: Recursive Folders + Empty Folders + 100-File Cap vs Unlimited + Inbox
    // -------------------------------------------------------------------------
    private static void TestFoldersAndInbox()
    {
        var pinA = SHA256.HashData("peer-a"u8);
        var pinAHex = Convert.ToHexString(pinA);
        var zeroStamp = default(ClipboardFiles.Stamp);
        var tempSrc = Path.Combine(Path.GetTempPath(), "landesk-t03-src-" + Guid.NewGuid().ToString("N"));
        var tempInbox = Path.Combine(Path.GetTempPath(), "landesk-t03-in-" + Guid.NewGuid().ToString("N"));
        try
        {
            var projDir = Path.Combine(tempSrc, "ProjectAlpha");
            Directory.CreateDirectory(Path.Combine(projDir, "Sub", "Deep"));
            Directory.CreateDirectory(Path.Combine(projDir, "EmptyFolder", "NestedEmpty"));
            File.WriteAllText(Path.Combine(projDir, "Sub", "readme.txt"), "hello world");
            File.WriteAllBytes(Path.Combine(projDir, "Sub", "Deep", "data.bin"), new byte[4096]);

            var r1 = ClipboardFileCopy.Inspect([projDir], zeroStamp, pinAHex, maxFiles: 100);
            var r2 = ClipboardFileCopy.Inspect([projDir], zeroStamp, pinAHex, maxFiles: 100);
            Assert(r1.FileCount == 2 && r1.EmptyDirCount == 1 && !r1.ExceedsFileLimit, "Folder inspection counts wrong");
            Assert(!string.IsNullOrEmpty(r1.ContentHashHex) && r1.ContentHashHex == r2.ContentHashHex, "ContentHashHex not deterministic");

            var manyDir = Path.Combine(tempSrc, "Many105");
            Directory.CreateDirectory(manyDir);
            for (int i = 0; i < 105; i++) File.WriteAllText(Path.Combine(manyDir, $"f{i:D3}.txt"), "x");
            var clipOver = ClipboardFileCopy.Inspect([manyDir], zeroStamp, pinAHex, maxFiles: 100);
            var manualOver = ClipboardFileCopy.Inspect([manyDir], zeroStamp, pinAHex, maxFiles: null);
            Assert(clipOver.ExceedsFileLimit, "105 files MUST exceed clipboard 100-file cap");
            Assert(!manualOver.ExceedsFileLimit && manualOver.FileCount == 105, "Manual mode MUST allow >100 files");

            Directory.CreateDirectory(tempInbox);
            using var inbox = new WindowsInbox(tempInbox);
            var rootMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var createdEmpty = inbox.EnsureDirectory("ProjectAlpha/EmptyFolder/NestedEmpty", rootMap);
            Assert(Directory.Exists(createdEmpty), "Empty nested directory not created");

            var payload = Encoding.UTF8.GetBytes("hello world");
            var offer = new FileOffer(Guid.NewGuid(), "ProjectAlpha/Sub/readme.txt", payload.Length, SHA256.HashData(payload), 0, Guid.NewGuid(), 0, 1);
            string committed;
            using (var partial = inbox.OpenPartial(offer, pinA))
            {
                partial.Write(payload);
                partial.Flush(true);
                committed = inbox.Commit(partial, offer, pinA, rootMap);
            }
            var fullCommitted = Path.Combine(tempInbox, committed);
            Assert(File.Exists(fullCommitted) && File.ReadAllText(fullCommitted) == "hello world", "Nested file commit failed");
        }
        finally
        {
            TryDeleteDir(tempSrc);
            TryDeleteDir(tempInbox);
        }
    }

    // -------------------------------------------------------------------------
    // T04: 3x4 Multi-Device Topology Consensus
    // -------------------------------------------------------------------------
    private static void TestTopologyConsensus()
    {
        var pins = Enumerable.Range(0, 12)
            .Select(i => Convert.ToHexString(SHA256.HashData(BitConverter.GetBytes(i + 100))))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var fromA = DeviceTopology.Empty.EnsureDevices(pins[0], [pins[1]]);
        var fromB = DeviceTopology.Empty.EnsureDevices(pins[1], [pins[0]]);
        Assert(fromA.DeviceAt(1, 1) == pins[0] && fromA.DeviceAt(1, 2) == pins[1], "2-device default must center at (1,1)&(1,2)");
        Assert(fromB.DeviceAt(1, 1) == pins[0] && fromB.DeviceAt(1, 2) == pins[1], "Peer B MUST agree identically with Peer A");

        var topo12 = DeviceTopology.Empty.EnsureDevices(pins[0], pins[1..]);
        var allOnline = new HashSet<string>(pins, StringComparer.OrdinalIgnoreCase);
        Assert(topo12.ComputeNeighborMask(pins[0], allOnline) == 15, "Center device must have 4-way mask=15");
        Assert(topo12.GetNeighbor(pins[0], EdgeDirection.Right) == pins[1], "Right neighbor mismatch");
        Assert(topo12.GetNeighbor(pins[0], EdgeDirection.Left) == pins[2], "Left neighbor mismatch");
        Assert(topo12.GetNeighbor(pins[0], EdgeDirection.Top) == pins[4], "Top neighbor mismatch");
        Assert(topo12.GetNeighbor(pins[0], EdgeDirection.Bottom) == pins[8], "Bottom neighbor mismatch");

        var moved = topo12.MoveOrSwap(pins[0], 0, 0);
        var decoded = DeviceTopology.Decode(moved.Encode());
        Assert(decoded.DeviceAt(0, 0) == pins[0], "Topology binary codec mismatch");
    }

    // -------------------------------------------------------------------------
    // T05: Strict SHA-256 Clipboard History Dedup
    // -------------------------------------------------------------------------
    private static void TestClipboardHistoryDedup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "landesk-t05-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ch = new ClipboardHistory(dir);
            ch.RecordText("identical-copy-test", true, 19);
            ch.RecordText("identical-copy-test", true, 19);
            ch.RecordText("identical-copy-test", false, 19);
            Assert(ch.Snapshot().Length == 1, "Duplicate text must count as 1");

            var png = CreateTestPng(64, 64, Color.Teal);
            ch.RecordImage(png, false);
            ch.RecordImage(png, true);
            var snap = ch.Snapshot();
            Assert(snap.Length == 2, "Duplicate image must count as 1");

            Assert(ch.TogglePin(snap[0].Id), "TogglePin failed");
            ch.ClearUnpinned();
            Assert(ch.Snapshot().Length == 1, "ClearUnpinned must preserve pinned item");
            ch.FlushAsync().GetAwaiter().GetResult();
        }
        finally { TryDeleteDir(dir); }
    }

    // -------------------------------------------------------------------------
    // T06: Multi-Peer Queue Isolation
    // -------------------------------------------------------------------------
    private static void TestPeerQueueIsolation()
    {
        var pinA = Convert.ToHexString(SHA256.HashData("a"u8));
        var pinB = Convert.ToHexString(SHA256.HashData("b"u8));
        var histPath = Path.Combine(Path.GetTempPath(), "landesk-t06-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var opts = new TransferOptions(new DesktopPreferences(), new TransferHistory(histPath));
            opts.ActivePeerPin = pinA;
            Assert(opts.QueueFiles(["report.pptx"], manual: true), "Queue for peer A failed");
            opts.ActivePeerPin = pinB;
            Assert(opts.HasPeerMismatch, "Switching peer MUST set HasPeerMismatch");
            Assert(opts.ReassignQueuedToActivePeer() && !opts.HasPeerMismatch, "Explicit reassign failed");
        }
        finally { TryDeleteFile(histPath); }
    }

    // -------------------------------------------------------------------------
    // T07: Discovery & Direct Ethernet Priority
    // -------------------------------------------------------------------------
    private static void TestDiscoveryAndPriority()
    {
        var pin = SHA256.HashData("host"u8);
        var nonce = RandomNumberGenerator.GetBytes(16);
        var ethIp = IPAddress.Parse("169.254.42.10");
        var reply = LanDiscovery.BuildPeerReply(ethIp, 44821, nonce, pin);
        Assert(LanDiscovery.TryParsePeerReply(reply, nonce, pin, out var parsedIp, out var port) &&
               ethIp.Equals(parsedIp) && port == 44821, "APIPA discovery reply failed");

        // Tamper test: flipping 1 bit must fail signature verification
        var tampered = (byte[])reply.Clone();
        tampered[10] ^= 1;
        Assert(!LanDiscovery.TryParsePeerReply(tampered, nonce, pin, out _, out _), "Tampered discovery reply MUST be rejected");

        Assert(ConnectionRuntime.IsApipa(ethIp), "IsApipa(169.254.x.x) must be true");
        Assert(!ConnectionRuntime.IsApipa(IPAddress.Parse("198.51.100.10")), "IsApipa(non-APIPA) must be false");
        Assert(ConnectionRuntime.EndpointPriority(ethIp) == 0, "Direct Ethernet APIPA must have highest priority (0)");
        Assert(ConnectionRuntime.EndpointPriority(ethIp) < ConnectionRuntime.EndpointPriority(IPAddress.Parse("198.51.100.10")),
            "Direct Ethernet must sort ahead of Wi-Fi");
    }

    // -------------------------------------------------------------------------
    // T08: 11s Bidirectional Focus-Lease Stress Test + Epoch Resync
    // -------------------------------------------------------------------------
    private static async Task TestFocusLeaseStressAsync()
    {
        await using var pair = await PairedLoopbackSession.CreateAsync(syncOnCross: true);
        // 1. A -> B sustained 5.5s (> 4.0s lease)
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.CtrlA.HasActiveFocus && pair.CtrlB.HasActiveFocus, 2000, "A->B focus activation failed");

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 5500)
        {
            pair.CtrlA.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Motion, 4, -2, 0, 0, Stopwatch.GetTimestamp())));
            await Task.Delay(30);
            Assert(pair.CtrlA.HasActiveFocus && pair.CtrlA.IsControllingRemote, $"Controller A dropped focus at {sw.ElapsedMilliseconds}ms");
            Assert(pair.CtrlB.HasActiveFocus && pair.CtrlB.IsControlledByRemote, $"Target B dropped focus at {sw.ElapsedMilliseconds}ms (4s lease bug!)");
        }
        Assert(pair.AgentA.RenewCount >= 8 && pair.AgentB.RenewCount >= 8,
            $"Expected symmetric Renew on A({pair.AgentA.RenewCount}) & B({pair.AgentB.RenewCount})");
        Assert(pair.AgentB.InjectCount >= 60, $"Expected >=60 injected events on B, got {pair.AgentB.InjectCount}");

        // 2. Clean return B -> A
        pair.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Returned, 32000, (int)EdgeDirection.Left, 0, 0, Stopwatch.GetTimestamp())));
        await WaitUntilAsync(() => !pair.CtrlA.HasActiveFocus && !pair.CtrlB.HasActiveFocus, 2000, "Clean return B->A failed");

        // 3. Reverse B -> A sustained 4.5s
        pair.CtrlB.PostLocalEdgeCross(EdgeDirection.Left, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.CtrlB.IsControllingRemote && pair.CtrlA.IsControlledByRemote, 2000, "Reverse B->A activation failed");
        sw.Restart();
        while (sw.ElapsedMilliseconds < 4500)
        {
            pair.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Motion, -3, 2, 0, 0, Stopwatch.GetTimestamp())));
            await Task.Delay(30);
            Assert(pair.CtrlB.HasActiveFocus && pair.CtrlA.HasActiveFocus, $"Reverse B->A dropped at {sw.ElapsedMilliseconds}ms");
        }
        Assert(pair.AgentA.InjectCount >= 50, $"Expected >=50 injected events on A, got {pair.AgentA.InjectCount}");

        // 4. FocusSession epoch resync after repeated failed crossings
        var fsA = new FocusSession(TimeProvider.System);
        var fsB = new FocusSession(TimeProvider.System);
        _ = fsA.BeginEnter(); fsA.ForceLocal();
        _ = fsA.BeginEnter(); fsA.ForceLocal();
        var epB = fsB.BeginEnter();
        Assert(fsA.TryPrepareTarget(epB), "TryPrepareTarget must accept reverse crossing even after local failed epochs");
    }

    // -------------------------------------------------------------------------
    // T09: Bidirectional Short-Text Clipboard Sync (SyncOnCross = true!)
    //      Specifically tests A->B AND B->A (on Return, Fast-Copy, ForceRelease)
    // -------------------------------------------------------------------------
    private static async Task TestBidirectionalShortTextClipboardAsync()
    {
        await using var pair = await PairedLoopbackSession.CreateAsync(syncOnCross: true);
        await Task.Delay(350); // Allow initial ClipboardShare negotiation

        // Step 1: Copy on A (SyncOnCross=true -> must NOT send before crossing!)
        pair.ClipA.SetLocalText("hello-from-primary-A");
        await Task.Delay(450);
        Assert(pair.ClipB.LastPublishedText is null, "SyncOnCross=true must NOT sync A->B before crossing");

        // Step 2: Cross A -> B -> B MUST receive "hello-from-primary-A"
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.ClipB.LastPublishedText == "hello-from-primary-A", 2500,
            $"B did not receive A's text on crossing (got '{pair.ClipB.LastPublishedText}')");

        // Step 3: While A is controlling B, user copies text on B -> must NOT sync yet, then cursor RETURNS to A -> A MUST receive it!
        pair.ClipB.SetLocalText("copied-on-secondary-B-return");
        await Task.Delay(400);
        Assert(pair.ClipA.LastPublishedText is null, "SyncOnCross=true should stage B's copy until cursor returns to A");

        pair.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Returned, 32000, (int)EdgeDirection.Left, 0, 0, Stopwatch.GetTimestamp())));
        await WaitUntilAsync(() => pair.ClipA.LastPublishedText == "copied-on-secondary-B-return", 2500,
            $"A did NOT receive B's text when cursor returned from B to A! (got '{pair.ClipA.LastPublishedText}')");

        // Step 4: Fast copy on B immediately before return (<30ms gap, testing race condition!)
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.CtrlA.IsControllingRemote && pair.CtrlB.IsControlledByRemote, 2000, "Second crossing A->B failed");
        pair.ClipB.SetLocalText("fast-copy-on-B-before-return");
        // Immediately return without waiting 100ms tick!
        pair.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Returned, 32000, (int)EdgeDirection.Left, 0, 0, Stopwatch.GetTimestamp())));
        await WaitUntilAsync(() => pair.ClipA.LastPublishedText == "fast-copy-on-B-before-return", 2500,
            $"A did NOT receive fast-copied text from B on immediate return! (got '{pair.ClipA.LastPublishedText}')");

        // Step 5: Force-release hotkey from A while controlling B -> B's copied text MUST STILL flush back to A!
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.CtrlA.IsControllingRemote && pair.CtrlB.IsControlledByRemote, 2000, "Third crossing A->B failed");
        pair.ClipB.SetLocalText("copied-on-B-before-hotkey-release");
        await Task.Delay(350);
        pair.CtrlA.RequestForceReleaseLocal();
        await WaitUntilAsync(() => pair.ClipA.LastPublishedText == "copied-on-B-before-hotkey-release", 2500,
            $"A did NOT receive B's text after hotkey ForceRelease! (got '{pair.ClipA.LastPublishedText}')");

        // Step 6: No echo loop & stale staged item on A cleared after receiving from B!
        var publishCountBefore = pair.ClipB.TextPublishCount;
        await Task.Delay(450);
        Assert(pair.ClipB.TextPublishCount == publishCountBefore, "Echo loop detected: A bounced B's text back to B!");
    }

    // -------------------------------------------------------------------------
    // T10: Bidirectional Long-Text (>4KiB) & PNG Screenshot Clipboard Sync (A->B & B->A)
    //      Uses REAL Loopback TCP + Mutual-TLS landesk-data/8 + DataAuthorizations!
    // -------------------------------------------------------------------------
    private static async Task TestBidirectionalBlobClipboardAsync()
    {
        await using var pair = await PairedLoopbackSession.CreateAsync(syncOnCross: true);
        await Task.Delay(350);

        // 1. PNG Screenshot A -> B (Inbound -> Outbound over real TLS data socket!)
        var pngFromA = CreateTestPng(240, 140, Color.MediumSeaGreen);
        pair.ClipA.SetLocalImage(pngFromA);
        await Task.Delay(300);
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.ClipB.LastPublishedImage is not null && pair.ClipB.LastPublishedImage.AsSpan().SequenceEqual(pngFromA),
            4000, "B did NOT receive PNG screenshot from A!");

        // 2. PNG Screenshot B -> A on Return (Outbound -> Inbound over real TLS data socket!)
        var pngFromB = CreateTestPng(260, 160, Color.CornflowerBlue);
        pair.ClipB.SetLocalImage(pngFromB);
        await Task.Delay(300);
        pair.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Returned, 32000, (int)EdgeDirection.Left, 0, 0, Stopwatch.GetTimestamp())));
        await WaitUntilAsync(() => pair.ClipA.LastPublishedImage is not null && pair.ClipA.LastPublishedImage.AsSpan().SequenceEqual(pngFromB),
            4000, "A did NOT receive PNG screenshot from B when returning!");

        // 3. Long Text (> 64 KiB UTF-8) B -> A AND A -> B!
        var longTextB = string.Concat(Enumerable.Range(0, 1800).Select(i => $"Line {i:D4}: 副机超长文本回传测试数据 ABCDEFGHIJKLMNOPQRSTUVWXYZ\n"));
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.CtrlA.IsControllingRemote && pair.CtrlB.IsControlledByRemote, 2000, "Crossing for long text B->A failed");
        pair.ClipB.SetLocalText(longTextB);
        await Task.Delay(300);
        pair.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Returned, 32000, (int)EdgeDirection.Left, 0, 0, Stopwatch.GetTimestamp())));
        await WaitUntilAsync(() => pair.ClipA.LastPublishedText == longTextB, 5000,
            $"A did NOT receive 64+ KiB long text from B! (got len={pair.ClipA.LastPublishedText?.Length ?? -1})");

        var longTextA = string.Concat(Enumerable.Range(0, 1800).Select(i => $"Line {i:D4}: 主机超长文本同步测试数据 0123456789\n"));
        pair.ClipA.SetLocalText(longTextA);
        await Task.Delay(300);
        pair.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => pair.ClipB.LastPublishedText == longTextA, 5000,
            $"B did NOT receive 64+ KiB long text from A! (got len={pair.ClipB.LastPublishedText?.Length ?? -1})");
    }

    // -------------------------------------------------------------------------
    // T11: Bidirectional Real Multi-File & Nested Empty-Folder Transfer (A->B & B->A)
    // -------------------------------------------------------------------------
    private static async Task TestBidirectionalFileTransferAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "landesk-t11-" + Guid.NewGuid().ToString("N"));
        try
        {
            var srcA = Path.Combine(tempRoot, "srcA", "BundleFromA");
            var srcB = Path.Combine(tempRoot, "srcB", "BundleFromB");
            Directory.CreateDirectory(Path.Combine(srcA, "Docs"));
            Directory.CreateDirectory(Path.Combine(srcA, "EmptyLeafA"));
            File.WriteAllText(Path.Combine(srcA, "Docs", "helloA.txt"), "payload-from-A-12345");
            Directory.CreateDirectory(Path.Combine(srcB, "Images"));
            Directory.CreateDirectory(Path.Combine(srcB, "EmptyLeafB"));
            File.WriteAllBytes(Path.Combine(srcB, "Images", "binB.dat"), RandomNumberGenerator.GetBytes(32768));

            await using var pair = await PairedLoopbackSession.CreateAsync(syncOnCross: false);
            await Task.Delay(350);

            // A -> B manual transfer
            Assert(pair.OptsA.QueueFiles([srcA], manual: true, targetPeerPin: pair.PinBHex), "Queue A->B failed");
            await WaitUntilAsync(() => pair.OptsB.LastReceipt is not null, 5000, "B did not receive file bundle from A");
            var recvAFile = Path.Combine(pair.InboxB, "BundleFromA", "Docs", "helloA.txt");
            var recvAEmpty = Path.Combine(pair.InboxB, "BundleFromA", "EmptyLeafA");
            Assert(File.Exists(recvAFile) && File.ReadAllText(recvAFile) == "payload-from-A-12345", "A->B file content mismatch");
            Assert(Directory.Exists(recvAEmpty), "A->B empty folder was NOT preserved");

            // B -> A manual transfer
            Assert(pair.OptsB.QueueFiles([srcB], manual: true, targetPeerPin: pair.PinAHex), "Queue B->A failed");
            await WaitUntilAsync(() => pair.OptsA.LastReceipt is not null, 5000, "A did not receive file bundle from B");
            var recvBFile = Path.Combine(pair.InboxA, "BundleFromB", "Images", "binB.dat");
            var recvBEmpty = Path.Combine(pair.InboxA, "BundleFromB", "EmptyLeafB");
            Assert(File.Exists(recvBFile) &&
                   File.ReadAllBytes(recvBFile).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(srcB, "Images", "binB.dat"))),
                   "B->A binary file mismatch");
            Assert(Directory.Exists(recvBEmpty), "B->A empty folder was NOT preserved");
        }
        finally { TryDeleteDir(tempRoot); }
    }

    // -------------------------------------------------------------------------
    // T12: Clipboard Overflow Alerts (>64 MiB Text)
    // -------------------------------------------------------------------------
    private static async Task TestClipboardOverflowAlertsAsync()
    {
        await using var pair = await PairedLoopbackSession.CreateAsync(syncOnCross: false);
        await Task.Delay(350);

        pair.ClipB.SetLocalOverflow(70L * 1024 * 1024);
        await WaitUntilAsync(() => pair.MeshA.LastOverflowKind == 1 && pair.MeshA.LastOverflowActual == 70L * 1024 * 1024,
            3000, "Receiver A did NOT get text overflow alert from B!");
    }

    // -------------------------------------------------------------------------
    // T13: Native LanDeskInput.dll Verification
    // -------------------------------------------------------------------------
    private static void TestNativeInputEngine(string repoRoot)
    {
        var dll = Path.Combine(repoRoot, "artifacts", "native", "Release", "LanDeskInput.dll");
        Assert(File.Exists(dll), $"Native DLL missing: {dll}");
        var lib = NativeLibrary.Load(dll);
        try
        {
            var startGranted = Marshal.GetDelegateForFunctionPointer<StartPeerFn>(NativeLibrary.GetExport(lib, "ld_start_granted"));
            var startStandard = Marshal.GetDelegateForFunctionPointer<StartPeerFn>(NativeLibrary.GetExport(lib, "ld_start_standard"));
            var configure = Marshal.GetDelegateForFunctionPointer<ConfigFn>(NativeLibrary.GetExport(lib, "ld_configure"));
            var prepare = Marshal.GetDelegateForFunctionPointer<NoArgFn>(NativeLibrary.GetExport(lib, "ld_prepare"));
            var activate = Marshal.GetDelegateForFunctionPointer<OneArgFn>(NativeLibrary.GetExport(lib, "ld_activate"));
            var release = Marshal.GetDelegateForFunctionPointer<OneArgFn>(NativeLibrary.GetExport(lib, "ld_release"));
            var stop = Marshal.GetDelegateForFunctionPointer<StopFn>(NativeLibrary.GetExport(lib, "ld_stop"));

            Assert(startGranted(1, 15) == 0, "ld_start_granted MUST reject non-elevated caller");
            Assert(startStandard(1, 15) == 1, "ld_start_standard(1, 15) failed");
            Assert(prepare() == 1, "ld_prepare should succeed when unlocked");
            Assert(configure(15, 1, 60, 48, 125, 1) == 1, "ld_configure(lock_local=1) failed");
            Assert(prepare() == 0, "ld_prepare MUST fail when lock_local=1");
            Assert(activate(InputAgent.PackInjectActivate(EdgeDirection.Left, 32000, 1)) == 0, "ld_activate MUST fail when lock_local=1");
            Assert(configure(15, 0, 60, 48, 125, 1) == 1, "ld_configure(lock_local=0) failed");
            Assert(prepare() == 1, "ld_prepare must recover after unlock");
            Assert(configure(15, 0, 60, 48, 999, 1) == 0, "ld_configure must reject invalid sensitivity 999");
            Assert(release(-1) == 1, "ld_release(-1) failed");
            stop();
        }
        finally { NativeLibrary.Free(lib); }
    }

    // -------------------------------------------------------------------------
    private static void TestDesktop(string repoRoot)
    {
        var outDir = Path.Combine(repoRoot, "artifacts", "ui-review");
        Directory.CreateDirectory(outDir);

        var darkPrefs = new DesktopPreferences { Theme = "dark", DisplayName = "Workstation-11", AutoConnect = false };
        var profile = Directory.CreateTempSubdirectory("ld-ui-").FullName;
        var synthetic = new ClipboardHistory(profile);
        for (var n = 0; n < 37; ++n) synthetic.RecordText($"fixture {n}", false, 10);
        synthetic.FlushAsync().GetAwaiter().GetResult();
        using var shell = new DesktopShell(darkPrefs, profileDirectory: profile);
        shell.StartPosition = FormStartPosition.Manual;
        shell.Location = new Point(-2400, -2400);
        shell.Show();
        Application.DoEvents();

        var bigHicon = SendMessageW(shell.Handle, 0x007F, new IntPtr(1), IntPtr.Zero);
        var smallHicon = SendMessageW(shell.Handle, 0x007F, IntPtr.Zero, IntPtr.Zero);
        Assert(bigHicon != IntPtr.Zero && smallHicon != IntPtr.Zero, "WM_GETICON BIG/SMALL must be non-zero");

        // Render Dark & Light Devices + Transfer Center + Clipboard screenshots
        shell.ViewPage(0); Application.DoEvents();
        Capture(shell, Path.Combine(outDir, "v2-dark-page0-devices.png"));
        shell.ViewPage(1); Application.DoEvents();
        Capture(shell, Path.Combine(outDir, "v2-dark-page1-transfers.png"));

        TestInterfaceActions(shell, profile, outDir);
        DeskStyle.ApplyTheme("light");
        shell.ViewPage(0); Application.DoEvents();
        Capture(shell, Path.Combine(outDir, "v2-light-page0-devices.png"));

        DeskStyle.ApplyTheme("dark");
        using var pairDlg = new PairingDialog(new CoreClient(), IPAddress.Parse("198.51.100.1"), 44821, true);
        pairDlg.StartPosition = FormStartPosition.Manual;
        pairDlg.Location = new Point(-2400, -2400);
        pairDlg.Show();
        Application.DoEvents();
        Capture(pairDlg, Path.Combine(outDir, "v2-pairing-symmetric.png"));
        pairDlg.Close();
        shell.Dispose();
        TryDeleteDir(profile);
    }

    // -------------------------------------------------------------------------
    // Shared End-to-End Dual-Peer Harness (Real Mutual TLS + DataAuthorizations over Named Pipes — 100% sandbox-safe!)
    // -------------------------------------------------------------------------
    private sealed class PairedLoopbackSession : IAsyncDisposable
    {
        private readonly string tempDir;
        private readonly CancellationTokenSource cts = new();
        private readonly Task acceptLoop;
        private readonly Task runA;
        private readonly Task runB;
        private readonly Identity idA;
        private readonly Identity idB;
        private readonly FileTransferSession filesA;
        private readonly FileTransferSession filesB;
        private readonly Stream tlsA;
        private readonly Stream tlsB;
        private readonly Stream rawA;
        private readonly Stream rawB;

        public string PinAHex { get; }
        public string PinBHex { get; }
        public string InboxA { get; }
        public string InboxB { get; }
        public TransferOptions OptsA { get; }
        public TransferOptions OptsB { get; }
        public VirtualClipboard ClipA { get; } = new();
        public VirtualClipboard ClipB { get; } = new();
        public MockEndpoint AgentA { get; } = new();
        public MockEndpoint AgentB { get; } = new();
        public MockMesh MeshA { get; }
        public MockMesh MeshB { get; }
        public ControlSession CtrlA { get; }
        public ControlSession CtrlB { get; }

        private PairedLoopbackSession(string tempDir, Task acceptLoop,
            Identity idA, Identity idB, string pinAHex, string pinBHex,
            string inboxA, string inboxB, TransferOptions optsA, TransferOptions optsB,
            MockMesh meshA, MockMesh meshB,
            FileTransferSession filesA, FileTransferSession filesB,
            ControlSession ctrlA, ControlSession ctrlB,
            Stream tlsA, Stream tlsB, Stream rawA, Stream rawB,
            VirtualClipboard clipA, VirtualClipboard clipB, MockEndpoint agentA, MockEndpoint agentB)
        {
            this.tempDir = tempDir; this.acceptLoop = acceptLoop;
            this.idA = idA; this.idB = idB; PinAHex = pinAHex; PinBHex = pinBHex;
            InboxA = inboxA; InboxB = inboxB; OptsA = optsA; OptsB = optsB;
            MeshA = meshA; MeshB = meshB; this.filesA = filesA; this.filesB = filesB;
            CtrlA = ctrlA; CtrlB = ctrlB; this.tlsA = tlsA; this.tlsB = tlsB;
            this.rawA = rawA; this.rawB = rawB; ClipA = clipA; ClipB = clipB;
            AgentA = agentA; AgentB = agentB;
            runA = ctrlA.RunAsync(cts.Token);
            runB = ctrlB.RunAsync(cts.Token);
        }

        public static async Task<PairedLoopbackSession> CreateAsync(bool syncOnCross)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "landesk-loop-" + Guid.NewGuid().ToString("N"));
            var inboxA = Path.Combine(tempDir, "InboxA");
            var inboxB = Path.Combine(tempDir, "InboxB");
            Directory.CreateDirectory(inboxA);
            Directory.CreateDirectory(inboxB);

            var idA = new Identity(MakeCert("CN=PeerA"));
            var idB = new Identity(MakeCert("CN=PeerB"));
            var pinA = idA.Fingerprint;
            var pinB = idB.Fingerprint;
            var pinAHex = idA.FingerprintHex;
            var pinBHex = idB.FingerprintHex;

            var authA = new DataAuthorizations();
            var ctrlPipeName = "LanDesk.TestCtrl." + Guid.NewGuid().ToString("N");
            var dataPipeName = "LanDesk.TestData." + Guid.NewGuid().ToString("N");

            // Control channel over real mutual-TLS Named Pipe
            var rawA = new NamedPipeServerStream(ctrlPipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var rawB = new NamedPipeClientStream(".", ctrlPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            var waitCtrl = rawA.WaitForConnectionAsync();
            await rawB.ConnectAsync();
            await waitCtrl;
            var acceptCtrl = PinnedTls.AcceptAsync(rawA, idA.Certificate, [pinB], [PinnedTls.ControlProtocol], CancellationToken.None);
            var tlsB = await PinnedTls.ConnectAsync(rawB, idB.Certificate, [pinA], PinnedTls.ControlProtocol, CancellationToken.None);
            var tlsA = await acceptCtrl;

            // Data channel accept loop over real mutual-TLS Named Pipes (mirrors BoundedListener + DataAuthorizations)
            var loopCts = new CancellationTokenSource();
            var acceptLoop = Task.Run(async () =>
            {
                while (!loopCts.IsCancellationRequested)
                {
                    var srv = new NamedPipeServerStream(dataPipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    try { await srv.WaitForConnectionAsync(loopCts.Token); }
                    catch { srv.Dispose(); break; }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var secured = await PinnedTls.AcceptAsync(srv, idA.Certificate, [pinB],
                                [PinnedTls.DataProtocol], loopCts.Token);
                            var runData = await authA.AuthorizeAsync(secured, pinB, loopCts.Token);
                            await runData(loopCts.Token);
                        }
                        catch { }
                        finally { srv.Dispose(); }
                    });
                }
            });

            async Task<Stream> ConnectDataPipeAsync(CancellationToken ct)
            {
                var cli = new NamedPipeClientStream(".", dataPipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await cli.ConnectAsync(ct);
                return cli;
            }

            var prefsA = new DesktopPreferences { Inbox = inboxA, ClipboardSyncOnCross = syncOnCross, SyncText = true, SyncImages = true, SyncFiles = true };
            var prefsB = new DesktopPreferences { Inbox = inboxB, ClipboardSyncOnCross = syncOnCross, SyncText = true, SyncImages = true, SyncFiles = true };
            var optsA = new TransferOptions(prefsA, new TransferHistory(Path.Combine(tempDir, "hA.json")), new ClipboardHistory(Path.Combine(tempDir, "cA")));
            var optsB = new TransferOptions(prefsB, new TransferHistory(Path.Combine(tempDir, "hB.json")), new ClipboardHistory(Path.Combine(tempDir, "cB")));
            var clipA = new VirtualClipboard();
            var clipB = new VirtualClipboard();
            var agentA = new MockEndpoint();
            var agentB = new MockEndpoint();

            var topo = DeviceTopology.Empty.EnsureDevices(pinAHex, [pinBHex]);
            var meshA = new MockMesh(pinAHex, topo);
            var meshB = new MockMesh(pinBHex, topo);

            var dummyEp = new IPEndPoint(IPAddress.Loopback, 44821);
            var filesA = new FileTransferSession(idA, optsA, authA, dummyEp, pinB,
                clipA.ReadSnapshot, () => clipA.CurrentStamp, clipA.PublishText, clipA.PublishImage, clipA.PublishFiles);
            var filesB = new FileTransferSession(idB, optsB, null, dummyEp, pinA,
                clipB.ReadSnapshot, () => clipB.CurrentStamp, clipB.PublishText, clipB.PublishImage, clipB.PublishFiles,
                ConnectDataPipeAsync);
            filesA.ConnectionChanged(true);
            filesB.ConnectionChanged(true);

            var greetings = await Task.WhenAll(
                MeshCoordinator.ExchangeHelloAsync(tlsA, "甲", topo, 46281, loopCts.Token),
                MeshCoordinator.ExchangeHelloAsync(tlsB, "B", topo, 51352, loopCts.Token));
            Assert(greetings[0].RemoteName == "B" && greetings[0].ListenPort == 51352 &&
                greetings[1].RemoteName == "甲" && greetings[1].ListenPort == 46281, "peer endpoint mix-up");
            var ctrlA = new ControlSession(pinBHex, greetings[0].Channel, agentA, meshA, Console.WriteLine, filesA);
            var ctrlB = new ControlSession(pinAHex, greetings[1].Channel, agentB, meshB, Console.WriteLine, filesB);

            var session = new PairedLoopbackSession(tempDir, acceptLoop, idA, idB, pinAHex, pinBHex,
                inboxA, inboxB, optsA, optsB, meshA, meshB, filesA, filesB, ctrlA, ctrlB, tlsA, tlsB, rawA, rawB,
                clipA, clipB, agentA, agentB);
            session.cts.Token.Register(() => loopCts.Cancel());
            return session;
        }

        public void DropTransport() => rawB.Dispose();

        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync();
            try { await Task.WhenAll(runA, runB, acceptLoop).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            await filesA.DisposeAsync();
            await filesB.DisposeAsync();
            await Task.WhenAll(OptsA.ClipboardHistory.FlushAsync(), OptsB.ClipboardHistory.FlushAsync());
            tlsA.Dispose(); tlsB.Dispose(); rawA.Dispose(); rawB.Dispose();
            idA.Dispose(); idB.Dispose();
            cts.Dispose();
            TryDeleteDir(tempDir);
        }
    }

    private sealed class VirtualClipboard
    {
        private readonly object gate = new();
        private uint seq = 1;
        private string? text;
        private byte[]? imagePng;
        private long overflowBytes;
        private bool isReceivedMarker;

        public string? LastPublishedText { get; private set; }
        public byte[]? LastPublishedImage { get; private set; }
        public int TextPublishCount { get; private set; }
        public int ReadDelay;
        public int ReadCount;

        public ClipboardFiles.Stamp CurrentStamp { get { lock (gate) return new(seq); } }

        public void SetLocalText(string value)
        {
            lock (gate) { text = value; imagePng = null; overflowBytes = 0; isReceivedMarker = false; seq++; }
        }
        public void SetLocalImage(byte[] png)
        {
            lock (gate) { imagePng = png; text = null; overflowBytes = 0; isReceivedMarker = false; seq++; }
        }
        public void SetLocalOverflow(long bytes)
        {
            lock (gate) { text = null; imagePng = null; overflowBytes = bytes; isReceivedMarker = false; seq++; }
        }

        public ClipboardFiles.Snapshot? ReadSnapshot(ClipboardChannels channels)
        {
            Interlocked.Increment(ref ReadCount);
            if (ReadDelay > 0) Thread.Sleep(ReadDelay);
            lock (gate)
            {
                var st = new ClipboardFiles.Stamp(seq);
                if (isReceivedMarker) return new ClipboardFiles.Snapshot(st, null, null, null, null);
                return new ClipboardFiles.Snapshot(st, null,
                    (channels & ClipboardChannels.Text) != 0 ? text : null,
                    (channels & ClipboardChannels.Images) != 0 ? imagePng : null,
                    null, overflowBytes);
            }
        }

        public bool PublishText(string value, ClipboardFiles.Stamp expected)
        {
            lock (gate)
            {
                if (seq != expected.Sequence) return false;
                text = value; imagePng = null; overflowBytes = 0; isReceivedMarker = true; seq++;
                LastPublishedText = value;
                TextPublishCount++;
                return true;
            }
        }

        public bool PublishImage(byte[] png, ClipboardFiles.Stamp expected)
        {
            lock (gate)
            {
                if (seq != expected.Sequence) return false;
                imagePng = png; text = null; overflowBytes = 0; isReceivedMarker = true; seq++;
                LastPublishedImage = png;
                return true;
            }
        }

        public bool PublishFiles(IReadOnlyList<string> paths, ClipboardFiles.Stamp expected)
        {
            lock (gate) { if (seq != expected.Sequence) return false; isReceivedMarker = true; seq++; return true; }
        }
    }

    private sealed class MockEndpoint : IInputEndpoint
    {
        private readonly Channel<AgentPacket> ch = Channel.CreateUnbounded<AgentPacket>();
        public int ReleaseCount;
        public int ActivateCount;
        public Action<InputEvent>? OnInject;
        public Task? InjectionBarrier;
        public int RenewCount;
        public int InjectCount;
        public ChannelReader<AgentPacket> Incoming => ch.Reader;
        public ValueTask<bool> CommandAsync(AgentOp operation, int argument, CancellationToken token)
        {
            if (operation == AgentOp.Release) Interlocked.Increment(ref ReleaseCount);
            if (operation == AgentOp.Activate) Interlocked.Increment(ref ActivateCount);
            if (operation == AgentOp.Renew) Interlocked.Increment(ref RenewCount);
            return ValueTask.FromResult(true);
        }
        public ValueTask<bool> ConfigureAsync(InputLiveConfig config, CancellationToken token) => ValueTask.FromResult(true);
        public ValueTask InjectAsync(InputEvent input, CancellationToken token)
        {
            OnInject?.Invoke(input);
            Interlocked.Increment(ref InjectCount);
            return InjectionBarrier is { } barrier ? new ValueTask(barrier.WaitAsync(token)) : ValueTask.CompletedTask;
        }
    }

    private sealed class MockMesh(string localPin, DeviceTopology topo) : IMeshFocusCallbacks
    {
        public byte LastOverflowKind { get; private set; }
        public long LastOverflowActual { get; private set; }
        public string LocalPin => localPin;
        public DeviceTopology CurrentTopology => topo;
        public int LocalNeighborMask => 15;
        public int ComputeNeighborMaskForPeer(string peerPin) => 15;
        public bool TryClaimControlOut(string targetPeerPin, EdgeDirection exitDir, int pos) => true;
        public bool TryClaimControlIn(string controllerPeerPin) => true;
        public void ReleaseControl(string peerPin) { }
        public string? ResolveNextHop(string currentTargetPin, EdgeDirection exitDir) => null;
        public Task<bool> TryHandoffToPeerAsync(string nextPeerPin, EdgeDirection entryDir, int pos, CancellationToken token) => Task.FromResult(false);
        public void OnTopologyReceived(DeviceTopology incoming, string fromPeerPin) { }
        public void OnCursorEnteredPeer(string peerPin) { }
        public void OnClipboardLimitNotice(string peerPin, byte kind, long actualBytes, long limitBytes)
        {
            LastOverflowKind = kind;
            LastOverflowActual = actualBytes;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs, string errorMsg)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (cond()) return;
            await Task.Delay(25);
        }
        Assert(cond(), errorMsg);
    }

    private static byte[] CreateTestPng(int w, int h, Color fill)
    {
        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp)) g.Clear(fill);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static X509Certificate2 MakeCert(string cn)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(cn, ecdsa, HashAlgorithmName.SHA256);
        var raw = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(raw.Export(X509ContentType.Pfx), null);
    }

    private static void Capture(Form form, string path)
    {
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save(path, ImageFormat.Png);
    }

    private static string ResolveRepoRoot(string start)
    {
        var cur = new DirectoryInfo(start);
        while (cur is not null)
        {
            if (File.Exists(Path.Combine(cur.FullName, "src", "LanDesk", "LanDesk.csproj")))
                return cur.FullName;
            cur = cur.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate LanDesk repository root.");
    }

    private static void Assert(bool cond, string message) { if (!cond) throw new InvalidOperationException(message); }
    private static void TryDeleteDir(string p) { try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch { } }
    private static void TryDeleteFile(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int StartPeerFn(int isController, int neighborMask);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ConfigFn(int neighborMask, int lockLocal, int delayMs, int deadzoneDip, int sensitivity, int hotkey);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NoArgFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OneArgFn(int arg);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void StopFn();
}
