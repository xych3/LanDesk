#requires -Version 5.1
# Build on Windows x64 with VS 2022 (Desktop development with C++), CMake 3.22+ and the .NET SDK in global.json.
# Use a clean checkout of https://github.com/google/boringssl at e21d41adebab907208009fc3bae496411841683e.
# Example: ./tools/Build-LanDesk.ps1 -BoringSslSource ../boringssl
[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$PackageDirectory,
    [Parameter(Mandatory)][string]$BoringSslSource
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = (Resolve-Path -LiteralPath $BoringSslSource).Path
$output = Join-Path $root 'artifacts'
$native = Join-Path $output 'native'
$publish = Join-Path $output ('desktop-publish-' + [guid]::NewGuid().ToString('N'))
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'

Push-Location $root
try {
    cmake -S native -B $native -G 'Visual Studio 17 2022' -A x64 "-DBORINGSSL_SOURCE=$source"
    if ($LASTEXITCODE) { throw 'Native configuration failed.' }
    cmake --build $native --config Release --target LanDeskInputBroker LanDeskPairing
    if ($LASTEXITCODE) { throw 'Native build failed.' }
    & $DotNet publish src/LanDesk/LanDesk.csproj -c Release -r win-x64 --self-contained -o $publish `
        -p:PublishSingleFile=true -p:EnableSingleFileAnalyzer=false -p:IncludeNativeLibrariesForSelfExtract=false
    if ($LASTEXITCODE) { throw 'Managed publish failed.' }
    foreach ($binary in 'LanDeskInput.dll', 'LanDeskInputBroker.exe', 'LanDeskPairing.dll') {
        Copy-Item -LiteralPath (Join-Path $native "Release/$binary") -Destination $publish
    }
    $deps = Get-Content -Raw -LiteralPath 'src/LanDesk/bin/Release/net10.0-windows/win-x64/LanDesk.deps.json' | ConvertFrom-Json
    $assets = Get-Content -Raw -LiteralPath 'src/LanDesk/obj/project.assets.json' | ConvertFrom-Json
    foreach ($kind in 'NETCore','WindowsDesktop') {
        $pack = "Microsoft.$kind.App.Runtime.win-x64"
        $prefix = "runtimepack.$pack/"
        $entry = @($deps.libraries.PSObject.Properties.Name | Where-Object { $_.StartsWith($prefix) })
        if ($entry.Count -ne 1) { throw "Unable to resolve $pack." }
        $version = $entry[0].Substring($prefix.Length)
        $dirs = @($assets.packageFolders.PSObject.Properties.Name)
        $sdk = Split-Path -Parent (Get-Command $DotNet).Source
        $dirs += Join-Path $sdk 'packs'
        $dir = $dirs | ForEach-Object { Join-Path $_ "$pack/$version" } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if (!$dir) { throw "Cannot locate license for $pack $version." }
        if ($kind -eq 'NETCore') {
            Copy-Item -LiteralPath "$dir/LICENSE.TXT" -Destination "$publish/DOTNET-LICENSE.txt"
            Copy-Item -LiteralPath "$dir/THIRD-PARTY-NOTICES.TXT" -Destination "$publish/DOTNET-THIRD-PARTY-NOTICES.txt"
        } else {
            Copy-Item -LiteralPath "$dir/LICENSE" -Destination "$publish/WINDOWSDESKTOP-LICENSE.txt"
        }
    }
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE') -Destination (Join-Path $publish 'BORINGSSL-LICENSE.txt')
    Copy-Item -LiteralPath 'LICENSE' -Destination (Join-Path $publish 'LANDESK-LICENSE.txt')
    $productVersion = (Get-Item -LiteralPath "$publish/LanDesk.exe").VersionInfo.ProductVersion
    if ($productVersion -notmatch '^\d+\.\d+\.\d+$') { throw "Expected a release version." }
    if (!$PackageDirectory) { $PackageDirectory = $output }
    [void][IO.Directory]::CreateDirectory($PackageDirectory)
    & (Join-Path $PSScriptRoot 'Pack-LanDesk.ps1') -Published $publish -Destination (Join-Path $PackageDirectory "LanDesk-v$productVersion-win-x64.zip")
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $publish) { Remove-Item -LiteralPath $publish -Recurse -Force -ErrorAction SilentlyContinue }
}
