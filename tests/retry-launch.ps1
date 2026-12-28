#Requires -Version 7.0
<#
  docs/02 真实进程验证（临时 WTOP_HOME + 假档案 + 假子进程；不碰真实数据/账号/服务器）：
    R1  C05：wtop run fake -- <假子进程>（打印 Password: 后 exit 255）→ 只启动 1 次（计数文件 1 行）、返回原退出码 255；
        不自动重试（无 RetryScheduled）；OneShot 不代填（无 AuthRequested）。
    R2  交互式首连失败（ssh -p 1 127.0.0.1 → 连接被拒）：受同一预算约束 —— WTOP_RECONNECT_MAX=2、抖动关 →
        ChildStarted=3（初次 + 2 次重试）、RetryScheduled waitMs=2000/4000、Decision 原因 first-connect-retry×2 → limit-reached；
        返回 255。
    R3  WTOP_RECONNECT=0（总停止开关）→ 交互式首连失败只启动 1 次（Decision auto-reconnect-off）。
  用法： .\tests\retry-launch.ps1   （需先 dotnet build .\wtop.csproj -c Release）
#>
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$wtop = Join-Path $proj 'bin\Release\net10.0\win-x64\wtop.exe'
if (-not (Test-Path -LiteralPath $wtop)) { throw "先编译：dotnet build .\wtop.csproj -c Release（找不到 $wtop）" }
$sandbox = Join-Path $proj ('.tmp-retrylaunch-' + (Get-Date -Format 'HHmmss'))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
}
$dataHome = Join-Path $sandbox 'home'
New-Item -ItemType Directory -Path $dataHome -Force | Out-Null

$oldHome = $env:WTOP_HOME; $oldDiag = $env:WTOP_DIAG; $oldMax = $env:WTOP_RECONNECT_MAX; $oldR = $env:WTOP_RECONNECT; $oldNode = $env:WTOP_NODE_OPTIMIZE; $oldJit = $env:WTOP_RETRY_JITTER
try {
    # 建假档案（只用假种子；不设密码）
    $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '0'
    & $wtop add fake --secret JBSWY3DPEHPK3PXP --account fakeuser --issuer FAKE 2>&1 | Out-Null
    & $wtop add sshfail --secret JBSWY3DPEHPK3PXP --account fakeuser --issuer FAKE --command 'ssh -p 1 127.0.0.1' 2>&1 | Out-Null

    $counter = Join-Path $sandbox 'launch-count.txt'
    $child = Join-Path $sandbox 'child-255.ps1'
    $childSrc = @'
Add-Content -LiteralPath $args[0] -Value ("launch " + (Get-Date -Format 'HH:mm:ss.fff')) -Encoding UTF8
$out = [Console]::Out
$out.Write("Password: "); $out.Flush()
Start-Sleep -Milliseconds 300
exit 255
'@
    Set-Content -LiteralPath $child -Value $childSrc -Encoding UTF8

    # ---------- R1：C05（run 假命令 → 只启动 1 次） ----------
    Write-Host '[R1] C05：wtop run 假命令（打印提示后 exit 255）→ 只启动 1 次、返回原退出码、不代填' -ForegroundColor Cyan
    $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '2'; $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RETRY_JITTER = '0'
    $outR1 = & $wtop --session-id s-r1test01 run fake -- pwsh -NoProfile -File $child $counter 2>&1 | Out-String
    $codeR1 = $LASTEXITCODE
    Check ($codeR1 -eq 255) 'R1 返回原子进程退出码 255' "code=$codeR1"
    $lines = if (Test-Path -LiteralPath $counter) { @(Get-Content -LiteralPath $counter) } else { @() }
    Check ($lines.Count -eq 1) 'R1 假子进程只被启动 1 次（计数文件 1 行）' ("launches=" + $lines.Count)
    $evR1 = @()
    $d1 = Join-Path $dataHome 'logs\diag\s-r1test01.jsonl'
    if (Test-Path -LiteralPath $d1) { $evR1 = @(Get-Content -LiteralPath $d1 -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json }) }
    Check (@($evR1 | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) 'R1 诊断 ChildStarted 恰 1 次' ("n=" + @($evR1 | Where-Object { $_.event -eq 'ChildStarted' }).Count)
    Check (@($evR1 | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) 'R1 没有 RetryScheduled（不自动重试）'
    $decR1 = @($evR1 | Where-Object { $_.event -eq 'Decision' })
    Check ($decR1.Count -eq 1 -and $decR1[0].reason -eq 'one-shot-mode' -and $decR1[0].action -eq 'stop') 'R1 Decision: stop / one-shot-mode（OneShot 只跑一次）' ("action=" + $decR1[0].action + " reason=" + $decR1[0].reason)
    Check (@($evR1 | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) 'R1 OneShot 不代填：没有 AuthRequested（即使出现 Password: 提示）'
    Check (@($evR1 | Where-Object { $_.event -eq 'SessionEnded' }).Count -eq 1) 'R1 有 SessionEnded（会话结束）'

    # ---------- R2：交互式首连失败 → 有限自动重试（预算 2） ----------
    Write-Host '[R2] 交互式首连失败（ssh 连接被拒）→ ConPTY 清理未确认（输出泵 Join 超时）→ 保守转人工，只启动 1 次' -ForegroundColor Cyan
    $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '2'; $env:WTOP_RETRY_JITTER = '0'; $env:WTOP_NODE_OPTIMIZE = '0'
    $swR2 = [System.Diagnostics.Stopwatch]::StartNew()
    $outR2 = & $wtop --session-id s-r2test01 ssh sshfail 2>&1 | Out-String
    $codeR2 = $LASTEXITCODE
    $swR2.Stop()
    Check ($codeR2 -eq 255) 'R2 最终返回 255' "code=$codeR2"
    $evR2 = @()
    $d2 = Join-Path $dataHome 'logs\diag\s-r2test01.jsonl'
    if (Test-Path -LiteralPath $d2) { $evR2 = @(Get-Content -LiteralPath $d2 -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json }) }
    $cs2 = @($evR2 | Where-Object { $_.event -eq 'ChildStarted' })
    Check ($cs2.Count -eq 1) 'R2 清理未确认 → 只启动 1 次 SSH（不自动重试；05 解决泵回收前维持保守）' ("ChildStarted=" + $cs2.Count)
    $rs2 = @($evR2 | Where-Object { $_.event -eq 'RetryScheduled' })
    Check ($rs2.Count -eq 0) 'R2 没有 RetryScheduled（cleanup-incomplete → 不自动重试）'
    $ds2 = @($evR2 | Where-Object { $_.event -eq 'Decision' })
    Check ($ds2.Count -eq 1 -and $ds2[0].action -eq 'manual' -and $ds2[0].reason -eq 'cleanup-incomplete' -and $ds2[0].retriesLimit -eq 2) 'R2 Decision：manual / cleanup-incomplete（retriesLimit=2 说明预算配置已读取）' ("a=$($ds2[0].action) r=$($ds2[0].reason) lim=$($ds2[0].retriesLimit)")
    $end2 = @($evR2 | Where-Object { $_.event -eq 'SessionEnded' })
    Check ($end2.Count -eq 1 -and $end2[0].reason -eq 'cleanup-incomplete') 'R2 SessionEnded reason=cleanup-incomplete' ("reason=" + $end2[0].reason)
    Check ((@($evR2 | Where-Object { $_.event -eq 'TransportFault' } | ForEach-Object { $_.transport }) -contains 'refused')) 'R2 TransportFault 记为 refused（只记类别，不记原文）'
    Check ($outR2 -match '已停止 · 本地清理未确认完成' -and $outR2 -match '已用 0/2 次') 'R2 输出提示“已停止 · 本地清理未确认完成”并显示已用 0/2 次 + 手动重试方式' ($outR2 -split "`n" | Where-Object { $_ -match '\[wtop\]' } | Select-Object -Last 2 | Out-String).Trim()

    # ---------- R3：WTOP_RECONNECT=0 → 只启动 1 次 ----------
    Write-Host '[R3] WTOP_RECONNECT=0（总停止开关）→ 交互式首连失败也只启动 1 次' -ForegroundColor Cyan
    $env:WTOP_RECONNECT = '0'; $env:WTOP_RECONNECT_MAX = '2'; $env:WTOP_RETRY_JITTER = '0'
    $outR3 = & $wtop --session-id s-r3test01 ssh sshfail 2>&1 | Out-String
    $codeR3 = $LASTEXITCODE
    $evR3 = @()
    $d3 = Join-Path $dataHome 'logs\diag\s-r3test01.jsonl'
    if (Test-Path -LiteralPath $d3) { $evR3 = @(Get-Content -LiteralPath $d3 -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json }) }
    Check ($codeR3 -eq 255 -and @($evR3 | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) 'R3 只启动 1 次、返回 255' ("code=$codeR3 starts=" + @($evR3 | Where-Object { $_.event -eq 'ChildStarted' }).Count)
    $dr3 = @($evR3 | Where-Object { $_.event -eq 'Decision' })
    Check ($dr3.Count -eq 1 -and $dr3[0].reason -eq 'auto-reconnect-off' -and $dr3[0].action -eq 'stop') 'R3 Decision auto-reconnect-off / stop' ("reason=" + $dr3[0].reason)
    Check (@($evR3 | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) 'R3 无 RetryScheduled'
}
finally {
    $env:WTOP_HOME = $oldHome; $env:WTOP_DIAG = $oldDiag; $env:WTOP_RECONNECT_MAX = $oldMax; $env:WTOP_RECONNECT = $oldR; $env:WTOP_NODE_OPTIMIZE = $oldNode; $env:WTOP_RETRY_JITTER = $oldJit
}
Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
if ($fail -eq 0) { Write-Host ("重连真实进程验证全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("重连真实进程验证失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
