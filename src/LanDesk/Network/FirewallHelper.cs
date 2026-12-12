using System.Diagnostics;

namespace LanDesk;

internal sealed record FirewallStatus(bool TcpAllowed, bool DiscoveryAllowed, bool ActiveProfileIsPublic, string Summary);

internal static class FirewallHelper
{
    private const int ProfileDomain = 1;
    private const int ProfilePrivate = 2;
    private const int ProfilePublic = 4;

    internal static FirewallStatus Inspect(string? interfaceAlias, int port, bool discoveryEnabled = true)
    {
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (policyType is null) return new(false, false, false, "无法读取 Windows 防火墙策略。");
            dynamic? policy = Activator.CreateInstance(policyType);
            if (policy is null) return new(false, false, false, "无法读取 Windows 防火墙策略。");

            var activeProfiles = (int)policy.CurrentProfileTypes;
            var isPublicOnly = (activeProfiles & ProfilePublic) != 0 && (activeProfiles & (ProfilePrivate | ProfileDomain)) == 0;
            // Direct Ethernet (APIPA 169.254.x.x) is typically classified as "Unidentified Network" (Public) by Windows,
            // so require Public-profile coverage when inspecting a Direct Ethernet interface!
            var selectedIsDirectEthernet = !string.IsNullOrWhiteSpace(interfaceAlias) &&
                ConnectionRuntime.LocalBindings().Any(b => b.IsDirectEthernet &&
                    string.Equals(b.Interface, interfaceAlias, StringComparison.OrdinalIgnoreCase));
            var exe = Environment.ProcessPath ?? "";
            var tcpPortText = port.ToString();
            var udpPortText = LanDiscovery.DiscoveryPort.ToString();

            var tcpAllowed = false;
            var udpAllowed = false;
            var hasPrivateOnlyTcp = false;

            foreach (dynamic rule in policy.Rules)
            {
                try
                {
                    if (!(bool)rule.Enabled) continue;
                    if ((int)rule.Direction != 1 || (int)rule.Action != 1) continue;
                    var proto = (int)rule.Protocol;
                    if (proto is not (6 or 17)) continue; // TCP=6, UDP=17

                    string app = rule.ApplicationName ?? "";
                    if (!string.IsNullOrEmpty(exe) && !string.Equals(app, exe, StringComparison.OrdinalIgnoreCase)) continue;

                    string localPorts = rule.LocalPorts ?? "";
                    var targetPort = proto == 6 ? tcpPortText : udpPortText;
                    if (localPorts != "*" && !localPorts.Split(',').Any(p => p.Trim() == targetPort)) continue;

                    // Verify interface scope: empty/null applies to all interfaces; otherwise must match selected interfaceAlias!
                    if (!MatchesInterface(rule.Interfaces, interfaceAlias)) continue;

                    var ruleProfiles = (int)rule.Profiles;
                    var matchesActiveProfile = selectedIsDirectEthernet
                        ? (ruleProfiles & ProfilePublic) != 0
                        : (activeProfiles == 0 || (ruleProfiles & activeProfiles) != 0);
                    if (proto == 6)
                    {
                        if (matchesActiveProfile) tcpAllowed = true;
                        else if ((ruleProfiles & ProfilePrivate) != 0) hasPrivateOnlyTcp = true;
                    }
                    else if (proto == 17 && matchesActiveProfile)
                    {
                        udpAllowed = true;
                    }
                }
                catch { }
            }

            if (tcpAllowed)
            {
                var summary = !discoveryEnabled || udpAllowed
                    ? $"已为当前网络放行（TCP {port}{(discoveryEnabled ? $" / UDP {LanDiscovery.DiscoveryPort}" : "")}）"
                    : $"已放行 TCP {port}，自动发现 UDP {LanDiscovery.DiscoveryPort} 未放行";
                return new(true, udpAllowed, isPublicOnly || selectedIsDirectEthernet, summary);
            }
            if (hasPrivateOnlyTcp && (isPublicOnly || selectedIsDirectEthernet))
            {
                return new(false, udpAllowed, true, selectedIsDirectEthernet
                    ? "直连网线为公用网络（未识别网络），请点「放行网卡」"
                    : "当前网络为公用网络（仅专用网络已放行），请点「放行网卡」");
            }
            return new(false, udpAllowed, isPublicOnly, $"未检测到当前网卡的 TCP {port} 入站放行规则");
        }
        catch
        {
            return new(false, false, false, "防火墙状态未知。");
        }
    }

    private static bool MatchesInterface(object? interfacesObj, string? selectedAlias)
    {
        if (interfacesObj is null) return true; // Applies to all interfaces
        if (interfacesObj is Array arr)
        {
            if (arr.Length == 0) return true;
            if (string.IsNullOrWhiteSpace(selectedAlias)) return false;
            foreach (var item in arr)
            {
                if (item is string alias && string.Equals(alias.Trim(), selectedAlias.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        return true;
    }

    internal static dynamic CreateRule(string exe, string alias, int port, bool discovery)
    {
        // Construct a detached rule first. A failure setting any scope must not
        // leave behind a partially configured, enabled rule.
        var kind = discovery ? "UDP" : "TCP";
        var scope = System.Text.Encoding.UTF8.GetBytes(exe.ToUpperInvariant() + "\n" + alias.ToUpperInvariant());
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(scope))[..16];
        dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", true)!)!;
        rule.Name = $"LanDesk ({kind}) {key}";
        rule.Description = $"LanDesk · {alias}";
        rule.ApplicationName = exe;
        rule.Protocol = discovery ? 17 : 6;
        rule.LocalPorts = (discovery ? LanDiscovery.DiscoveryPort : port).ToString();
        rule.Interfaces = new object[] { alias };
        rule.RemoteAddresses = "LocalSubnet,169.254.0.0/16";
        rule.Direction = 1;
        rule.Action = 1;
        rule.Profiles = ProfileDomain | ProfilePrivate | ProfilePublic;
        rule.Enabled = true;
        return rule;
    }

    internal static int ConfigureInterface(string alias, string portText, string discovery)
    {
        try
        {
            using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (!new System.Security.Principal.WindowsPrincipal(user).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)
                || !int.TryParse(portText, out var port) || port is < 1024 or > 65535 || discovery is not ("0" or "1")
                || Environment.ProcessPath is not { } exe || !ConnectionRuntime.LocalBindings().Any(b => b.Interface == alias))
                return 2;
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
            dynamic rules = policy.Rules;
            foreach (var udp in new[] { false, true })
            {
                dynamic rule = CreateRule(exe, alias, port, udp);
                string name = rule.Name;
                bool exists = false;
                foreach (dynamic prior in rules)
                {
                    if ((string)prior.Name != name) continue;
                    if (!string.Equals((string)prior.ApplicationName, exe, StringComparison.OrdinalIgnoreCase))
                        return 3;
                    exists = true;
                }
                if (exists) rules.Remove(name);
                if (!udp || discovery == "1") rules.Add(rule);
            }
            return 0;
        }
        catch (Exception) { return 1; }
    }

    internal static async Task<(bool Ok, string Message)> AllowInterfaceAsync(string? interfaceAlias, int port, bool includeDiscovery = true)
    {
        if (string.IsNullOrWhiteSpace(interfaceAlias) || Environment.ProcessPath is not { } exe)
            return (false, "请先选择已连接的本机网卡。");
        try
        {
            using var proc = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = AppContext.BaseDirectory,
                ArgumentList = { "--firewall", interfaceAlias, port.ToString(), includeDiscovery ? "1" : "0" }
            });
            if (proc is null) return (false, "无法启动防火墙配置。");
            await proc.WaitForExitAsync().ConfigureAwait(false);
            var scopeText = includeDiscovery ? $"TCP {port} + UDP {LanDiscovery.DiscoveryPort}" : $"TCP {port}";
            return proc.ExitCode == 0
                ? (true, $"已为网卡「{interfaceAlias}」放行 LanDesk（{scopeText}，仅限本地子网）。")
                : (false, $"防火墙配置失败（退出码 {proc.ExitCode}），请检查网卡或系统策略。");
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return (false, "已取消防火墙管理员授权。");
        }
        catch (Exception error)
        {
            return (false, error.Message);
        }
    }
}
