# 02 结果 — 首批修补：限住重连与错误重放（docs/02）

- **基线**：`7e19e47`（step 01 提交）
- **本步提交**：本文件所在的 `step 02` 提交（`git log -1 --format=%H -- review/02-result.md`）
- **状态**：已实施 + 隔离环境验收（临时 `WTOP_HOME` / 假档案 / 假对端 / 虚拟时钟）；**未部署真实 `app\`**、未用真实账号/密码/种子。
- **撤回**：`git revert` 本步提交；运行期 `WTOP_RECONNECT=0` 回到不自动重试（代填仍按档案；`AutoFillMode` 在 06 加）；`WTOP_TEST_FORCE_INTERACTIVE` 只给测试用。

## 1. 修改文件

| 文件 | 变化 |
|---|---|
| `src\RetryPolicy.cs`（新） | `RetryAction{Stop,Retry,Manual}`、`CommandKind{InteractiveSsh,OneShot}`、`RetryFacts`（本轮事实）、`RetryOutcome`、`RetryPolicy`（默认 5 次 / 2·4·8·16·30s / ±15% 抖动 / 60s 重置 / 滚动 10 分钟 10 次；`FromEnvironment` 读 `WTOP_RECONNECT_MAX` 并处理旧 `0=无限`）、`RetryTracker`（单调时钟 `nowMs` + 可注入 RNG：`Decide`、`NoteExtraStart`、`RollingUsed`） |
| `src\Program.cs` | `CmdProxy`：命令分类 `InteractiveSsh` / `OneShot`（`IsSupportedInteractiveSsh` + `SplitCommandTokens`）；`RunProxied` 重写：无 `NodePicker`（暂停）、无 `everHealthy` 授权、`RetryTracker.Decide` 决定 Stop/Manual/Retry、可取消等待（`WaitForRetry` + `Console.CancelKeyPress`，取消优先→返回 130）、重试前/等待后重读档案指纹 + 重新 `ProfileStore.Load`、OneShot 不创建 `AutoFillInjector`（不代填）、提示语（locale `stop.*`）、诊断 `Decision.action=retry|stop|manual`；**删除**旧 `DecideAfterExit` / `ExitDecision` / `DecisionReasonCode`；`WTOP_TEST_FORCE_INTERACTIVE=1` 测试钩子 |
| `src\ProfileStore.cs` | `Fingerprint(name)`：档案密文文件 SHA-256（临时 conservative revision；读不了/不存在 → null） |
| `src\PtyRunner.cs` | `UserInputSeen`（输入泵真把字节转给子进程时置 true） |
| `locale\zh.json` / `en.json` | `stop.credentials / stop.unknown / stop.limit / stop.profile / stop.cleanup / stop.manual / stop.hint` |
| `src\SelfTest.cs` | `[10]` 改写为新策略断言；`[18]` 两处旧 `Program.DecideAfterExit` 调用改为新 API；新增 `[22]`（C01–C08 + 边界/滚动/抖动/命令分类/`WTOP_RECONNECT_MAX=0`/取消 + 红灯对照 `LegacyDecide`） |
| `tests\retry-launch.ps1`（新） | 真实进程：R1 `run` 假子进程只启动 1 次；R2 交互式失败 → 保守 `cleanup-incomplete`；R3 `WTOP_RECONNECT=0` → 1 次 |
| `tests\diag-marker.ps1` | 适配 02：A/C 加 `WTOP_TEST_FORCE_INTERACTIVE=1`（`run` 已是 OneShot → 不代填）；B 改为 02 后的保守停止时间线 |
| `README.md` | 「防断连与自动重连（docs/02 起）」重写（规则/预算/提示/开关/保守模式）+ 「节点择优已暂停」 |

## 2. 先在旧版复现（红灯）

- 旧 `DecideAfterExit`（7e19e47）对同样输入的判定（`[22]` 里 `LegacyDecide` 原样镜像旧逻辑并断言其旧结果，与新规则对照）：
  - C01 `autoReconnect=false + nodeOptimize` → 旧 `RetryNode`（新：只启动 1 次）
  - C02 已用 1/1、无成功史、选点开 → 旧 `RetryNode`（新：不再启动）
  - C03 已排队 OTP 未确认 + 历史成功 → 旧 `Reconnect`（新：Manual）
  - C06 历史成功、本轮只有 255 → 旧 `Reconnect`（新：Manual）
  - C07 `max=0` 无限 + 多次短连接成功 → 旧第 6 次仍 `Reconnect`（新：limit-reached）
- 旧 `[10]` 里确实缺「无历史成功且已尝试凭据 vs 有历史成功但尚未认证」之间的组合（旧表只有 `RetryNode/Reconnect/Exit` 的粗粒度）。
- 真实现场（`review\01-result.md`）：12-19 13:32–14:33 共 17 次启动、`max=0` 无限、`everHealthy` 授权无证据重试 → 正是 C06/C07 组合。
- 说明：出于实现顺序，红灯以「旧逻辑镜像 + 旧行为现场」留证（`LegacyDecide` 的断言通过 = 旧逻辑确实给出这些错误动作）；新规则断言（`[22]`）转绿 287/287。

## 3. docs/02 2.2 逐条落实

| docs/02 要求 | 实现 |
|---|---|
| 2.2.1 区分交互式 ssh / 单次任务 / 未知命令；run、远程命令、转发、未知 → 只执行一次、不代填；只有受支持交互式档案可自动恢复 | `CommandKind`：`wtop ssh <档案>` 且 `IsSupportedInteractiveSsh(command)`（ssh + 选项 + 单一 destination；无远程命令/`-L/-R/-D/-W`/`-N/-T/-n/-f`）→ `InteractiveSsh`；否则 `OneShot`。`RunProxied` 对 OneShot 不建 `AutoFillInjector`（不代填）、策略 `!Interactive → Stop one-shot-mode`（不重试）。真实进程 R1 验证：`run` 假命令只启动 1 次、无 `AuthRequested`、返回原退出码 255 |
| 2.2.2 所有启动路径同一停止开关/同一预算；`WTOP_RECONNECT=0` 覆盖自动行为；暂停选点与后台探测；允许手动重试 | 唯一循环只用 `RetryTracker`（无换节点/回退/首连单独分支）；`AutoReconnect && WTOP_RECONNECT != "0"` 进 `RetryFacts.AutoReconnect`，`false → Stop auto-reconnect-off`；NodePicker 不再创建/调用（原 `RetryNode` 路径删除）；`ProbeOnDisconnect` 已在 01 删除；提示里给出手动重试命令 |
| 2.2.3 不让 `everHealthy` 授权本轮重试；有凭据请求/手工输入/投递不明且本轮未确认成功 → 停止并告知；不能用“没看见拒绝语”当成功 | `EverConfirmed` 只用于原因码：`!SessionEntered && EverConfirmed → Manual unknown-drop`；`(CredentialTouched || ManualInput) && !SessionEntered → Manual credentials-unconfirmed`；`AuthRejected → Stop`；无成功证据的 255 不再重连 |
| 2.2.4 重试前重读档案密文指纹（本地内存比较）；变了/删了/读不了 → 人工；每次重试重新读档案；未知 255 → 人工；保守模式标明 | `ProfileStore.Fingerprint`；`RunProxied` 开始时取指纹；每个 attempt 结束 `ProfileStore.Fingerprint(name) != 指纹 → Manual profile-changed`；等待后再查一次并 `ProfileStore.Load(name)` 重新取档案（`current`）；`PlanResolved.phase = "conservative"`；README/提示写明「临时保守模式」 |
| 2.2.5 默认 5 次额外启动、等待 2/4/8/16/30、60s 稳定才重置、滚动 10 分钟 10 次、可调；旧 MAX=0 无限 → 有限默认并提示 | `RetryPolicy` 默认值；`RetryTracker` 连续计数 + `RollingUsed`；`FromEnvironment` 读 `WTOP_RECONNECT_MAX`：`0 → 5 + 提示（note 打印）`、`N → N`、非法 → 5；`WTOP_RETRY_JITTER=0` 关抖动；`[22]` 覆盖边界（59s 不重置 / 60s 重置 / 滚动 10 次 / 抖动 1700·2300ms） |
| 2.2.6 `Thread.Sleep` → 可取消等待；取消后重查标识、禁止延迟结束又开进程；收窄 using、先停 timer/取消写入/回收 runner 再等待；无法证实旧读者已退出 → 停止自动重连 | `WaitForRetry(waitMs, out cancelled, token)`：`token.WaitHandle.WaitOne` + 结束后 `IsCancellationRequested`（取消优先）；`Console.CancelKeyPress` → `e.Cancel=true; cts.Cancel()`；取消 → `Cancelled` + `SessionEnded` + 返回 130（**不** `NoteExtraStart`）；`tickTimer?.Dispose()`、`runner.Dispose()` 在 `finally`、之后才进入等待；`CleanupOk = OutputPumpJoined && InputPumpJoined`，false → `Manual cleanup-incomplete` |
| 2.2.7 退出提示三类 + 已用次数/重试方式；不把所有认证异常说成种子过期 | `StopManualMessage` + locale `stop.*`：`已停止 · 需要手动认证 / 原因未确认 / 已达上限（已用 N/M 次）/ 档案已变更或不可读 / 本地清理未确认完成` + `已用 N/M 次。手动重试：重新运行 wtop ssh <档案>`；认证被拒仍是单独文案（现有） |
| 2.3 可控时钟跑 C01–C08 + 取消/无选点/手动未完成/无历史成功但拒绝/自然退出；真实进程断言总启动数 | `[22]`（虚拟时钟 `Simulate` + 直接 `Decide` 断言）；`tests\retry-launch.ps1`（真实进程：R1/R2/R3 断言 `ChildStarted` 与假子进程计数文件一致） |

## 4. C01–C08 对照（实现后）

| 用例 | 新行为 | 证据 |
|---|---|---|
| C01 选点开、自动重连关、未到提示 255 | 总启动 **1**（`auto-reconnect-off`） | `[22]` c01；`retry-launch` R3（`WTOP_RECONNECT=0` → 1 次，`auto-reconnect-off`）；R2（`WTOP_RECONNECT_MAX=2` → `retriesLimit=2`） |
| C02 已用 1/1、选点开、无成功史、255 | 不再启动（`limit-reached`；1+1=2 次启动） | `[22]` c02 |
| C03 先成功、下一次已排队 OTP 未确认、255 | **Manual**（`credentials-unconfirmed`），不自动重试 | `[22]` C03 |
| C04 第一次成功后清密码/改档案 | **Manual**（`profile-changed`）；等待后也会重查指纹 + `ProfileStore.Load`；新尝试不沿用旧值 | `[22]` C04 + `[10]` |
| C05 `run` 假命令打印提示后 255 | 只启动 **1** 次、返回原退出码 255、不代填 | `retry-launch` R1（计数文件 1 行、`ChildStarted=1`、无 `RetryScheduled`、无 `AuthRequested`、`Decision=stop/one-shot-mode`） |
| C06 之前成功、当前只 255 无证据 | **Manual**（`unknown-drop`） | `[22]` c06 + `[10]` |
| C07 持续 <60s 短连接 | 预算不重置：1+5=6 次启动后 `limit-reached`；等待 2/4/8/16/30s | `[22]` c07 |
| C08 自然退出 / 认证拒绝 / 用户停止 | 结束、不自动重试 | `[22]` c08a/b、`[10]`；取消除外（`WaitForRetry` 取消优先→130） |

额外：`[22]` 覆盖 59s/60s 重置边界、滚动 10 分钟 10 次、抖动上下界、`WTOP_RECONNECT_MAX=0`→5+提示、`IsSupportedInteractiveSsh` 6 种命令行、取消（token 预取消/等待中取消/未取消）；`[10]` 覆盖 cleanup-incomplete / profile-changed / credentials-unconfirmed / unknown-drop / one-shot-mode / auto-reconnect-off / auth-rejected / exit 0。

## 5. 实测（隔离环境）

```
dotnet build .\wtop.csproj -c Release          → 0 警告 0 错误
dotnet build .\gui\wtop-gui.csproj -c Release  → 0 错误
bin\...\wtop.exe selftest                       → 自检全部通过：287/287   （上轮 261 + [22] 21 + 红灯对照 5）
.\tests\retry-launch.ps1                        → 重连真实进程验证全部通过：17/17
.\tests\diag-marker.ps1                         → 诊断事件验证全部通过：37/37
.\tests\deploy-regression.ps1                   → 部署回归测试全部通过：76/76
```

`retry-launch.ps1` 说明（真实进程，临时 `WTOP_HOME`、假档案、假子进程）：
- **R1（C05）**：`wtop run fake -- pwsh … child-255.ps1 <计数文件>`：假子进程打印 `Password: ` 后 exit 255 → 计数文件 1 行；`ChildStarted=1`；无 `RetryScheduled`；无 `AuthRequested`；`Decision stop/one-shot-mode`；退出码 255。
- **R2（交互式首连失败）**：`wtop ssh sshfail`（`ssh -p 1 127.0.0.1` → 连接被拒）；`WTOP_RECONNECT_MAX=2`：`ChildStarted=1`、`Decision manual/cleanup-incomplete`（`retriesLimit=2`）、`SessionEnded cleanup-incomplete`、`TransportFault refused`、输出「已停止 · 本地清理未确认完成…已用 0/2 次。手动重试：重新运行 wtop ssh sshfail」；退出码 255。
- **R3**：`WTOP_RECONNECT=0` → `ChildStarted=1`、`Decision stop/auto-reconnect-off`、无 `RetryScheduled`。

## 6. 能力限制 / 缺口（必须知道）

1. **当前 ConPTY 后端实机上一律 `cleanup-incomplete` → 手动恢复**（docs/02 允许的「第一版暂时只能手动恢复」，交接明确列限制）：
   - 原因：`PtyRunner.Run` 里 `outThread.Join(1500)` 发生在 `Conpty.Close` 之前 → 输出泵在时限内结束不了；`InputPump` 还阻塞在控制台 `ReadFile`（`Join(500)` 超时）。`PumpEnded.pump=timeout` 实测可见。
   - 所以 02 的实机 255 路径（R2/`diag-marker` B）走 `manual/cleanup-incomplete`、不自动重试；**预算/重试/取消策略只在 `CleanupOk=true`（虚拟时钟测试/未来后端）时生效**。05 按 docs/05 重做终端生命周期（先关伪控制台→排空输出→回收线程）后，`CleanupOk` 才为真，预算内自动重试才会真正启用。
2. **保活参数仍照旧自动加**（15/3/yes/60）—— docs/04 再改为默认继承 OpenSSH 配置；本步不改，保留对照。
3. **节点择优暂停**：`NodeOptimize` 仅提示；`NodePicker.cs` 保留但生产不调用；旧 `logs\ssh-node-pick-*.cfg` 存量未清（04 处理）。
4. `WTOP_RECONNECT=0` 解释为「自动重试类行为（重连/换节点/首连重试/探测）总开关」**不含代填**（代填属 06 的 `AutoFillMode`）；`WTOP_RECONNECT_MAX=0` 旧无限 → 默认 5 + 提示。
5. `WTOP_TEST_FORCE_INTERACTIVE=1` 是**测试钩子**（让 `wtop run fake -- 假对端` 走 Interactive 路径，以便假对端验证代填/策略）；正常使用不设。
6. 「投递结果不明」「手工输入」在 02 里用 `LoginFlow` 的 `PasswordPromptSeen/PasswordSent/OtpSent` + `PtyRunner.UserInputSeen` 近似；更细的 `DeliveryUnknown`/`WriteFailed` 请求状态在 06 实现。
7. `diag-marker.ps1` 在 02 后从 40 项变为 37 项（A/C 加测试钩子走交互式；B 由「重试时间线」改为「cleanup-incomplete 保守停止」——多 attempt 的时间线由 `[22]` 的虚拟时钟 + `retry-launch` R2/R3 覆盖）。`review\01-result.md` 的 40/40 是 step 01 当时（`7e19e47`）的结果。

## 7. 下一步

→ 03（docs/03）：拆 `Wtop.Core` 纯逻辑类库 + 独立测试项目，`Reduce(state,event)`、`ConnectionPlan`、`AttemptHost` 契约、重放验收；把 02 的策略搬进 core。
