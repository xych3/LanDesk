using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using LanDesk;

internal static partial class TestSuiteProgram
{
    // Exercise the production path resolver from two different physical locations.
    // The child process deliberately keeps an unrelated working directory.
    private static void PortableWorkflow()
    {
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

    private static int ProbePortable(string mode)
    {
        try
        {
            var location = new DirectoryInfo(AppContext.BaseDirectory);
            Assert(location.Parent!.Name.StartsWith("ld-move-") && location.Name is "应用 A" or "应用 B", "unisolated probe");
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
