using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LanDesk;

internal static class Pairing
{
    private static readonly byte[] Magic = "LanDesk-SPAKE2+-v1"u8.ToArray();
    private const int ShareLength = 65;
    private const int ConfirmationLength = 32;
    private const int PinLength = SHA256.HashSizeInBytes;
    private const int NonceLength = 32;

    internal static async Task<byte[]> ExchangeAsync(Stream stream, bool host, byte[] localPin, string number,
        CancellationToken token, Func<bool>? reserveOnlineAttempt = null)
    {
        if (number.Length != 8 || number.Any(character => character is < '0' or > '9'))
            throw new ArgumentException("配对码须为八位数字。", nameof(number));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        token = deadline.Token;

        byte[] peerPin = new byte[PinLength];
        byte[] nonce = new byte[NonceLength];
        if (host)
        {
            var hello = new byte[Magic.Length + PinLength];
            await stream.ReadExactlyAsync(hello, token).ConfigureAwait(false);
            if (!hello.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new AuthenticationException("对端未发起 LanDesk 配对。");
            hello.AsSpan(Magic.Length).CopyTo(peerPin);
            RandomNumberGenerator.Fill(nonce);
            await stream.WriteAsync(Combine(Magic, localPin, nonce), token).ConfigureAwait(false);
        }
        else
        {
            await stream.WriteAsync(Combine(Magic, localPin), token).ConfigureAwait(false);
            var reply = new byte[Magic.Length + PinLength + NonceLength];
            await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
            if (!reply.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new AuthenticationException("主机未开启 LanDesk 配对。");
            reply.AsSpan(Magic.Length, PinLength).CopyTo(peerPin);
            reply.AsSpan(Magic.Length + PinLength).CopyTo(nonce);
        }

        // Roles and version are fixed by Magic and the ordered fingerprint fields.
        var binding = Combine(Magic, host ? peerPin : localPin, host ? localPin : peerPin, nonce);
        var code = Encoding.ASCII.GetBytes(number);
        try
        {
            using var state = PakeCreate(host ? 0 : 1, code, binding, (uint)binding.Length);
            Require(!state.IsInvalid);
            byte[] share = new byte[ShareLength];
            byte[] verifierReply = new byte[ShareLength + ConfirmationLength];
            byte[] proverReply = new byte[ConfirmationLength];
            if (host)
            {
                await stream.ReadExactlyAsync(share, token).ConfigureAwait(false);
                Require(VerifierShare(state, share, verifierReply) == 1);
                // A verifier confirmation itself permits one online guess, even if the client disconnects next.
                if (reserveOnlineAttempt is not null && !reserveOnlineAttempt())
                    throw new AuthenticationException("本次配对的尝试次数已用完。");
                await stream.WriteAsync(verifierReply, token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(proverReply, token).ConfigureAwait(false);
                Require(VerifierConfirm(state, proverReply) == 1);
            }
            else
            {
                Require(ProverShare(state, share) == 1);
                await stream.WriteAsync(share, token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(verifierReply, token).ConfigureAwait(false);
                Require(ProverConfirm(state, verifierReply, proverReply) == 1);
                await stream.WriteAsync(proverReply, token).ConfigureAwait(false);
            }
            return peerPin;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(code);
        }
    }

    private static byte[] Combine(params byte[][] fields)
    {
        var result = new byte[fields.Sum(field => field.Length)];
        var offset = 0;
        foreach (var field in fields)
        {
            field.CopyTo(result, offset);
            offset += field.Length;
        }
        return result;
    }

    private static void Require(bool okay)
    {
        if (!okay)
            throw new AuthenticationException("SPAKE2+ 配对确认失败。请核对本次配对码。");
    }

    private sealed class PakeHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle()
        {
            PakeFree(handle);
            return true;
        }
    }

    private const string Library = "LanDeskPairing";
    [DllImport(Library, EntryPoint = "ld_pake_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern PakeHandle PakeCreate(int prover, byte[] code, byte[] context, uint length);
    [DllImport(Library, EntryPoint = "ld_pake_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void PakeFree(nint handle);
    [DllImport(Library, EntryPoint = "ld_pake_share", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ProverShare(PakeHandle handle, [Out] byte[] share);
    [DllImport(Library, EntryPoint = "ld_pake_verifier_share", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VerifierShare(PakeHandle handle, byte[] share, [Out] byte[] reply);
    [DllImport(Library, EntryPoint = "ld_pake_prover_confirm", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ProverConfirm(PakeHandle handle, byte[] reply, [Out] byte[] confirmation);
    [DllImport(Library, EntryPoint = "ld_pake_verifier_confirm", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VerifierConfirm(PakeHandle handle, byte[] confirmation);
}
