# 01·R3 补充 — 事件时间与唯一终态 / 写入结果 / 日志边界与留存（复审 R3）

- **基线**：`b563d5f81d95220546e7168a8c96a0eee7f9170d`（R2 提交，main）
- **本步提交**：`review\01-r3-diagnostics.md` 所在的 `step R3` 提交（`git log -1 --format=%H -- review/01-r3-diagnostics.md`）
- **范围**：只做 R3（docs/01 补丁）：观测时间/唯一终态、写入结果语义、日志与诊断边界/留存/慢写隔离、标记测试。
- **未改**：R1 资格/预算规则、R2 命令分类与测试宿主；R4 的文案/界面与全量 Windows 验收；`docs\03–07` 原计划保留；**未部署 `app\`**（仍 48adf3c 构建，`app\wtop.dll` 前 16 位 `3391030F…`）。
- **保留旧报告**：`review\01-result.md`、`review\02-result.md`、`review\02-r1-retry.md`、`review\02-r2-command.md` 原样保留；本文件只补充/纠正 R3 相关范围，不改写当时原始结果。

## 1. 对旧 01 报告的勘误（保留原结果，仅纠正测试范围）

旧 `review\01-result.md` §7 的两条 `[x]` 在当时（step 01）写得过满，R3 复审要求补做并纠正：

| 旧报告说法 | 当时的实际证据 | R3 的纠正/补充 |
|---|---|---|
| “标记测试（参数/提示词/远端正文/异常/OTP/种子）→ 日志/调试/**GUI/临时文件**不含标记”（旧 §7 第 114 行） | 旧 `diag-marker.ps1` 的 A 段只扫了 CLI 的 `wtop.log` 与 `diag\*.jsonl`；**没有运行 GUI / 受控异常 / 临时文件**，也没有“扫描器正对照”。当时 GUI/临时文件实为**未测** | 新增 `tests\r3-markers.ps1`（39 项）：真实 GUI 启动（临时 `WTOP_HOME`）、GUI 受控异常（`ThreadException` → `LogCrash`）、GUI 启动失败（`wtop.exe` 缺失 → `gui-start-failed`）、临时错误日志（测试专用 `TEMP`）、CLI 参数/文本、假 ssh 连接失败、诊断滚动（预置 >1MB → `.jsonl.1`）；先用临时正对照证明扫描器能发现六个标记，再移除正对照 |
| “只读目录/**慢接收器**不影响终端 I/O → C 场景 + selftest”（旧 §7 第 115 行） | 旧 C 场景只是“`logs` 是文件 → 快速失败”；当时 `Log.Write` 是**同步** `File.AppendAllText`（慢盘会拖住调用线程）；只有 Diag 有队列。selftest 只验证了 Diag 队列满丢弃 | `Log` 改为有界队列（2048）+ 后台 writer；新增 `WTOP_TEST_LOG_PAUSE=1` 测试缝只暂停文件写入：真实进程在暂停 writer 时仍输出前进、正常退出、`wtop.log` 不落盘、退出 < 20s；selftest [24.8] 验证 5000 条入队不阻塞、超限丢弃计数、`Flush(200)` 有界返回 false、恢复后 `Flush` true。旧报告把“不可写目录的快速失败”当成“慢盘不影响”是不成立的，已在 §4 改正 |
| 旧 diag B 顺序固定为 `ChildExited → PumpEnded → CleanupDone → Decision → SessionEnded`（旧 §5 第 97 行） | 这个顺序是 Run 返回后在主线程补写的；Join 1500/500ms 发生在写事件之前，**从顺序看不出哪一方先停止** | `PtyRunner` 在检测点回调（子进程退出/退出码查询后、各泵 ReadFile 返回时、Join 返回时）；`Diag.Event` 支持 `atMs`；`PumpEnded` 拆为按泵/阶段（`pump=output|input`、`phase=end|join`、`action=eof|read-failed|closed|joined|timeout|not-observed`）。新 B 断言：`ChildStarted>ChildExited>CleanupDone>Decision>SessionEnded` 且 `PumpEnded` 每项带泵/阶段，Cleanup≤Decision≤SessionEnded 的 elapsedMs |

> 旧报告 §5 的 261/261、40/40 等是**当时提交**的结果，保留不动；本文件 §5 是当前工作区在 R3 改动后的新结果（断言内容已变，不能直接比较数字）。

## 2. 改了什么

| 文件 | 变化 |
|---|---|
| `src\WriteResult.cs`（新增） | `WriteStatus{NotStarted, Complete, ShortWrite, Failed, Cancelled, Unknown}`；`WriteResult(Status, BytesWritten, ErrorCategory, ErrorCode)`；只有 Complete = 系统调用成功且实际字节数完整（仍只表示**本地完整写入**，不代表远端收到/认证通过/进入目标） |
| `src\SessionOwner.cs`（新增） | 每轮 attempt 的观测顺序与终态事件唯一所有者：`ChildStarted / ChildExitObserved(waitOk, exitKnown, code) / OutputEnded(eof|read-failed|closed) / InputEnded(eof|read-failed) / PumpJoined / CleanupDone(cleanup, disposeFailed) / Seal / Decide / Ended / RetryCancelled / Cancelled`；每次观测在检测点取 `atMs`，事件条目保留（测试可注入时钟与 sink）；`Decide`、`Ended`、`RetryCancelled`、`Cancelled` 各最多一次；Seal 之后只对启动过但未观察到结束的泵补 `not-observed` |
| `src\PtyRunner.cs` | 检测点回调：`OnChildExitedObserved(waitOk, exitKnown, exitCode)`（Wait 返回且只有在 Wait 成功、`GetExitCodeProcess` 成功后才读退出码）、`OnOutputEnded`、`OnInputEnded`、`OnPumpJoined`；`_closing` 时读结束记 `closed`，管道 EOF（109/38）记 `eof`，其它读失败记 `read-failed`；`WriteInput(byte[]) → WriteResult`：无效句柄/空数据 → NotStarted；成功且完整 → Complete；成功但部分 → ShortWrite；成功但 0 字节 → Unknown；失败 → Failed(win32, code)；异常 → Unknown(category, code) |
| `src\LoginFlow.cs` | `InjectionGate.TryWrite(flow, Func<WriteResult>)`：锁内复查（取消 → Cancelled；flow 不允许 → NotStarted；否则执行并返回写结果）；**短写/失败/未知在同一把锁里立即 `_cancelled=true` + 取消 token**，并发排队的下一个请求不会再抢写（修过一次真实竞态：晚到的 OTP 任务在“记录失败”与“取消”之间写入了第二次） |
| `src\AutoFillInjector.cs` | 删除生产 `Writes` 原始字节集合；构造参数 `Func<byte[], WriteResult>`；`AuthRequested{phase=queued, requestId, authKind}` 在排队时记；`AuthDeliveryResult{phase=result, action=written|short-write|write-failed|cancelled|skipped|unknown, errorCategory/errorCode}` 每请求唯一终态；只有 Complete → `written`；短写/失败/未知后关闭后续自动写入、不重发；排队后取消 → `cancelled`（无成功记录）；写入回调异常 → `unknown`；字节数组用后 `Array.Clear`；日志只写状态词，不写内容/长度/种子/验证码/提示 |
| `src\Diagnostics.cs` | `Diag.Event(..., long? atMs = null)`：elapsedMs 取事件实际发生时间，`tsUtc` 由 `atMs − 当前 elapsed` 回推（写盘延迟不改发生时间）；`ElapsedMs(sid)`（本进程会话内 Stopwatch 单调时钟）；`TrackSession(sid)` 登记/注销活动会话并在结束时做有界 Flush；`Maintain(dir, nowUtc, active, maxSessions, retention)`：只匹配 `^[a-z0-9][a-z0-9-]{3,31}\.jsonl(\.[12])?$` 的普通文件，跳过重解析点/目录/无关文件/同名前缀/未知后缀；跳过 active 集合与“组内任何分片最近 2 分钟仍写入”的活动会话；>7 天删除；按会话组保留最近 50 个非活动组（活动组不删、不占名额）；返回删除数；`EnsureWorker` 的 `MaintenanceOnce()` 从调用线程移到 worker 线程 |
| `src\Program.cs` | `using var sessionScope = Diag.TrackSession(sessionId)`；Requested：CLI 接收（`source=cli, phase=received`，带 `--session-id`）或直接 CLI 发起（`source=cli, phase=initiated`）；每 attempt 建 `SessionOwner`；`ChildStarted/ChildExited/PumpEnded/CleanupDone` 全部由回调/检测点发出（不再在 Run 返回后补写）；try/catch/**finally 统一终态**：先 `injector.Cancel()`、停 timer，再 `Dispose`（异常 → `MarkDisposeFailed`）、撤销未提交预约、计算显式 `cleanup`（localError/DisposeFailed → Failed；WaitFailed/OutputReadFailed/泵未 Join → Unknown）、`owner.CleanupDone(cleanup, disposeFailed)`、`owner.Seal()`；事实使用 `cleanup`、`DisconnectAtMs = exitKnown ? childExitTick : null`；`owner.Decide(outcome)`；手动/停止 `owner.Ended(...)`；等待取消/改档/预约失效：`owner.RetryCancelled(reason, "res-"+id, source)` + `owner.Ended(...)`（**不再有第二条本轮 Decision**）；`EvidenceObserved` 在 `OnOutput` 首次看到进入会话时记（尾部输出也算）；`Main` finally `Log.Flush(1500)` |
| `src\Log.cs` | 有界队列（2048）+ 后台单线程 writer（`wtop-log`）；调用方只格式化入队，不做磁盘 IO；队列满丢弃并计数（`DroppedCount`）；`Flush(timeoutMs)` 有界；滚动仍 2MB 保留 1 份；时间戳在调用时生成；测试缝 `WTOP_TEST_LOG_PAUSE=1`（只暂停文件写入，不改变程序行为/能力）与 `WriterPausedForTest`（进程内内部缝） |
| `gui\Program.cs` | `LogCrash`：只记 `category errorCode=N`（`Diag.ErrorSummary`），`gui.log` 与临时 `wt-otp-gui-error.log` 都不再写 `ex.ToString()/ex.Message/堆栈`；写后 `Log.Flush(800)`；`Application.Run` 后 `Log.Flush(1500)`；测试缝 `WTOP_TEST_GUI_THROW`：WinForms Timer 在 UI 线程抛受控异常（由 `ThreadException` 捕获、进程继续运行） |
| `gui\MainForm.cs` | `manager start: profiles=N`（不再打 home 路径）；连接日志去档案名/路径（`connectByName: items=N`、`profile not found`、`connect requested: selected=N`、`session=<id> connect`、`save failed: <summary>`）；3 处 `MessageBox ex.Message` → 本地化 `ErrorSummary`（新键 `gui.err.copyFailed/openInstallFailed/openLogsFailed`，zh/en）；`Requested{source=gui, phase=initiated}`；`wtop.exe` 缺失 → Requested(gui/initiated)+`SessionEnded{reason=gui-start-failed, source=gui}`；wt 失败且直连也失败 → `SessionEnded{gui-start-failed}`；之后 `Diag.Flush(500)` |
| `src\NodePicker.cs` / `src\ProfileStore.cs` | 2 处 `ex.Message` 日志 → `Diag.ErrorSummary(ex)`（不再打目标主机名/写配置路径原文）；LoadAll 的 `[warn]` 不再打文件名 + `ex.Message`，改为 `profile read failed: category errorCode=` |
| `locale\zh.json` / `en.json` | +3 个 GUI 打开/复制失败文案键 |
| `src\SelfTest.cs` | 新增 `[24]`（42 项断言；总数 366→408）：尾部输出参与汇总且单次决策、通道先失败、创建失败顺序、预约后取消/改档、写入结果全/短/失败/零写/无效句柄/取消/异常/晚到、短写后禁止后续写入、`atMs`/`tsUtc`、诊断维护（旧文件/无关/同名前缀/目录/活动集合/最近 2 分钟/50 组边界）、Log 队列暂停/丢弃/有界 Flush |
| `tests\diag-marker.ps1` | B 段顺序断言改为 R3 格式（关键顺序 + `PumpEnded` 按泵/阶段 + end 观察值 + Cleanup≤Decision≤SessionEnded）；总数 40/40（原 36 项，其中 B 顺序断言替换、新增分泵/阶段检查） |
| `tests\r2-command.ps1` | 正例 `AuthDeliveryResult` 断言 `delivered` → `written`（R3 语义）；其余不变 146/146 |
| `tests\r3-markers.ps1`（新增） | 39 项（见 §1/§5）：正对照 + GUI 启动/受控异常/启动失败/临时日志/CLI/连接失败/诊断滚动/慢日志暂停/汇总扫描 + “未测/不适用”清单；GUID 目录、环境快照/恢复、硬超时、只结束自己启动的 GUI/wtop 进程、`-ForceAbort`（14 个变量） |

## 3. R3 §一「最少要验证的顺序」对照

| 场景 | 验收要求 | 证据 |
|---|---|---|
| 子进程先退出，最后一段输出稍后到达 | 尾部事实参与本轮汇总，汇总后只做一次决定 | 纯逻辑 `[24.1]`：`owner.ChildExitObserved(100)` 后 `FlowRig.Feed` 最后一段 `Last login/shell prompt` → `SessionEntered=true`（尾部输出经注入器喂 LoginFlow）→ 汇总 facts（`Target=TerminalOnly`）→ `manual/terminal-evidence-only`；`owner.Decide` 第二次返回 false；顺序 `ChildStarted>ChildExited>(end+join×2)>CleanupDone>Decision>SessionEnded`，`ChildExited.atMs=100`（不是汇总/写盘时间）。真实进程的事件顺序（检测点）由 diag-marker B 与 §5 的探测验证 |
| 输出先异常结束，子进程尚活着 | 先看到通道错误；05 有界收尾前报告缺口，不能声称已恢复 | 纯逻辑 `[24.2]`：`OutputEnded("read-failed")` 先于 `ChildExitObserved`（`OutputEndObserved && !ChildExitSeen`）；`ChannelFault=true` → `manual/local-error`；无 RetryScheduled；事件顺序 read-failed 的 `PumpEnded` 在 `ChildExited` 之前。**真实 read-failed 触发未测**（见 §6）；05 未实现有界收尾，`Cleanup=Unknown` 不写成 Clean |
| 创建子进程失败 | 没有虚假的 ChildStarted/ChildExited；清理结果先于 Decision；SessionEnded 最后 | 真实进程 `r3-markers [4b]`：profile 命令为不存在的 exe → 退出码 **1**；事件无 `ChildStarted`/`ChildExited`；`CleanupDone>Decision>SessionEnded`；`Decision=manual/local-error`；`SessionEnded` 恰 1 条。纯逻辑 `[24.3]` 同样顺序。代码路径：`EnterRawMode`/建管道/`CreateProcessW` 抛异常 → `localError` → finally 撤销预约+Dispose+`CleanupDone(Failed)`+Seal → facts `ExitCodeKnown=false` → local-error |
| 已预约后用户取消或改档 | 没有第二条本轮 Decision、没有新增启动、SessionEnded 恰好一次 | 纯逻辑 `[24.4]`（生产无可信证据，到不了等待；只有纯逻辑可注入可信来源）：`Decide(retry)` → `TryReserve` → 改档：`RetryCancelled("profile-changed","res-N")` + `Ended` → Decision=1、SessionEnded=1、`ExtraLaunched=0`；取消分支：`Cancelled`+`RetryCancelled`+`Ended` → Decision=1、SessionEnded=1、`ExtraLaunched=0`、`TryConsume` 返回 false。Program 的两个等待分支用 `owner.RetryCancelled/Ended`，不再写 Decision。R1 的 `[10]/[22]`（取消优先/改档版本比较/预约不计数）仍通过 |
| 日志被禁用或队列溢出 | 行为不依赖日志是否成功写盘；计数由测试宿主独立核验 | `[24.8]`（进程内）：`WriterPausedForTest=true` → 5000 条入队耗时 <2s、`DroppedCount` 增加（>5000−2048−5）、`Flush(200)=false`（有界）、恢复后 `Flush=true` 且落盘隔离目录。真实进程 `r3-markers [7]`：`WTOP_TEST_LOG_PAUSE=1` → 假对端 stdout 标记照常前进、exit 0、`wtop.log` 不落盘、退出 <20s（含 1.5s 有界 Flush）、diag 仍工作。`diag-marker C`（logs 为文件）仍通过（40/40；C 段在 OneShot 下不代填，假对端不再读输入） |

## 4. 写入结果（R3 §二）逐项

| 要求 | 实现/证据 |
|---|---|
| 改写入接口，返回明确结果；区分未开始/本地完整写入/被取消/写失败/短写/未知 | `WriteResult` + `WriteStatus`；`PtyRunner.WriteInput` 按 `WriteFile` 返回值与 `written` 字节数分类；`InjectionGate.TryWrite` 返回 WriteResult（取消→Cancelled、flow 不允许→NotStarted） |
| 只在系统调用成功且实际字节数完整时记本地写入成功；不得当作远端收到/认证通过/进入目标 | `RecordDelivery` 仅 `Complete` → `action=written`；日志 `password write complete (local only)`；R3 文案/报告明确该状态只是本地 |
| 短写/未知/失败后关闭该请求自动写入，禁止整份重发；排队与真正写入分开；写 unknown 不能填 delivered | Gate 锁内原子取消（见 §2）；`AuthRequested{phase=queued}` 在排队时、`AuthDeliveryResult{phase=result}` 在写入后；短写 `short-write`、失败 `write-failed`、未知/零写 `unknown`；`[24.5]` 覆盖全写/短写/失败/未知(零写→Unknown)/无效句柄(NotStarted)/取消(Cancelled)/异常(Unknown)/晚到(written 只 1 条)；短写后 OTP 提示不再写入（总调用 1 次） |
| 移除生产对象中的 `Writes` 原始字节集合 | `AutoFillInjector.Writes` 已删；`src\*.cs` 中不再有 `Writes`/`WritesRaw` 生产成员（SelfTest 剩余只是文案里的 `writes=` 字样）。替身 `FlowRig` 只记 `WriteCalls/SawPassword/SawOtp/SawOther`（次数与是否符合预期），不保存内容/长度 |
| 分别注入全写、短写、零写、无效句柄、取消、异常、晚到结果；每请求最多一个终态，只有完整写入得本地成功；排队后取消不留下成功记录 | `[24.5]` 八个小场景 + `[9b]` 闸门取消断言；`r2-command` 正例真实进程 2 次 `written`；`diag-marker` A（OneShot）无 `AuthRequested` |
| 06 再处理分跳/接管/串行化 | 本轮未做（报告 §6 未测/后续） |

## 5. 实测结果（2026-12-28，Windows / dotnet 10 / pwsh 7；当前工作区）

| 命令 | 结果 |
|---|---|
| `dotnet build .\wtop.csproj -c Release` / `dotnet build .\gui\wtop-gui.csproj -c Release` | 均成功（0 error；GUI 0 警告） |
| `.\bin\Release\net10.0\win-x64\wtop.exe selftest`（`WTOP_DIAG=0`） | **408/408**（R2 为 366/366；新增 `[24]` 42 项） |
| `pwsh -NoProfile -File .\tests\diag-marker.ps1` | **40/40**，exit 0 |
| `pwsh -NoProfile -File .\tests\r2-command.ps1` | **146/146**，exit 0 |
| `pwsh -NoProfile -File .\tests\retry-launch.ps1` | **28/28**，exit 0 |
| `pwsh -NoProfile -File .\tests\r3-markers.ps1` | **39/39**，exit 0（真实 GUI 进程 ×3 + CLI 会话 ×4 + 慢日志会话；正对照先检后删） |
| `...\tests\deploy-regression.ps1` | **76/76**，exit 0（未部署 `app\`；`New-FakeTarget` 仍取 `app\`，R4 改构建产物/显式夹具） |
| `diag-marker.ps1 -ForceAbort` / `r2-command.ps1 -ForceAbort` / `r3-markers.ps1 -ForceAbort` | 均 exit 0：7 / 15 / 14 个环境变量恢复 |

**观测到的真实进程顺序示例**（`wtop --session-id s-r3probe1 run fake -- pwsh peer.ps1`，假对端打印 `Password:`、`Last login`、shell 提示后 400ms 退出 255；重定向 stdin）：

```
ChildStarted  at 110   (source=process)
PumpEnded     at 115   pump=input  phase=end   action=eof        ← 输入泵先结束（stdin 重定向）
ChildExited   at 4677  phase=exit-known (exitCode=255)
PumpEnded     at 6194  pump=output phase=join  action=timeout    ← 1500ms 内未确认
PumpEnded     at 6194  pump=input  phase=join  action=joined
PumpEnded     at 6197  pump=output phase=end   action=closed     ← Dispose 关闭伪控制台后的实际结束
CleanupDone   at 6198  phase=cleanup action=unconfirmed pump=timeout errorCategory=unconfirmed
Decision      at 6204  action=manual reason=cleanup-unconfirmed
SessionEnded  at 6205  reason=cleanup-unconfirmed
```

说明：`CleanupDone=unconfirmed` 是当前 ConPTY（输出泵 Join 超时）的事实；没有用 `CleanupOk=true`/加 Sleep 绕过。`PumpEnded` 的 `join timeout` 与 `end closed` 同时存在并不矛盾：超时只表示当时未确认；`closed` 是 Dispose 关闭伪控制台后读返回的实际观察。

**红 → 绿记录（R3）**：

1. `SelfTest` 旧断言 `otp inject cancelled` 文案变了（`otp write cancelled`）→ 更新断言；短写并发 OTP 竞态（`[24.5]` 短写后仍写出 1 次 OTP，calls=2）→ `InjectionGate.TryWrite` 锁内原子取消 → 1 次调用，408/408。
2. `[24.7]` 维护测试初次抛 `access errorCode=-2147024891`：`File.SetLastWriteTimeUtc` 用在目录上 → 改 `Directory.SetLastWriteTimeUtc`。
3. `pump` 事件顺序最初把旧合并的 `PumpEnded` 当新事件比较（diag-marker B `PumpEnded>ChildExited>...`）→ 按实际（输入泵先 EOF；输出 end 在 dispose 后）改断言为关键事实顺序 + 泵/阶段枚举；40/40。
4. `r3-markers` 初次：正对照循环 `foreach ($m ...)`（PowerShell 大小写不敏感）覆盖标记表 `$M` → `$M.Crash/$M.Cli` 变 null（GUI 不崩溃、后续索引 null 异常）→ 循环变量改 `$mk`；GUI 受控异常最初用 `Application.Idle` 抛会成致命异常并把原文打 stderr → 改 WinForms Timer Tick（ThreadException 捕获、进程继续、stderr 空）；直接 CLI 带 `--session-id` 按语义算 received → 用例改为不带 `--session-id` 运行、自动发现会话文件断言 `initiated`；39/39。
5. 真实 `ssh -G` 输出含 7 个 `identityfile` 的问题已在 R2 修（R3 回归仍通过）。

## 6. 未测 / 缺口 / 说明

- **真实异常通道**：真实进程里“输出先 read-failed、子进程仍活着”未触发（代码路径由读失败分支与纯逻辑 `[24.2]` 覆盖；真实观测到的是 dispose 后的 `closed`）。`WaitFailed` 真实触发（`WaitForSingleObject` 失败）未测，仅字段/纯逻辑；`ChannelFault` 真实触发未测。05 的终端生命周期未实现，**不通过强制 CleanupOk / 加等待 “恢复” 自动重连**。
- **慢日志**：`WTOP_TEST_LOG_PAUSE=1` 暂停 writer 后验证了输出前进与退出有界；终端**按键输入**在慢日志下的接收未在脚本里模拟（非控制台 stdin 下输入泵立即结束）→ 未测；进程内 `[24.8]` 证明了入队不阻塞、丢弃计数、Flush 有界。
- **GUI**：已用真实 GUI 进程验证启动日志（无 home 路径）、受控异常（`LogCrash` 只写 `invalidop errorCode=0`，gui.log + 测试专用 TEMP 的 `wt-otp-gui-error.log`，无原文/堆栈/路径）、启动失败（`wtop.exe` 缺失 → gui 发起 `Requested{gui/initiated}` + `SessionEnded{gui-start-failed}`）。**未测**：GUI 正常连接路径（拉起 `wt.exe` 新标签 / 回退直连 wtop；不拉起真实终端窗口）、连接失败/成功弹窗的文本（模态框不读取）、GUI 对话里的 `ex.Message` 提示（ProfileDialog 的 Warn 文案保持原样）。`WTOP_TEST_GUI_THROW` 只是测试缝（UI 线程受控异常），不改变连接行为。
- **诊断维护**：重解析点（junction/symlink）跳过未实测（需建重解析点；代码按 `FileAttributes.ReparsePoint` 跳过）；活动会话仅用进程内 active 集合 + mtime 2 分钟规则（跨进程“正在写”的会话靠 2 分钟窗口，不是跨进程锁）；滚动测试用预置 >1MB 文件触发，未产生真实 1MB 会话流。**未对用户真实日志目录做清理实验**（只在临时目录）。
- **诊断/日志跨进程时钟**：`elapsedMs` 只在本进程内（GUI 与 CLI 各自从各自首个事件起算）；跨进程用 `tsUtc`（主机墙钟，毫秒）；`atMs` 是同进程会话内时间回推的 `tsUtc`，不把两个进程的 `elapsedMs` 当同一时钟。`--session-id` 由调用方（GUI 或脚本）传入时 CLI 记 `received`；直接 CLI（不带 `--session-id`）记 `initiated`。GUI 发起+CLI 接收的配对只验证了事件字段与独立进程行为，未在同一真实 GUI→WT→CLI 会话里跑（GUI 正常连接未测）。
- **测试缝说明**：`WTOP_TEST_LOG_PAUSE=1` 仅暂停日志 writer，不改变任何命令/连接能力；`WTOP_TEST_GUI_THROW` 仅在 GUI 里抛受控异常以验证 LogCrash；`WTOP_TEST_LOG_PAUSE`/`WTOP_TEST_GUI_THROW`/`WTOP_TEST_FORCE_INTERACTIVE` 均已从 `src\*.cs` 的 CLI 能力路径移除（后者在 R2 已删）。`Log.WriterPausedForTest`/`Diag.WorkerPausedForTest` 是 in-process 内部缝，生产不设置。
- **旧报告遗留**：`review\01-result.md` 的 §5 数字（261/261、40/40）与旧 B 顺序是 step 01 时的记录，保留不改；以本文件 §5 为当前结果。`docs\03–07` 仍未开始；`app\data\logs` 的旧版存量敏感物（`ssh-node-pick-*.cfg` 等）不在 R3 范围内，未触碰。
- **撤回/开关**：`git revert` R3 提交；`WTOP_DIAG=0` 关诊断采集（不恢复敏感日志）；`WTOP_RECONNECT=0` 总停止自动重试；`Log` 若 revert 会回到同步写（不推荐）。没有新增能力型环境变量。
- 下一步：**R4**（Windows 全量验收 A1–A9 签收表、文案/界面、`deploy-regression` 的夹具不依赖 `app\`、`review\02-r4-acceptance.md`）。R3 后生产仍不自动重连（R1 证据规则不变），`app\` 未部署。
