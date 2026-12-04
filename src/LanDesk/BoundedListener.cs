using System.Net.Sockets;

namespace LanDesk;

internal static class BoundedListener
{
    internal const int Workers = 4;

    internal static async Task RunAsync(TcpListener listener, Func<TcpClient, CancellationToken, Task> handle,
        CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => AcceptAsync())).ConfigureAwait(false);

        async Task AcceptAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                    client.NoDelay = true;
                    await handle(client, stop.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch
            {
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
