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
    [string]$Configuration = 'Release',
    # 以下三个只给自动化测试用（见 tests\deploy-regression.ps1）；正常运行不传：
    [switch]$NoShortcut,               # 不刷新桌面快捷方式（测试用临时 Target 时避免改到用户桌面）
    [scriptblock]$AfterSnapshotHook,   # 快照之后、复制之前执行（模拟“部署期间用户保存了档案”）
    [string]$TestFailAfterRename = '', # 把指定名字的旧文件改名后，模拟“复制新文件失败”（验证回滚）
    [switch]$TestFailRollback          # 模拟“回滚恢复失败”（验证：不删恢复备份、不写 rolled back）
)

$ErrorActionPreference = 'Stop'
$projectDir = $PSScriptRoot
$distDir = Join-Path $projectDir 'dist'
$dataDir = Join-Path $Target 'data'   # 数据目录跟程序走（app\data）：CLI/管理器/插件宿主都读写这里

# 如果存在上次“回滚不完整”留下的恢复备份（.deploy-prev-*）→ 先停下（连编译都不必做）：
# 那里是还没恢复的旧文件，继续部署会清掉 *.old-* 等现场。请人工恢复并删除该目录后再部署。
$stalePrev = @(Get-ChildItem $Target -Force -Directory -Filter '.deploy-prev-*' -ErrorAction SilentlyContinue)
if ($stalePrev.Count -gt 0) {
    throw "发现未清理的恢复备份（上次回滚不完整？）：$($stalePrev.FullName -join ', ') —— 其中是部署前的旧文件；请人工恢复并删除该目录后再部署"
}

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

# 测试钩子（只有测试传了参数才生效；正常运行不受影响）：
#   -AfterSnapshotHook：快照之后、复制之前执行（模拟“部署期间用户在管理器里保存了档案”）
#   -TestFailAfterRename：把某个被占用的旧文件改名后，模拟“复制新文件失败”（验证回滚）
if ($AfterSnapshotHook) { & $AfterSnapshotHook $Target }

# 用户平时直接双击桌面快捷方式启动 app\ 里的程序 —— 所以每次改完都必须部署到这里（只留 bin\ 的构建产物 = 用户双击到旧版）。
# 若用户此刻正开着 wtop 会话 / 管理器：exe/dll 被占用，Copy-Item 覆盖会失败 → 热部署（逐文件替换）。
# 热部署要保证「要么整批换成功、要么整批回到原样」：
#   · 只有“共享冲突/被占用”（ERROR_SHARING_VIOLATION 0x80070020 / ERROR_LOCK_VIOLATION 0x80070021，
#     或消息里 being used by another process）才走“改名旧文件→放新文件”；磁盘满、权限、源文件读不到等其它错误
#     立刻失败并整批回滚（不再一律改名重试）；
#   · 每个文件替换前先备份旧文件到 .deploy-prev-<stamp>\（被占用文件改名成 *.old-<stamp>；失败时改回来，
#     其它已替换的文件用备份拷回去）；
#   · 任何一步失败 → 逆序回滚：新文件删掉 / 旧文件改名回来 / 备份拷回 → 原版本仍可启动；
#   · 全部成功 → 删备份目录；*.old-*（旧进程还在用的改名文件）留到下次部署清理。
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$hotRenamed = New-Object System.Collections.Generic.List[string]
$deployBackup = Join-Path $Target ('.deploy-prev-' + $stamp)
$replaced = New-Object System.Collections.Generic.List[object]

function Test-LockedError([System.Management.Automation.ErrorRecord]$ErrRecord) {
    $e = $ErrRecord.Exception
    while ($e -and -not ($e -is [System.IO.IOException])) { $e = $e.InnerException }
    if ($null -eq $e) { return $false }
    if ($e.HResult -eq -2147024864 -or $e.HResult -eq -2147024863) { return $true }   # 0x80070020 / 0x80070021
    return ($e.Message -match 'being used by another process|used by another process|正由另一进程使用|正在使用')
}

function Restore-PreviousVersion {
    # 返回“没能恢复”的目标文件列表（空 = 回滚完整成功）。
    # 某个文件恢复失败时不能假装回滚成功：调用方据此保留 .deploy-prev-* 恢复备份、不写 “rolled back”。
    $failed = New-Object System.Collections.Generic.List[string]
    for ($i = $replaced.Count - 1; $i -ge 0; $i--) {
        $r = $replaced[$i]
        try {
            if ($TestFailRollback) { throw [System.IO.IOException]::new("simulated rollback failure (test hook): $($r.Dst)") }
            if ($r.OldPath -and (Test-Path -LiteralPath $r.OldPath)) {
                if (Test-Path -LiteralPath $r.Dst) { Remove-Item -LiteralPath $r.Dst -Force -ErrorAction SilentlyContinue }
                Move-Item -LiteralPath $r.OldPath -Destination $r.Dst -Force
            } elseif ($r.Backup -and (Test-Path -LiteralPath $r.Backup)) {
                Copy-Item -LiteralPath $r.Backup -Destination $r.Dst -Force
            } elseif (-not $r.HadOld) {
                Remove-Item -LiteralPath $r.Dst -Force -ErrorAction SilentlyContinue
            }
        } catch {
            $failed.Add($r.Dst)
            Write-Host "  [rollback] 恢复失败 $($r.Dst): $($_.Exception.Message)" -ForegroundColor Red
        }
    }
    $replaced.Clear()
    return $failed
}

function Install-DeployFile([string]$Src, [string]$Dst) {
    $hadOld = Test-Path -LiteralPath $Dst
    $backup = $null
    if ($hadOld) {
        $rel = $Dst.Substring($Target.Length).TrimStart('\')
        $backup = Join-Path $deployBackup $rel
        $bd = Split-Path $backup -Parent
        if (-not (Test-Path -LiteralPath $bd)) { New-Item -ItemType Directory -Path $bd -Force | Out-Null }
        Copy-Item -LiteralPath $Dst -Destination $backup -Force
    }
    $entry = [pscustomobject]@{ Dst = $Dst; HadOld = $hadOld; Backup = $backup; OldPath = $null }
    $replaced.Add($entry)   # 先登记：就算这次 Copy 写到一半失败，回滚时也能用备份恢复

    try {
        Copy-Item -LiteralPath $Src -Destination $Dst -Force -ErrorAction Stop
        return
    } catch {
        if (-not (Test-LockedError $_)) { throw }   # 非“被占用”→ 直接失败 → 外层整批回滚
    }

    if (-not $hadOld) { throw "目标文件被占用但不存在旧文件：$Dst" }
    $oldPath = $Dst + '.old-' + $stamp
    Move-Item -LiteralPath $Dst -Destination $oldPath -Force
    $entry.OldPath = $oldPath
    $hotRenamed.Add((Split-Path $Dst -Leaf)) | Out-Null
    if ($TestFailAfterRename -ne '' -and (Split-Path $Dst -Leaf) -eq $TestFailAfterRename) {
        throw [System.IO.IOException]::new("simulated copy failure after rename: $TestFailAfterRename (test hook)")
    }
    Copy-Item -LiteralPath $Src -Destination $Dst -Force -ErrorAction Stop
}

$keepBackup = $false
try {
    # 清掉上一次热部署遗留的 *.old-*（现在没被占用能删就删；删不掉的忽略）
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
                if (-not (Test-Path -LiteralPath $dd)) { New-Item -ItemType Directory -Path $dd -Force | Out-Null }
                Install-DeployFile $sf.FullName $df
            }
        } else {
            Install-DeployFile $item.FullName $dst
        }
    }
}
catch {
    $deployError = $_.Exception.Message
    Write-Host "==> 部署失败，正在回滚到部署前版本：$deployError" -ForegroundColor Red
    $rollbackFailures = @(Restore-PreviousVersion)
    $logDir = Join-Path $Target 'data\logs'
    try { New-Item -ItemType Directory -Path $logDir -Force | Out-Null } catch { }
    if ($rollbackFailures.Count -eq 0) {
        Write-Host "==> 回滚完成：已恢复部署前版本（临时备份已删除）。" -ForegroundColor Yellow
        try { Add-Content -Path (Join-Path $logDir 'deploy.log') -Encoding UTF8 -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [ERROR] deploy FAILED (rolled back): $deployError" } catch { }
    } else {
        # 回滚不完整：绝不能删恢复备份，也不能写“已回滚”。
        $keepBackup = $true
        $failList = $rollbackFailures -join ', '
        Write-Host "==> 回滚不完整：$($rollbackFailures.Count) 个文件没能恢复 → $failList" -ForegroundColor Red
        Write-Host "    恢复备份已保留（未删除）：$deployBackup" -ForegroundColor Red
        Write-Host "    说明：*.old-* 是改名前的旧文件；.deploy-prev-* 里是替换前的旧文件副本。恢复后请手动删除 .deploy-prev-* 再部署。" -ForegroundColor Yellow
        try { Add-Content -Path (Join-Path $logDir 'deploy.log') -Encoding UTF8 -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [ERROR] deploy FAILED (rollback INCOMPLETE; backup kept at $deployBackup; failed=[$failList]): $deployError" } catch { }
    }
    throw
}
finally {
    if (-not $keepBackup -and (Test-Path -LiteralPath $deployBackup)) { Remove-Item -LiteralPath $deployBackup -Recurse -Force -ErrorAction SilentlyContinue }
}
if ($hotRenamed.Count -gt 0) {
    Write-Host ("==> 热部署：以下被占用的文件已改名 *.old-* 再放入新版（正在跑的旧进程不受影响；新开的进程用新版）: " + ($hotRenamed -join ', ')) -ForegroundColor Yellow
}

# dist 只是发布中转站，复制完就清掉，避免误双击到过期/中转的 exe
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force -ErrorAction SilentlyContinue }

# ---- 复制后核对：部署只动程序文件，绝不自动回滚用户数据 ----
# 热部署允许管理器/会话开着 → 部署期间用户可能正好在管理器里保存了档案（密码/种子变了，或新建了档案）。
# 这是合法的新数据：绝不能用旧快照覆盖回去（旧逻辑会误判成“部署破坏了数据”然后整份快照还原 → 丢用户修改）。
# 这里只报告差异（快照仍留在 data\backups 供人工排查）；不回滚、不报错。
$changedProfiles = @()
foreach ($name in $profilesBefore.Keys) {
    $f = Join-Path $profilesDir $name
    $now = if (Test-Path -LiteralPath $f) { (Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash } else { '(missing)' }
    if ($now -ne $profilesBefore[$name]) { $changedProfiles += $name }
}
$addedProfiles = @()
if (Test-Path -LiteralPath $profilesDir) {
    $addedProfiles = @(Get-ChildItem -LiteralPath $profilesDir -Filter '*.bin' -File | Where-Object { -not $profilesBefore.ContainsKey($_.Name) } | ForEach-Object { $_.Name })
}
$profilesUntouched = ($changedProfiles.Count -eq 0 -and $addedProfiles.Count -eq 0)
if (-not $profilesUntouched) {
    Write-Host ("==> 注意：部署期间档案有变化（多半是你在管理器里保存了；已保留新内容，未回滚）: 改动=[{0}] 新增=[{1}]" -f ($changedProfiles -join ', '), ($addedProfiles -join ', ')) -ForegroundColor Yellow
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
if ($NoShortcut) {
    Write-Host "==> -NoShortcut：跳过桌面快捷方式刷新（测试用）" -ForegroundColor Yellow
} else {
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
}

# ---- 部署日志（logs\deploy.log） ----
try {
    $logDir = Join-Path $Target 'data\logs'
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    $backupName = if ($snapshotDir) { Split-Path $snapshotDir -Leaf } else { '-' }
    $untouchedText = if ($profilesUntouched) { 'True' } else { 'False' }
    Add-Content -Path (Join-Path $logDir 'deploy.log') -Encoding UTF8 -Value "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [INFO ] deploy ok: target=$Target profiles=$($profilesBefore.Count) untouched=$untouchedText backup=$backupName changed=[$($changedProfiles -join ',')] added=[$($addedProfiles -join ',')]"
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
