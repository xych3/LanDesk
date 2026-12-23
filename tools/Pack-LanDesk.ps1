#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Published,
    [Parameter(Mandatory)][string]$Destination
)
$ErrorActionPreference = 'Stop'

# Run the archived executable with no shared runtime available. A nonexistent
# owner makes the managed core exit before it can open a connection or write data.
function Test-PortableStartup([string]$ZipPath) {
    $probe = Join-Path (Split-Path -Parent $ZipPath) ('startup-' + [guid]::NewGuid().ToString('N'))
    $process = $null
    try {
        [IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $probe)
        $empty = [IO.Directory]::CreateDirectory((Join-Path $probe 'empty-runtime')).FullName
        $trace = Join-Path $probe 'host.log'
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = Join-Path $probe 'LanDesk.exe'
        $info.WorkingDirectory = $probe
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.Arguments = '--core ' + [guid]::NewGuid().ToString('N') + ' 2147483647'
        $info.EnvironmentVariables['DOTNET_ROOT_X64'] = $empty
        $info.EnvironmentVariables['DOTNET_ROOT'] = $empty
        $info.EnvironmentVariables['DOTNET_MULTILEVEL_LOOKUP'] = '0'
        $info.EnvironmentVariables['DOTNET_DISABLE_GUI_ERRORS'] = '1'
        $info.EnvironmentVariables['DOTNET_HOST_TRACE'] = '1'
        $info.EnvironmentVariables['DOTNET_HOST_TRACE_VERBOSITY'] = '4'
        $info.EnvironmentVariables['DOTNET_HOST_TRACEFILE'] = $trace
        $process = [Diagnostics.Process]::Start($info)
        if (!$process.WaitForExit(45000)) {
            $process.Kill()
            [void]$process.WaitForExit(5000)
            $process.WaitForExit()
            throw 'Portable startup timed out.'
        }
        # The core rejects an invalid owner (2) or an elevated launch (0).
        $log = [IO.File]::ReadAllText($trace)
        if ($process.ExitCode -notin @(0, 2) -or !$log.Contains('Using internal hostpolicy') -or
            !$log.Contains('Execute managed assembly exit code')) {
            throw "Portable startup failed ($($process.ExitCode)). Check the SDK singlefilehost and runtime packs."
        }
        Write-Output 'Portable ZIP startup passed with internal hostpolicy.'
    } finally {
        if ($process) { $process.Dispose() }
        # Windows may hold the image briefly after process exit. Never mask
        # a startup failure with a transient cleanup error.
        for ($attempt = 0; $attempt -lt 12 -and (Test-Path -LiteralPath $probe); $attempt++) {
            try { Remove-Item -LiteralPath $probe -Recurse -Force -ErrorAction Stop }
            catch {
                if ($attempt -eq 11) { Write-Warning "Could not clean startup test folder $probe" }
                else { Start-Sleep -Milliseconds 250 }
            }
        }
    }
}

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
    Test-PortableStartup $archive
    if ([IO.File]::Exists($target)) { [IO.File]::Replace($archive, $target, [NullString]::Value) }
    else { [IO.File]::Move($archive, $target) }
    $hash = (Get-FileHash -LiteralPath $target).Hash
    [IO.File]::WriteAllText("$target.sha256", "$hash  $([IO.Path]::GetFileName($target))", [Text.Encoding]::ASCII)
    Write-Output "SHA256  $hash  $target"
} finally {
    if (Test-Path -LiteralPath $archive) { [IO.File]::Delete($archive) }
}
