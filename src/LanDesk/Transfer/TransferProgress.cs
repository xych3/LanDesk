using System.Diagnostics;

namespace LanDesk;

internal enum TransferStage
{
    Waiting,
    Preparing,
    Transferring,
    Verifying,
    Completed,
    Reconnecting,
    Retrying,
    Partial,
    Failed,
    Cancelled,
    Paused
}

internal sealed class TransferProgress(Guid batch, string name, int index, int count, bool isManual = false)
{
    private readonly object rateGate = new();
    private long completedBytes;
    private long totalBytes = -1;
    private volatile TransferStage stage;
    private long lastSampleTick;
    private long lastSampleBytes;
    private double smoothedBps;

    internal Guid Batch => batch;
    internal string Name => name;
    internal int Index => index;
    internal int Count => count;
    internal bool IsManual => isManual;
    internal long CompletedBytes => Interlocked.Read(ref completedBytes);
    internal long TotalBytes => Interlocked.Read(ref totalBytes);
    internal TransferStage Stage
    {
        get => stage;
        set
        {
            if (stage != value && value != TransferStage.Transferring)
            {
                lock (rateGate)
                {
                    smoothedBps = 0;
                    lastSampleTick = 0;
                    lastSampleBytes = 0;
                }
            }
            stage = value;
        }
    }

    internal double BytesPerSecond
    {
        get
        {
            if (stage != TransferStage.Transferring) return 0;
            lock (rateGate)
            {
                if (lastSampleTick == 0 || Stopwatch.GetElapsedTime(lastSampleTick) > TimeSpan.FromSeconds(4))
                    return 0;
                return smoothedBps;
            }
        }
    }

    internal TimeSpan? EstimatedRemaining
    {
        get
        {
            var bps = BytesPerSecond;
            var total = TotalBytes;
            var done = CompletedBytes;
            if (bps < 1024 || total <= 0 || done >= total) return null;
            var seconds = (total - done) / bps;
            if (seconds < 0 || seconds > 86400 * 7) return null;
            return TimeSpan.FromSeconds(seconds);
        }
    }

    internal void Report(TransferStage next, long completed, long total)
    {
        Interlocked.Exchange(ref completedBytes, completed);
        Interlocked.Exchange(ref totalBytes, total);
        if (next == TransferStage.Transferring)
        {
            var now = Stopwatch.GetTimestamp();
            lock (rateGate)
            {
                if (lastSampleTick == 0 || completed < lastSampleBytes)
                {
                    lastSampleTick = now;
                    lastSampleBytes = completed;
                    smoothedBps = 0;
                }
                else
                {
                    var dt = Stopwatch.GetElapsedTime(lastSampleTick, now).TotalSeconds;
                    var db = completed - lastSampleBytes;
                    if (dt >= 0.25 && db > 0)
                    {
                        var instant = db / dt;
                        smoothedBps = smoothedBps <= 0 ? instant : smoothedBps * 0.72 + instant * 0.28;
                        lastSampleTick = now;
                        lastSampleBytes = completed;
                    }
                }
            }
        }
        Stage = next;
    }

    internal void SetDisplaySpeed(double bytesPerSecond)
    {
        lastSampleTick = Stopwatch.GetTimestamp();
        smoothedBps = bytesPerSecond;
    }

    internal static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond < 1024) return $"{bytesPerSecond:0} B/s";
        var kib = bytesPerSecond / 1024.0;
        if (kib < 1024) return $"{kib:0.#} KiB/s";
        return $"{kib / 1024.0:0.#} MiB/s";
    }

    internal static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalSeconds < 1) return "即将完成";
        if (eta.TotalMinutes < 1) return $"剩余 {(int)Math.Ceiling(eta.TotalSeconds)} 秒";
        if (eta.TotalHours < 1) return $"剩余 {eta.Minutes} 分 {eta.Seconds:00} 秒";
        return $"剩余 {(int)eta.TotalHours} 小时 {eta.Minutes:00} 分";
    }
}
