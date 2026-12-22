# KodamaPhone の起動用のアプリ（tools/launcher）を、VM の %LOCALAPPDATA%\Programs\Kodama\KodamaPhone.exe に作り、そこから起動する
# （Tsuzuri の tools/win-launcher.ps1 と同じ作り。2026-12-21）。
# Parallels はローカルの exe だけを Mac のアプリにするので、共有フォルダ（\\Mac\Home）の KodamaPhone.exe をそのまま動かすと、
# Mac の Dock に Parallels のアイコンで出る。起動用のアプリ（Kodama のアイコン付き）のプロセスの中で動かせば、Kodama のアイコンで出る。
# KodamaPhone そのもの・設定・部品は、-Target のフォルダのものを使う（写さない）。スタートメニューの「KodamaPhone」も起動用のアプリを指す。
# exe を C ドライブに写して動かす VM（vm-win-02・vm-win-03）では要らない。
#   powershell -ExecutionPolicy Bypass -File \\Mac\Home\...\Kodama\tools\win-launcher.ps1 [-Target <KodamaPhone.exe>] [-NoRun]
param(
    [string]$Target,     # 動かす KodamaPhone.exe。省くと、このリポジトリの src\Kodama.Phone\bin\Debug\net48\KodamaPhone.exe
    [switch]$NoRun
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$root = Split-Path -Parent $PSScriptRoot
if (-not $Target) { $Target = Join-Path $root 'src\Kodama.Phone\bin\Debug\net48\KodamaPhone.exe' }
if (-not (Test-Path -LiteralPath $Target)) { throw "KodamaPhone.exe がありません: $Target（先にビルドしてください）" }
$dir = Join-Path $env:LOCALAPPDATA 'Programs\Kodama'
$exe = Join-Path $dir 'KodamaPhone.exe'
New-Item -ItemType Directory -Force -Path $dir | Out-Null

# 動いている起動用のアプリは上書きできない
if (Get-Process KodamaPhone -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
    throw 'KodamaPhone（起動用のアプリ経由）が動いています。閉じてから、もう一度実行してください。'
}

# 起動用のアプリを作る（.NET Framework の csc。数秒で済むので毎回作る）。アイコンは KodamaPhone と同じ .ico
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /codepage:65001 /target:winexe /platform:anycpu "/out:$exe" "/win32icon:$(Join-Path $root 'src\Kodama.Phone\Icon\kodama.ico')" "/win32manifest:$(Join-Path $PSScriptRoot 'launcher\Launcher.manifest')" /r:System.Windows.Forms.dll (Join-Path $PSScriptRoot 'launcher\Launcher.cs')
if ($LASTEXITCODE -ne 0) { throw "起動用のアプリを作れませんでした（csc $LASTEXITCODE）" }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'launcher\Launcher.exe.config') -Destination ($exe + '.config') -Force
Set-Content -LiteralPath (Join-Path $dir 'target.txt') -Value $Target -Encoding UTF8

# スタートメニューの「KodamaPhone」
$menu = Join-Path ([Environment]::GetFolderPath('Programs')) 'KodamaPhone.lnk'
$link = (New-Object -ComObject WScript.Shell).CreateShortcut($menu)
if ($link.TargetPath -ne $exe) {
    $link.TargetPath = $exe
    $link.WorkingDirectory = $dir
    $link.IconLocation = $exe + ',0'
    $link.Save()
    Write-Output 'スタートメニューの KodamaPhone を、起動用のアプリにしました'
}

if (-not $NoRun) {
    Start-Process -FilePath $exe -WorkingDirectory $dir
    Write-Output "KodamaPhone を起動しました（$exe 経由。本体は $Target）"
}
