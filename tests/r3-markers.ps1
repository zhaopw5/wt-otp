#Requires -Version 7.0
<#
  R3 标记测试（docs/01 日志边界；临时 WTOP_HOME + 假档案 + 假对端/测试宿主；不碰真实档案/账号/用户日志/真实 %TEMP%）：
    六类虚构标记（互不相同、GUID 派生）：
      Gui   在 GUI 启动的 WTOP_HOME 目录名里（验证 gui.log 不打印 home 路径）
      Crash 作为 GUI 受控异常的消息文本（验证 LogCrash 只记类别+错误码，不写异常原文/堆栈）
      Tmp   在测试专用 TEMP 目录名里（验证临时日志路径/内容不写进 GUI 日志；临时错误日志只落在测试专用 tmp）
      Cli   在 CLI 命令参数 + 假对端终端文本里（验证 wtop.log / diag 不记命令参数/提示/远端正文）
      Conn  在假 ssh 的“连接失败”输出里（验证传输故障只记类别，不记原文）
      Roll  在诊断滚动会话的命令参数/终端文本里（验证旋转出的 .jsonl.1 与新文件都不含标记）
    做法：先把所有标记写进一个临时正对照文件并扫描（证明扫描器有效），随后删除正对照；再扫描实际产生的每类文件。
    脚本没跑的路径在末尾明确写“未测”，没有对应功能写“不适用”。脚本独立进程运行；环境变量在最外层 finally 恢复；
    临时目录在项目内 .tmp-r3markers-<GUID>（.gitignore 已忽略）；每次 wtop/GUI 调用有硬超时，只结束本脚本启动的进程。
  用法： pwsh -NoProfile -File .\tests\r3-markers.ps1   （需先 dotnet build .\wtop.csproj -c Release；GUI/测试宿主按需编译）
#>
param([switch]$ForceAbort)
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$wtop = Join-Path $proj 'bin\Release\net10.0\win-x64\wtop.exe'
$gui = Join-Path $proj 'gui\bin\Release\net10.0-windows\win-x64\wtop-gui.exe'
$hostDir = Join-Path $proj 'tests\WTOP.TestHost\bin\Release\net10.0\win-x64'
if (-not (Test-Path -LiteralPath $wtop)) { throw "先编译：dotnet build .\wtop.csproj -c Release（找不到 $wtop）" }
if (-not (Test-Path -LiteralPath $gui)) {
    & dotnet build (Join-Path $proj 'gui\wtop-gui.csproj') -c Release -v q 2>&1 | Out-Null
    if (-not (Test-Path -LiteralPath $gui)) { throw "GUI 编译失败：dotnet build .\gui\wtop-gui.csproj -c Release" }
}
if (-not (Test-Path -LiteralPath (Join-Path $hostDir 'WTOP.TestHost.exe'))) {
    & dotnet build (Join-Path $proj 'tests\WTOP.TestHost\WTOP.TestHost.csproj') -c Release -v q 2>&1 | Out-Null
    if (-not (Test-Path -LiteralPath (Join-Path $hostDir 'WTOP.TestHost.exe'))) { throw "测试宿主编译失败" }
}

$envNames = @(
    'WTOP_HOME', 'WTOP_DIAG', 'WTOP_RECONNECT', 'WTOP_RECONNECT_MAX', 'WTOP_NODE_OPTIMIZE', 'WTOP_RETRY_JITTER', 'WTOP_TEST_FORCE_INTERACTIVE',
    'WTOP_TEST_LOG_PAUSE', 'WTOP_TESTHOST_LOG', 'WTOP_TESTHOST_G', 'WTOP_TESTHOST_MODE', 'WTOP_TESTHOST_PRINT', 'WTOP_TESTHOST_EXIT', 'PATH'
)
$saved = @{}
foreach ($n in $envNames) { $saved[$n] = [Environment]::GetEnvironmentVariable($n, 'Process') }
function Restore-Env {
    foreach ($n in $envNames) {
        if ($null -eq $saved[$n]) { Remove-Item -LiteralPath ("Env:" + $n) -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($n, $saved[$n], 'Process') }
    }
}
function Reset-TestHostEnv {
    foreach ($n in 'WTOP_TESTHOST_G', 'WTOP_TESTHOST_MODE', 'WTOP_TESTHOST_PRINT', 'WTOP_TESTHOST_EXIT', 'WTOP_TESTHOST_LOG') {
        Remove-Item -LiteralPath ("Env:" + $n) -ErrorAction SilentlyContinue
    }
}

$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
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
    if ($timedOut) { try { $p.Kill($true) } catch { }; try { $null = $p.WaitForExit(3000) } catch { } }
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
function Scan-Markers([string[]]$files, [string[]]$markers) {
    $hits = @{}
    foreach ($mk in $markers) { $hits[$mk] = 0 }
    foreach ($f in $files) {
        if (-not (Test-Path -LiteralPath $f)) { continue }
        $txt = [IO.File]::ReadAllText($f, [Text.Encoding]::UTF8)
        foreach ($mk in $markers) { if ($txt.Contains($mk)) { $hits[$mk]++ } }
    }
    return $hits
}
function LogFiles([string]$dataHome) {
    $d = Join-Path $dataHome 'logs'
    if (-not (Test-Path -LiteralPath $d)) { return @() }
    return @(Get-ChildItem -LiteralPath $d -Recurse -File -Force | ForEach-Object { $_.FullName })
}
function Start-Gui([string]$homeDir, [string]$throwMarker, [string]$tmpDir) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($gui)
    $psi.UseShellExecute = $false
    $psi.Environment['WTOP_HOME'] = $homeDir
    $psi.Environment['WTOP_DIAG'] = '0'
    $psi.Environment['TEMP'] = $tmpDir
    $psi.Environment['TMP'] = $tmpDir
    if ($throwMarker) { $psi.Environment['WTOP_TEST_GUI_THROW'] = $throwMarker } else { $psi.Environment.Remove('WTOP_TEST_GUI_THROW') | Out-Null }
    return [System.Diagnostics.Process]::Start($psi)
}
function Wait-FileMatch([string]$path, [string]$pattern, [int]$timeoutSec = 25) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path -LiteralPath $path) {
            $t = Get-Content -LiteralPath $path -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
            if ($t -and $t -match $pattern) { return $true }
        }
        Start-Sleep -Milliseconds 250
    }
    return $false
}

$sandbox = Join-Path $proj ('.tmp-r3markers-' + [guid]::NewGuid().ToString('N').Substring(0, 10))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $sandbox 'tmp') -Force | Out-Null
$abortError = $null
try {
    if ($ForceAbort) {
        $env:WTOP_HOME = Join-Path $sandbox 'forced-home'
        $env:WTOP_TEST_LOG_PAUSE = '1'
        $env:WTOP_DIAG = '1'
        $env:PATH = $sandbox + ';' + $saved['PATH']
        throw [System.OperationCanceledException]::new('forced abort (env restore check)')
    }

    $g = [guid]::NewGuid().ToString('N').Substring(0, 8)
    $M = @{
        Gui = 'MG-' + $g; Crash = 'MC-' + $g; Tmp = 'MT-' + $g; Cli = 'MCLI-' + $g; Conn = 'MCONN-' + $g; Roll = 'MROLL-' + $g
    }
    $allMarkers = @($M.Gui, $M.Crash, $M.Tmp, $M.Cli, $M.Conn, $M.Roll)
    $tmpDir = Join-Path $sandbox ('tmp-' + $M.Tmp)
    New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null

    # ================= 1. 正对照：扫描器确实能发现标记 =================
    Write-Host '[1] 正对照：扫描器先在临时夹具里发现全部六个标记，然后移除夹具' -ForegroundColor Cyan
    $probeDir = Join-Path $sandbox 'probe'
    New-Item -ItemType Directory -Path $probeDir -Force | Out-Null
    $probeFiles = @()
    for ($i = 0; $i -lt $allMarkers.Count; $i++) {
        $pf = Join-Path $probeDir ("probe-$i.txt")
        Set-Content -LiteralPath $pf -Value ("prefix " + $allMarkers[$i] + " suffix") -Encoding UTF8
        $probeFiles += $pf
    }
    $probeHits = Scan-Markers -files $probeFiles -markers $allMarkers
    $probeOk = $true
    foreach ($mk in $allMarkers) { if ($probeHits[$mk] -lt 1) { $probeOk = $false } }
    Check $probeOk '正对照：扫描器在 6 个临时夹具文件中发现各自标记（证明扫描逻辑有效）' (($allMarkers | ForEach-Object { "$_=$($probeHits[$_])" }) -join ' ')
    Remove-Item -LiteralPath $probeDir -Recurse -Force
    Check (-not (Test-Path -LiteralPath $probeDir)) '正对照夹具已移除'

    # ================= 2. GUI 启动：不打印 home 路径 =================
    Write-Host '[2] GUI 启动：gui.log 不写 home 路径（标记在 WTOP_HOME 目录名里）' -ForegroundColor Cyan
    $homeGui = Join-Path $sandbox ('home-' + $M.Gui)
    New-Item -ItemType Directory -Path $homeGui -Force | Out-Null
    $p = Start-Gui $homeGui '' $tmpDir
    try {
        $guiLog = Join-Path $homeGui 'logs\gui.log'
        $okStart = Wait-FileMatch $guiLog 'manager start: profiles='
        Check $okStart 'GUI 在隔离 WTOP_HOME 下启动并写出 manager start 日志' ''
        Start-Sleep -Milliseconds 300
        $t = if (Test-Path -LiteralPath $guiLog) { Get-Content -LiteralPath $guiLog -Raw -Encoding UTF8 } else { '' }
        Check ($t -match 'manager start: profiles=\d+') 'gui.log 的启动行只含档案数量'
        Check (-not $t.Contains($M.Gui)) 'GUI 启动：gui.log 不含 home 路径标记' ''
        Check (-not $t.Contains('home=') -and -not $t.Contains('C:\Users\')) 'GUI 启动：gui.log 没有 home= 字段 / 本机用户路径' ''
    }
    finally {
        try { $p.Kill() } catch { }
        try { [void]$p.WaitForExit(3000) } catch { }
    }

    # ================= 3. GUI 受控异常 + 临时日志 =================
    Write-Host '[3] GUI 受控异常：LogCrash 只记类别+错误码；临时错误日志落在测试专用 tmp；两者都不含异常原文/路径' -ForegroundColor Cyan
    $homeCrash = Join-Path $sandbox 'home-crash'
    New-Item -ItemType Directory -Path $homeCrash -Force | Out-Null
    Remove-Item -LiteralPath (Join-Path $tmpDir 'wt-otp-gui-error.log') -Force -ErrorAction SilentlyContinue
    $p = Start-Gui $homeCrash $M.Crash $tmpDir
    $crashRunning = $false
    try {
        $guiLog = Join-Path $homeCrash 'logs\gui.log'
        $okCrash = Wait-FileMatch $guiLog 'unhandled exception: invalidop errorCode=0'
        Start-Sleep -Milliseconds 400
        $crashRunning = -not $p.HasExited
        Check $okCrash '受控异常被 UI 线程异常处理捕获并写入 gui.log（invalidop errorCode=0）' ''
        Check $crashRunning '受控异常后 GUI 进程仍在运行（由 ThreadException 捕获，不是致命崩溃）' ''
        $t = if (Test-Path -LiteralPath $guiLog) { Get-Content -LiteralPath $guiLog -Raw -Encoding UTF8 } else { '' }
        Check (-not $t.Contains($M.Crash) -and -not $t.Contains('   at ') -and -not $t.Contains('InvalidOperationException')) 'gui.log：没有异常原文/标记/堆栈（只有类别+错误码）' ''
        Check (-not $t.Contains($M.Tmp)) 'gui.log：没有测试 TEMP 路径标记' ''
        $te = Join-Path $tmpDir 'wt-otp-gui-error.log'
        Check (Test-Path -LiteralPath $te) '临时错误日志确实落在本测试专用 TEMP 目录（不触碰用户真实 %TEMP%）'
        $tt = if (Test-Path -LiteralPath $te) { Get-Content -LiteralPath $te -Raw -Encoding UTF8 } else { '' }
        Check ($tt -match 'unhandled exception: invalidop errorCode=0' -and -not $tt.Contains($M.Crash) -and -not $tt.Contains('   at ') -and -not $tt.Contains($M.Tmp)) '临时错误日志：只有类别+错误码，没有异常原文/标记/堆栈/TEMP 路径' ''
    }
    finally {
        try { $p.Kill() } catch { }
        try { [void]$p.WaitForExit(3000) } catch { }
    }

    # ================= 3b. GUI 发起 + 启动程序失败（wtop.exe 缺失）=================
    Write-Host '[3b] GUI 发起（source=gui/phase=initiated）+ 启动程序失败（SessionEnded reason=gui-start-failed）' -ForegroundColor Cyan
    $guiCopy = Join-Path $sandbox 'guinocli'
    Copy-Item -Path (Split-Path $gui) -Destination $guiCopy -Recurse -Force
    Remove-Item -LiteralPath (Join-Path $guiCopy 'wtop.exe') -Force
    $homeGuiFail = Join-Path $sandbox ('home-' + $M.Gui + '-nocli')
    New-Item -ItemType Directory -Path $homeGuiFail -Force | Out-Null
    $env:WTOP_HOME = $homeGuiFail; $env:WTOP_DIAG = '0'
    $r = Invoke-Wtop -WtopArgs @('add', 'gui1', '--secret', 'JBSWY3DPEHPK3PXP', '--account', 'fakeuser', '--issuer', 'FAKE', '--host', 'demo.invalid') -TimeoutMs 30000
    if ($r.ExitCode -ne 0) { throw "add gui1 失败 code=$($r.ExitCode)" }
    $psi = [System.Diagnostics.ProcessStartInfo]::new((Join-Path $guiCopy 'wtop-gui.exe'))
    $psi.UseShellExecute = $false
    $psi.ArgumentList.Add('--connect'); $psi.ArgumentList.Add('gui1')
    $psi.Environment['WTOP_HOME'] = $homeGuiFail
    $psi.Environment['WTOP_DIAG'] = '1'
    $psi.Environment['TEMP'] = $tmpDir
    $psi.Environment['TMP'] = $tmpDir
    $p = [System.Diagnostics.Process]::Start($psi)
    try {
        $guiDiagDir = Join-Path $homeGuiFail 'logs\diag'
        $deadline = (Get-Date).AddSeconds(25)
        $guiEv = @()
        while ((Get-Date) -lt $deadline) {
            if (Test-Path -LiteralPath $guiDiagDir) {
                $gf = Get-ChildItem -LiteralPath $guiDiagDir -Filter '*.jsonl' -File -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($gf) { $guiEv = Read-JsonLines $gf.FullName; if (@($guiEv | Where-Object { $_.event -eq 'SessionEnded' }).Count -ge 1) { break } }
            }
            Start-Sleep -Milliseconds 250
        }
        $greq = @($guiEv | Where-Object { $_.event -eq 'Requested' })
        $gend = @($guiEv | Where-Object { $_.event -eq 'SessionEnded' })
        $gsrc = if ($greq.Count -gt 0) { "$($greq[0].source)/$($greq[0].phase)" } else { 'none' }
        Check ($greq.Count -eq 1 -and $greq[0].source -eq 'gui' -and $greq[0].phase -eq 'initiated') 'GUI 发起：Requested 记 source=gui / phase=initiated' ("n=$($greq.Count) $gsrc")
        $gwhy = if ($gend.Count -gt 0) { "$($gend[0].reason)/$($gend[0].source)" } else { 'none' }
        Check ($gend.Count -eq 1 -and $gend[0].reason -eq 'gui-start-failed' -and $gend[0].source -eq 'gui') 'GUI 启动程序失败：SessionEnded 记 reason=gui-start-failed / source=gui' ("n=$($gend.Count) $gwhy")
        $guiLogF = Join-Path $homeGuiFail 'logs\gui.log'
        $tgf = if (Test-Path -LiteralPath $guiLogF) { Get-Content -LiteralPath $guiLogF -Raw -Encoding UTF8 } else { '' }
        Check (-not $tgf.Contains($M.Gui)) 'GUI 启动失败：gui.log 仍不含 home 路径标记' ''
    }
    finally {
        try { $p.Kill() } catch { }
        try { [void]$p.WaitForExit(3000) } catch { }
    }

    # 页外夹具：假对端脚本（CLI/滚动/慢日志共用；打印标记提示/正文后退出）
    $peer = Join-Path $sandbox 'peer-marker.ps1'
    $peerSrc = @'
param([string]$marker)
$out = [Console]::Out
$out.Write("Password: "); $out.Flush()
$out.Write("`r`nLast login: Fri Dec 19 13:00:00 2026 from 1.2.3.4`r`n remote output " + $marker + " Connection timed out`r`n[user@fakehost ~]$ "); $out.Flush()
Start-Sleep -Milliseconds 400
exit 0
'@
    Set-Content -LiteralPath $peer -Value $peerSrc -Encoding UTF8

    function Add-Profile([string]$homeDir, [string]$name, [string]$command) {
        $env:WTOP_HOME = $homeDir; $env:WTOP_DIAG = '0'
        $a = @('add', $name, '--secret', 'JBSWY3DPEHPK3PXP', '--account', 'fakeuser', '--issuer', 'FAKE')
        if ($command) { $a += @('--command', $command) }
        $r = Invoke-Wtop -WtopArgs $a -TimeoutMs 30000
        if ($r.ExitCode -ne 0) { throw "add 失败 name=$name code=$($r.ExitCode)" }
    }
    function Base-CliEnv([string]$homeDir, [string]$sid) {
        $env:WTOP_HOME = $homeDir; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT = '1'; $env:WTOP_RECONNECT_MAX = '0'
        $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RETRY_JITTER = '0'
        Remove-Item Env:WTOP_TEST_FORCE_INTERACTIVE -ErrorAction SilentlyContinue
        Remove-Item Env:WTOP_TEST_LOG_PAUSE -ErrorAction SilentlyContinue
    }

    # ================= 4. CLI：命令参数 + 终端文本标记 =================
    Write-Host '[4] CLI 参数/文本标记：wtop.log 与 diag 不含命令参数、提示/远端正文、密码/种子、本机路径' -ForegroundColor Cyan
    $homeCli = Join-Path $sandbox 'home-cli'
    New-Item -ItemType Directory -Path $homeCli -Force | Out-Null
    Add-Profile $homeCli 'fake' ''
    Base-CliEnv $homeCli ''
    $r = Invoke-Wtop -WtopArgs @('run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $peer, $M.Cli)
    Check (-not $r.TimedOut -and $r.ExitCode -eq 0) 'CLI 假对端会话正常结束（exit 0）' "code=$($r.ExitCode)"
    $cliLogs = LogFiles $homeCli
    $diagCli = Get-ChildItem -LiteralPath (Join-Path $homeCli 'logs\diag') -Filter '*.jsonl' -File | Select-Object -First 1
    $ev = if ($diagCli) { Read-JsonLines $diagCli.FullName } else { @() }
    Check (@($ev | Where-Object { $_.event -eq 'TransportFault' -and $_.transport -eq 'timeout' }).Count -ge 1) 'CLI 远端正文里的 Connection timed out 归为 TransportFault=timeout（只记类别）'
    $h = Scan-Markers -files $cliLogs -markers @($M.Cli)
    Check ($h[$M.Cli] -eq 0) 'CLI 标记（命令参数/提示/远端正文）没有出现在任何 wtop.log / diag 文件里' ("hits=$($h[$M.Cli])")
    $cliText = ($cliLogs | ForEach-Object { Get-Content -LiteralPath $_ -Raw -Encoding UTF8 -ErrorAction SilentlyContinue }) -join "`n"
    Check (-not $cliText.Contains('pwsh -NoProfile') -and -not $cliText.Contains('JBSWY3DPEHPK3PXP') -and -not $cliText.Contains('C:\Users\')) 'CLI 日志：没有原始命令行/种子/本机用户路径' ''
    Check (@($ev | Where-Object { $_.event -eq 'Requested' -and $_.source -eq 'cli' -and $_.phase -eq 'initiated' }).Count -eq 1) 'CLI 直接启动（不带 --session-id）：Requested 记 source=cli / phase=initiated' ("$(@($ev | Where-Object { $_.event -eq 'Requested' })[0].source)/$(@($ev | Where-Object { $_.event -eq 'Requested' })[0].phase)")

    # ================= 4b. 创建子进程失败：没有虚假 ChildStarted/ChildExited，CleanupDone → Decision → SessionEnded =================
    Write-Host '[4b] 创建子进程失败（不存在的 exe）：无 ChildStarted/ChildExited；CleanupDone 先于 Decision；SessionEnded 最后；本地错误码 1' -ForegroundColor Cyan
    Add-Profile $homeCli 'r3bad' ("r3-missing-" + $g + ".exe --flag")
    Base-CliEnv $homeCli ''
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r3bad001', 'ssh', 'r3bad')
    Check (-not $r.TimedOut -and $r.ExitCode -eq 1) '创建失败：退出码 1（本地错误，不按 0/255 处理）' "code=$($r.ExitCode)"
    $badEv = Read-JsonLines (Join-Path $homeCli 'logs\diag\s-r3bad001.jsonl')
    $badNames = @($badEv | ForEach-Object { $_.event })
    Check (($badNames -notcontains 'ChildStarted') -and ($badNames -notcontains 'ChildExited')) '创建失败：没有虚假的 ChildStarted / ChildExited' (($badNames | Sort-Object -Unique) -join ',')
    $badSeq = @($badEv | Where-Object { $_.event -in 'CleanupDone', 'Decision', 'SessionEnded' } | ForEach-Object { $_.event })
    Check (($badSeq -join '>') -eq 'CleanupDone>Decision>SessionEnded') '创建失败：清理结果先于 Decision，SessionEnded 最后' ($badSeq -join '>')
    $badDec = @($badEv | Where-Object { $_.event -eq 'Decision' })
    Check ($badDec.Count -eq 1 -and $badDec[0].action -eq 'manual' -and $badDec[0].reason -eq 'local-error') '创建失败：Decision=manual/local-error（恰 1 条）' ("a=$($badDec[0].action) r=$($badDec[0].reason)")
    $badEnd = @($badEv | Where-Object { $_.event -eq 'SessionEnded' })
    Check ($badEnd.Count -eq 1 -and $badEnd[0].reason -eq 'local-error') '创建失败：SessionEnded 恰 1 条（reason=local-error）' ("n=$($badEnd.Count) r=$($badEnd[0].reason)")

    # ================= 5. 连接失败（假 ssh 输出带标记）=================
    Write-Host '[5] 连接失败：传输故障只记类别（refused），不记假 ssh 的错误原文/目标' -ForegroundColor Cyan
    $homeConn = Join-Path $sandbox 'home-conn'
    New-Item -ItemType Directory -Path $homeConn -Force | Out-Null
    $fakeBin = Join-Path $sandbox 'fakebin'
    New-Item -ItemType Directory -Path $fakeBin -Force | Out-Null
    Copy-Item -Path (Join-Path $hostDir '*') -Destination $fakeBin -Force
    Copy-Item -LiteralPath (Join-Path $fakeBin 'WTOP.TestHost.exe') -Destination (Join-Path $fakeBin 'ssh.exe') -Force
    $cfgDir = Join-Path $sandbox 'cfg dir'
    New-Item -ItemType Directory -Path $cfgDir -Force | Out-Null
    $cfg = Join-Path $cfgDir 'empty.config'
    Set-Content -LiteralPath $cfg -Value '# isolated config (R3 test); no real hosts' -Encoding ascii
    Add-Profile $homeConn 'r3conn' "ssh -F `"$cfg`" demo.invalid"
    Reset-TestHostEnv
    $env:WTOP_TESTHOST_MODE = 'oneshot'
    $env:WTOP_TESTHOST_EXIT = '255'
    $env:WTOP_TESTHOST_PRINT = "ssh: connect to host $($M.Conn).invalid port 22: Connection refused`r`n"
    $env:PATH = $fakeBin + ';' + $saved['PATH']
    Base-CliEnv $homeConn ''
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r3conn01', 'ssh', 'r3conn')
    $env:PATH = $saved['PATH']
    Check (-not $r.TimedOut -and $r.ExitCode -eq 255) '连接失败：返回 255 且未超时' "code=$($r.ExitCode)"
    $connEv = Read-JsonLines (Join-Path $homeConn 'logs\diag\s-r3conn01.jsonl')
    $connLogs = LogFiles $homeConn
    Check (@($connEv | Where-Object { $_.event -eq 'TransportFault' -and $_.transport -eq 'refused' }).Count -eq 1) '连接失败：TransportFault=refused（只记类别）'
    Check (@($connEv | Where-Object { $_.event -eq 'ChildStarted' }).Count -eq 1 -and @($connEv | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0 -and @($connEv | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 0) '连接失败：只启动 1 次、无 RetryScheduled、无 AuthRequested（没有误代填）'
    $h = Scan-Markers -files $connLogs -markers @($M.Conn)
    Check ($h[$M.Conn] -eq 0) '连接失败：假 ssh 错误原文里的标记没有出现在 wtop.log / diag' ("hits=$($h[$M.Conn])")
    $connText = ($connLogs | ForEach-Object { Get-Content -LiteralPath $_ -Raw -Encoding UTF8 -ErrorAction SilentlyContinue }) -join "`n"
    Check (-not $connText.Contains('demo.invalid') -and -not $connText.Contains($cfgDir) -and -not $connText.Contains('ServerAliveInterval')) '连接失败：日志里没有目标/配置路径/保活参数' ''

    # ================= 6. 诊断滚动日志 =================
    Write-Host '[6] 诊断滚动：预置 >1MB 的会话日志 → 首次写入触发旋转；新文件与 .jsonl.1 都不含标记' -ForegroundColor Cyan
    $homeRoll = Join-Path $sandbox 'home-roll'
    New-Item -ItemType Directory -Path $homeRoll -Force | Out-Null
    Add-Profile $homeRoll 'fake' ''
    $rollDir = Join-Path $homeRoll 'logs\diag'
    New-Item -ItemType Directory -Path $rollDir -Force | Out-Null
    $rollFile = Join-Path $rollDir 's-r3roll01.jsonl'
    $sb = New-Object System.Text.StringBuilder
    $fillLine = '{"schema":1,"fill":"' + ('x' * 200) + '"}' + "`n"
    for ($i = 0; $i -lt 5150; $i++) { [void]$sb.Append($fillLine) }
    [IO.File]::WriteAllText($rollFile, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
    $seedLen = (Get-Item -LiteralPath $rollFile).Length
    Base-CliEnv $homeRoll ''
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r3roll01', 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $peer, $M.Roll)
    Check (-not $r.TimedOut -and $r.ExitCode -eq 0) '滚动会话正常结束（exit 0）' "code=$($r.ExitCode)"
    $rotated = $rollFile + '.1'
    Check ((Test-Path -LiteralPath $rotated) -and ((Get-Item -LiteralPath $rotated).Length -eq $seedLen) -and ((Get-Item -LiteralPath $rollFile).Length -lt 100000)) '诊断日志已旋转：>1MB 的旧内容在 .jsonl.1，新会话文件是小的 .jsonl' ("seed=$seedLen rotated=$(if (Test-Path $rotated) { (Get-Item $rotated).Length } else { 'missing' }) now=$(if (Test-Path $rollFile) { (Get-Item $rollFile).Length } else { 'missing' })")
    $rollLogs = LogFiles $homeRoll
    $h = Scan-Markers -files $rollLogs -markers @($M.Roll)
    Check ($h[$M.Roll] -eq 0) '诊断滚动：新 .jsonl 与 .jsonl.1 都不含会话标记（命令参数/提示/远端正文）' ("hits=$($h[$M.Roll]) files=$(($rollLogs | ForEach-Object { Split-Path $_ -Leaf }) -join ',')")

    # ================= 7. 慢日志（暂停后台 writer）不拖终端/退出有界 =================
    Write-Host '[7] 慢日志（WTOP_TEST_LOG_PAUSE=1 暂停后台 writer）：终端输出仍前进、退出有界' -ForegroundColor Cyan
    $homeSlow = Join-Path $sandbox 'home-slow'
    New-Item -ItemType Directory -Path $homeSlow -Force | Out-Null
    Add-Profile $homeSlow 'fake' ''
    Base-CliEnv $homeSlow ''
    $env:WTOP_TEST_LOG_PAUSE = '1'
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $r = Invoke-Wtop -WtopArgs @('--session-id', 's-r3slow01', 'run', 'fake', '--', 'pwsh', '-NoProfile', '-File', $peer, $M.Cli) -TimeoutMs 60000
    $sw.Stop()
    Remove-Item Env:WTOP_TEST_LOG_PAUSE -ErrorAction SilentlyContinue
    Check (-not $r.TimedOut -and $r.ExitCode -eq 0) '慢日志暂停：进程仍正常退出（exit 0，未超时）' "code=$($r.ExitCode) timedOut=$($r.TimedOut)"
    Check ($r.StdOut.Contains($M.Cli)) '慢日志暂停：终端输出仍前进（假对端标记照常显示在 stdout）' ''
    Check ($sw.ElapsedMilliseconds -lt 20000) '慢日志暂停：退出等待有界（<20s，含 Log 有界 Flush 1.5s）' ("elapsed=$($sw.ElapsedMilliseconds)ms")
    $slowLog = Join-Path $homeSlow 'logs\wtop.log'
    Check ((-not (Test-Path -LiteralPath $slowLog)) -or ((Get-Item -LiteralPath $slowLog).Length -eq 0)) '慢日志暂停：wtop.log 未被写入（writer 确实被暂停），程序行为不依赖日志落盘' ''
    Check (Test-Path -LiteralPath (Join-Path $homeSlow 'logs\diag\s-r3slow01.jsonl')) '慢日志暂停：诊断队列独立工作（diag 文件仍产生）'

    # ================= 8. 汇总扫描所有实际文件 =================
    Write-Host '[8] 汇总扫描：全部临时 home 的 logs + 测试专用 tmp 文件，六个标记均不出现' -ForegroundColor Cyan
    $actualFiles = @()
    foreach ($hh in @($homeGui, $homeCrash, $homeGuiFail, $homeCli, $homeConn, $homeRoll, $homeSlow)) { $actualFiles += LogFiles $hh }
    if (Test-Path -LiteralPath $tmpDir) { $actualFiles += @(Get-ChildItem -LiteralPath $tmpDir -File -Force | ForEach-Object { $_.FullName }) }
    $hits = Scan-Markers -files $actualFiles -markers $allMarkers
    $hitsOk = $true
    foreach ($mk in $allMarkers) { if ($hits[$mk] -ne 0) { $hitsOk = $false } }
    Check $hitsOk '汇总：六类虚构标记均未出现在任何实际日志/临时错误日志中' (($allMarkers | ForEach-Object { "$_=$($hits[$_])" }) -join ' ')

    Write-Host ''
    Write-Host '未测 / 不适用（如实记录）：'
    Write-Host '  未测：GUI 正常连接（拉起 Windows Terminal 新标签 / 回退直连 wtop）成功路径（不拉起真实终端窗口）'
    Write-Host '  部分测：GUI 启动程序失败（wtop.exe 缺失）已由 3b 验证发起/结束事件；弹窗文本本身未读取（模态框不退出）；GUI 正常连接（wt.exe 新标签 / 回退直连）未测'
    Write-Host '  未测：重解析点（junction/symlink）诊断文件跳过（需要创建重解析点；代码按 FileAttributes.ReparsePoint 跳过）'
    Write-Host '  未测：慢日志下“终端按键输入”的接收（脚本以假对端退出结束；非控制台 stdin 下输入泵会立即结束）'
    Write-Host '  不适用：导出包/安装包（本产品无此功能）'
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
    Write-Host ("R3 标记测试异常中止（line " + $abortError.InvocationInfo.ScriptLineNumber + "）：" + $abortError.Exception.Message) -ForegroundColor Red
    exit 1
}
Write-Host ''
if ($fail -eq 0) { Write-Host ("R3 标记测试全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("R3 标记测试失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
