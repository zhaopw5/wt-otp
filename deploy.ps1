#Requires -Version 7.0
<#
.SYNOPSIS
    发布 wt-otp（命令行 wtop.exe + 图形界面 wtop-gui.exe），并刷新桌面快捷方式。

.DESCRIPTION
    源码真相永远是 C:\Users\zpw\Desktop\myApps\wt-otp。
    本脚本只做「从项目目录复制到部署目录」，不要在部署目录里直接改代码。
    默认部署到项目下的 app\，这样软件本体也在 myApps\wt-otp 里，方便回顾。
    每次部署都会创建一个「所在文件夹」快捷方式：双击即用资源管理器打开软件目录。

.PARAMETER Target
    部署目标目录，默认 myApps\wt-otp\app

.EXAMPLE
    .\deploy.ps1
    .\deploy.ps1 -Target "D:\tools\wt-otp"
#>
param(
    [string]$Target = (Join-Path $PSScriptRoot 'app'),
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$projectDir = $PSScriptRoot
$distDir = Join-Path $projectDir 'dist'
$dataDir = Join-Path $Target 'data'   # 数据目录跟程序走（app\data）：CLI/管理器/插件宿主都读写这里

Write-Host "==> 编译命令行工具 ($Configuration)" -ForegroundColor Cyan
Push-Location $projectDir
try {
    dotnet publish ".\wtop.csproj" -c $Configuration -r win-x64 --self-contained false -o $distDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish wtop 失败 (exit $LASTEXITCODE)" }

    Write-Host "==> 编译图形界面 ($Configuration)" -ForegroundColor Cyan
    dotnet publish ".\gui\wtop-gui.csproj" -c $Configuration -r win-x64 --self-contained false -o $distDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish wtop-gui 失败 (exit $LASTEXITCODE)" }
}
finally {
    Pop-Location
}

Write-Host "==> 自检" -ForegroundColor Cyan
& (Join-Path $distDir 'wtop.exe') selftest
if ($LASTEXITCODE -ne 0) { throw "自检未通过，已停止部署" }

Write-Host "==> 复制到 $Target" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $Target -Force | Out-Null
Copy-Item -Path (Join-Path $distDir '*') -Destination $Target -Recurse -Force

# dist 只是发布中转站，复制完就清掉，避免误双击到过期/中转的 exe
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force -ErrorAction SilentlyContinue }

$cli = Join-Path $Target 'wtop.exe'
$gui = Join-Path $Target 'wtop-gui.exe'

# ---- 隐藏启动器 ----
# 桌面快捷方式不直接指向 wtop-gui.exe：它是未签名的自编译 exe，ShellExecute（双击/快捷方式）
# 会触发 SmartScreen「Windows 已保护你的电脑」。改成：快捷方式 -> powershell.exe（微软签名）
# -> UseShellExecute=false 启动 GUI（CreateProcess），不经过 ShellExecute 的 SmartScreen 检查。
$launcher = Join-Path $Target 'launch-gui.ps1'
$launcherBody = @'
# Hidden launcher used by the desktop shortcut.
# Starts wtop-gui.exe with CreateProcess (UseShellExecute = false) so it does not
# go through the shell's SmartScreen check for unsigned executables.
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $dir) { $dir = Split-Path -Parent $PSCommandPath }
$exe = Join-Path $dir 'wtop-gui.exe'
if (-not (Test-Path -LiteralPath $exe)) { exit 1 }
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $exe
$psi.UseShellExecute = $false
$psi.WorkingDirectory = $dir
[System.Diagnostics.Process]::Start($psi) | Out-Null
'@
Set-Content -Path $launcher -Value $launcherBody -Encoding ascii

# ---- 桌面快捷方式：每次部署都刷新 ----
$desktop = [Environment]::GetFolderPath('Desktop')
$lnkLauncher = Join-Path $desktop 'wt-otp.lnk'
$lnkFolder = Join-Path $desktop 'wt-otp 所在文件夹.lnk'
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
try {
    $ws = New-Object -ComObject WScript.Shell

    $s1 = $ws.CreateShortcut($lnkLauncher)
    $s1.TargetPath = $powershell
    $s1.Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$launcher`""
    $s1.WorkingDirectory = $Target
    $s1.IconLocation = "$gui,0"
    $s1.Description = 'wt-otp 管理器'
    $s1.Save()

    $s2 = $ws.CreateShortcut($lnkFolder)
    $s2.TargetPath = 'explorer.exe'
    $s2.Arguments = "`"$Target`""
    $s2.WorkingDirectory = $Target
    $s2.IconLocation = "$env:SystemRoot\System32\shell32.dll,3"
    $s2.Description = '用资源管理器打开 wt-otp 所在文件夹'
    $s2.Save()

    # 注意：不在 app\ 里另放快捷方式——实测这台机器上，桌面以外的快捷方式也会触发 SmartScreen。
    # 能稳定免弹窗的入口是桌面上的 wt-otp.lnk（经 powershell 启动器绕开 ShellExecute）。
    Write-Host "已刷新桌面快捷方式：" -ForegroundColor Green
    Write-Host "  · $lnkLauncher  （启动管理器，经隐藏启动器绕开 SmartScreen）" -ForegroundColor Gray
    Write-Host "  · $lnkFolder  （打开所在文件夹）" -ForegroundColor Gray
}
catch {
    Write-Host "创建快捷方式失败（不影响使用）：$($_.Exception.Message)" -ForegroundColor Yellow
}

Write-Host ''
Write-Host '===== 路径 =====' -ForegroundColor Yellow
Write-Host "  安装目录（软件所在）：$Target"
Write-Host "  项目目录（源码）：    $projectDir"
Write-Host "  数据目录（档案/配置）：$dataDir"
Write-Host "  日志目录（排障用）：  $dataDir\logs"
Write-Host "  桌面快捷方式：        $lnkLauncher"
Write-Host "  桌面快捷方式：        $lnkFolder"
Write-Host ''
Write-Host '用法：' -ForegroundColor Yellow
Write-Host "  · 图形界面：双击桌面 wt-otp 快捷方式（或运行 $launcher）" -ForegroundColor Gray
Write-Host "     不要直接双击 wtop-gui.exe —— 未签名 exe 会被 Windows SmartScreen 拦；桌面快捷方式走隐藏启动器，不弹。" -ForegroundColor Gray
Write-Host "  · 打开所在文件夹：双击桌面「wt-otp 所在文件夹」快捷方式" -ForegroundColor Gray
Write-Host "  · 命令行：把 $Target 加入 PATH 后运行 wtop --help" -ForegroundColor Gray
Write-Host ''
Write-Host '也可以把下面这段加进 Windows Terminal 的 settings.json（profiles.list）：' -ForegroundColor Yellow
$json = @"
{
    "name": "CERN lxplus",
    "commandline": "$($cli -replace '\\','\\') ssh cern",
    "startingDirectory": "%USERPROFILE%"
}
"@
Write-Host $json -ForegroundColor Gray
