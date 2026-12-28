#Requires -Version 7.0
<#
  docs/02 真实进程验证（临时 WTOP_HOME + 假档案 + 假子进程/隔离 SSH 配置；不碰真实档案/账号/服务器/用户 SSH 配置）：
    R1  C05：wtop run fake -- <假子进程>（打印 Password: 后 exit 255）→ 只启动 1 次（计数文件 1 行）、返回原退出码 255；
        不自动重试（无 RetryScheduled）；OneShot 不代填（无 AuthRequested）。
        同一用例跑两轮：WTOP_TEST_FORCE_INTERACTIVE 不存在 / =1 —— 结果必须一致（R2 已删除正式入口里的强制交互覆盖）。
    R2  隔离 SSH 配置（Host r2fail → 127.0.0.1:<随机未监听端口>，-F 指定，不读用户配置）首连失败：
        wtop ssh 的 -G 有效配置核验通过（kind=InteractiveSsh autoFill=True reason=interactive-verified），
        连接被拒 → exit 255；R1 收紧后没有可信证据 → 不自动重试；当前 ConPTY 清理未确认 →
        Decision=manual/cleanup-unconfirmed（retriesLimit=2 说明预算配置已读取）、只启动 1 次、返回 255。
    R3  WTOP_RECONNECT=0（总停止开关）→ 同样只启动 1 次（Decision stop/auto-reconnect-off）。
  用法： pwsh -NoProfile -File .\tests\retry-launch.ps1   （需先 dotnet build .\wtop.csproj -c Release）
#>
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$wtop = Join-Path $proj 'bin\Release\net10.0\win-x64\wtop.exe'
if (-not (Test-Path -LiteralPath $wtop)) { throw "先编译：dotnet build .\wtop.csproj -c Release（找不到 $wtop）" }

$envNames = @('WTOP_HOME', 'WTOP_DIAG', 'WTOP_RECONNECT', 'WTOP_RECONNECT_MAX', 'WTOP_NODE_OPTIMIZE', 'WTOP_RETRY_JITTER', 'WTOP_TEST_FORCE_INTERACTIVE')
$saved = @{}
foreach ($n in $envNames) { $saved[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
function Restore-Env {
    foreach ($n in $envNames) {
        # 注意：不能把 $null 传给 [Environment]::SetEnvironmentVariable 的 string 参数（PowerShell 会转成空串，变量仍在）；
        # 原先不存在的变量要用 Remove-Item Env: 真正删除。
        if ($null -eq $saved[$n]) { Remove-Item -LiteralPath ("Env:" + $n) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($n, $saved[$n], 'Process') }
    }
}
function Invoke-Wtop {
    param([string[]]$WtopArgs, [int]$TimeoutMs = 120000)
    $psi = [System.Diagnostics.ProcessStartInfo]::new($wtop)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    foreach ($a in $WtopArgs) { $psi.ArgumentList.Add([string]$a) }
    $p = [System.Diagnostics.Process]::Start($psi)
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    $timedOut = -not $p.WaitForExit($TimeoutMs)
    if ($timedOut) {
        try { $p.Kill($true) } catch { }
        try { $null = $p.WaitForExit(3000) } catch { }
    }
    $out = ''; $err = ''
    try { if ($outTask.Wait(5000)) { $out = $outTask.Result } } catch { }
    try { if ($errTask.Wait(5000)) { $err = $errTask.Result } } catch { }
    $code = if (-not $timedOut -and $p.HasExited) { $p.ExitCode } else { -999 }
    return [pscustomobject]@{ ExitCode = $code; StdOut = $out; StdErr = $err; TimedOut = $timedOut }
}
function Read-JsonLines([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return @() }
    return @(Get-Content -LiteralPath $path -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object { $_ | ConvertFrom-Json })
}
function Counter-Lines([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { return 0 }
    return @(Get-Content -LiteralPath $path | Where-Object { $_.Trim() }).Count
}

$sandbox = Join-Path $proj ('.tmp-retrylaunch-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
}

$abortError = $null
try {
    $dataHome = Join-Path $sandbox 'home'
    New-Item -ItemType Directory -Path $dataHome -Force | Out-Null

    # 选一个本机未监听的端口（绑定 0 拿端口 → 关闭 → 试连确认被拒）
    $port = 0
    for ($try = 0; $try -lt 5 -and $port -eq 0; $try++) {
        $l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
        $l.Start()
        $candidate = $l.LocalEndpoint.Port
        $l.Stop()   # 先关闭监听，再试连；连接被拒（或超时）才算“未监听”
        $client = [System.Net.Sockets.TcpClient]::new()
        try {
            $iar = $client.BeginConnect([System.Net.IPAddress]::Loopback, $candidate, $null, $null)
            if (-not $iar.AsyncWaitHandle.WaitOne(300)) { $port = $candidate }
            else { try { $client.EndConnect($iar) } catch { $port = $candidate } }
        } catch { $port = $candidate }
        finally { $client.Dispose() }
    }
    if ($port -eq 0) { throw '找不到未监听的本地端口' }
    $sshCfg = Join-Path $sandbox 'r2fail.config'
    Set-Content -LiteralPath $sshCfg -Value @(
        '# isolated SSH config for R2 test; no real hosts, does not read user config',
        'Host r2fail',
        '    HostName 127.0.0.1',
        "    Port $port",
        '    ConnectTimeout 3'
    ) -Encoding ascii

    # 建假档案（只用假种子；不设密码）
    $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '0'
    $r = Invoke-Wtop -WtopArgs @('add', 'fake', '--secret', 'JBSWY3DPEHPK3PXP', '--account', 'fakeuser', '--issuer', 'FAKE') -TimeoutMs 30000
    if ($r.ExitCode -ne 0) { throw "add fake 失败 code=$($r.ExitCode)" }
    $r = Invoke-Wtop -WtopArgs @('add', 'sshfail', '--secret', 'JBSWY3DPEHPK3PXP', '--account', 'fakeuser', '--issuer', 'FAKE', '--command', "ssh -F `"$sshCfg`" r2fail") -TimeoutMs 30000
    if ($r.ExitCode -ne 0) { throw "add sshfail 失败 code=$($r.ExitCode)" }

    $child = Join-Path $sandbox 'child-255.ps1'
    $childSrc = @'
Add-Content -LiteralPath $args[0] -Value ("launch " + (Get-Date -Format 'HH:mm:ss.fff')) -Encoding UTF8
$out = [Console]::Out
$out.Write("Password: "); $out.Flush()
Start-Sleep -Milliseconds 300
exit 255
'@
    Set-Content -LiteralPath $child -Value $childSrc -Encoding UTF8

    # ---------- R1：C05（run 假命令 → 只启动 1 次）；WTOP_TEST_FORCE_INTERACTIVE 不存在 / 存在 两轮对照 ----------
    Write-Host '[R1] C05：wtop run 假命令（打印提示后 exit 255）→ 只启动 1 次、返回 255、不代填；测试变量存在/不存在结果一致' -ForegroundColor Cyan
    $r1Results = @()
    foreach ($variant in @(@{ Tag = 'none'; Force = $null; Counter = 'counter-a.txt'; Session = 's-r1test01' }, @{ Tag = 'set1'; Force = '1'; Counter = 'counter-b.txt'; Session = 's-r1test02' })) {
        $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '2'; $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RETRY_JITTER = '0'
        if ($null -eq $variant.Force) { Remove-Item Env:WTOP_TEST_FORCE_INTERACTIVE -ErrorAction SilentlyContinue }
        else { $env:WTOP_TEST_FORCE_INTERACTIVE = $variant.Force }
        $counter = Join-Path $sandbox $variant.Counter
        $run = Invoke-Wtop -WtopArgs @('--session-id', $variant.Session, 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $child, $counter)
        $ev = Read-JsonLines (Join-Path $dataHome "logs\diag\$($variant.Session).jsonl")
        $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
        $tag = if ($variant.Force) { 'WTOP_TEST_FORCE_INTERACTIVE=1' } else { 'WTOP_TEST_FORCE_INTERACTIVE 不存在' }
        Check (-not $run.TimedOut -and $run.ExitCode -eq 255) "R1 [$tag] 返回原子进程退出码 255" "code=$($run.ExitCode) timedOut=$($run.TimedOut)"
        $launches = Counter-Lines $counter
        Check ($launches -eq 1) "R1 [$tag] 假子进程只被启动 1 次（计数文件 1 行）" ("launches=" + $launches)
        Check (@($ev | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) "R1 [$tag] 诊断 ChildStarted 恰 1 次" ("n=" + @($ev | Where-Object { $_.event -eq 'ChildStarted' }).Count)
        Check (@($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) "R1 [$tag] 没有 RetryScheduled（不自动重试）"
        Check ($dec.Count -eq 1 -and $dec[0].reason -eq 'one-shot-mode' -and $dec[0].action -eq 'stop') "R1 [$tag] Decision: stop / one-shot-mode（OneShot 只跑一次）" ("action=" + $dec[0].action + " reason=" + $dec[0].reason)
        Check (@($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) "R1 [$tag] OneShot 不代填：没有 AuthRequested（即使出现 Password: 提示）"
        Check (@($ev | Where-Object { $_.event -eq 'SessionEnded' }).Count -eq 1) "R1 [$tag] 有 SessionEnded（会话结束，恰 1 条）"
        $r1Results += [pscustomobject]@{ Code = $run.ExitCode; Launches = $launches; Action = $dec[0].action; Reason = $dec[0].reason; Auth = @($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count }
    }
    Check (($r1Results[0].Code -eq $r1Results[1].Code) -and ($r1Results[0].Launches -eq $r1Results[1].Launches) -and ($r1Results[0].Action -eq $r1Results[1].Action) -and ($r1Results[0].Reason -eq $r1Results[1].Reason) -and ($r1Results[0].Auth -eq $r1Results[1].Auth)) 'R1 两轮对照：退出码/启动数/Decision/代填事件完全一致（测试变量已无效）' ("none=$($r1Results[0].Action)/$($r1Results[0].Reason) set1=$($r1Results[1].Action)/$($r1Results[1].Reason)")

    # ---------- R2：隔离配置的交互式首连失败 → 保守转人工，只启动 1 次 ----------
    # R4：不再要求“清理必须超时”。原因由实际清理观察 + 证据决定：
    #   当前 ConPTY 清理未确认 → cleanup-unconfirmed；若 05 修好清理，则同一脚本应得到 unknown-cause（仍 manual、仍只启动 1 次）。
    Write-Host "[R2] 隔离配置首连失败（127.0.0.1:$port → 拒绝）→ -G 核验通过；按清理观察保守转人工、只启动 1 次" -ForegroundColor Cyan
    $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '2'; $env:WTOP_RETRY_JITTER = '0'; $env:WTOP_NODE_OPTIMIZE = '0'
    Remove-Item Env:WTOP_TEST_FORCE_INTERACTIVE -ErrorAction SilentlyContinue
    $run2 = Invoke-Wtop -WtopArgs @('--session-id', 's-r2test01', 'ssh', 'sshfail')
    Check (-not $run2.TimedOut -and $run2.ExitCode -eq 255) 'R2 最终返回 255' "code=$($run2.ExitCode) timedOut=$($run2.TimedOut)"
    $evR2 = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2test01.jsonl')
    $cs2 = @($evR2 | Where-Object { $_.event -eq 'ChildStarted' })
    Check ($cs2.Count -eq 1) 'R2 只启动 1 次 SSH（不自动重试）' ("ChildStarted=" + $cs2.Count)
    $rs2 = @($evR2 | Where-Object { $_.event -eq 'RetryScheduled' })
    Check ($rs2.Count -eq 0) 'R2 没有 RetryScheduled（无可信证据 → 不自动重试）'
    $cleanupEv = @($evR2 | Where-Object { $_.event -eq 'CleanupDone' })[0]
    $cleanupState = if ($cleanupEv.action -eq 'unconfirmed') { 'Unknown' } elseif ($cleanupEv.action -eq 'failed') { 'Failed' } else { 'Clean' }
    $expectedReason = switch ($cleanupState) { 'Failed' { 'cleanup-failed' } 'Unknown' { 'cleanup-unconfirmed' } default { 'unknown-cause' } }
    $ds2 = @($evR2 | Where-Object { $_.event -eq 'Decision' })
    Check ($ds2.Count -eq 1 -and $ds2[0].action -eq 'manual' -and $ds2[0].reason -eq $expectedReason -and $ds2[0].retriesLimit -eq 2) "R2 Decision：manual / $expectedReason（清理观察=$cleanupState；retriesLimit=2 说明预算配置已读取）" ("a=$($ds2[0].action) r=$($ds2[0].reason) lim=$($ds2[0].retriesLimit) cleanup=$($cleanupEv.action)/$($cleanupEv.pump)")
    $end2 = @($evR2 | Where-Object { $_.event -eq 'SessionEnded' })
    Check ($end2.Count -eq 1 -and $end2[0].reason -eq $expectedReason) "R2 SessionEnded reason=$expectedReason（恰 1 条）" ("reason=" + $end2[0].reason)
    Check ((@($evR2 | Where-Object { $_.event -eq 'TransportFault' } | ForEach-Object { $_.transport }) -contains 'refused')) 'R2 TransportFault 记为 refused（只记类别，不记原文）'
    $expectText = switch ($expectedReason) {
        'cleanup-unconfirmed' { '已停止 · 本地清理未确认完成' }
        'cleanup-failed' { '已停止 · 本地清理失败' }
        'unknown-cause' { '已停止 · 本次连接仅支持手动重试（断开原因未确认）' }
        'cause-unconfirmed' { '已停止 · 本次连接仅支持手动重试（没有可信的传输中断证据）' }
        default { '已停止' }
    }
    Check ($run2.StdOut.Contains($expectText) -and $run2.StdOut -match '已用 0/2 次') "R2 输出提示与原因一致（$expectText）并显示已用 0/2 次 + 手动重试方式" (($run2.StdOut -split "`n" | Where-Object { $_ -match '\[wtop\]' } | Select-Object -Last 2) -join ' ').Trim()
    Check ($run2.StdOut.Contains('仅支持手动重试（自动重连暂停）')) 'R2 启动提示：连接前说明当前仅支持手动重试（自动重连暂停）' ''
    Check (@($evR2 | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) 'R2 连接被拒前无提示 → 无 AuthRequested（没有误代填）'
    $logAll = Get-Content -LiteralPath (Join-Path $dataHome 'logs\wtop.log') -Raw -Encoding UTF8
    Check ($logAll -match "profile=sshfail .* kind=InteractiveSsh autoFill=True route=direct reason=interactive-verified") 'R2 隔离配置经 -G 核验：wtop.log 记 kind=InteractiveSsh autoFill=True route=direct reason=interactive-verified' ''
    # ---------- R3：WTOP_RECONNECT=0 → 只启动 1 次 ----------
    Write-Host '[R3] WTOP_RECONNECT=0（总停止开关）→ 交互式首连失败也只启动 1 次' -ForegroundColor Cyan
    $env:WTOP_RECONNECT = '0'; $env:WTOP_RECONNECT_MAX = '2'; $env:WTOP_RETRY_JITTER = '0'
    $run3 = Invoke-Wtop -WtopArgs @('--session-id', 's-r3test01', 'ssh', 'sshfail')
    $evR3 = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r3test01.jsonl')
    Check (-not $run3.TimedOut -and $run3.ExitCode -eq 255 -and @($evR3 | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) 'R3 只启动 1 次、返回 255' ("code=$($run3.ExitCode) starts=" + @($evR3 | Where-Object { $_.event -eq 'ChildStarted' }).Count)
    $dr3 = @($evR3 | Where-Object { $_.event -eq 'Decision' })
    Check ($dr3.Count -eq 1 -and $dr3[0].reason -eq 'auto-reconnect-off' -and $dr3[0].action -eq 'stop') 'R3 Decision auto-reconnect-off / stop' ("reason=" + $dr3[0].reason)
    Check (@($evR3 | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) 'R3 无 RetryScheduled'
    Check (@($evR3 | Where-Object { $_.event -eq 'SessionEnded' }).Count -eq 1 -and @($evR3 | Where-Object { $_.event -eq 'SessionEnded' })[0].reason -eq 'auto-reconnect-off') 'R3 SessionEnded 恰 1 条（reason=auto-reconnect-off）'
    # ---------- R4/A9：旧 WTOP_RECONNECT_MAX=0 → 有限默认 5 + 迁移提示（运行期） ----------
    Write-Host '[R4/A9] WTOP_RECONNECT_MAX=0 → 有限默认 5 + 迁移提示；不无限重试' -ForegroundColor Cyan
    $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '0'; $env:WTOP_RETRY_JITTER = '0'; $env:WTOP_NODE_OPTIMIZE = '0'
    $run9 = Invoke-Wtop -WtopArgs @('--session-id', 's-r4max0001', 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $child, (Join-Path $sandbox 'counter-max0.txt'))
    Check (-not $run9.TimedOut -and $run9.ExitCode -eq 255) 'A9 MAX=0：会话正常返回 255（未超时）' "code=$($run9.ExitCode)"
    Check ($run9.StdOut.Contains('原 WTOP_RECONNECT_MAX=0') -and $run9.StdOut.Contains('已改为有限默认') -and $run9.StdOut.Contains('最多 5 次') -and $run9.StdOut.Contains('要关闭自动重连请用 WTOP_RECONNECT=0')) 'A9 MAX=0：运行期输出迁移提示（旧无限 → 有限默认 5；关闭自动重连用 WTOP_RECONNECT=0）' ''
    $ev9 = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r4max0001.jsonl')
    $dec9 = @($ev9 | Where-Object { $_.event -eq 'Decision' })
    Check ($dec9.Count -eq 1 -and $dec9[0].retriesLimit -eq 5 -and $dec9[0].action -eq 'stop' -and $dec9[0].reason -eq 'one-shot-mode') 'A9 MAX=0：预算按 5 生效（retriesLimit=5）、OneShot 仍 stop/one-shot-mode（不会无限重试）' ("lim=$($dec9[0].retriesLimit) r=$($dec9[0].reason)")
}
catch {
    $abortError = $_
}
finally {
    Restore-Env
    Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
}
if ($abortError) {
    Write-Host ("重连真实进程验证异常中止：" + $abortError.Exception.Message) -ForegroundColor Red
    exit 1
}
Write-Host ''
if ($fail -eq 0) { Write-Host ("重连真实进程验证全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("重连真实进程验证失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
