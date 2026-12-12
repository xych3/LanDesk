using System.Buffers;
using System.Buffers.Binary;

namespace LanDesk.Protocol;

public enum ControlMessage : ushort
{
    Hello = 1,
    FocusEnter,
    FocusReady,
    FocusActivate,
    FocusRelease,
    FocusReleased,
    Ping,
    Pong,
    Input,
    InputAck,
    FocusEntered,
    FocusUnavailable,
    FileOffer,
    FileAccepted,
    FileChannel,
    FileRejected,
    FileBusy,
    FileCancel,
    InputPressure,
    ClipboardShare,
    ClipboardBatch,
    ClipboardText,
    ClipboardBatchResult,
    LayoutUpdate,
    ClipboardBlobOffer,
    ClipboardBlobAccepted,
    ClipboardBlobRejected,
    ClipboardBlobBusy,
    TopologyUpdate,
    ClipboardLimitNotice
}

public readonly record struct ControlFrame(ControlMessage Message, byte MinorVersion, ulong Sequence,
    ReadOnlyMemory<byte> Payload);

/// <summary>Frames on a reliable, already authenticated duplex stream. The caller owns the stream.</summary>
public sealed class ControlChannel(Stream stream)
{
    private const uint Magic = 0x4C44534B; // LDSK
    private const int HeaderSize = 20;
    private const byte MajorVersion = 1;
    private const byte MinorVersion = 0;
    public const int MaximumPayload = 16384;

    private readonly byte[] readHeader = new byte[HeaderSize];
    private ulong sentSequence;
    private ulong receivedSequence;
    private int reading;
    // Both pumps share one TLS record stream. Serialize one bounded frame at a time.
    private readonly SemaphoreSlim writer = new(1, 1);
    private int faulted;

    public async ValueTask<ControlFrame?> ReadAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfFaulted();
        if (Interlocked.Exchange(ref reading, 1) != 0)
            throw new InvalidOperationException("A control channel has one reader.");

        try
        {
            var initial = await stream.ReadAsync(readHeader, cancellationToken).ConfigureAwait(false);
            if (initial == 0)
            {
                Volatile.Write(ref faulted, 1);
                return null;
            }

            await stream.ReadExactlyAsync(readHeader.AsMemory(initial), cancellationToken).ConfigureAwait(false);
            var (message, minor, sequence, length) = DecodeHeader(readHeader, receivedSequence);
            var payload = length == 0 ? Array.Empty<byte>() : GC.AllocateUninitializedArray<byte>(length);
            await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
            receivedSequence = sequence;
            return new ControlFrame(message, minor, sequence, payload);
        }
        catch
        {
            Volatile.Write(ref faulted, 1);
            throw;
        }
        finally
        {
            Volatile.Write(ref reading, 0);
        }
    }

    public async ValueTask WriteAsync(ControlMessage message, ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payload.Length, MaximumPayload);
        if (!Enum.IsDefined(message))
            throw new ArgumentOutOfRangeException(nameof(message));
        ThrowIfFaulted();
        await writer.WaitAsync(cancellationToken).ConfigureAwait(false);

        byte[]? buffer = null;
        try
        {
            ThrowIfFaulted();
            var sequence = checked(sentSequence + 1);
            var size = HeaderSize + payload.Length;
            buffer = ArrayPool<byte>.Shared.Rent(size);
            EncodeHeader(buffer, message, sequence, payload.Length);
            payload.CopyTo(buffer.AsMemory(HeaderSize, payload.Length));
            await stream.WriteAsync(buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
            sentSequence = sequence;
        }
        catch
        {
            Volatile.Write(ref faulted, 1);
            throw;
        }
        finally
        {
            if (buffer is not null)
            {
                Array.Clear(buffer, 0, HeaderSize + payload.Length);
                ArrayPool<byte>.Shared.Return(buffer);
            }
            writer.Release();
        }
    }

    private static (ControlMessage Message, byte Minor, ulong Sequence, int Length)
        DecodeHeader(ReadOnlySpan<byte> header, ulong previousSequence)
    {
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != Magic || header[4] != MajorVersion)
            throw new InvalidDataException("Unsupported control frame protocol.");

        var message = (ControlMessage)BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
        var length = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        var sequence = BinaryPrimitives.ReadUInt64BigEndian(header[12..]);
        if (!Enum.IsDefined(message) || length > MaximumPayload ||
            previousSequence == ulong.MaxValue || sequence != previousSequence + 1)
            throw new InvalidDataException("Invalid control frame type, length or sequence.");

        return (message, header[5], sequence, (int)length);
    }

    private static void EncodeHeader(Span<byte> header, ControlMessage message, ulong sequence, int length)
    {
        BinaryPrimitives.WriteUInt32BigEndian(header, Magic);
        header[4] = MajorVersion;
        header[5] = MinorVersion;
        BinaryPrimitives.WriteUInt16BigEndian(header[6..], (ushort)message);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..], (uint)length);
        BinaryPrimitives.WriteUInt64BigEndian(header[12..], sequence);
    }

    private void ThrowIfFaulted()
    {
        if (Volatile.Read(ref faulted) != 0)
            throw new InvalidOperationException("Replace the control channel after a stream or framing failure.");
    }
}
