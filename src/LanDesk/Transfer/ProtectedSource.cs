using System.Buffers;
using System.Security.Cryptography;

namespace LanDesk.Transfer;

public sealed class ProtectedSource : IAsyncDisposable
{
    private const long PrefixCacheThreshold = 16L * 1024 * 1024 * 1024;
    public FileOffer Offer { get; }
    internal FileStream Stream { get; }

    private readonly FileStream? zone;
    private readonly byte[]? prefixDigests;

    private ProtectedSource(FileStream stream, FileOffer offer, FileStream? zone, byte[]? prefixDigests) =>
        (Stream, Offer, this.zone, this.prefixDigests) = (stream, offer, zone, prefixDigests);

    internal async ValueTask<byte[]> ComputePrefixDigestAsync(long offset, CancellationToken token)
    {
        if (offset == Offer.Length) return Offer.Digest;
        if (prefixDigests is not null)
            return prefixDigests.AsSpan(checked((int)(offset / BlockTransfer.BlockSize) * SHA256.HashSizeInBytes),
                SHA256.HashSizeInBytes).ToArray();
        // Streaming fallback for unlimited (>16 GiB) files without allocating huge prefix tables.
        Stream.Position = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(BlockTransfer.BlockSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long pos = 0; pos < offset;)
            {
                var slice = buffer.AsMemory(0, (int)Math.Min(BlockTransfer.BlockSize, offset - pos));
                await Stream.ReadExactlyAsync(slice, token).ConfigureAwait(false);
                hash.AppendData(slice.Span);
                pos += slice.Length;
            }
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static async Task<ProtectedSource> OpenAsync(string path, CancellationToken token, Action<long, long>? progress = null,
        long? expectedLength = null, string? relativeName = null, FileOfferFlags flags = FileOfferFlags.None)
    {
        if (Directory.Exists(path)) throw new InvalidDataException("目录条目无需以文件句柄方式打开。");
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        FileStream? zone = null;
        try
        {
            var transferName = string.IsNullOrWhiteSpace(relativeName) ? Path.GetFileName(path) : relativeName.Replace('\\', '/');
            var offer = new FileOffer(Guid.NewGuid(), transferName, source.Length, new byte[32], Flags: flags & ~FileOfferFlags.IsDirectory);
            if (expectedLength is { } original && offer.Length != original)
                throw new InvalidDataException("文件大小已变化，请重新复制后发送。");
            offer.Validate();
            if (OperatingSystem.IsWindows() && SourceZone.SupportsMark(source.SafeFileHandle))
            {
                try
                {
                    zone = new FileStream(path + ":Zone.Identifier", FileMode.Open, FileAccess.Read, FileShare.Read,
                        4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    offer = offer with { ZoneId = await SourceZone.ReadAsync(zone, token).ConfigureAwait(false) };
                }
                catch (FileNotFoundException) { }
            }
            var (digest, prefixes) = await HashAsync(source, offer.Length, token, progress).ConfigureAwait(false);
            source.Position = 0;
            return new ProtectedSource(source, offer with { Digest = digest }, zone, prefixes);
        }
        catch
        {
            zone?.Dispose();
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<(byte[] Digest, byte[]? Prefixes)> HashAsync(FileStream stream, long length,
        CancellationToken token, Action<long, long>? progress)
    {
        const int block = BlockTransfer.BlockSize;
        const int size = SHA256.HashSizeInBytes;
        byte[]? prefixes = length <= PrefixCacheThreshold
            ? new byte[checked(((int)(length / block) + 1) * size)]
            : null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (prefixes is not null) hash.GetCurrentHash(prefixes.AsSpan(0, size));
        var buffer = ArrayPool<byte>.Shared.Rent(block);
        try
        {
            progress?.Invoke(0, length);
            for (long offset = 0; offset < length;)
            {
                var data = buffer.AsMemory(0, (int)Math.Min(block, length - offset));
                await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
                hash.AppendData(data.Span);
                offset += data.Length;
                if (prefixes is not null && offset % block == 0)
                    hash.GetCurrentHash(prefixes.AsSpan((int)(offset / block) * size, size));
                progress?.Invoke(offset, length);
            }
            return (hash.GetHashAndReset(), prefixes);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public ValueTask DisposeAsync()
    {
        zone?.Dispose();
        return Stream.DisposeAsync();
    }
}
