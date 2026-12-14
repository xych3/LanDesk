using System.Security.Principal;

namespace LanDesk;

internal static class Program
{
    [STAThread]
    internal static void Main(string[] args)
    {
        if (args is ["--firewall", var adapter, var port, var discovery])
        {
            Environment.ExitCode = FirewallHelper.ConfigureInterface(adapter, port, discovery);
            return;
        }
        if (args is ["--core", var pipeName, var owner] && Guid.TryParseExact(pipeName, "N", out var endpoint)
            && int.TryParse(owner, out var ownerId) && ownerId > 0)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return;
            try { CoreHost.RunAsync(endpoint, ownerId).GetAwaiter().GetResult(); }
            catch (Exception) { Environment.ExitCode = 2; }
            return;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            try
            {
                MessageBox.Show($"LanDesk 界面遇到未处理异常，已阻止闪退：\n{e.Exception.Message}",
                    "LanDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch { }
        };
        ApplicationConfiguration.Initialize();
        if (!Environment.Is64BitProcess)
        {
            MessageBox.Show("请使用 Windows x64 版 LanDesk。", "LanDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var user = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
        {
            MessageBox.Show("请双击打开 LanDesk。连接时会单独为键鼠申请管理员授权。", "LanDesk",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var restartInput = false;
        if (args is ["--restart-input", var previous] && int.TryParse(previous, out var id) && id > 0)
        {
            try
            {
                using var parent = System.Diagnostics.Process.GetProcessById(id);
                if (parent.MainModule?.FileName != Environment.ProcessPath || !parent.WaitForExit(15000)) return;
            }
            catch (ArgumentException) { }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return; }
            restartInput = true;
        }
        var instanceName = @"Local\LanDesk.Desktop." + user.User!.Value;
        using var activate = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".Activate");
        using var singleInstance = new Mutex(true, instanceName, out var created);
        if (!created)
        {
            activate.Set();
            return;
        }
        string? notice;
        try { notice = PortableData.Prepare(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show($"无法使用数据目录：{PortableData.Root}\n{PortableData.StartupError(error)}",
                "LanDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var settings = DesktopPreferences.Load();
        if (settings.Inbox is { } custom)
        {
            try
            {
                PortableData.CheckInbox(custom);
                PortableData.VerifyWritable(custom);
            }
            catch (Exception error) when (PortableData.StorageError(error))
            {
                if (MessageBox.Show($"收件目录不可用：{custom}\n{error.Message}\n\n是否改用默认位置？\n{PortableData.Inbox}\n取消将退出并保留原设置。",
                    "LanDesk", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
                settings = settings with { Inbox = null };
            }
        }
        if (notice != null) MessageBox.Show(notice, "LanDesk", MessageBoxButtons.OK, MessageBoxIcon.Information);
        var autoStart = args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));
        using var window = new DesktopShell(settings, autoStart, restartInput);
        var registration = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
        {
            try
            {
                if (!window.IsDisposed && window.IsHandleCreated)
                    window.BeginInvoke(window.RestoreWindow);
            }
            catch (InvalidOperationException) { }
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        try { Application.Run(window); }
        finally { registration.Unregister(null); }
    }
}
