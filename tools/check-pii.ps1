# Checks that no personal information is about to be committed or pushed.
#
#   tools\check-pii.ps1            scan the files in the index (what the next commit holds)
#   tools\check-pii.ps1 -History   also scan every commit (author, committer, message, diff)
#
# Generic patterns (e-mail addresses, home folders, non-example IP addresses, phone numbers,
# secrets) live here. Words that are personal in themselves (names, companies, hosts) are NOT
# kept in the repository: put them, one per line, in .git/info/pii-words.txt on your machine.
#
# A line that is known to be fine can carry the marker "pii-ok" to be skipped.
# Values that are known not to be personal (the test lab's addresses, made-up phone numbers) and
# files taken from elsewhere (minified libraries) are listed in tools/pii-allow.txt.
# Exit code: 0 = clean, 1 = something found, 2 = could not run.
param([switch]$History)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

# Lets git read this repository when it sits on a network share (this process only).
if (-not $env:GIT_CONFIG_COUNT) {
    $env:GIT_CONFIG_COUNT = '1'
    $env:GIT_CONFIG_KEY_0 = 'safe.directory'
    $env:GIT_CONFIG_VALUE_0 = '*'
}

$root = (& git rev-parse --show-toplevel 2>$null)
if (-not $root) { Write-Host 'check-pii: not a git repository'; exit 2 }
$gitDir = (& git rev-parse --absolute-git-dir)

$okMailDomains = @('example.com', 'example.org', 'example.net', 'users.noreply.github.com')
$okMailSuffixes = @('.invalid', '.example', '.test', '.localhost')

function Test-PublicIp([string]$ip) {
    $o = $ip.Split('.') | ForEach-Object { [int]$_ }
    if (($o | Where-Object { $_ -gt 255 })) { return $false }          # not an address
    if ($o[0] -eq 127 -or $o[0] -eq 0 -or $o[0] -ge 224) { return $false } # loopback, any, multicast
    if ($ip -like '192.0.2.*' -or $ip -like '198.51.100.*' -or $ip -like '203.0.113.*') { return $false } # documentation
    return $true   # private LAN addresses count too: they describe someone's network
}

$words = @()
$wordsFile = Join-Path $gitDir 'info/pii-words.txt'
if (Test-Path $wordsFile) {
    $words = @(Get-Content $wordsFile -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
}

# tools/pii-allow.txt: "path:<wildcard>" skips files; any other line allows found values that start
# with its first word (the rest of the line is a comment).
$skipPaths = @(); $allowed = @()
$allowFile = Join-Path $root 'tools/pii-allow.txt'
if (Test-Path $allowFile) {
    foreach ($a in (Get-Content $allowFile -Encoding UTF8)) {
        $a = $a.Trim()
        if (-not $a -or $a.StartsWith('#')) { continue }
        if ($a.StartsWith('path:')) { $skipPaths += $a.Substring(5).Trim() }
        else { $allowed += ($a -split '\s+', 2)[0] }
    }
}
function Test-SkippedPath([string]$path) {
    foreach ($w in $skipPaths) { if ($path -like $w) { return $true } }
    return $false
}
function Add-Found([string]$where, [string]$kind, [string]$value) {
    foreach ($a in $allowed) { if ($value.StartsWith($a, [StringComparison]::OrdinalIgnoreCase)) { return } }
    $found.Add("$where  [$kind] $value")
}

$rxMail = [regex]'[A-Za-z0-9._%+-]+@([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,})'
$rxHome = [regex]'(?i)(?:[A-Z]:[\\/]+Users[\\/]+|/Users/|/home/)(?!Public\b|Default\b|runner\b|me\b)[^\\/\s"''<>]+'   # pii-ok (the pattern itself)
$rxShare = [regex]'\\\\[A-Za-z0-9._-]+\\[A-Za-z0-9$._-]+'
$rxIp = [regex]'(?<![\d.])(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})(?![\d.])'
$rxPhone = [regex]'(?<![\d-])0\d{1,4}-\d{1,4}-\d{4}(?![\d-])|(?<!\d)0[5789]0\d{8}(?!\d)'
$rxSecret = [regex]'(?i)(?:password|passwd|secret|api[_-]?key|token)\s*[:=]\s*["'']?[^\s"'',;(){}<>]{6,}'   # pii-ok (the pattern itself)

$found = New-Object System.Collections.Generic.List[string]

function Test-Line([string]$where, [string]$line) {
    if ($line -match 'pii-ok') { return }
    foreach ($m in $rxMail.Matches($line)) {
        $domain = $m.Groups[1].Value.ToLowerInvariant()
        $ok = $okMailDomains -contains $domain
        foreach ($s in $okMailSuffixes) { if ($domain.EndsWith($s)) { $ok = $true } }
        if (-not $ok) { Add-Found $where 'mail' $m.Value }
    }
    foreach ($m in $rxHome.Matches($line)) { Add-Found $where 'home folder' $m.Value }
    foreach ($m in $rxShare.Matches($line)) { Add-Found $where 'network share' $m.Value }
    foreach ($m in $rxIp.Matches($line)) {
        # Four numbers right after version=" are a version number, not an address.
        if ($line.Substring(0, $m.Index) -match '(?i)version\s*=\s*["'']$') { continue }
        if (Test-PublicIp $m.Groups[1].Value) { Add-Found $where 'ip address' $m.Value }
    }
    foreach ($m in $rxPhone.Matches($line)) { Add-Found $where 'phone number' $m.Value }
    foreach ($m in $rxSecret.Matches($line)) {
        # In source code an assignment from another variable is not a secret: there, only a
        # quoted literal counts. Anywhere else (config, notes) an unquoted value counts too.
        # A script variable ($name) and a template placeholder (@@NAME@@) are never a secret.
        if ($m.Value -match '[:=]\s*["'']?(\$|@@[A-Za-z0-9_]+@@)') { continue }
        $isCode = $where -match '\.(cs|csx|xaml)(:\d+)?$'
        if (-not $isCode -or $m.Value -match '[:=]\s*["'']') { Add-Found $where 'secret?' $m.Value }
    }
    # Values in tools/pii-allow.txt are public on purpose (the GitHub user name), even when they
    # contain a personal word: they are taken out of the line before the words are looked for.
    $plain = $line
    foreach ($a in $allowed) { $plain = [regex]::Replace($plain, [regex]::Escape($a), '', 'IgnoreCase') }
    foreach ($w in $words) {
        # The word itself is not repeated in the report (it is personal).
        if ($plain.IndexOf($w, [StringComparison]::OrdinalIgnoreCase) -ge 0) { $found.Add("$where  [personal word #$([array]::IndexOf($words, $w) + 1)]") }
    }
}

# 1. What the next commit holds: every line of every text file in the index.
#    Output lines look like "path:lineno:text".
$indexLines = & git -c core.quotepath=false grep --cached -n -I -e '^' 2>$null
foreach ($l in $indexLines) {
    $i = $l.IndexOf(':'); if ($i -lt 0) { continue }
    $j = $l.IndexOf(':', $i + 1); if ($j -lt 0) { continue }
    if (Test-SkippedPath $l.Substring(0, $i)) { continue }
    Test-Line $l.Substring(0, $j) $l.Substring($j + 1)
}
foreach ($p in (& git -c core.quotepath=false ls-files --cached)) { Test-Line "(file name)" $p }

# 2. Who the next commit will be signed as.
$name = (& git config user.name); $mail = (& git config user.email)
Test-Line '(git config user)' "$name <$mail>"

# 3. On request, everything already committed.
if ($History -and (& git rev-list --all -n 1 2>$null)) {
    $commit = '?'; $file = ''
    $log = & git -c core.quotepath=false log --all -p --no-color '--format=commit %h%nAuthor: %an <%ae>%nCommitter: %cn <%ce>%n%B'
    foreach ($l in $log) {
        if ($l -match '^commit ([0-9a-f]+)$') { $commit = $Matches[1]; $file = ''; continue }
        if ($l -match '^diff --git a/(.*) b/(.*)$') { $file = $Matches[2] }
        if ($file -and (Test-SkippedPath $file)) { continue }
        # Removed lines stay in history, so "-" lines of the diffs are checked like any other.
        # A diff line starts with its mark (+, - or a space); the mark is not part of the text.
        if ($file -and $l -match '^[-+ ]' -and -not $l.StartsWith('+++') -and -not $l.StartsWith('---')) { $l = $l.Substring(1) }
        # The file name goes into the place, so that code lines are judged as code.
        Test-Line "(commit $commit) $file" $l
    }
}

$unique = $found | Sort-Object -Unique
if ($unique) {
    Write-Host "check-pii: possible personal information ($(@($unique).Count)):"
    $unique | ForEach-Object { Write-Host "  $_" }
    Write-Host 'check-pii: remove it, or mark a line that is fine with "pii-ok".'
    exit 1
}
Write-Host "check-pii: clean ($(@($indexLines).Count) lines, $($words.Count) personal words$(if ($History) { ', history included' }))"
exit 0
