#Requires -Version 7.0
<#
  部署回归测试（对应 48adf3c 复审：P1 删除新增文件失败被忽略 + 恢复清单/恢复入口）：

    回归（保留）：
      T1  热部署期间用户保存档案 → 部署后新内容仍在（不被旧快照回滚）
      T2  热替换：旧文件改名后复制新文件失败 → 整批回滚，原版本仍可启动
      T3  非“被占用”原因失败 → 不热改名、整批回滚
      T4  回滚恢复失败（-TestFailRollback）→ 保留恢复记录 / 不写 rolled back；之后 -Recover 完成
      T4b 存在未清理恢复记录 → 下一次部署拒绝开始
    新增：
      T5  真实删除失败：新增文件被句柄锁住（禁止删除）→ 回滚时删除失败被记录（不静默成功）；
          已有文件仍成功恢复 → 整体仍为不完整；恢复记录/清单保留；释放锁后 -Recover 完成；再 -Recover 幂等
      T6  首次安装失败（目标原本无任何程序文件，全部为“新增”）：仍有持久化恢复记录；
          释放锁后 -Recover 完成 → 目标回到空；重复 -Recover 安全结束
      T8  恢复记录损坏/无效（坏 JSON、越界路径）→ 保留现场并明确报错，不删不改

  全部在项目下 .tmp-deploytest-<时间>\ 的临时 Target 里做：
    · 夹具来自**本轮构建生成的非生产产物**（默认 gui\bin\Release\net10.0-windows\win-x64，或 -FixtureDir 显式指定；
      不再复制工作区 app\）；缺夹具时输出“部署回归未测”并以 exit 2 结束（不算通过）；
    · 不碰真实 app\data（档案只用假内容 OLD-PROFILE-CONTENT / NEW-USER-SAVE）；
    · 不刷新桌面快捷方式（-NoShortcut）；不启动 GUI；不部署真实安装目录。
#>
param([string]$FixtureDir = '')
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$deploy = Join-Path $proj 'deploy.ps1'
$fixtureDir = if ($FixtureDir) { $FixtureDir } else { Join-Path $proj 'gui\bin\Release\net10.0-windows\win-x64' }
if (-not (Test-Path -LiteralPath (Join-Path $fixtureDir 'wtop-gui.exe')) -or -not (Test-Path -LiteralPath (Join-Path $fixtureDir 'wtop.exe'))) {
    Write-Host ("部署回归未测：缺少本轮构建的非生产夹具（{0} 需含 wtop.exe 与 wtop-gui.exe）。先 dotnet build .\gui\wtop-gui.csproj -c Release，或用 -FixtureDir 显式指定。" -f $fixtureDir) -ForegroundColor Yellow
    exit 2
}
$sandbox = Join-Path $proj ('.tmp-deploytest-' + (Get-Date -Format 'HHmmss'))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null

$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
}

function New-FakeTarget([string]$name) {
    $tgt = Join-Path $sandbox $name
    New-Item -ItemType Directory -Path $tgt -Force | Out-Null
    Get-ChildItem $fixtureDir -Force | Where-Object {
        $_.Name -ne 'data' -and $_.Name -notlike '*.old-*' -and $_.Name -notlike '.deploy-recovery-*'
    } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $tgt $_.Name) -Recurse -Force
    }
    New-Item -ItemType Directory -Path (Join-Path $tgt 'data\profiles') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $tgt 'data\profiles\cern.bin') -Value 'OLD-PROFILE-CONTENT' -NoNewline
    return $tgt
}

function Get-TreeHashes([string]$root) {
    $h = @{}
    Get-ChildItem $root -Recurse -File -Force | ForEach-Object {
        $rel = $_.FullName.Substring($root.Length).TrimStart('\')
        if ($rel -notlike 'data\logs\*') { $h[$rel] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
    return $h
}

# 完整“程序文件集合”哈希：不包含 data\（用户数据/日志/备份）、不包含恢复记录目录 ——
# 用来比较恢复前后的文件集合（能发现残留的新增文件 / 缺失的旧文件 / 被改动的内容）。
function Get-ProgramHashes([string]$root) {
    $h = @{}
    if (-not (Test-Path -LiteralPath $root)) { return $h }
    Get-ChildItem $root -Recurse -File -Force | ForEach-Object {
        $rel = $_.FullName.Substring($root.Length).TrimStart('\')
        if ($rel -notlike 'data\*' -and $rel -notlike '.deploy-recovery-*\*') { $h[$rel] = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
    return $h
}

function Compare-Hashes($a, $b) {
    $diff = @($a.Keys | Where-Object { -not $b.ContainsKey($_) -or $b[$_] -ne $a[$_] })
    $extra = @($b.Keys | Where-Object { -not $a.ContainsKey($_) })
    return @{ Diff = $diff; Extra = $extra }
}

function Get-RecoveryDirs([string]$t) {
    return @(Get-ChildItem -LiteralPath $t -Force -Directory -Filter '.deploy-recovery-*' -ErrorAction SilentlyContinue | Sort-Object Name)
}

function Read-Manifest([string]$t) {
    $rd = Get-RecoveryDirs $t
    if ($rd.Count -ne 1) { return $null }
    $mp = Join-Path $rd[0].FullName 'manifest.json'
    if (-not (Test-Path -LiteralPath $mp)) { return $null }
    try { return (Get-Content -LiteralPath $mp -Raw -Encoding UTF8 | ConvertFrom-Json) } catch { return $null }
}

function Run-Deploy {
    param([hashtable]$DeployArgs, [string]$OutFile = '')
    if (-not $OutFile) { $OutFile = Join-Path $sandbox ("out-" + [guid]::NewGuid().ToString('N').Substring(0,8) + '.txt') }
    $out = ''
    $code = 1
    $exMsg = ''
    try { & $deploy @DeployArgs *>&1 | Tee-Object -FilePath $OutFile | Out-Null; $code = $LASTEXITCODE }
    catch { $code = 1; $exMsg = $_.Exception.Message }
    if (Test-Path -LiteralPath $OutFile) { $out = Get-Content -LiteralPath $OutFile -Raw }
    if ($exMsg) { $out = $out + "`n" + $exMsg }
    return [pscustomobject]@{ Code = $code; Out = $out }
}

function Get-LogTail([string]$t, [int]$n = 4) {
    $lp = Join-Path $t 'data\logs\deploy.log'
    if (-not (Test-Path -LiteralPath $lp)) { return '' }
    return (Get-Content -LiteralPath $lp -Tail $n -Encoding UTF8 -ErrorAction SilentlyContinue | Out-String)
}

$env:WTOP_HOME = Join-Path $sandbox 'selftest-home'   # 给 selftest 用，不碰真实数据

# ---------------------------------------------------------------- T1
Write-Host '[T1] 部署期间（快照之后）用户保存档案 → 部署后新内容仍在' -ForegroundColor Cyan
$t1 = New-FakeTarget 'app-t1'
$hook1 = {
    param($t)
    Set-Content -LiteralPath (Join-Path $t 'data\profiles\cern.bin') -Value 'NEW-USER-SAVE' -NoNewline
    Set-Content -LiteralPath (Join-Path $t 'data\profiles\newprofile.bin') -Value 'NEW-PROFILE' -NoNewline
}
$r1 = Run-Deploy -DeployArgs @{ Target = $t1; NoShortcut = $true; AfterSnapshotHook = $hook1 }
Check ($r1.Code -eq 0) 'T1 部署成功（exit 0）' "code=$($r1.Code)"
Check ((Get-Content -LiteralPath (Join-Path $t1 'data\profiles\cern.bin') -Raw) -eq 'NEW-USER-SAVE') 'T1 部署后 cern.bin 仍是用户新保存的内容（没被旧快照回滚）'
Check ((Test-Path -LiteralPath (Join-Path $t1 'data\profiles\newprofile.bin')) -and ((Get-Content -LiteralPath (Join-Path $t1 'data\profiles\newprofile.bin') -Raw) -eq 'NEW-PROFILE')) 'T1 部署期间新增的档案也还在'
$snap1 = Get-ChildItem (Join-Path $t1 'data\backups') -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
Check ($null -ne $snap1 -and ((Get-Content -LiteralPath (Join-Path $snap1.FullName 'cern.bin') -Raw) -eq 'OLD-PROFILE-CONTENT')) 'T1 快照仍保留旧内容（备查，但没被拿来覆盖）'
Check ($r1.Out -match '已保留新内容' -or $r1.Out -match '未回滚') 'T1 输出提示“已保留新内容，未回滚”'
$log1 = Get-LogTail $t1 2
Check ($log1 -match 'untouched=False') 'T1 deploy.log 记 untouched=False（报告差异，不回滚）' $log1.Trim()
$dll1 = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $t1 'wtop.dll')))
Check ($dll1.Contains('AnsiTextFilter')) 'T1 程序文件确实换成了新版（wtop.dll 含 AnsiTextFilter）'
Check ((Get-RecoveryDirs $t1).Count -eq 0) 'T1 部署成功后恢复记录已清理（没有 .deploy-recovery-* 残留）'
& (Join-Path $t1 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T1 部署后的 wtop.exe selftest 通过' "exit=$LASTEXITCODE"

# ---------------------------------------------------------------- T2
Write-Host '[T2] 旧文件改名后、复制新文件失败 → 整批回滚，原版本仍可启动' -ForegroundColor Cyan
$t2 = New-FakeTarget 'app-t2'
$before2 = Get-ProgramHashes $t2
$fs = [IO.File]::Open((Join-Path $t2 'wtop.dll'), 'Open', 'Read', ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
$r2 = Run-Deploy -DeployArgs @{ Target = $t2; NoShortcut = $true; TestFailAfterRename = 'wtop.dll' }
$fs.Close()
Check ($r2.Code -ne 0) 'T2 部署失败（如预期，不再假装成功）'
$after2 = Get-ProgramHashes $t2
$cmp2 = Compare-Hashes $before2 $after2
Check ($cmp2.Diff.Count -eq 0 -and $cmp2.Extra.Count -eq 0) 'T2 回滚后“完整程序文件集合”与部署前一致（无缺失/改动/残留）' ("changed=" + ($cmp2.Diff -join ',') + ' extra=' + ($cmp2.Extra -join ','))
Check ((Get-RecoveryDirs $t2).Count -eq 0) 'T2 回滚完整成功 → 恢复记录/备份已清理'
$log2 = Get-LogTail $t2 2
Check ($log2 -match 'FAILED \(rolled back\)') 'T2 deploy.log 记了 FAILED (rolled back)' $log2.Trim()
Check ($r2.Out -match '回滚完成') 'T2 输出说明回滚完成'
& (Join-Path $t2 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T2 回滚后的原版本 wtop.exe 仍能正常启动（selftest 通过）' "exit=$LASTEXITCODE"

# ---------------------------------------------------------------- T3
Write-Host '[T3] 非“被占用”原因（目标文件不可读）→ 不热改名、整批回滚' -ForegroundColor Cyan
$t3 = New-FakeTarget 'app-t3'
$before3 = Get-ProgramHashes $t3
$fs3 = [IO.File]::Open((Join-Path $t3 'wtop.pdb'), 'Open', 'Read', [IO.FileShare]::None)
$r3 = Run-Deploy -DeployArgs @{ Target = $t3; NoShortcut = $true }
$fs3.Close()
Check ($r3.Code -ne 0) 'T3 部署失败（如预期）'
$after3 = Get-ProgramHashes $t3
$cmp3 = Compare-Hashes $before3 $after3
Check ($cmp3.Diff.Count -eq 0 -and $cmp3.Extra.Count -eq 0) 'T3 回滚后“完整程序文件集合”与部署前一致' ("changed=" + ($cmp3.Diff -join ',') + ' extra=' + ($cmp3.Extra -join ','))
Check ((Get-RecoveryDirs $t3).Count -eq 0) 'T3 回滚完整成功 → 恢复记录已清理'
& (Join-Path $t3 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T3 回滚后的原版本仍能正常启动（selftest 通过）' "exit=$LASTEXITCODE"

# ---------------------------------------------------------------- T4
Write-Host '[T4] 回滚恢复失败（-TestFailRollback）→ 保留恢复记录、不写 rolled back；-Recover 完成' -ForegroundColor Cyan
$t4 = New-FakeTarget 'app-t4'
$before4 = Get-ProgramHashes $t4
$fs4 = [IO.File]::Open((Join-Path $t4 'wtop.dll'), 'Open', 'Read', ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
$r4 = Run-Deploy -DeployArgs @{ Target = $t4; NoShortcut = $true; TestFailAfterRename = 'wtop.dll'; TestFailRollback = $true }
$fs4.Close()
Check ($r4.Code -ne 0) 'T4 部署失败（如预期）'
$rd4 = Get-RecoveryDirs $t4
Check ($rd4.Count -eq 1) 'T4 回滚失败 → 恢复记录目录保留（没有删）' ("count=$($rd4.Count)")
Check ($rd4.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $rd4[0].FullName 'manifest.json'))) 'T4 恢复记录 manifest.json 在'
$m4 = Read-Manifest $t4
Check ($null -ne $m4 -and @($m4.items | Where-Object { $_.state -eq 'failed' }).Count -gt 0) 'T4 manifest 里记录了 state=failed 的项（含 lastError）'
Check (@($m4.items | Where-Object { $_.state -eq 'failed' -and [string]$_.lastError -ne '' }).Count -eq @($m4.items | Where-Object { $_.state -eq 'failed' }).Count) 'T4 失败项都有 lastError 原因'
$log4 = Get-LogTail $t4 2
Check ($log4 -match 'rollback INCOMPLETE') 'T4 deploy.log 记 rollback INCOMPLETE（不是 rolled back）' $log4.Trim()
Check ($log4 -notmatch 'FAILED \(rolled back\)') 'T4 deploy.log 没有“已回滚”的误记'
Check ($r4.Out -match '回滚不完整' -and $r4.Out -match '恢复记录与材料已保留') 'T4 输出明确说“回滚不完整 / 恢复记录与材料已保留”'
# T4b：存在未清理的恢复记录时，下一次部署拒绝开始
$r4b = Run-Deploy -DeployArgs @{ Target = $t4; NoShortcut = $true }
Check ($r4b.Code -ne 0 -and $r4b.Out -match '未完成的恢复记录' -and $r4b.Out -match '-Recover') 'T4b 存在未清理恢复记录 → 下一次部署拒绝开始并提示 -Recover' "code=$($r4b.Code)"
Check ((Get-RecoveryDirs $t4).Count -eq 1) 'T4b 被拒绝后恢复记录/现场仍在'
# -Recover 完成（解除模拟失败后）
$r4c = Run-Deploy -DeployArgs @{ Target = $t4; Recover = $true }
Check ($r4c.Code -eq 0) 'T4c -Recover 成功（exit 0）' "code=$($r4c.Code)"
Check ((Get-RecoveryDirs $t4).Count -eq 0) 'T4c 恢复完整完成 → 恢复记录/备份已清理'
$after4 = Get-ProgramHashes $t4
$cmp4 = Compare-Hashes $before4 $after4
Check ($cmp4.Diff.Count -eq 0 -and $cmp4.Extra.Count -eq 0) 'T4c 恢复后“完整程序文件集合”与部署前一致' ("changed=" + ($cmp4.Diff -join ',') + ' extra=' + ($cmp4.Extra -join ','))
Check ((Get-LogTail $t4 2) -match 'deploy recovery ok') 'T4c deploy.log 记 deploy recovery ok'
$r4d = Run-Deploy -DeployArgs @{ Target = $t4; Recover = $true }
Check ($r4d.Code -eq 0 -and $r4d.Out -match '没有需要恢复的记录') 'T4d 恢复完成后再 -Recover：安全结束（无需操作）'

# ---------------------------------------------------------------- T5
Write-Host '[T5] 真实删除失败：新增文件被句柄锁住 → 回滚删除失败被记录（不静默成功）；释放锁后 -Recover' -ForegroundColor Cyan
$t5 = New-FakeTarget 'app-t5'
Remove-Item -LiteralPath (Join-Path $t5 'wtop-gui.pdb') -Force   # N：部署前不存在 → 本次新增文件
$before5 = Get-ProgramHashes $t5
$global:wtotT5Target = $t5
$global:wtotT5Lock = $null
$hook5 = {
    param($rel)
    if ($rel -eq 'wtop-gui.pdb') {
        # 以 Read+Write 但【不共享 Delete】的句柄占住文件 → 文件可读写、不能删除（真文件操作，非模拟异常）
        $global:wtotT5Lock = [System.IO.File]::Open((Join-Path $global:wtotT5Target 'wtop-gui.pdb'), 'Open', 'Read', [System.IO.FileShare]::ReadWrite)
    }
}
$r5 = Run-Deploy -DeployArgs @{ Target = $t5; NoShortcut = $true; TestFailOnFile = 'wtop.dll'; AfterFileHook = $hook5 }
Check ($r5.Code -ne 0) 'T5 部署失败（如预期）' "code=$($r5.Code)"
Check ($null -ne $global:wtotT5Lock) 'T5 同步点生效：wtop-gui.pdb 装好后被句柄锁住（AfterFileHook 回调）'
Check (Test-Path -LiteralPath (Join-Path $t5 'wtop-gui.pdb')) 'T5 回滚时删除 wtop-gui.pdb 失败 → 文件仍存在'
$rd5 = Get-RecoveryDirs $t5
Check ($rd5.Count -eq 1) 'T5 回滚不完整 → 恢复记录目录保留' ("count=$($rd5.Count)")
$m5 = Read-Manifest $t5
$it5 = if ($m5) { @($m5.items | Where-Object { $_.rel -eq 'wtop-gui.pdb' }) } else { @() }
Check ($it5.Count -eq 1 -and $it5[0].state -eq 'failed' -and [string]$it5[0].lastError -ne '') 'T5 清单里 wtop-gui.pdb 记为 state=failed，lastError 有原因' ("state=$($it5[0].state) err=$($it5[0].lastError)")
Check ($it5.Count -eq 1 -and $it5[0].action -eq 'delete' -and $it5[0].existed -eq $false) 'T5 清单里记录 action=delete、existed=false（应删除的新增文件）'
$restoredOld5 = @($m5.items | Where-Object { $_.action -eq 'restore' -and $_.state -eq 'restored' }).Count
Check ($restoredOld5 -gt 0) 'T5 已有文件已成功恢复（state=restored）' ("restored=$restoredOld5")
Check ($r5.Out -match '回滚不完整' -and $r5.Out -match 'wtop-gui.pdb') 'T5 输出明确说“回滚不完整”并列出失败文件'
$log5 = Get-LogTail $t5 2
Check ($log5 -match 'rollback INCOMPLETE' -and $log5 -match 'wtop-gui\.pdb') 'T5 deploy.log 记 rollback INCOMPLETE 且列出失败文件' $log5.Trim()
Check ($log5 -notmatch 'FAILED \(rolled back\)') 'T5 deploy.log 不声称已完整回滚'
# 再次部署：拒绝开始，不清现场
$r5b = Run-Deploy -DeployArgs @{ Target = $t5; NoShortcut = $true }
Check ($r5b.Code -ne 0 -and $r5b.Out -match '-Recover') 'T5b 再次部署被拒绝（提示 -Recover），不会覆盖/清理现场' "code=$($r5b.Code)"
Check ((Get-RecoveryDirs $t5).Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $t5 'wtop-gui.pdb'))) 'T5b 现场仍在（恢复记录 + 被锁文件）'
# 锁还拿着 → -Recover 仍不完整
$r5c = Run-Deploy -DeployArgs @{ Target = $t5; Recover = $true }
Check ($r5c.Code -ne 0) 'T5c 文件仍被锁时 -Recover → 仍不完整（exit != 0）' "code=$($r5c.Code)"
Check ((Get-RecoveryDirs $t5).Count -eq 1) 'T5c 仍不完整 → 恢复记录继续保留'
$m5c = Read-Manifest $t5
$it5c = if ($m5c) { @($m5c.items | Where-Object { $_.rel -eq 'wtop-gui.pdb' }) } else { @() }
Check ($it5c.Count -eq 1 -and $it5c[0].state -eq 'failed' -and [string]$it5c[0].lastError -ne '') 'T5c 重试失败后仍记 state=failed + lastError'
# 释放锁 → -Recover 完成
$global:wtotT5Lock.Close(); $global:wtotT5Lock = $null
$r5d = Run-Deploy -DeployArgs @{ Target = $t5; Recover = $true }
Check ($r5d.Code -eq 0) 'T5d 释放锁后 -Recover 成功（exit 0）' "code=$($r5d.Code)"
Check ((Get-RecoveryDirs $t5).Count -eq 0) 'T5d 恢复完整完成 → 恢复记录/备份已清理'
Check (-not (Test-Path -LiteralPath (Join-Path $t5 'wtop-gui.pdb'))) 'T5d 释放锁后 wtop-gui.pdb 被成功删除'
$after5 = Get-ProgramHashes $t5
$cmp5 = Compare-Hashes $before5 $after5
Check ($cmp5.Diff.Count -eq 0 -and $cmp5.Extra.Count -eq 0) 'T5d 恢复后“完整程序文件集合”与部署前一致（旧文件都恢复、新增文件都删除）' ("changed=" + ($cmp5.Diff -join ',') + ' extra=' + ($cmp5.Extra -join ','))
& (Join-Path $t5 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T5d 恢复后的原版本 wtop.exe 可正常启动（selftest 通过）' "exit=$LASTEXITCODE"
Check ((Get-LogTail $t5 3) -match 'deploy recovery ok') 'T5d deploy.log 记 deploy recovery ok'
$r5e = Run-Deploy -DeployArgs @{ Target = $t5; Recover = $true }
Check ($r5e.Code -eq 0 -and $r5e.Out -match '没有需要恢复的记录') 'T5e 已完成恢复再 -Recover：安全结束（幂等，无改动）'

# ---------------------------------------------------------------- T6
Write-Host '[T6] 首次安装失败（目标原本无任何程序文件）：仍有持久化恢复记录；释放锁后 -Recover 完成' -ForegroundColor Cyan
$t6 = Join-Path $sandbox 'app-t6'
New-Item -ItemType Directory -Path $t6 -Force | Out-Null   # 空目录：没有旧文件、没有备份目录
$before6 = Get-ProgramHashes $t6
$global:wtotT6Target = $t6
$global:wtotT6Lock = $null
$hook6 = {
    param($rel)
    if ($rel -eq 'wtop-gui.pdb') {
        $global:wtotT6Lock = [System.IO.File]::Open((Join-Path $global:wtotT6Target 'wtop-gui.pdb'), 'Open', 'Read', [System.IO.FileShare]::ReadWrite)
    }
}
$r6 = Run-Deploy -DeployArgs @{ Target = $t6; NoShortcut = $true; TestFailOnFile = 'wtop.dll'; AfterFileHook = $hook6 }
Check ($r6.Code -ne 0) 'T6 首次安装失败（如预期）' "code=$($r6.Code)"
Check ($null -ne $global:wtotT6Lock) 'T6 同步点生效：新增的 wtop-gui.pdb 被锁住'
Check (Test-Path -LiteralPath (Join-Path $t6 'wtop-gui.pdb')) 'T6 删除新增文件失败 → 文件仍存在'
$rd6 = Get-RecoveryDirs $t6
Check ($rd6.Count -eq 1) 'T6 全部是新增文件、没有旧文件备份 → 仍有持久化恢复记录目录' ("count=$($rd6.Count)")
$m6 = Read-Manifest $t6
Check ($null -ne $m6 -and @($m6.items).Count -gt 0) 'T6 恢复记录 manifest.json 可读，且 items 非空' ("items=$(if($m6){@($m6.items).Count}else{0})")
Check ($null -ne $m6 -and @($m6.items | Where-Object { $_.action -ne 'delete' -or $_.existed -ne $false }).Count -eq 0) 'T6 清单里每一项都是 action=delete、existed=false（首次安装）'
Check ($null -ne $m6 -and @($m6.items | Where-Object { $_.rel -eq 'wtop-gui.pdb' -and $_.state -eq 'failed' }).Count -eq 1) 'T6 清单里 wtop-gui.pdb 记 state=failed'
$log6 = Get-LogTail $t6 2
Check ($log6 -match 'rollback INCOMPLETE' -and $log6 -notmatch 'FAILED \(rolled back\)') 'T6 deploy.log 记 rollback INCOMPLETE（不写 rolled back）' $log6.Trim()
# 释放锁 → -Recover 完成 → 目标回到空
$global:wtotT6Lock.Close(); $global:wtotT6Lock = $null
$r6b = Run-Deploy -DeployArgs @{ Target = $t6; Recover = $true }
Check ($r6b.Code -eq 0) 'T6b 释放锁后 -Recover 成功（exit 0）' "code=$($r6b.Code)"
Check ((Get-RecoveryDirs $t6).Count -eq 0) 'T6b 恢复完整 → 恢复记录已清理'
$after6 = Get-ProgramHashes $t6
Check ($after6.Count -eq 0) 'T6b 恢复后目标目录没有任何程序文件（回到首次安装前的空状态）' ("left=" + (($after6.Keys | Sort-Object) -join ','))
$r6c = Run-Deploy -DeployArgs @{ Target = $t6; Recover = $true }
Check ($r6c.Code -eq 0 -and $r6c.Out -match '没有需要恢复的记录') 'T6c 已完成恢复再 -Recover：安全结束'

# ---------------------------------------------------------------- T8
Write-Host '[T8] 恢复记录损坏/无效 → 保留现场并明确报错' -ForegroundColor Cyan
$t8 = Join-Path $sandbox 'app-t8'
New-Item -ItemType Directory -Path $t8 -Force | Out-Null
$rd8 = Join-Path $t8 '.deploy-recovery-20261219-000000'
New-Item -ItemType Directory -Path $rd8 -Force | Out-Null
Set-Content -LiteralPath (Join-Path $rd8 'manifest.json') -Value '{ this is not json' -Encoding UTF8
Set-Content -LiteralPath (Join-Path $rd8 'sentinel.txt') -Value 'do-not-touch' -Encoding UTF8
$r8 = Run-Deploy -DeployArgs @{ Target = $t8; Recover = $true }
Check ($r8.Code -ne 0) 'T8a 坏 JSON 恢复记录 → -Recover 明确报错（exit != 0）' "code=$($r8.Code)"
Check ($r8.Out -match '损坏|无效|JSON') 'T8a 报错说明恢复记录损坏/无效'
Check ((Test-Path -LiteralPath (Join-Path $rd8 'manifest.json')) -and (Test-Path -LiteralPath (Join-Path $rd8 'sentinel.txt'))) 'T8a 现场保留（记录/材料没被删改）'
$r8b = Run-Deploy -DeployArgs @{ Target = $t8; NoShortcut = $true }
Check ($r8b.Code -ne 0 -and $r8b.Out -match '-Recover') 'T8b 有坏恢复记录时部署也被拒绝（不清现场）'

$t8c = Join-Path $sandbox 'app-t8c'
New-Item -ItemType Directory -Path $t8c -Force | Out-Null
$rd8c = Join-Path $t8c '.deploy-recovery-20261219-000001'
New-Item -ItemType Directory -Path $rd8c -Force | Out-Null
$badManifest = [pscustomobject]@{
    schemaVersion = 1; createdAt = '2026-12-19 00:00:00'; target = $t8c; step = 'copying'
    items = @([pscustomobject]@{ rel = '..\evil.txt'; existed = $false; backup = ''; oldPath = ''; action = 'delete'; state = 'applied'; lastError = '' })
}
Set-Content -LiteralPath (Join-Path $rd8c 'manifest.json') -Value ($badManifest | ConvertTo-Json -Depth 6) -Encoding UTF8
$evilPath = Join-Path $sandbox 'evil.txt'
Set-Content -LiteralPath $evilPath -Value 'must-not-be-deleted' -Encoding UTF8
$r8c = Run-Deploy -DeployArgs @{ Target = $t8c; Recover = $true }
Check ($r8c.Code -ne 0) 'T8c 清单含越界路径（..\evil.txt）→ -Recover 拒绝并报错' "code=$($r8c.Code)"
Check ($r8c.Out -match '越界|不允许') 'T8c 报错说明路径越界/不允许'
Check ((Test-Path -LiteralPath $evilPath) -and ((Get-Content -LiteralPath $evilPath -Raw).Trim() -eq 'must-not-be-deleted')) 'T8c 越界目标未被删除（恢复路径被限制在 Target/恢复目录内）'
Check ((Get-RecoveryDirs $t8c).Count -eq 1) 'T8c 无效清单的恢复记录保留（现场未动）'

# ---------------------------------------------------------------- 清理
Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
if ($fail -eq 0) { Write-Host ("部署回归测试全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("部署回归测试失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
