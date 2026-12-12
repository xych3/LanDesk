using System.Security.Authentication;
using System.Security.Cryptography;
using System.Diagnostics;

namespace LanDesk;

internal sealed class DataAuthorizations
{
    internal const int ProofSize = 48;
    private readonly Dictionary<Guid, Ticket> pending = [];

    internal Ticket Issue(Guid id, byte[] peer, Func<Stream, CancellationToken, Task> work)
    {
        lock (pending)
        {
            foreach (var entry in pending.Where(entry => entry.Value.Expired).ToArray())
            {
                pending.Remove(entry.Key);
                entry.Value.CancelBeforeStart();
            }
            if (pending.Count >= 16 || pending.ContainsKey(id)) throw new IOException("数据传输授权已满或重复。");
            var proof = new byte[ProofSize];
            id.TryWriteBytes(proof);
            RandomNumberGenerator.Fill(proof.AsSpan(16));
            var ticket = new Ticket(proof, peer, work, Stopwatch.GetTimestamp());
            pending.Add(id, ticket);
            return ticket;
        }
    }

    internal async Task<Func<CancellationToken, Task>> AuthorizeAsync(Stream stream, byte[] peer, CancellationToken token)
    {
        var proof = new byte[ProofSize];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        await stream.ReadExactlyAsync(proof, deadline.Token).ConfigureAwait(false);
        lock (pending)
        {
            var id = new Guid(proof.AsSpan(0, 16));
            if (!pending.TryGetValue(id, out var ticket) || ticket.Expired ||
                !CryptographicOperations.FixedTimeEquals(peer, ticket.Peer) ||
                !CryptographicOperations.FixedTimeEquals(proof, ticket.Proof))
                throw new AuthenticationException("无效、过期或已使用的数据连接凭据。");
            pending.Remove(id);
            return cancellation => ticket.RunAsync(stream, cancellation);
        }
    }

    internal void Revoke(Ticket ticket)
    {
        lock (pending)
        {
            var id = new Guid(ticket.Proof.AsSpan(0, 16));
            if (pending.TryGetValue(id, out var candidate) && ReferenceEquals(candidate, ticket)) pending.Remove(id);
        }
    }

    internal sealed record Ticket(byte[] Proof, byte[] Peer, Func<Stream, CancellationToken, Task> Work, long Issued)
    {
        private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object gate = new();
        private bool stopped;
        internal Task Completion => finished.Task;
        internal bool Expired => Stopwatch.GetElapsedTime(Issued) >= TimeSpan.FromSeconds(20);

        internal async Task RunAsync(Stream stream, CancellationToken token)
        {
            lock (gate)
            {
                if (stopped) throw new AuthenticationException("文件授权已经撤销。");
                stopped = true;
            }
            try
            {
                await Work(stream, token).ConfigureAwait(false);
                finished.TrySetResult();
            }
            catch (Exception error) { finished.TrySetException(error); }
        }

        internal void CancelBeforeStart()
        {
            lock (gate)
            {
                if (stopped) return;
                stopped = true;
                finished.TrySetCanceled();
            }
        }
    }
}
