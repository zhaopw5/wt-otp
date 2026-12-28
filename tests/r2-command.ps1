#Requires -Version 7.0
<#
  R2 命令分类的真实进程验证（临时 WTOP_HOME + 假档案 + 测试宿主伪 ssh；不访问真实主机/账号/用户 SSH 配置）：
    测试宿主 tests\WTOP.TestHost 被复制成临时目录里的 ssh.exe 并只在本脚本进程内置于 PATH 最前：
      · 收到 -G：输出固定虚构有效配置（或按环境变量失败）→ 不连接、不读用户配置；
      · 其余调用：把收到的 argv 数组原样写入 JSONL（路径由环境变量指定），供断言“应用最终传给假进程的参数数组”。
    1. 表驱动跑 wtop ssh <档案>（一次性案例）：对照 argv（含保活四组）、probe 调用次数、实际启动数=1、
       自动填充事件=0、Decision/SessionEnded；包含有效配置层（假 -G 决定 remotecommand/sessiontype）。
    2. CLI 附加参数（wtop ssh <档案> -p 2222）→ OneShot，不代填。
    3. 正例（假 -G 给出有效交互配置）：测试宿主模拟 Password / 2nd factor / Last login / shell 提示，
       确认 Release 程序仍真实注入（测试宿主只记布尔结果，绝不记录输入字节），
       且退出 255 时保守判断不被跳过（Decision=manual、不排队重试、只启动 1 次）。
    4. 未知配置（假 -G 失败）：InteractiveSsh 但 AutoFill=False → 只保留手动连接。
  用法： pwsh -NoProfile -File .\tests\r2-command.ps1            （先编译 wtop Release；脚本会按需编译测试宿主）
         pwsh -NoProfile -File .\tests\r2-command.ps1 -ForceAbort  （只验证“异常中止后环境已恢复”，不跑真实用例）
#>
param([switch]$ForceAbort)
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$wtop = Join-Path $proj 'bin\Release\net10.0\win-x64\wtop.exe'
$hostProj = Join-Path $proj 'tests\WTOP.TestHost\WTOP.TestHost.csproj'
$hostDir = Join-Path $proj 'tests\WTOP.TestHost\bin\Release\net10.0\win-x64'
if (-not (Test-Path -LiteralPath $wtop)) { throw "先编译：dotnet build .\wtop.csproj -c Release（找不到 $wtop）" }
if (-not (Test-Path -LiteralPath (Join-Path $hostDir 'WTOP.TestHost.exe'))) {
    & dotnet build $hostProj -c Release -v q 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "测试宿主编译失败：dotnet build $hostProj -c Release" }
}

# ---- 本脚本进程内会改动的环境变量：进入时快照，最外层 finally 恢复（含被删除的测试变量）----
$envNames = @(
    'WTOP_HOME', 'WTOP_DIAG', 'WTOP_RECONNECT', 'WTOP_RECONNECT_MAX', 'WTOP_NODE_OPTIMIZE', 'WTOP_RETRY_JITTER',
    'WTOP_TEST_FORCE_INTERACTIVE',
    'WTOP_TESTHOST_LOG', 'WTOP_TESTHOST_G', 'WTOP_TESTHOST_MODE', 'WTOP_TESTHOST_PRINT', 'WTOP_TESTHOST_EXIT',
    'WTOP_TESTHOST_EXPECT_PASSWORD', 'WTOP_TESTHOST_RESULT', 'PATH'
)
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
function Reset-TestHostEnv {
    foreach ($n in 'WTOP_TESTHOST_G', 'WTOP_TESTHOST_MODE', 'WTOP_TESTHOST_PRINT', 'WTOP_TESTHOST_EXIT', 'WTOP_TESTHOST_EXPECT_PASSWORD', 'WTOP_TESTHOST_RESULT', 'WTOP_TESTHOST_LOG') {
        Remove-Item -LiteralPath ("Env:" + $n) -ErrorAction SilentlyContinue
    }
}

$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
}
function SeqEq([object[]]$a, [object[]]$b) {
    if ($a.Count -ne $b.Count) { return $false }
    for ($i = 0; $i -lt $a.Count; $i++) { if ([string]$a[$i] -cne [string]$b[$i]) { return $false } }
    return $true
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

$sandbox = Join-Path $proj ('.tmp-r2cmd-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
$abortError = $null
try {
    if ($ForceAbort) {
        # 故意在改过环境后异常中止：finally 必须恢复；下面在 finally 之后逐项核对
        $env:WTOP_HOME = Join-Path $sandbox 'forced-home'
        $env:WTOP_DIAG = '1'
        $env:WTOP_TESTHOST_MODE = 'interactive'
        $env:PATH = $sandbox + ';' + $saved['PATH']
        throw [System.OperationCanceledException]::new('forced abort (env restore check)')
    }

    # ---- 夹具：假档案 / 隔离配置（路径含空格以验证引号）/ 伪 ssh ----
    $dataHome = Join-Path $sandbox 'home'
    New-Item -ItemType Directory -Path $dataHome -Force | Out-Null
    $fakeBin = Join-Path $sandbox 'fakebin'
    New-Item -ItemType Directory -Path $fakeBin -Force | Out-Null
    Copy-Item -Path (Join-Path $hostDir '*') -Destination $fakeBin -Force
    Copy-Item -LiteralPath (Join-Path $fakeBin 'WTOP.TestHost.exe') -Destination (Join-Path $fakeBin 'ssh.exe') -Force
    $cfgDir = Join-Path $sandbox 'cfg dir'
    New-Item -ItemType Directory -Path $cfgDir -Force | Out-Null
    $cfg = Join-Path $cfgDir 'empty.config'
    Set-Content -LiteralPath $cfg -Value '# isolated config (R2 test); no real hosts' -Encoding ascii
    $secret = 'JBSWY3DPEHPK3PXP'
    $fakePw = 'pw-r2-host-ONLY-FAKE'
    $keepAlive = @('-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', '-o', 'TCPKeepAlive=yes', '-o', 'ConnectTimeout=60')
    $cfgQuoted = '"' + $cfg + '"'

    # 只在本脚本进程内把伪 ssh 放到 PATH 最前
    $env:PATH = $fakeBin + ';' + $saved['PATH']
    $resolved = (Get-Command ssh -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1).Source
    Check ($resolved -eq (Join-Path $fakeBin 'ssh.exe')) 'PATH 最前的 ssh 是测试宿主（不改系统 PATH）' "resolved=$resolved"
    Write-Host '[0] 夹具就绪：伪 ssh 在 PATH 最前；隔离配置；临时 WTOP_HOME' -ForegroundColor Cyan

    $env:WTOP_HOME = $dataHome
    $env:WTOP_DIAG = '0'
    function Add-FakeProfile([string]$name, [string]$command, [string]$pw = '') {
        $addArgs = @('add', $name, '--secret', $secret, '--account', 'fakeuser', '--issuer', 'FAKE')
        if ($command) { $addArgs += @('--command', $command) }
        $r = Invoke-Wtop -WtopArgs $addArgs -TimeoutMs 30000
        if ($r.ExitCode -ne 0) { throw ("add 失败 name=$name code=$($r.ExitCode) err=$($r.StdErr)") }
        if ($pw) {
            $pw | & $wtop passwd $name --stdin 2>&1 | Out-Null
            if ($LASTEXITCODE -ne 0) { throw ("passwd 失败 name=$name code=$LASTEXITCODE") }
        }
    }
    function Base-Env {
        $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '2'
        $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RETRY_JITTER = '0'
    }

    # ================= 1. 一次性案例（表驱动，含有效配置层）=================
    Write-Host '[1] 一次性案例：对照传给假 ssh 的 argv / probe 次数 / 启动数 / 代填事件' -ForegroundColor Cyan
    $oneCases = @(
        @{ N = 1; Cmd = "ssh -F $cfgQuoted demo.invalid uptime"; Tail = @('demo.invalid', 'uptime'); Reason = 'remote-command'; Exit = 255; Print = 'Password: '; Probe = 0 },
        @{ N = 2; Cmd = "ssh -F $cfgQuoted -N demo.invalid"; Tail = @('-N', 'demo.invalid'); Reason = 'unsupported-option'; Exit = 0; Probe = 0 },
        @{ N = 3; Cmd = "ssh -F $cfgQuoted -NT demo.invalid"; Tail = @('-NT', 'demo.invalid'); Reason = 'unsupported-option'; Exit = 0; Probe = 0 },
        @{ N = 4; Cmd = "ssh -F $cfgQuoted -X demo.invalid uptime"; Tail = @('-X', 'demo.invalid', 'uptime'); Reason = 'unsupported-option'; Exit = 0; Probe = 0 },
        @{ N = 5; Cmd = "ssh -F $cfgQuoted -o RemoteCommand=uptime demo.invalid"; Tail = @('-o', 'RemoteCommand=uptime', 'demo.invalid'); Reason = 'config-remote-command'; Exit = 0; Probe = 0 },
        @{ N = 6; Cmd = "ssh -F $cfgQuoted -o SessionType=none demo.invalid"; Tail = @('-o', 'SessionType=none', 'demo.invalid'); Reason = 'config-session-type'; Exit = 0; Probe = 0 },
        @{ N = 7; Cmd = "ssh -F $cfgQuoted -o RequestTTY=no demo.invalid"; Tail = @('-o', 'RequestTTY=no', 'demo.invalid'); Reason = 'config-requesttty-no'; Exit = 0; Probe = 0 },
        @{ N = 8; Cmd = "ssh -F $cfgQuoted aliasremote"; Tail = @('aliasremote'); Reason = 'config-remote-command'; Exit = 0; Probe = 1
            G = 'hostname aliasremote|forwardx11 no|requesttty auto|sessiontype default|remotecommand uptime' },
        @{ N = 9; Cmd = "ssh -F $cfgQuoted aliasnone"; Tail = @('aliasnone'); Reason = 'config-session-type'; Exit = 0; Probe = 1
            G = 'hostname aliasnone|forwardx11 no|requesttty auto|sessiontype none' },
        @{ N = 10; Cmd = "ssh -F $cfgQuoted demo.invalid -p 2222"; Tail = @('demo.invalid', '-p', '2222'); Reason = 'remote-command'; Exit = 255; Print = 'Password: '; Probe = 0 }
    )
    foreach ($c in $oneCases) {
        $name = 'p' + $c.N
        $sid = 's-r2o' + $c.N.ToString('00')
        $log = Join-Path $sandbox ("hostlog-$name.jsonl")
        Add-FakeProfile $name $c.Cmd
        Reset-TestHostEnv
        $env:WTOP_TESTHOST_LOG = $log
        $env:WTOP_TESTHOST_MODE = 'oneshot'
        if ($c.Print) { $env:WTOP_TESTHOST_PRINT = $c.Print }
        $env:WTOP_TESTHOST_EXIT = [string]$c.Exit
        if ($c.G) { $env:WTOP_TESTHOST_G = $c.G }
        Base-Env
        $r = Invoke-Wtop -WtopArgs @('--session-id', $sid, 'ssh', $name)
        $tag = "案例$($c.N) [$($c.Cmd)]"
        $recs = Read-JsonLines $log
        $runs = @($recs | Where-Object { $_.mode -eq 'run' })
        $probes = @($recs | Where-Object { $_.mode -eq 'probe' })
        $expRun = $keepAlive + @('-F', $cfg) + $c.Tail
        Check (-not $r.TimedOut -and $r.ExitCode -eq $c.Exit) "$tag 退出码 $($c.Exit) 且未超时" ("code=$($r.ExitCode) timedOut=$($r.TimedOut)")
        Check ($runs.Count -eq 1) "$tag 假 ssh 实际只被启动 1 次" ("runs=" + $runs.Count)
        Check ($runs.Count -ge 1 -and (SeqEq $runs[0].args $expRun)) "$tag 最终 argv = 保活四组 + 原始参数（逐项相同）" ("got=" + (($runs | ForEach-Object { $_.args }) -join ' | '))
        Check ($probes.Count -eq $c.Probe) "$tag -G probe 调用次数 = $($c.Probe)" ("probes=" + $probes.Count)
        if ($c.Probe -eq 1) {
            $expProbe = @('-G', '-F', $cfg) + $c.Tail
            Check ($probes.Count -ge 1 -and (SeqEq $probes[0].args $expProbe)) "$tag probe argv = -G + 原始参数（逐项相同）" ("got=" + (($probes | ForEach-Object { $_.args }) -join ' | '))
        }
        $ev = Read-JsonLines (Join-Path $dataHome "logs\diag\$sid.jsonl")
        $cs = @($ev | Where-Object { $_.event -eq 'ChildStarted' })
        $ar = @($ev | Where-Object { $_.event -eq 'AuthRequested' })
        $ad = @($ev | Where-Object { $_.event -eq 'AuthDeliveryResult' })
        $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
        $end = @($ev | Where-Object { $_.event -eq 'SessionEnded' })
        Check ($cs.Count -eq 1) "$tag ChildStarted 恰 1 次" ("n=" + $cs.Count)
        Check ($ar.Count -eq 0 -and $ad.Count -eq 0) "$tag OneShot 不代填：AuthRequested=0 且 AuthDeliveryResult=0（即使出现 Password: 提示）" ("AR=$($ar.Count) AD=$($ad.Count)")
        Check (@($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) "$tag 无 RetryScheduled（不重试）"
        $wantDec = if ($c.Exit -eq 255) { 'one-shot-mode' } else { 'exit-code-not-255' }
        Check ($dec.Count -eq 1 -and $dec[0].action -eq 'stop' -and $dec[0].reason -eq $wantDec) "$tag Decision=stop/$wantDec（恰 1 条）" ("n=$($dec.Count) a=$($dec[0].action) r=$($dec[0].reason)")
        Check ($end.Count -eq 1 -and $end[0].reason -eq $wantDec) "$tag SessionEnded 恰 1 条 reason=$wantDec" ("n=$($end.Count) r=$($end[0].reason)")
        $logText = if (Test-Path -LiteralPath (Join-Path $dataHome 'logs\wtop.log')) { Get-Content -LiteralPath (Join-Path $dataHome 'logs\wtop.log') -Raw -Encoding UTF8 } else { '' }
        Check ($logText -match "profile=$name .* kind=OneShot autoFill=False route=\S+ reason=$([regex]::Escape($c.Reason))") "$tag wtop.log 记 kind=OneShot / autoFill=False / reason=$($c.Reason)" ""
    }

    # ================= 1b. 跳板 -J：可保留手动连接，但 R2 阶段不自动填充/不自动重试 =================
    Write-Host '[1b] 跳板 -J：有效配置通过但多跳 → InteractiveSsh / route=jump / autoFill=False、autoRetry=False（只保留手动连接）' -ForegroundColor Cyan
    Add-FakeProfile 'p12' "ssh -F $cfgQuoted -J jump.invalid demo.invalid"
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_LOG = Join-Path $sandbox 'hostlog-p12.jsonl'
    $env:WTOP_TESTHOST_MODE = 'oneshot'; $env:WTOP_TESTHOST_PRINT = 'Password: '; $env:WTOP_TESTHOST_EXIT = '0'
    $env:WTOP_TESTHOST_G = 'hostname demo.invalid|forwardx11 no|requesttty auto|sessiontype default|proxyjump jump.invalid'
    Base-Env
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r2o12', 'ssh', 'p12')
    $recs = Read-JsonLines (Join-Path $sandbox 'hostlog-p12.jsonl')
    $runs = @($recs | Where-Object { $_.mode -eq 'run' })
    $probes = @($recs | Where-Object { $_.mode -eq 'probe' })
    $expRun = $keepAlive + @('-F', $cfg, '-J', 'jump.invalid', 'demo.invalid')
    Check (-not $r.TimedOut -and $r.ExitCode -eq 0) '跳板 -J：退出码 0 且未超时' ("code=$($r.ExitCode) timedOut=$($r.TimedOut)")
    Check ($runs.Count -eq 1 -and (SeqEq $runs[0].args $expRun)) '跳板 -J：argv = 保活四组 + 原始参数（-J 及目标逐项保留）' ("runs=$($runs.Count)")
    Check ($probes.Count -eq 1 -and (SeqEq $probes[0].args @('-G', '-F', $cfg, '-J', 'jump.invalid', 'demo.invalid'))) '跳板 -J：-G probe 恰 1 次，argv 与档案一致' ("n=$($probes.Count)")
    $ev = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2o12.jsonl')
    $req = @($ev | Where-Object { $_.event -eq 'Requested' })[0]
    Check ($req.commandKind -eq 'interactive' -and $req.route -eq 'jump') '跳板 -J：Requested 记 commandKind=interactive / route=jump' ("kind=$($req.commandKind) route=$($req.route)")
    Check (@($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) '跳板 -J：不自动填充（出现 Password: 仍无 AuthRequested）'
    Check (@($ev | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1 -and @($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) '跳板 -J：只启动 1 次、无 RetryScheduled（不自动重试）'
    $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
    Check ($dec.Count -eq 1 -and $dec[0].action -eq 'stop' -and $dec[0].reason -eq 'exit-code-not-255') '跳板 -J：Decision=stop/exit-code-not-255' ("a=$($dec[0].action) r=$($dec[0].reason)")
    $logText = Get-Content -LiteralPath (Join-Path $dataHome 'logs\wtop.log') -Raw -Encoding UTF8
    Check ($logText -match "profile=p12 .* kind=InteractiveSsh autoFill=False route=jump reason=jump-manual") '跳板 -J：wtop.log 记 kind=InteractiveSsh autoFill=False route=jump reason=jump-manual' ''

    # ================= 2. CLI 附加参数 → OneShot =================
    Write-Host '[2] CLI 附加参数（wtop ssh <档案> -p 2222）→ OneShot，不代填' -ForegroundColor Cyan
    Add-FakeProfile 'p11' "ssh -F $cfgQuoted demo.invalid"
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_LOG = Join-Path $sandbox 'hostlog-p11.jsonl'
    $env:WTOP_TESTHOST_MODE = 'oneshot'; $env:WTOP_TESTHOST_PRINT = 'Password: '; $env:WTOP_TESTHOST_EXIT = '255'
    Base-Env
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r2o11', 'ssh', 'p11', '-p', '2222')
    $recs = Read-JsonLines (Join-Path $sandbox 'hostlog-p11.jsonl')
    $runs = @($recs | Where-Object { $_.mode -eq 'run' })
    $expRun = $keepAlive + @('-F', $cfg, 'demo.invalid', '-p', '2222')
    Check (-not $r.TimedOut -and $r.ExitCode -eq 255) 'CLI 附加参数：退出码 255 且未超时' ("code=$($r.ExitCode)")
    Check ($runs.Count -eq 1 -and (SeqEq $runs[0].args $expRun)) 'CLI 附加参数：argv = 保活四组 + 档案命令 + 附加参数' ("got=" + (($runs | ForEach-Object { $_.args }) -join ' | '))
    Check (@($recs | Where-Object { $_.mode -eq 'probe' }).Count -eq 0) 'CLI 附加参数：不做 -G probe（不是受支持的交互结构）'
    $ev = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2o11.jsonl')
    $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
    Check (@($ev | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1 -and @($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) 'CLI 附加参数：ChildStarted=1、AuthRequested=0'
    Check ($dec.Count -eq 1 -and $dec[0].action -eq 'stop' -and $dec[0].reason -eq 'one-shot-mode') 'CLI 附加参数：Decision=stop/one-shot-mode（R1 起 OneShot 的结束原因；分类原因 extra-arguments 在 wtop.log）' ("a=$($dec[0].action) r=$($dec[0].reason)")
    $logText = Get-Content -LiteralPath (Join-Path $dataHome 'logs\wtop.log') -Raw -Encoding UTF8
    Check ($logText -match "profile=p11 .* kind=OneShot autoFill=False route=\S+ reason=extra-arguments") 'CLI 附加参数：wtop.log kind=OneShot autoFill=False reason=extra-arguments' ''

    # ================= 3. 正例：有效配置 → 真实注入（测试宿主只记布尔） =================
    Write-Host '[3] 正例：假 -G 给出有效交互配置 → Release 程序真实注入 Password + OTP（测试宿主只记布尔）' -ForegroundColor Cyan
    Add-FakeProfile 'q1' "ssh -F $cfgQuoted demo.invalid" $fakePw
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_LOG = Join-Path $sandbox 'hostlog-q1.jsonl'
    $env:WTOP_TESTHOST_MODE = 'interactive'
    $env:WTOP_TESTHOST_EXPECT_PASSWORD = $fakePw
    $env:WTOP_TESTHOST_RESULT = Join-Path $sandbox 'result-q1.jsonl'
    $env:WTOP_TESTHOST_EXIT = '0'
    Base-Env
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r2i01', 'ssh', 'q1')
    $recs = Read-JsonLines (Join-Path $sandbox 'hostlog-q1.jsonl')
    $runs = @($recs | Where-Object { $_.mode -eq 'run' })
    $probes = @($recs | Where-Object { $_.mode -eq 'probe' })
    Check (-not $r.TimedOut -and $r.ExitCode -eq 0) '正例：已核实交互配置 → 退出码 0 且未超时' ("code=$($r.ExitCode) timedOut=$($r.TimedOut)")
    Check ($probes.Count -eq 1 -and (SeqEq $probes[0].args @('-G', '-F', $cfg, 'demo.invalid'))) '正例：-G probe 恰 1 次，argv 与档案一致' ("n=$($probes.Count)")
    Check ($runs.Count -eq 1 -and (SeqEq $runs[0].args ($keepAlive + @('-F', $cfg, 'demo.invalid')))) '正例：假 ssh 只启动 1 次，argv = 保活四组 + 原始参数' ("runs=$($runs.Count)")
    $res = Read-JsonLines (Join-Path $sandbox 'result-q1.jsonl')
    $pwRes = @($res | Where-Object { $_.prompt -eq 'password' })[0]
    $otpRes = @($res | Where-Object { $_.prompt -eq 'otp' })[0]
    Check ($pwRes.got -eq $true -and $pwRes.matched -eq $true) '正例：测试宿主收到注入的密码（只记布尔 matched=True，未记录内容）' ("got=$($pwRes.got) matched=$($pwRes.matched)")
    Check ($otpRes.got -eq $true -and $otpRes.sixDigits -eq $true) '正例：测试宿主收到注入的验证码（只记布尔 sixDigits=True，未记录内容）' ("got=$($otpRes.got) six=$($otpRes.sixDigits)")
    $ev = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2i01.jsonl')
    $req = @($ev | Where-Object { $_.event -eq 'Requested' })[0]
    Check ($req.commandKind -eq 'interactive' -and $req.route -eq 'direct' -and $req.trusted -eq $false) '正例：Requested 记 commandKind=interactive / route=direct / trusted=false' ("kind=$($req.commandKind) route=$($req.route) trusted=$($req.trusted)")
    Check (@($ev | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) '正例：ChildStarted 恰 1 次'
    $ar = @($ev | Where-Object { $_.event -eq 'AuthRequested' })
    $ad = @($ev | Where-Object { $_.event -eq 'AuthDeliveryResult' })
    Check ($ar.Count -eq 2 -and @($ad | Where-Object { $_.action -eq 'written' }).Count -eq 2) '正例：AuthRequested=2（password+otp，phase=queued）且 2 次 AuthDeliveryResult action=written（本地完整写入）' ("AR=$($ar.Count) AD=$($ad.Count)")
    $evo = @($ev | Where-Object { $_.event -eq 'EvidenceObserved' })
    Check ($evo.Count -ge 1 -and $evo[0].source -eq 'terminal' -and $evo[0].trusted -eq $false) '正例：进入会话的证据标 source=terminal / trusted=false（终端文字线索，不是可信目标确认）' ("n=$($evo.Count)")
    Check (@($ev | Where-Object { $_.event -eq 'TargetConfirmed' }).Count -eq 0) '正例：没有伪造 TargetConfirmed（01/R1 无可信来源）'
    $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
    Check ($dec.Count -eq 1 -and $dec[0].action -eq 'stop' -and $dec[0].reason -eq 'exit-code-not-255') '正例：Decision=stop/exit-code-not-255（正常退出不重试）' ("a=$($dec[0].action) r=$($dec[0].reason)")
    Check (@($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) '正例：无 RetryScheduled'
    $logText = Get-Content -LiteralPath (Join-Path $dataHome 'logs\wtop.log') -Raw -Encoding UTF8
    Check ($logText -match "profile=q1 .* kind=InteractiveSsh autoFill=True route=direct reason=interactive-verified") '正例：wtop.log kind=InteractiveSsh autoFill=True route=direct reason=interactive-verified' ''

    # ================= 3c. WTOP_RECONNECT=0：只停自动重试，不停自动填写（R4-A9） =================
    Write-Host '[3c] WTOP_RECONNECT=0：已验证交互仍注入 2 次；exit 255 → Decision=stop/auto-reconnect-off（禁重试 ≠ 禁代填）' -ForegroundColor Cyan
    Add-FakeProfile 'q4' "ssh -F $cfgQuoted demo.invalid" $fakePw
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_LOG = Join-Path $sandbox 'hostlog-q4.jsonl'
    $env:WTOP_TESTHOST_MODE = 'interactive'
    $env:WTOP_TESTHOST_EXPECT_PASSWORD = $fakePw
    $env:WTOP_TESTHOST_RESULT = Join-Path $sandbox 'result-q4.jsonl'
    $env:WTOP_TESTHOST_EXIT = '255'
    Base-Env
    $env:WTOP_RECONNECT = '0'
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r2i04', 'ssh', 'q4')
    $recs = Read-JsonLines (Join-Path $sandbox 'hostlog-q4.jsonl')
    $runs = @($recs | Where-Object { $_.mode -eq 'run' })
    $res = Read-JsonLines (Join-Path $sandbox 'result-q4.jsonl')
    $pwRes = @($res | Where-Object { $_.prompt -eq 'password' })[0]
    $otpRes = @($res | Where-Object { $_.prompt -eq 'otp' })[0]
    Check (-not $r.TimedOut -and $r.ExitCode -eq 255) 'R4/A9 WTOP_RECONNECT=0：仍按原退出码 255 结束' ("code=$($r.ExitCode)")
    Check ($runs.Count -eq 1) 'R4/A9 WTOP_RECONNECT=0：只启动 1 次（不自动重试）' ("runs=$($runs.Count)")
    Check ($pwRes.matched -eq $true -and $otpRes.sixDigits -eq $true) 'R4/A9 WTOP_RECONNECT=0：自动填写仍照常发生（密码与验证码都被测试宿主收到）'
    $ev = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2i04.jsonl')
    $ad = @($ev | Where-Object { $_.event -eq 'AuthDeliveryResult' })
    Check (@($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 2 -and @($ad | Where-Object { $_.action -eq 'written' }).Count -eq 2) 'R4/A9 WTOP_RECONNECT=0：AuthRequested=2 / written=2（禁重试不等于禁代填）' ("AR=$(@($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count) written=$(@($ad | Where-Object { $_.action -eq 'written' }).Count)")
    $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
    Check ($dec.Count -eq 1 -and $dec[0].action -eq 'stop' -and $dec[0].reason -eq 'auto-reconnect-off') 'R4/A9 WTOP_RECONNECT=0：Decision=stop/auto-reconnect-off（开关生效）' ("a=$($dec[0].action) r=$($dec[0].reason)")
    Check (@($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) 'R4/A9 WTOP_RECONNECT=0：无 RetryScheduled'

    # ================= 4. 已核实交互 + exit 255：保守判断不被跳过 =================
    Write-Host '[4] 已核实交互但退出 255：写流程真实发生，但无可信证据 → Decision=manual、不排队重试、只启动 1 次' -ForegroundColor Cyan
    Add-FakeProfile 'q2' "ssh -F $cfgQuoted demo.invalid" $fakePw
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_LOG = Join-Path $sandbox 'hostlog-q2.jsonl'
    $env:WTOP_TESTHOST_MODE = 'interactive'
    $env:WTOP_TESTHOST_EXPECT_PASSWORD = $fakePw
    $env:WTOP_TESTHOST_RESULT = Join-Path $sandbox 'result-q2.jsonl'
    $env:WTOP_TESTHOST_EXIT = '255'
    Base-Env
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r2i02', 'ssh', 'q2')
    $recs = Read-JsonLines (Join-Path $sandbox 'hostlog-q2.jsonl')
    $runs = @($recs | Where-Object { $_.mode -eq 'run' })
    $res = Read-JsonLines (Join-Path $sandbox 'result-q2.jsonl')
    $pwRes = @($res | Where-Object { $_.prompt -eq 'password' })[0]
    $otpRes = @($res | Where-Object { $_.prompt -eq 'otp' })[0]
    Check (-not $r.TimedOut -and $r.ExitCode -eq 255) '保守例：退出码 255 且未超时' ("code=$($r.ExitCode) timedOut=$($r.TimedOut)")
    Check ($runs.Count -eq 1) '保守例：假 ssh 只启动 1 次（不自动重试）' ("runs=$($runs.Count)")
    Check ($pwRes.matched -eq $true -and $otpRes.sixDigits -eq $true) '保守例：模拟交互写入流程仍真实发生（测试宿主布尔结果）'
    $ev = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2i02.jsonl')
    $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
    $end = @($ev | Where-Object { $_.event -eq 'SessionEnded' })
    Check (@($ev | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1) '保守例：ChildStarted 恰 1 次'
    Check ($dec.Count -eq 1 -and $dec[0].action -eq 'manual' -and $dec[0].reason -in @('cleanup-unconfirmed', 'cleanup-failed', 'terminal-evidence-only', 'cause-unconfirmed', 'unknown-cause')) '保守例：Decision=manual（无可信证据不重开；原因属保守集合）' ("a=$($dec[0].action) r=$($dec[0].reason)")
    Check (@($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) '保守例：无 RetryScheduled'
    Check ($end.Count -eq 1 -and $end[0].reason -eq $dec[0].reason) '保守例：SessionEnded 恰 1 条且与 Decision 同原因' ("n=$($end.Count) r=$($end[0].reason)")

    # ================= 5. 未知配置 → InteractiveSsh 但仅手动连接 =================
    Write-Host '[5] 未知配置（假 -G 失败）：InteractiveSsh + AutoFill=False → 只保留手动连接（不代填）' -ForegroundColor Cyan
    Add-FakeProfile 'q3' "ssh -F $cfgQuoted demo.invalid" $fakePw
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_LOG = Join-Path $sandbox 'hostlog-q3.jsonl'
    $env:WTOP_TESTHOST_MODE = 'oneshot'; $env:WTOP_TESTHOST_PRINT = 'Password: '; $env:WTOP_TESTHOST_EXIT = '255'; $env:WTOP_TESTHOST_G = 'FAIL'
    Base-Env
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r2i03', 'ssh', 'q3')
    $recs = Read-JsonLines (Join-Path $sandbox 'hostlog-q3.jsonl')
    $runs = @($recs | Where-Object { $_.mode -eq 'run' })
    Check (-not $r.TimedOut -and $r.ExitCode -eq 255) '未知配置：仍保留手动连接（运行 1 次、退出 255）' ("code=$($r.ExitCode)")
    Check ($runs.Count -eq 1 -and (SeqEq $runs[0].args ($keepAlive + @('-F', $cfg, 'demo.invalid')))) '未知配置：仍按原 argv 启动（不删参数）' ("runs=$($runs.Count)")
    $ev = Read-JsonLines (Join-Path $dataHome 'logs\diag\s-r2i03.jsonl')
    $req = @($ev | Where-Object { $_.event -eq 'Requested' })[0]
    Check ($req.commandKind -eq 'interactive') '未知配置：命令类型仍是 interactive（候选）' ("kind=$($req.commandKind)")
    Check (@($ev | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) '未知配置：AutoFill=False → AuthRequested=0（即使出现 Password: 提示）'
    $logText = Get-Content -LiteralPath (Join-Path $dataHome 'logs\wtop.log') -Raw -Encoding UTF8
    Check ($logText -match 'manual connect only' -and $logText -match "profile=q3 .* kind=InteractiveSsh autoFill=False") '未知配置：wtop.log 记 manual connect only / autoFill=False' ''
    $dec = @($ev | Where-Object { $_.event -eq 'Decision' })
    Check ($dec.Count -eq 1 -and $dec[0].action -eq 'manual' -and @($ev | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) '未知配置：Decision=manual、无 RetryScheduled（未验证配置不重试）' ("a=$($dec[0].action) r=$($dec[0].reason)")

    # ================= 6. 运行日志不含命令/参数/路径/密码 =================
    Write-Host '[6] 运行日志边界：wtop.log 与 diag 不出现命令参数/配置路径/保活参数/虚构密码' -ForegroundColor Cyan
    $logs = Get-ChildItem -LiteralPath (Join-Path $dataHome 'logs') -Recurse -File -Force
    $allText = ($logs | ForEach-Object { Get-Content -LiteralPath $_.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue }) -join "`n"
    $leaks = @()
    foreach ($needle in @('demo.invalid', 'ServerAliveInterval', $cfgDir, $fakePw, 'aliasremote', 'aliasnone')) {
        if ($allText.Contains($needle)) { $leaks += $needle }
    }
    Check ($leaks.Count -eq 0) '日志不含命令目标/参数名/配置路径/虚构密码' ("leak=" + ($leaks -join ','))
    Check ($allText.Length -gt 0) '确实读到了日志（非空）' ("n=$($allText.Length)")
    Check (-not $allText.Contains('TargetConfirmed')) '日志中没有伪造 TargetConfirmed（01/R1 无可信来源）'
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
    Write-Host ("R2 命令分类验证异常中止：" + $abortError.Exception.Message) -ForegroundColor Red
    exit 1
}
Write-Host ''
if ($fail -eq 0) { Write-Host ("R2 命令分类验证全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("R2 命令分类验证失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
