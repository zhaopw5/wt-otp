# 02·R1 结果 — 重试资格与预算判定（复审 R1）

- **基线**：`a6036d74c7d5de0bad223819ad1a5df9115812c5`（main，工作区干净）
- **本步提交**：`review\02-r1-retry.md` 所在的 `step R1` 提交（`git log -1 --format=%H -- review/02-r1-retry.md`）
- **范围**：只收紧 docs/02 的「什么时候允许再启动 SSH」与预算；不改命令分类（R2）、不改诊断/写入/日志边界（R3）、不做真实连接恢复（未验证，R4 复验后仍保持手动）。
- **撤回**：`git revert` 本步提交；运行期 `WTOP_RECONNECT=0` 直接回单次手动；**任何情况下不恢复无限重试**（`WTOP_RECONNECT_MAX=0` 的旧无限语义已改为默认 5 + 迁移提示）。

## 1. 改了什么

| 文件 | 变化 |
|---|---|
| `src\RetryPolicy.cs` | `RetryFacts` 重构：`ExitCodeKnown/ExitCode`、`Cleanup{CLEAN|FAILED|UNKNOWN}`（**无乐观默认，缺省 Unknown**）、`CleanupDetail`、`WaitFailed`、`ChannelFault`、`Target{UNKNOWN|JumpOnly|TerminalOnly|Trusted}`、`TargetConfirmedAtMs`、`DisconnectAtMs`、`TransportFault`、`FaultTrust{NONE|TerminalOnly|Trusted}`、`AuthRejected/AuthOutcomeUnknown`、`CredentialTouched/ManualInput`、`CommandKind/AutoReconnect/ProfileChanged/Cancelled`；`RetryBudget`（替换 `RetryTracker`）：`TryReserve`（预约）/`TryConsume`（最终许可靠锁内复查）/`CommitLaunch`（**真正创建后才计一次额外启动**）/`AbortReservation`/`Cancel`/`RollingUsed`/`RecoveryPlanActive`/`TrustedConfirmedAtMs`；`Decide(facts)` 顺序：取消 → 本地错误（退出码未知/等待失败/通道故障）→ 停止条件（exit≠255 / 认证拒绝 / OneShot / 关重连）→ 清理失败/未确认 → 档案变 → 凭据/手输未确认 → 认证结果未知 → **证据资格（仅两条肯定路径）** → 次数（连续 / 滚动）→ 退避（2/4/8/16/30s，±15% 抖动可注入 RNG） |
| `src\Program.cs` | `CmdProxy`：`ProfileStore.TryReadSnapshot` 单次读取 → 命令/类型/重连开关/凭据均来自同一 snapshot；`RunProxied(snapshot, …)`：事实来源全部来自本轮真实观测（`Target=TerminalOnly/Unknown`、`TargetConfirmedAtMs=null`、`FaultTrust=TerminalOnly/None`、`Cleanup` 由 runner 事实决定、`DisconnectAtMs` 仅在 `ExitCodeKnown` 时给）；`RetryBudget` 预约/消费/提交/中止 + 取消优先（`WaitForRetry` 用 token；取消 → `Cancelled`+`RetryCancelled`+`SessionEnded`，返回 130）；等待后 **重读快照校验版本**（不一致/删除/读不了 → `RetryCancelled{profile-changed}`+`SessionEnded`，**不再写第二条同轮 `Decision`**）；`OnChildStarted` 里 `CommitLaunch`；`Run` 抛异常/失败 → `AbortReservation` + 单终态；移除 `everConfirmed` 授权用途；`StopManualMessage` 新原因码；认证拒绝文案改 `stop.auth`（不再推断种子过期） |
| `src\ProfileStore.cs` | **删除** `Fingerprint`（空指纹语义）；新增 `ProfileSnapshot{Profile,Version}` + `TryReadSnapshot(name, out snap, out SnapshotError)`：`File.ReadAllBytes` 一次 → 对同一 bytes 求 SHA-256 → DPAPI 解密 → 校验载荷 `Name` 与请求一致 → 返回；错误枚举 `NotFound/Unreadable/DecryptFailed/NameMismatch/Invalid`，不产生空版本 |
| `src\PtyRunner.cs` | `WaitFailed`（`WaitForSingleObject` 非 `WAIT_OBJECT_0`）、`OutputReadFailed`（读失败 ≠ EOF；`ERROR_BROKEN_PIPE`/`ERROR_HANDLE_EOF` 视为正常结束；`_closing` 期间读结束=正常收尾不计通道错误）、`InputReadFailed`、`DisposeFailed`/`DisposeError`/`MarkDisposeFailed`；`ExitCodeKnown` 仅在 `!WaitFailed && GetExitCodeProcess` 成功时为真 |
| `src\Diagnostics.cs` | `DiagEvent` 增 `RetryCancelled`（session 级；`requestId=res-N`、`reason`） |
| `locale\zh.json` / `en.json` | `error.profileReadFailed`；`stop.cleanupFailed / cleanupUnconfirmed / localError / terminalOnly / targetUnconfirmed / causeUnconfirmed / unknownCause / unknownDrop / authUnknown / rolling / auth / retryHint`（保留 `stop.credentials / unknown / limit / profile / cleanup / manual / hint`） |
| `src\SelfTest.cs` | `[10]` 重写为 R1 的资格/预算/预约/竞态/边界；`[22]` 重写为 C 表（可信前提正例）+ 红灯对照 + 取消 + `TryReadSnapshot` 快照用例；`[18]` 两处旧调用改新 API。**总数 323 项（原 287 中的 `[10]`/`[22]` 被改写）** |
| `tests\retry-launch.ps1` / `tests\diag-marker.ps1` | 仅调整到 R1 后的原因码/行为（B：`run` 是 OneShot → `stop/one-shot-mode`；R2 交互式失败 → `manual/cleanup-unconfirmed`；B 的 peer 不再等密码）。脚本在 R2/R3 还要按复审要求重做（隔离配置、测试宿主、env finally 等） |

## 2. 修改前（a6036d7）的判定 vs 修正后

a6036d7 的 `RetryTracker.Decide` 以 `SessionEntered`（终端文本）和 `LifetimeMs`（启动前→清理后）授权/重置；`RetryFacts` 只有 `ExitCode/Interactive/SessionEntered/AuthRejected/CredentialTouched/ManualInput/ProfileChanged/CleanupOk(default true)/LifetimeMs/EverConfirmed`。
**a6036d7 自己的旧 `[22]` 就把错误行为编码成期望**：C02（无成功史 + 255）期望 `first-connect-retry`；C07 用 `LifetimeMs=20_000` 的 `sessionEntered=true`（终端文本）期望 retry；没有清理/可信度/退出码未知字段。
R1 新断言依赖新字段/新 API，**未能在 a6036d7 上直接编译运行**；红灯证据是：①旧逻辑镜像 `LegacyDecide`（在 `[22]`，通过 = 旧逻辑确实给出旧动作）；②旧的 `[10]`/`[22]` 期望（上段）；③`review\02-result.md` 的旧实机记录（cleanup 超时 → manual）。**这是间接证据，不是“运行旧二进制”**（承认）。

| 用例 | 输入（固定：交互档案/允许重连/255/无拒绝/无改档/滚动未到） | a6036d7 现有 | 修正后（`[10]`/`[22]` 断言） |
|---|---|---|---|
| T01 | 无历史、无提示、无凭据、仅 255 | `first-connect-retry` → 会再启动 | **Manual `unknown-cause`**，预约 0 |
| T02 | 仅终端 shell 提示符 / Last login，随后 255 | `session-dropped` → 会再启动 | **Manual `terminal-evidence-only`**，预约 0 |
| T03 | 已排队凭据或用户手输，随后仅终端提示符，255 | `session-dropped` | **Manual `credentials-unconfirmed`**，不自动再发、不再拉升 |
| T04 | 历史成功，本轮只有 255 | `unknown-drop`（仍 Manual） | **Manual `cause-unconfirmed`**（恢复计划内无本轮可信证据） |
| T05 | 终端文字含超时/重置，最终目标未确认 | 仍可能首连/掉线重试 | **Manual `terminal-evidence-only`**（FaultTrust=TerminalOnly 从不授权） |
| T06 | 清理失败 / 未确认（其余再有利） | `CleanupOk` 由 joins 得，cleanup-incomplete → 人工（碰巧挡住） | **Manual `cleanup-failed` / `cleanup-unconfirmed`**（即使注入“目标+故障可信”也不重开）；`Clean` 才走证据 |
| T07 | 已用 5 次；登录等 58s、确认后在线 1s、清理 2s | `LifetimeMs=61000` → 重置 → 继续重试 | 在线 = `DisconnectAt - TargetConfirmedAt = 1000ms` → **不重置**，仍 5/5 → `limit-reached`；59_999 不重置 / 60_000 重置；清理/等待时长不进公式；时刻缺失或先后矛盾不重置 |
| T08 | 只确认跳板、目标未知 | 无区分两跳的事实 | **Manual `target-unconfirmed`**（`JumpOnly`），预约 0 |
| T09 | 退出码未知 / 等待失败 / 通道错误 | 退出码当 int 用；读失败静默 return | **Manual `local-error`**（不按 0/255 处理；运行时返回 1）；`Cleanup` 仍按事实记 |
| T10 | 正常退出 / 认证拒绝 / 关重连 / OneShot / 改档 / 认证结果未知 | 部分对 | `exit-code-not-255`→Stop；`auth-rejected`→Stop；`auto-reconnect-off`→Stop；`one-shot-mode`→Stop；`profile-changed`→Manual；`auth-outcome-unknown`→Manual（均零预约） |

**两条肯定路径（只允许纯逻辑注入可信事实；生产不提供 → 永不触发重试）**
- 路径 A：`Target=Trusted` + `TargetConfirmedAtMs` + `DisconnectAtMs` + `FaultTrust=Trusted` + 暂时传输类（timeout/reset/brokenpipe/closed/unreachable）→ Retry（`trusted-transport-fault`，2s 起、按次数递增）；达到 60s 稳定才重置连续计数。
- 路径 B：`RecoveryPlanActive` 且本轮认证前（无凭据/手输/拒绝/认证不明）有可信暂时故障 → Retry（`recovery-plan-transient-fault`）。
- **首次启动只见 255 不建立恢复计划**；`ExitCode==255` / `!AuthRejected` / 终端文本永不授权；无可信适配器时生产 `Target=TerminalOnly/Unknown`、`FaultTrust=TerminalOnly/None`、`TargetConfirmedAtMs=null` → 一律 Manual。
- 次数：5 次额外启动（`ExtraLaunched` 到 5 → 第 6 次 `limit-reached`）；滚动窗口 10 分钟 10 次（`[now-600_000, now]` 含边界；第 11 次 → `rolling-limit` 带 `RollingUsed=10/RollingMax=10/RollingWindowSec=600`，提示「已用 N/M 次（滚动）/ 10 分钟内」不会出现“已用 0/5 却已达上限”）；退避 2/4/8/16/30s；抖动 rng 0→1700ms / 1→2300ms。
- 预约/竞态：`TryReserve` 成功后才等；已有未消费预约 → 第二次 `busy`；`TryConsume` 只成功一次（重复唤醒不双创建）；`Cancel` 后 `TryConsume`/`TryReserve` 都失败（取消优先，ExtraLaunched 不变）；`AbortReservation`（创建失败/未消费）不记启动、可再预约；`CommitLaunch` 后才计一次。

**ProfileStore 快照**（`[22]`）：读取一次 → 64 位 hex 版本 + 解密档案一致；不存在 → `NotFound`；保存新版本 → 版本变化且新档案来自同一版本；把 `snap1.bin` 复制成 `snap2.bin` → `NameMismatch`；损坏密文 → `DecryptFailed`；删除 → `NotFound`。

## 3. 实测（Windows，临时 `WTOP_HOME` + 假档案 + 假对端；未部署 `app\`、未用真实凭据）

```
dotnet build .\wtop.csproj -c Release          → 0 错误
bin\Release\net10.0\win-x64\wtop.exe selftest   → 自检全部通过：323/323
.\tests\retry-launch.ps1                        → 重连真实进程验证全部通过：17/17
.\tests\diag-marker.ps1                         → 诊断事件验证全部通过：37/37
.\tests\deploy-regression.ps1                   → 部署回归测试全部通过：76/76
```

- `retry-launch`（真实进程，外部计数文件）：R1 `run` 假子进程：1 次启动（计数文件 1 行、`ChildStarted=1`）、退出 255、无 `RetryScheduled`、无 `AuthRequested`、`Decision=stop/one-shot-mode`。R2 交互式 `ssh -p 1`：1 次启动、无 `RetryScheduled`、`Decision=manual/cleanup-unconfirmed`（`retriesLimit=2` 说明读到了 `WTOP_RECONNECT_MAX=2`）、`TransportFault=refused`。R3 `WTOP_RECONNECT=0`：1 次启动、`Decision=stop/auto-reconnect-off`。
- **真实进程额外启动数：全部 0**（R1/R2/R3 各只启动初次 1 次）——因为生产没有可信证据且当前 ConPTY 清理为 Unknown。
- `diag-marker`：`run` 假对端（OneShot）→ A 标记仍 0 泄漏；B → `stop/one-shot-mode`、`SessionEnded` 恰 1；C（logs 不可写）→ 仍 exit 0（A/C 仍用 `WTOP_TEST_FORCE_INTERACTIVE` 钩子验证假对端代填，**R2 会删该钩子并改用测试宿主**）。
- 本机实测补充：`WaitForSingleObject` 返回 `WAIT_OBJECT_0`（`WaitFailed=false`）；ConPTY 输出泵在关闭前 `Join(1500)` 仍超时（`OutputPumpJoined=false` → `Cleanup=Unknown`）→ 交互式实机 `cleanup-unconfirmed`；`ERROR_BROKEN_PIPE/ERROR_HANDLE_EOF` 与 `_closing` 期间的读结束不记为通道错误（否则会误报 `local-error`）。

## 4. 缺口 / 未验证 / 下一步

- **真实连接恢复：未验证**（本轮不做）。`Target=Trusted`/`FaultTrust=Trusted` 没有生产适配器（05 终端生命周期 + 07 可信证据），生产一律 Manual「仅支持手动重试」。
- **清理仍 Unknown**（ConPTY 输出泵 Join 早于 `Conpty.Close`；输入泵阻塞）→ 实机 `cleanup-unconfirmed`；05 解决，不在 R1 用强制 `CleanupOk=true`/加 Sleep 绕过。
- **红灯证据为镜像/旧断言，未做“旧二进制运行”**（见 §2 声明）；R4 会在当前 SHA 上重跑并记录。
- 未测：真实控制台 / 多语言 UI 文案（R4）；`WaitFailed` 真触发（仅逻辑字段）；`ChannelFault` 真触发（仅字段）。
- 撤回：`git revert` 本步；`WTOP_RECONNECT=0` 单次手动；不恢复无限重试。
- 下一步：**R2**（严格命令分类、删 `WTOP_TEST_FORCE_INTERACTIVE`、测试宿主、脚本隔离/环境恢复）、R3（诊断/写入/日志）、R4（Windows 复验与签收）。
