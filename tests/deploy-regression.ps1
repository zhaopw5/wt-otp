#Requires -Version 7.0
<#
  部署回归测试（针对 8760815 复审的两条 P1，热部署相关）：

    T1  热部署期间用户保存了档案（快照之后、复制期间）→ 部署结束新内容仍在（不再被旧快照回滚）。
    T2  热替换：旧文件改名成功、随后复制新文件失败 → 整批回滚，原版本仍能重新启动。
    T3  （附加）非“被占用”类复制失败（这里用共享冲突/不可读模拟）→ 不热改名、整批回滚。

  全部在项目下 .tmp-deploytest-<时间>\ 的临时 Target 里做：
    · 不碰真实 app\data（只用假档案内容 OLD-PROFILE-CONTENT / NEW-USER-SAVE）；
    · 不刷新桌面快捷方式（-NoShortcut）；不占用 80/443 等端口；不启动 GUI。
#>
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$deploy = Join-Path $proj 'deploy.ps1'
$appDir = Join-Path $proj 'app'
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
    # 程序文件：从当前 app\ 复制（不含 data\ 与热部署遗留的 *.old-*）
    Get-ChildItem $appDir -Force | Where-Object { $_.Name -ne 'data' -and $_.Name -notlike '*.old-*' -and $_.Name -notlike '.deploy-*' } | ForEach-Object {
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

$env:WTOP_HOME = Join-Path $sandbox 'selftest-home'   # 给 selftest 用，不碰真实数据

# ---------------------------------------------------------------- T1
Write-Host '[T1] 部署期间（快照之后）用户保存档案 → 部署后新内容仍在' -ForegroundColor Cyan
$t1 = New-FakeTarget 'app-t1'
$hook = {
    param($t)
    Set-Content -LiteralPath (Join-Path $t 'data\profiles\cern.bin') -Value 'NEW-USER-SAVE' -NoNewline
    Set-Content -LiteralPath (Join-Path $t 'data\profiles\newprofile.bin') -Value 'NEW-PROFILE' -NoNewline
}
$out1 = ''
$code1 = -1
try { $out1 = & $deploy -Target $t1 -NoShortcut -AfterSnapshotHook $hook *>&1 | Out-String; $code1 = $LASTEXITCODE } catch { $out1 = $_.Exception.Message; $code1 = -1 }
Check ($code1 -eq 0) 'T1 部署成功（exit 0）' "code=$code1"
Check ((Get-Content -LiteralPath (Join-Path $t1 'data\profiles\cern.bin') -Raw) -eq 'NEW-USER-SAVE') 'T1 部署后 cern.bin 仍是用户新保存的内容（没被旧快照回滚）'
Check ((Test-Path -LiteralPath (Join-Path $t1 'data\profiles\newprofile.bin')) -and ((Get-Content -LiteralPath (Join-Path $t1 'data\profiles\newprofile.bin') -Raw) -eq 'NEW-PROFILE')) 'T1 部署期间新增的档案也还在'
$snap1 = Get-ChildItem (Join-Path $t1 'data\backups') -Directory -ErrorAction SilentlyContinue | Sort-Object Name -Descending | Select-Object -First 1
Check ($null -ne $snap1 -and ((Get-Content -LiteralPath (Join-Path $snap1.FullName 'cern.bin') -Raw) -eq 'OLD-PROFILE-CONTENT')) 'T1 快照仍保留旧内容（备查，但没被拿来覆盖）'
Check ($out1 -match '已保留新内容' -or $out1 -match '未回滚') 'T1 输出提示“已保留新内容，未回滚”' ($out1 -split "`n" | Select-Object -Last 6 | Out-String)
$log1 = Get-Content -LiteralPath (Join-Path $t1 'data\logs\deploy.log') -Tail 2 -ErrorAction SilentlyContinue | Out-String
Check ($log1 -match 'untouched=False') 'T1 deploy.log 记 untouched=False（报告差异，不回滚）' $log1.Trim()
$dll1 = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $t1 'wtop.dll')))
Check ($dll1.Contains('AnsiTextFilter')) 'T1 程序文件确实换成了新版（wtop.dll 含 AnsiTextFilter）'
& (Join-Path $t1 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T1 部署后的 wtop.exe selftest 通过' "exit=$LASTEXITCODE"

# ---------------------------------------------------------------- T2
Write-Host '[T2] 旧文件改名后、复制新文件失败 → 整批回滚，原版本仍可启动' -ForegroundColor Cyan
$t2 = New-FakeTarget 'app-t2'
$before2 = Get-TreeHashes $t2
$fs = [IO.File]::Open((Join-Path $t2 'wtop.dll'), 'Open', 'Read', ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
$out2 = ''
$failed2 = $false
try {
    $out2 = & $deploy -Target $t2 -NoShortcut -TestFailAfterRename 'wtop.dll' 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { $failed2 = $true }
} catch { $failed2 = $true; $out2 = $_.Exception.Message } finally { $fs.Close() }
Check $failed2 'T2 部署失败（如预期，不再假装成功）'
$after2 = Get-TreeHashes $t2
$diff2 = @($before2.Keys | Where-Object { -not $after2.ContainsKey($_) -or $after2[$_] -ne $before2[$_] })
$extra2 = @($after2.Keys | Where-Object { -not $before2.ContainsKey($_) -and $_ -notlike 'data\logs\*' -and $_ -notlike 'data\backups\*' })
Check ($diff2.Count -eq 0) 'T2 回滚后所有程序文件哈希与部署前一致' ("changed=" + ($diff2 -join ','))
Check ($extra2.Count -eq 0) 'T2 回滚后没有残留新文件' ("extra=" + ($extra2 -join ','))
Check (@(Get-ChildItem $t2 -Recurse -Force -Filter '*.old-*' -ErrorAction SilentlyContinue).Count -eq 0) 'T2 回滚后没有 *.old-* 残留'
Check (@(Get-ChildItem $t2 -Force -Directory -Filter '.deploy-prev-*' -ErrorAction SilentlyContinue).Count -eq 0) 'T2 回滚后没有 .deploy-prev-* 备份残留'
Check ($out2 -match '回滚' -or $out2 -match 'simulated') 'T2 输出说明了回滚/失败原因'
$log2 = Get-Content -LiteralPath (Join-Path $t2 'data\logs\deploy.log') -Tail 2 -ErrorAction SilentlyContinue | Out-String
Check ($log2 -match 'FAILED \(rolled back\)') 'T2 deploy.log 记了 FAILED (rolled back)' $log2.Trim()
& (Join-Path $t2 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T2 回滚后的原版本 wtop.exe 仍能正常启动（selftest 通过）' "exit=$LASTEXITCODE"

# ---------------------------------------------------------------- T3
Write-Host '[T3] 非“被占用”原因（这里：目标文件不可读 → 备份/替换失败）→ 不热改名、整批回滚' -ForegroundColor Cyan
$t3 = New-FakeTarget 'app-t3'
$before3 = Get-TreeHashes $t3
$fs3 = [IO.File]::Open((Join-Path $t3 'wtop.pdb'), 'Open', 'Read', [IO.FileShare]::None)
$out3 = ''
$failed3 = $false
try {
    $out3 = & $deploy -Target $t3 -NoShortcut *>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { $failed3 = $true }
} catch { $failed3 = $true; $out3 = $_.Exception.Message } finally { $fs3.Close() }
Check $failed3 'T3 部署失败（如预期）'
$after3 = Get-TreeHashes $t3
$diff3 = @($before3.Keys | Where-Object { -not $after3.ContainsKey($_) -or $after3[$_] -ne $before3[$_] })
Check ($diff3.Count -eq 0) 'T3 回滚后程序文件全部恢复原样' ("changed=" + ($diff3 -join ','))
Check (@(Get-ChildItem $t3 -Recurse -Force -Filter '*.old-*' -ErrorAction SilentlyContinue).Count -eq 0) 'T3 没有热改名残留（非占用类错误不走改名）'
& (Join-Path $t3 'wtop.exe') selftest *> $null
Check ($LASTEXITCODE -eq 0) 'T3 回滚后的原版本仍能正常启动（selftest 通过）' "exit=$LASTEXITCODE"

# ---------------------------------------------------------------- T4
Write-Host '[T4] 回滚恢复失败 → 保留恢复备份、不写 rolled back；可从保留的备份恢复原版本' -ForegroundColor Cyan
$t4 = New-FakeTarget 'app-t4'
$before4 = Get-TreeHashes $t4
$fs4 = [IO.File]::Open((Join-Path $t4 'wtop.dll'), 'Open', 'Read', ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
$out4 = ''
$failed4 = $false
$of4 = Join-Path $sandbox 't4-out.txt'
try {
    & $deploy -Target $t4 -NoShortcut -TestFailAfterRename 'wtop.dll' -TestFailRollback *>&1 | Tee-Object -FilePath $of4 | Out-Null
    if ($LASTEXITCODE -ne 0) { $failed4 = $true }
} catch { $failed4 = $true } finally { $fs4.Close() }
if (Test-Path -LiteralPath $of4) { $out4 = Get-Content -LiteralPath $of4 -Raw }
Check $failed4 'T4 部署失败（如预期）'
$prev4 = @(Get-ChildItem $t4 -Force -Directory -Filter '.deploy-prev-*' -ErrorAction SilentlyContinue)
Check ($prev4.Count -eq 1) 'T4 回滚恢复失败 → .deploy-prev-* 恢复备份被保留（没有删）' ("count=$($prev4.Count)")
Check ($prev4.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $prev4[0].FullName 'wtop.dll'))) 'T4 保留的备份里有旧 wtop.dll 副本'
Check (@(Get-ChildItem $t4 -Recurse -Force -Filter '*.old-*' -ErrorAction SilentlyContinue).Count -gt 0) 'T4 改名前的 *.old-* 旧文件也保留着（现场没被清掉）'
$log4 = Get-Content -LiteralPath (Join-Path $t4 'data\logs\deploy.log') -Tail 2 -ErrorAction SilentlyContinue | Out-String
Check ($log4 -match 'rollback INCOMPLETE') 'T4 deploy.log 记 rollback INCOMPLETE（不是 rolled back）' $log4.Trim()
Check ($log4 -notmatch 'FAILED \(rolled back\)') 'T4 deploy.log 没有“已回滚”的误记'
Check ($out4 -match '回滚不完整' -and $out4 -match '恢复备份已保留') 'T4 输出明确说“回滚不完整 / 恢复备份已保留”'
if ($prev4.Count -eq 1) {
    Copy-Item -Path (Join-Path $prev4[0].FullName '*') -Destination $t4 -Recurse -Force
    $restored4 = Get-TreeHashes $t4
    $diff4 = @($before4.Keys | Where-Object { -not $restored4.ContainsKey($_) -or $restored4[$_] -ne $before4[$_] })
    Check ($diff4.Count -eq 0) 'T4 从保留的备份手工拷回 → 程序文件恢复为部署前哈希' ("changed=" + ($diff4 -join ','))
    & (Join-Path $t4 'wtop.exe') selftest *> $null
    Check ($LASTEXITCODE -eq 0) 'T4 从保留的备份恢复后原版本 wtop.exe 可正常启动（selftest 通过）' "exit=$LASTEXITCODE"
}
# T4b：上次回滚不完整留下 .deploy-prev-* 时，下一次部署应拒绝开始（避免清掉恢复现场）
if ($prev4.Count -eq 1) {
    $out4b = ''
    $refused4b = $false
    try { $out4b = & $deploy -Target $t4 -NoShortcut *>&1 | Out-String; if ($LASTEXITCODE -ne 0) { $refused4b = $true } } catch { $refused4b = $true; $out4b = $_.Exception.Message }
    Check ($refused4b -and $out4b -match '恢复备份') 'T4b 存在未清理的恢复备份时，下一次部署拒绝开始并提示（不清现场）'
}

# ---------------------------------------------------------------- 清理
Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
if ($fail -eq 0) { Write-Host ("部署回归测试全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("部署回归测试失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
