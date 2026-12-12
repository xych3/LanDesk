using System.Buffers.Binary;

namespace LanDesk;

internal readonly record struct GridSlot(int Row, int Col)
{
    internal bool IsValid => Row is >= 0 and < DeviceTopology.Rows && Col is >= 0 and < DeviceTopology.Cols;
}

/// <summary>
/// Decentralized 3x4 screen topology for up to 12 peer devices.
/// Keyed by full 64-hex uppercase SHA-256 device fingerprints so all peers share the exact same global coordinates.
/// </summary>
internal sealed class DeviceTopology
{
    internal const int Rows = 3;
    internal const int Cols = 4;
    internal const int MaxDevices = Rows * Cols; // 12

    // Centered-first auto-placement order:
    // Row 1 centered pair -> full row 1 -> Row 0 centered -> Row 2 centered
    private static readonly GridSlot[] PreferredSlots =
    [
        new(1, 1), new(1, 2), new(1, 0), new(1, 3),
        new(0, 1), new(0, 2), new(0, 0), new(0, 3),
        new(2, 1), new(2, 2), new(2, 0), new(2, 3)
    ];

    internal long Revision { get; }
    internal IReadOnlyDictionary<string, GridSlot> Positions { get; }

    internal DeviceTopology(long revision, IDictionary<string, GridSlot>? positions)
    {
        Revision = Math.Max(0, revision);
        var clean = new Dictionary<string, GridSlot>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<GridSlot>();
        if (positions is not null)
        {
            foreach (var (pin, slot) in positions)
            {
                if (string.IsNullOrWhiteSpace(pin) || !slot.IsValid) continue;
                var key = pin.Trim().ToUpperInvariant();
                if (clean.Count >= MaxDevices) break;
                if (used.Add(slot)) clean[key] = slot;
            }
        }
        Positions = clean;
    }

    internal static DeviceTopology Empty => new(0, null);

    internal DeviceTopology EnsureDevices(string selfPin, IEnumerable<string> peerPins)
    {
        var all = new List<string>();
        var selfKey = selfPin.ToUpperInvariant();
        all.Add(selfKey);
        foreach (var p in peerPins)
        {
            var pk = p.ToUpperInvariant();
            if (!all.Contains(pk, StringComparer.OrdinalIgnoreCase) && all.Count < MaxDevices)
                all.Add(pk);
        }
        // Canonical deterministic ordering across ALL peers so every device computes the EXACT SAME default 3x4 grid!
        all.Sort(StringComparer.OrdinalIgnoreCase);

        // Revision == 0 means nobody has manually dragged tiles yet: always compute canonical centered placement.
        var map = Revision == 0
            ? new Dictionary<string, GridSlot>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, GridSlot>(Positions, StringComparer.OrdinalIgnoreCase);

        // Remove stale entries no longer in self + trusted peers
        var validSet = new HashSet<string>(all, StringComparer.OrdinalIgnoreCase);
        foreach (var existing in map.Keys.Where(k => !validSet.Contains(k)).ToArray())
            map.Remove(existing);

        // Ensure valid unique slots and auto-place any newly added device centered
        var occupied = new HashSet<GridSlot>(map.Values);
        foreach (var key in all)
        {
            if (map.ContainsKey(key)) continue;
            foreach (var candidate in PreferredSlots)
            {
                if (occupied.Add(candidate))
                {
                    map[key] = candidate;
                    break;
                }
            }
        }

        return new DeviceTopology(Revision, map);
    }

    internal DeviceTopology MoveOrSwap(string pin, int targetRow, int targetCol)
    {
        var dst = new GridSlot(targetRow, targetCol);
        if (!dst.IsValid) return this;
        var key = pin.ToUpperInvariant();
        if (!Positions.TryGetValue(key, out var src) || src == dst) return this;

        var map = new Dictionary<string, GridSlot>(Positions, StringComparer.OrdinalIgnoreCase);
        var occupant = map.FirstOrDefault(kv => kv.Value == dst).Key;
        map[key] = dst;
        if (occupant is not null) map[occupant] = src;
        return new DeviceTopology(Revision + 1, map);
    }

    internal string? DeviceAt(int row, int col)
    {
        var slot = new GridSlot(row, col);
        foreach (var (pin, pos) in Positions)
            if (pos == slot) return pin;
        return null;
    }

    internal string? GetNeighbor(string devicePin, EdgeDirection direction)
    {
        if (!Positions.TryGetValue(devicePin, out var slot)) return null;
        var next = direction switch
        {
            EdgeDirection.Left => new GridSlot(slot.Row, slot.Col - 1),
            EdgeDirection.Right => new GridSlot(slot.Row, slot.Col + 1),
            EdgeDirection.Top => new GridSlot(slot.Row - 1, slot.Col),
            _ => new GridSlot(slot.Row + 1, slot.Col)
        };
        if (!next.IsValid) return null;
        return DeviceAt(next.Row, next.Col);
    }

    internal int ComputeNeighborMask(string devicePin, IReadOnlySet<string> onlinePins)
    {
        var mask = 0;
        for (var d = 0; d < 4; d++)
        {
            var dir = (EdgeDirection)d;
            if (GetNeighbor(devicePin, dir) is { } neighbor && onlinePins.Contains(neighbor))
                mask |= 1 << d;
        }
        return mask;
    }

    internal bool HasAdjacentOnlinePeer(string pinA, string pinB)
    {
        if (!Positions.TryGetValue(pinA, out var a) || !Positions.TryGetValue(pinB, out var b)) return false;
        return Math.Abs(a.Row - b.Row) + Math.Abs(a.Col - b.Col) == 1;
    }

    internal byte[] Encode()
    {
        // Format: Revision(8) + Count(1) + N * [PinBytes(32) + Row(1) + Col(1)]
        var valid = Positions
            .Where(kv => kv.Key.Length == 64 && kv.Value.IsValid)
            .Take(MaxDevices)
            .ToArray();
        var buf = new byte[9 + valid.Length * 34];
        BinaryPrimitives.WriteInt64BigEndian(buf, Revision);
        buf[8] = (byte)valid.Length;
        var offset = 9;
        foreach (var (pin, slot) in valid)
        {
            Convert.FromHexString(pin).CopyTo(buf, offset);
            buf[offset + 32] = (byte)slot.Row;
            buf[offset + 33] = (byte)slot.Col;
            offset += 34;
        }
        return buf;
    }

    internal static DeviceTopology Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 9) throw new InvalidDataException("拓扑消息长度无效。");
        var rev = BinaryPrimitives.ReadInt64BigEndian(data);
        var count = data[8];
        if (rev < 0 || count > MaxDevices || data.Length != 9 + count * 34)
            throw new InvalidDataException("拓扑消息内容无效。");
        var map = new Dictionary<string, GridSlot>(count, StringComparer.OrdinalIgnoreCase);
        var offset = 9;
        for (var i = 0; i < count; i++)
        {
            var pin = Convert.ToHexString(data.Slice(offset, 32));
            var slot = new GridSlot(data[offset + 32], data[offset + 33]);
            if (!slot.IsValid) throw new InvalidDataException("拓扑网格坐标越界。");
            map[pin] = slot;
            offset += 34;
        }
        return new DeviceTopology(rev, map);
    }

    internal Dictionary<string, GridSlot> ToMutableMap() =>
        new(Positions, StringComparer.OrdinalIgnoreCase);
}
