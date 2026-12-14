using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace LanDesk;

// The UI exchanges metadata and explicit user actions, including a one-time pairing code.
// Raw input, clipboard bodies and file data never pass through this monitoring loop.
internal enum CoreOp
{
    Start, Poll, Settings, Input, Topology, Refresh, Forget, PauseClipboard,
    PauseSend, CancelSend, Enqueue, Confirm, Reassign, Discard, CopyReceipt,
    PinHistory, DeleteHistory, ClearClipboard, ClearTransfers, Pair, EndPair
}

internal sealed record CoreCommand(CoreOp Op, DesktopPreferences? Prefs = null, bool? Flag = null,
    string? Peer = null, Guid Id = default, string[]? Paths = null, string? Address = null,
    int Port = 0, string? Code = null, bool Strict = false, bool Elevated = false, bool LockLocal = false, uint Stamp = 0, bool UserProfile = false, bool AlternateInbox = false);

internal sealed record CoreProgress(Guid Batch, string Name, int Index, int Count, bool Manual,
    TransferStage Stage, long Completed, long Total, double Speed)
{
    internal static CoreProgress? Of(TransferProgress? p) => p is null ? null :
        new(p.Batch, p.Name, p.Index, p.Count, p.IsManual, p.Stage, p.CompletedBytes, p.TotalBytes, p.BytesPerSecond);

    internal TransferProgress View()
    {
        var p = new TransferProgress(Batch, Name, Index, Count, Manual);
        p.Report(Stage, Completed, Total);
        p.SetDisplaySpeed(Speed);
        return p;
    }
}

internal sealed record CoreReceipt(Guid Id, string Summary, string Short, string Detail, bool HasFiles,
    bool CanCopy, bool Copied, int Missing, bool Manual);
internal sealed record CoreConfirmation(Guid Id, string Summary, string Preview, long Started);
internal sealed record PairUpdate(Guid Id, ConnectionState? Status, bool Finished = false,
    string? Pin = null, string? Name = null, string? Error = null);
internal sealed record CoreAlert(string Peer, byte Kind, long Actual, long Limit);
internal sealed record CoreReply(ConnectionState State, string? Pin, byte[]? Topology, int Mask, bool Locked,
    bool Ready, string? ActivePeer, string Status, string? Notice, int Queued, string? Target, Guid? BatchId, bool SendPaused,
    CoreProgress? Sending, CoreProgress? Receiving, CoreConfirmation? Confirmation,
    CoreReceipt? Receipt, ClipboardToastNotice? Clipboard, int HistoryRevision, int ClipRevision,
    PairUpdate? Pairing, CoreAlert? Alert, bool Accepted, string? Error, bool Terminal);

internal static class CoreProtocol
{
    internal const int MaxBytes = 2 * 1024 * 1024;

    internal static async Task WriteAsync<T>(Stream pipe, T data, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("本机控制消息过大。");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, token).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream pipe, CancellationToken token)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) throw new InvalidDataException("无效的本机消息长度。");
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("本机消息为空。");
    }

    internal static void Verify(PipeStream pipe, Process expected)
    {
        bool ok = pipe is NamedPipeServerStream
            ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)
            : GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid);
        using var current = Process.GetCurrentProcess();
        if (!ok || pid != expected.Id || expected.HasExited || expected.SessionId != current.SessionId ||
            !string.Equals(expected.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("本机通信进程身份不匹配。");
    }

    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle h, out uint pid);
    [DllImport("kernel32.dll")] private static extern bool GetNamedPipeClientProcessId(SafePipeHandle h, out uint pid);
}
