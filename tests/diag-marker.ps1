#Requires -Version 7.0
<#
  docs/01 诊断事件的真实运行验证（临时 WTOP_HOME + 假档案 + 假对端；不碰真实数据/账号/服务器）：
    A. 标记测试：唯一虚构标记出现在命令参数、密码提示、验证码提示、远端正文
       → 扫 logs\（wtop.log、diag\*.jsonl 等）不得出现该标记。
       同时作为 R2 的负对照：即使环境里设了已删除的 WTOP_TEST_FORCE_INTERACTIVE=1，wtop run 仍是 OneShot
       （无 AuthRequested / 无 AuthDeliveryResult：不代填），证明正式入口不再有强制交互覆盖。
    B. 事件时间线（R3）：一次打开 → 断开（exit 255）→ OneShot 停止：每个 attempt 恰好一条 Decision；
       关键事实顺序 ChildStarted → ChildExited → CleanupDone → Decision → SessionEnded；PumpEnded 按泵/阶段拆分
       （end=eof|read-failed|closed|not-observed；join=joined|timeout，timeout 只表示未确认）；没有 TargetConfirmed；
       证据标 source=terminal/trusted=false（交互正例见 r2-command）。
    C. 日志目录不可写（logs 是文件 → 建不了目录）→ 终端仍正常运行，退出码不变、不崩。
  说明：
    · 本脚本作为独立进程运行：pwsh -NoProfile -File .\tests\diag-marker.ps1
    · 所有环境变量在最外层 try/finally 恢复（异常中止也恢复）；-ForceAbort 只验证“异常中止后环境恢复”。
    · 临时目录在项目内 .tmp-diagmarker-<GUID>（.gitignore 已忽略；工作区里的构建产物才能在本机测试环境写工作区）。
    · 每次 wtop 调用都有硬超时（默认 90s），超时只结束本轮自己启动的 wtop 及其进程树。
  用法： pwsh -NoProfile -File .\tests\diag-marker.ps1
         pwsh -NoProfile -File .\tests\diag-marker.ps1 -ForceAbort
#>
param([switch]$ForceAbort)
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$wtop = Join-Path $proj 'bin\Release\net10.0\win-x64\wtop.exe'
if (-not (Test-Path -LiteralPath $wtop)) { throw "先编译：dotnet build .\wtop.csproj -c Release（找不到 $wtop）" }

# ---- 本脚本进程内会改动的环境变量：进入时快照，最外层 finally 恢复 ----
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
    param([string[]]$WtopArgs, [int]$TimeoutMs = 90000)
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

$sandbox = Join-Path $proj ('.tmp-diagmarker-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
}

$abortError = $null
try {
    if ($ForceAbort) {
        # 故意在改过环境后异常中止：finally 必须恢复；下面在 finally 之后逐项核对
        $env:WTOP_HOME = Join-Path $sandbox 'forced-home'
        $env:WTOP_DIAG = '1'
        $env:WTOP_RECONNECT = '0'
        $env:WTOP_RECONNECT_MAX = '7'
        $env:WTOP_NODE_OPTIMIZE = '1'
        $env:WTOP_RETRY_JITTER = '0'
        $env:WTOP_TEST_FORCE_INTERACTIVE = '1'
        throw [System.OperationCanceledException]::new('forced abort (env restore check)')
    }

    # ---- 假对端脚本（A/C 用：带标记的提示/正文，不等输入；B 用：exit 255）----
    $marker = 'MK-' + [guid]::NewGuid().ToString('N').Substring(0, 10) + '-END'
    $peerA = Join-Path $sandbox 'peer-marker.ps1'
    $peerASrc = @'
param([string]$marker)
$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$result = Join-Path $dir 'peer-result.txt'
function Log($l) { Add-Content -Path $result -Value ("{0}  {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $l) -Encoding UTF8 }
$out = [Console]::Out
function Raw($s) { $out.Write($s); $out.Flush() }
Set-Content -Path $result -Value ("start " + (Get-Date -Format 'HH:mm:ss.fff')) -Encoding UTF8
Log 'prompted-password (no input read)'
Raw "Password: "
Raw "`r`n(MARKER $marker) Your 2nd factor (user): "
Raw "`r`nLast login: Fri Dec 19 13:00:00 2026 from 1.2.3.4`r`n"
Raw "remote output $marker Connection timed out`r`n"
Raw "`e]0;user@fakehost:~`a[user@fakehost ~]$ "
Log 'prompted-shell'
Start-Sleep -Milliseconds 700
Log 'exit-0'
exit 0
'@
    Set-Content -LiteralPath $peerA -Value $peerASrc -Encoding UTF8

    $peerB = Join-Path $sandbox 'peer-drop.ps1'
    $peerBSrc = @'
$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$result = Join-Path $dir 'peer-drop.txt'
function Log($l) { Add-Content -Path $result -Value ("{0}  {1}" -f (Get-Date -Format 'HH:mm:ss.fff'), $l) -Encoding UTF8 }
$out = [Console]::Out
function Raw($s) { $out.Write($s); $out.Flush() }
Log 'start'
Raw "Password: "
Raw "`r`nLast login: Fri Dec 19 13:00:00 2026 from 1.2.3.4`r`n[user@host ~]$ "
Start-Sleep -Milliseconds 400
Log 'exit-255'
exit 255
'@
    Set-Content -LiteralPath $peerB -Value $peerBSrc -Encoding UTF8

    function New-Home([string]$name) {
        $h = Join-Path $sandbox $name
        New-Item -ItemType Directory -Path $h -Force | Out-Null
        return $h
    }
    function Add-FakeProfile([string]$dataHome, [string]$name, [string]$pw) {
        $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '0'
        $r = Invoke-Wtop -WtopArgs @('add', $name, '--secret', 'JBSWY3DPEHPK3PXP', '--account', 'fakeuser', '--issuer', 'FAKE') -TimeoutMs 30000
        if ($r.ExitCode -ne 0) { throw "add 失败 name=$name code=$($r.ExitCode)" }
        $pw | & $wtop passwd $name --stdin 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "passwd 失败 name=$name code=$LASTEXITCODE" }
    }

    # ================= A. 标记测试 + R2 负对照 =================
    Write-Host '[A] 标记不进日志：命令参数/提示正文/远端正文/密码/种子；已删除的强制交互变量不再生效' -ForegroundColor Cyan
    $homeA = New-Home 'home-a'
    Add-FakeProfile $homeA 'fake' 'pw-diag-marker'
    $env:WTOP_HOME = $homeA; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '0'; $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RETRY_JITTER = '0'
    $env:WTOP_TEST_FORCE_INTERACTIVE = '1'   # 负对照：R2 已从正式入口删除该覆盖；设了也必须无效
    $rA = Invoke-Wtop -WtopArgs @('--session-id', 's-diag0001', 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $peerA, $marker)
    $codeA = $rA.ExitCode
    Check (-not $rA.TimedOut -and $codeA -eq 0) 'A 假对端会话正常结束（exit 0）' "code=$codeA timedOut=$($rA.TimedOut)"
    $peerLogA = Get-Content -LiteralPath (Join-Path $sandbox 'peer-result.txt') -Raw -ErrorAction SilentlyContinue
    Check ($peerLogA -match 'prompted-shell' -and $peerLogA -match 'exit-0') 'A 假对端确实输出过标记提示/正文（固定虚构输出）' $peerLogA.Trim()
    $diagA = Join-Path $homeA 'logs\diag\s-diag0001.jsonl'
    Check (Test-Path -LiteralPath $diagA) 'A --session-id 生效：诊断文件 = diag\s-diag0001.jsonl'
    $evA = Read-JsonLines $diagA
    $namesA = @($evA | ForEach-Object { $_.event })
    foreach ($need in 'Requested', 'PlanResolved', 'ChildStarted', 'TransportFault', 'ChildExited', 'PumpEnded', 'CleanupDone', 'Decision', 'SessionEnded') {
        Check ($namesA -contains $need) "A 诊断事件包含 $need"
    }
    $arA = @($evA | Where-Object { $_.event -eq 'AuthRequested' })
    $adA = @($evA | Where-Object { $_.event -eq 'AuthDeliveryResult' })
    Check ($arA.Count -eq 0 -and $adA.Count -eq 0) 'A R2 负对照：即使 WTOP_TEST_FORCE_INTERACTIVE=1，run 仍是 OneShot（无 AuthRequested / AuthDeliveryResult，不代填）' ("AR=$($arA.Count) AD=$($adA.Count)")
    $decA = @($evA | Where-Object { $_.event -eq 'Decision' })
    Check ($decA.Count -eq 1 -and $decA[0].action -eq 'stop' -and $decA[0].reason -eq 'exit-code-not-255') 'A Decision=stop/exit-code-not-255（OneShot 正常退出，恰 1 条）' ("a=$($decA[0].action) r=$($decA[0].reason)")
    Check ($namesA -notcontains 'TargetConfirmed') 'A 没有伪造 TargetConfirmed（01 无可信本地来源）'
    Check ($namesA -notcontains 'EvidenceObserved') 'A OneShot 不建立登录流观测：无 EvidenceObserved（交互正例见 tests\r2-command.ps1）'
    Check (((@($evA | Where-Object { $_.event -eq 'TransportFault' } | ForEach-Object { $_.transport })) -contains 'timeout')) 'A 远端正文里的 Connection timed out 归为 TransportFault=timeout（只记类别）'
    Check (@($evA | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) 'A ChildStarted 恰 1 次（只启动 1 个进程）'
    $logTextA = Get-Content -LiteralPath (Join-Path $homeA 'logs\wtop.log') -Raw -Encoding UTF8
    Check ($logTextA -match "profile=fake .* kind=OneShot autoFill=False route=\S+ reason=run") 'A wtop.log 记 kind=OneShot autoFill=False reason=run（正式入口无强制交互覆盖）' ''
    # 扫描：日志目录下所有文件（不含假对端自己的 result 文件——那是测试夹具记录，不属于 wtop 产物）
    $all = Get-ChildItem -LiteralPath (Join-Path $homeA 'logs') -Recurse -File -Force
    $leak = @()
    foreach ($f in $all) {
        $txt = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
        if ($txt -and $txt.Contains($marker)) { $leak += $f.Name }
    }
    Check ($leak.Count -eq 0) 'A 标记（出现在命令参数/提示正文/远端正文）没有出现在任何日志文件里' ("leak=" + ($leak -join ','))
    $allText = ($all | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue }) -join "`n"
    Check (-not $allText.Contains('pw-diag-marker')) 'A 明文密码没进日志'
    Check (-not $allText.Contains('JBSWY3DPEHPK3PXP')) 'A 种子没进日志'
    Check (-not $allText.Contains('C:\Users\')) 'A 日志里没有本机用户路径'
    Check (-not $allText.Contains('pwsh -NoProfile')) 'A 日志里没有原始命令行（参数）'
    Write-Host ("   [A] logs 文件: " + (($all | ForEach-Object { $_.Name }) -join ', '))

    # ================= B. 一次打开 → exit 255 → OneShot 停止的时间线 =================
    Write-Host '[B] 时间线（R1/R2 后）：一次打开 → exit 255 → Decision=stop/one-shot-mode → SessionEnded（wtop run 是 OneShot：不自动重试）' -ForegroundColor Cyan
    $homeB = New-Home 'home-b'
    Add-FakeProfile $homeB 'fake' 'pw-diag-drop'
    $env:WTOP_HOME = $homeB; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT_MAX = '1'; $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RETRY_JITTER = '0'
    Remove-Item Env:WTOP_TEST_FORCE_INTERACTIVE -ErrorAction SilentlyContinue
    $rB = Invoke-Wtop -WtopArgs @('--session-id', 's-diag0002', 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $peerB)
    $codeB = $rB.ExitCode
    Check (-not $rB.TimedOut -and $codeB -eq 255) 'B 最终返回原退出码 255' "code=$codeB timedOut=$($rB.TimedOut)"
    $diagB = Join-Path $homeB 'logs\diag\s-diag0002.jsonl'
    $evB = Read-JsonLines $diagB
    Check ($evB.Count -gt 0 -and (@($evB | ForEach-Object { $_.attempt } | Sort-Object -Unique) -join ',') -eq '0,1') 'B 诊断里有 attempt 0（会话级）与 attempt 1（唯一一次启动）' ("attempts=" + ((@($evB | ForEach-Object { $_.attempt } | Sort-Object -Unique)) -join ','))
    $ea = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'Decision' })
    Check ($ea.Count -eq 1) 'B attempt 1 恰好一条 Decision' ("count=" + $ea.Count)
    $seq = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -in 'ChildStarted', 'ChildExited', 'CleanupDone', 'Decision', 'SessionEnded' } | ForEach-Object { $_.event })
    $exp = 'ChildStarted>ChildExited>CleanupDone>Decision>SessionEnded'
    Check (($seq -join '>') -eq $exp) "B attempt 1 关键事实顺序（R3）：$exp" ($seq -join '>')
    $pe = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'PumpEnded' })
    $badPe = @($pe | Where-Object { $_.pump -notin 'output', 'input' -or $_.phase -notin 'end', 'join' -or $_.action -notin 'eof', 'read-failed', 'closed', 'joined', 'timeout', 'not-observed' })
    Check ($pe.Count -ge 2 -and $badPe.Count -eq 0) 'B PumpEnded 按泵/阶段拆分（R3）：pump=output|input、phase=end|join、action 为观察结果；不再是合并的 drained/timeout' ("n=$($pe.Count) bad=$($badPe.Count)")
    Check (@($pe | Where-Object { $_.pump -eq 'output' -and $_.phase -eq 'join' }).Count -eq 1 -and @($pe | Where-Object { $_.pump -eq 'input' -and $_.phase -eq 'join' }).Count -eq 1) 'B 两个泵各有 1 条 join 观察（joined=时限内确认；timeout=未确认，不冒充结束）'
    Check (@($pe | Where-Object { $_.phase -eq 'end' -and $_.action -notin 'eof', 'read-failed', 'closed', 'not-observed' }).Count -eq 0) 'B 通道 end 只记实际观察到的 eof/read-failed/closed 或未观察（not-observed），没有伪造的成功结束' ''
    $cleanupIdx = ($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'CleanupDone' } | ForEach-Object { $_.elapsedMs })
    $decIdx = ($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'Decision' } | ForEach-Object { $_.elapsedMs })
    $endIdx = ($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'SessionEnded' } | ForEach-Object { $_.elapsedMs })
    Check (($cleanupIdx -le $decIdx) -and ($decIdx -le $endIdx)) 'B CleanupDone ≤ Decision ≤ SessionEnded（elapsedMs 用检测点 atMs 记）' ("cleanup=$cleanupIdx decision=$decIdx end=$endIdx")
    $d1 = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'Decision' })[0]
    Check ($d1.action -eq 'stop' -and $d1.reason -eq 'one-shot-mode') 'B attempt1：Decision=stop / reason=one-shot-mode（wtop run 是 OneShot：只跑一次、不自动重试）' ("$($d1.action)/$($d1.reason)")
    Check (@($evB | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) 'B 没有 RetryScheduled（OneShot 不重试）'
    Check (@($evB | Where-Object { $_.event -eq 'SessionEnded' }).Count -eq 1 -and @($evB | Where-Object { $_.event -eq 'SessionEnded' })[0].reason -eq 'one-shot-mode') 'B SessionEnded 一条（reason=one-shot-mode）'
    $childStarted = @($evB | Where-Object { $_.event -eq 'ChildStarted' }).Count
    Check ($childStarted -eq 1) 'B ChildStarted 恰一次（只启动 1 个进程）' "n=$childStarted"
    $peerDrop = Get-Content -LiteralPath (Join-Path $sandbox 'peer-drop.txt') -Raw -ErrorAction SilentlyContinue
    Check (([regex]::Matches($peerDrop, 'start')).Count -eq 1) 'B 假对端真实启动 1 次（与 ChildStarted=1 一致）' ("peer starts=" + ([regex]::Matches($peerDrop, 'start')).Count)

    # ================= C. 日志目录不可写 → 终端 I/O 不受影响 =================
    Write-Host '[C] 日志目录不可写（logs 是文件）→ 终端仍正常运行、退出码不变' -ForegroundColor Cyan
    $homeC = New-Home 'home-c'
    Add-FakeProfile $homeC 'fake' 'pw-diag-marker'
    Set-Content -LiteralPath (Join-Path $homeC 'logs') -Value 'not a directory' -Encoding UTF8
    Remove-Item -LiteralPath (Join-Path $sandbox 'peer-result.txt') -Force -ErrorAction SilentlyContinue
    $env:WTOP_HOME = $homeC; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT_MAX = '0'; $env:WTOP_NODE_OPTIMIZE = '0'
    $swC = [System.Diagnostics.Stopwatch]::StartNew()
    $rC = Invoke-Wtop -WtopArgs @('--session-id', 's-diag0003', 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $peerA, $marker)
    $swC.Stop()
    $codeC = $rC.ExitCode
    $peerLogC = Get-Content -LiteralPath (Join-Path $sandbox 'peer-result.txt') -Raw -ErrorAction SilentlyContinue
    Check (-not $rC.TimedOut -and $codeC -eq 0) 'C 日志写不了时仍正常退出（exit 0）' "code=$codeC timedOut=$($rC.TimedOut)"
    Check ($peerLogC -match 'prompted-shell' -and $peerLogC -match 'exit-0') 'C 日志写不了时假对端仍正常运行（终端收发不受影响）' $peerLogC.Trim()
    Check ($swC.ElapsedMilliseconds -lt 20000) 'C 没有因日志失败卡住/拖慢（<20s）' ("elapsed=" + $swC.ElapsedMilliseconds + "ms")
}
catch {
    $abortError = $_
}
finally {
    Restore-Env
    Remove-Item -LiteralPath $sandbox -Recurse -Force -ErrorAction SilentlyContinue
}

if ($ForceAbort) {
    $bad = @()
    foreach ($n in $envNames) {
        $cur = [Environment]::GetEnvironmentVariable($n, 'Process')
        if ($cur -cne $saved[$n]) { $bad += $n }
    }
    if ($bad.Count -eq 0) { Write-Host ("强制中止后环境已恢复：{0} 个变量与进入时一致" -f $envNames.Count); exit 0 }
    Write-Host ("强制中止后环境未恢复：" + ($bad -join ',')) -ForegroundColor Red
    exit 1
}
if ($abortError) {
    Write-Host ("诊断事件验证异常中止：" + $abortError.Exception.Message) -ForegroundColor Red
    exit 1
}
Write-Host ''
if ($fail -eq 0) { Write-Host ("诊断事件验证全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("诊断事件验证失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
