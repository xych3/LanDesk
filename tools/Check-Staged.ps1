$ErrorActionPreference='Stop'
$names = @(git -c core.quotepath=false diff --cached --diff-filter=ACMR --name-only)
if ($LASTEXITCODE) { exit 1 }
foreach ($name in $names) {
    if ($name -match '(?i)(^|/)(\.private|private|results|captures|artifacts|data|clipcache|bin|obj)/|(^|/)(settings[.]json|history[.]json|clipboard-history[.]json|peers[.]pins|key[.]name|instance[.]lock|DESIGN[.]md|PRODUCT_UX_SPEC[.]md|REVIEW[.]md)$|\.(pcap\w*|etl|dmp|pfx|p12|pem|key|cer|bin|pptx|docx|pdf|part|wal|log|zip)$|\.local\.|(^|/)\.env$') {
        Write-Error "Private or generated file staged: $name"
    }
}
# Construct patterns so this script does not flag its own source.
$checks = @('-----BEGIN [A-Z ]*PRIVATE' + ' KEY-----')
$checks += '(^|[^[:alnum:]_])[A-Za-z]:[\\/]+[^[:space:]"''<>|\\/]'
$checks += '(^|[^[:digit:]])(192[.]168|10[.][0-9]{1,3}|172[.](1[6-9]|2[0-9]|3[01]))[.][0-9]{1,3}[.][0-9]{1,3}([^[:digit:]]|$)'
$checks += '(^|[^[:xdigit:]])([[:xdigit:]]{2}:){5}[[:xdigit:]]{2}([^[:xdigit:]]|$)'
foreach ($pattern in $checks) {
    $hits = @(git grep --cached -I -l -E -e $pattern)
    if ($LASTEXITCODE -eq 0) { throw ('Review private identifier or key material in staged files: ' + ($hits -join ', ')) }
    if ($LASTEXITCODE -ne 1) { throw 'Staged content scan failed.' }
}
