# wt-otp —— Windows Terminal 里的 TOTP 自动填充

给 Windows Terminal 加一层「登录自动输入」：首次把 `otpauth://` URI 录进去，
之后凡是出现 `Verification code:` 之类提示，工具自己算 6 位数字敲进去。

**可选**：再用 `wtop passwd` 存一次登录密码，之后连 `Password:` 提示也自动填。
默认**不存密码**，只有你显式执行 `wtop passwd` 之后才启用密码自动填充。

## 为什么不是改 Windows Terminal 源码

Windows Terminal 不参与 SSH 认证，认证在它里面的 `ssh.exe`。要自动填码只有一种实现形态：
**看输出 → 认出提示 → 替你敲数字**。这件事在进程外面做（本工具）和改 WT 源码做效果一样，
但成本差一个数量级：

| | 本工具 | 改 WT 源码 |
|---|---|---|
| 迭代 | 改一行编译几秒 | 每次 30–60 分钟 |
| 风险 | 只影响自己的连接 | 动终端渲染主路径 |
| 通用性 | cmd / pwsh / WT 里都能用 | 只在自编译的 WT 里 |

## 工作原理

`wtop ssh <档案>` 不直接跑 ssh，而是：

1. 用 **ConPTY**（伪终端）启动 `ssh`，让 ssh 以为自己在真终端上 —— 否则它会关掉交互式认证，
   CERN 的 2FA 提示根本不会出现；
2. 双向转发 I/O：你敲的键进 ssh，ssh 的输出进 Windows Terminal；
3. 在输出流里做 ASCII 字节级匹配，认出「密码提示」和「验证码提示」（两套独立检测器）；
4. 密码提示 → 写存好的密码；验证码提示 → 用种子算 RFC 6238 TOTP 写进 ssh 的 stdin；
5. 顺手处理时间窗：当前 30 秒窗口快过期时，等下一个窗口再算，避免刚填进去就失效。

**编码**：代理会把控制台的**输入代码页和输出代码页都设成 65001（UTF-8）**，退出时还原。
不设输入代码页的话，`ReadFile` 读控制台输入时 conhost 会按系统默认代码页（中文 Windows 是 936/GBK）
把字符转成字节，转发给按 UTF-8 解释的 ConPTY/ssh/远端，中文就乱码（英文 ASCII 两种编码相同，不受影响）。

### 为什么自带 `conpty.dll` + `OpenConsole.exe`

`runtime\` 下这两个文件（来自 Windows Terminal 1.25 的 ConPTY 运行时，经本机 node-pty 包取得，
MIT 许可）让本工具不依赖系统 `conhost.exe`。做法和 Windows Terminal、node-pty 一致：
优先用自带的 `OpenConsole.exe` 作伪终端宿主，找不到才回退到系统 `CreatePseudoConsole`。

这样做的原因：部分机器（比如本机，OS 26300 而 conhost 26100）系统 conhost 与 OS 版本不一致，
系统 ConPTY 创建的子进程会以 `0xC0000142`（STATUS_DLL_INIT_FAILED）退出。

两个文件必须和 `wtop.exe` 同目录，`build` 和 `publish` 会自动带过去。

## 安全边界

- 种子与密码都用 **Windows DPAPI**（当前用户密钥）加密后落盘，不是明文；
- 默认不存密码；只有 `wtop passwd <名称>` 才会保存。不想存了用 `wtop passwd <名称> --clear`；
- **存了密码后，2FA 实质降级为 1FA**：密码和种子在同一台机器、同一个用户密钥下，
  机器中招、丢失或被远控，CERN 账号直接失守。这是你主动选择用便利换安全，README 只负责讲清；
- 自动填密码的固有攻击面更大：任何能让你看到输出的远端主机，打印一句 `Password:`
  就能骗走你存的密码。所以密码提示的默认匹配词收得很窄（`password:` / `password for` 等），
  非要改宽请想清楚；
- CERN 的 Computing Rules 对凭据存储有要求，把密码/种子放本机是否允许，请自己确认；
- 密码不会写入调试日志（`WTOP_DEBUG_FILE` 里只有提示词与字节数）；
- **防误注入**：统一状态机判定（`LoginFlow`，见下面「自动登录的判定」一节）：一条提示只产生一种输入，
  歧义提示什么都不填；一确认进入会话（`Last login` / shell 提示符）就关掉所有检测器，之后 shell / MOTD
  里出现 `password:`、`2FA` 之类普通文字不会再触发注入；认证被拒（含“提示重复出现”）就停止自动填充且不自动重连。
  匹配词也刻意不收裸的 `2fa`、`two factor`。

## 图形界面（推荐）

`wtop-gui.exe` 是配套的 Windows 桌面管理器，和命令行共用同一份档案
（`app\data\profiles`，跟程序目录走），两边改的东西互通。

- 启动：桌面快捷方式 `wt-otp` / 双击 `myApps\wt-otp\app\wtop-gui.exe` / `wtop gui`
- **打开所在文件夹**：桌面快捷方式 `wt-otp 所在文件夹`（双击用资源管理器打开安装目录），或主窗口「打开所在文件夹」按钮
- 主窗口：档案列表（名称、账号、命令、是否存了密码）、当前验证码与剩余秒数
- **连接**：选中档案点「连接」（或双击）→ 自动在 Windows Terminal 里跑
  `wtop.exe ssh <名称>`（加到最近的 WT 窗口；没有 WT 窗口时会新开一个）。
  如果 WT 窗口被最小化或跑到屏幕外，连接前会自动恢复/移回屏幕内并置前，保证你能看到；
  没有 Windows Terminal 时退回到新控制台窗口
- **新建/编辑**：粘贴 `otpauth://` URI 会自动解析并填表；密码可留空（不存）、可替换、可清除
- 删除、复制当前验证码都在主窗口
- 命令行参数：`wtop-gui --new` 启动即新建；`wtop-gui --edit cern` 启动即编辑；`wtop-gui --connect cern` 启动即连接
- 连接参数也可以直接走 CLI，例如 `wtop-gui --connect cern`

> 界面是 WinForms，无边框装饰、无第三方皮肤；所有文案走 `locale\*.json`。

### 关于 SmartScreen「Windows 已保护你的电脑」

`wtop-gui.exe` 是自编译、未签名的 exe。Windows 11 的 SmartScreen 对「无法识别的应用」会在
ShellExecute 路径（双击 exe、指向 exe 的快捷方式）上拦截弹窗；每次重新编译后文件哈希变了，
还会再弹一次。试过用自签名证书签名——SmartScreen 不认（仍会弹），已弃用。

所以桌面 `wt-otp` 快捷方式**不直接指向 exe**，而是：

```
wt-otp.lnk → wscript.exe（微软自带，GUI 子系统、没有控制台窗口）→ 启动器 app\launch-gui.vbs
           → WMI Win32_Process.Create（CreateProcess）启动 wtop-gui.exe
```

CreateProcess 不经过 ShellExecute 的 SmartScreen 检查，所以双击快捷方式不会再弹窗。
用 `wscript.exe` + VBS 而不是 `powershell.exe -WindowStyle Hidden`，是因为后者在启动前
仍会**闪一下控制台窗口**（用户反馈的“桌面壁纸弹窗闪一下”就是这个）；wscript 没有控制台，
双击到管理器出现之间不会再有任何窗口闪现。VBS 里**不能用 `WScript.Shell.Run` / `Exec`**
（它们走 ShellExecute，会弹「打开文件 - 安全警告：无法验证发布者」），所以用 WMI 的
`Win32_Process.Create`（CreateProcess 路径）；WMI 万一失败会退回 Shell.Run 并在
`logs\launcher.log` 记 WARN。启动器每次运行都会往 `logs\launcher.log` 记一行。
**请从桌面 `wt-otp` 快捷方式启动；直接双击 `app\wtop-gui.exe` 仍会弹 SmartScreen**（这是
ShellExecute 路径，绕不开，除非买受信任的代码签名证书或关闭系统「检查应用和文件」）。

实测补充（Win11 26H2）：这台机器上**桌面以外的快捷方式（如放在 `app\` 里）也会被 SmartScreen 拦**，
所以能免弹窗的入口就是桌面 `wt-otp.lnk`。如果想连直接双击 `wtop-gui.exe` 也不弹，只能关闭
「Windows 安全中心 → 应用和浏览器控制 → 基于声誉的保护 → 检查应用和文件」（需要管理员，
管理员 PowerShell 等效做法：`Set-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer' SmartScreenEnabled Off`）；
该开关是系统级的，所有未签名/低信誉程序都不再弹这个蓝框，随时可在同一界面重新打开。

`launch-gui.vbs`（桌面快捷方式实际用的启动器）和 `launch-gui.ps1`（旧的 PowerShell 启动器，
保留给手动/排障用）都由 `deploy.ps1` 自动生成，使用纯 ASCII（VBScript / Windows PowerShell 5.1
对无 BOM 的 UTF-8 中文注释会读坏）。

## 用法（命令行）

```powershell
# 1. 建档（用 otpauth:// URI，或者直接给 BASE32 种子）
wtop add cern --uri "otpauth://totp/CERN:pezhao?period=30&digits=6&algorithm=SHA1&secret=BASE32XXX&issuer=CERN" `
              --command "ssh lxplus"

# 2. 看看存了什么
wtop list

# 3. 直接打印当前验证码（调试用）
wtop code cern

# 4. 连接：密码你自己打，验证码自动填
wtop ssh cern

# 5. 可选：存一次密码，之后连 Password: 也自动填（不回显输入）
wtop passwd cern
wtop passwd cern --clear     # 清除已存密码，回到只填验证码
wtop passwd cern --stdin     # 从 stdin 读一行（脚本/测试用）

# 6. 换成任意命令也行
wtop run cern -- ssh -v lxplus

# 7. 环境自检
wtop selftest      # 算码/解析/识别/DPAPI 的单元测试
wtop probe         # 在当前终端里验证 ConPTY 是否可用
```

首次建档还有种偷懒写法，不用拼 URI：

```powershell
wtop add cern --secret BASE32XXX --issuer CERN --account pezhao --host lxplus --user pezhao
```

如果网关的提示语不是英文，可以覆盖默认匹配词：

```powershell
wtop add cern --secret BASE32XXX --command "ssh lxplus" --patterns "验证码|动态口令"
```

## 接到 Windows Terminal 里

先 `.\deploy.ps1` 部署到 `myApps\wt-otp\app`（或你 `-Target` 指定的目录），然后在 `settings.json` 的
`profiles.list` 加一项：

```json
{
    "name": "CERN lxplus",
    "commandline": "\"C:\\Users\\zpw\\Desktop\\myApps\\wt-otp\\app\\wtop.exe\" ssh cern",
    "startingDirectory": "%USERPROFILE%"
}
```

> `%LOCALAPPDATA%` 在 `commandline` 里不会被展开，请换成绝对路径，
> 或直接把部署目录加进 PATH 后写 `"commandline": "wtop.exe ssh cern"`。

## 编译与部署

```powershell
dotnet build -c Release
dotnet run --project .\wtop.csproj -- selftest
.\deploy.ps1            # 发布 CLI + GUI → 自检 → 复制到 myApps\wt-otp\app → 刷新桌面快捷方式 → 打印全部路径
```

每次部署会自动刷新两个桌面快捷方式：`wt-otp.lnk`（启动管理器）和
`wt-otp 所在文件夹.lnk`（用资源管理器打开安装目录），并在结尾打印安装/项目/数据目录。

部署目录只当产物：改代码一律回到本目录，再重新 `deploy.ps1`。
图形界面是独立项目 `gui\wtop-gui.csproj`，单独编译用 `dotnet build .\gui\wtop-gui.csproj`。

**改完就 deploy**：用户平时直接双击桌面 `wt-otp`（→ `app\wtop-gui.exe` → `app\wtop.exe`），不跑脚本，
所以每次改完代码都要立刻 `.\deploy.ps1`，否则双击到的还是旧版。`deploy.ps1` 支持**热部署**：如果用户
此刻还开着 wtop 会话/管理器（exe/dll 被占用），它会把被占用的旧文件改名成 `*.old-<时间戳>` 再放新文件
（Windows 允许重命名正在使用的 exe/dll）——正在跑的旧进程继续用旧文件不受影响，**新开的窗口/连接立刻是新版**；
旧的 `.old-*` 会在下次部署时自动清理。部署完可看 `logs\deploy.log` 的 `deploy ok … untouched=True`。

**热部署的原子性 / 数据安全**：逐文件替换前先把旧文件备份进恢复目录 `app\.deploy-recovery-<stamp>\files\`，
并在同目录写持久化恢复清单 `manifest.json`（逐文件：`rel` 相对路径 / `existed` 部署前是否存在 / `backup` 备份位置 /
`oldPath` 热替换改名的 `*.old-*` 位置 / `action=restore|delete` / `state=pending|applied|restored|failed` /
`lastError` 最近失败原因）。清单是「先写 `manifest.json.tmp` 再改名」，不会留下半写入的清单；**改动第一个目标文件之前**
就创建恢复记录，哪怕本次全是新增文件（首次安装）也有记录。**只有“被占用/共享冲突”**
（ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION）才走“改名旧文件 → 放新文件”，磁盘满/权限/源文件读不到等其它错误
立刻失败；任何一步失败 → 按清单**逆序回滚**：`restore` 项优先把 `.old` 改回，否则备份拷回；`delete` 项删掉本次新增文件
（**删除失败必须被捕获并记入失败清单** —— 不再 `SilentlyContinue` 假装成功；删完还会再确认文件确实不存在；
本来就不存在 = 已撤销完成。备份和旧路径都不可用的 `restore` 项也记为失败，不跳过）。
**部署只动程序文件，绝不再自动回滚档案**：热部署期间用户在管理器里保存/新增的档案会被保留，部署结尾只报告
`部署期间档案有变化（已保留新内容，未回滚）` 且 `deploy.log` 记 `untouched=False`（快照只是留作人工备查）。

**回滚结果可核实 / 可继续恢复**：
· 全部项都 `restored` → `deploy.log` 写 `deploy FAILED (rolled back)`，删除恢复目录（材料不再需要）。
· 只要有一项没完成 → 整体「回滚不完整」：**不删恢复记录与材料**，`deploy.log` 写
  `deploy FAILED (rollback INCOMPLETE; recovery record kept at <恢复目录>; failed=[…])`，屏幕列出失败项；
  清单里失败项保持 `state=failed` + `lastError`，已完成项 `restored`。
· **恢复入口：`.\deploy.ps1 -Recover`**（默认 Target=`app`；非默认目标加 `-Target <目录>`；多个恢复目录用
  `-RecoveryDir <目录>` 指定）。它**只重试恢复**：不编译、不复制、不刷新快捷方式；幂等可重复执行；
  完整恢复后打印「恢复完成」并清理恢复目录，`deploy.log` 记 `deploy recovery ok`；仍不完整则退出码 1、记录保留。
  没有可恢复记录时直接打印「没有需要恢复的记录」并 exit 0。清单损坏/无效（坏 JSON、缺字段、路径越界）→
  保留现场、明确报错、exit 2，不会动任何文件。
· 若存在未清理的恢复记录，**部署会拒绝开始**（提示先 `-Recover`），不会清掉恢复现场。
· 恢复记录里的路径被限制在 `Target` 与恢复目录内（不接受绝对路径、盘符、`..` 越界）。
· 回归：`tests\deploy-regression.ps1`（临时 Target、`-NoShortcut`、假档案内容 OLD-PROFILE-CONTENT/NEW-USER-SAVE；
  不碰真实 `app\data`/桌面快捷方式、不启动 GUI、不部署真实安装目录）。测试钩子：`-AfterSnapshotHook` /
  `-TestFailAfterRename` / `-TestFailOnFile` / `-TestFailRollback` / `-AfterFileHook`（只在测试传参时生效）。
  其中 **T5/T6 是真实文件操作失败**：用句柄（Read+Write、不共享 Delete）锁住本次新增的文件，回滚删除时由
  Windows 真的拒绝删除 —— 不是模拟异常；`-TestFailRollback` 只用于验证外层失败处理（T4），不等同真实失败测试。

## 目录约定

```
wt-otp\
  wtop.csproj          # 单项目，无第三方 NuGet 依赖
  src\
    Native.cs          # Win32 P/Invoke
    Conpty.cs          # ConPTY 宿主选择（自带 OpenConsole → 系统 conhost 回退）
    PtyRunner.cs       # ConPTY 代理与双向转发
    Totp.cs            # RFC 4226 / 6238
    OtpAuthUri.cs      # otpauth:// 解析
    Dpapi.cs           # DPAPI 封装
    ProfileStore.cs    # 档案与配置持久化
    PromptDetector.cs  # 验证码提示识别
    PtyProbe.cs        # wtop probe 诊断命令
    I18n.cs            # 取词
    SelfTest.cs        # RFC 测试向量 + 提示识别 + DPAPI 回环
    Program.cs         # CLI
  runtime\
    conpty.dll         # ConPTY 运行时（与 wtop.exe 同目录）
    OpenConsole.exe    # 伪终端宿主
  gui\
    wtop-gui.csproj    # WinForms 桌面管理器（WinExe，引用 wtop.csproj）
    Program.cs
    MainForm.cs
    ProfileDialog.cs
  locale\
    zh.json
    en.json
  deploy.ps1
```

运行时数据放在程序自己的 `data\` 目录（`app\data\`，跟着 exe 走，CLI / 管理器 / 浏览器插件宿主都读写这一处）：

- 档案：`app\data\profiles\<名称>.bin`（DPAPI 加密）
- 配置：`app\data\config.json`（只存语言选择）
- 部署快照：`app\data\backups\profiles-<时间>\` —— 每次 `deploy.ps1` 部署前自动备份当前档案，留最近 5 份。
- 日志：`app\data\logs\`（见下节）

> **部署不会碰用户数据**（2026-12-17 的教训）：`deploy.ps1` 现在 ① 自检用临时 `WTOP_HOME`；
> ② 复制时排除 `data` 并删掉 `dist\data`；③ 部署前给 `app\data\profiles` 做快照；
> ④ 复制后对比档案 SHA256，发现被改动就用快照还原并报错。
> 当时 `selftest` 在 `dist` 里把旧版 `%LOCALAPPDATA%\wt-otp` 的旧种子“迁移”进 `dist\data`，
> 随后 `Copy-Item dist\* → app` 覆盖了 `app\data`，把用户刚保存的新种子打回了旧种子。
> 旧数据目录已改名封存为 `%LOCALAPPDATA%\wt-otp-oldseed-backup`，不再参与迁移。

> 旧版本把数据放在 `%LOCALAPPDATA%\wt-otp`。实测这台机器上管理器（`wtop-gui.exe`）往
> `%LOCALAPPDATA%` / `%APPDATA%` 写文件会被拒绝（`Access to the path '...\cern.bin' is denied`，
> 而命令行 powershell 写同一个目录又正常），所以改成跟程序目录走；第一次运行时如果 `app\data`
> 里没有档案，会自动从旧目录 `%LOCALAPPDATA%\wt-otp\profiles` 复制一份（旧数据保留不删）。
> 也可以用环境变量 `WTOP_HOME` 强制指定数据目录（测试用）。

## 敏感信息脱敏（密钥 / 密码）

界面上、日志里都不显示完整的密钥或密码，防止截图 / 日志泄露：

- **编辑框**：「密钥（Base32）」和「otpauth 链接」两栏都只露首尾各 4 位、中间全部用 `•` 遮住（长度保持可辨认），
  例：`JR4X••••••••••••••••••••••••K2CO`；短于 9 位全部遮住。「登录密码」用密码框（`UseSystemPasswordChar`）。
- 打开编辑框看到的是脱敏值：**不改任何东西直接点「保存」→ 按原密钥保存**（认得带 `•` 的脱敏值，不会把遮罩字符当数据，也不会误判成换密钥）。
- **粘贴新链接**（明文）解析成功后，密钥栏与链接栏立刻换成脱敏后的值、预览验证码同步更新；保存时按新密钥算。
- 日志同样脱敏：`secret=JR4X••••••••••••••••••••••••K2CO`（原来只露前 6 位的 `secretHead=…` 已废弃）；密码/种子/验证码原文从不进日志。
- 统一入口：`Log.Mask(s)`（首尾各 4 位，中间 `•`，长度不变）、`Log.MaskUri(uri)`（只遮 `secret=` 的值）、`Log.HasMask(s)`（判断是不是脱敏值）。
## 日志与排障

出问题直接看日志，不用靠回忆口述。日志在数据目录的 `logs\` 下（即 `app\data\logs\`），管理器工具栏有「日志」按钮可直接打开：

| 文件 | 什么时候写 | 能查到什么 |
|---|---|---|
| `logs\diag\<sessionId>.jsonl` | 每次连接的诊断事件（docs/01 起） | 一行一个 JSON 事件：`Requested / PlanResolved / ChildStarted / AuthRequested / AuthDeliveryResult / EvidenceObserved / TransportFault / ChildExited / PumpEnded / CleanupDone / Decision / RetryScheduled / SessionEnded` 等；字段是白名单枚举：`sessionId, attempt, elapsedMs, tsUtc, target, auth, authKind, transport, exitCode, pump, action, reason, retriesUsed, retriesLimit, source, errorCategory, errorCode, requestId, hopId, trusted, waitMs, dropped`。**没有命令原文、提示正文、密码、种子、验证码** |
| `logs\wtop.log` | 每次 `wtop ssh/run` 连接 | 简短人读摘要：`profile=… session=… start`、`attempt #N starting`、`password injected` / `otp injected`、`child exited code=… sessionEntered=…`、`exit: … reason=…`、`disconnected … reconnect #N in Ns`；不再写命令行、提示词、种子首尾 |
| `logs\gui.log` | 管理器启动/编辑/保存/连接 | 档案名、结果枚举、`session=<id> connect profile=…`；不写命令行/路径/密钥；异常只写 `errorCategory errorCode` |
| `logs\host.log` | 浏览器插件宿主 | 隧道建立/失败/重启、节点选择、状态变化（docs/01 未改） |
| `logs\launcher.log` | 每次双击桌面 `wt-otp` | 启动器是否成功拉起 `wtop-gui.exe`（找不到 exe / 启动失败会写 ERROR） |
| `logs\deploy.log` | 每次 `deploy.ps1` | 部署是否成功、档案是否被改动（`untouched=True`）、部署前快照名 |

约定（docs/01 起）：

- **诊断事件**只收白名单字段 + 短枚举 token（`Diag.Sanitize` 把路径/中文/空格等一律记成 `invalid`）；原始异常映射成 `errorCategory + errorCode`（`win32` / `io` / `access` / `timeout` …），不写 `ex.Message` 与堆栈原文。
- **不记密码、种子、验证码原文、命令原文、终端正文**；也不记用户名 / 本机路径 / IP。
- 诊断文件按会话独立（`diag\<sessionId>.jsonl`）：GUI 点「连接」时生成 `sessionId` 并通过 `--session-id` 传给 `wtop.exe`，同一个 id 串起 GUI `Requested` 与 CLI/子进程事件；`attempt` 从 1 开始（会话级事件为 0）；`elapsedMs` 是本进程内自会话首事件的单调毫秒（跨进程用 `tsUtc` 对齐）。
- 滚动/保留：单文件 1 MB（保留当前 + `.1` + `.2`）；启动时清理 >7 天或只留最近 50 个会话；`logs\wtop.log` 仍按 2 MB 滚动。
- 写日志：有界队列（1024，满则丢事件并计数，下一个事件带 `dropped=N`）；写失败吞掉，不阻塞终端、不影响退出；`WTOP_DIAG=0` 可关闭诊断采集（原有脱敏保留）。
- 排查顺序：先看 `diag\<sessionId>.jsonl`（结构化事件 + `Decision.reason`）→ `wtop.log`（人读摘要）→ `gui.log`（管理器动作）→ `host.log`（插件隧道）。

## 语言开关

两个入口，写的是同一份配置（`app\data\config.json`）：

- **图形界面**：主窗口左上角「语言 / Language」下拉框，选完立即生效并记住；
- **命令行**：

```powershell
wtop lang en             # 持久化到 config.json
wtop --lang zh list      # 只影响本次调用
```

取词走 `I18n.T(key)`，回退链：当前语言 → `zh` → key 原文。加一门语言 =
新增 `locale\<lang>.json` + 在 `I18n.SupportedLangs` 加一项，业务代码不动。

## 编辑档案 / 换 2FA 密钥

- 编辑框里的「otpauth:// URI」会**回显当前生效的链接**（按字段重拼成的规范格式）；
  粘新链接 → 自动填密钥/签发者/账号/位数/周期/算法；反过来只改「密钥（Base32）」或参数 → 链接自动重算，
  保存时一律按字段重拼链接，不会再出现「链接被清空 / 还是旧的」。
- 链接解析失败（粘贴不完整、多了 `&amp;` 等）时保存会**明确报警并拒绝**，不会悄悄沿用旧密钥
  （以前会这样：保存"成功"了但验证码还是旧的）。
- 编辑框里有「当前验证码（对照 Aegis）」实时算码，改完和 Aegis 对一眼再保存。
- 保存了新密钥后，若还有别的档案用同一套旧密钥（`cern` 和 `sysu01` 共用 CERN 种子），
  会弹窗问要不要**一起更新**（只改 Uri/Issuer/Account/Secret/Digits/Period/Algorithm，命令/密码不动）。
- 验证：`wtop code cern`，或管理器里「复制验证码」；换完记得 `wtop ssh cern` 试一次登录。

## 自动登录的判定（LoginFlow 状态机 v3）

自动填密码 / 验证码的判定收在可单测的状态机里（`src\LoginFlow.cs`）；注入的“检查+写入”原子闸门是
`InjectionGate`（同文件）；把动作接到真实写入 + 定时 Tick 的是 `AutoFillInjector`（`src\AutoFillInjector.cs`）；
终端控制序列由 `AnsiTextFilter`（`src\AnsiTextFilter.cs`）流式过滤成可见文本。规则（第三轮审查修订）：

1. **“提示”= 一整行可见文本**：输出按 UTF-8 增量解码 → `AnsiTextFilter` 过滤终端控制序列 → 跨块拼行；
   一行只判定一次。同一行同时命中「密码提示」和「验证码提示」→ 歧义 → 什么都不填、停掉本场自动填充。
   因为按整行判定，**怎么切分输出块都不改变结果**（自检对 `One-time password: ` / `Password: ` /
   `Your 2nd factor (pezhao): ` 的**每个字节切分点**都比对过）。
2. **“像提示”还要“后面静默”**：行要（CleanLine 后）以 `:` / `：` / `?` / `？` 结尾、命中关键词，**并且**
   后面约 150ms 没有更多输出（`PromptSettleMs`，由 50ms 定时器 `Tick()` 确认）。正文里的
   `password: hunter2`（后面紧跟文字）不会被当成提示；冒号后马上又来文字 → 候选作废。
   **终端控制序列不算正文**：`\x1b[?25h`、`\x1b[1;31m…\x1b[0m`、`\x1b]0;title\x07` 等会被过滤（跨块也行），
   不会让候选失效；不完整的序列保守处理（`HasPending` 时 `Tick` 不确认提示）。
3. **五个状态分开**（第三轮复审 P1-1 / P1-2）：
   - `AutoFillAllowed` —— 还允许自动发凭据吗？窗口到期 / 歧义 / 被拒 / 进入会话之后 = false，**永不重开**；
   - `StillObservingAuth` —— 还要继续看认证结果吗？进入会话 或 确认被拒 之后 = false；
   - `SessionEntered` —— 正向证据（`Last login` / `Last failed login` 横幅，或 shell 提示符行：
     `$ # > % ~ ❯ ➜ → » λ` 结尾）。只有它让调用方记 `everHealthy`、允许掉线重连；
   - `AuthRejected` / `AuthRejectedReason` —— 明确认证拒绝（`Permission denied` / `Authentication failed` /
     `Login incorrect` / `Too many authentication failures` / `Access denied` / `Invalid verification code` …，
     或**同种提示再次出现**：密码提示再来 = 自动密码被拒；验证码提示再来 = 验证码被拒）；没有独立证据时不推断“种子过期/时间不同步”等具体原因，用户提示只说“认证未通过，请检查当前登录步骤。”
   - `StopReason` —— 自动填充停止原因（可能先是窗口到期，后来又观察到 AuthRejected，两个都保留在日志里）。
4. **没有保存密码就不发密码**：档案 `Password` 为 null 或空串时，仍识别“密码提示”（参与歧义判定、
   记 `PasswordPromptSeen`，日志 `password prompt seen (…) but no password saved -> not injecting`），
   但**不产生 `SendPassword`、不置 `PasswordSent`、不写空回车**；重复的密码提示也不当“被拒”；验证码照常自动填。
   密码不 Trim：非空含空格的密码按原样发送。（`AutoFillInjector` 还有第二道保险：密码为空时忽略 SendPassword。）
5. **硬窗口先于匹配，到期只停填充**：`AutoFillWindowSeconds = 60`（从本次连接开始算）。`Feed()` / `Tick()`
   一进来先查窗口 → 到期 → `AutoFillAllowed=false`（`auto-fill window expired`）、取消等待中的注入任务；
   **但不判成功也不判失败**：之后仍继续观察认证结果 —— 超时后收到的 `Permission denied` 仍记 `AuthRejected`
   （即使历史 `everHealthy=true`，`DecideAfterExit` 也据此不再重连）；超时后看到 `Last login` 仍算确认登录。
   到期后任何提示都不再发送（`CanAutoFill` 永远 false）。
6. **进入会话后不再观察**：`SessionEntered` 之后不再把远端输出当认证信号 —— 远端命令（如读无权限文件）
   打印的 `Permission denied` 不会改判 `AuthRejected`。
7. **普通“双因素”说明不算拒绝**：删掉了“OtpSent 后出现 two-factor/2nd factor 字样就算被拒”的关键词规则；
   重复的验证码**提示**才按被拒处理（结构性判断：整行像提示 + 命中验证码关键词 + 已 OtpSent）。
8. **注入任务可取消、写前复查**：密码/验证码写入在后台任务里做（`Totp.NowFresh(..., ct)` 等时间窗可被取消）；
   状态机一停（会话/被拒/超时/连接结束）→ `InjectionGate.Cancel()`；真正 `WriteInput` 前在锁内复查
   `flow.CanAutoFill` + 取消标志（`TryWrite`）；`Feed`/`Tick` 与写入共用同一把锁。
9. 退出后是否重连由 `RetryPolicy` / `RetryBudget` 判定（纯逻辑）：**自动重试只在两条肯定路径之一成立时允许**（本轮可信目标确认 + 可信暂时传输故障；或同一恢复计划内、凭据/手输/拒绝/认证不明之前的可信暂时传输故障）。终端文字（`Last login`/提示符/`Connection timed out`）只算 `TerminalOnly` 线索，退出码 255 和“没看到拒绝”都不能授权；旧 `everHealthy` 不再授权。当前没有可信来源 → 一律手动（详见 §防断连与自动重连）。
10. **超时后仍“观察提示”**（第四轮复审 P1）：`AutoFillAllowed=false` 只表示不再发送；窗口到期后
    `ProcessText`/`Tick` 仍继续做整行分类 —— 若再次出现“已自动发过的凭据”的提示（重复 `Password:` /
    重复 `Your 2nd factor`）→ 记 `AuthRejected`（即使没有任何 `Permission denied`）。未保存密码/用户手输的
    场景不误判；到期后“第一次”出现的验证码提示也不会发送、不判拒。`InjectionGate.Cancel()` 只关“发送权限”
    （`TryWrite` 复查），**不停** `Tick` 的观察。
11. **按事件在输出流中的先后推进状态**（第四轮复审 P2）：同一块里既出现 `Last login …` 又有登录后的远端
    `Permission denied` 时，比较两者在可见文本里最早出现的位置 —— 谁在前谁生效（不再“先查拒绝再看成功”）。
    所以 `Last login … + Permission denied + 提示符` 整块到达与任意切分结果一致；反过来 `Permission denied`
    在前仍然判认证拒绝。
12. **长输出（>2048 字符）不改变识别结果**（第五轮复审 P2）：`_textTail` 不再“append 后立刻截到 2048”
    （那会让整段喂时早先的 `Last login` / `Permission denied` 被先截掉 → 与分块喂结论不同）。
    现在先整段累积 → 立刻做事件判定 → 本轮没判出事件才 `TrimTextTailForScan()` 裁到
    `max(最长短语-1, 4096)` 字符（裁掉的是已确认不含可判定事件的旧前缀，保留跨块拼短语的尾巴 + 最后一行）。
    自检 `[19]`：2500/3000 字符填充的 6 种组合，整段与 chunk=1/7/100/1000/2048/2049 结果全部一致。
13. **shell 提示符证据按行、按事件顺序**（第六轮复审 P2）：`SessionEvidenceIndex` 不再只看“最后一个非空行”，
    而是**逐行**看：每个**完整行**（以 `\n` 结束）trim 后若以提示符字符结尾（`$ # > % ~ ❯ ➜ → » λ`）→
    证据落在该行起点；**尚未结束的末行**同样规则（真实 shell 提示符后面没有换行）。位置仍与拒绝短语的
    最早位置比先后（谁在前谁生效）。判定要求“整行以提示符字符结尾”，不是行内任意位置出现 `$/#/>` 就算。
    于是没有 `Last login` 横幅时：`[user@host ~]$ \r\ncat: /some/file: Permission denied\r\n[user@host ~]$ `
    整段 / 第一行后切分 / 任意字节切分 / 逐字节 → 都是 `SessionEntered=true, AuthRejected=false`；
    反向 `Permission denied, please try again.\r\n[user@host ~]$ ` → 所有切分都是 `AuthRejected=true`。
    自检 `[20]` 覆盖：同步路径（整段/全部 2 段切分/逐字节）+ 生产路径（`PromptSettleMs=150` + FlowRig 可控时钟，
    整段/第一行后切分/逐字节）+ 无凭据写入；`[19]` 长输出、`[18]` 超时观察等回归继续通过。

**已知残余风险**（纯文本旁路代理的固有局限）：
- 在 60 秒窗口内，如果某主机登录成功后既没有 `Last login`、提示符样式也认不出，且恰好又出现一条
  **以冒号结尾且命中关键词、后面还静默了 ≥150ms** 的整行文本 → 仍可能被当成提示；
- 提示符是行级文本启发式：一行普通输出若恰好以 `$ # > % ~` 等字符结尾，可能被当作提示符（“已进入会话”）；
  末行还在接收时，短暂出现“以提示符字符结尾”的中间状态也可能触发（与输入到达的时序有关）——
  没有宣称“任意文本、任意分块绝对一致”；
- “认证成功/失败”的判断依据仍是终端输出文本（横幅/提示符/拒绝语）+ 时间窗口，不是 ssh 协议层信号；
  要彻底消除需 `ssh -v -E` 的 `Authenticated to …`（本轮未做：ProxyJump 的跳板子进程不继承 `-E`，
  debug 会漏到终端）；
- `AnsiTextFilter` 只做“哪些字节是可见文字”的过滤，不模拟终端屏幕（不处理退格重绘、宽字符等）。

日志里对应：`child exited code=… exitKnown=… sessionEntered=… authRejected=… session=…s cleanup=…`、
`session entered (…) -> auto-fill disabled`、`auth rejected … -> 不再自动重连`、
`… write complete (local only)` / `write short` / `write failed` / `write cancelled` / `write result unknown`、
`password prompt seen (…) but no password saved -> not injecting (user types it)`、`auto-fill stopped: …`。
诊断事件（docs/01，R3）在 `logs\diag\<sessionId>.jsonl`：`ChildStarted/ChildExited`、`PumpEnded{pump,phase,action}`、`AuthRequested{phase=queued}`、`AuthDeliveryResult{action=written|short-write|write-failed|cancelled|skipped|unknown}`、`CleanupDone`、`Decision`、`SessionEnded`（每个 attempt 最多一条 Decision/SessionEnded）。
`wtop selftest` 的 [9]/[9b]/[10]–[24] 覆盖这些场景（状态机、发送集成、写入结果、控制序列、整块/分块一致）。

## 防断连与自动重连（docs/02；R1–R3 复审判定后）

> **当前实际能力（2026-12，R1–R4 之后）**：生产路径**一律只手动重试，自动重连 0 次**。
> 自动重试需要“本轮可信目标确认 + 可信暂时传输故障证据”；当前没有可信适配器（终端文字最多算线索），
> `RetryFacts.Target` 只能是 `TerminalOnly`/`Unknown`、`TargetConfirmedAtMs` 恒为 null → `RetryPolicy` 一律返回 **Manual**。
> 预算、退避、滚动窗口、取消等待等逻辑已实现并有虚拟时钟测试；`WTOP_RECONNECT*` 只影响“资格与预算”，
> 不会让当前版本自动重连。05（终端生命周期）与 07（可信传输/目标证据）通过前保持手动。
> 用户侧说明：选择连接前 GUI 底部固定提示；`wtop ssh` 启动时打印“仅支持手动重试（自动重连暂停）—— 本次连接仍会按提示自动填写认证材料”。

1. **保活**（docs/02 未改；docs/04 再改默认继承 OpenSSH 配置）：`wtop ssh <档案>` 的命令是 `ssh …` 时仍补
   `-o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o TCPKeepAlive=yes -o ConnectTimeout=60`（已有 `ServerAliveInterval` 不重复；不是 ssh 不动）。
2. **命令分类（R2）**：只有 `wtop ssh <档案>` 且**没有附加参数**、argv 通过严格白名单、并且 `ssh -G`（隔离、只读、3 秒超时、失败→未知）给出的有效配置是
   `RemoteCommand` 空、`SessionType=default/shell`、`RequestTTY≠no/false`、`ForwardX11=no`、且 route=direct 时，才记为
   `InteractiveSsh + AutoFill=true + AutoRetry=true`（**资格候选**；实际写入/重试仍受其他规则约束）。
   `wtop run`、带远程命令、转发、`-N/-T/-X`、组合短选项、`-o` 非交互项、未知选项、无法解析、CLI 附加参数 → **OneShot**（只跑一次、不代填、不重试）。
   未验证/未知配置 → `InteractiveSsh` 但 `AutoFill=false / AutoRetry=false`（只保留手动连接）。`-J`/`ProxyJump`/`ProxyCommand` 等多跳本轮也只保留手动连接（`jump-manual`/`proxy-command-manual`）。
3. **退出后的判定（R1，顺序即优先级）**：
   - 取消（用户）→ 停；`退出码未知 / 等待失败 / 通道故障` → **本地错误** `local-error`（交人工；退出码未知返回 1，不按 0/255 处理）；
   - `exit != 255` → 停；认证被拒 → 停（用户文案：“认证未通过，请检查当前登录步骤。”）；OneShot → 停；`profile.AutoReconnect=false` 或 `WTOP_RECONNECT=0` → 停；
   - 清理 `Failed` → 人工 `cleanup-failed`；清理 `Unknown` → 人工 `cleanup-unconfirmed`（**本地问题，不是网络掉线**；当前 ConPTY 输出泵 Join 超时即属此类，05 解决前保持手动）；
   - 档案快照版本变了/不可读 → 人工 `profile-changed`（`TryReadSnapshot`：同一次读取算版本+解密；等待后重读校验，变了转人工，不混用旧命令与新凭据）；
   - 本轮碰过凭据（提示出现/已发/已排队）或手工输入过、但本轮没有可信目标确认 → 人工 `credentials-unconfirmed`；认证结果未知 → 人工 `auth-outcome-unknown`；
   - **证据资格（只有两条肯定路径）**：A) 本轮 `Target=Trusted` 且有确认时刻 + 可信暂时传输故障（`FaultTrust=Trusted`）；B) 同一恢复计划内、在凭据/手输/拒绝/认证不明之前出现可信暂时传输故障。
     终端文字（`Last login`/shell 提示符/`Connection timed out` 等）只是 `TerminalOnly` 线索，**永不授权**；退出码 255 和“没看到拒绝”也不授权；首次只见 255 不建恢复计划；旧 `everHealthy` 不再授权；
   - 只有通过资格后才看预算：每连续故障期最多 **5 次**额外启动（`WTOP_RECONNECT_MAX=N` 可改；默认等待 **2/4/8/16/30 秒**、默认 ±15% 抖动（`WTOP_RETRY_JITTER=0` 关））；滚动 **10 分钟**最多 10 次额外启动；先命中连续上限 → `limit-reached`，否则滚动上限 → `rolling-limit`（提示分别显示“已达上限（已用 N/M 次）”与“滚动上限（N 分钟内已用 X/Y 次额外启动）”，用户可辨别）；
   - 稳定重置只在可信目标确认时计算 `DisconnectAtMs − TargetConfirmedAtMs ≥ 60,000ms`（59,999 不重置）；等待/清理时长不进公式；当前生产无 Trusted 来源 → 不触发；
   - 预约与实际启动分开：`TryReserve`（预约）→ 等待后可取消 → `TryConsume`（锁内最终许可，取消优先）→ `OnChildStarted` 才 `CommitLaunch`；取消/改档/预约失效只发 `RetryCancelled`+`SessionEnded`（**没有第二条本轮 Decision**），预约不计启动；
   - 等待可取消：`Ctrl+C` 立刻取消（取消与等待结束同刻 → 取消优先，绝不再启动下一轮）；取消返回 130；
   - `WTOP_RECONNECT_MAX=0` 是旧的“无限”→ 现按有限默认 5 并提示“原无限已改为有限默认：最多 5 次额外启动。要关闭自动重连请用 WTOP_RECONNECT=0。”；
   - **`WTOP_RECONNECT=0` 只停自动重试，不停自动填写密码/验证码**（自动填写由命令/配置核验 + 认证请求状态决定）；
   - 提示（中/英，`locale\*.json` 的 `stop.*`）：`已停止 · 本地清理失败（本地问题，不是网络掉线）` / `…本地清理未确认完成（本地问题，不是网络掉线）` / `已停止 · 本次连接仅支持手动重试（断开原因未确认）` / `…（没有可信的传输中断证据）` / `…（只确认了跳板，最终目标未确认）` / `…（只有终端文字证据，未确认最终目标）` / `认证未通过，请检查当前登录步骤。` 等，都附「已用 N/M 次。手动重试：重新运行 wtop ssh <档案>」；
   - 退出码：返回最后一次子进程的退出码（退出码未知 → 1；用户取消除外：130）。
4. **断线取证（docs/01 + R3）**：不再记 ssh 报错原文、不再做硬编码 TCP 探测；只记 `TransportFault` 类别（`timeout/reset/closed/refused/unreachable/brokenpipe/unknown`），且标 `source=terminal/trusted=false`。
   诊断事件在 `logs\diag\<sessionId>.jsonl`：`atMs` 在检测点取时间（写盘延迟不改发生时间）、`PumpEnded` 按泵/阶段拆分（`end=eof|read-failed|closed|not-observed`；`join=joined|timeout`）、写入结果 `AuthDeliveryResult{action=written|short-write|write-failed|cancelled|skipped|unknown}`（只有 `written` 表示本地完整写入，不代表远端收到/认证通过/进入目标）；每个 attempt 最多一条 `Decision`/`SessionEnded`。

- 开关：编辑器「断线自动重连」复选框与「多节点」复选框在当前版本**禁用**（只保留旧档案字段与迁移提示）；`WTOP_RECONNECT=0` 总停止自动重试（**不停自动填写**）；`WTOP_RECONNECT_MAX=N`；`WTOP_RETRY_JITTER=0`。

## 节点择优（`NodeOptimize`）—— docs/02 起已暂停

`lxplus` 多节点择优 / 重连换节点在 docs/02 起**暂停**：不再自动选点、不再对候选地址测速、不再往 `logs\` 写 `ssh-node-pick-*.cfg`。
GUI 编辑器里的「多节点」复选框已禁用并标注“已暂停，不再生效；仅保留旧档案迁移提示”；档案字段 `NodeOptimize` 保留只用于迁移提示；
`NodePicker.cs` 留作测试。是否/如何恢复见 docs/04（默认关闭；恢复需证明配置/主机校验等价）。
## 已知限制

- 只支持 `totp`，不支持 `hotp`；
- 提示识别默认只认内置英文关键字（已内置 CERN 的 `Password:` 和 `Your 2nd factor`）；
  其他提示语用 `--patterns`（验证码）/ `--password-patterns`（密码）覆盖 —— 按 UTF-8 字节匹配，中文提示词（如 `--patterns "验证码"`）也能用；
- 鼠标事件不转发进子进程：`vim`、`htop` 之类全屏程序的**键盘**操作正常，但依赖鼠标的交互（鼠标滚动、
  鼠标选块）用不了，因为为了不让鼠标移动序列灌进输入流，代理会关掉控制台的鼠标输入；
- `wtop run/ssh` 需要一个真实控制台（Windows Terminal、cmd、pwsh 窗口都行）。
  在 `wtop` 的 stdin 被重定向成管道的场景下，交互式输入转发不完整 —— 这不是设计用途；
- 某些全屏 TUI 程序（`vim`、`htop`）若显示异常，直接用系统 ssh 即可，本工具不改变 ssh 本身的行为；
- 排障：`WTOP_DEBUG_FILE=<文件>` 会把代理内部事件写进该文件。
## 2026-12-18 审查修复（基于 main @ 04e69a9 的审查意见）

审查指出的 4 项 P1 + 6 项 P2 已修，并补了失败场景自检（`wtop selftest` 55 → 117 项）：

| 审查项 | 修复 |
|---|---|
| P1-1 同一提示同时触发密码 + 验证码 | 新 `LoginFlow`：两个检测器都喂同一段输出，同时命中 → 歧义 → 什么都不填并停掉本场自动填充（`One-time password:` 不再双填） |
| P1-2 没有验证码提示时（如密钥登录）检测器不关，`password:` 文档诱发误填 | 确认进入会话（`Last login` / `Last failed login` / shell 提示符）→ 关掉所有检测器；凭据后 10s 没被拒 → 兜底当作进入会话；120s 没收到提示 → 自动过期关闭 |
| P1-3 “填过凭据”当“登录成功”→ 错凭据被反复重发、退避被清零 | 新增 `sessionEntered` / `authRejected` / `passwordSent` / `otpSent`；`everHealthy` 只认 `sessionEntered`；认证被拒（含“提示重复出现”）→ 停止填充 + 不再自动重连（`DecideAfterExit`）；退避只在真登录成功后清零 |
| P1-4 保存失败回退直接覆盖，可能把旧档案截断弄丢 | `ProfileStore.Save`：唯一临时文件 + flush + `File.Move(overwrite)` 原子替换；失败只删临时文件、保留原档案；删掉直接覆盖回退 |
| P2-1 全局解析吃掉 `--` 后面的 `-l pezhao` | `StripGlobalOptions`：只处理 `--` 之前；`-l` 仅当第一个参数时才是语言开关；`--` 之后原样传递 |
| P2-2 `BuildCommand` 硬删前 3 字符，`ssh.exe` 变 `.exe` | `Program.SplitSshCommand` 拆出可执行文件 token，`-F` 插在其后；`AugmentKeepAlive` 也认 `ssh.exe` |
| P2-3 临时配置覆盖块把原文件开头的全局设置吞成只对该主机生效 | 覆盖块后补 `Host *` 再拼原文；自检用 `ssh -G -F` 对比修改前后：非 override 主机完全一致，override 主机除 `hostname` / `hostkeyalias` 外一致 |
| P2-4 GUI 导入链接不拒 HOTP | `OtpAuthUri.IsTotp` 统一判定：GUI 粘贴时不填、保存时明确报错；CLI 同样 |
| P2-5 迁移按“data 目录不存在”判断，被部署脚本/启动器预建目录跳过 | 改用独立标记 `data\.migration-v1`；没标记且新目录无档案且旧目录有档案就迁移；有标记后永不回读旧目录（防旧种子复活） |
| P2-6 中文提示词被 ASCII 编码成 `???` | `PromptDetector` 改 UTF-8 字节匹配（`--patterns "验证码"` 可用；多字节跨块切断也能拼出） |

### 复审修复（ae4bc25 → 本次）

| 复审项 | 修复 |
|---|---|
| P1-1 分块输出绕过双重匹配（`One-time password` + `:` 仍会先发 OTP 再发密码） | `LoginFlow` 改为**按整行统一分类**：跨块拼行、一行只判定一次；同一行同时命中 → 歧义 Stop。自检对提示串的**每一个字节切分点**做结果一致性对比（同步模式与 settle=150 + Tick 生产模式都测） |
| P1-2 “10 秒没拒绝”当登录成功 | 删掉该兜底；`SessionEntered` 只由正向证据（Last login / shell 提示符）置位；超时只设 `StopReason`（停填充），不设 SessionEntered、不 everHealthy。测试：发密码 11 秒后普通文本 → 不算成功；后续 OTP 提示仍 `SendOtp`；后续 Permission denied 仍 `AuthRejected` |
| P1-3 120 秒过期检查在匹配之后；依赖横幅/提示符样式 | `AutoFillWindowSeconds=60` 的检查放到 `Feed()`/`Tick()` **最前面**（先于一切匹配）；另加“提示 = 冒号/问号结尾 + 命中关键词 + 后面静默 ≥150ms（`PromptSettleMs` + 定时器 `Tick`）”的判定，正文里的 `password: hunter2` 不触发；到窗口无条件停（不依赖横幅/提示符样式） |
| P1-4 已停止自动填充，后台 OTP 任务仍会写 | 新增 `InjectionGate`：状态机停 / 连接结束 → `Cancel()`；`Totp.NowFresh` 接受 `CancellationToken`（等时间窗可打断）；真正写入前在锁内 `TryWrite` 复查 `CanAutoFill` + 取消标志；`Feed` 与写入同锁 |
| 迁移中途失败（第一个成功、第二个失败）不续传 | `MigrateLegacyOnce`：逐文件复制、已存在跳过（不覆盖）；**全部成功才写标记**；中途失败抛异常且不写标记 → 下次只补缺的（自检：失败→未写标记→拿掉障碍→续传→写标记→不再重复） |

### 第三轮复审修复（7b36e7a → 本次）

| 复审项 | 修复 |
|---|---|
| P1 未保存密码时仍发空密码 | `LoginFlow` 记录 `_hasPassword = !string.IsNullOrEmpty(Password)`（不 Trim）。没存密码时仍识别“密码提示”（参与歧义判定 / 记 `PasswordPromptSeen`），但**不产生 SendPassword、不置 PasswordSent、不写回车**；重复密码提示不当被拒；验证码照常自动填。`AutoFillInjector` 再加第二道保险（密码空 → 忽略 SendPassword）。测试用 `AutoFillInjector` + 假写入器断言真实写出的字节/次数 |
| P1 停止填充后不再观察认证结果 | 状态拆开：`AutoFillAllowed`（能否发）vs `StillObservingAuth`（还要不要看认证结果）。窗口到期只 `CloseAutoFill`；`Feed()` 之后照常检测 `AuthRejectedPhrases` 与 `SessionEntered`（超时后 Permission denied 仍记 AuthRejected；超时后 Last login 仍算确认登录）；`SessionEntered` 后 `StillObservingAuth=false`（远端 Permission denied 不再改判）。`StopReason` 保留首次停止原因，`AuthRejectedReason` 另记，日志 `auth rejected (observed after auto-fill stopped: …)` |
| P2 提示后控制序列让候选失效 | 新增 `AnsiTextFilter`（流式、跨块状态机）：CSI（颜色/光标/清屏…）、OSC（标题，BEL/ST 结束）、DCS/PM/APC、两字节 ESC、字符集选择；不完整序列 `HasPending` → `Tick` 保守不确认；畸形序列丢弃后把字符按可见处理。`LoginFlow` 的整行缓冲与短语判断改用过滤后的可见文本。测试覆盖光标显示、颜色设置/重置、**每个字节切分点 + 块间 Tick**、不完整序列、控制序列后有正文、同块/分块 |
| P2 普通双因素说明被当验证码被拒 | 删除 “OtpSent 后出现 2nd factor/two-factor/two factor 字样 → AuthRejected” 的关键词规则；重复验证码**提示**改由结构化分类判（整行像提示 + 命中验证码关键词 + 已 OtpSent）。普通说明（如 `Please set up two-factor authentication…`）不判拒绝；之后的 Last login 正常进入会话；真正重复提示 / `Invalid verification code` 仍拒绝。整块 vs 逐字节结果一致 |

### 第四轮复审修复（8760815 → 本次）

| 复审项 | 修复 |
|---|---|
| P1 热部署期间保存档案被旧快照回滚 | `deploy.ps1` **不再自动回滚用户数据**：复制后只比对/报告档案差异（快照仍留在 `data\backups` 供人工备查），不再 `Copy-Item snapshot → profiles` 覆盖；`deploy.log` 记 `untouched=False changed=[…] added=[…]`。测试 T1（`tests\deploy-regression.ps1`）：快照后改 `cern.bin` + 新增 `newprofile.bin` → 部署后新内容仍在、`newprofile.bin` 仍在、快照仍是旧内容、退出 0 |
| P1 改名后二次复制失败旧文件没恢复 | `deploy.ps1` 重写热替换：只把共享冲突(0x80070020/0x80070021)当可热替换；替换前备份旧文件到 `.deploy-prev-<stamp>\`；任何一步失败 → 逆序整批回滚（新文件删 / `.old-*` 改名回 / 备份拷回）；成功后删备份；失败写 `deploy.log [ERROR] deploy FAILED (rolled back)`。测试 T2：锁住 `wtop.dll` → 走改名 → `-TestFailAfterRename wtop.dll` 触发失败 → 回滚后全部文件哈希与部署前一致、无 `.old-*`/`.deploy-prev-*` 残留、`wtop.exe selftest` 通过（原版本可启动）；T3：非占用失败（`wtop.pdb` 共享冲突不可读）→ 不热改名、整批回滚 |
| P1 超时后漏掉“重复认证提示” | `Feed()` 在窗口到期后仍做提示分类（`ProcessText`/`Tick` 只要求 `StillObservingAuth`，不再要求 `AutoFillAllowed`）；`ClassifyLine` 在 `AutoFillAllowed=false` 时**只认“重复索取已发过的凭据 → AuthRejected”**，绝不发送；未保存密码/手输场景不误判；到期后首次出现的提示不发送不判拒。`InjectionGate.Cancel()` 只关发送权限（`TryWrite` 复查），不再拦 `Tick` 的观察。测试：超时后重复 `Password:` / 重复 `Your 2nd factor` → `AuthRejected`（无 `Permission denied`）；`everHealthy=true` + 超时后重复提示 + 255 → `DecideAfterExit=Exit`；settle=150+Tick 生产路径同样覆盖 |
| P2 同块“成功信息 + 登录后权限错误”误判 | `Feed()` 改为**按事件在可见文本中的先后**判定：分别找“最早拒绝短语”和“最早进入会话证据”（`Last login` 横幅 / shell 提示符行起点），谁在前谁生效；不再“先查拒绝再看成功”。测试：`Last login… + Permission denied + 提示符` 同块 → SessionEntered 不拒绝，且**整块与全部 65 个字节切分点结果一致**；反向（Permission denied 在前）→ 仍判 AuthRejected，同样全部切分一致 |

### 第五轮复审修复（4b8d8a3 → 本次）

| 复审项 | 修复 |
|---|---|
| P1 部署回滚失败后仍删恢复备份、并误记“已回滚” | `Restore-PreviousVersion` 返回未恢复文件列表（`$TestFailRollback` 可模拟恢复失败）；有失败时：**不删 `.deploy-prev-*`**（`$keepBackup=$true` → finally 不清理）、**不写 `rolled back`**，`deploy.log` 记 `deploy FAILED (rollback INCOMPLETE; backup kept at …; failed=[…])`，屏幕提示「回滚不完整 / 恢复备份已保留」+ 备份路径；`*.old-*` 旧文件也保留。新增启动前守卫：发现残留 `.deploy-prev-*` → 拒绝开始并提示（别清掉恢复现场）。测试 T4：`-TestFailAfterRename wtop.dll -TestFailRollback` → 备份在、旧 `.old-*` 在、日志 `rollback INCOMPLETE` 且无 `FAILED (rolled back)`；从保留备份手工拷回 → 哈希恢复、`wtop.exe selftest` 通过；T4b：有残留 `.deploy-prev-*` 时下一次部署被拒 |
| P2 登录输出 >2048 字符时识别结果随分块方式变化 | `LoginFlow.Feed` 不再 append 后立刻截到 2048：先整段累积 → 立刻做事件判定 → **本轮没判出事件才** `TrimTextTailForScan()` 裁到 `max(最长短语-1, 4096)`（裁的是已确认不含可判定事件的旧前缀；跨块拼短语的尾巴 & 最后一行保留）。测试 `[19]`：6 种长输出（2500/3000 填充）整段 vs chunk=1/7/100/1000/2048/2049 → 结果全部一致；修复前 8 项失败（整段 `Last login + 2500` 丢失成功证据等） |

### 第六轮复审修复（48adf3c → 本次）

> 注：`.deploy-prev-*` 旧机制（第四/五轮）已被 `.deploy-recovery-*` + `manifest.json` 恢复记录取代；上文历史表格中的 `.deploy-prev-*` 描述是当时的实现。

| 复审项 | 修复 |
|---|---|
| P1 回滚删除新增文件失败被忽略、仍误报完整恢复 | `Invoke-DeployRecovery` 里 `action=delete` 分支：`Remove-Item -ErrorAction Stop`（不再 `SilentlyContinue`）+ 删除后再 `Test-Path` 确认不存在；本来就不存在 = 已撤销完成；删不掉 → `catch` → `state=failed` + `lastError` + `failed` 列表。`action=restore` 分支：`.old` 改回 / 备份拷回都不可用 → 抛错记失败（不跳过当成功）。只有全部 `restored` 才 `rolled back` + 删恢复目录；否则 `rollback INCOMPLETE` + 保留记录/材料。`Manifest` 里 `state` 逐项反映 `pending/applied/restored/failed` |
| 持久化恢复清单 + 恢复重试入口 | 新增 `app\.deploy-recovery-<stamp>\manifest.json`（`schemaVersion=1`、`target`、`step`、`items[]`：`rel/existed/backup/oldPath/action/state/lastError`），`files\` 下是旧文件备份；**改动第一个目标文件之前**创建（首次安装全部新增也有清单，`items` 全是 `existed=false/action=delete`）；写清单 = 写 `.tmp` 再改名（原子）；记录里不保存凭据内容；路径经 `Resolve-SafePath` 限制在 Target / 恢复目录内（拒绝绝对路径、盘符、`..` 越界）；清单损坏/无效 → 明确报错并保留现场。**恢复入口**：`.\deploy.ps1 -Recover`（`-Target` 指定非默认目标；`-RecoveryDir` 指定多个记录之一）——只重试恢复、不编译/不复制/不刷新快捷方式；幂等（已 restored 跳过）；完整后清理记录/备份并记 `deploy recovery ok`；不完整 exit 1 并保留；无记录 exit 0。存在未清理的恢复记录 → 部署拒绝开始（提示先 `-Recover`） |
| P2 无 Last login 横幅时 shell 提示符与权限错误仍有分块差异 | `SessionEvidenceIndex` 改为**逐行**看：每个完整行（以 `\n` 结束）trim 后以提示符字符结尾 → 证据在该行起点；未结束的末行同规则（真实提示符无换行）；仍要求“整行以提示符字符结尾”，不是行内任意位置出现 `$/#/>`。位置仍与拒绝短语最早位置比较先后（事件顺序，不是成功优先）。`[user@host ~]$ \r\ncat: /some/file: Permission denied\r\n[user@host ~]$ ` 整段/第一行后切分/全部两段切分/逐字节 → `SessionEntered=true, AuthRejected=false`；反向 `Permission denied, please try again.\r\n[user@host ~]$ ` 所有切分 → `AuthRejected=true`。自检 `[20]` 同时覆盖生产路径（`PromptSettleMs=150` + FlowRig 可控时钟）与“无额外凭据写入” |
| 文档 / 过期注释 | `deploy.ps1` 顶部说明重写（恢复机制、`-Recover`）；删掉旧注释“复制后核对档案没被改动，变了就还原并报错”（现为只报告、不覆盖）；README 更新部署/恢复章节、状态机第 13 条、已知限制（提示符为行级启发式，不宣称任意文本/分块绝对一致）；测试钩子与真实文件操作失败测试的区别写明（T5/T6 用句柄锁文件真实触发删除失败；`-TestFailRollback` 只验证外层失败处理） |
