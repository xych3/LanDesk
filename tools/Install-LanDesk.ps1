#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$Sha256,
    [switch]$ReplaceExisting
)

$ErrorActionPreference = 'Stop'
if (![Environment]::Is64BitProcess) { throw 'Run from 64-bit PowerShell.' }
$programFiles = [Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)
$destination = Join-Path $programFiles 'LanDesk'
$staging = Join-Path $programFiles ('LanDesk.staging-' + [guid]::NewGuid().ToString('N'))
$required = 'LanDesk.exe', 'LanDeskInputBroker.exe', 'LanDeskInput.dll', 'LanDeskPairing.dll'

$admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$users = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
$security = [Security.AccessControl.DirectorySecurity]::new()
$security.SetOwner($admins)
$security.SetAccessRuleProtection($true, $false)
foreach ($sid in $admins, $system, $users) {
    $rights = if ($sid -eq $users) { 'ReadAndExecute' } else { 'FullControl' }
    $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $sid, $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
$previous = $null
if (Test-Path -LiteralPath $destination) {
    $installed = Get-Item -LiteralPath $destination -Force
    if (!$ReplaceExisting -or !$installed.PSIsContainer -or
        ($installed.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ((Get-Acl -LiteralPath $destination).GetOwner([Security.Principal.SecurityIdentifier]) -ne $admins)) {
        throw "The installation already exists: $destination"
    }
    foreach ($name in $required) {
        $file = Get-Item -LiteralPath (Join-Path $destination $name)
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The existing installation does not match the LanDesk layout.'
        }
    }
    $previous = Join-Path $programFiles ('LanDesk.previous-' + [guid]::NewGuid().ToString('N'))
}

Add-Type -AssemblyName System.IO.Compression
$packagePath = (Get-Item -LiteralPath $Package).FullName
$stream = [IO.File]::Open($packagePath, 'Open', 'Read', 'Read')
try {
    $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
    if ($actual -ne $Sha256) { throw 'The package SHA-256 does not match the verified release.' }
    $stream.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($stream, 'Read', $true)
    try {
        # Build output is flat. Require its three native components and the managed entry point.
        foreach ($name in $required) {
            if (!$zip.GetEntry($name)) { throw "The package is missing $name." }
        }
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -notmatch '^[A-Za-z0-9_][A-Za-z0-9_. -]*[A-Za-z0-9_]$') {
                throw 'The package contains an invalid file name or folder.'
            }
        }
        [IO.Directory]::CreateDirectory($staging, $security) | Out-Null
        foreach ($entry in $zip.Entries) {
            $entryStream = $entry.Open()
            try {
                $file = [IO.File]::Open((Join-Path $staging $entry.Name), 'CreateNew', 'Write', 'None')
                try { $entryStream.CopyTo($file) } finally { $file.Dispose() }
            }
            finally { $entryStream.Dispose() }
        }
        if ($previous) { [IO.Directory]::Move($destination, $previous) }
        try { [IO.Directory]::Move($staging, $destination) }
        catch {
            if ($previous) { [IO.Directory]::Move($previous, $destination) }
            throw
        }
    }
    finally { $zip.Dispose() }
}
finally {
    $stream.Dispose()
    if ([IO.Directory]::Exists($staging)) {
        foreach ($file in [IO.Directory]::EnumerateFiles($staging)) { [IO.File]::Delete($file) }
        [IO.Directory]::Delete($staging)
    }
}
Write-Host "Installed: $destination"
if ($previous) { Write-Host "Previous test build: $previous" }
