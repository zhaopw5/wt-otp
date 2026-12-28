# 02·R2 结果 — 严格命令分类、测试入口分离、脚本隔离（复审 R2）

- **基线**：`8905b11044e3f1225709b5187d5f84c11d45b2cc`（R1 提交，main）
- **本步提交**：`review\02-r2-command.md` 所在的 `step R2` 提交（`git log -1 --format=%H -- review/02-r2-command.md`）
- **范围**：只做 R2 —— 命令分类（argv 严格白名单 + `ssh -G` 有效配置只读核验）、分开记录命令类型/自动填充/自动重试、删除正式入口里的强制交互覆盖、测试宿主与脚本隔离。
- **未改**：R1 的资格/预算判定逻辑（`RetryFacts` 证据规则、`RetryBudget`、`WTOP_RECONNECT*`）；R3 的写入结果/事件时序/日志边界；R4 的文案/界面/全量 Windows 验收。生产路径仍不开放自动重连（`AutoRetry=true` 只是资格候选，实际重试仍被 R1 证据规则否决：本机无 `Trusted` 来源）。
- **不改**：用户的 SSH 配置、保活/转发设置；不部署 `app\`（仍是 48adf3c 构建，`app\wtop.dll` SHA-256 前 16 位 `3391030F…` 未变）。

## 1. 改了什么

| 文件 | 变化 |
|---|---|
| `src\SshCommand.cs`（新增） | `SshCommandSpec{Exe,Args}`；`CommandDecision{Kind,AutoFill,AutoRetry,Reason,Route}`；`SshEffectiveConfig{RemoteCommand,SessionType,RequestTty,ForwardX11,ForwardX11Trusted,ProxyJump,ProxyCommand,Fields}` + `TryParse(stdout)`；`SshCommandLine`：`TryTokenize`（Windows argv 规则；未闭合引号→null）、`TryParse`、`QuoteArg`、`Render`、`AugmentKeepAlive(SshCommandSpec)`（仍是 15/3/TCPKeepAlive=yes/ConnectTimeout=60，已有 `ServerAliveInterval` 不重复补）；`SshClassifier.Classify(spec,cfg)`；`SshConfigProbe.TryRead(spec,out reason,timeoutMs=3000)`（`ssh -G` + 原参数：只读、3s 超时、256KB 上限、异步排空、超时杀进程树；任何失败→null） |
| `src\Program.cs` | `CmdProxy` 重写：档案命令先按 argv 解析 → `Classify(spec, null)`；只有 **`wtop ssh <档案>` 且无附加参数且 argv 通过** 才调用一次 `-G` 核验 → `Classify(spec, cfg)`；最终交给子进程的命令 = `Render(AugmentKeepAlive(spec))`（原参数顺序不变）。`run` 无条件 OneShot。**删除** `WTOP_TEST_FORCE_INTERACTIVE`、旧 `IsSupportedInteractiveSsh`、`SplitCommandTokens`。`RunProxied(snapshot, commandLine, CommandDecision)`：`interactive=Kind==InteractiveSsh`、`autoFill=decision.AutoFill`；注入器只在 `autoFill` 时创建；日志只记 `kind/autoFill/route/reason`（不记命令/参数）；未验证配置记 `manual connect only (no auto-fill / no auto-retry)` |
| `src\SelfTest.cs` | 新增 `[23]` 表驱动（20 条 Check 语句、循环共执行 43 项断言；总数 323→366）：R2 §一 表格全部输入、`-o` 分离/紧邻/“Key Value”、`--` 边界、引号/空参数/带空格路径/末尾反斜杠的 tokenizer+Render 往返、`SshEffectiveConfig.TryParse`（重复相关键冲突→null；真实 `-G` 的无关重复键 `identityfile` 不算歧义）、`AugmentKeepAlive(spec)` |
| `wtop.csproj` | `<Compile Remove="tests\**" />`、`<None Remove="tests\**" />`、`<EmbeddedResource Remove="tests\**" />`；已核对 Release 输出目录无任何 `WTOP.TestHost*` 文件 |
| `tests\WTOP.TestHost\`（新增） | 独立测试宿主（不引用 wtop）：被复制成临时目录的 `ssh.exe` 并只在本测试进程 PATH 最前。`-G` 输出固定虚构有效配置（或 `FAIL` 退出 1）；其余调用把收到的 **argv 数组原样** 写 JSONL；interactive 模式模拟 Password / 2nd factor / Last login / shell 提示，只记 `{prompt, got, matched|sixDigits}` 布尔结果（不记输入字节、不记长度/种子/验证码） |
| `tests\r2-command.ps1`（新增） | 真实进程验证（临时 WTOP_HOME + 假档案 + 隔离 `-F` 配置 + 测试宿主伪 ssh）：10 个一次性 argv 案例、1 个跳板 `-J` 案例、1 个 CLI 附加参数案例、正例（有效配置→真实注入；exit 0）、保守例（有效配置 + exit 255 → manual、不重试）、未知配置（`-G` 失败 → autoFill=False）；日志泄漏扫描（命令目标/参数/配置路径/虚构密码）。env/PATH 快照→最外层 finally 恢复；`-ForceAbort` 验证异常中止恢复（15 个变量） |
| `tests\diag-marker.ps1` | 移除对 `WTOP_TEST_FORCE_INTERACTIVE` 的依赖：A 段改为 **负对照**（显式设成 1，`run` 仍是 OneShot：无 AuthRequested/AuthDeliveryResult）；A/C 假对端不再读输入（OneShot 不代填）；A 断言按 OneShot 实际事件调整（无 `EvidenceObserved`，`Decision=stop/exit-code-not-255`）；所有环境变量在最外层 finally 恢复；GUID 临时目录；硬超时；`-ForceAbort`（7 个变量） |
| `tests\retry-launch.ps1` | R1 双轮对照：`WTOP_TEST_FORCE_INTERACTIVE` 不存在 / =1 结果一致；R2 改为隔离 SSH 配置（`-F` 指到临时 `Host r2fail` → `127.0.0.1:<随机未监听端口>`，`ConnectTimeout 3`；不读用户配置、不碰固定 1 号端口）；断言包含「`-G` 核验通过：`kind=InteractiveSsh autoFill=True route=direct reason=interactive-verified`」；外层 finally 恢复；GUID 目录；硬超时 |

## 2. 分类规则（实现口径）

**argv 层（只认可已验证的有限结构；不删参数、不猜）**

- 非选项 token：第一个是 destination；其后任何 token（包括以 `-` 开头、`--`）→ **远程命令 → OneShot**（ssh 在第一个非选项处就停止解析选项）。
- `--` 只有在 destination **之前**才是“选项结束”边界；边界后第一个非选项是 destination，再有 → `remote-command`。
- 允许的无值选项：`-v -vv -q -4 -6 -C -a -A`；带值选项：`-J -p -l -i -F -o`（值分离；`-oVALUE` 紧邻也认）。`-p` 校验 1..65535。
- 其余一切（`-N -T -X -L -R -D -W -n -f -Y -O -S -c -m -b -B -w -Q -E -e`、任何组合短选项如 `-NT`、未知选项）→ OneShot（`unsupported-option` 等）。
- `-o`：接受 `Key=Value` 与 `Key Value`；键大小写不敏感。安全键白名单（保活/超时/认证方式/ProxyJump/ProxyCommand 等）放行；`RemoteCommand`（非空非 none）/`SessionType`（非 default/shell）/`RequestTTY=no|false`/`ForwardX11(Trusted)=yes`/`BatchMode=yes`/`LocalForward`/`RemoteForward`/`DynamicForward`/`ControlMaster≠no`/`ControlPath`/`ControlPersist`/`LocalCommand`/`PermitLocalCommand`/`Tunnel` → OneShot 并带明确 reason；未知键 → `unknown-o-option`（不猜、不跳过）。
- 解析失败（未闭合引号等）→ OneShot `unparsable-command`；`wtop ssh <档案> <附加参数>`（CLI 附加参数）→ OneShot `extra-arguments`（不做 probe）；`wtop run` → 无条件 OneShot `run`。

**有效配置层（仅 `wtop ssh <档案>`、无附加参数、argv 已通过、用户已发起时，调用一次 `ssh -G`；不做全局/后台探测）**

- 解析 `-G` stdout 的 `key value` 行：只对分类相关键（`remotecommand/sessiontype/requesttty/forwardx11/forwardx11trusted/proxyjump/proxycommand`）做重复冲突判定；无关重复键忽略（真实 Windows OpenSSH `ssh -G` 输出 82 行、`identityfile` 出现 7 次——若不忽略会被误判为“未知”）。
- `remotecommand` 非空非 none → OneShot `config-remote-command`；`sessiontype` 非 default/shell → `config-session-type`；`requesttty=no|false` → `config-requesttty-no`；`forwardx11(trusted)` → `config-forwardx11`；`proxyjump` 非空 → route=jump，`proxycommand` 非空 → route=proxy-command。
- **`cfg==null`（probe 失败、超时、输出过大/不可解析、重复冲突）→ Kind=InteractiveSsh、AutoFill=false、AutoRetry=false（`config-unknown`，只保留手动连接）**。
- **有效配置且 route=direct → Kind=InteractiveSsh、AutoFill=true、AutoRetry=true（`interactive-verified`）**：只是资格候选；实际写入仍需 R1 证据与 06 的认证请求状态，实际重试仍按 R1 规则（本机无 `Trusted` → 一律 Manual）。
- **route=jump / proxy-command（`-J`、ProxyJump、ProxyCommand）→ Kind=InteractiveSsh 但 AutoFill=false、AutoRetry=false**（`jump-manual` / `proxy-command-manual`）：多跳的提示来源与最终目标需 06 单独判断，本轮不自动填充、不自动重试，只保留手动连接。
- `AutoRetry` 只表示“命令层资格”；R1 的 `RetryFacts` 证据资格仍是最终闸门（见 §5 保守例）。

## 3. R2 §一 表格：每行输入的期望 / 实际 / 自动填充 / 自动重试 / 实际启动数

“实际启动数”= 测试宿主记录的 **非 `-G` 调用**次数（也就是真正交给 `ssh` 的子进程启动数）；`-G` probe 次数单列在 r2-command 断言里（0 或 1），不计入“启动数”。

| 测试输入 | 期望类型（复审表） | 实际（Kind / Reason） | 自动填充 | 自动重试 | 实际启动数 | 证据 |
|---|---|---|---|---|---|---|
| `ssh demo.invalid uptime` | 保持单次 | OneShot / `remote-command` | 否 | 否 | **1** | 纯逻辑 `[23]`；真实进程 r2-command 案例 1（argv=保活+原参数，probe 0，AuthRequested 0） |
| `ssh -N demo.invalid` | 保持单次 | OneShot / `unsupported-option` | 否 | 否 | **1** | `[23]`；案例 2（probe 0） |
| `ssh -NT demo.invalid` | 组合选项，单次 | OneShot / `unsupported-option` | 否 | 否 | **1** | `[23]`；案例 3（probe 0） |
| `ssh -o RemoteCommand=uptime demo.invalid` | 带远程命令，单次 | OneShot / `config-remote-command` | 否 | 否 | **1** | `[23]`（含紧邻 `-oRemoteCommand=…` 与 `-o "RemoteCommand uptime"`）；案例 5 |
| `ssh -o SessionType=none demo.invalid` | 无交互会话，单次 | OneShot / `config-session-type` | 否 | 否 | **1** | `[23]`；案例 6 |
| `ssh -o RequestTTY=no demo.invalid` | 超出本阶段支持范围，单次 | OneShot / `config-requesttty-no` | 否 | 否 | **1** | `[23]`（含 `false`）；案例 7 |
| `ssh -X demo.invalid uptime` | 单次 | OneShot / `unsupported-option` | 否 | 否 | **1** | `[23]`；案例 4 |
| `ssh lab`，隔离配置中 lab 有 RemoteCommand | 单次 | OneShot / `config-remote-command` | 否 | 否 | **1** | `[23]` 有效配置解析；r2-command 案例 8（假 `-G` 输出 `remotecommand uptime`）；另外真实 OpenSSH `ssh -F <隔离 alias.config> -G lab` 输出 `remotecommand uptime`（§4） |
| `ssh demo.invalid`，测试配置为空 | 交互候选 | InteractiveSsh / `interactive-verified`（route=direct） | **是（资格）** | **是（资格；实际重试仍被 R1 证据否决）** | **1** | `[23]`；r2-command `[3]` 正例：probe 1 次、run 1 次、AuthRequested=2（password+otp）且 2 次 delivered、`EvidenceObserved source=terminal trusted=false`、无 `TargetConfirmed`、`Decision=stop/exit-code-not-255`；`[4]` 同一配置 exit 255 → `manual`、无 `RetryScheduled`、只启动 1 次、写入仍真实发生 |
| `ssh -J jump.invalid demo.invalid` | 交互候选；跳板与最终目标单独判断 | InteractiveSsh / `jump-manual`（有效配置含 proxyjump）或 `config-unknown`（配置未知） | 否 | 否 | **1** | `[23]`（cfg=null → `config-unknown`、route=jump；有效配置 → `jump-manual`）；r2-command `[1b]`（假 `-G` 输出 `proxyjump jump.invalid`）：Requested route=jump、AuthRequested=0、1 次启动、无 RetryScheduled |

补充（同表口径，均已在 `[23]` / r2-command 覆盖）：

- `-L 8080:localhost:80`、`-R …`、`-D …`、`-T`、`-f`、`-o BatchMode=yes`、`-o LocalForward=…`、`ssh demo.invalid -- ls`、`ssh -- demo.invalid ls`、`ssh`（缺目标）、`ssh -p 99999 …`、`ssh -o UnknownOption=1 …`、`tmux new -s x` → 全部 OneShot（对应 reason：`unsupported-option` / `config-batchmode` / `config-localforward` / `remote-command` / `missing-destination` / `bad-port` / `unknown-o-option` / `not-ssh`）。
- 有效配置：`remotecommand` / `sessiontype none` / `requesttty false` / `forwardx11 yes` → OneShot；`proxyjump` → InteractiveSsh route=jump（仅手动连接）；`ssh -- demo.invalid`、`ssh -p 2222 -l someone -o ServerAliveInterval=15 demo.invalid` → 交互候选（配置未知时 autoFill=false）。
- `wtop ssh <档案> -p 2222`（CLI 附加参数）→ OneShot `extra-arguments`（分类原因在 wtop.log；R1 `Decision=stop/one-shot-mode`）；argv = 保活 + 档案命令 + 附加参数；probe 0；AuthRequested 0；1 次启动。

## 4. Windows `ssh -G` 复核（真实 OpenSSH；隔离配置 `-F`，不连接、不读用户配置）

`ssh -V`：`OpenSSH_for_Windows_9.5p2, LibreSSL 3.8.2`。用空配置 `# isolated` 与临时 alias 配置（`Host lab / HostName demo.invalid / RemoteCommand uptime`）：

| 用例 | 参数（`-F <隔离配置> -G …`） | exit | 关键输出 |
|---|---|---|---|
| plain | `demo.invalid` | 0 | `hostname demo.invalid`、`forwardx11 no`、`requesttty auto`、`sessiontype default` |
| cluster | `-NT demo.invalid` | 0 | `requesttty false`、`sessiontype none`（另 hostname/forwardx11） |
| remote | `-o RemoteCommand=uptime demo.invalid` | 0 | `remotecommand uptime`（另 plain 的默认字段） |
| none | `-o SessionType=none demo.invalid` | 0 | `sessiontype none` |
| no-tty | `-o RequestTTY=no demo.invalid` | 0 | `requesttty false` |
| x11 | `-X demo.invalid uptime` | 0 | `forwardx11 yes`（另 hostname 等；uptime 是远程命令） |
| alias | `lab`（隔离 alias 配置） | 0 | `remotecommand uptime` |
| jump | `-J jump.invalid demo.invalid` | 0 | `proxyjump jump.invalid`、`hostname demo.invalid` |
| 输出形状 | 任意 | — | 共 82 行；`identityfile` 重复 7 次（不相关键，解析器忽略）；相关键重复且取值不同才判未知 |

这些 `-G` 结果只用于对照有效配置，不能单独证明参数传递或执行次数；参数数组与启动/写入次数由 r2-command 的测试宿主独立复核（§3）。

## 5. 测试入口变化与脚本隔离

- **正式入口不再有强制交互覆盖**：`src\*.cs` 与 `gui\*.cs` 中 `WTOP_TEST_FORCE_INTERACTIVE` 的引用为 **0**（`Select-String` 空输出）。旧 `IsSupportedInteractiveSsh` / `SplitCommandTokens` 已删除。
- **测试宿主是独立工程** `tests\WTOP.TestHost\`，不引用 wtop、不进主工程编译：`wtop.csproj` 加 `tests\**` 的 `Compile/None/EmbeddedResource Remove`；核对 `bin\Release\net10.0\win-x64\` 下无任何 `WTOP.TestHost*` 文件。伪 `ssh.exe` 只在本测试进程的 PATH 最前（脚本内 `$env:PATH = fakebin + ';' + 原 PATH`；不写系统 PATH、不改环境外的任何东西）。
- **脚本环境隔离**：`diag-marker.ps1` / `retry-launch.ps1` / `r2-command.ps1` 都在脚本开始处快照本脚本会改的全部环境变量，最外层 `finally` 恢复；原先不存在的变量用 `Remove-Item Env:` 真正删除（发现并修正：PowerShell 把 `$null` 传给 `SetEnvironmentVariable` 的 string 参数会变成空串，变量并未删除）。临时目录为 **GUID 命名**（`.tmp-diagmarker-<GUID>` 等，`.gitignore` 已忽略），结束删除；每次 wtop 调用用 `Process.WaitForExit(超时)`（90–120s），超时只 `Kill(entireProcessTree:true)` 本轮自己启动的进程树。脚本以独立进程运行：`pwsh -NoProfile -File …`。
- **异常中止 / 正常完成各跑一次**：`-ForceAbort` 在改过环境后抛异常 → 最外层 finally 恢复 → 退出前逐项核对：
  - `pwsh -NoProfile -File .\tests\diag-marker.ps1 -ForceAbort` → `强制中止后环境已恢复：7 个变量与进入时一致`，exit 0。
  - `pwsh -NoProfile -File .\tests\r2-command.ps1 -ForceAbort` → `强制中止后环境已恢复：15 个变量与进入时一致`，exit 0。
- **测试宿主只记布尔**：interactive 模式记录 `{"prompt":"password","got":…,"matched":…}` 与 `{"prompt":"otp","got":…,"sixDigits":…}`；不记录任何输入字节/长度/验证码/种子/提示原文。`-G` 与 argv JSONL 只含测试参数（虚构目标 `demo.invalid`/`jump.invalid`/`alias*`）。
- **环境说明（不是产品行为）**：本机测试会话里，位于工作区的 `wtop.exe` 写 `%TEMP%` 会被环境沙箱拒绝（同一 exe 复制到 `%TEMP%` 则可写；写工作区正常）。因此三个脚本的临时目录统一放在工作区 `.tmp-*/`（GUID）。生产写 `app\data`，与此无关。

## 6. 实测结果（2026-12-28，当前工作区；Windows / dotnet 10 / pwsh 7）

| 命令 | 结果 |
|---|---|
| `dotnet build .\wtop.csproj -c Release` | 成功（0 error） |
| `.\bin\Release\net10.0\win-x64\wtop.exe selftest`（`WTOP_DIAG=0`） | **366/366**（R1 为 323/323；新增 `[23]` 43 项） |
| `pwsh -NoProfile -File .\tests\r2-command.ps1` | **146/146**，exit 0（15 个 wtop 会话案例的真实进程运行：10 个一次性案例 + 跳板 + CLI 附加参数 + 正例 + 保守例 + 未知配置；runs 均=1，另有档案创建调用） |
| `pwsh -NoProfile -File .\tests\diag-marker.ps1` | **36/36**，exit 0 |
| `pwsh -NoProfile -File .\tests\retry-launch.ps1` | **28/28**，exit 0（R1 双轮对照 + R2 隔离配置 + R3 总开关） |
| `…\tests\diag-marker.ps1 -ForceAbort` / `…\tests\r2-command.ps1 -ForceAbort` | 均 exit 0（7 / 15 个变量恢复） |
| `pwsh -NoProfile -File .\tests\deploy-regression.ps1` | **76/76**，exit 0（`app\` 未动；该脚本的 `New-FakeTarget` 仍取 `app\` 作假目标，R4 改为本轮构建产物/显式夹具） |

**红 → 绿的记录**：

1. `[23]` 首次运行：`FAIL OneShot：ssh demo.invalid -- ls - kind=OneShot reason=bad-boundary`（1/364）。原因：把目标之后的 `--` 也当选项边界；ssh 在第一个非选项处即停止解析选项。修正：`--` 只在 `!destSeen` 时当边界，目标之后（含以 `-` 开头）一律 `remote-command`。→ 366/366。
2. r2-command 首次运行：`FAIL CLI 附加参数：Decision=stop/extra-arguments - a=stop r=one-shot-mode`（1/135）。R1 `Decide` 对 OneShot 统一 `one-shot-mode`，分类原因 `extra-arguments` 只在 wtop.log。修正断言为 `one-shot-mode` + wtop.log 断言 `reason=extra-arguments`。→ 146/146。
3. `diag-marker` 首次运行：A 段 `EvidenceObserved` 缺失、`Decision=exit-code-not-255`（3/36）。原因：`run` 是 OneShot，登录流只在注入器存在时被 `Feed`，OneShot 不产生 `EvidenceObserved`；A 段假对端还在等输入（旧脚本依赖已删除的强制交互变量）。修正：A 段改为负对照（显式设变量=1 → 仍 OneShot、无 AuthRequested/AuthDeliveryResult；不要求 `EvidenceObserved`，断言其不存在）；交互正例的 `EvidenceObserved source=terminal/trusted=false` 改由 r2-command `[3]` 断言。→ 36/36。
4. `retry-launch` 首次：`找不到未监听的本地端口`（端口探测时监听器尚未关闭，随便选都能连上 → 逻辑 bug，非产品问题）；修正为先 `Stop()` 再试连。→ 28/28。
5. 真实 `ssh -G` 发现：输出含 7 个 `identityfile`，旧 `TryParse` 把所有重复键都视为歧义 → 真实配置会永远 `config-unknown`。修正：只对分类相关键判冲突；新增 `[23]` 断言。原 `sessiontype none / sessiontype default` 冲突仍判未知（保留）。
6. 真实进程发现：有效配置 + exit 255（r2-command `[4]`）→ 注入真实发生（2 次 delivered）但 `Decision=manual`、无 `RetryScheduled`、只 1 次启动——证明 R2 的 `AutoFill/AutoRetry` 资格没有绕过 R1 的保守判断。

## 7. 未覆盖 / 未验证

- **真实连接恢复未验证**（本轮范围外；仍只有手动重试）。`-G` 核验与分类只针对上表；真实 `ssh` 只用于隔离配置的 `-G` 与 `127.0.0.1:<关闭端口>` 连接被拒，不连接任何真实主机/账号。
- 有效配置未覆盖：`Include` / `Match` / 通配 Host / `CanonicalizeHostname` / `%h` 等 token 展开 / `-o` 键缩写（OpenSSH 允许缩写；不在白名单 → `unknown-o-option` → 保守 OneShot）/ `ProxyCommand` 带参数（只按非空判 route=proxy-command → 仅手动）/ `ProxyJump=user@host:port` 语法（只判非空 → route=jump → 仅手动）/ `ControlMaster` 复用语义（`ControlMaster=no` 放行，其余 → OneShot）/ 系统级 ssh_config 的影响（`-F` 只隔离用户配置；系统级默认值可能进入 `-G`，其中分类相关字段仍按字段判定，未知/冲突 → 仅手动）。未知配置一律保留手动连接。
- `ssh` 可执行文件路径含空格未实测（配置路径含空格已实测：r2-command 的 `cfg dir\empty.config`）；`-G` 真实超时/超输出未触发（仅失败模拟 `FAIL` 与逻辑边界）；非英文 `ssh -G` 键名假定为固定英文（OpenSSH 输出）。
- `ssh -J` 的 r2-command 案例用测试宿主假 `-G`（`proxyjump jump.invalid`）；真实 `-G -J` 仅用于确认输出形状（§4），未真实执行跳板连接。
- **测试数字口径**：366 是自检断言数；146/36/28/76 是各脚本断言数；r2-command 的“实际启动数”指测试宿主非 `-G` 调用次数（每案例 1），不等于“成功建立连接次数”；`-G` probe 次数单列。
- 本机 ConPTY 清理仍 `Unknown` → 交互式实机 `manual/cleanup-unconfirmed`（05 的终端回收问题，未用 `CleanupOk=true`/加 Sleep 绕过）；`run` 正常退出 0 → `stop/exit-code-not-255`，`run` exit 255 → `stop/one-shot-mode`。
- 未做的 R3/R4：写入结果（短写/未知/取消语义、移除生产 `Writes` 原始字节集合）、事件时序与唯一终态、日志边界（GUI/临时文件/慢日志/维护清理）、文案/界面（节点择优暂停标注、手动重试说明、`WTOP_RECONNECT=0` 说明）、全部 Windows 验收与 `review\02-r4-acceptance.md`；`docs\03–07` 保留原计划。

## 8. 撤回办法

- `git revert` 本步提交即可回到 R1 的分类（若需保留更保守行为：保留旧 `OneShot` 判定思路也可）。**撤回时保留单次手动路径，不能重新加入 `WTOP_TEST_FORCE_INTERACTIVE` 或其它覆盖开关**；`wtop run` 始终一次性；`WTOP_RECONNECT=0` 仍总停止自动重试。
- 运行期无需额外开关：任何配置核验失败/未知 → 仅手动连接；生产 `AutoRetry=true` 只是资格（R1 证据规则仍要求 `Trusted` 来源，本机没有）。
