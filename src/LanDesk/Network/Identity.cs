using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using LanDesk.Protocol;

namespace LanDesk;

internal sealed class Identity : IDisposable
{
    internal const int MaxPeers = 11; // Self + up to 11 paired devices = 12 devices on the 3x4 grid
    private const string KeyPrefix = "LanDesk.Portable.";

    private readonly FileStream? processLock;
    private readonly string folder;
    internal X509Certificate2 Certificate { get; }
    internal byte[] Fingerprint => Certificate.GetCertHash(HashAlgorithmName.SHA256);
    internal string FingerprintHex => Convert.ToHexString(Fingerprint);

    internal Identity(X509Certificate2 ephemeralCertificate)
    {
        Certificate = ephemeralCertificate;
        folder = string.Empty;
    }

    internal Identity()
    {
        folder = DeviceFolder();

        var acl = new DirectorySecurity();
        using var user = WindowsIdentity.GetCurrent();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        new DirectoryInfo(folder).Create(acl);

        processLock = File.Open(Path.Combine(folder, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None);
        try
        {
            var keyNameFile = Path.Combine(folder, "key.name");
            var certPath = Path.Combine(folder, "identity.cer");
            var exists = File.Exists(certPath);
            var keyName = exists && File.Exists(keyNameFile) ? File.ReadAllText(keyNameFile).Trim()
                : KeyPrefix + Guid.NewGuid().ToString("N");
            if (exists && (!keyName.StartsWith(KeyPrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(keyName[KeyPrefix.Length..], "N", out _) || !CngKey.Exists(keyName)))
                throw new IOException("这份 Data 的设备密钥不属于当前 Windows 用户。请保留原目录，在新目录解压干净的程序包并重新配对。");
            if (!exists && File.Exists(Path.Combine(folder, "peers.pins")))
                throw new IOException("设备证书缺失，不能沿用原信任列表。请在新目录解压后重新配对。");
            using var key = exists ? CngKey.Open(keyName)
                : CngKey.Create(CngAlgorithm.ECDsaP256, keyName, new CngKeyCreationParameters
                {
                    KeyUsage = CngKeyUsages.Signing,
                    ExportPolicy = CngExportPolicies.None
                });
            using var privateKey = new ECDsaCng(key);
            if (File.Exists(certPath))
            {
                using var publicCertificate = X509CertificateLoader.LoadCertificateFromFile(certPath);
                Certificate = publicCertificate.CopyWithPrivateKey(privateKey);
            }
            else
            {
                var request = new CertificateRequest("CN=LanDesk Device", privateKey, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                var now = DateTimeOffset.UtcNow;
                using var generated = request.CreateSelfSigned(now - PinnedTls.ClockSkewAllowance, now.AddYears(3));
                AtomicWrite(keyNameFile, System.Text.Encoding.UTF8.GetBytes(keyName));
                AtomicWrite(certPath, generated.RawData);
                using var publicCertificate = X509CertificateLoader.LoadCertificateFromFile(certPath);
                Certificate = publicCertificate.CopyWithPrivateKey(privateKey);
            }
        }
        catch
        {
            processLock.Dispose();
            throw;
        }
    }

    private static string DeviceFolder() => PortableData.Device;
    internal static string DiagnosticsFolder() => PortableData.Logs;
    internal static byte[][] KnownPeers() => ReadPeers(DeviceFolder());

    internal static string? TryReadLocalFingerprintHex()
    {
        var certPath = Path.Combine(DeviceFolder(), "identity.cer");
        if (!File.Exists(certPath)) return null;
        try
        {
            using var cert = X509CertificateLoader.LoadCertificateFromFile(certPath);
            return Convert.ToHexString(cert.GetCertHash(HashAlgorithmName.SHA256));
        }
        catch { return null; }
    }

    internal byte[][] LoadPeers() => ReadPeers(folder);

    private static byte[][] ReadPeers(string directory)
    {
        var path = Path.Combine(directory, "peers.pins");
        if (!File.Exists(path)) return [];
        var data = ReadPinsFile(path, 16 * SHA256.HashSizeInBytes);
        if (data.Length % SHA256.HashSizeInBytes != 0) throw new InvalidDataException("设备信任表格式无效。");
        return data.Chunk(SHA256.HashSizeInBytes).Take(MaxPeers).ToArray();
    }

    internal void SavePeer(byte[] pin)
    {
        if (pin.Length != SHA256.HashSizeInBytes) throw new ArgumentException("Expected a SHA-256 pin.", nameof(pin));
        if (CryptographicOperations.FixedTimeEquals(pin, Fingerprint)) return;
        var pins = LoadPeers();
        if (pins.Any(item => CryptographicOperations.FixedTimeEquals(item, pin))) return;
        if (pins.Length >= MaxPeers) throw new InvalidOperationException("已达到 12 台设备上限（最多配对 11 台其他设备），请先移除不用的设备。");
        AtomicWrite(Path.Combine(folder, "peers.pins"), pins.Append(pin).SelectMany(item => item).ToArray());
    }

    internal bool ForgetPeer(byte[] pin)
    {
        var pins = LoadPeers();
        var remaining = pins.Where(item => !CryptographicOperations.FixedTimeEquals(item, pin)).ToArray();
        if (remaining.Length == pins.Length) return false;
        AtomicWrite(Path.Combine(folder, "peers.pins"), remaining.SelectMany(item => item).ToArray());
        return true;
    }

    private static byte[] ReadPinsFile(string path, int limit)
    {
        using var file = File.OpenRead(path);
        if (file.Length > limit) throw new InvalidDataException("设备信任表超出容量。");
        var data = new byte[checked((int)file.Length)];
        file.ReadExactly(data);
        if (file.ReadByte() != -1) throw new InvalidDataException("读取时设备信任表发生变化。");
        return data;
    }

    private readonly object measurementGate = new();

    internal void WriteMeasurement(string result)
    {
        try { lock (measurementGate) AppendMeasurement(result); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void AppendMeasurement(string result)
    {
        var path = Path.Combine(DiagnosticsFolder(), "latency.txt");
        var current = new FileInfo(path);
        if (current.Exists && current.Length >= 4 * 1024 * 1024)
            File.Move(path, Path.Combine(DiagnosticsFolder(), "latency.previous.txt"), overwrite: true);
        File.AppendAllText(path, $"{DateTimeOffset.Now:O} {result}{Environment.NewLine}");
    }

    private static void AtomicWrite(string path, byte[] data)
    {
        var temp = path + ".new";
        using (var file = File.Open(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(data);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    public void Dispose()
    {
        Certificate.Dispose();
        processLock?.Dispose();
    }
}
