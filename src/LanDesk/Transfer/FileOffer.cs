using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LanDesk.Transfer;

[Flags]
public enum FileOfferFlags : byte
{
    None = 0,
    IsDirectory = 1,
    IsManual = 2
}

public sealed record FileOffer(Guid Id, string Name, long Length, byte[] Digest, byte ZoneId = 0,
    Guid BatchId = default, uint BatchIndex = 0, uint BatchCount = 1, FileOfferFlags Flags = FileOfferFlags.None)
{
    public const int MaxNameBytes = 512;
    public const int ClipboardMaxFiles = 100;
    private const int HeaderSize = 84;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public bool IsDirectory => (Flags & FileOfferFlags.IsDirectory) != 0;
    public bool IsManual => (Flags & FileOfferFlags.IsManual) != 0;

    public byte[] Encode()
    {
        Validate();
        var nameBytes = StrictUtf8.GetBytes(Name);
        var payload = new byte[HeaderSize + nameBytes.Length];
        Id.TryWriteBytes(payload);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(16), Length);
        Digest.CopyTo(payload, 24);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(56), (ushort)nameBytes.Length);
        payload[58] = ZoneId;
        payload[59] = (byte)Flags;
        BatchId.TryWriteBytes(payload.AsSpan(60));
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(76), BatchIndex);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(80), BatchCount);
        nameBytes.CopyTo(payload, HeaderSize);
        return payload;
    }

    public static FileOffer Decode(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= HeaderSize || payload.Length > HeaderSize + MaxNameBytes)
            throw new InvalidDataException("Invalid file offer length.");
        var nameSize = BinaryPrimitives.ReadUInt16BigEndian(payload[56..]);
        if (nameSize != payload.Length - HeaderSize)
            throw new InvalidDataException("Invalid file name length.");
        string name;
        try { name = StrictUtf8.GetString(payload.Slice(HeaderSize, nameSize)); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid file name encoding.", error); }
        var offer = new FileOffer(
            new Guid(payload[..16]),
            name,
            BinaryPrimitives.ReadInt64BigEndian(payload[16..]),
            payload[24..56].ToArray(),
            payload[58],
            new Guid(payload[60..76]),
            BinaryPrimitives.ReadUInt32BigEndian(payload[76..]),
            BinaryPrimitives.ReadUInt32BigEndian(payload[80..]),
            (FileOfferFlags)payload[59]);
        offer.Validate();
        return offer;
    }

    public void Validate()
    {
        if (Id == Guid.Empty || Length < 0 || Digest.Length != SHA256.HashSizeInBytes ||
            (IsDirectory && Length != 0) ||
            string.IsNullOrWhiteSpace(Name) || StrictUtf8.GetByteCount(Name) > MaxNameBytes ||
            ZoneId is not (0 or 3 or 4) || BatchCount == 0 || BatchIndex >= BatchCount ||
            (BatchId == Guid.Empty && BatchCount != 1) ||
            Name.StartsWith('/') || Name.EndsWith('/') || Name.Contains('\\') || Name.Contains(':'))
            throw new InvalidDataException("Unsupported name or size for a file transfer.");

        var segments = Name.Split('/');
        if (segments.Length > 32)
            throw new InvalidDataException("Folder nesting depth exceeds safety limit.");
        foreach (var seg in segments)
        {
            if (string.IsNullOrWhiteSpace(seg) || seg is "." or ".." ||
                seg.EndsWith('.') || seg.EndsWith(' ') ||
                seg.StartsWith(".landesk-", StringComparison.OrdinalIgnoreCase) ||
                seg.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c)))
                throw new InvalidDataException("Unsupported path segment in file transfer.");
            var stem = seg.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 "123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException("Reserved Windows file name.");
        }
    }
}
