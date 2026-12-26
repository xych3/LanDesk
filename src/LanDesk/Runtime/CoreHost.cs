using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.Principal;

namespace LanDesk;

// Runs in the interactive user's session, independently of the WinForms message pump.
internal sealed class CoreHost(CoreCommand start)
{
    private readonly LiveSessionHandle live = new();
    private readonly TransferOptions options = new(start.Prefs!) { Paused = start.Flag == true };
    private volatile ConnectionState state = new(ConnectionPhase.Authorizing, "正在启动输入代理…");
    private CoreAlert? alert;
    private sealed record PairToken(Guid Id);
    private volatile PairUpdate? pair;
    private volatile PairToken? activePair;
    private CancellationTokenSource? pairing;
    private Task? pairingTask;
    private FileReceipt? receipt;
    private CoreReceipt? preview;

    internal static async Task RunAsync(Guid endpoint, int ownerId)
    {
        using var parent = Process.GetProcessById(ownerId);
        using var pipe = new NamedPipeClientStream(".", $"LanDesk.Core.{endpoint:N}",
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        using var stop = new CancellationTokenSource();
        await pipe.ConnectAsync(10000, stop.Token).ConfigureAwait(false);
        CoreProtocol.Verify(pipe, parent);
        var exited = parent.WaitForExitAsync(stop.Token);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cmd = await CoreProtocol.ReadAsync<CoreCommand>(pipe, deadline.Token);
        if (cmd is not { Op: CoreOp.Start, Prefs: not null }) return;
        PreferInteractiveScheduling();
        PortableData.Prepare(cmd.UserProfile, cmd.AlternateInbox);
        var host = new CoreHost(cmd);
        var session = host.ServeAsync(pipe, stop);
        if (await Task.WhenAny(session, exited).ConfigureAwait(false) == exited)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            pipe.Dispose();
        }
        try { await session.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false); }
        finally { await stop.CancelAsync().ConfigureAwait(false); }
    }

    // Only the verified core opts in. Do not boost the UI, change the power
    // plan or prevent sleep. A restricted job may deny priority changes.
    internal static void PreferInteractiveScheduling()
    {
        using var self = Process.GetCurrentProcess();
        try
        {
            if (self.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Normal)
                self.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private async Task ServeAsync(Stream pipe, CancellationTokenSource stop)
    {
        var prefs = options.Desktop;
        var request = new MeshRequest(prefs.Port, prefs.EffectiveDisplayName, start.Elevated ? "uac" : "standard",
            start.Strict, prefs.ToInputConfig(start.LockLocal), prefs.ToTopology());
        live.ClipboardLimitAlert += (pin, kind, actual, limit) =>
            Interlocked.Exchange(ref alert, new CoreAlert(pin, kind, actual, limit));
        var token = stop.Token;
        var runtime = Task.Run(() => ConnectionRuntime.RunMeshAsync(request, options, live, s => state = s, token), token);
        var expiry = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var minutes = options.Desktop.ClipboardMinutes;
                if (ClipboardFiles.ExpiryDue(minutes)) ClipboardFiles.Expire(minutes);
            }
        }, token);
        try
        {
            var command = start;
            while (!token.IsCancellationRequested)
            {
                string? error = null;
                bool ok = true;
                try { ok = await ApplyAsync(command, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ok = false;
                    error = ex.Message;
                }
                var terminal = runtime.IsCompleted;
                if (terminal) error = runtime.Exception?.GetBaseException().Message ?? "通信核心已停止。";
                await CoreProtocol.WriteAsync(pipe, Snapshot(ok, error, terminal), token).ConfigureAwait(false);
                if (terminal) break;
                // No network task or input callback ever writes to this pipe or awaits the UI.
                try { command = await CoreProtocol.ReadAsync<CoreCommand>(pipe, token).ConfigureAwait(false); }
                catch (EndOfStreamException) { break; } // The desktop closed this sharing session.
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(runtime, expiry, pairingTask ?? Task.CompletedTask)
                .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception) when (stop.IsCancellationRequested) { }
            pairing?.Dispose();
            await options.ClipboardHistory.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    private CoreReply Snapshot(bool ok, string? error, bool terminal)
    {
        if (options.LastReceipt is { } latest && latest != receipt)
        {
            receipt = latest;
            preview = new(Guid.NewGuid(), latest.Summary, latest.NameLines(1), latest.NameLines(3),
                latest.Files.Count > 0, latest.ClipboardPaths.Count > 0, latest.CopiedToClipboard, latest.Missing, latest.IsManual);
        }
        var prompt = options.Confirmation;
        var confirmation = prompt is null || prompt.Decision != 0 || prompt.Expired ? null :
            new CoreConfirmation(prompt.RequestId, prompt.Summary, prompt.FilePreview, prompt.Started);
        return new(state, live.LocalPinHex, live.CurrentTopology?.Encode(), live.LocalNeighborMask, live.ConfirmedLockLocal,
            options.ClipboardReady, options.ActivePeerPin, options.Status, options.Notice, options.QueuedBatchCount,
            options.PendingTargetPeerPin, options.NextBatch?.Id, options.SendPaused, CoreProgress.Of(options.Sending), CoreProgress.Of(options.Receiving),
            confirmation, preview, options.LastClipboardNotice, options.History.Revision, options.ClipboardHistory.PersistedVersion,
            pair, Interlocked.Exchange(ref alert, null), ok, error, terminal);
    }

    private async Task<bool> ApplyAsync(CoreCommand c, CancellationToken token)
    {
        switch (c.Op)
        {
            case CoreOp.Start: case CoreOp.Poll: return true;
            case CoreOp.Settings when c.Prefs is not null:
                options.UpdateDesktop(c.Prefs);
                return true;
            case CoreOp.Input when c.Prefs is not null:
                await live.ApplyLiveConfigAsync(c.Prefs, c.Flag).ConfigureAwait(false);
                return c.Flag is null || live.ConfirmedLockLocal == c.Flag;
            case CoreOp.Topology when c.Prefs is not null:
                live.UpdateTopologyFromUi(c.Prefs.ToTopology(), c.Prefs);
                return true;
            case CoreOp.Refresh:
                await live.RefreshLocalConnectionsAsync().ConfigureAwait(false);
                return true;
            case CoreOp.Forget when c.Peer is { Length: 64 }:
                return live.TryForgetPeer(c.Peer);
            case CoreOp.PauseClipboard:
                options.Paused = c.Flag == true;
                if (options.Paused) options.Confirmation?.Decide(false, out _);
                return true;
            case CoreOp.PauseSend when options.Sending?.Batch == c.Id:
                options.SendPaused = c.Flag == true;
                return true;
            case CoreOp.CancelSend when options.Sending is { } p && p.Batch == c.Id:
                options.SendPaused = false;
                options.CancelSending = p;
                return true;
            case CoreOp.Enqueue when c.Paths is { Length: > 0 } && options.Connected && c.Peer is not null && c.Peer == options.ActivePeerPin:
                return options.QueueFiles(c.Paths, manual: true, targetPeerPin: c.Peer);
            case CoreOp.Confirm when options.Confirmation is { } pending && pending.RequestId == c.Id:
                return pending.Decide(c.Flag == true, out _) == (c.Flag == true);
            case CoreOp.Reassign when options.ActivePeerPin == c.Peer && options.NextBatch?.Id == c.Id:
                return options.ReassignQueuedToActivePeer();
            case CoreOp.Discard when options.ActivePeerPin == c.Peer && options.NextBatch?.Id == c.Id:
                options.DiscardMismatchedBatches();
                return true;
            case CoreOp.CopyReceipt when preview?.Id == c.Id && receipt is not null:
                var paths = receipt.ClipboardPaths;
                return paths.Count > 0 && paths.All(p => File.Exists(p) || Directory.Exists(p)) &&
                    ClipboardFiles.TryPublish(paths, new ClipboardFiles.Stamp(c.Stamp));
            case CoreOp.PinHistory: return options.ClipboardHistory.TogglePin(c.Id);
            case CoreOp.DeleteHistory: options.ClipboardHistory.Delete(c.Id); return true;
            case CoreOp.ClearClipboard: options.ClipboardHistory.ClearUnpinned(); return true;
            case CoreOp.ClearTransfers: options.History.Clear(); return true;
            case CoreOp.Pair:
                if (pairingTask is { IsCompleted: false })
                {
                    if (pairing is not { IsCancellationRequested: true }) return false;
                    await CancelPairingAsync(token).ConfigureAwait(false);
                    if (pairingTask is { IsCompleted: false }) return false;
                }
                pairing?.Dispose();
                pairing = CancellationTokenSource.CreateLinkedTokenSource(token);
                activePair = new PairToken(c.Id);
                pair = new(c.Id, null);
                pairingTask = PairAsync(c, pairing.Token);
                return true;
            case CoreOp.EndPair when activePair?.Id == c.Id || pair?.Id == c.Id:
                activePair = null;
                pair = null;
                await CancelPairingAsync(token).ConfigureAwait(false);
                return true;
            default: return false;
        }
    }

    private async Task CancelPairingAsync(CancellationToken token)
    {
        if (pairing is { } cts)
            await cts.CancelAsync().ConfigureAwait(false);
        if (pairingTask is { } active)
        {
            try { await active.WaitAsync(TimeSpan.FromSeconds(3), token).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        if (pairingTask is null || pairingTask.IsCompleted)
        {
            pairing?.Dispose();
            pairing = null;
            pairingTask = null;
        }
    }

    private async Task PairAsync(CoreCommand command, CancellationToken token)
    {
        void Update(ConnectionState status)
        {
            if (!token.IsCancellationRequested && activePair?.Id == command.Id) pair = new(command.Id, status);
        }
        try
        {
            var result = command.Address is null
                ? await live.StartPairingOfferAsync(Update, token).ConfigureAwait(false)
                : await live.JoinPairingAsync(IPAddress.Parse(command.Address), command.Port, command.Code!, Update, token).ConfigureAwait(false);
            if (!token.IsCancellationRequested && activePair?.Id == command.Id) pair = new(command.Id, null, true, result.Pin, result.Name);
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested && activePair?.Id == command.Id) pair = new(command.Id, null, true, Error: error.Message);
        }
    }
}
