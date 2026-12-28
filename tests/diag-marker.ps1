#Requires -Version 7.0
<#
  docs/01 诊断事件的真实运行验证（临时 WTOP_HOME + 假档案 + 假对端；不碰真实数据/账号）：
    A. 标记测试：唯一虚构标记出现在命令参数、密码提示、验证码提示、远端正文、密码、种子
       → 扫 logs\（wtop.log、diag\*.jsonl、launcher 等）不得出现该标记（GUI 未启动 → 不适用；本产品无导出包 → 不适用）。
    B. 事件时间线：一次打开 → 断开（exit 255）→ 自动重试 → 达到上限停止：能从 diag 还原，
       每个 attempt 恰好一条 Decision，顺序 ChildExited → PumpEnded → CleanupDone → Decision → SessionEnded；
       没有 TargetConfirmed（01 没有可信来源，不伪造）；证据标 source=terminal/trusted=false。
    C. 日志目录不可写（logs 是一个文件 → 建不了目录）→ 终端仍正常收发（密码/验证码照样注入），退出码不变、不崩。
  用法： .\tests\diag-marker.ps1
#>
$ErrorActionPreference = 'Stop'
$proj = Split-Path -Parent $PSScriptRoot
$wtop = Join-Path $proj 'bin\Release\net10.0\win-x64\wtop.exe'
if (-not (Test-Path -LiteralPath $wtop)) { throw "先编译：dotnet build .\wtop.csproj -c Release（找不到 $wtop）" }
$env:WTOP_TEST_FORCE_INTERACTIVE = '1'   # 测试钩子：把 run fake 当交互式（见 Program.CmdProxy）
$sandbox = Join-Path $proj ('.tmp-diagmarker-' + (Get-Date -Format 'HHmmss'))
New-Item -ItemType Directory -Path $sandbox -Force | Out-Null
$pass = 0; $fail = 0
function Check([bool]$ok, [string]$name, [string]$detail = '') {
    if ($ok) { $script:pass++; Write-Host ("  ok   " + $name) }
    else { $script:fail++; Write-Host ("  FAIL " + $name + $(if ($detail) { " - $detail" } else { '' })) -ForegroundColor Red }
}

# ---- 假对端脚本（A 用：带标记的提示/正文；B 用：登录后立即 exit 255）----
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
Raw "`e[1;32m(MARKER $marker) Password: `e[0m"
Log 'prompted-password'
$pw = [Console]::In.ReadLine(); Log ("got-password ok=" + ($pw -eq 'pw-diag-marker'))
Raw "`r`n(MARKER $marker) Your 2nd factor (user): "
Log 'prompted-otp'
$otp = [Console]::In.ReadLine(); Log ("got-otp digits6=" + ($otp -match '^\d{6}$'))
Raw "`r`nLast login: Fri Dec 19 13:00:00 2026 from 1.2.3.4`r`n"
Raw "remote output $marker Connection timed out`r`n"
Raw "`e]0;user@fakehost:~`a[user@fakehost ~]$ "
Log 'prompted-shell'
Start-Sleep -Milliseconds 900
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
    $oldHome = $env:WTOP_HOME; $oldDiag = $env:WTOP_DIAG
    try {
        $env:WTOP_HOME = $dataHome; $env:WTOP_DIAG = '0'
        & $wtop add $name --secret JBSWY3DPEHPK3PXP --account fakeuser --issuer FAKE 2>&1 | Out-Null
        $pw | & $wtop passwd $name --stdin 2>&1 | Out-Null
    } finally {
        $env:WTOP_HOME = $oldHome; $env:WTOP_DIAG = $oldDiag
    }
}

# ================= A. 标记测试 =================
Write-Host '[A] 标记不进日志：命令参数/提示正文/远端正文/密码/种子' -ForegroundColor Cyan
$homeA = New-Home 'home-a'
Add-FakeProfile $homeA 'fake' 'pw-diag-marker'
$oldHome = $env:WTOP_HOME; $oldDiag = $env:WTOP_DIAG; $oldMax = $env:WTOP_RECONNECT_MAX; $oldNode = $env:WTOP_NODE_OPTIMIZE
$env:WTOP_HOME = $homeA; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT_MAX = '0'; $env:WTOP_NODE_OPTIMIZE = '0'
try {
    $outA = & $wtop --session-id s-diag0001 run fake -- pwsh -NoProfile -File $peerA $marker 2>&1 | Out-String
    $codeA = $LASTEXITCODE
} finally {
    $env:WTOP_HOME = $oldHome; $env:WTOP_DIAG = $oldDiag; $env:WTOP_RECONNECT_MAX = $oldMax; $env:WTOP_NODE_OPTIMIZE = $oldNode
}
Check ($codeA -eq 0) 'A 假对端会话正常结束（exit 0）' "code=$codeA"
$peerLogA = Get-Content -LiteralPath (Join-Path $sandbox 'peer-result.txt') -Raw -ErrorAction SilentlyContinue
Check ($peerLogA -match 'got-password ok=True' -and $peerLogA -match 'got-otp digits6=True') 'A 假对端确认：密码与 6 位验证码都真实注入了' $peerLogA.Trim()
$diagA = Join-Path $homeA 'logs\diag\s-diag0001.jsonl'
Check (Test-Path -LiteralPath $diagA) 'A --session-id 生效：诊断文件 = diag\s-diag0001.jsonl'
$evA = if (Test-Path -LiteralPath $diagA) { @(Get-Content -LiteralPath $diagA -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json }) } else { @() }
$namesA = @($evA | ForEach-Object { $_.event })
foreach ($need in 'Requested','PlanResolved','ChildStarted','AuthRequested','AuthDeliveryResult','TransportFault','EvidenceObserved','ChildExited','PumpEnded','CleanupDone','Decision','SessionEnded') {
    Check ($namesA -contains $need) "A 诊断事件包含 $need"
}
Check ((@($evA | Where-Object { $_.event -eq 'AuthRequested' }).Count -eq 2) -and (@($evA | Where-Object { $_.event -eq 'AuthDeliveryResult' -and $_.action -eq 'delivered' }).Count -eq 2)) 'A 两次 AuthRequested（密码/验证码）→ 两次 delivered' ("AR=" + @($evA | Where-Object { $_.event -eq 'AuthRequested' }).Count)
Check ($namesA -notcontains 'TargetConfirmed') 'A 没有伪造 TargetConfirmed（01 无可信本地来源）'
$evAObj = @($evA | Where-Object { $_.event -eq 'EvidenceObserved' })
Check ($evAObj.Count -ge 1 -and $evAObj[0].source -eq 'terminal' -and $evAObj[0].trusted -eq $false) 'A 进入会话的证据标 source=terminal / trusted=false（不是可信目标确认）'
Check (((@($evA | Where-Object { $_.event -eq 'TransportFault' } | ForEach-Object { $_.transport })) -contains 'timeout')) 'A 远端正文里的 Connection timed out 归为 TransportFault=timeout（只记类别）'
Check (((($evA | Where-Object { $_.event -eq 'AuthRequested' } | ForEach-Object { $_.hopId } | Where-Object { $_ -ne 'unknown' } | Measure-Object).Count) -eq 0)) 'A hopId 标 unknown（01 分不清哪一跳）'
# 扫描：日志目录下所有文件 + 工程临时目录（不含假对端自己的 result 文件——那是测试夹具记录，不属于 wtop 产物）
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

# ================= B. 断开 → 重试 → 上限 的时间线 =================
Write-Host '[B] 时间线（R1 后）：一次打开 → exit 255 → Decision=stop/one-shot-mode → SessionEnded（wtop run 是 OneShot：不自动重试）' -ForegroundColor Cyan
$homeB = New-Home 'home-b'
Add-FakeProfile $homeB 'fake' 'pw-diag-drop'
$oldHome = $env:WTOP_HOME; $oldDiag = $env:WTOP_DIAG; $oldMax = $env:WTOP_RECONNECT_MAX; $oldNode = $env:WTOP_NODE_OPTIMIZE; $oldR = $env:WTOP_RECONNECT; $oldForce = $env:WTOP_TEST_FORCE_INTERACTIVE
$env:WTOP_HOME = $homeB; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT_MAX = '1'; $env:WTOP_NODE_OPTIMIZE = '0'; $env:WTOP_RECONNECT = '1'; $env:WTOP_TEST_FORCE_INTERACTIVE = '0'
try {
    $outB = & $wtop --session-id s-diag0002 run fake -- pwsh -NoProfile -File $peerB 2>&1 | Out-String
    $codeB = $LASTEXITCODE
} finally {
    $env:WTOP_HOME = $oldHome; $env:WTOP_DIAG = $oldDiag; $env:WTOP_RECONNECT_MAX = $oldMax; $env:WTOP_NODE_OPTIMIZE = $oldNode; $env:WTOP_RECONNECT = $oldR; $env:WTOP_TEST_FORCE_INTERACTIVE = $oldForce
}
Check ($codeB -eq 255) 'B 最终返回原退出码 255' "code=$codeB"
$diagB = Join-Path $homeB 'logs\diag\s-diag0002.jsonl'
$evB = if (Test-Path -LiteralPath $diagB) { @(Get-Content -LiteralPath $diagB -Encoding UTF8 | ForEach-Object { $_ | ConvertFrom-Json }) } else { @() }
Check ($evB.Count -gt 0 -and (@($evB | ForEach-Object { $_.attempt } | Sort-Object -Unique) -join ',') -eq '0,1') 'B 诊断里有 attempt 0（会话级）与 attempt 1（唯一一次启动）' ("attempts=" + ((@($evB | ForEach-Object { $_.attempt } | Sort-Object -Unique)) -join ','))
$ea = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'Decision' })
Check ($ea.Count -eq 1) 'B attempt 1 恰好一条 Decision' ("count=" + $ea.Count)
$seq = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -in 'ChildExited','PumpEnded','CleanupDone','Decision','SessionEnded' } | ForEach-Object { $_.event })
$exp = 'ChildExited>PumpEnded>CleanupDone>Decision>SessionEnded'
Check (($seq -join '>') -eq $exp) "B attempt 1 事实顺序：$exp" ($seq -join '>')
$d1 = @($evB | Where-Object { $_.attempt -eq 1 -and $_.event -eq 'Decision' })[0]
Check ($d1.action -eq 'stop' -and $d1.reason -eq 'one-shot-mode') 'B attempt1：Decision=stop / reason=one-shot-mode（wtop run 是 OneShot：只跑一次、不自动重试）' ("$($d1.action)/$($d1.reason)")
Check (@($evB | Where-Object { $_.event -eq 'RetryScheduled' }).Count -eq 0) 'B 没有 RetryScheduled（OneShot 不重试）'
Check (@($evB | Where-Object { $_.event -eq 'SessionEnded' }).Count -eq 1 -and @($evB | Where-Object { $_.event -eq 'SessionEnded' })[0].reason -eq 'one-shot-mode') 'B SessionEnded 一条（reason=one-shot-mode）'
$childStarted = @($evB | Where-Object { $_.event -eq 'ChildStarted' }).Count
Check ($childStarted -eq 1) 'B ChildStarted 恰一次（只启动 1 个进程）' "n=$childStarted"
$peerDrop = Get-Content -LiteralPath (Join-Path $sandbox 'peer-drop.txt') -Raw -ErrorAction SilentlyContinue
Check (([regex]::Matches($peerDrop, 'start')).Count -eq 1) 'B 假对端真实启动 1 次（与 ChildStarted=1 一致）' ("peer starts=" + ([regex]::Matches($peerDrop, 'start')).Count)

# ================= C. 日志目录不可写 → 终端 I/O 不受影响 =================
Write-Host '[C] 日志目录不可写（logs 是文件）→ 终端仍正常收发、退出码不变' -ForegroundColor Cyan
$homeC = New-Home 'home-c'
Add-FakeProfile $homeC 'fake' 'pw-diag-marker'
Set-Content -LiteralPath (Join-Path $homeC 'logs') -Value 'not a directory' -Encoding UTF8
Remove-Item -LiteralPath (Join-Path $sandbox 'peer-result.txt') -Force -ErrorAction SilentlyContinue
$oldHome = $env:WTOP_HOME; $oldDiag = $env:WTOP_DIAG; $oldMax = $env:WTOP_RECONNECT_MAX; $oldNode = $env:WTOP_NODE_OPTIMIZE
$env:WTOP_HOME = $homeC; $env:WTOP_DIAG = '1'; $env:WTOP_RECONNECT_MAX = '0'; $env:WTOP_NODE_OPTIMIZE = '0'
$swC = [System.Diagnostics.Stopwatch]::StartNew()
try {
    $outC = & $wtop --session-id s-diag0003 run fake -- pwsh -NoProfile -File $peerA $marker 2>&1 | Out-String
    $codeC = $LASTEXITCODE
} finally {
    $env:WTOP_HOME = $oldHome; $env:WTOP_DIAG = $oldDiag; $env:WTOP_RECONNECT_MAX = $oldMax; $env:WTOP_NODE_OPTIMIZE = $oldNode
    $swC.Stop()
}
$peerLogC = Get-Content -LiteralPath (Join-Path $sandbox 'peer-result.txt') -Raw -ErrorAction SilentlyContinue
Check ($codeC -eq 0) 'C 日志写不了时仍正常退出（exit 0）' "code=$codeC"
Check ($peerLogC -match 'got-password ok=True' -and $peerLogC -match 'got-otp digits6=True') 'C 日志写不了时密码/验证码仍照常注入（终端 I/O 不受影响）' $peerLogC.Trim()
Check ($swC.ElapsedMilliseconds -lt 20000) 'C 没有因日志失败卡住/拖慢（<20s）' ("elapsed=" + $swC.ElapsedMilliseconds + "ms")

# ---- 清理 ----
Remove-Item Env:WTOP_TEST_FORCE_INTERACTIVE -ErrorAction SilentlyContinue
Remove-Item $sandbox -Recurse -Force -ErrorAction SilentlyContinue
Write-Host ''
if ($fail -eq 0) { Write-Host ("诊断事件验证全部通过：" + $pass + "/" + $pass) -ForegroundColor Green; exit 0 }
Write-Host ("诊断事件验证失败：" + $fail + "/" + ($pass + $fail)) -ForegroundColor Red
exit 1
