using System.Security.AccessControl;
using System.Security.Principal;

namespace LanDesk;

internal static class PortableData
{
    internal static string Root { get; private set; } = Path.Combine(AppContext.BaseDirectory, "Data");
    internal static string Inbox { get; private set; } = Path.Combine(Root, "Inbox");
    internal static bool AlternateInbox { get; private set; }
    // Relative receipts belong to this profile, independent of any temporary inbox.
    internal static string ProfileInbox => Path.Combine(Root, "Inbox");
    internal static string Device => Path.Combine(Root, "Device");
    internal static string Logs => Path.Combine(Root, "Logs");
    internal static bool InUserProfile { get; private set; }

    internal static string ProfileRoot(string executableDir, string local)
    {
        if (string.IsNullOrEmpty(local)) throw new IOException("无法定位本机用户数据目录。");
        var location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(executableDir)).ToUpperInvariant();
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(location));
        return Path.Combine(local, "LanDesk", "Profiles", Convert.ToHexString(hash.AsSpan(0, 12)), "Data");
    }

    internal static bool StorageError(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception;

    internal static string? Prepare(bool? useProfile = null, bool? alternateInbox = null) =>
        PrepareAt(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), useProfile, alternateInbox);

    internal static string? PrepareAt(string executableDir, string local, bool? useProfile = null, bool? alternateInbox = null)
    {
        string? reason = null;
        // Pin both processes to the same storage choice. Once selected, reuse the
        // per-location profile even when the original directory becomes writable.
        if (useProfile == false || (useProfile is null &&
            (string.IsNullOrEmpty(local) || !File.Exists(Path.Combine(ProfileRoot(executableDir, local), "settings.json")))))
        {
            try
            {
                Root = Path.Combine(executableDir, "Data");
                InUserProfile = false;
                EnsureDirectories();
                var settingsFile = Path.Combine(Root, "settings.json");
                if (Directory.Exists(settingsFile) || (File.Exists(settingsFile) && (File.GetAttributes(settingsFile) &
                    (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0))
                    throw new UnauthorizedAccessException("配置文件不可写。");
                Inbox = Path.Combine(Root, "Inbox");
                AlternateInbox = false;
                try
                {
                    if (alternateInbox != true)
                    {
                        PrepareInbox();
                        return null;
                    }
                }
                catch (Exception e) when (alternateInbox is null && StorageError(e))
                {
                    reason = StartupError(e);
                }
                Inbox = Path.Combine(ProfileRoot(executableDir, local), "Inbox");
                AlternateInbox = true;
                PrepareInbox();
                return reason is null ? null : $"{reason}\n\n已改用收件目录：\n{Inbox}\n配置和设备身份保留在原位置。";
            }
            catch (Exception e) when (useProfile is null && StorageError(e))
            {
                reason = StartupError(e);
            }
        }
        Root = ProfileRoot(executableDir, local);
        InUserProfile = true;
        AlternateInbox = false;
        Inbox = Path.Combine(Root, "Inbox");
        EnsureDirectories();
        PrepareInbox();
        return reason is null ? null : $"{reason}\n\n已改用当前账户的数据目录：\n{Root}\n默认收件位置：\n{Inbox}\n原目录的文件和配对信息不会自动迁移。";
    }

    private static void PrepareInbox()
    {
        if (AlternateInbox)
        {
            var parent = Path.GetDirectoryName(Inbox)!;
            Directory.CreateDirectory(parent);
            using var validated = new WindowsInbox(parent);
        }
        Directory.CreateDirectory(Inbox);
        VerifyWritable(Inbox);
    }

    private static void EnsureDirectories()
    {
        if (!Path.IsPathFullyQualified(Root) || Root.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("程序所在位置不支持本地数据存储。");
        var drive = new DriveInfo(Path.GetPathRoot(Root)!);
        CheckVolume(drive.Name, drive.DriveFormat);
        using var user = WindowsIdentity.GetCurrent();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        foreach (var path in new[] { Root, Device, Logs, Path.Combine(Root, "ClipCache") })
        {
            if (!Directory.Exists(path)) new DirectoryInfo(path).Create(acl);
            VerifyWritable(path);
        }
    }

    internal static void VerifyWritable(string path)
    {
        using var verified = new WindowsInbox(path);
        using var probe = new FileStream(Path.Combine(path, Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static void CheckVolume(string drive, string format)
    {
        if (!format.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new IOException($"数据所在卷 {drive} 的格式为 {format}。数据存储需要支持访问控制和来源标记的 NTFS 卷。");
    }

    internal static string StartupError(Exception error)
    {
        var reason = error is UnauthorizedAccessException or System.ComponentModel.Win32Exception { NativeErrorCode: 5 }
            || error.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 }
            ? "当前账户没有权限写入数据目录。"
            : error.Message;
        return reason;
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
            ((Within(path, AppContext.BaseDirectory) || Within(path, Root) || Within(path, Path.GetDirectoryName(Inbox)!)) && !Within(path, Inbox)) ||
            Within(Root, path) ||
            Within(AppContext.BaseDirectory, path))
            throw new IOException("请选择独立的收件目录，不能使用程序目录、配置目录或它们的上级目录。");
    }
}
