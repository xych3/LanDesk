using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanDesk.Protocol;

/// <summary>TLS transport for a device authenticated by the application and already pinned.</summary>
public static class PinnedTls
{
    public static readonly SslApplicationProtocol ControlProtocol = new("landesk-control/8");
    internal static readonly SslApplicationProtocol UpgradeProtocol = new("landesk-upgrade/1");
    public static readonly SslApplicationProtocol DataProtocol = new("landesk-data/8");
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ClockSkewAllowance = TimeSpan.FromHours(48);

    public static Task<SslStream> ConnectAsync(Stream transport, X509Certificate2 localIdentity,
        ReadOnlyMemory<byte> serverPin, CancellationToken cancellationToken = default) =>
        ConnectAsync(transport, localIdentity, [serverPin.ToArray()], ControlProtocol, cancellationToken);

    public static Task<SslStream> ConnectAsync(Stream transport, X509Certificate2 localIdentity,
        IReadOnlyList<byte[]> serverPins, SslApplicationProtocol channel, CancellationToken cancellationToken)
    {
        var remoteCertificateCheck = VerifyPins(serverPins);
        var protocol = SupportedProtocols();
        return AuthenticateAsync(transport, localIdentity,
            (stream, token) => stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "landesk-peer",
                EnabledSslProtocols = protocol,
                ApplicationProtocols = [channel],
                AllowTlsResume = false,
                AllowRenegotiation = false,
                CertificateChainPolicy = OfflineChainPolicy(),
                RemoteCertificateValidationCallback = remoteCertificateCheck,
                ClientCertificates = [localIdentity],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => localIdentity
            }, token), protocol, [channel], cancellationToken);
    }

    public static Task<SslStream> AcceptAsync(Stream transport, X509Certificate2 localIdentity,
        ReadOnlyMemory<byte> clientPin, CancellationToken cancellationToken = default) =>
        AcceptAsync(transport, localIdentity, [clientPin.ToArray()], [ControlProtocol], cancellationToken);

    public static Task<SslStream> AcceptAsync(Stream transport, X509Certificate2 localIdentity,
        IReadOnlyList<byte[]> clientPins, List<SslApplicationProtocol> channels, CancellationToken cancellationToken)
    {
        var remoteCertificateCheck = VerifyPins(clientPins);
        var protocol = SupportedProtocols();
        return AuthenticateAsync(transport, localIdentity,
            (stream, token) => stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = SslStreamCertificateContext.Create(localIdentity, null, offline: true),
                ClientCertificateRequired = true,
                EnabledSslProtocols = protocol,
                ApplicationProtocols = channels,
                AllowTlsResume = false,
                AllowRenegotiation = false,
                CertificateChainPolicy = OfflineChainPolicy(),
                RemoteCertificateValidationCallback = remoteCertificateCheck
            }, token), protocol, channels, cancellationToken);
    }

    public static byte[] PeerPin(SslStream stream) => stream.RemoteCertificate?.GetCertHash(HashAlgorithmName.SHA256)
        ?? throw new AuthenticationException("The authenticated peer certificate is missing.");

    private static SslProtocols SupportedProtocols() =>
        OperatingSystem.IsWindows() && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)
            ? SslProtocols.Tls12 : SslProtocols.Tls12 | SslProtocols.Tls13;

    private static async Task<SslStream> AuthenticateAsync(Stream transport, X509Certificate2 identity,
        Func<SslStream, CancellationToken, Task> handshake, SslProtocols protocol,
        IReadOnlyCollection<SslApplicationProtocol> channels, CancellationToken cancellationToken)
    {
        if (!identity.HasPrivateKey)
            throw new ArgumentException("The local certificate needs its private key.", nameof(identity));

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(HandshakeTimeout);
        var stream = new SslStream(transport);
        try
        {
            await handshake(stream, deadline.Token).ConfigureAwait(false);
            if (!stream.IsMutuallyAuthenticated || stream.RemoteCertificate is null ||
                !channels.Contains(stream.NegotiatedApplicationProtocol) ||
                stream.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) || (stream.SslProtocol & protocol) == 0)
                throw new AuthenticationException("The peer did not negotiate a mutually authenticated LanDesk channel.");
            if (stream.SslProtocol == SslProtocols.Tls12 && stream.NegotiatedCipherSuite is not
                (TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256 or
                 TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384))
                throw new AuthenticationException("LanDesk TLS 1.2 requires ECDHE/ECDSA with AES-GCM.");
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static RemoteCertificateValidationCallback VerifyPins(IReadOnlyList<byte[]> pins)
    {
        if (pins.Count == 0 || pins.Any(pin => pin.Length != SHA256.HashSizeInBytes))
            throw new ArgumentException("Expected full certificate SHA-256 pins.", nameof(pins));
        var expected = pins.Select(pin => pin.ToArray()).ToArray();
        return (_, certificate, _, _) =>
        {
            if (certificate is not X509Certificate2 remote)
                return false;
            var now = DateTime.UtcNow;
            if (now + ClockSkewAllowance < remote.NotBefore.ToUniversalTime() || now > remote.NotAfter.ToUniversalTime())
                return false;
            var actual = remote.GetCertHash(HashAlgorithmName.SHA256);
            return expected.Any(pin => CryptographicOperations.FixedTimeEquals(actual, pin));
        };
    }

    private static X509ChainPolicy OfflineChainPolicy() => new()
    {
        RevocationMode = X509RevocationMode.NoCheck,
        DisableCertificateDownloads = true
    };
}
