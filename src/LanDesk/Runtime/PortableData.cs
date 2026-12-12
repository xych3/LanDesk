using System.Security.AccessControl;
using System.Security.Principal;

namespace LanDesk;

internal static class PortableData
{
    internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Data");
    internal static readonly string Inbox = Path.Combine(Root, "Inbox");
    internal static readonly string Device = Path.Combine(Root, "Device");
    internal static readonly string Logs = Path.Combine(Root, "Logs");

    internal static void Prepare()
    {
        using var user = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        foreach (var path in new[] { Root, Inbox, Device, Logs, Path.Combine(Root, "ClipCache") })
        {
            if (!Directory.Exists(path)) new DirectoryInfo(path).Create(acl);
            // Validate local NTFS, final path and directory attributes before writing.
            using var verified = new WindowsInbox(path);
        }
        using var probe = new FileStream(Path.Combine(Root, Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static bool Within(string path, string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static void CheckInbox(string path)
    {
        if (!Path.IsPathFullyQualified(path) ||
            (Within(path, AppContext.BaseDirectory) && !Within(path, Inbox)) ||
            Within(AppContext.BaseDirectory, path))
            throw new IOException("请选择独立的收件目录，不能使用程序目录、配置目录或它们的上级目录。");
    }
}
