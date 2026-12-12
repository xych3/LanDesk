#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [switch]$PrivateClipboard
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$suiteProj = Join-Path $PSScriptRoot 'TestSuite\LanDesk.TestSuite.csproj'

Write-Host '=== Running core and product workflows ==='
& $DotNet run --project $suiteProj -c Release -- $root
if ($LASTEXITCODE -ne 0) { throw "Automated test suite failed with exit code $LASTEXITCODE." }

if ($PrivateClipboard) {
    & $DotNet run --project $suiteProj -c Release --no-build -- --clipboard-station
    if ($LASTEXITCODE -ne 0) { throw "Isolated Windows clipboard checks failed ($LASTEXITCODE)." }
} else {
    Write-Host '[NOT RUN] Private Win32 clipboard station requires a dedicated session. Run with -PrivateClipboard there.'
}

Write-Host "`n=== Repository hygiene ==="
$files = Get-ChildItem -Recurse -File $root | Where-Object {
    $_.FullName -notmatch '\\(\.git|bin|obj|artifacts|out|build)\\' -and
    $_.Extension -notin @('.ico','.png','.exe','.dll','.zip','.lib','.pdb')
}
$legacyHits = $files | Where-Object { $_.Name -notin @('Run-Tests.ps1','Check-Staged.ps1') -and $_.FullName -notmatch '\\TestSuite\\' } |
    Select-String -Pattern 'Phase\s*[12]|phase[12]|阶段一|阶段二|(?:\b(?:namespace|using)\s+LanDesk\.Core\b|LanDesk\.Core[\\/]|LanDesk\.Core\.csproj|<AssemblyName>LanDesk\.Core<)|主控|副机|被控' | Where-Object {
        $_.Line -notmatch 'No "主控/副机" hierarchy'
    }
if ($legacyHits.Count -gt 0) {
    foreach ($h in $legacyHits) { Write-Error "Legacy architecture/role reference: $($h.Path):$($h.LineNumber): $($h.Line.Trim())" }
    throw "Legacy reference check failed ($($legacyHits.Count) hits)."
}
Write-Host '[PASS] Unified architecture & terminology check (0 legacy hits)'

$privPatterns = @(
    '-----BEGIN [A-Z ]*PRIVATE' + ' KEY-----',
    '(^|[^0-9])(192\.168|10\.\d{1,3}|172\.(1[6-9]|2[0-9]|3[01]))\.\d{1,3}\.\d{1,3}([^0-9]|$)',
    '(^|[^0-9a-fA-F])([0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}([^0-9a-fA-F]|$)'
)
$privHits = @()
foreach ($pat in $privPatterns) {
    $m = $files | Where-Object { $_.Name -notin @('Check-Staged.ps1','Run-Tests.ps1') } | Select-String -Pattern $pat
    if ($m) { $privHits += $m }
}
if ($privHits.Count -gt 0) {
    foreach ($h in $privHits) { Write-Error "Privacy hygiene hit: $($h.Path):$($h.LineNumber)" }
    throw "Privacy hygiene check failed ($($privHits.Count) hits)."
}
Write-Host '[PASS] Open-source privacy hygiene audit (0 hits)'
Write-Host "`nRequested test groups completed."
