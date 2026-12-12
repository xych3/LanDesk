using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LanDesk.Transfer;

public static class BlockTransfer
{
    public const int BlockSize = 256 * 1024;
    private const int FlushInterval = 32 * 1024 * 1024;
    private const int HashSize = SHA256.HashSizeInBytes;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ResumeTimeout = TimeSpan.FromMinutes(5);

    public static async Task SendAsync(Stream connection, ProtectedSource source,
        Func<int, CancellationToken, ValueTask> beforeWrite, CancellationToken token, Action<long, long>? progress = null)
    {
        var request = new byte[8 + HashSize];
        await ReadAsync(connection, request, token, ResumeTimeout).ConfigureAwait(false);
        var requested = BinaryPrimitives.ReadInt64BigEndian(request);
        var length = source.Offer.Length;
        if (requested < 0 || requested > length || (requested != length && requested % BlockSize != 0))
            throw new InvalidDataException("Invalid resume offset.");
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            var expectedPrefix = await source.ComputePrefixDigestAsync(requested, token).ConfigureAwait(false);
            var offset = CryptographicOperations.FixedTimeEquals(expectedPrefix, request.AsSpan(8)) ? requested : 0;
            source.Stream.Position = offset;
            var answer = new byte[8];
            BinaryPrimitives.WriteInt64BigEndian(answer, offset);
            await WriteAsync(connection, answer, token).ConfigureAwait(false);
            progress?.Invoke(offset, length);
            while (offset < length)
            {
                var data = buffer.AsMemory(0, (int)Math.Min(BlockSize, length - offset));
                await source.Stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
                var digest = SHA256.HashData(data.Span);
                await WriteAsync(connection, digest, token).ConfigureAwait(false);
                // Charge smaller amounts so input pressure can take effect inside a logical block.
                for (var written = 0; written < data.Length;)
                {
                    var slice = data.Slice(written, Math.Min(16 * 1024, data.Length - written));
                    await beforeWrite(slice.Length, token).ConfigureAwait(false);
                    await WriteAsync(connection, slice, token).ConfigureAwait(false);
                    written += slice.Length;
                }
                offset += data.Length;
                progress?.Invoke(offset, length);
            }
            var receipt = new byte[1];
            await ReadAsync(connection, receipt, token).ConfigureAwait(false);
            if (receipt[0] != 1) throw new IOException("接收端没有确认文件已校验并提交。");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static async Task ReceiveAsync(Stream connection, FileOffer offer, FileStream staged,
        Action commit, CancellationToken token, Action<long, long>? progress = null)
    {
        offer.Validate();
        var current = staged.Length;
        var requested = current > offer.Length ? 0 : current == offer.Length ? current : current / BlockSize * BlockSize;
        var buffer = ArrayPool<byte>.Shared.Rent(BlockSize);
        try
        {
            using var fullHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await HashPrefixAsync(staged, requested, buffer, fullHash, token).ConfigureAwait(false);
            var request = new byte[8 + HashSize];
            BinaryPrimitives.WriteInt64BigEndian(request, requested);
            fullHash.GetCurrentHash(request.AsSpan(8));
            await WriteAsync(connection, request, token).ConfigureAwait(false);
            var answer = new byte[8];
            await ReadAsync(connection, answer, token, ResumeTimeout).ConfigureAwait(false);
            var offset = BinaryPrimitives.ReadInt64BigEndian(answer);
            if (offset != 0 && offset != requested) throw new InvalidDataException("Unexpected resume response.");
            if (offset == 0) fullHash.GetHashAndReset();
            staged.SetLength(offset);
            staged.Position = offset;
            progress?.Invoke(offset, offer.Length);
            var digest = new byte[HashSize];
            var checkpoint = offset;
            while (offset < offer.Length)
            {
                var data = buffer.AsMemory(0, (int)Math.Min(BlockSize, offer.Length - offset));
                await ReadAsync(connection, digest, token).ConfigureAwait(false);
                await ReadAsync(connection, data, token).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(data.Span), digest))
                    throw new InvalidDataException("文件块校验失败。");
                await staged.WriteAsync(data, token).ConfigureAwait(false);
                fullHash.AppendData(data.Span);
                offset += data.Length;
                if (offset - checkpoint >= FlushInterval)
                {
                    staged.Flush(flushToDisk: true);
                    checkpoint = offset;
                }
                progress?.Invoke(offset, offer.Length);
            }
            if (!CryptographicOperations.FixedTimeEquals(fullHash.GetHashAndReset(), offer.Digest))
                throw new InvalidDataException("完整文件摘要不一致，无法提交。");
            staged.Flush(flushToDisk: true);
            token.ThrowIfCancellationRequested();
            commit();
            await WriteAsync(connection, new byte[] { 1 }, token).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static async Task AcknowledgeExistingAsync(Stream connection, FileOffer offer, CancellationToken token)
    {
        offer.Validate();
        // The caller has verified the existing file under a stable handle.
        var request = new byte[8 + HashSize];
        BinaryPrimitives.WriteInt64BigEndian(request, offer.Length);
        offer.Digest.CopyTo(request, 8);
        await WriteAsync(connection, request, token).ConfigureAwait(false);
        var answer = new byte[8];
        await ReadAsync(connection, answer, token, ResumeTimeout).ConfigureAwait(false);
        if (BinaryPrimitives.ReadInt64BigEndian(answer) != offer.Length)
            throw new InvalidDataException("对端没有确认现有文件的摘要。");
        await WriteAsync(connection, new byte[] { 1 }, token).ConfigureAwait(false);
    }

    private static async Task HashPrefixAsync(Stream file, long remaining, byte[] buffer, IncrementalHash hash,
        CancellationToken token)
    {
        file.Position = 0;
        while (remaining > 0)
        {
            var data = buffer.AsMemory(0, (int)Math.Min(BlockSize, remaining));
            await file.ReadExactlyAsync(data, token).ConfigureAwait(false);
            hash.AppendData(data.Span);
            remaining -= data.Length;
        }
    }

    private static async ValueTask ReadAsync(Stream connection, Memory<byte> buffer, CancellationToken token, TimeSpan? timeout = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? IoTimeout);
        await connection.ReadExactlyAsync(buffer, deadline.Token).ConfigureAwait(false);
    }

    private static async ValueTask WriteAsync(Stream connection, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(IoTimeout);
        await connection.WriteAsync(buffer, deadline.Token).ConfigureAwait(false);
    }
}
