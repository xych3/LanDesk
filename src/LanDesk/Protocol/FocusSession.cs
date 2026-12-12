namespace LanDesk.Protocol;

public enum FocusPhase { Local, Entering, Armed, RemoteActive, Releasing }

/// <summary>One endpoint's focus state for one authenticated connection. Invoke from one event loop.</summary>
public sealed class FocusSession(TimeProvider timeProvider)
{
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMilliseconds(1800);
    public static readonly TimeSpan PingInterval = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan IdlePingInterval = TimeSpan.FromMilliseconds(600);

    private ulong epoch;
    private readonly (ulong Nonce, long Sent)[] probes = new (ulong, long)[8];
    private int nextProbeSlot;
    private long leaseStart;

    private volatile FocusPhase phase;
    public FocusPhase Phase { get => phase; private set => phase = value; }
    public ulong Epoch => epoch;

    public ulong BeginEnter()
    {
        if (CheckExpiry() != FocusPhase.Local)
            throw new InvalidOperationException("Release the existing focus epoch before entering another.");

        epoch = checked(epoch + 1);
        Transition(FocusPhase.Entering);
        return epoch;
    }

    public bool TryPrepareTarget(ulong candidate)
    {
        if (CheckExpiry() != FocusPhase.Local || candidate == 0)
            return false;
        epoch = candidate;
        Transition(FocusPhase.Armed);
        return true;
    }

    public bool TryRenew(ulong candidate)
    {
        if (CheckExpiry() != FocusPhase.RemoteActive || candidate != epoch)
            return false;
        leaseStart = timeProvider.GetTimestamp();
        return true;
    }

    public bool TryAcceptReady(ulong candidate)
    {
        if (CheckExpiry() != FocusPhase.Entering || candidate != epoch)
            return false;
        Transition(FocusPhase.Armed);
        return true;
    }

    public bool TryActivate(ulong candidate)
    {
        if (CheckExpiry() != FocusPhase.Armed || candidate != epoch)
            return false;
        Transition(FocusPhase.RemoteActive);
        return true;
    }

    public bool CanApplyInput(ulong candidate) =>
        CheckExpiry() == FocusPhase.RemoteActive && candidate == epoch;

    public bool TryBeginRelease()
    {
        if (CheckExpiry() is FocusPhase.Local or FocusPhase.Releasing)
            return false;
        // Keep the original deadline. Releasing stops input immediately without extending its lease.
        Phase = FocusPhase.Releasing;
        Array.Clear(probes);
        return true;
    }

    public bool TryRelease(ulong candidate)
    {
        if (CheckExpiry() == FocusPhase.Local || candidate != epoch)
            return false;
        ForceLocal();
        return true;
    }

    public ulong BeginProbe()
    {
        if (CheckExpiry() != FocusPhase.RemoteActive)
            throw new InvalidOperationException("Probes renew only an active focus epoch.");

        // Probe IDs cannot be predicted from previous replies. A new ping does not overwrite a recent ping.
        Span<byte> nonce = stackalloc byte[sizeof(ulong)];
        ulong nextProbe;
        do
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);
            nextProbe = BitConverter.ToUInt64(nonce);
        }
        while (nextProbe == 0 || Array.Exists(probes, probe => probe.Nonce == nextProbe));

        probes[nextProbeSlot] = (nextProbe, timeProvider.GetTimestamp());
        nextProbeSlot = (nextProbeSlot + 1) % probes.Length;
        return nextProbe;
    }

    public bool TryAcceptProbeReply(ulong candidate, ulong probe)
    {
        if (CheckExpiry() != FocusPhase.RemoteActive || candidate != epoch || probe == 0)
            return false;
        for (var slot = 0; slot < probes.Length; slot++)
        {
            if (probes[slot].Nonce != probe) continue;
            var now = timeProvider.GetTimestamp();
            var sent = probes[slot].Sent;
            probes[slot] = default;
            if (timeProvider.GetElapsedTime(sent, now) >= LeaseDuration) return false;
            leaseStart = now;
            return true;
        }
        return false;
    }

    public FocusPhase CheckExpiry()
    {
        if (Phase != FocusPhase.Local && timeProvider.GetElapsedTime(leaseStart) >= LeaseDuration)
            ForceLocal();
        return Phase;
    }

    public void ForceLocal()
    {
        Phase = FocusPhase.Local;
        Array.Clear(probes);
    }

    private void Transition(FocusPhase phase)
    {
        Phase = phase;
        leaseStart = timeProvider.GetTimestamp();
    }
}
