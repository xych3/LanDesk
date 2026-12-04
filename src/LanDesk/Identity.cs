using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using LanDesk.Core.Protocol;

namespace LanDesk;

internal sealed class Identity : IDisposable
{
    private readonly FileStream processLock;
    private readonly string folder;
    internal X509Certificate2 Certificate { get; }
    internal byte[] Fingerprint => Certificate.GetCertHash(HashAlgorithmName.SHA256);

    internal Identity(bool host)
    {
        var role = host ? "Host" : "Guest";
        var stateRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanDesk");
        folder = Path.Combine(stateRoot, role);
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
            var keyName = "LanDesk." + role + ".v1";
            var legacyKey = "LanDesk.Phase1." + role + ".v1";
            var certPath = Path.Combine(folder, "identity.cer");
            if (!CngKey.Exists(keyName) && CngKey.Exists(legacyKey))
            {
                // Existing non-exportable keys remain in their original CNG slots.
                keyName = legacyKey;
                var previous = Path.Combine(stateRoot, "Phase1", role);
                ImportIfMissing(previous, "identity.cer");
                if (File.Exists(certPath)) ImportIfMissing(previous, "peer.pin");
            }
            using var key = CngKey.Exists(keyName)
                ? CngKey.Open(keyName)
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

    private void ImportIfMissing(string previous, string name)
    {
        var source = Path.Combine(previous, name);
        var destination = Path.Combine(folder, name);
        if (!File.Exists(destination) && File.Exists(source))
            AtomicWrite(destination, File.ReadAllBytes(source));
    }

    internal byte[]? LoadPin()
    {
        var path = Path.Combine(folder, "peer.pin");
        if (!File.Exists(path))
            return null;
        var pin = File.ReadAllBytes(path);
        return pin.Length == SHA256.HashSizeInBytes
            ? pin
            : throw new InvalidDataException("保存的设备指纹无效。请使用 --pair 重新配对。");
    }

    internal void SavePin(byte[] pin) => AtomicWrite(Path.Combine(folder, "peer.pin"), pin);

    internal void WriteMeasurement(string result) =>
        File.AppendAllText(Path.Combine(folder, "latency.txt"), $"{DateTimeOffset.Now:O} {result}{Environment.NewLine}");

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
        processLock.Dispose();
    }
}
