using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Net;
using System.Net.Sockets;
using LanDesk.Transfer;
using System.Reflection;
using System.Security.Cryptography;
using LanDesk;

internal static partial class TestSuiteProgram
{
    // Exercise the production path resolver from two different physical locations.
    // The child process deliberately keeps an unrelated working directory.
    private static void PortableWorkflow()
    {
        PortableData.CheckVolume("volume", "ntfs");
        foreach (var format in new[] { "FAT32", "exFAT" })
        {
            try { PortableData.CheckVolume("volume", format); }
            catch (IOException error)
            {
                Assert(PortableData.StartupError(error).Contains(format), "missing filesystem detail");
                continue;
            }
            throw new InvalidOperationException("Unsupported volume accepted");
        }
        var denied = PortableData.StartupError(new UnauthorizedAccessException());
        Assert(denied.Contains("没有权限") && !denied.Contains("格式为"), "access denied misreported as filesystem error");
        var nested = new IOException("open failed", new System.ComponentModel.Win32Exception(5));
        Assert(PortableData.StartupError(nested) == denied, "wrapped access denied misreported");
        var root = Directory.CreateTempSubdirectory("ld-move-").FullName;
        var from = Directory.CreateDirectory(Path.Combine(root, "应用 A")).FullName;
        var to = Path.Combine(root, "应用 B");
        var leaf = Path.GetFileNameWithoutExtension(Assembly.GetExecutingAssembly().Location);
        string? createdKey = null;
        try
        {
            foreach (var file in new[] { leaf + ".exe", leaf + ".dll", leaf + ".deps.json", leaf + ".runtimeconfig.json", "LanDesk.dll" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(from, file));
            void Run(string location, string mode)
            {
                var info = new ProcessStartInfo(Path.Combine(location, leaf + ".exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
                    ArgumentList = { "--portable-profile", mode }
                };
                using var child = Process.Start(info)!;
                Assert(child.WaitForExit(20000) && child.ExitCode == 0, "portable profile failed " + mode);
                Assert(!Directory.Exists(Path.Combine(root, "Data")), "data escaped into working directory");
            }
            Run(from, "permissions");
            Run(from, "fallback");
            Run(from, "create");
            var keyFile = Path.Combine("Data", "Device", "key.name");
            createdKey = File.ReadAllText(Path.Combine(from, keyFile));
            Directory.Move(from, to);
            Run(to, "resume");
            Assert(File.ReadAllText(Path.Combine(to, keyFile)) == createdKey, "identity changed after move");
        }
        finally
        {
            if (createdKey is not null && createdKey.StartsWith("LanDesk.Portable.", StringComparison.Ordinal)
                && Guid.TryParseExact(createdKey["LanDesk.Portable.".Length..], "N", out _) && CngKey.Exists(createdKey))
            {
                using var key = CngKey.Open(createdKey);
                key.Delete();
            }
            TryDeleteDir(root);
        }
    }

    private static async Task VerifyTransfer(string folder)
    {
        var bytes = RandomNumberGenerator.GetBytes(5 * BlockTransfer.BlockSize + 101);
        var path = Path.Combine(folder, "示例 文档.pptx");
        File.WriteAllBytes(path, bytes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var source = await ProtectedSource.OpenAsync(path, token);
        using var inbox = new WindowsInbox(PortableData.Inbox);
        var peer = RandomNumberGenerator.GetBytes(32);
        using (var part = inbox.OpenPartial(source.Offer, peer))
            part.Write(bytes.AsSpan(0, BlockTransfer.BlockSize + 7));
        using var staged = inbox.OpenPartial(source.Offer, peer);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var tx = new TcpClient();
        await tx.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var rx = await listener.AcceptTcpClientAsync(token);
        long offset = -1;
        string? final = null;
        await Task.WhenAll(
            BlockTransfer.SendAsync(tx.GetStream(), source, (_, _) => ValueTask.CompletedTask, token),
            BlockTransfer.ReceiveAsync(rx.GetStream(), source.Offer, staged,
                () => final = inbox.Commit(staged, source.Offer, peer), token,
                (pos, _) => { if (offset < 0) offset = pos; }));
        staged.Dispose();
        Assert(offset == BlockTransfer.BlockSize && final == Path.GetFileName(path) &&
            File.ReadAllBytes(Path.Combine(inbox.Path, final!)).SequenceEqual(bytes), "resume/commit failed");
    }

    private static void VerifyPermissions(string root)
    {
        var local = Path.Combine(root, "user");
        var app = Directory.CreateDirectory(Path.Combine(root, "read-only")).FullName;
        var folder = new DirectoryInfo(app);
        var original = folder.GetAccessControl();
        using var account = WindowsIdentity.GetCurrent();
        var restricted = folder.GetAccessControl();
        restricted.AddAccessRule(new FileSystemAccessRule(account.User!,
            FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories, AccessControlType.Deny));
        try
        {
            folder.SetAccessControl(restricted);
            Assert(PortableData.PrepareAt(app, local) != null && PortableData.InUserProfile &&
                !Directory.Exists(Path.Combine(app, "Data")), "restricted installation not detected");
            new DesktopPreferences { EdgeDelayMs = 150 }.Save();
            VerifyTransfer(root).GetAwaiter().GetResult();
            Assert(DesktopPreferences.Load().EdgeDelayMs == 150, "profile preference lost");
        }
        finally { folder.SetAccessControl(original); }
        var app2 = Directory.CreateDirectory(Path.Combine(root, "settings-readonly")).FullName;
        PortableData.PrepareAt(app2, local);
        new DesktopPreferences().Save();
        var config = Path.Combine(PortableData.Root, "settings.json");
        var previous = File.ReadAllBytes(config);
        File.SetAttributes(config, FileAttributes.ReadOnly);
        try
        {
            Assert(PortableData.PrepareAt(app2, local) != null && PortableData.InUserProfile, "read-only settings ignored");
            new DesktopPreferences { EdgeDelayMs = 250 }.Save();
            Assert(File.ReadAllBytes(config).SequenceEqual(previous), "read-only settings overwritten");
        }
        finally { File.SetAttributes(config, FileAttributes.Normal); }
    }

    private static int ProbeStorage(string volume)
    {
        var disk = new DriveInfo(volume);
        Assert(disk.DriveFormat is "FAT32" or "exFAT", "expected a FAT volume");
        var local = Directory.CreateTempSubdirectory("ld-profile-").FullName;
        var app = Path.Combine(disk.RootDirectory.FullName, "ld-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            var notice = PortableData.PrepareAt(app, local);
            Assert(notice?.Contains(disk.DriveFormat) == true && PortableData.InUserProfile &&
                PortableData.Within(PortableData.Root, local) && !Directory.Exists(app), "volume fallback failed");
            Directory.CreateDirectory(app);
            try
            {
                VerifyTransfer(app).GetAwaiter().GetResult();
                try { using var invalid = new WindowsInbox(app); throw new Exception("unsupported inbox accepted"); }
                catch (IOException) { }
            }
            finally { TryDeleteDir(app); }
            var prefs = new DesktopPreferences();
            Assert(prefs.CompactNotifications && prefs.EdgeDelayMs == 0, "first run defaults");
            (prefs with { EdgeDelayMs = 250 }).Save();
            var inbox = PortableData.Inbox;
            var payload = RandomNumberGenerator.GetBytes(8192);
            var file = Path.Combine(inbox, "sample.bin");
            File.WriteAllBytes(file, payload);
            PortableData.PrepareAt(app, local, true, false);
            Assert(DesktopPreferences.Load().EdgeDelayMs == 250 && inbox == PortableData.Inbox &&
                File.ReadAllBytes(file).SequenceEqual(payload), "core and UI storage diverged");
            Console.WriteLine($"PASS {disk.DriveFormat}: fallback, preferences, source transfer, resume, commit, inbox rejection, core path");
            return 0;
        }
        finally { TryDeleteDir(local); }
    }

    private static int ProbePortable(string mode)
    {
        try
        {
            var location = new DirectoryInfo(AppContext.BaseDirectory);
            Assert(location.Parent!.Name.StartsWith("ld-move-") && location.Name is "应用 A" or "应用 B", "unisolated probe");
            if (mode == "permissions")
            {
                VerifyPermissions(location.Parent.FullName);
                return 0;
            }
            if (mode == "fallback")
            {
                var local = Path.Combine(location.Parent.FullName, "local");
                var app = Directory.CreateDirectory(Path.Combine(location.Parent.FullName, "blocked")).FullName;
                var blocked = Path.Combine(app, "Data");
                File.WriteAllText(blocked, "existing file");
                Assert(PortableData.PrepareAt(app, local) != null && PortableData.InUserProfile, "fallback not selected");
                var profile = PortableData.Root;
                Assert(PortableData.Within(profile, local) && File.ReadAllText(blocked) == "existing file", "overwrote original");
                var defaults = DesktopPreferences.Load();
                Assert(defaults.CompactNotifications && defaults.EdgeDelayMs == 0, "new profile defaults");
                (defaults with { CompactNotifications = false, EdgeDelayMs = 150 }).Save();
                File.Delete(blocked);
                Assert(PortableData.PrepareAt(app, local) == null && PortableData.Root == profile, "fallback lost after restart");
                PortableData.PrepareAt(app, local, true, false);
                Assert(DesktopPreferences.Load() is { CompactNotifications: false, EdgeDelayMs: 150 }, "custom settings lost");
                var other = Directory.CreateDirectory(Path.Combine(location.Parent.FullName, "other")).FullName;
                Directory.CreateDirectory(Path.Combine(other, "Data"));
                File.WriteAllText(Path.Combine(other, "Data", "Inbox"), "reserved");
                Assert(PortableData.PrepareAt(other, local) != null && PortableData.AlternateInbox &&
                    PortableData.Within(PortableData.Root, other) && PortableData.Within(PortableData.Inbox, local), "inbox-only recovery");
                var inbox = PortableData.Inbox;
                PortableData.PrepareAt(other, local, false, true);
                Assert(inbox == PortableData.Inbox && !PortableData.Within(inbox, profile), "core path mismatch");
                var file = Path.Combine(inbox, "same.txt");
                File.WriteAllText(file, "original");
                new TransferHistory().Add(new(Guid.NewGuid(), DateTimeOffset.Now, false, "same.txt", null, file, 8, "ok"));
                File.Delete(Path.Combine(other, "Data", "Inbox"));
                PortableData.PrepareAt(other, local);
                File.WriteAllText(Path.Combine(PortableData.Inbox, "same.txt"), "different");
                Assert(new TransferHistory().Snapshot().Single().SavedPath == file, "history redirected to a different file");
                return 0;
            }
            PortableData.Prepare();
            var settings = DesktopPreferences.Load();
            var history = new ClipboardHistory();
            var files = new TransferHistory();
            var receipt = Path.Combine(DesktopPreferences.DefaultInbox, "example.txt");
            if (mode == "create")
            {
                Assert(Identity.KnownPeers().Length == 0 && settings.Inbox == null, "inherited state");
                using var identity = new Identity();
                identity.SavePeer(RandomNumberGenerator.GetBytes(32));
                identity.WriteMeasurement("synthetic");
                var saved = (settings with { Inbox = DesktopPreferences.DefaultInbox, NotifyText = true }).Save();
                Assert(saved.Inbox == null, "default location stored as absolute path");
                File.WriteAllText(receipt, "example");
                files.Add(new(Guid.NewGuid(), DateTimeOffset.Now, false, "example.txt", null, receipt, 7, "ok"));
                history.RecordImage(CreateTestPng(32, 24, Color.Blue), false);
                history.FlushAsync().GetAwaiter().GetResult();
                foreach (var path in new[] { PortableData.Device, PortableData.Root, AppContext.BaseDirectory })
                {
                    try { (settings with { Inbox = path }).Save(); throw new Exception("allowed sensitive inbox"); }
                    catch (IOException) { }
                }
            }
            else
            {
                var fingerprint = Identity.TryReadLocalFingerprintHex();
                using var identity = new Identity();
                Assert(fingerprint == identity.FingerprintHex && identity.LoadPeers().Length == 1, "lost pairing");
                Assert(settings.Inbox == null && settings.NotifyText, "saved settings lost");
                Assert(files.Snapshot().Single().SavedPath == receipt && File.Exists(receipt), "broken receipt after move");
                Assert(history.ReadImageBytes(history.Snapshot().Single()) is { Length: > 0 }, "lost image");
                Assert(File.Exists(Path.Combine(PortableData.Logs, "latency.txt")), "diagnostics outside Data");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void DetachedFirewallRules()
    {
        // Exercise Windows COM setters without adding any rule to system policy.
        var alias = ConnectionRuntime.LocalBindings().FirstOrDefault()?.Interface ?? "Ethernet";
        foreach (var udp in new[] { true, false })
        {
            dynamic rule = FirewallHelper.CreateRule(Environment.ProcessPath!, alias, 45234, udp);
            Assert((string)rule.ApplicationName == Environment.ProcessPath && (int)rule.Protocol == (udp ? 17 : 6)
                && (string)rule.LocalPorts == (udp ? "44822" : "45234") && (int)rule.Direction == 1 &&
                ((Array)rule.Interfaces).Cast<string>().Single() == alias &&
                ((string)rule.RemoteAddresses).Contains("LocalSubnet", StringComparison.OrdinalIgnoreCase), "firewall scope");
        }
    }
}
