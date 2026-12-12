using System.Drawing.Imaging;
using System.Net;
using System.Reflection;
using LanDesk;

internal static partial class TestSuiteProgram
{
    // Only this test executable can construct the synthetic state. No network session
    // or production profile participates in the documentation render.
    private static void RenderPreview(string repoRoot)
    {
        const BindingFlags scope = BindingFlags.Instance | BindingFlags.NonPublic;
        static FieldInfo Field(object target, string name) =>
            target.GetType().GetField(name, scope) ?? throw new MissingFieldException(name);
        static T Get<T>(object target, string name) => (T)Field(target, name).GetValue(target)!;
        static void Set(object target, string name, object? value) => Field(target, name).SetValue(target, value);
        var path = Path.Combine(repoRoot, "artifacts", "preview");
        Directory.CreateDirectory(path);
        using var icon = new Icon(Path.Combine(repoRoot, "src", "LanDesk", "Assets", "LanDesk.ico"), 128, 128);
        using var logo = icon.ToBitmap();
        logo.Save(Path.Combine(path, "landesk.png"), ImageFormat.Png);
        var profile = Directory.CreateTempSubdirectory("ld-example-").FullName;
        try
        {
            var self = new string('A', 64);
            var peer = new string('B', 64);
            var prefs = new DesktopPreferences {
                Theme = "dark", DisplayName = "Studio", AutoConnect = false, Animations = false,
                PeerAliases = new() { [peer] = "Notebook" },
                Inbox = @"Data\Inbox", ProgressNotifications = false,
                GridPositions = new() { [self] = new(1, 1), [peer] = new(1, 2) }
            };
            var state = new ConnectionState(ConnectionPhase.Connected, "已连接", ConnectedCount: 1, TrustedCount: 1,
                Peers: new Dictionary<string, PeerRuntimeInfo> { [peer] = new(peer, "Notebook", true,
                    PeerLinkStatus.Connected, false, "192.0.2.21:44821", "已连接") },
                PrivilegeMode: InputPrivilegeMode.ElevatedUac);
            using var shell = new DesktopShell(prefs, profileDirectory: profile)
            {
                ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual,
                Location = new Point(-10000, -10000), ClientSize = DeskStyle.Sz(1240, 798)
            };
            using var session = new CancellationTokenSource();
            Set(shell, "session", session);
            Set(shell, "state", state);
            Set(shell, "deviceKeys", new byte[][] { Convert.FromHexString(peer) });
            var live = Get<CoreClient>(shell, "live");
            Set(live, "snapshot", new CoreReply(state, self, null, 2, false, true, peer, "已连接", null, 0, null,
                null, false, null, null, null, null, null, 0, 0, null, null, true, null, false));
            Get<DeskSelect>(shell, "hostAddressSelect").SetItems(
                [new LocalBinding("示例网络", "示例", IPAddress.Parse("192.0.2.20"), null, null, false, false, true, false)], 0);
            shell.Show();
            typeof(DesktopShell).GetMethod("SetConnectionControls", scope)!.Invoke(shell, null);
            typeof(DesktopShell).GetMethod("RefreshStatus", scope)!.Invoke(shell, null);
            shell.ViewPage(0);
            Application.DoEvents();
            Capture(shell, Path.Combine(path, "devices.png"));
            var menu = Get<NotifyIcon>(shell, "tray").ContextMenuStrip!;
            TrayTheme.Apply(menu);
            Assert(menu.ShowCheckMargin && !menu.ShowImageMargin, "check column missing");
            menu.CreateControl();
            menu.PerformLayout();
            var check = Get<ToolStripMenuItem>(shell, "trayLockItem");
            Assert(check.Checked && check.Image is null, "tray check must not use a picture");
            check.Select();
            using var tray = new Bitmap(menu.Width, menu.Height);
            menu.DrawToBitmap(tray, new Rectangle(Point.Empty, tray.Size));
            tray.Save(Path.Combine(path, "tray.png"), ImageFormat.Png);
            var transfer = new TransferProgress(Guid.NewGuid(), "海岸影像素材.zip", 1, 3, true);
            transfer.Report(TransferStage.Transferring, 768L << 20, 1200L << 20);
            transfer.SetDisplaySpeed(48L << 20);
            Set(live, "<Sending>k__BackingField", transfer);
            shell.ViewPage(1);
            typeof(DesktopShell).GetMethod("RefreshStatus", scope)!.Invoke(shell, null);
            Application.DoEvents();
            Capture(shell, Path.Combine(path, "transfer.png"));
            shell.ViewPage(2);
            Get<DeskSegmented>(shell, "settingsTabs").SelectedIndex = 2;
            Application.DoEvents();
            Capture(shell, Path.Combine(path, "notifications.png"));
            Set(shell, "session", null);
        }
        finally { TryDeleteDir(profile); }
    }
}
