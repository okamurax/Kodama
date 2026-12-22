# KodamaPhone: SSH_ASKPASS for the AI tab (written next to pbx.ps1 by KodamaPhone. MainWindow.Ai.cs).
# Prints the password of the connection named by KODAMA_SSH_HOST, so that Claude never sees or types the password.
# ssh\config.txt is written by KodamaPhone from its connection list. One connection per line, fields separated by TAB:
#   name <TAB> host <TAB> port <TAB> user <TAB> password <TAB> keyfile
# Keep this file ASCII only: PowerShell 5.1 reads a script without BOM as the ANSI code page.

$name = $env:KODAMA_SSH_HOST
if (-not $name) { [Console]::Error.WriteLine('KODAMA_SSH_HOST is not set'); exit 1 }

$config = Join-Path $PSScriptRoot 'ssh\config.txt'
foreach ($line in [System.IO.File]::ReadAllLines($config, [System.Text.Encoding]::UTF8)) {
    $fields = $line.Split("`t")
    if ($fields.Count -ge 5 -and $fields[0] -eq $name -and $fields[4].Length -gt 0) {
        [Console]::Out.WriteLine($fields[4])
        exit 0
    }
}

[Console]::Error.WriteLine('no password for this connection in ssh\config.txt')
exit 1
