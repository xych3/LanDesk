namespace LanDesk;

internal sealed class ControlOwnership
{
    private readonly SemaphoreSlim gate = new(1);
    private Entry? current;

    internal async Task RunAsync(string peer, Func<CancellationToken, Task> run, CancellationToken token, Func<bool>? canReplace = null)
    {
        Entry entry;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (canReplace is not null && !canReplace()) return;
            if (current is { } old && !old.Work.IsCompleted)
            {
                if (old.Peer != peer) throw new IOException("另一个设备正在使用键鼠控制。");
                await old.Stop.CancelAsync().ConfigureAwait(false);
                await old.Work.WaitAsync(TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            }
            var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            entry = current = new Entry(peer, stop, Task.Run(() => WorkAsync(stop)));
        }
        finally { gate.Release(); }

        try { await entry.Work.ConfigureAwait(false); }
        finally
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try { if (current == entry) current = null; }
            finally { gate.Release(); }
            entry.Stop.Dispose();
        }

        async Task WorkAsync(CancellationTokenSource stop)
        {
            try { await run(stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error) when (ConnectionRuntime.IsConnectionFailure(error) || error is InvalidOperationException)
            {
                Console.WriteLine($"控制连接结束。{error.Message}");
            }
        }
    }

    private sealed record Entry(string Peer, CancellationTokenSource Stop, Task Work);
}
