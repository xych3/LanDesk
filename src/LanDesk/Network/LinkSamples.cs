using System.Diagnostics;

namespace LanDesk;

// Single writer on the control loop. A slow or duplicate reply never becomes
// a sample for a later heartbeat, nor can a measurement renew focus.
internal sealed class LinkSamples
{
    private readonly (ulong Epoch, ulong Nonce, long Time)[] probes = new (ulong, ulong, long)[12];
    private readonly double[] values = new double[32];
    private int next, count, index;
    private long lastUpdate;
    private string? summary;
    internal string? Summary => Volatile.Read(ref summary);

    internal void Track(ulong epoch, ulong nonce, long time)
    {
        probes[next] = (epoch, nonce, time);
        next = (next + 1) % probes.Length;
    }

    internal void Accept(ulong epoch, ulong nonce, long now)
    {
        if (nonce == 0) return;
        for (var i = 0; i < probes.Length; i++)
        {
            var probe = probes[i];
            if (probe.Epoch != epoch || probe.Nonce != nonce) continue;
            probes[i] = default;
            var ms = Stopwatch.GetElapsedTime(probe.Time, now).TotalMilliseconds;
            if (ms is < 0 or > 3000) return;
            values[index] = ms;
            index = (index + 1) % values.Length;
            count = Math.Min(count + 1, values.Length);
            if (count < 4 || (lastUpdate != 0 && Stopwatch.GetElapsedTime(lastUpdate, now).TotalSeconds < 3)) return;
            lastUpdate = now;
            Span<double> sorted = stackalloc double[count];
            values.AsSpan(0, count).CopyTo(sorted);
            sorted.Sort();
            var median = (sorted[(count - 1) / 2] + sorted[count / 2]) / 2;
            var tail = sorted[(int)Math.Ceiling(count * .95) - 1];
            Volatile.Write(ref summary, $"RTT {median:0.#} ms · P95 {tail:0.#} ms");
            return;
        }
    }
}
