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
# 自检跑在 dist 里：把数据目录临时指到别处，避免 selftest 访问 HomeDir 把档案/迁移带进 dist。
$selftestHome = Join-Path $env:TEMP "wt-otp-selftest-$([guid]::NewGuid().ToString('N').Substring(0,8))"
$oldWtopHome = $env:WTOP_HOME
$env:WTOP_HOME = $selftestHome
try {
    & (Join-Path $distDir 'wtop.exe') selftest
    if ($LASTEXITCODE -ne 0) { throw "自检未通过，已停止部署" }
} finally {
    if ($null -eq $oldWtopHome) { Remove-Item Env:WTOP_HOME -ErrorAction SilentlyContinue } else { $env:WTOP_HOME = $oldWtopHome }
    Remove-Item $selftestHome -Recurse -Force -ErrorAction SilentlyContinue
}

# ---- 数据目录保护（app\data 是用户数据，部署绝不能动它）----
# 教训（2026-12-17）：selftest 曾把旧版 %LOCALAPPDATA%\wt-otp 的档案“迁移”进 dist\data\profiles，
# 随后的 Copy-Item dist\* → app 把 app\data 里的新种子档案覆盖回了旧种子。
# 所以：① selftest 用临时 WTOP_HOME；② 复制前删掉 dist\data 且复制时排除 data；
#       ③ 复制前给档案做快照（app\data\backups，留最近 5 份）；④ 复制后核对档案没被改动，变了就还原并报错。
if (Test-Path (Join-Path $distDir 'data')) { Remove-Item (Join-Path $distDir 'data') -Recurse -Force -ErrorAction SilentlyContinue }

$profilesDir = Join-Path $Target 'data\profiles'
$dataBackupDir = Join-Path $Target 'data\backups'
$snapshotDir = $null
$profilesBefore = @{}
if (Test-Path $profilesDir) {
    Get-ChildItem $profilesDir -Filter '*.bin' -File | ForEach-Object { $profilesBefore[$_.Name] = (Get-FileHash $_.FullName -Algorithm SHA256).Hash }
    if ($profilesBefore.Count -gt 0) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $snapshotDir = Join-Path $dataBackupDir "profiles-$stamp"
        New-Item -ItemType Directory -Path $snapshotDir -Force | Out-Null
        Copy-Item (Join-Path $profilesDir '*.bin') $snapshotDir -Force
        Get-ChildItem $dataBackupDir -Directory | Sort-Object Name -Descending | Select-Object -Skip 5 | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Write-Host "==> 复制到 $Target" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $Target -Force | Out-Null

# 用户平时直接双击桌面快捷方式启动 app\ 里的程序 —— 所以每次改完都必须部署到这里（只留 bin\ 的构建产物 = 用户双击到旧版）。
# 如果用户此刻正开着 wtop 会话 / 管理器：exe/dll 被占用，Copy-Item 覆盖会失败。
# Windows 允许重命名正在使用的 exe/dll → 把被占用的旧文件改名成 *.old-<时间戳>，再放新文件；
# 正在跑的旧进程继续用改名后的旧文件（不受影响），新开的进程立刻用新版（热部署）。
$hotRenamed = @()
function Copy-DeployFile([string]$Src, [string]$Dst) {
    try {
        Copy-Item -Path $Src -Destination $Dst -Force -ErrorAction Stop
        return
    } catch {
        # 多半是被占用（being used by another process）→ 改成“先改名旧文件、再复制新文件”
    }
    if (Test-Path $Dst) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $old = $Dst + '.old-' + $stamp
        Move-Item -Path $Dst -Destination $old -Force
        $script:hotRenamed += (Split-Path $Dst -Leaf)
    }
    Copy-Item -Path $Src -Destination $Dst -Force -ErrorAction Stop
}

# 清掉上一次热部署遗留的 .old-*（现在没被占用能删就删；删不掉的忽略）
Get-ChildItem $Target -Recurse -Force -Filter '*.old-*' -ErrorAction SilentlyContinue | ForEach-Object {
    try { Remove-Item $_.FullName -Force -ErrorAction Stop } catch { }
}

Get-ChildItem $distDir -Force | Where-Object { $_.Name -ne 'data' } | ForEach-Object {
    $item = $_
    $dst = Join-Path $Target $item.Name
    if ($item.PSIsContainer) {
        foreach ($sf in (Get-ChildItem $item.FullName -Recurse -Force -File)) {
            $rel = $sf.FullName.Substring($item.FullName.Length).TrimStart('\')
            $df = Join-Path $dst $rel
            $dd = Split-Path $df -Parent
            if (-not (Test-Path $dd)) { New-Item -ItemType Directory -Path $dd -Force | Out-Null }
            Copy-DeployFile $sf.FullName $df
        }
    } else {
        Copy-DeployFile $item.FullName $dst
    }
}
if ($hotRenamed.Count -gt 0) {
    Write-Host ("==> 热部署：以下被占用的文件已改名 *.old-* 再放入新版（正在跑的旧进程不受影响；新开的进程用新版）: " + ($hotRenamed -join ', ')) -ForegroundColor Yellow
}

# dist 只是发布中转站，复制完就清掉，避免误双击到过期/中转的 exe
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force -ErrorAction SilentlyContinue }

# 复制后核对：档案文件一个都不许变（变了就用快照还原并报错）
$changedProfiles = @()
foreach ($name in $profilesBefore.Keys) {
    $f = Join-Path $profilesDir $name
    $now = if (Test-Path $f) { (Get-FileHash $f -Algorithm SHA256).Hash } else { '(missing)' }
    if ($now -ne $profilesBefore[$name]) { $changedProfiles += $name }
}
if ($changedProfiles.Count -gt 0) {
    if ($snapshotDir) { Copy-Item (Join-Path $snapshotDir '*.bin') $profilesDir -Force }
    throw "部署后发现档案被改动：$($changedProfiles -join ', ') —— 已用快照 $snapshotDir 还原，请检查 deploy.ps1！"
}

$cli = Join-Path $Target 'wtop.exe'
$gui = Join-Path $Target 'wtop-gui.exe'

# ---- 隐藏启动器 ----
# 桌面快捷方式不直接指向 wtop-gui.exe：它是未签名的自编译 exe，ShellExecute（双击/快捷方式）
# 会触发 SmartScreen「Windows 已保护你的电脑」。
# 启动器用 VBScript 经 wscript.exe 跑：wscript 是 GUI 子系统程序、没有控制台，所以双击时
# 不会像 powershell -WindowStyle Hidden 那样先闪一下控制台窗口（用户看到的“壁纸弹窗闪一下”）。
# VBScript 里用 WScript.Shell.Run 启动 wtop-gui.exe（走 CreateProcess 而非 ShellExecute，
# 不经过 SmartScreen 检查），窗口样式 1 = 正常显示。
$launcher = Join-Path $Target 'launch-gui.vbs'
$launcherBody = @'
' wt-otp launcher: starts wtop-gui.exe without any console window and without
' the "Open File - Security Warning" dialog.
' Run by the desktop shortcut via wscript.exe (GUI subsystem, no console flash).
' wtop-gui.exe is created through WMI Win32_Process.Create (CreateProcess path),
' so ShellExecute's SmartScreen / attachment warning is not involved.
Option Explicit
Dim fso, dir, exe, logDir
Set fso = CreateObject("Scripting.FileSystemObject")
dir = fso.GetParentFolderName(WScript.ScriptFullName)
exe = dir & "\wtop-gui.exe"
logDir = dir & "\data\logs"
On Error Resume Next
If Not fso.FolderExists(dir & "\data") Then fso.CreateFolder(dir & "\data")
If Not fso.FolderExists(logDir) Then fso.CreateFolder(logDir)
If Not fso.FileExists(exe) Then
  Append "ERROR", "launcher: wtop-gui.exe not found: " & exe
  WScript.Quit 1
End If

Dim svc, proc, pid, ret, e1, r1
Set svc = GetObject("winmgmts:{impersonationLevel=impersonate}!\\.\root\cimv2")
Set proc = svc.Get("Win32_Process")
ret = proc.Create(exe, dir, Null, pid)
e1 = Err.Number
r1 = ret
Err.Clear
If e1 = 0 And r1 = 0 Then
  Append "INFO ", "launcher: started wtop-gui.exe via Win32_Process.Create pid=" & pid
  WScript.Quit 0
End If

' WMI failed -> fallback to Shell.Run (may show the security warning, but still starts).
Dim sh
Set sh = CreateObject("WScript.Shell")
sh.CurrentDirectory = dir
sh.Run """" & exe & """", 1, False
If Err.Number <> 0 Then
  Append "ERROR", "launcher: start failed; wmi ret=" & r1 & " err=" & e1 & "; shell.Run err=" & Err.Number & " " & Err.Description
  WScript.Quit 2
End If
Append "WARN ", "launcher: started wtop-gui.exe via Shell.Run fallback (wmi ret=" & r1 & " err=" & e1 & ")"
WScript.Quit 0

Sub Append(level, msg)
  On Error Resume Next
  Dim f, ts
  ts = Year(Now) & "-" & Right("0" & Month(Now), 2) & "-" & Right("0" & Day(Now), 2) & " " & Right("0" & Hour(Now), 2) & ":" & Right("0" & Minute(Now), 2) & ":" & Right("0" & Second(Now), 2)
  Set f = fso.OpenTextFile(logDir & "\launcher.log", 8, True)
  f.WriteLine ts & " [" & level & "] " & msg
  f.Close
End Sub
'@
Set-Content -Path $launcher -Value $launcherBody -Encoding ascii

# 旧的 PowerShell 启动器（会闪控制台窗口）不再被快捷方式使用；保留一份给手动/排障用。
$legacyLauncher = Join-Path $Target 'launch-gui.ps1'
$legacyBody = @'
# Legacy PowerShell launcher (kept for manual use). The desktop shortcut now uses
# launch-gui.vbs via wscript.exe so no console window flashes.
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
Set-Content -Path $legacyLauncher -Value $legacyBody -Encoding ascii

# ---- 桌面快捷方式：每次部署都刷新 ----
$desktop = [Environment]::GetFolderPath('Desktop')
$lnkLauncher = Join-Path $desktop 'wt-otp.lnk'
$lnkFolder = Join-Path $desktop 'wt-otp 所在文件夹.lnk'
$wscript = Join-Path $env:SystemRoot 'System32\wscript.exe'
try {
    $ws = New-Object -ComObject WScript.Shell

    $s1 = $ws.CreateShortcut($lnkLauncher)
    $s1.TargetPath = $wscript
    $s1.Arguments = "`"$launcher`""
    $s1.WorkingDirectory = $Target
    $s1.IconLocation = "$gui,0"
    $s1.WindowStyle = 1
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

# ---- 部署日志（logs\deploy.log） ----
try {
    $logDir = Join-Path $Target 'data\logs'
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    $backupName = if ($snapshotDir) { Split-Path $snapshotDir -Leaf } else { '-' }
    Add-Content -Path (Join-Path $logDir 'deploy.log') -Encoding UTF8 -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [INFO ] deploy ok: target=$Target profiles=$($profilesBefore.Count) untouched=True backup=$backupName"
} catch { }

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
