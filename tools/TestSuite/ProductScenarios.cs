using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using LanDesk;
using LanDesk.Protocol;
using LanDesk.Transfer;

internal static partial class TestSuiteProgram
{
    private static async Task TrustAsync(string root)
    {
        NativeLibrary.Load(Path.Combine(root, "artifacts", "native", "Release", "LanDeskPairing.dll"));
        var a = RandomNumberGenerator.GetBytes(32);
        var b = RandomNumberGenerator.GetBytes(32);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        foreach (var same in new[] { true, false })
        {
            using var sender = new TcpClient();
            await sender.ConnectAsync((IPEndPoint)server.LocalEndpoint, ct);
            using var receiver = await server.AcceptTcpClientAsync(ct);
            var attempts = 0;
            var offer = Pairing.ExchangeAsync(receiver.GetStream(), true, a, "05783924", ct, () => ++attempts <= 1);
            var join = Pairing.ExchangeAsync(sender.GetStream(), false, b, same ? "05783924" : "05883924", ct);
            try { await join; }
            catch (AuthenticationException) when (!same) { sender.Dispose(); }
            try { await offer; }
            catch (Exception e) when (!same && e is AuthenticationException or IOException) { }
            Assert(attempts == 1, "pairing budget not charged exactly once");
            if (same) Assert(offer.Result.SequenceEqual(b) && join.Result.SequenceEqual(a), "pin misbinding");
            else Assert(!offer.IsCompletedSuccessfully && !join.IsCompletedSuccessfully, "different codes paired");
        }
        var auth = new DataAuthorizations();
        int uses = 0;
        var ticket = auth.Issue(Guid.NewGuid(), a, (_, _) => { uses++; return Task.CompletedTask; });
        async Task Attempt(byte[] pin, bool allowed)
        {
            using var input = new MemoryStream(ticket.Proof);
            try
            {
                var run = await auth.AuthorizeAsync(input, pin, ct);
                Assert(allowed, "unauthorized data grant");
                await run(ct);
            }
            catch (AuthenticationException) when (!allowed) { }
        }
        await Attempt(b, false);
        await Attempt(a, true);
        await Attempt(a, false);
        Assert(uses == 1, "data grant reused");
        var opts = new TransferOptions(new DesktopPreferences());
        var id = Guid.NewGuid();
        var first = opts.ObserveBatch("A", id, 1, default);
        var second = opts.ObserveBatch("B", id, 2, default);
        opts.FinishIncoming("A", id, 0);
        Assert(opts.TakeCompletedBatch("B", null) == null && opts.TakeCompletedBatch("A", null) == first &&
            !second.Ended, "one peer consumed a different peer's receipt");
    }

    private static async Task CopyScenariosAsync()
    {
        await using var p = await PairedLoopbackSession.CreateAsync(false);
        await WaitUntilAsync(() => p.OptsA.ClipboardReady && p.OptsB.ClipboardReady, 3000, "negotiation");
        p.ClipA.SetLocalText("repeat");
        await WaitUntilAsync(() => p.ClipB.TextPublishCount == 1, 2000, "first paste");
        Assert(p.OptsB.LastClipboardNotice is null, "text toast default must be off");
        p.OptsB.UpdateDesktop(p.OptsB.Desktop with { NotifyText = true, NotificationSeconds = 7 });
        p.ClipA.SetLocalText("repeat");
        await WaitUntilAsync(() => p.ClipB.TextPublishCount == 2 && p.OptsB.LastClipboardNotice != null, 2000,
            "deliberate re-copy was suppressed");
        Assert(p.OptsB.ClipboardHistory.Snapshot().Length == 1, "duplicate history");
        p.OptsA.Paused = true;
        await WaitUntilAsync(() => !p.OptsB.ClipboardReady, 1500, "pause not propagated");
        p.ClipA.SetLocalText("not-for-sharing");
        await Task.Delay(200);
        p.OptsA.Paused = false;
        await WaitUntilAsync(() => p.OptsB.ClipboardReady, 1500, "resume not propagated");
        await Task.Delay(250);
        Assert(p.ClipB.TextPublishCount == 2, "paused copy leaked");
        for (var i = 0; i < 30; i++) { p.ClipA.SetLocalText($"revision {i}"); await Task.Delay(8); }
        await WaitUntilAsync(() => p.ClipB.LastPublishedText == "revision 29", 2500, "last copy lost");
        Assert(p.ClipA.TextPublishCount == 0, "received content bounced");
        p.ClipA.SetLocalImage(CreateTestPng(300, 200, Color.Salmon));
        await WaitUntilAsync(() => p.OptsB.LastClipboardNotice?.Kind == NoticeKind.Image, 3000, "no screenshot notice");
    }

    private static async Task DesktopSwitchAsync()
    {
        await using var p = await PairedLoopbackSession.CreateAsync(false);
        await WaitUntilAsync(() => p.OptsA.ClipboardReady && p.OptsB.ClipboardReady, 2500, "capabilities");
        p.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 31000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => p.AgentB.ActivateCount > 0, 1500, "initial crossing");
        p.CtrlB.PostLocalInput(new AgentPacket(AgentOp.Fault, new InputEvent(0, 11, 0, 0, 0, Stopwatch.GetTimestamp())));
        await WaitUntilAsync(() => !p.CtrlA.HasActiveFocus && !p.CtrlB.HasActiveFocus && p.AgentA.ReleaseCount > 0, 1500,
            "desktop switch did not return control");
        Assert(p.OptsA.LastClipboardNotice?.IsWarning == true, "no explanation for secure desktop release");
        var oldCount = p.AgentB.InjectCount;
        p.CtrlA.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Key, 44, 1, 0, 0, Stopwatch.GetTimestamp())));
        p.ClipA.SetLocalText("link-still-live");
        await WaitUntilAsync(() => p.ClipB.LastPublishedText == "link-still-live", 2000, "transport dropped");
        p.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 31000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => p.AgentB.ActivateCount > 1, 1500, "subsequent crossing failed");
        Assert(p.AgentB.InjectCount == oldCount, "input from inactive desktop replayed");
    }

    private static async Task IpcBoundaryAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        foreach (var invalid in new[] { 0, -1, CoreProtocol.MaxBytes + 1 })
        {
            try
            {
                await CoreProtocol.ReadAsync<CoreCommand>(new MemoryStream(BitConverter.GetBytes(invalid)), ct);
                throw new Exception("invalid command length accepted");
            }
            catch (InvalidDataException) { }
        }
        using var stream = new MemoryStream();
        var start = new CoreCommand(CoreOp.Start, new DesktopPreferences { NotifyText = true, EdgeDelayMs = 0 }, Elevated: true);
        await CoreProtocol.WriteAsync(stream, start, ct);
        stream.Position = 0;
        var result = await CoreProtocol.ReadAsync<CoreCommand>(stream, ct);
        Assert(result.Prefs is { EdgeDelayMs: 0, NotifyText: true } && result.Elevated, "core preference handshake");
        var text = new string('X', 8192);
        using var wire = new MemoryStream();
        await CoreProtocol.WriteAsync(wire, new CoreCommand(CoreOp.Enqueue, Paths: [text]), ct);
        wire.SetLength(wire.Length - 1);
        wire.Position = 0;
        try
        {
            await CoreProtocol.ReadAsync<CoreCommand>(wire, ct);
            throw new Exception("truncated command accepted");
        }
        catch (EndOfStreamException) { }
    }

    private static void RejectWrongPipeProcess(PipeStream endpoint)
    {
        using var wrong = Process.GetCurrentProcess();
        try
        {
            CoreProtocol.Verify(endpoint, wrong);
            throw new Exception("accepted a different endpoint with the same user, session and executable");
        }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task<int> PipeProbeAsync(Guid endpoint, int owner)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var parent = Process.GetProcessById(owner);
        using var client = new NamedPipeClientStream(".", $"LanDesk.Test.{endpoint:N}", PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        await client.ConnectAsync(timeout.Token);
        CoreProtocol.Verify(client, parent);
        RejectWrongPipeProcess(client);
        var cmd = await CoreProtocol.ReadAsync<CoreCommand>(client, timeout.Token);
        if (cmd.Op != CoreOp.Start || cmd.Prefs is not { NotifyText: true }) return 2;
        await CoreProtocol.WriteAsync(client, new CoreCommand(CoreOp.Poll, Id: cmd.Id), timeout.Token);
        try { await CoreProtocol.ReadAsync<CoreCommand>(client, timeout.Token); }
        catch (EndOfStreamException) { return 0; }
        return 3;
    }

    private static async Task RealPipeAsync()
    {
        var id = Guid.NewGuid();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        using var server = new NamedPipeServerStream($"LanDesk.Test.{id:N}", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(TestSuiteProgram).Assembly.Location);
        start.ArgumentList.Add("--pipe-probe");
        start.ArgumentList.Add(id.ToString("N"));
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        using var child = Process.Start(start) ?? throw new IOException("could not start pipe peer");
        await server.WaitForConnectionAsync(token);
        CoreProtocol.Verify(server, child);
        RejectWrongPipeProcess(server);
        await CoreProtocol.WriteAsync(server, new CoreCommand(CoreOp.Start, new DesktopPreferences { NotifyText = true }, Id: id), token);
        var ack = await CoreProtocol.ReadAsync<CoreCommand>(server, token);
        Assert(ack.Op == CoreOp.Poll && ack.Id == id, "invalid acknowledgement");
        server.Dispose();
        await child.WaitForExitAsync(token);
        Assert(child.ExitCode == 0, $"child failed to detect server closure ({child.ExitCode})");
    }

    private static async Task ConcurrentLoadAsync()
    {
        await using var p = await PairedLoopbackSession.CreateAsync(false);
        await WaitUntilAsync(() => p.OptsA.ClipboardReady && p.OptsB.ClipboardReady, 3000, "negotiation");
        var src = Path.Combine(p.InboxA, "large.bin");
        var chunk = RandomNumberGenerator.GetBytes(1024 * 1024);
        using (var output = File.Create(src))
            for (int i = 0; i < 128; i++) output.Write(chunk);
        p.OptsA.UpdateDesktop(p.OptsA.Desktop with { IdleLimit = 36, InputLimit = 24 });
        Assert(p.OptsA.QueueFiles([src], manual: true, targetPeerPin: p.PinBHex), "queue");
        await WaitUntilAsync(() => p.OptsB.Receiving?.CompletedBytes > 1048576, 4000, "data did not start");
        p.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 21000, Stopwatch.GetTimestamp());
        await WaitUntilAsync(() => p.AgentA.ActivateCount > 0 && p.AgentB.ActivateCount > 0, 1000, "cross under load");
        p.ClipA.ReadDelay = 2300;
        p.ClipA.SetLocalText("slow-owner");
        var input = new List<int>();
        p.AgentB.OnInject = ev => { if (ev.Kind == InputKind.Key) lock (input) input.Add(ev.B); };
        var sw = Stopwatch.StartNew();
        int keys = 0;
        while (sw.ElapsedMilliseconds < 3000)
        {
            p.CtrlA.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Motion, 1, 1, 0, 0, Stopwatch.GetTimestamp())));
            if (keys < 80)
            {
                p.CtrlA.PostLocalInput(new AgentPacket(AgentOp.Event, new InputEvent(InputKind.Key, 44, 1 - keys % 2, 0, 0, Stopwatch.GetTimestamp())));
                keys++;
            }
            if (sw.ElapsedMilliseconds > 600 && p.OptsA.Sending?.Stage == TransferStage.Transferring)
                p.OptsA.SendPaused = true;
            Assert(p.CtrlA.HasActiveFocus && p.CtrlB.HasActiveFocus, "clipboard or transfer stalled focus");
            await Task.Delay(8);
        }
        lock (input) Assert(input.SequenceEqual(Enumerable.Range(0, 80).Select(i => 1 - i % 2)), "lost or reordered key events");
        Assert(p.ClipB.LastPublishedText == "slow-owner" && p.AgentB.InjectCount >= 180, "input stalled");
        Assert(p.OptsA.Sending?.Stage == TransferStage.Paused && !File.Exists(Path.Combine(p.InboxB, "large.bin")), "partial file published");
        p.OptsA.SendPaused = false;
        await WaitUntilAsync(() => p.OptsB.LastReceipt is not null, 18000, "resume did not complete");
        using var orig = File.OpenRead(src);
        using var result = File.OpenRead(Path.Combine(p.InboxB, "large.bin"));
        Assert(SHA256.HashData(orig).SequenceEqual(SHA256.HashData(result)), "resumed file differs");
        var before = p.AgentA.ReleaseCount;
        p.DropTransport();
        await WaitUntilAsync(() => !p.CtrlA.HasActiveFocus && p.AgentA.ReleaseCount > before, 1300, "disconnect left focus captured");
    }

    private static async Task InterruptedAsync()
    {
        var root = Directory.CreateTempSubdirectory("ld-resume-").FullName;
        try
        {
            var sourcePath = Path.Combine(root, "report.docx");
            var bytes = RandomNumberGenerator.GetBytes(5 * BlockTransfer.BlockSize + 77);
            File.WriteAllBytes(sourcePath, bytes);
            await using var source = await ProtectedSource.OpenAsync(sourcePath, default);
            try { using var write = File.OpenWrite(sourcePath); throw new InvalidOperationException("source writable while pending"); }
            catch (IOException) { }
            var peer = RandomNumberGenerator.GetBytes(32);
            using var inbox = new WindowsInbox(root);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            foreach (var good in new[] { false, true })
            {
                using var partial = inbox.OpenPartial(source.Offer, peer);
                partial.SetLength(0);
                partial.Write(bytes.AsSpan(0, 2 * BlockTransfer.BlockSize + 18));
                if (!good) { partial.Position = 0; partial.WriteByte((byte)(bytes[0] ^ 1)); }
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                using var tx = new TcpClient();
                await tx.ConnectAsync((IPEndPoint)listener.LocalEndpoint, timeout.Token);
                using var rx = await listener.AcceptTcpClientAsync(timeout.Token);
                long initial = -1;
                string? final = null;
                var send = BlockTransfer.SendAsync(tx.GetStream(), source, (_, _) => ValueTask.CompletedTask, timeout.Token);
                var receive = BlockTransfer.ReceiveAsync(rx.GetStream(), source.Offer, partial,
                    () => final = inbox.Commit(partial, source.Offer, peer), timeout.Token,
                    (pos, _) => { if (initial < 0) initial = pos; });
                await Task.WhenAll(send, receive);
                Assert(initial == (good ? 2 * BlockTransfer.BlockSize : 0), "unverified prefix accepted or valid prefix discarded");
                partial.Dispose();
                Assert(final != "report.docx" && File.ReadAllBytes(Path.Combine(root, final!)).SequenceEqual(bytes), "collision or corruption");
            }
            foreach (var unsafeName in new[] { "NUL.txt", "parent/../outside", "file:stream", "/root", "dir/file." })
            {
                try { (source.Offer with { Name = unsafeName }).Validate(); throw new Exception("invalid target accepted"); }
                catch (InvalidDataException) { }
            }
        }
        finally { TryDeleteDir(root); }
    }

    private static async Task OwnershipAsync()
    {
        var owner = new ControlOwnership();
        int current = 0, released = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var a = owner.RunAsync("A", async token =>
        {
            current++;
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { await Task.Delay(100); current--; released++; }
        }, timeout.Token);
        await WaitUntilAsync(() => current == 1, 1000, "initial session");
        bool overlap = false;
        await owner.RunAsync("A", _ => { overlap = current != 0 || released != 1; return Task.CompletedTask; }, timeout.Token);
        await a;
        Assert(!overlap && released == 1, "new input started before old release");
    }

    private static void TestInterfaceActions(DesktopShell shell, string profile, string output)
    {
        IEnumerable<Control> Tree(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => Tree(c).Prepend(c));
        var tabs = Tree(shell).OfType<DeskSegmented>().Single(c => c.Visible && c.AccessibleName == "页面选项卡");
        var tabStart = tabs.PointToScreen(Point.Empty);
        var watch = Stopwatch.StartNew();
        Control[] RenderedCards() => Tree(shell).Where(c => c.Visible && c.Name.StartsWith("clip-")).ToArray();
        void PumpUntil(int count)
        {
            var timeout = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                if (RenderedCards().Length >= count) return;
                Thread.Sleep(8);
            } while (timeout.ElapsedMilliseconds < 5000);
        }
        shell.ShowTransferSubTab(1);
        var firstSlice = watch.ElapsedMilliseconds;
        Assert(RenderedCards().Length is > 0 and <= 4, "navigation built the entire history synchronously");
        PumpUntil(20);
        var cards = RenderedCards();
        Assert(cards.Length == 20, $"first page expected 20, actual {cards.Length}");
        Console.WriteLine($"history navigation {firstSlice}ms, first page {watch.ElapsedMilliseconds}ms");
        Capture(shell, Path.Combine(output, "clipboard.png"));
        var flow = Tree(shell).OfType<FlowLayoutPanel>().First(c => c.Visible && c.AutoScroll);
        flow.AutoScrollPosition = new Point(0, flow.DisplayRectangle.Height);
        SendMessageW(flow.Handle, 0x020A, new IntPtr(-120 << 16), 0);
        PumpUntil(37);
        Assert(RenderedCards().Length == 37 && !cards[0].IsDisposed, "append or reuse failed");
        var tail = RenderedCards()[^1];
        Assert(tail.CanSelect, "a not-yet-painted row is unreachable by keyboard");
        flow.ScrollControlIntoView(tail);
        tail.Select();
        Application.DoEvents();
        Assert(tail.Controls.OfType<DeskIconButton>().Count() == 3, "row actions missing after scrolling");
        Assert(tail.Controls.OfType<DeskIconButton>().All(b => b.Right <= tail.ClientSize.Width && b.Left >= 0),
            "row action outside card");
        shell.ViewPage(2);
        Application.DoEvents();
        var settings = Tree(shell).OfType<DeskSegmented>().Single(c => c.Visible && c.AccessibleName == "页面选项卡");
        Assert(tabStart == settings.PointToScreen(Point.Empty) && tabs.Width * 2 - DeskStyle.S(6) == settings.Width, "page tab alignment");
        settings.SelectedIndex = 2;
        Application.DoEvents();
        Capture(shell, Path.Combine(output, "notifications.png"));
        var toggles = Tree(shell).OfType<DeskToggle>().Where(t => t.Visible).ToArray();
        var text = toggles.Single(t => t.AccessibleName == "纯文本提醒");
        Assert(!text.Checked && toggles.Single(t => t.AccessibleName == "截图提醒").Checked &&
            toggles.Single(t => t.AccessibleName == "文件提醒").Checked, "notification defaults");
        text.Checked = true;
        Assert(DesktopPreferences.Load(Path.Combine(profile, "settings.json")).NotifyText, "notification preference not saved");
        settings.SelectedIndex = 1;
        Application.DoEvents();
        var shortcut = Tree(shell).OfType<DeskToggle>().Single(t => t.Visible && t.AccessibleName == "纯文本提醒");
        Assert(shortcut.Checked, "text reminder shortcut out of sync");
        shortcut.Checked = false;
        settings.SelectedIndex = 2;
        Application.DoEvents();
        Assert(!text.Checked, "text preference changed on only one page");
        var completion = toggles.Single(t => t.AccessibleName == "显示接收完成提醒");
        completion.Checked = false;
        Assert(!shortcut.Enabled && !text.Enabled, "muted notification controls still enabled");
        completion.Checked = true;
        Assert(text.Enabled && shortcut.Enabled && !text.Checked, "mute reset notification type");
        using var toast = new TransferToast(() => { });
        var receipt = new FileReceipt([new("家庭 & 旅行照片.png", 1234), new("报告.txt", 48)], true);
        toast.ShowReceipt(receipt, true, null, null, () => {}, () => {}, () => {});
        Assert(Tree(toast).Any(c => c.Text.Contains("PNG  ·  家庭 & 旅行照片.png") && c.Text.Contains("TXT  ·  报告.txt")), "missing full filename");
        foreach (var (name, kind) in new[] { ("one.ZsT", "ZST"), ("archive.tar.gz", "GZ"), (".env", "无扩展名"),
            ("报告.自定义", "自定义"), ("Notes", "无扩展名"), ("slides.ppTx", "PPTX"), ("file.x9test", "X9TEST") })
            Assert(new FileReceipt([new(name, 10)], true).NameLines(1) == $"{kind}  ·  {name}", "incorrect file type");
        Capture(toast, Path.Combine(output, "receipt.png"));
        var height = toast.Height;
        toast.Compact = true;
        toast.ShowReceipt(receipt, false, null, null, () => {}, () => {}, () => {});
        Assert(toast.Height < height && !Tree(toast).Any(c => c.Text.Contains("照片")), "compact/privacy rendering");
    }
}
