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
        if (Phase != FocusPhase.Local)
            throw new InvalidOperationException("Release the existing focus epoch before entering another.");

        epoch = checked(epoch + 1);
        Transition(FocusPhase.Entering);
        return epoch;
    }

    public bool TryPrepareTarget(ulong candidate)
    {
        if (Phase != FocusPhase.Local || candidate == 0)
            return false;
        epoch = candidate;
        Transition(FocusPhase.Armed);
        return true;
    }

    public bool TryRenew(ulong candidate)
    {
        if (!CanApplyInput(candidate))
            return false;
        leaseStart = timeProvider.GetTimestamp();
        return true;
    }

    public bool TryAcceptReady(ulong candidate)
    {
        if (Phase != FocusPhase.Entering || candidate != epoch || Expired)
            return false;
        Transition(FocusPhase.Armed);
        return true;
    }

    public bool TryActivate(ulong candidate)
    {
        if (Phase != FocusPhase.Armed || candidate != epoch || Expired)
            return false;
        Transition(FocusPhase.RemoteActive);
        return true;
    }

    public bool CanApplyInput(ulong candidate) =>
        Phase == FocusPhase.RemoteActive && candidate == epoch && !Expired;

    public bool TryBeginRelease()
    {
        if (Phase is FocusPhase.Local or FocusPhase.Releasing || Expired)
            return false;
        // Keep the original deadline. Releasing stops input immediately without extending its lease.
        Phase = FocusPhase.Releasing;
        Array.Clear(probes);
        return true;
    }

    public bool TryRelease(ulong candidate)
    {
        if (Phase == FocusPhase.Local || candidate != epoch || Expired)
            return false;
        ForceLocal();
        return true;
    }

    public bool TryBeginProbe(out ulong nonceId)
    {
        nonceId = 0;
        if (!CanApplyInput(epoch)) return false;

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
        nonceId = nextProbe;
        return true;
    }

    public bool TryAcceptProbeReply(ulong candidate, ulong probe)
    {
        if (!CanApplyInput(candidate) || probe == 0)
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

    // A late input or pong must not silently consume expiry. The control loop
    // owns the transition so it can release both the router and native agent.
    internal bool Expired => Phase != FocusPhase.Local && timeProvider.GetElapsedTime(leaseStart) >= LeaseDuration;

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
