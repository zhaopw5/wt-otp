#Requires -Version 7.0
<#
.SYNOPSIS
    发布 wt-otp（命令行 wtop.exe + 图形界面 wtop-gui.exe），并刷新桌面快捷方式。

.DESCRIPTION
    源码真相永远是 C:\Users\zpw\Desktop\myApps\wt-otp。
    本脚本只做「从项目目录复制到部署目录」，不要在部署目录里直接改代码。
    默认部署到项目下的 app\，这样软件本体也在 myApps\wt-otp 里，方便回顾。
    每次部署都会创建一个「所在文件夹」快捷方式：双击即用资源管理器打开软件目录。

    部署（含热部署）的恢复机制：
      · 在改动任何一个目标文件之前，先在 <Target>\.deploy-recovery-<stamp>\ 写持久化恢复记录
        manifest.json（逐文件：相对路径 / 部署前是否存在 / 备份位置 / 热替换旧文件位置 /
        action=restore|delete / state=pending|applied|restored|failed / lastError），并把旧文件备份到
        该目录的 files\ 下。写清单是「先写 .tmp 再改名」，不会留下半写入的清单。
      · 部署失败 → 按记录逐项回滚（把 .old 改回 / 拷回备份 / 删掉本次新增的文件）；任何一项没完成
        → 整体算「回滚不完整」：保留恢复记录与材料、deploy.log 记 rollback INCOMPLETE（不会写 rolled back）。
      · 回滚不完整时用 `.\deploy.ps1 -Recover` 重试恢复（只重试恢复，不编译/不复制/不刷新快捷方式；
        幂等，可重复执行）；完整恢复后才删除恢复记录与备份。
      · 若存在未清理的恢复记录，部署会拒绝开始（避免清掉恢复现场）—— 先 -Recover。
      · 部署成功 → 删除恢复记录与备份。

.PARAMETER Target
    部署目标目录，默认 myApps\wt-otp\app

.PARAMETER Recover
    显式恢复入口：重试上一次「回滚不完整」留下的恢复记录。不开始新部署。

.PARAMETER RecoveryDir
    配合 -Recover：指定要恢复的 .deploy-recovery-* 目录（默认自动找 Target 下唯一的那个）。

.EXAMPLE
    .\deploy.ps1
    .\deploy.ps1 -Recover
    .\deploy.ps1 -Target "D:\tools\wt-otp"
#>
param(
    [string]$Target = (Join-Path $PSScriptRoot 'app'),
    [string]$Configuration = 'Release',
    [switch]$Recover,                  # 显式恢复入口：只重试恢复，不开始新部署
    [string]$RecoveryDir = '',         # 配合 -Recover：指定 .deploy-recovery-* 目录
    # 以下只给自动化测试用（见 tests\deploy-regression.ps1）；正常运行不传：
    [switch]$NoShortcut,               # 不刷新桌面快捷方式（测试用临时 Target 时避免改到用户桌面）
    [scriptblock]$AfterSnapshotHook,   # 快照之后、复制之前执行（模拟“部署期间用户保存了档案”）
    [string]$TestFailAfterRename = '', # 把指定名字的旧文件改名后，模拟“复制新文件失败”（验证热替换回滚）
    [string]$TestFailOnFile = '',      # 安装到指定相对路径前模拟失败（不必锁文件；验证整批回滚）
    [switch]$TestFailRollback,         # 模拟“回滚恢复失败”（验证：不删恢复记录、不写 rolled back）
    [scriptblock]$AfterFileHook        # 每装好一个文件后调用（传相对路径）—— 测试用来在确定时点锁住新文件
)

$ErrorActionPreference = 'Stop'
$projectDir = $PSScriptRoot
$distDir = Join-Path $projectDir 'dist'
$dataDir = Join-Path $Target 'data'   # 数据目录跟程序走（app\data）：CLI/管理器/插件宿主都读写这里
$targetFull = [System.IO.Path]::GetFullPath($Target).TrimEnd('\')
$recoveryPrefix = '.deploy-recovery-'
$manifestName = 'manifest.json'

# ===================== 恢复记录 / 回滚（部署失败回退 与 -Recover 入口共用） =====================

function Resolve-SafePath([string]$Base, [string]$Rel) {
    # 把相对路径限制在 Base 内：不接受绝对路径、盘符/ADS、.. 越界。
    if ([string]::IsNullOrWhiteSpace($Rel)) { throw "恢复记录里有空路径" }
    if ($Rel.Contains(':')) { throw "恢复记录里的路径不允许带盘符/冒号：$Rel" }
    if ([System.IO.Path]::IsPathRooted($Rel)) { throw "恢复记录里不允许绝对路径：$Rel" }
    $full = [System.IO.Path]::GetFullPath((Join-Path $Base $Rel))
    $baseFull = [System.IO.Path]::GetFullPath($Base).TrimEnd('\') + '\'
    if (-not $full.StartsWith($baseFull, [System.StringComparison]::OrdinalIgnoreCase)) { throw "恢复记录里的路径越界（不在 $Base 内）：$Rel" }
    return $full
}

function Read-RecoveryManifest([string]$Dir) {
    $mp = Join-Path $Dir $manifestName
    if (-not (Test-Path -LiteralPath $mp -PathType Leaf)) { throw "恢复记录缺少 $manifestName：$Dir" }
    $raw = Get-Content -LiteralPath $mp -Raw -Encoding UTF8
    try { $m = $raw | ConvertFrom-Json -ErrorAction Stop } catch { throw "恢复记录 JSON 解析失败（$mp）：$($_.Exception.Message)" }
    if ($null -eq $m -or $m.schemaVersion -ne 1) { throw "恢复记录版本不支持（需要 schemaVersion=1）：$mp" }
    if ($null -eq $m.items) { throw "恢复记录缺少 items：$mp" }
    $items = @($m.items)
    foreach ($it in $items) {
        if ($null -eq $it) { throw "恢复记录 items 里有 null 项：$mp" }
        $rel = [string]$it.rel
        $action = [string]$it.action
        if ([string]::IsNullOrWhiteSpace($rel)) { throw "恢复记录有缺 rel 的项：$mp" }
        if ($action -ne 'restore' -and $action -ne 'delete') { throw "恢复记录有无效 action（应为 restore/delete）：$rel" }
        if ($it.existed -isnot [bool]) { throw "恢复记录有无效 existed（应为 true/false）：$rel" }
        $null = Resolve-SafePath $Target $rel
        $oldPath = [string]$it.oldPath
        if ($oldPath -ne '') { $null = Resolve-SafePath $Target $oldPath }
        $backup = [string]$it.backup
        if ($backup -ne '') { $null = Resolve-SafePath $Dir $backup }
        if ($action -eq 'restore' -and $it.existed -ne $true) { throw "恢复记录不一致：action=restore 但 existed=false：$rel" }
        if ($action -eq 'delete' -and $it.existed -ne $false) { throw "恢复记录不一致：action=delete 但 existed=true：$rel" }
    }
    return $m
}

function Save-RecoveryManifest([string]$Dir, $Manifest) {
    # 原子写：先写 manifest.json.tmp，再改名覆盖 —— 不会留下半写入的 manifest.json。
    $mp = Join-Path $Dir $manifestName
    $tmp = $mp + '.tmp'
    $json = $Manifest | ConvertTo-Json -Depth 8
    Set-Content -LiteralPath $tmp -Value $json -Encoding UTF8
    Move-Item -LiteralPath $tmp -Destination $mp -Force
}

function Get-RecoveryDirs {
    return @(Get-ChildItem -LiteralPath $Target -Force -Directory -Filter ($recoveryPrefix + '*') -ErrorAction SilentlyContinue | Sort-Object Name)
}

function Invoke-DeployRecovery {
    # 按持久化恢复记录逐项回滚。返回 @{ Ok; Total; Restored; Failed = [字符串列表] }。
    # 幂等：state=restored 的项跳过；失败项 state=failed + lastError 保留；所有项完成才删除恢复目录。
    param([string]$Dir, $Manifest)
    $items = @($Manifest.items)
    $failed = New-Object System.Collections.Generic.List[string]
    for ($i = $items.Count - 1; $i -ge 0; $i--) {
        $it = $items[$i]
        if ($it.state -eq 'restored') { continue }
        $rel = [string]$it.rel
        try {
            if ($TestFailRollback) { throw [System.IO.IOException]::new("simulated rollback failure (test hook): $rel") }
            $dst = Resolve-SafePath $Target $rel
            if ($it.action -eq 'delete') {
                # 本次部署新增的文件 → 回滚要删掉它。删不掉必须抛（不能 SilentlyContinue 假装成功）；
                # 删完再确认一次文件确实不存在；本来就不存在 = 已撤销完成，不算失败。
                if (Test-Path -LiteralPath $dst) {
                    Remove-Item -LiteralPath $dst -Force -ErrorAction Stop
                    if (Test-Path -LiteralPath $dst) { throw "删除后文件仍然存在：$rel" }
                }
            } else {
                # 部署前就存在的文件 → 恢复旧文件：优先把热替换时改名的 .old 改回来，否则用备份拷回。
                # 旧文件和备份都不可用 → 不能跳过当成功，抛错记失败。
                $restored = $false
                $oldPath = [string]$it.oldPath
                if ($oldPath -ne '') {
                    $oldFull = Resolve-SafePath $Target $oldPath
                    if (Test-Path -LiteralPath $oldFull) {
                        if (Test-Path -LiteralPath $dst) { Remove-Item -LiteralPath $dst -Force -ErrorAction Stop }
                        Move-Item -LiteralPath $oldFull -Destination $dst -Force -ErrorAction Stop
                        $restored = $true
                    }
                }
                if (-not $restored) {
                    $backup = [string]$it.backup
                    if ($backup -ne '') {
                        $backupFull = Resolve-SafePath $Dir $backup
                        if (Test-Path -LiteralPath $backupFull) {
                            Copy-Item -LiteralPath $backupFull -Destination $dst -Force -ErrorAction Stop
                            $restored = $true
                        }
                    }
                }
                if (-not $restored) { throw "旧文件不可用：既没有可改回的 .old 文件，也没有备份（$rel）" }
            }
            $it.state = 'restored'
            $it.lastError = ''
        } catch {
            $it.state = 'failed'
            $it.lastError = $_.Exception.Message
            $failed.Add($rel)
            Write-Host "  [rollback] 恢复失败 $rel : $($_.Exception.Message)" -ForegroundColor Red
        }
        try { Save-RecoveryManifest $Dir $Manifest } catch { }
    }

    if ($failed.Count -eq 0) {
        $Manifest.step = 'rolled-back'
        try { Save-RecoveryManifest $Dir $Manifest } catch { }
        Remove-Item -LiteralPath $Dir -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        $Manifest.step = 'recovery-incomplete'
        try { Save-RecoveryManifest $Dir $Manifest } catch { }
    }
    return [pscustomobject]@{
        Ok = ($failed.Count -eq 0)
        Total = $items.Count
        Restored = @($items | Where-Object { $_.state -eq 'restored' }).Count
        Failed = @($failed)
    }
}

function Add-DeployLog([string]$Text) {
    try {
        $logDir = Join-Path $Target 'data\logs'
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
        Add-Content -Path (Join-Path $logDir 'deploy.log') -Encoding UTF8 -Value $Text
    } catch { }
}

function Invoke-RecoverEntry {
    # -Recover：只重试恢复；不编译、不复制、不刷新快捷方式。
    $dirs = @()
    if ($RecoveryDir -ne '') {
        $cand = if ([System.IO.Path]::IsPathRooted($RecoveryDir)) { $RecoveryDir } else { Join-Path $Target $RecoveryDir }
        if (-not (Test-Path -LiteralPath $cand -PathType Container)) { Write-Host "找不到恢复目录：$cand" -ForegroundColor Red; return 2 }
        $dirs = @(Get-Item -LiteralPath $cand)
    } else {
        $dirs = @(Get-RecoveryDirs)
    }
    if ($dirs.Count -eq 0) {
        Write-Host "==> 没有需要恢复的记录：$Target 下没有 $recoveryPrefix*（无需操作，未做任何改动）。" -ForegroundColor Green
        return 0
    }
    if ($dirs.Count -gt 1) {
        Write-Host "发现多个恢复记录，请用 -RecoveryDir 指定其中一个：" -ForegroundColor Yellow
        $dirs | ForEach-Object { Write-Host "  $($_.FullName)" }
        return 2
    }
    $dir = $dirs[0].FullName
    try {
        $manifest = Read-RecoveryManifest $dir
    } catch {
        Write-Host "==> 恢复记录损坏/无效：$($_.Exception.Message)" -ForegroundColor Red
        Write-Host "    现场未改动，恢复记录与材料保留在：$dir" -ForegroundColor Yellow
        return 2
    }
    $mTarget = $null
    try { $mTarget = [System.IO.Path]::GetFullPath([string]$manifest.target).TrimEnd('\') } catch { $mTarget = $null }
    if ($mTarget -ne $targetFull) {
        Write-Host "==> 恢复记录里的 target 与当前 -Target 不一致：" -ForegroundColor Red
        Write-Host "    记录：$($manifest.target)" -ForegroundColor Yellow
        Write-Host "    当前：$Target" -ForegroundColor Yellow
        Write-Host "    请用 -Target 指定记录对应的目录（或 -RecoveryDir 指定恢复目录）。" -ForegroundColor Yellow
        return 2
    }
    Write-Host "==> 重试恢复：$dir" -ForegroundColor Cyan
    $res = Invoke-DeployRecovery $dir $manifest
    if ($res.Ok) {
        Write-Host "==> 恢复完成：已回滚到部署前版本（恢复记录与备份已清理）。" -ForegroundColor Green
        Add-DeployLog "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [INFO ] deploy recovery ok: target=$Target recoveryDir=$dir restored=$($res.Restored)/$($res.Total)"
        return 0
    }
    Write-Host "==> 恢复仍不完整：$($res.Failed.Count) 项失败 → $($res.Failed -join ', ')" -ForegroundColor Red
    Write-Host "    恢复记录与材料已保留：$dir" -ForegroundColor Yellow
    Write-Host "    处理掉占用/权限问题后重试：.\deploy.ps1 -Recover" -ForegroundColor Yellow
    Add-DeployLog "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [ERROR] deploy recovery INCOMPLETE: target=$Target recoveryDir=$dir failed=[$($res.Failed -join ',')]"
    return 1
}

if ($Recover) { exit (Invoke-RecoverEntry) }

# 若存在未完成的恢复记录 → 拒绝开始新部署（别清掉恢复现场）。先 -Recover 完成恢复。
$staleRecovery = Get-RecoveryDirs
if ($staleRecovery.Count -gt 0) {
    throw "发现上次未完成的恢复记录：$($staleRecovery.FullName -join ', ')。请先运行 .\deploy.ps1 -Recover 完成恢复（或人工处理）后再部署。"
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
#       ③ 复制前给档案做快照（app\data\backups，留最近 5 份，只作人工备查）；
#       ④ 复制后的核对只“报告差异”，不覆盖、不回滚：部署只动程序文件；部署期间（热部署时）用户
#          可能在管理器里保存了档案，那是合法新数据 —— 旧版本曾“变了就还原并报错”，会丢用户修改，已删除。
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
#   -TestFailAfterRename：把某个被占用的旧文件改名后，模拟“复制新文件失败”（验证热替换回滚）
#   -TestFailOnFile：安装到某文件前模拟失败（验证整批回滚；不必锁文件）
#   -TestFailRollback：模拟“回滚恢复失败”
#   -AfterFileHook：每装好一个文件后回调（测试在确定时点锁住新文件，制造真实的删除失败）
if ($AfterSnapshotHook) { & $AfterSnapshotHook $Target }

# 用户平时直接双击桌面快捷方式启动 app\ 里的程序 —— 所以每次改完都必须部署到这里（只留 bin\ 的构建产物 = 用户双击到旧版）。
# 若用户此刻正开着 wtop 会话 / 管理器：exe/dll 被占用，Copy-Item 覆盖会失败 → 热部署（逐文件替换）。
#   · 只有“共享冲突/被占用”（ERROR_SHARING_VIOLATION 0x80070020 / ERROR_LOCK_VIOLATION 0x80070021，
#     或消息里 being used by another process）才走“改名旧文件→放新文件”；磁盘满、权限、源文件读不到等其它错误
#     立刻失败并整批回滚（不再一律改名重试）。
#   · 每个文件在改动前：先备份旧文件到恢复目录 files\、在 manifest.json 里登记，再动手；
#     热替换时旧文件改名成 *.old-<stamp>，其相对路径记在 item.oldPath。
#   · 任何一步失败 → 按恢复记录逆序回滚；全部完成才写 rolled back 并清理恢复记录；
#     有失败项 → 保留恢复记录/材料，写 rollback INCOMPLETE，用 -Recover 重试。
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$hotRenamed = New-Object System.Collections.Generic.List[string]
$recoveryDir = Join-Path $Target ($recoveryPrefix + $stamp)
$manifest = [pscustomobject]@{
    schemaVersion = 1
    createdAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    target = $targetFull
    step = 'copying'
    items = @()
}
New-Item -ItemType Directory -Path $recoveryDir -Force | Out-Null
Save-RecoveryManifest $recoveryDir $manifest

function Test-LockedError([System.Management.Automation.ErrorRecord]$ErrRecord) {
    $e = $ErrRecord.Exception
    while ($e -and -not ($e -is [System.IO.IOException])) { $e = $e.InnerException }
    if ($null -eq $e) { return $false }
    if ($e.HResult -eq -2147024864 -or $e.HResult -eq -2147024863) { return $true }   # 0x80070020 / 0x80070021
    return ($e.Message -match 'being used by another process|used by another process|正由另一进程使用|正在使用')
}

function Install-DeployFile([string]$Src, [string]$Rel) {
    $dst = Resolve-SafePath $Target $Rel
    $hadOld = Test-Path -LiteralPath $dst
    $backupRel = ''
    if ($hadOld) {
        $backupRel = 'files\' + $Rel
        $backupFull = Resolve-SafePath $recoveryDir $backupRel
        $bd = Split-Path $backupFull -Parent
        if (-not (Test-Path -LiteralPath $bd)) { New-Item -ItemType Directory -Path $bd -Force | Out-Null }
        Copy-Item -LiteralPath $dst -Destination $backupFull -Force -ErrorAction Stop   # 备份不了 → 抛 → 回滚前面
    }
    $item = [pscustomobject]@{
        rel = $Rel
        existed = $hadOld
        backup = $backupRel
        oldPath = ''
        action = if ($hadOld) { 'restore' } else { 'delete' }
        state = 'pending'
        lastError = ''
    }
    $manifest.items = @($manifest.items) + $item
    Save-RecoveryManifest $recoveryDir $manifest   # 先落记录（备份 + 清单），再动目标文件

    if ($TestFailOnFile -ne '' -and $Rel -eq $TestFailOnFile) {
        throw [System.IO.IOException]::new("simulated failure before installing $Rel (test hook)")
    }

    $done = $false
    try {
        Copy-Item -LiteralPath $Src -Destination $dst -Force -ErrorAction Stop
        $done = $true
    } catch {
        if (-not (Test-LockedError $_)) { throw }   # 非“被占用”→ 直接失败 → 外层整批回滚
    }
    if (-not $done) {
        if (-not $hadOld) { throw "目标文件被占用但不存在旧文件：$dst" }
        $oldRel = $Rel + '.old-' + $stamp
        $oldFull = Resolve-SafePath $Target $oldRel
        Move-Item -LiteralPath $dst -Destination $oldFull -Force -ErrorAction Stop
        $item.oldPath = $oldRel
        $hotRenamed.Add((Split-Path $Rel -Leaf)) | Out-Null
        Save-RecoveryManifest $recoveryDir $manifest
        if ($TestFailAfterRename -ne '' -and (Split-Path $Rel -Leaf) -eq $TestFailAfterRename) {
            throw [System.IO.IOException]::new("simulated copy failure after rename: $TestFailAfterRename (test hook)")
        }
        Copy-Item -LiteralPath $Src -Destination $dst -Force -ErrorAction Stop
    }
    $item.state = 'applied'
    Save-RecoveryManifest $recoveryDir $manifest
    if ($AfterFileHook) { & $AfterFileHook $Rel }
}

try {
    # 清掉上一次成功热部署遗留的 *.old-*（现在没被占用能删就删；删不掉的忽略）
    Get-ChildItem $Target -Recurse -Force -Filter '*.old-*' -ErrorAction SilentlyContinue | ForEach-Object {
        try { Remove-Item $_.FullName -Force -ErrorAction Stop } catch { }
    }

    Get-ChildItem $distDir -Force | Where-Object { $_.Name -ne 'data' } | ForEach-Object {
        $item = $_
        if ($item.PSIsContainer) {
            foreach ($sf in (Get-ChildItem $item.FullName -Recurse -Force -File)) {
                $rel = $item.Name + '\' + $sf.FullName.Substring($item.FullName.Length).TrimStart('\')
                $dd = Split-Path (Join-Path $Target $rel) -Parent
                if (-not (Test-Path -LiteralPath $dd)) { New-Item -ItemType Directory -Path $dd -Force | Out-Null }
                Install-DeployFile $sf.FullName $rel
            }
        } else {
            Install-DeployFile $item.FullName $item.Name
        }
    }
}
catch {
    $deployError = $_.Exception.Message
    Write-Host "==> 部署失败，正在回滚到部署前版本：$deployError" -ForegroundColor Red
    try {
        $res = Invoke-DeployRecovery $recoveryDir $manifest
    } catch {
        $res = [pscustomobject]@{ Ok = $false; Total = @($manifest.items).Count; Restored = 0; Failed = @("恢复过程本身出错: $($_.Exception.Message)") }
    }
    if ($res.Ok) {
        Write-Host "==> 回滚完成：已恢复部署前版本（恢复记录与备份已清理）。" -ForegroundColor Yellow
        Add-DeployLog "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [ERROR] deploy FAILED (rolled back): $deployError"
    } else {
        $failList = @($res.Failed) -join ', '
        Write-Host "==> 回滚不完整：$($res.Failed.Count) 项没能恢复 → $failList" -ForegroundColor Red
        Write-Host "    恢复记录与材料已保留（未删除）：$recoveryDir" -ForegroundColor Red
        Write-Host "    处理掉占用/权限问题后重试恢复（只重试恢复，不开始新部署）：" -ForegroundColor Yellow
        Write-Host "      .\deploy.ps1 -Recover" -ForegroundColor Yellow
        Add-DeployLog "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') [ERROR] deploy FAILED (rollback INCOMPLETE; recovery record kept at $recoveryDir; failed=[$failList]): $deployError"
    }
    throw
}

# 部署成功 → 恢复记录/备份不再需要，清掉
try { Remove-Item -LiteralPath $recoveryDir -Recurse -Force -ErrorAction SilentlyContinue } catch { }
if ($hotRenamed.Count -gt 0) {
    Write-Host ("==> 热部署：以下被占用的文件已改名 *.old-* 再放入新版（正在跑的旧进程不受影响；新开的进程用新版）: " + ($hotRenamed -join ', ')) -ForegroundColor Yellow
}

# dist 只是发布中转站，复制完就清掉，避免误双击到过期/中转的 exe
if (Test-Path $distDir) { Remove-Item $distDir -Recurse -Force -ErrorAction SilentlyContinue }

# ---- 复制后核对：部署只动程序文件，绝不自动回滚用户数据（只报告差异）----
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
    # 能稳定免弹窗的入口是桌面上的 wt-otp.lnk（经隐藏启动器绕开 ShellExecute）。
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
Write-Host "  · 回滚不完整时恢复（只重试恢复，不开始新部署）：.\deploy.ps1 -Recover" -ForegroundColor Gray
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
