#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Published,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$publish = (Resolve-Path -LiteralPath $Published).Path
$target = [IO.Path]::GetFullPath($Destination)
$archive = Join-Path (Split-Path -Parent $target) ('portable-' + [guid]::NewGuid().ToString('N') + '.zip')
$required = @('LanDesk.exe','LanDeskInputBroker.exe','LanDeskInput.dll','LanDeskPairing.dll',
    'BORINGSSL-LICENSE.txt','LANDESK-LICENSE.txt','DOTNET-LICENSE.txt','DOTNET-THIRD-PARTY-NOTICES.txt','WINDOWSDESKTOP-LICENSE.txt')
$files = @(Get-ChildItem -LiteralPath $publish -Force)
if ($files.Count -ne $required.Count) { throw 'Unexpected package layout.' }
foreach ($name in $required) {
    $file = Get-Item -LiteralPath (Join-Path $publish $name) -Force
    if ($file.PSIsContainer -or $file.Length -eq 0 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid package member: $name"
    }
}
try {
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $archive, 'Optimal', $false)
    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        if ($zip.Entries.Count -ne $required.Count) { throw 'Unexpected ZIP contents.' }
        foreach ($name in $required) {
            $entry = $zip.GetEntry($name)
            if (!$entry) { throw "Missing entry: $name" }
            $stream = $entry.Open()
            try { $digest = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
            finally { $stream.Dispose() }
            if ($digest -ne (Get-FileHash -LiteralPath (Join-Path $publish $name)).Hash) { throw "ZIP mismatch: $name" }
        }
    } finally { $zip.Dispose() }
    if ([IO.File]::Exists($target)) { [IO.File]::Replace($archive, $target, [NullString]::Value) }
    else { [IO.File]::Move($archive, $target) }
    $hash = (Get-FileHash -LiteralPath $target).Hash
    [IO.File]::WriteAllText("$target.sha256", "$hash  $([IO.Path]::GetFileName($target))", [Text.Encoding]::ASCII)
    Write-Output "SHA256  $hash  $target"
} finally {
    if (Test-Path -LiteralPath $archive) { [IO.File]::Delete($archive) }
}
