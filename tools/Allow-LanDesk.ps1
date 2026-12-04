#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ipaddress]$LocalAddress,
    [Parameter(Mandatory)][ipaddress]$GuestAddress,
    [Parameter(Mandatory)][string]$Program,
    [ValidateRange(5,60)][int]$Minutes = 25,
    [ValidateRange(0,2147483647)][int]$HostProcessId = 0
)
$ErrorActionPreference = 'Stop'
if ($LocalAddress.AddressFamily -ne 'InterNetwork' -or $GuestAddress.AddressFamily -ne 'InterNetwork' -or
    $LocalAddress.Equals($GuestAddress) -or [ipaddress]::IsLoopback($LocalAddress)) {
    throw 'Provide two distinct IPv4 addresses belonging to the hotspot.'
}
$app = Get-Item -LiteralPath $Program
if ($app.PSIsContainer -or $app.Name -ne 'LanDesk.exe') {
    throw 'Specify the LanDesk executable.'
}
$interface = Get-NetIPAddress -AddressFamily IPv4 -IPAddress $LocalAddress.IPAddressToString
$route = @(Find-NetRoute -RemoteIPAddress $GuestAddress.IPAddressToString |
    Where-Object { $_.PSObject.Properties['NextHop'] })
if (!$interface -or $route.Count -ne 1 -or $route[0].NextHop -ne '0.0.0.0' -or
    $route[0].InterfaceIndex -ne $interface.InterfaceIndex) {
    throw 'Guest is not on the specified hotspot interface.'
}
$process = $null
if ($HostProcessId) {
    $process = Get-Process -Id $HostProcessId
    if ($process.Path -ne $app.FullName) { throw 'Host process does not match the selected executable.' }
}
$rule = 'LanDesk-' + [guid]::NewGuid().ToString('N')
$filter = @{
    Name=$rule; DisplayName='LanDesk temporary hotspot'; Program=$app.FullName
    Protocol='TCP'; LocalPort=44821; Direction='Inbound'; Action='Allow'; Profile='Any'
    InterfaceAlias=$interface.InterfaceAlias; LocalAddress=$LocalAddress.IPAddressToString
    RemoteAddress=$GuestAddress.IPAddressToString; PolicyStore='PersistentStore'
}
try {
    New-NetFirewallRule @filter | Out-Null
    if (!(Get-NetFirewallRule -Name $rule -PolicyStore ActiveStore -ErrorAction SilentlyContinue)) {
        throw 'Local firewall policy did not apply the scoped rule.'
    }
    Write-Host "Temporary inbound test rule $rule active for at most $Minutes minutes."
    $watch = [Diagnostics.Stopwatch]::StartNew()
    while ($watch.Elapsed.TotalMinutes -lt $Minutes -and (!$process -or !$process.HasExited)) {
        Start-Sleep -Milliseconds 500
    }
}
finally {
    if (Get-NetFirewallRule -Name $rule -PolicyStore PersistentStore -ErrorAction SilentlyContinue) {
        Remove-NetFirewallRule -Name $rule -PolicyStore PersistentStore
    }
}
