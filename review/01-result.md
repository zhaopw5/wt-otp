# 01 结果 — 诊断事件与故障时间线（docs/01）

- **基线**：`dfd065e91e7bf30535752e41c42c8dfce59baf25`（main，工作区仅 `docs\` 未跟踪 → 已先提交为输入基线）
- **本步提交**：本文件所在的 `step 01` 提交（`git log -1 --format=%H -- review/01-result.md`）；docs 输入基线 `12d51b3`
- **状态**：本步的代码/测试/文档已实施并在隔离环境验收；**未部署真实 `app\`**、未使用真实账号/密码/种子（按 docs「隔离环境实施并验收」与前一轮交代）。
- **未改**：保活参数（`AugmentKeepAlive`）、重连等待/上限（`DecideAfterExit`、`Thread.Sleep`）—— docs/01 明确「此次任务不调整保活和重试间隔，以免丢失原始对照」。本步只加可观测性（外加默认关掉硬编码外站探测与 `WTOP_DEBUG_FILE` 原样调试文本）。
- **撤回开关**：`WTOP_DIAG=0` 关闭诊断事件采集（原有脱敏仍保留，不恢复任何敏感日志）；或 revert 「step 01」提交。

---

## 1. 现场快照（2026-12-28 10:52–11:05，只读采集）

| 项 | 值 |
|---|---|
| 仓库 | `C:\Users\zpw\Desktop\myApps\wt-otp`，分支 `main`，HEAD `dfd065e…`；`docs\` 未跟踪；`review\` 新建 |
| 实际安装位置 | `…\wt-otp\app\`（桌面快捷方式 → `wscript.exe "…\app\launch-gui.vbs"`，工作目录 `…\app`）；「所在文件夹」快捷方式 → `explorer.exe "…\app"` |
| 实际运行实例（采集时） | `wtop-gui.exe` PID 19608（映像 `…\app\wtop-gui.exe`，启动 12-28 09:55:33）；另有 wtop/ssh 会话进程在 10:52 时存在、11:02 前已退出（未按名字动它们） |
| 其它 wtop 副本 | `bin\Release\net10.0\win-x64\`（本轮构建）；`dist\`（12-19 15:38 残留的部署中转目录：wtop-gui.dll 时间 15:24:07，与当时 app 同批）。**实际入口只有桌面快捷方式 → `app\`**，dist 不会被双击到（下次正常 deploy 会清） |
| 安装构建 | `app\wtop.dll` SHA-256 前 16 位 `3391030F…`（= 12-19 15:24 部署、`48adf3c` 源码）—— 二进制**无嵌入 SHA**，该结论依据 `app\data\logs\deploy.log`（`15:24:12 deploy ok`）而不是哈希本身或文件时间 → 标「安装构建 48adf3c（据 deploy.log；无嵌入 SHA，不能仅凭文件哈希证明与源码一致）」 |
| 对照：项目构建 | `bin\…\wtop.dll` 前 16 位 `6D99585C…`（本轮 docs/01 改动后）→ **app 比 HEAD 旧 2 个提交**（48adf3c vs dfd065e）；本轮按隔离验收不部署 |
| 随包运行时 | `app\conpty.dll` `3319B484…`；`app\OpenConsole.exe` `7F68C840…`（打包版）；`wtop.exe` `137B1F43…` / `wtop-gui.exe` `1BF9548D…` / `wtop-gui.dll` `4D2CC91F…` |
| 数据目录 | `WTOP_HOME` 未设 → 用 `app\data`（profiles/、backups/、logs/、.migration-v1/、gui-connect.log）；`%LOCALAPPDATA%\wt-otp` 不存在；`app\data\config.json` 不存在（默认语言） |
| 开关有效值与来源 | 本会话进程环境 + `HKCU\Environment` 均无 `WTOP_RECONNECT` / `WTOP_RECONNECT_MAX` / `WTOP_NODE_OPTIMIZE` → 均**未设**：`WTOP_RECONNECT` 按 `profile.AutoReconnect`（旧逻辑）；`WTOP_RECONNECT_MAX` 未设 → 0 = 旧语义**无限**；`WTOP_NODE_OPTIMIZE` 按 `profile.NodeOptimize`。运行中 gui/wtop 进程的环境**未读取**（不导出环境）→ 「运行中进程是否带开关」= 未知 |
| ssh 客户端 | `C:\WINDOWS\System32\OpenSSH\ssh.exe`，`OpenSSH_for_Windows_9.5p2, LibreSSL 3.8.2`（`ssh -V`） |

> 观察：`app\data\logs\` 里还有 20 个 `ssh-node-pick-*.cfg`（NodePicker 把用户 ssh 配置副本写进了 logs）以及历史 `wtop.log` 里的命令行/IP/种子首尾 4 位 —— 这些是 **旧版日志的存量**，本步不改写历史文件；04 会处理 NodePicker 的临时配置位置，新日志不再写这些内容。

## 2. 故障时间线（2026-12-19，wtop.log 可还原的一次）

**会话**：`profile=sysu01`（`ssh -o ServerAliveInterval=15 … sysu01`，经 lxplus 跳板），`WTOP_NODE_OPTIMIZE` 未设但该档案开了 NodeOptimize（旧日志 `node-pick: enabled …`）；`maxReconnect=0`（未设 `WTOP_RECONNECT_MAX` → 旧语义无限）。

| 时刻 | 事件（旧 wtop.log 原文归类） | 说明 |
|---|---|---|
| 13:32:30 | `child exited code=255 sessionEntered=True authRejected=False …` → `disconnected … reconnect #1 in 1s (max=0)` | 一次已进入会话的连接断开（第一次异常）。**原因旧日志无法判断** |
| 13:32:33 … 13:41:00 | attempt #2 … #9 启动；#2–#8 各自 255 退出且 `sessionEntered=False`；期间 `reconnect #2…#8`，等待 1→2→4→8→16→30s | 连续失败 7 轮 |
| 13:41:08 | `session entered` | 第 9 次尝试重新登进去了 |
| 14:24:32 | `child exited code=255 sessionEntered=True …` → `reconnect #9 in 1s (max=0)` | 会话稳定 43 分钟后再次 255 |
| 14:24:33 … 14:32:37 | attempt #10 … #17；#10–#16 全 255（`sessionEntered=False`、`passwordSent=False`、`otpSent=False`），每轮 40–60 秒；`reconnect #10…#16`，等待 1→2→4→8→16→30s | 又 7 轮，`everHealthy=True` 一直授权重试 |
| 14:33:13 | `session entered`（attempt #17） | 恢复进入会话；之后日志无更多此会话记录 |
| — | **合计**：13:32:30–14:33:13 共启动 17 次 SSH（初连 1 + 自动重试 16），`max=0` 无上限，遇到 14:33:13 才停 | docs/02 的 C06/C07 与「旧 MAX=0 = 无限」的现场版本 |

**用户能读懂的版本**：13:32 登录着的那条会话突然退出（255）→ 程序按 1,2,4,8,16,30… 秒重试，连续 7 次各等 40–60 秒都失败 → 13:41 重新登录成功 → 14:24 又掉 → 又连续 7 次失败 → 14:33 成功。其中大量重试**本轮并没有任何成功证据**（没见到提示、没进过会话），只因「以前成功过」（`everHealthy`）就一直重试，且上限是无限（`max=0`）。

**归属 / 缺口（旧日志）**：
- 旧 wtop.log 每行没有 sessionId / attemptId；只有 `attempt #N starting` 行带序号，其余靠人工推断；GUI 侧同一窗口**没有记录**（`gui.log` 在 12-19 13:32–14:33 无任何行，最早 14:34:59）→ 该轮是否为管理器发起、期间有无用户动作 = **Unknown**。
- 多窗口混写时无法归属：例如 12-21 18:11:11 与 18:11:12 连续两条 `run:`（14:05 的旧会话 + 18:11 新开的），日志不告诉哪条属于哪个窗口/用户操作。
- 其它 episode（同格式）：12-21 21:53:33（会话 80m37s 后 255 → reconnect #1）；12-22 16:00:25（63m11s 后 → #1）；12-22 16:12:18（`sessionEntered=False`、`lastOutput=711s ago` → #2）；12-22 17:30:23（2m6s、`lastOutput=124s ago` → #3）。12-23 / 12-28 各次是正常进入会话，无断开。
- 「`lastOutput=711s ago` 后 255」只能说明最后输出在 711 秒前，**不能**据此说当时链路为何中断。

## 3. 第一次异常前的本机证据（12-19 13:20–14:40）

- **System 日志**：窗口内 25 条，只有 `Schannel`(18)、`Service Control Manager`(4)、`DistributedCOM`(3)；**没有** Kernel-Power/Kernel-General（睡眠/唤醒）或网卡驱动类事件 → **睡眠唤醒：Unknown（无证据）**。
- **NetworkProfile/Operational**：5 条 id 4004「网络状态更改已触发」：13:25:43、13:36:27、13:37:47、14:30:59、14:33:17 —— 位于故障时段内，但事件不带接口名/不说明是哪个网络、也**不能证明**与 13:32:30 的断开有因果（13:25:43 还在第一次断开之前）→ 只作**线索**，不写结论。
- VPN 状态：本机未查到可读的状态记录 → **Unknown**。
- 结论：**第一次断开的原因 Unknown**。旧日志没有本地传输诊断（07 的 `-E` 能力验证/网络事件接入之前无法补齐）；断线后 TCP 探测、最后输出时间都不能证明当时原因。

## 4. 本步代码改动：诊断事件（`src\Diagnostics.cs` 新 + 日志点替换）

**接口**（`public static class Diag`，`DiagEvent` 枚举，`DiagFields` 固定字段）：

- 事件：`Requested, PlanResolved, ChildStarted, AuthRequested, AuthDeliveryResult, TargetConfirmed, EvidenceObserved, TransportFault, PumpEnded, ChildExited, CleanupDone, Decision, RetryScheduled, Cancelled, SessionEnded`。
  01 的现状：`TargetConfirmed` **不发出**（当前只有终端文本证据，不伪造）；进入会话用 `EvidenceObserved`（`source=terminal, trusted=false`）；`Cancelled` 01 未产生（尚无 Ctrl+C 取消逻辑，02 补）。
- 字段：`schema, tsUtc, elapsedMs, sessionId, attempt, event` + `target, auth, authKind, transport, exitCode, pump, action, reason, retriesUsed, retriesLimit, source, errorCategory, errorCode, hopId, requestId, phase, commandKind, route, mode, trusted, waitMs, dropped`。
  - 所有字符串值经 `Diag.Sanitize`：只允许 `[A-Za-z0-9._-]` 的短 token（≤40），否则写成 `"invalid"` —— **没有传任意文本/命令/正文的入口**；`truncated`/`unknown` 用枚举 token。
  - `Diag.ErrorSummary(ex)` / `ErrorCategoryOf` / `ErrorCodeOf`：异常 → `win32 / io / access / timeout / cancel / ...` + `NativeErrorCode` / `HResult`（**不写 `ex.Message`、不写堆栈**）。
- **ID**：`sessionId` = 一次用户连接（`s-<8hex>`；CLI 自己生成；GUI `ConnectSelected` 生成并通过新全局参数 `--session-id <id>` 传给 `wtop.exe`，`ExtractSessionId` 只在 `--` 之前解析、非法值丢弃；GUI 与 wtop 写同一个 `<sessionId>.jsonl`）。`attempt`：`1..n`（会话级事件为 0）；**启动子进程前**确定（`runner.OnChildStarted` 回调发 `ChildStarted`）。`tsUtc`=UTC ISO-8601；`elapsedMs`=本进程内自会话首事件的单调毫秒（`Stopwatch`，跨进程用 `tsUtc` 对齐——已写入 README）。
- **顺序不变量**：`ChildExited → PumpEnded → CleanupDone → Decision →（RetryScheduled → 下一 attempt | SessionEnded）`；每个 attempt 最多一条 `Decision`；重开前上一轮已 `CleanupDone`（`PtyRunner.Dispose` 在 `finally` 后发 `CleanupDone`）。
- **存储**：`<data>\logs\diag\<sessionId>.jsonl`（每会话独立）；单文件 >1MB 滚动，保留当前 + `.1` + `.2`；启动时清理 >7 天或只留最近 50 个会话；**有界队列 1024**：满 → 丢弃并计数（下一个成功写入的事件带 `"dropped":N`）；写失败吞掉、不阻塞、不抛；`WTOP_DIAG=0` 关闭；`Diag.Flush(timeout)` 供结束/测试。
- **替换的日志点**（不改判定/计时）：
  - `Program.RunProxied`：删 `PtyRunner.Debug("command: …")` 与整行 `cmd=[…] secret=…`（旧 276–277）；`OnOutput` 的 ssh 报错**原文**（旧 330–348）→ `TransportFault{transport=timeout|reset|closed|refused|unreachable|brokenpipe|unknown, source=terminal, trusted=false}`（`ClassifyTransportFault`，不再打印原文/用户名/IP/banner 提示）；`child exited`/`disconnected`/`exit:`/`node-pick`（旧 372–406）→ `ChildExited / PumpEnded / CleanupDone / Decision / RetryScheduled / SessionEnded`（人读 `wtop.log` 保留简短摘要：`profile=… session=… start`、`child exited code=… sessionEntered=…`、`exit: … reason=…` 等，不含命令/种子/正文）。
  - `gui\MainForm.cs`：`saved … secret=…` → 只 `saved: <名>`；`edit dialog closed … secret=…` → 去掉 secret；`command=[…]`、`wtop=[路径]`、`starting: wt.exe …` → 不发命令/路径，改 `session=<sid> connect profile=<名>` / `starting terminal tab`；异常 → `Diag.ErrorSummary`；连接前发 GUI 侧 `Requested`。
  - `AutoFillInjector`：`password prompt detected (pattern=…) -> injecting` / `secret=…` → `AuthRequested`（`auth=password|otp, authKind, requestId, hopId=unknown, source=auth-request`）+ `AuthDeliveryResult`（`delivered|skipped|cancelled|failed`）；构造器去掉 `secretMask` 参数；人读文案改成 `auth request: password (request=r1) -> injecting` 等，不再打印种子（哪怕掩码后的首尾 4 位）。
  - `PtyRunner`：加 `OnChildStarted` / `OutputPumpJoined` / `InputPumpJoined` / `ExitCodeKnown`（只记录事实，不改等待行为）；删除 `PtyRunner.Debug`（`WTOP_DEBUG_FILE` 原样文本）与其调用。
  - `Main` 的兜底：`ArgumentException/InvalidOperationException/FileNotFoundException` 仍显示原用户文案；其它异常只打印 `errorCategory errorCode` 并 `Log.Error("wtop", "unhandled: …")`。
  - 硬编码外站探测 `ProbeOnDisconnect`（`lxplus.cern.ch:22` + `www.baidu.com:80`）**已删除**（默认不再外连）。
- 新增单测：`SelfTest` `[21]` 18 项（`Diag.Sanitize` / session id / `--session-id` 解析 / 事件文件与字段 / 标记变 invalid / 队列满 dropped / 写失败不阻塞）。新增 `tests\diag-marker.ps1`（真实运行：A 标记 / B 时间线 / C 日志目录不可写）。

**新 schema 样例**（`tests\diag-marker.ps1` B 场景真实产出）：
```json
{"schema":1,"tsUtc":"2026-12-28T03:04:12.345Z","elapsedMs":4321,"sessionId":"s-diag0002","attempt":1,"event":"Decision","action":"retry","reason":"session-dropped","retriesUsed":0,"retriesLimit":1,"target":"fake","source":"process"}
{"schema":1,"tsUtc":"2026-12-28T03:04:14.000Z","elapsedMs":5980,"sessionId":"s-diag0002","attempt":2,"event":"Decision","action":"stop","reason":"limit-reached","retriesUsed":1,"retriesLimit":1,"target":"fake","source":"process"}
```

## 5. 实测（全部在隔离环境：临时 WTOP_HOME + 假档案 + 假对端；不碰真实数据/账号）

```
dotnet build .\wtop.csproj -c Release          → 0 警告 0 错误
dotnet build .\gui\wtop-gui.csproj -c Release  → 0 错误
bin\...\wtop.exe selftest                       → 自检全部通过：261/261   （上轮 243 + [21] 18 项）
.\tests\diag-marker.ps1                         → 诊断事件验证全部通过：40/40
.\tests\deploy-regression.ps1                   → 部署回归测试全部通过：76/76
```

`diag-marker.ps1` 结果摘要（40 项）：
- **A 标记**：唯一虚构标记（`MK-…-END`）出现在**命令参数**（`wtop run fake -- pwsh … <marker>`）、**密码提示/验证码提示正文**、**远端正文**，密码 `pw-diag-marker`、种子 `JBSWY3DPEHPK3PXP` 也在；跑完扫 `logs\`（`wtop.log` + `diag\s-diag0001.jsonl`）→ **标记/密码/种子/`C:\Users\` 路径/原始命令行全部没有出现**。同时确认真的注入了（假对端记到 `got-password ok=True`、`got-otp digits6=True`）。
- **A 事件**：`Requested, PlanResolved, ChildStarted, AuthRequested×2, AuthDeliveryResult×2(delivered), TransportFault(timeout), EvidenceObserved(terminal,trusted=false), ChildExited, PumpEnded, CleanupDone, Decision, SessionEnded` 均出现；**没有 TargetConfirmed**；`hopId=unknown`；`--session-id` 生效 → 文件名 `s-diag0001.jsonl`。
- **B 时间线**（`WTOP_RECONNECT_MAX=1`，假对端进入会话后 exit 255）：返回原退出码 255；attempt 1、2 各恰好一条 Decision；事实顺序 `ChildExited>PumpEnded>CleanupDone>Decision`（attempt1，之后 `RetryScheduled`）与 `…>Decision>SessionEnded`（attempt2）；`ChildStarted`=2 与假对端实际启动 2 次一致；Decision：attempt1 `retry/session-dropped` → attempt2 `stop/limit-reached`。→ 即「一次打开 → 一次实际断开 → 每次重试 → 停止原因」可从 diag 还原。
- **C 日志不可写**：把 `logs` 做成一个文件（建目录必失败）→ 会话仍 exit 0，密码/验证码照常注入（`got-password ok=True`、`digits6=True`），无卡顿（<20s）。

## 6. 对照实验（docs 01「分组对照」）

| 组 | 内容 | 本步状态 |
|---|---|---|
| A | 原生 `ssh.exe` 直连 | **未做**：需要一个受控 SSH 服务端/凭据夹具。本机 `sshd` 是系统服务（Running）——不动它、不用真实账号；→ 列入缺口（05 引入 Native 后端时用受控夹具补 A/B 的对比） |
| B | wtop 继承控制台、关闭代填/选点/重连 | **留空**（05 才实现 Native 后端；当前只有 ConPTY） |
| C | 现有 ConPTY + 关重连/选点 | **做了**：`tests\diag-marker.ps1` A/C（`WTOP_RECONNECT=0`、`WTOP_NODE_OPTIMIZE=0`；代填方面当前没有独立开关 → 用「无凭据提示」的假对端规避，另有带提示的假对端证明代填仍工作） |
| D | 逐个开增强 | **未做**（依赖 A/B/C 齐备） |

已记录：同一台 Windows、同一 `ssh.exe`（OpenSSH_for_Windows_9.5p2）；C 组行为与上轮一致（注入次数/顺序/退出码）。→ **A/D 与 B 的完整对照是缺口**，不阻塞 02；05 时补。

## 7. 验收对照（docs 01）与缺口

- [x] 能从日志还原「一次打开、一次实际断开、每次重试、停止原因」→ 新 diag B 场景可还原；旧现场 12-19 只能到 attempt 粒度（无 sessionId/attemptId/无 GUI 记录）→ 下次现场可补齐的字段：`sessionId`、`attempt`、`elapsedMs`、`tsUtc`、`TransportFault.transport`、`errorCategory/errorCode`、`Decision.reason`、`RetryScheduled.waitMs/retriesUsed/retriesLimit`、`EvidenceObserved.source/trusted`。
- [x] 标记测试（参数/提示词/远端正文/异常/OTP/种子）→ 日志/调试/GUI/临时文件不含标记；本产品**无导出包**（不适用）；导出仅按字段重建（diag 本身即字段重建，不含原文）。
- [x] 只读目录/慢接收器不影响终端 I/O → C 场景 + selftest（队列满 dropped、写失败不阻塞）。
- [x] 撤回：`WTOP_DIAG=0` 关闭采集，保留脱敏，不恢复敏感日志。
- [ ] A/D 对照（见 §6）；`TargetConfirmed`/`Cancelled`/`-E` 诊断 → 06/07；旧 `app\data\logs` 里存量敏感物（`ssh-node-pick-*.cfg`）→ 04 清理。

## 8. 下一步

→ 02（docs/02）：先在旧版复现 C01–C08，再改判定规则/预算/取消等待；**不动** docs 之外的保活/选点恢复。
