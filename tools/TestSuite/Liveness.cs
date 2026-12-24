using System.Diagnostics;
using System.IO.Pipes;
using LanDesk;
using LanDesk.Protocol;

internal static partial class TestSuiteProgram
{
    private static int RunLiveness()
    {
        RunSync("Core scheduling under a BelowNormal launcher", BackgroundScheduling);
        RunSync("Product: stalled input loop releases focus, discards stale input and reuses TLS", () => BackgroundStallAsync().GetAwaiter().GetResult());
        RunSync("Product: silent peer with open transport times out", () => SilentPeerAsync().GetAwaiter().GetResult());
        return failed == 0 ? 0 : 1;
    }

    private static void BackgroundScheduling()
    {
        using var test = Process.GetCurrentProcess();
        var original = test.PriorityClass;
        try
        {
            test.PriorityClass = ProcessPriorityClass.BelowNormal;
            CoreHost.PreferInteractiveScheduling();
            test.Refresh();
            Assert(test.PriorityClass == ProcessPriorityClass.AboveNormal, "core inherited background priority");
        }
        finally { test.PriorityClass = original; }
    }

    private static async Task BackgroundStallAsync()
    {
        await using var p = await PairedLoopbackSession.CreateAsync(syncOnCross: true);
        await Task.WhenAll(p.CtrlA.Ready, p.CtrlB.Ready).WaitAsync(TimeSpan.FromSeconds(5));
        void Cross() => p.CtrlA.PostLocalEdgeCross(EdgeDirection.Right, 32000, Stopwatch.GetTimestamp());
        void Move() => p.CtrlA.PostLocalInput(new AgentPacket(AgentOp.Event,
            new InputEvent(InputKind.Motion, 5, 1, 0, 0, Stopwatch.GetTimestamp())));
        Cross();
        await WaitUntilAsync(() => p.AgentB.RenewCount > 0, 2500, "initial crossing failed");
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        p.AgentB.InjectionBarrier = resume.Task;
        Move();
        await WaitUntilAsync(() => p.AgentB.InjectCount == 1, 1000, "could not stall remote event loop");
        var elapsed = Stopwatch.StartNew();
        Move(); // queued behind the stall, from the old focus epoch
        await WaitUntilAsync(() => p.AgentA.ReleaseCount > 0 && !p.CtrlA.HasActiveFocus, 2600, "local input remained trapped");
        Console.WriteLine($"local release after {elapsed.ElapsedMilliseconds} ms");
        await WaitUntilAsync(() => p.CtrlA.WaitingForPeer, 2200, "missing unresponsive peer warning");
        Cross();
        await Task.Delay(500);
        Assert(!p.CtrlA.HasActiveFocus, "crossing allowed during heartbeat loss");
        resume.SetResult();
        await WaitUntilAsync(() => !p.CtrlA.WaitingForPeer && !p.CtrlB.HasActiveFocus && p.AgentB.ReleaseCount > 0,
            1500, "same session did not recover");
        Assert(p.AgentB.InjectCount == 1 && !p.CtrlA.HasActiveFocus, "stale input replayed or focus returned automatically");
        Cross();
        await WaitUntilAsync(() => p.AgentB.ActivateCount == 2, 1500, "fresh crossing failed");
        Move();
        await WaitUntilAsync(() => p.AgentB.InjectCount == 2, 1000, "new input lost after recovery");
    }

    private static async Task SilentPeerAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var name = "LanDesk.TestSilent." + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 16384, 16384);
        using var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(stop.Token), silent.ConnectAsync(stop.Token));
        var elapsed = Stopwatch.StartNew();
        var ctrl = new ControlSession("peer", new ControlChannel(server), new MockEndpoint(),
            new MockMesh("local", DeviceTopology.Empty), Console.WriteLine);
        try
        {
            await ctrl.RunAsync(stop.Token);
            throw new InvalidOperationException("silent peer did not hit the heartbeat deadline");
        }
        catch (IOException)
        {
            Assert(ctrl.WaitingForPeer && elapsed.Elapsed.TotalSeconds is >= 6 and < 8 && silent.IsConnected,
                "transport failed before bounded heartbeat recovery");
        }
    }
}
