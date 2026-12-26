using System.Net.Sockets;

namespace LanDesk;

internal static class BoundedListener
{
    internal const int Workers = 4;
    private const int LiveLimit = 16;

    internal static Task RunAsync(TcpListener listener, Func<TcpClient, CancellationToken, Task> handle,
        CancellationToken token) => DispatchAsync(listener, async (client, stop) =>
        {
            await handle(client, stop).ConfigureAwait(false);
            return false;
        }, token);

    internal static async Task RunEstablishedAsync(TcpListener listener,
        Func<TcpClient, CancellationToken, Task<AdmittedConnection?>> admit, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var active = new List<Task>();
        try
        {
            await DispatchAsync(listener, async (client, handshakeToken) =>
            {
                var connection = await admit(client, handshakeToken).ConfigureAwait(false);
                if (connection is null) return false;
                lock (active)
                {
                    active.RemoveAll(task =>
                    {
                        if (!task.IsCompleted) return false;
                        if (task.Exception is { } error) Console.Error.WriteLine($"会话结束。{error.GetBaseException().Message}");
                        return true;
                    });
                    if (active.Count >= LiveLimit || handshakeToken.IsCancellationRequested)
                    {
                        connection.Transport.Dispose();
                        return false;
                    }
                    active.Add(Task.Run(() => ServeAsync(client, connection)));
                }
                return true;
            }, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(active).ConfigureAwait(false);
        }

        async Task ServeAsync(TcpClient client, AdmittedConnection connection)
        {
            try
            {
                using (client)
                using (connection.Transport)
                    await connection.Run(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception error)
            {
                Console.Error.WriteLine($"会话结束。{error.Message}");
            }
        }
    }

    internal sealed record AdmittedConnection(Stream Transport, Func<CancellationToken, Task> Run);

    private static async Task DispatchAsync(TcpListener listener, Func<TcpClient, CancellationToken, Task<bool>> handle,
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
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false); }
                    catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionAborted or SocketError.ConnectionReset)
                    {
                        // Windows may discard a pending client before Accept returns.
                        continue;
                    }
                    var ownershipTransferred = false;
                    try
                    {
                        client.NoDelay = true;
                        ownershipTransferred = await handle(client, stop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"忽略异常入站连接。{error.GetBaseException().Message}");
                    }
                    finally { if (!ownershipTransferred) client.Dispose(); }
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
