using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LanDesk.Transfer;

public enum ClipboardBlobKind : byte
{
    Utf8Text = 1,
    PngImage = 2
}

public sealed record ClipboardBlobOffer(Guid Id, ClipboardBlobKind Kind, long Length, byte[] Digest, ulong Generation = 1)
{
    public const long MaxTextBytes = 64L * 1024 * 1024;
    public const long MaxImageBytes = 24L * 1024 * 1024;
    public const int EncodedSize = 65;

    public byte[] Encode()
    {
        Validate();
        var payload = new byte[EncodedSize];
        Id.TryWriteBytes(payload);
        payload[16] = (byte)Kind;
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(17), Length);
        Digest.CopyTo(payload, 25);
        BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(57), Generation);
        return payload;
    }

    public static ClipboardBlobOffer Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != EncodedSize)
            throw new InvalidDataException("Invalid clipboard blob offer length.");
        var offer = new ClipboardBlobOffer(
            new Guid(payload[..16]),
            (ClipboardBlobKind)payload[16],
            BinaryPrimitives.ReadInt64BigEndian(payload[17..]),
            payload[25..57].ToArray(),
            BinaryPrimitives.ReadUInt64BigEndian(payload[57..]));
        offer.Validate();
        return offer;
    }

    public void Validate()
    {
        var limit = Kind switch
        {
            ClipboardBlobKind.Utf8Text => MaxTextBytes,
            ClipboardBlobKind.PngImage => MaxImageBytes,
            _ => -1L
        };
        if (Id == Guid.Empty || limit < 0 || Length <= 0 || Length > limit ||
            Digest.Length != SHA256.HashSizeInBytes || Generation == 0)
            throw new InvalidDataException("Unsupported clipboard payload type or size.");
    }
}
