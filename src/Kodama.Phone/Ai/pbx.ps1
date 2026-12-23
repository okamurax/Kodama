# KodamaPhone: the tool of the AI tab to work on a PBX (Asterisk) over ssh (written next to ssh-askpass.ps1 by KodamaPhone. MainWindow.Ai.cs).
# Claude names a connection of KodamaPhone; this script reads host, user, password and key from ssh\config.txt,
# so the password never appears in the command, the environment of Claude or the conversation.
#
#   pbx.ps1 -Name <name> -Command "<command>" [-Sudo]       run a command (with -Sudo: as root)
#   pbx.ps1 -Name <name> -Get <remote file> -To <local file>  copy a file from the PBX (read as root)
#   pbx.ps1 -Name <name> -Put <local file> -To <remote file> [-Original <local file>]
#        write a file on the PBX as root. Keeps owner and mode, and makes a backup <file>.kodama-yyyyMMdd-HHmmss first.
#        With -Original (the copy taken with -Get), refuses to write if the file on the PBX is no longer the same.
#
# sudo: if "sudo -n" works (NOPASSWD), no password is sent. Otherwise the password is sent to "sudo -S" on stdin.
# Exit code: that of the command on the PBX (255: ssh could not connect or log in; 3: the file was changed on the PBX).
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

param(
    [Parameter(Mandatory = $true)][string]$Name,
    [string]$Command,
    [switch]$Sudo,
    [string]$Get,
    [string]$Put,
    [string]$To,
    [string]$Original
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$sshFolder = Join-Path $here 'ssh'

function Fail([string]$text, [int]$code = 2) {
    [Console]::Error.WriteLine($text)
    exit $code
}

# ---- the connection ----
$entry = $null
$found = 0
foreach ($line in [System.IO.File]::ReadAllLines((Join-Path $sshFolder 'config.txt'), [System.Text.Encoding]::UTF8)) {
    $fields = $line.Split("`t")
    if ($fields.Count -ge 6 -and $fields[0] -eq $Name) { $entry = $fields; $found++ }
}
if ($entry -eq $null) { Fail ('no connection named "' + $Name + '". See connections.txt for the names.') }
# Never guess between two PBXs with the same name (the wrong one could be changed). KodamaPhone refuses such names; this is for old lists.
if ($found -gt 1) { Fail ('two or more connections are named "' + $Name + '". Ask the user to rename them in the terminal tab of KodamaPhone.') }
$hostName = $entry[1]; $port = $entry[2]; $user = $entry[3]; $hasPassword = $entry[4].Length -gt 0; $keyFile = $entry[5]
$password = $entry[4]

# ---- ssh ----
function Quote-Arg([string]$arg) {
    # Windows command line quoting (what ssh.exe reads back as one argument)
    if ($arg.Length -gt 0 -and $arg -notmatch '[\s"]') { return $arg }
    $out = New-Object System.Text.StringBuilder
    [void]$out.Append('"')
    $slashes = 0
    foreach ($c in $arg.ToCharArray()) {
        if ($c -eq '\') { $slashes++; continue }
        if ($c -eq '"') { [void]$out.Append('\' * (2 * $slashes + 1)).Append('"') }
        else { [void]$out.Append('\' * $slashes).Append($c) }
        $slashes = 0
    }
    [void]$out.Append('\' * (2 * $slashes)).Append('"')
    return $out.ToString()
}

function Sh-Quote([string]$text) { return "'" + $text.Replace("'", "'\''") + "'" }

# Runs one ssh. $stdin: bytes to send (or $null). $stdout: a stream to write the output to.
function Invoke-Ssh([string]$remote, [byte[]]$stdin, [System.IO.Stream]$stdout) {
    $ssh = Join-Path $env:SystemRoot 'System32\OpenSSH\ssh.exe'
    if (-not (Test-Path -LiteralPath $ssh)) { Fail 'ssh (OpenSSH client of Windows) is not installed.' }
    $sshArgs = @('-p', $port, '-o', ('UserKnownHostsFile=' + (Join-Path $sshFolder 'known_hosts')),
              '-o', 'StrictHostKeyChecking=accept-new', '-o', 'ConnectTimeout=10', '-o', 'IdentitiesOnly=yes')
    if ($keyFile) { $sshArgs += @('-i', $keyFile) } else { $sshArgs += @('-o', 'PubkeyAuthentication=no') }
    if ($hasPassword) { $sshArgs += @('-o', 'NumberOfPasswordPrompts=1') }
    # No user: only the host (ssh uses the Windows user name, like the terminal tab). "ssh @host" is an error.
    $target = if ($user) { $user + '@' + $hostName } else { $hostName }
    $sshArgs += @($target, $remote)

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $ssh
    $psi.Arguments = (($sshArgs | ForEach-Object { Quote-Arg $_ }) -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    if ($hasPassword) {
        $psi.EnvironmentVariables['SSH_ASKPASS'] = Join-Path $here 'ssh-askpass.cmd'
        $psi.EnvironmentVariables['SSH_ASKPASS_REQUIRE'] = 'force'
        $psi.EnvironmentVariables['KODAMA_SSH_HOST'] = $Name
    }
    $process = [System.Diagnostics.Process]::Start($psi)
    $copyOut = $process.StandardOutput.BaseStream.CopyToAsync($stdout)
    $errors = New-Object System.IO.MemoryStream
    $copyErr = $process.StandardError.BaseStream.CopyToAsync($errors)
    try {
        if ($stdin -ne $null -and $stdin.Length -gt 0) { $process.StandardInput.BaseStream.Write($stdin, 0, $stdin.Length) }
        $process.StandardInput.Close()
    } catch [System.IO.IOException] {
        # ssh ended before reading all (could not log in); the reason is on stderr
    }
    $process.WaitForExit()
    $copyOut.Wait(); $copyErr.Wait()
    $stdout.Flush()
    $err = [System.Text.Encoding]::UTF8.GetString($errors.ToArray())
    if ($err.Length -gt 0) { [Console]::Error.Write($err) }
    return $process.ExitCode
}

# The remote command as root. The password (if needed) comes on stdin and is read by the shell on the PBX, never put in a command line.
function Sudo-Remote([string]$command) {
    $c = Sh-Quote $command
    return "if sudo -n true 2>/dev/null; then sudo -n sh -c $c </dev/null; else IFS= read -r p; printf '%s\n' `"`$p`" | sudo -S -p '' sh -c $c; fi"
}
function Password-Bytes { return [System.Text.Encoding]::UTF8.GetBytes($password + "`n") }

$console = [Console]::OpenStandardOutput()
$modes = @($Command, $Get, $Put | Where-Object { $_ }).Count
if ($modes -ne 1) { Fail 'give one of -Command, -Get or -Put.' }

if ($Command) {
    if ($Sudo) { exit (Invoke-Ssh (Sudo-Remote $Command) (Password-Bytes) $console) }
    exit (Invoke-Ssh $Command $null $console)
}

if (-not $To) { Fail '-To is needed with -Get and -Put.' }

if ($Get) {
    $local = [System.IO.Path]::GetFullPath($To)
    $temp = $local + '.part'
    $file = [System.IO.File]::Create($temp)
    try { $code = Invoke-Ssh (Sudo-Remote ('cat -- ' + (Sh-Quote $Get))) (Password-Bytes) $file } finally { $file.Dispose() }
    if ($code -ne 0) { Remove-Item -LiteralPath $temp -ErrorAction SilentlyContinue; exit $code }
    Move-Item -LiteralPath $temp -Destination $local -Force
    [Console]::Error.WriteLine('copied ' + $Get + ' to ' + $local)
    exit 0
}

# ---- Put ----
$content = [System.IO.File]::ReadAllBytes([System.IO.Path]::GetFullPath($Put))
$check = ''
if ($Original) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $hash = -join ($sha.ComputeHash([System.IO.File]::ReadAllBytes([System.IO.Path]::GetFullPath($Original))) | ForEach-Object { $_.ToString('x2') })
    $check = '[ "$(sha256sum < ' + (Sh-Quote $To) + ' | cut -d" " -f1)" = ' + $hash + ' ] || { echo "the file on the PBX was changed after the copy was taken. Not written." >&2; exit 3; }; '
}

# 1. send the content to a file in the home folder of the user (only the user can read it)
$uploadName = '.kodama-upload-' + [Guid]::NewGuid().ToString('N')
$where = New-Object System.IO.MemoryStream
$code = Invoke-Ssh ('umask 077; cat > "$HOME/' + $uploadName + '" && printf %s "$HOME/' + $uploadName + '"') $content $where
if ($code -ne 0) { exit $code }
$upload = [System.Text.Encoding]::UTF8.GetString($where.ToArray())

# 2. as root: check, backup, write (cat > keeps owner and mode). A new file gets the owner of its folder and mode 640.
$backup = $To + '.kodama-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
$t = Sh-Quote $To; $u = Sh-Quote $upload; $b = Sh-Quote $backup
$write = 'if [ -e ' + $t + ' ]; then ' + $check + 'cp -p -- ' + $t + ' ' + $b + ' && cat -- ' + $u + ' > ' + $t + '; ' +
         'else cat -- ' + $u + ' > ' + $t + ' && chown --reference="$(dirname -- ' + $t + ')" ' + $t + ' && chmod 640 ' + $t + '; fi'
$code = Invoke-Ssh (Sudo-Remote $write) (Password-Bytes) $console

# 3. remove the sent file (also when step 2 failed)
[void](Invoke-Ssh ('rm -f -- ' + $u) $null (New-Object System.IO.MemoryStream))

if ($code -eq 0) { [Console]::Error.WriteLine('wrote ' + $To + ' (backup: ' + $backup + ', unless it is a new file)') }
exit $code
