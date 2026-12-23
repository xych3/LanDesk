using System.Text.Json;
using Microsoft.Win32;

namespace LanDesk;

internal sealed record DesktopPreferences
{
    private static string FilePath => Path.Combine(PortableData.Root, "settings.json");

    internal const int MaximumClipboardMinutes = 7 * 24 * 60;
    internal const int MaximumAutomaticFileMiB = 16 * 1024;
    internal const int DefaultAutomaticFileMiB = 300;
    internal const int DefaultClipboardMaxFiles = 100;
    internal const int DefaultPort = 44821;

    // General & appearance
    public string DisplayName { get; init; } = "";
    public string Theme { get; init; } = "system"; // system | dark | light
    public bool StartWithWindows { get; init; }
    public bool StartMinimized { get; init; } = true;
    public bool AutoConnect { get; init; } = true;
    public bool CloseToTray { get; init; } = true;
    public bool AlwaysElevate { get; init; } = true;
    public bool Animations { get; init; } = true;

    // Decentralized multi-device network & 3x4 grid topology
    public string Address { get; init; } = "";
    public string InterfaceAlias { get; init; } = "";
    public int Port { get; init; } = DefaultPort;
    public bool EnableLanDiscovery { get; init; } = true;
    public Dictionary<string, string>? PeerAliases { get; init; }
    public Dictionary<string, string>? DirectEndpoints { get; init; }
    public Dictionary<string, string>? PeerEndpoints { get; init; } // Pin -> "IPv4:Port"
    public Dictionary<string, GridSlot>? GridPositions { get; init; } // Pin -> (Row, Col) in 3x4 grid
    public long GridRevision { get; init; }

    // Clipboard & files
    public string? Inbox { get; init; }
    public int ClipboardMinutes { get; init; }
    public bool SyncText { get; init; } = true;
    public bool SyncImages { get; init; } = true;
    public bool SyncFiles { get; init; } = true;
    public bool ClipboardSyncOnCross { get; init; } = true; // Default: sync when mouse moves to peer; false = immediate on copy
    public int AutomaticFileMiB { get; init; } = DefaultAutomaticFileMiB;
    public int ClipboardMaxFiles { get; init; } = DefaultClipboardMaxFiles;
    public int MaxImageMiB { get; init; } = 24;
    public bool PasteReceivedFiles { get; init; } = true;

    // Screen & notifications
    public int EdgeDelayMs { get; init; }
    public int CornerDeadzoneDip { get; init; } = 48;
    public int MouseSensitivity { get; init; } = 100;
    public int RecoveryHotkey { get; init; } = 1; // 0: Ctrl+Alt+F12, 1: Ctrl+Alt+Home, 2: Ctrl+Alt+End, 3: Ctrl+Alt+Pause
    public bool ProgressNotifications { get; init; } = true;
    public bool CompletionNotifications { get; init; } = true;
    public int NotificationSeconds { get; init; } = 3;
    public bool NotifyText { get; init; }
    public bool NotifyImages { get; init; } = true;
    public bool NotifyFiles { get; init; } = true;
    public bool CompactNotifications { get; init; } = true;
    internal bool ShouldNotify(NoticeKind kind) => kind == NoticeKind.Warning || (CompletionNotifications && kind switch
    {
        NoticeKind.Text => NotifyText,
        NoticeKind.Image => NotifyImages,
        NoticeKind.File => NotifyFiles,
        _ => false
    });
    public bool ShowFileNames { get; init; } = true;
    public bool FullscreenDnd { get; init; } = true;

    // Performance & diagnostics
    public int IdleLimit { get; init; }
    public int InputLimit { get; init; } = 4;
    public bool SaveDiagnostics { get; init; }

    // Window bounds persistence
    public int? WindowX { get; init; }
    public int? WindowY { get; init; }
    public int? WindowWidth { get; init; }
    public int? WindowHeight { get; init; }

    internal static string DefaultInbox => PortableData.Inbox;

    internal string EffectiveDisplayName => string.IsNullOrWhiteSpace(DisplayName)
        ? SanitizeName(Environment.MachineName) : SanitizeName(DisplayName);

    internal InputLiveConfig ToInputConfig(bool lockLocal, int neighborMask = 0) => new(
        neighborMask & 15, lockLocal, EdgeDelayMs, CornerDeadzoneDip, MouseSensitivity, RecoveryHotkey);

    internal DeviceTopology ToTopology() => new(GridRevision, GridPositions);

    internal DesktopPreferences WithTopology(DeviceTopology topology) =>
        this with { GridRevision = topology.Revision, GridPositions = topology.ToMutableMap() };

    internal string GetPeerDisplayName(string pin)
    {
        if (PeerAliases is not null && PeerAliases.TryGetValue(pin, out var alias) && !string.IsNullOrWhiteSpace(alias))
            return alias.Trim();
        return ShortPin(pin);
    }

    internal DesktopPreferences WithPeerAlias(string pin, string name)
    {
        var map = PeerAliases is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(PeerAliases, StringComparer.OrdinalIgnoreCase);
        var clean = SanitizeName(name);
        if (string.IsNullOrWhiteSpace(clean)) map.Remove(pin);
        else map[pin.ToUpperInvariant()] = clean;
        return this with { PeerAliases = map };
    }

    internal DesktopPreferences WithPeerEndpoint(string pin, string endpoint)
    {
        var map = PeerEndpoints is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(PeerEndpoints, StringComparer.OrdinalIgnoreCase);
        var key = pin.ToUpperInvariant();
        var direct = DirectEndpoints is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(DirectEndpoints, StringComparer.OrdinalIgnoreCase);
        static bool Wired(string? text) => text != null && System.Net.IPEndPoint.TryParse(text, out var ep) && ConnectionRuntime.IsApipa(ep.Address);
        if (Wired(map.GetValueOrDefault(key))) direct[key] = map[key];
        if (Wired(endpoint)) direct[key] = endpoint;
        else map[key] = endpoint;
        if (!map.ContainsKey(key) || Wired(map[key])) map[key] = endpoint;
        return this with { PeerEndpoints = map, DirectEndpoints = direct };
    }

    internal DesktopPreferences WithoutPeer(string pin)
    {
        var key = pin.ToUpperInvariant();
        var aliases = PeerAliases is null ? null : new Dictionary<string, string>(PeerAliases, StringComparer.OrdinalIgnoreCase);
        aliases?.Remove(key);
        var endpoints = PeerEndpoints is null ? null : new Dictionary<string, string>(PeerEndpoints, StringComparer.OrdinalIgnoreCase);
        endpoints?.Remove(key);
        var direct = DirectEndpoints is null ? null : new Dictionary<string, string>(DirectEndpoints, StringComparer.OrdinalIgnoreCase);
        direct?.Remove(key);
        var grid = GridPositions is null ? null : new Dictionary<string, GridSlot>(GridPositions, StringComparer.OrdinalIgnoreCase);
        grid?.Remove(key);
        return this with { PeerAliases = aliases, PeerEndpoints = endpoints, DirectEndpoints = direct, GridPositions = grid };
    }

    internal DesktopPreferences WithoutPeerAlias(string pin) => WithoutPeer(pin);

    internal static string ShortPin(string pin) =>
        pin.Length >= 16 ? $"{pin[..8]}…{pin[^6..]}" : pin;

    internal static string SanitizeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Windows 设备";
        var cleaned = new string(value.Trim().Where(c => !char.IsControl(c)).Take(48).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "Windows 设备" : cleaned;
    }

    internal static string HotkeyLabel(int preset) => preset switch
    {
        1 => "Ctrl+Alt+Home",
        2 => "Ctrl+Alt+End",
        3 => "Ctrl+Alt+Pause",
        _ => "Ctrl+Alt+F12"
    };

    internal static DesktopPreferences Load(string? path = null)
    {
        try
        {
            using var stream = File.OpenRead(path ?? FilePath);
            if (stream.Length > 131072) throw new InvalidDataException("LanDesk 设置文件过大。");
            var settings = JsonSerializer.Deserialize<DesktopPreferences>(stream);
            if (settings is null) return new DesktopPreferences();
            if (settings.MaxImageMiB > 24)
                settings = settings with { MaxImageMiB = 24 };
            if (settings.ClipboardMaxFiles is < 1 or > 100)
                settings = settings with { ClipboardMaxFiles = DefaultClipboardMaxFiles };
            if (path != null && settings.Inbox is { } inbox) PortableData.CheckInbox(inbox);
            return !settings.ValuesValid ? new DesktopPreferences() : settings;
        }
        catch (FileNotFoundException) { return new DesktopPreferences(); }
        catch (DirectoryNotFoundException) { return new DesktopPreferences(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            return new DesktopPreferences();
        }
    }

    internal DesktopPreferences Save(string? path = null, bool validateInbox = true)
    {
        if (!ValuesValid) throw new ArgumentException("请检查端口、阈值、限速或参数范围。");
        var inboxPath = Inbox;
        if (validateInbox)
        {
            if (string.IsNullOrWhiteSpace(inboxPath))
                inboxPath = Directory.CreateDirectory(DefaultInbox).FullName;
            PortableData.CheckInbox(inboxPath);
            using var validated = new WindowsInbox(inboxPath);
            inboxPath = validated.Path;
        }
        var saved = this with { Inbox = string.Equals(inboxPath, DefaultInbox, StringComparison.OrdinalIgnoreCase) ? null : inboxPath };
        var destination = Path.GetFullPath(path ?? FilePath);
        var folder = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, "desktop-settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, saved, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
        }
        return saved;
    }

    internal static void ApplyAutoStart(bool enabled)
    {
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
            if (key is null) return;
            if (enabled && Environment.ProcessPath is { } exe)
                key.SetValue("LanDesk", $"\"{exe}\" --autostart", RegistryValueKind.String);
            else if (key.GetValue("LanDesk") is string entry && string.Equals(entry, $"\"{Environment.ProcessPath}\" --autostart", StringComparison.OrdinalIgnoreCase))
                key.DeleteValue("LanDesk", throwOnMissingValue: false);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
    }

    private bool ValuesValid =>
        Theme is "system" or "dark" or "light" &&
        NotificationSeconds is >= 1 and <= 30 &&
        Port is >= 1024 and <= 65535 &&
        ClipboardMinutes is >= 0 and <= MaximumClipboardMinutes &&
        AutomaticFileMiB is >= -1 and <= MaximumAutomaticFileMiB &&
        ClipboardMaxFiles is >= 1 and <= 100 &&
        MaxImageMiB is >= 1 and <= 24 &&
        EdgeDelayMs is >= 0 and <= 500 &&
        CornerDeadzoneDip is >= 0 and <= 160 &&
        MouseSensitivity is >= 25 and <= 300 &&
        RecoveryHotkey is >= 0 and <= 3 &&
        IdleLimit is >= 0 and <= 512 &&
        InputLimit is >= 1 and <= 128;
}
