# 01、02 复验证据（R4 · Windows 阶段复验）

- **基线 SHA**：`a6036d74c7d5de0bad223819ad1a5df9115812c5`（本次复审的起点）
- **R1–R3 提交**：`8905b11044e3f1225709b5187d5f84c11d45b2cc`（R1）/ `b563d5f81d95220546e7168a8c96a0eee7f9170d`（R2）/ `6128bc173350a9ea922689f43fde76f77735e033`（R3）
- **实测 SHA**：本文件所在的 `step R4` 提交（`git log -1 --format=%H -- review/02-r4-acceptance.md`）。测试在含 R4 改动的工作区进行（构建来自该工作区），随后提交为本 SHA；提交后 `git status --short` 为空。
- **相对 `a6036d7` 的变更**：`git diff --stat a6036d7` → 30 个文件，+4093 / −825（含 R1–R4 代码、测试、locale、README、review；`docs\03–07` 未动）。
- **测试构建来源**：本轮工作区构建——`bin\Release\net10.0\win-x64\wtop.exe`（CLI）、`gui\bin\Release\net10.0-windows\win-x64\wtop-gui.exe`（GUI）；测试宿主 `tests\WTOP.TestHost`（复制为临时 `ssh.exe`）；部署回归夹具来自 `gui\bin\Release\net10.0-windows\win-x64`（或显式 `-FixtureDir`）。**未借用正在使用的 `app\`**。
- **是否更新日常 app**：**否**。`app\` 仍是 48adf3c 构建（`app\wtop.dll` SHA-256 前 16 位 `3391030FC604DC5A` 未变）；未运行日常 `deploy.ps1`/`-Recover`；未改真实档案、快捷方式、系统服务、VPN、用户 SSH 配置；未连接真实账号/服务器；未断开整机网络。
- **环境**：Windows `Microsoft Windows NT 10.0.26300.0`；.NET SDK `10.0.404`；PowerShell `7.6.11`；OpenSSH for Windows `OpenSSH_for_Windows_9.5p2, LibreSSL 3.8.2`。结果不含本机私有路径、真实档案名、配置或日志正文。
- **证据类型口径**：`外部计数/真实进程`（Release 构建 + 假档案/假对端/假 ssh + 临时 WTOP_HOME/GUID 目录，外部计数文件或测试宿主 JSONL）；`纯逻辑/测试宿主`（虚拟时钟、进程内假写端/事件宿主）；`真实自动恢复`（本轮**未做**）。

## 1. 各后端当前允许的能力

| 能力 | 当前状态 |
|---|---|
| ConPTY 终端后端 | 唯一实现；真实进程可用（`wtop run/ssh` 需真实控制台）；输出泵 Join 仍可能超时 → 清理记 `Unknown`（05 未做） |
| Native `ssh.exe` / 继承控制台 后端 | **未实现**（05；本轮只用真实 `ssh -G` 做分类核对与隔离失败端点） |
| 自动填写（AutoFill） | 仅 **已验证的直连交互式 `wtop ssh <档案>`**（argv 严格白名单 + `ssh -G` 有效配置通过 + route=direct）才为 true（资格）；实际写入仍由 LoginFlow/闸门/写入结果决定。未知配置 → false；`-J`/ProxyCommand → false；`run`/远程命令/转发/组合选项/附加参数 → OneShot（不代填） |
| 自动重试（AutoRetry / 预算） | **生产 0 次**：R1 证据规则要求 `Trusted` 目标确认 + `Trusted` 暂时传输故障（或同一恢复计划内可信故障）；当前无可信来源 → 一律 Manual。预算（5 次/滚动 10 分钟 10 次/2·4·8·16·30s）与取消、改档、预约逻辑只在纯逻辑/测试宿主验证 |
| 手工重试 | 始终保留；`wtop ssh <档案>` 可手动重跑；GUI 连接前底部固定提示“当前版本：连接断开后仅支持手动重试（自动重连暂停）；自动填写认证材料不受影响。”；CLI `wtop ssh` 启动时打印“仅支持手动重试（自动重连暂停）—— 本次连接仍会按提示自动填写认证材料。” |
| 节点择优 `NodeOptimize` | **暂停**：不再自动选点/测速/写 `ssh-node-pick-*.cfg`；GUI「多节点」复选框禁用并标注“已暂停，不再生效；仅保留旧档案迁移提示”；字段保留用于迁移 |
| 编辑器「断线自动重连」复选框 | 当前版本禁用并标注暂停（只保留旧档案字段；保存不改值）；`WTOP_RECONNECT=0` 只停自动重试、不停自动填写 |
| 写入结果 | `written` 只表示本地完整写入；`short-write/write-failed/unknown` 关闭后续自动写入且不重发；`cancelled/skipped` 无成功记录；不据此推断远端收到/认证通过/进入目标 |

## 2. A1–A9 签收表

| 用例 | 证据类型 | 修正前（a6036d7；据复审/旧报告/旧脚本） | 修正后（本 SHA 实测） | 实际启动数 | 自动写入次数 | 决策及原因 | 通过 / 失败 / 未测 |
|---|---|---|---|---:|---:|---|---|
| **A1** 普通 run 与带远程任务的 SSH | 外部计数 + 真实进程 + 纯逻辑 | `ssh demo.invalid uptime` 单次；但 `-NT`、`-o RemoteCommand=…`、`-o SessionType=none`、`-X … uptime` 被误判交互；正式入口有 `WTOP_TEST_FORCE_INTERACTIVE` 覆盖可强制交互 → 可代填/重试（R2 复审表） | `run` 无条件 OneShot；表内一次性案例全部 OneShot（`remote-command`/`unsupported-option`/`config-*`/`extra-arguments`）；测试变量已删（设为 1 结果一致）；真实进程：run（diag-marker A/B、retry-launch R1）、SSH 带远程命令/`-NT`/`-o RemoteCommand`/`-o SessionType=none`/`-o RequestTTY=no`/`-X`（r2-command 案例 1–10）均只启动 1 次、返回原退出码、AuthRequested=0、无 RetryScheduled | 1 | 0 | `stop/one-shot-mode`（exit 255）或 `stop/exit-code-not-255`（exit 0） | **通过** |
| **A2** 清理成功，只有 255 或终端文本 | 纯逻辑 + 测试宿主 + 真实进程（当前后端清理未知） | 旧规则：`everHealthy`/255 可授权重试（旧现场 17 次）；清理未作为显式事实；终端文本可当成功证据 | 纯逻辑两条分开断言：① 清理 `Failed` → `manual/cleanup-failed`（本地异常，即使目标/故障证据齐全也不重开）；② 清理 `Clean` + 仅 255/仅终端文本 → `manual unknown-cause / terminal-evidence-only`（原因未确认，非本地清理问题）；文案互不相同。真实后端当前 `CleanupDone=unconfirmed`，故 r2-command `[4]`/retry-launch R2 得 `manual/cleanup-unconfirmed`（**不要求 05 必须超时**：retry-launch 按清理观察自动接受 `cleanup-failed/cleanup-unconfirmed/unknown-cause/cause-unconfirmed`，05 修好后同一脚本应得 `unknown-cause`） | 1（真实后端）；0 额外 | 0（无提示场景）；正例另见 A7 | 当前真实：`manual/cleanup-unconfirmed`；clean 模拟：`manual/unknown-cause` 或 `terminal-evidence-only` | **通过**（clean 情形为纯逻辑/测试宿主；真实后端清理仍 Unknown） |
| **A3** 旧读者未确认退出、通道异常或等待失败 | 纯逻辑 + 真实进程（创建失败）+ 事件断言 | 异常路径先写 Decision/SessionEnded 再 finally 释放；`PumpEnded` 合并 `timeout` 不能区分哪方先停；清理结果可能被吞成成功 | 检测点回调 + `atMs`；`PumpEnded{pump,phase,action}` 分泵/阶段（end=eof/read-failed/closed/not-observed；join=joined/timeout）；`SessionOwner` 唯一终态；真实创建失败（r3-markers `[4b]`）：退出码 **1**、无 ChildStarted/ChildExited、`CleanupDone>Decision>SessionEnded`、`manual/local-error`；纯逻辑 `[24.2]` 输出先 read-failed（子进程尚活）→ 先于 ChildExited 记录、`ChannelFault` → `manual/local-error`、无重试；`[24.3]` 创建失败顺序 | 0（创建失败无启动）；通道失败场景已有 1 不重开 | 0 | `manual/local-error`（等待失败/退出码未知/通道错误）；创建失败 exit 1 | **部分通过**：真实创建失败已验证；真实 read-failed / WaitFailed / ChannelFault 仅纯逻辑字段（未真实触发） |
| **A4** 预约中改档、删除、清密码、取消与到期同刻 | 纯逻辑/测试宿主（生产无可信证据，到不了等待） | 等待期间改档会给同一轮再写 Decision；预约/启动未分开计 | `RetryReservation` + `TryReserve`/`TryConsume`/`CommitLaunch`/`AbortReservation`/`Cancel`；等待后重读 `TryReadSnapshot` 版本（同一次读取算版本+解密）；取消与到期同刻取消优先；事件：`RetryCancelled`（原预约 ID + 原因）+ `SessionEnded` 各 1、**本轮 Decision 仍 1 条**、`ExtraLaunched=0`。`[24.4]` 改档/取消两组；R1 `[10]/[22]` 覆盖删除/清密码/版本比较/取消优先；r3-markers `[4b]` 不涉及 | 0 额外 | 0 | Decision 先为 `retry`（可信正例）；取消/改档后 `manual/profile-changed` 或 `user-cancelled`（无第二条 Decision） | **通过**（纯逻辑/测试宿主；真实进程不可达） |
| **A5** 登录等待超过 60 秒、实际只在线 1 秒 | 纯逻辑（虚拟时钟） | 旧 10 秒未拒绝被当成功；稳定时长为生命周期（含等待/清理）/everHealthy | 稳定时长 = `DisconnectAtMs − TargetConfirmedAtMs`（同一单调时钟、须有可信确认时刻）；**59,999 ms 不重置 / 60,000 ms 重置**；等待/清理时长不进公式；只有可信目标确认才成立；当前生产无 Trusted → 不触发。R1 `[10]` T07 边界（59_999/60_000）仍通过 | 0（纯逻辑） | 0 | 按证据：`manual/terminal-evidence-only` 等；可信正例才走预算 | **通过**（纯逻辑；真实 05/06/07 未做） |
| **A6** 模拟可信传输中断，预算与滚动限制 | 纯逻辑/测试宿主 | 旧无限（MAX=0）/无滚动窗口；`unknown-drop` 用 everHealthy | 只有纯逻辑可注入可信前提（`Target=Trusted + TargetConfirmedAtMs + FaultTrust=Trusted` 或同恢复计划）；连续最多 **5** 次额外启动、滚动 **10 分钟 10 次**（边界含窗口两端）；先命中连续 → `limit-reached`，否则滚动 → `rolling-limit`；`[10]`/`[22]` 覆盖 2/4/8/16/30s 退避、±15% 抖动、预约不计数；`[25]` 验证两种上限文案可辨别（“已达上限 N/M” vs “滚动上限 10 分钟内已用 X/Y 次额外启动”）。**真实自动恢复未验证（07 未做）** | 纯逻辑上限 5 额外 / 滚动 10 | 0（真实生产 0 自动写入） | `manual/limit-reached` 或 `manual/rolling-limit`；可信正例时才 `retry/trusted-transport-fault` | **通过**（仅纯逻辑/测试宿主；真实恢复正例未测） |
| **A7** 完整写入、短写、失败、取消 | 纯逻辑/测试宿主 + 真实进程（正例） | `WriteInput` 无返回；`TryWrite` 只知回调执行；`Writes` 原始字节集合；一律记 `delivered` | `WriteResult`/`WriteStatus`；`InjectionGate.TryWrite` 返回写结果并在锁内对非完整写入立即取消；`AuthRequested{phase=queued}` → `AuthDeliveryResult{action=written/short-write/write-failed/cancelled/skipped/unknown}`；只有 Complete→written；短写后 OTP 不再写（总调用 1）；`[24.5]` 八个场景；真实正例 r2-command `[3]`：2 次 AuthRequested+2 次 written（测试宿主只记布尔）；`[3c]` WTOP_RECONNECT=0 仍 written=2；生产 `Writes` 已删（grep 无生产成员）；不断言目标登录 | 1 | 真实正例 2；OneShot 0；短写/失败/取消 0 成功 | 正例 exit 0 → `stop/exit-code-not-255`；保守例 exit 255 → `manual`（无 RetryScheduled） | **通过** |
| **A8** GUI 受控异常、临时文件、慢日志、无关文件 | 真实进程（GUI/CLI）+ 纯逻辑 | 旧报告声称 GUI/临时文件含于标记测试，实际只扫了 CLI wtop.log/diag；`Log.Write` 同步写盘（慢盘可拖输入）；维护会扫目录所有文件 | `r3-markers` 39/39：六类虚构标记（GUI 启动 home 路径、受控异常、测试 TEMP 路径、CLI 参数/文本、假 ssh 连接失败、诊断滚动）零泄漏；正对照先检后删；真实 GUI 启动/受控异常（`ThreadException`→`LogCrash` 只记 `invalidop errorCode=0`，gui.log + 测试专用 TEMP 的 `wt-otp-gui-error.log`，无原文/堆栈/路径，进程继续运行）/启动失败（wtop.exe 缺失 → Requested gui/initiated + SessionEnded gui-start-failed）；慢日志暂停 writer：stdout 前进、exit 0、<20s、wtop.log 不落盘；`[24.7]` 维护只删严格匹配的旧会话（无关文件/同名前缀/目录/重解析点/active/最近 2 分钟/50 组边界；无关内容与时间戳不变）；`[24.8]` 5000 条入队不阻塞、丢弃计数、Flush 有界 | 1（各 CLI 会话）；GUI 无启动 ssh | 0（标记场景无提示；正例另见 A7） | 见 A1/A3 等；慢日志 exit 0 → `stop/exit-code-not-255` | **通过** |
| **A9** 旧变量和多语言文案 | 真实进程 + 纯逻辑 + locale 检查 | `WTOP_RECONNECT_MAX=0` 旧语义无限；`WTOP_RECONNECT=0` 说明未提自动填写；认证提示/种子过期推断；节点择优仍作为功能展示；无手动重试前置说明 | `retry-launch` R4/A9：MAX=0 → 输出“原 WTOP_RECONNECT_MAX=0（无限）已改为有限默认：最多 5 次额外启动。要关闭自动重连请用 WTOP_RECONNECT=0。”、`retriesLimit=5`、OneShot 仍 stop/one-shot-mode；`WTOP_RECONNECT=0` 生效：r2-command `[3c]` 真实进程仍注入 2 次（written=2）且 `Decision=stop/auto-reconnect-off`、1 次启动、无 RetryScheduled；retry-launch R3 真实 ssh 仅 1 次；`[25]` 检查 zh/en 键齐全与措辞：`stop.auth` = “认证未通过，请检查当前登录步骤。”/英文同义、`start.manualOnly`、`gui.manualOnlyNote`（自动填写不受影响）、`gui.dlg.reconnectCheck`/`nodeOptimizeCheck`（暂停标注）、`stop.cleanupUnconfirmed`（本地问题，不是网络掉线）；README 相应重写；LoginFlow 原因串去掉“seed outdated?”/种子过期推断 | 1（开关生效场景） | 2（禁重试不禁代填） | `stop/auto-reconnect-off`（R3/3c）；MAX=0 OneShot → `stop/one-shot-mode` | **通过**（运行期行为真实进程；GUI 控件显示/像素未自动化验证 → 见未测） |

## 3. 本次实际运行的命令与结果（本 SHA）

| 命令（项目根目录） | 结果 |
|---|---|
| `dotnet build .\wtop.csproj -c Release` | 成功（0 error） |
| `dotnet build .\gui\wtop-gui.csproj -c Release` | 成功（0 error、0 warning） |
| `& .\bin\Release\net10.0\win-x64\wtop.exe selftest`（`WTOP_DIAG=0`） | **418/418**（R3 为 408；R4 新增 `[25]` 10 项） |
| `pwsh -NoProfile -File .\tests\retry-launch.ps1` | **32/32**（R1 双轮对照 + R2 清理观察驱动 + R3 + R4/A9 MAX=0） |
| `pwsh -NoProfile -File .\tests\diag-marker.ps1` | **40/40** |
| `pwsh -NoProfile -File .\tests\r2-command.ps1` | **152/152**（R2 原 146 + R4/A9 的 `[3c]` 6 项；含 `WTOP_RECONNECT=0` 不禁代填） |
| `pwsh -NoProfile -File .\tests\r3-markers.ps1` | **39/39**（正对照 + GUI×3 + CLI 会话 + 创建失败 + 慢日志；未测/不适用清单） |
| `pwsh -NoProfile -File .\tests\deploy-regression.ps1` | **76/76**（夹具来自本轮构建产物；未部署/未 Recover 日常 `app\`） |
| `... -FixtureDir <空目录>`（缺夹具路径） | **exit 2** + “部署回归未测：缺少本轮构建的非生产夹具…”（不当作通过） |
| `diag-marker.ps1 -ForceAbort` / `r2-command.ps1 -ForceAbort` / `r3-markers.ps1 -ForceAbort` | 均 exit 0；7 / 15 / 14 个环境变量恢复 |

> 旧提交的通过数字（261/261、366/366、408/408 等）只作为历史，不替代当前构建结果。测试均在隔离目录（GUID `.tmp-*` 或 `%TEMP%` 下的测试目录），未扫描/清理用户真实日志目录；假档案只含虚构密钥/密码/输出。

**R4 修复的脚本问题（红灯 → 绿灯）**：

- `retry-launch.ps1`：原 R2 断言要求 `Decision=manual/cleanup-unconfirmed`（依赖当前 ConPTY 清理超时）→ 改为按 `CleanupDone.action` 推导期望原因（`failed→cleanup-failed`、`unconfirmed→cleanup-unconfirmed`、`dispose→unknown-cause`），并按原因匹配输出文案；05 修好清理后无需改脚本。新增 R4/A9 MAX=0 运行期断言（+4 项，28→32）。R4 前的旧行为是 R3 的 28/28 状态；本 SHA 为 32/32。
- `deploy-regression.ps1`：原 `New-FakeTarget` 复制工作区 `app\`（R4 复审指出的依赖）→ 改为默认取 `gui\bin\Release\net10.0-windows\win-x64`（本轮构建产物）或 `-FixtureDir`；缺夹具 exit 2 并记“未测”。本 SHA 以构建产物跑出 76/76；空夹具路径验证 exit 2。
- `r2-command.ps1`：新增 `[3c]`（`WTOP_RECONNECT=0` 不禁代填）6 项 → 146→152。
- 文案/README/界面与 `[25]`：`[25]` 首次运行 1 项失败（英文 `gui.manualOnlyNote` 措辞断言与文案不一致）→ 修正断言为匹配实际文案（“only manual retry …”）→ 418/418。

## 4. 文案 / 界面检查（R4 §三末段）

- **README.md**：重写“防断连与自动重连”“节点择优”两节为 R1–R3 后的真实能力（生产 0 自动重试、预算仅纯逻辑/测试宿主、清理未确认 ≠ 网络掉线、`WTOP_RECONNECT=0` 只停自动重试不停自动填写、MAX=0 迁移提示、写入结果语义、节点择优暂停）；删除旧的 `RetryTracker/Fingerprint/everHealthy/DecideAfterExit/cleanup-incomplete` 等过时说法；验证码重复提示不再写“种子过期”，改为“认证未通过，请检查当前登录步骤”。`README.md` 旧“已知限制”等处未涉及本轮能力承诺的保持原文。
- **locale/zh.json、en.json**：`gui.dlg.reconnectCheck` 改为“当前版本暂停：仅支持手动重试；不影响自动填密码/验证码”；`gui.dlg.nodeOptimizeCheck` 改为“已暂停，不再生效；仅保留旧档案迁移提示”；新增 `gui.manualOnlyNote`（连接前说明）、`start.manualOnly`（CLI 启动提示）；`stop.auth` 已是“认证未通过，请检查当前登录步骤。”/英文同义；`stop.cleanupFailed/cleanupUnconfirmed` 明确“本地问题，不是网络掉线”；`stop.causeUnconfirmed/unknownCause/terminalOnly` 区分原因未确认；`stop.limit` 与 `stop.rolling` 可辨别。`[25]` 检查这些键在 zh/en 都存在且措辞符合。
- **gui/ProfileDialog.cs**：`_chkReconnect` 与 `_chkNodeOpt` 设为 `Enabled=false`（保存时保持旧值，不再作为有效功能展示）；节点择优标签注明暂停。
- **gui/MainForm.cs**：新增底部常驻标签（连接前可见）绑定 `gui.manualOnlyNote`；连接日志去档案名/路径；3 处 `MessageBox ex.Message` 改本地化 `ErrorSummary`；GUI 发起/启动失败事件（R3）。
- **src/Program.cs**：`wtop ssh` 启动时打印 `[wtop] 仅支持手动重试（自动重连暂停）—— 本次连接仍会按提示自动填写认证材料。`（`retry-launch` R2 断言）；`WTOP_RECONNECT=0` 的判定与自动填充分离（R2 后 `autoFill=decision.AutoFill` 不再受 `autoReconnect` 影响；`r2-command [3c]` 实证）。
- **未做自动化/未测**：GUI 实际控件像素/可读性（底部提示标签、禁用后的复选框外观）未做截图/UI 自动化验证；中英文界面切换后的显示只通过 locale 键与字符串检查（`[25]`），未在真实 GUI 窗口逐字读取。建议人工打开一次 GUI 确认（不阻塞代码复验）。

## 5. 四个问题

1. **能否限制错误重试？** 能，而且当前更严格：**生产路径不会自动重试**（缺可信证据一律 Manual）；预算上限 5 次额外启动 / 滚动 10 分钟 10 次 / 退避 2·4·8·16·30s / 稳定 60s 重置 / 取消优先 / 改档删除清密码转人工，均已在纯逻辑/测试宿主验证。真实自动恢复（启用受控重试的正例链路）**尚未验证、未启用**（05/07 未做）。
2. **第一次掉线原因是否已确定？** **否。** 12-19 的旧现场没有本地传输诊断，旧日志只能到 attempt 粒度；R1–R3 新增的诊断能区分本地错误（退出码未知/等待失败/通道故障）、清理结果（Failed/Unknown/Clean）、以及终端文本线索（`TransportFault`，`trusted=false`），但**没有可信的传输故障/目标证据**，不能把“第一次掉线”定为网络原因或具体环节；本次复验也没有制造或断言真实掉线原因。
3. **能否恢复到最终目标？** **否。** 自动恢复未启用（生产 0 次自动重试）；`TargetConfirmed` 没有可信来源；05（终端生命周期）、06（认证/跳板/目标区分）、07（恢复策略与可信证据）均未开始；没有“最终目标再次确认”事件。本轮只能做到：失败时保守停止并让用户手动重试，手动连接本身仍可用（`ssh` 交互候选）。
4. **用户当前安装是否含此次修正？** **否。** 本次没有部署 `app\`（仍是 48adf3c 构建，`wtop.dll` 前 16 位 `3391030F…`）；日常入口（桌面快捷方式 → `app\`）仍是旧版。要生效需要后续获准后重新部署（并复核 `app\` 与构建一致）；按本轮约定不部署、不动快捷方式/服务/SSH 配置。

## 6. 03–07 如何继续（状态：均未开始；保留原计划）

| 阶段 | 要看到的证据（R4 复审表） | 通过前保留的限制 | 本轮状态 |
|---|---|---|---|
| 03 会话设计 | 独立核心可重放重复退出、旧轮迟到、取消与到期、双会话隔离，只有一个进程启动者 | 可与本轮小修并行设计，不让未验证核心启动真实进程 | **未开始**（保留计划） |
| 04 OpenSSH 配置 | 同一 Windows 客户端的隔离配置对照，命令分类和实际参数一致，原生用户设置优先 | 不自动切换节点，不擅自改写用户配置 | **未开始**（R2 仅做保守分类/`-G` 只读核验；未做 04 的完整配置继承/优先级） |
| 05 终端生命周期 | 每后端 100 次短会话，零跨轮输入、零重复启动、零失控残留；无输入时也能收尾，阻塞读取和末帧输出有证据 | 成功回收只代表可以结束旧会话，不能单凭它开启重试 | **未开始**（当前 ConPTY 清理仍 `Unknown`、输出泵 Join 超时） |
| 06 认证 | 能区分跳板与目标，请求、投递和确认分开，手动接管后不再自动发送 | 身份或结果不明时转人工 | **未开始**（R3 只把“排队/写入结果/本地成功”分开；未做跳板/接管/串行化） |
| 07 自动恢复 | N1—N8 回放结果及受控 Windows 实际中断并恢复；要有“最终目标再次确认”事件 | 未通过的后端保留手动，不能把新进程启动当恢复成功 | **未开始** |

- 原脚本 A/B/C 是三个**场景名称**，与 R4 §四的四个后端对照组（原生 `ssh.exe` 直连、继承控制台、ConPTY 关闭增强、逐项打开增强）**没有对应关系**；本轮未做这四个对照。
- **最终自动恢复正例**（目标在线 90 秒 → 两次认证前明确暂时传输故障 → 第三次恢复成功；固定无抖动等待 2/4/8 秒、总启动 4 次；分别记录检测/清理/等待/重新认证/目标确认耗时；另做仅终端文字+255 反例额外启动 0）：**未做**（依赖 05–07）；本轮只完成“仅终端文字/255 不授权、生产 0 自动重试”的反例侧与预算纯逻辑。

## 7. 失败 / 未测 / 撤回 / 下一阶段

- **失败项**：本轮无未通过的断言（构建、自检、五个脚本、ForceAbort、缺夹具未测路径均符合预期）。**未启用**的能力不算通过。
- **未测项**（如实列出，不写成通过）：
  - 真实连接恢复/受控自动恢复正例（05–07 未做）；真实 `read-failed`（输出先坏、子进程仍活）、`WaitFailed`、`ChannelFault` 真实触发（仅纯逻辑字段）；真实 1MB 会话滚动（用预置 >1MB 夹具触发）。
  - GUI 正常连接（`wt.exe` 新标签 / 回退直连 `wtop.exe`）成功路径与 GUI 连接失败弹窗文本（标记测试不拉起真实终端窗口；启动失败事件路径已验证）；GUI 底部提示/禁用复选框的像素级 UI 验收（仅代码与文案键检查）。
  - 重解析点（junction/symlink）跳过未实测（代码按 `FileAttributes.ReparsePoint` 跳过）；慢日志下的真实**按键输入**接收（脚本以假对端退出结束；非控制台 stdin 下输入泵立即结束）；真实 `WTOP_HOME`=%TEMP% 的写入在本会话受环境沙箱限制（构建产物在 `%TEMP%` 可写；脚本临时目录放工作区 `.tmp-*`），与产品行为无关。
  - 本机 05 修好后的真实 `Cleanup=Clean` 场景（当前真实后端仍 `Unknown`；clean 情形由纯逻辑/测试宿主覆盖；retry-launch 已改成清理观察驱动，届时无需改脚本）。
- **撤回办法**：`git revert` R4 提交（或分别 revert R1–R4 提交）；不部署 `app\`；`WTOP_DIAG=0` 关诊断采集（不恢复敏感日志）；`WTOP_RECONNECT=0` 总停止自动重试（不停自动填写）。没有新增能力型环境变量；测试缝 `WTOP_TEST_LOG_PAUSE`/`WTOP_TEST_GUI_THROW` 只影响日志暂停/GUI 受控异常。
- **下一阶段**：按上表 03 → 04 → 05 → 06 → 07 继续；05 先独立验证终端生命周期（每后端 100 次短会话、无输入收尾、阻塞读取/末帧输出证据），07 再补可信证据与最终目标再次确认后，才讨论启用自动恢复；在 05/07 通过前保留手动重试并保持 `app\` 不部署。
