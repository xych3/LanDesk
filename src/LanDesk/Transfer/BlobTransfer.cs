using System.Buffers;
using System.Security.Cryptography;

namespace LanDesk.Transfer;

public static class BlobTransfer
{
    public const int BlockSize = 64 * 1024;
    private const int HashSize = SHA256.HashSizeInBytes;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(30);

    public static async Task SendAsync(Stream connection, ReadOnlyMemory<byte> payload,
        Func<int, CancellationToken, ValueTask> beforeWrite, CancellationToken token)
    {
        for (var offset = 0; offset < payload.Length;)
        {
            var chunk = payload.Slice(offset, Math.Min(BlockSize, payload.Length - offset));
            var digest = SHA256.HashData(chunk.Span);
            await WriteAsync(connection, digest, token).ConfigureAwait(false);
            for (var written = 0; written < chunk.Length;)
            {
                var slice = chunk.Slice(written, Math.Min(16 * 1024, chunk.Length - written));
                await beforeWrite(slice.Length, token).ConfigureAwait(false);
                await WriteAsync(connection, slice, token).ConfigureAwait(false);
                written += slice.Length;
            }
            offset += chunk.Length;
        }
        var receipt = new byte[1];
        await ReadAsync(connection, receipt, token).ConfigureAwait(false);
        if (receipt[0] != 1) throw new IOException("对端未确认剪贴板数据接收完成。");
    }

    public static async Task<byte[]> ReceiveAsync(Stream connection, ClipboardBlobOffer offer, CancellationToken token)
    {
        offer.Validate();
        var result = GC.AllocateUninitializedArray<byte>(checked((int)offer.Length));
        var digest = new byte[HashSize];
        using var fullHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var offset = 0; offset < result.Length;)
        {
            var chunk = result.AsMemory(offset, Math.Min(BlockSize, result.Length - offset));
            await ReadAsync(connection, digest, token).ConfigureAwait(false);
            await ReadAsync(connection, chunk, token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(chunk.Span), digest))
                throw new InvalidDataException("剪贴板数据块校验失败。");
            fullHash.AppendData(chunk.Span);
            offset += chunk.Length;
        }
        if (!CryptographicOperations.FixedTimeEquals(fullHash.GetHashAndReset(), offer.Digest))
            throw new InvalidDataException("剪贴板数据完整摘要校验失败。");
        await WriteAsync(connection, new byte[] { 1 }, token).ConfigureAwait(false);
        return result;
    }

    private static async ValueTask ReadAsync(Stream connection, Memory<byte> buffer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(IoTimeout);
        await connection.ReadExactlyAsync(buffer, deadline.Token).ConfigureAwait(false);
    }

    private static async ValueTask WriteAsync(Stream connection, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(IoTimeout);
        await connection.WriteAsync(buffer, deadline.Token).ConfigureAwait(false);
    }
}
