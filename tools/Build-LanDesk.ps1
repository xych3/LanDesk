#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [Parameter(Mandatory)][string]$BoringSslSource
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = (Resolve-Path -LiteralPath $BoringSslSource).Path
$output = Join-Path $root 'artifacts'
$native = Join-Path $output 'native'
$publish = Join-Path $output 'win-x64'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'

Push-Location $root
try {
    cmake -S native -B $native -G 'Visual Studio 17 2022' -A x64 "-DBORINGSSL_SOURCE=$source"
    if ($LASTEXITCODE) { throw 'Native configuration failed.' }
    cmake --build $native --config Release --target LanDeskInputBroker LanDeskPairing
    if ($LASTEXITCODE) { throw 'Native build failed.' }
    & $DotNet publish src/LanDesk/LanDesk.csproj -c Release -r win-x64 --self-contained -o $publish
    if ($LASTEXITCODE) { throw 'Managed publish failed.' }
    foreach ($binary in 'LanDeskInput.dll', 'LanDeskInputBroker.exe', 'LanDeskPairing.dll') {
        Copy-Item -LiteralPath (Join-Path $native "Release/$binary") -Destination $publish
    }
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $publish 'BORINGSSL-LICENSE.txt')
    Copy-Item -LiteralPath 'LICENSE' -Destination (Join-Path $publish 'LANDESK-LICENSE.txt')
    Copy-Item -LiteralPath 'tools/Run-LanDesk.cmd' -Destination $publish
    Write-Host "Ready: $publish"
}
finally { Pop-Location }
