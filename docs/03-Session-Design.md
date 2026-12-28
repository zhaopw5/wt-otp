# 03 ｜ 重设计会话架构，统一连接与停止的所有权

[总纲和审查证据](00-Audit-and-Plan.md) · [源码基线 dfd065e](https://github.com/zhaopw5/wt-otp/tree/dfd065e91e7bf30535752e41c42c8dfce59baf25) · 计划第 3/11 步

**执行方式** 先核对本地版本与前一步交接，已完成项用测试确认。先列本步 Plan，在隔离环境实施并验收。完成后写 `review/03-result.md`，附变更、实测、缺口和撤回方法。

**设计决策** 保留 .NET 10、WinForms、Windows Terminal 和系统 OpenSSH。以每个终端标签内的 wtop 进程作为一次会话的唯一控制者。GUI 是发起和观察窗口，关闭管理器不终止终端。暂不引入后台常驻服务、另一个 SSH 协议实现或数据库。

## 3.1 模块与迁移顺序

| 边界 | 从哪里拆出 | 只负责什么 |
|---|---|---|
| SessionCore | Program.RunProxied、DecideAfterExit | 单个事件循环、状态、决策、重试预算，不读控制台 |
| ConnectionPlan | CmdProxy、AugmentKeepAlive、NodePicker | 固定可执行文件、参数数组、连接类型、跳板和有效策略 |
| AttemptHost | PtyRunner、Conpty、Native | 只运行一轮、报告进程与 I/O 事实、清理资源 |
| AuthCoordinator | LoginFlow、AutoFillInjector | 受限认证请求、取消、人工接管、投递结果 |
| EvidenceAdapter | Program.OnOutput、日志筛选 | 标明证据来源和可靠度，不决定重试 |
| ProfileRepository | ProfileStore、ProfileDialog | 版本化读取、校验、原子保存、冲突报告 |
| CLI / GUI | Program.Dispatch、MainForm | 命令与展示，共用同一状态定义与本地化 |

- [ ] 1. 建立小型纯逻辑类库及独立测试项目，先用现有命令入口调新策略。Win32 和 DPAPI 留在 Windows 适配层。CLI、GUI 引用公共类库。生产根 csproj 使用默认递归编译，要显式排除子项目和测试源文件，或限制 Compile 清单，避免重复 Main 和把测试写入发布包。
- [ ] 2. 先包裹旧执行器，保留只读对照。任何时刻只有一个执行器可启动进程或发出写入。影子策略只吃脱敏事件，无外部副作用。
- [ ] 3. 拆成静态计划与一次性材料。计划含 sessionId、profileId、revision、sshPath、参数、route、mode、策略和能力，不携带明文密钥。每次用户启动生成一个 sessionId，每次启动 SSH 用单调增加的 attemptId。
- [ ] 4. 让工作线程、计时器、界面只投递带标识事件。单一读取者修改会话状态，阻塞操作放到外部执行。为终态和取消保留通道，终端正文不能挤占控制队列。单次退出只产生一份不可变 AttemptResult。
- [ ] 5. 定义 `Reduce(state, event) → (nextState, effects)`。副作用由宿主执行，完成后投回结果。注入 TimeProvider、进程工厂与事件接收器。时长和退避使用单调时间，墙上 UTC 仅用于人类时间戳和标准 TOTP 计算。

## 3.2 状态和优先级

| 当前状态 | 事件 | 下一状态与行为 |
|---|---|---|
| Idle | 用户连接 | Preparing，验证档案版本和配置 |
| Preparing | 校验成功 | Starting，生成本轮标识 |
| Starting | ChildStarted | Connecting，仅表示进程存在 |
| Connecting | 受支持的认证请求 | Authenticating，按 hopId 和 requestId 处理 |
| Connecting / Authenticating | 最终目标已确认 | Online，关闭自动填充，开始稳定计时 |
| Connecting / Authenticating | 证据不足但可交互 | InteractiveUnknown，用户可用，禁止静默再投凭据 |
| 任一活动态 | 退出、取消或本地 I/O 错误 | Draining，封住新写入并回收 |
| Draining | CleanupDone | Stopped、NeedsUser 或 Backoff，仅这里请求重试决策 |
| Backoff | 等待结束且预算可用 | Preparing，重新确认档案、开关与取消标志 |
| NeedsUser | 用户显式重试 | 新用户意图，重新核实计划，不重复执行远程任务 |

任意状态收到取消先设终止标志。活动进程必须进入 Draining。没有活动进程的等待态直接 Stopped。过期事件只记计数，不改变新会话。子进程退出先于最后一段诊断输出时，两者合并后再决策。清理超时视为本地故障，禁止叠加下一轮。

## 3.3 设计不变量

- 每个会话最多一个在运行或释放中的 SSH 主进程和一份重试预约。由 OpenSSH 自己创建的跳板子进程归属于同一轮。
- 本地传输存活、认证投递、目标确认和远程任务存活是四个不同事实。GUI 可显示“运行中，状态未确认”。
- 会话历史可用于统计和预算，不能单独授予本轮发送或重试资格。
- CLI 与 GUI 不分别实现策略。关闭 GUI、关闭终端、取消重试、对远端程序按 Ctrl+C 是四种不同操作。

## 验收与撤回

以脱敏脚本重放“退出先到、诊断后到”“连续两次退出”“取消与定时器同时到”“旧轮迟到请求”“两个不同会话并行”。相同事件和时钟必须导出相同决策。断言旧轮不会触发新轮写入、双启或双计数。失败时保留 02 的单次模式，新核心只做离线重放。

---

[上一步](02-Stop-Retry-Loops.md) · [下一步](04-OpenSSH-Configuration.md)
