# wt-otp · Windows 远程终端

**解压整个便携包，打开 `wt-otp\wtop-gui.exe`。** 每个连接对应一个标签，可单独全屏，也能与其他标签并排或上下显示。可同时使用原本的 Windows Terminal 和 PowerShell。桌面版支持安全外壳协议（Secure Shell，SSH），用于连接远程服务器。动态验证码使用基于时间的一次性密码（Time-based One-Time Password，TOTP），根据本机时间和已保存的密钥生成。

## 该用哪个终端

**经常登录同一批服务器、需要动态验证码或排查掉线时，wt-otp 能减少重复操作。日常在本机运行 PowerShell、命令提示符或 Linux 命令时，Windows Terminal 更合适。** [微软的功能概览](https://learn.microsoft.com/en-us/windows/terminal/)列出了多标签、分屏、拖动标签、主题和快捷键。这些都是两者共有的功能。

| 实际需求 | Windows Terminal 配合系统客户端 | wt-otp 桌面版的实现和限制 |
| --- | --- | --- |
| 快速登录服务器 | [保存启动命令](https://learn.microsoft.com/en-us/windows/terminal/tutorials/ssh)即可直接连接，后续认证由客户端及配套工具处理。 | 可单独保存密码或启用验证器。对通过检查的直连交互会话，包括部分带本机动态转发 `-D` 的命令，按提示填写。登录后停止自动填写，也可全程手动输入。 |
| 同时用本地终端和远端窗口 | 可同时打开多个命令行环境。 | 每个连接由独立进程处理。桌面版不调用本地 PowerShell、不复用或移动已有终端窗口。旧版历史文件访问错误的最初原因仍未确定。 |
| 工作中突然掉线 | 可以[手动重新运行当前窗格的命令](https://learn.microsoft.com/en-us/windows/terminal/customize-settings/actions#restart-a-pane)。 | 可按连接开启自动重连。确认登录并识别到暂时性传输故障后在原位置重试，保留分屏布局。不会重放命令。要回到原程序，需预先使用同一服务器上的终端复用器 tmux，且远端会话仍在运行。 |
| 判断失败位置 | 可查看终端输出、启用客户端日志。 | 「复制排错日志」把导入、登录、断开和重连决定排成时间线，过滤账号、地址、凭据和终端正文。仅凭客户端日志未必能确定网络中哪个环节断开。 |

**怎样衡量稳定性？** 两者运行相同的 `ssh` 命令时，可以使用同一个 Windows OpenSSH 客户端。它负责建立加密连接。换窗口无法阻止网络中断或远端主动关闭连接。评估时应固定电脑、网络、服务器节点、命令和负载，分别统计每 100 小时连接的中断次数、断线后恢复到原程序的比例和耗时，以及相同标签数下所有相关进程的总内存和处理器占用。目前没有这组对照数据，不能断言 wt-otp 更少掉线或更省资源。

## 第一次使用

1. 将新版解压到当前 Windows 账户可写的新目录，保留旧目录。便携包包含 64 位 .NET 桌面运行环境。界面需要 [Microsoft Edge WebView2 运行时](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)，连接需要 [Windows OpenSSH 客户端](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_install_firstuse)。只需客户端组件。程序未做代码签名，使用前请核对来源。
2. **导入旧连接**时，请使用原电脑和原 Windows 账户。旧版的「档案」就是保存的一条连接设置，例如 `lxplus`。在新版点击「导入旧连接」，从**以前能正常连接的旧程序目录**下的 `data\profiles` 选择 `lxplus.bin` 等原件，可以多选。如果设置过 `WTOP_HOME`，请在该目录的 `profiles` 中查找。文件可能包含登录密码和验证码密钥，请勿外发。
3. **首次添加连接**时，点「添加连接」，只需填写名称和命令，例如 `ssh user@host` 或 `ssh -p 2222 user@host`。密码可留空，验证器默认关闭。需要自动生成动态验证码时才勾选「使用验证器」，粘贴验证器链接或填写 Base32 密钥，核对预览后保存。只保存验证码时，命令可留空。
4. 选中连接，点击「连接服务器」。首次连接请通过可信渠道核对服务器指纹。界面显示「会话运行中」表示客户端进程已经启动。**登录是否成功，以远端返回的提示和命令执行结果为准。** 如果自动填写条件不足，按终端提示手动输入。
5. 新版入口确认可用后，可自行将快捷方式指向 `wtop-gui.exe`。旧版启动脚本和旧快捷方式不会被便携包接管。请保持程序目录中的文件完整。

**上次导入后列表仍为空，重试又显示跳过**时，请保留旧目录，用带有「导入旧连接」按钮的修复版重新选择原件。部分旧版导入时会写入内容全为零的副本。修复版只在校验原件通过后备份这种副本（同目录下的 `.bak` 文件），再写入原件的加密内容并读回核对。相同文件直接选中，其他同名文件不会被覆盖。若选中的文件本身已全为零，请改选旧目录中的原件或此前的备份。

## 设置与标签顺序

- **全局设置**在窗口右上角的齿轮里，也可按 `Ctrl+,` 打开。可预览默认、Dark+、Light+、One Dark、Dracula 和 Solarized Dark 六套配色。主题覆盖侧栏、标签和终端，Windows 原生弹窗沿用系统样式。
- **字号和光标**可在示例行预览。点击「保存」应用到本窗口全部终端，以后启动继续使用。按 `Esc` 或点「取消」放弃预览。「重置外观」保留界面语言，仍需保存。全局设置不会更改任何连接的认证或重连选项。
- **排序**时按住顶部标签名左右拖动，松开后放到标线位置。拖到两端可自动滚动，也可以在标签栏滚动鼠标滚轮。拖动中按 `Esc` 取消。编号仍指向原会话，`Ctrl+Tab` 和 `Ctrl+Shift+Tab` 按新顺序切换。排序仅在当前窗口有效，不改变分屏位置或重启连接。

## 全屏与分屏

- **单个标签全屏**。选中标签，按 `F11` 或点击「全屏」。也可以双击标签名或窗格标题。再按 `F11` 返回原布局。全屏时把鼠标移到屏幕顶部中央，可以看到退出按钮。`Esc` 仍可交给远程编辑器。
- **左右或上下分屏**。在当前窗格点击「左右分屏」或「上下分屏」，选择「移入已打开的标签」可沿用连接和滚动记录。选择「新建连接」会另开一个会话。例如已有 `ssh -D 1080 user@host` 的标签时，移入它即可继续使用本机端口 1080，无需再次启动同一条转发命令。
- **多个窗格**。选中右侧窗格再点「上下分屏」，就能形成左一右二的布局。窗格标题栏左侧的彩色竖线标出当前输入位置。标签编号用于区分同名连接。拖动分隔线可调比例，双击可恢复等分，也可用键盘聚焦分隔线后按方向键微调。
- **整组全屏**。分屏时按 `Shift+F11`，或在单个标签全屏时点击顶部「显示全部分屏」。按 `F11` 退出。点击窗格标题右侧的斜箭头可移出分屏，原连接继续运行。布局只在本次运行期间保留。

## 日常操作

- 软件名、版本、连接管理、终端标签和窗口按钮位于同一行。可拖动左侧软件名或标签右侧的空白区域，双击可最大化或还原。如果电脑上的 WebView2 运行时不支持[窗口拖动区域](https://learn.microsoft.com/en-us/microsoft-edge/webview2/reference/win32/icorewebview2settings9?view=webview2-1.0.2849.39)，会保留系统标题栏。

- 点击左上方「连接管理」选择其他连接，切换时保留现有会话。点击标签栏最左侧的侧栏图标扩大终端区域。`Ctrl+Shift+F` 定位到搜索框，`Ctrl+Tab` 循环切换标签。
- 选中文字后用 `Ctrl+Shift+C` 复制，`Ctrl+Shift+V` 粘贴。粘贴包含换行或控制字符的内容时需确认。终端中的 `Ctrl+C` 保留给远端程序。
- 断开运行中的标签或退出整个窗口需要确认。会话结束后，最后的输出和退出码留在原标签里。手动点击「重新连接」会在原窗格位置新建连接，旧标签独立保留供查错，之前的输入不会重放。失败的标签页下方也有「复制排错日志」。
- 已配置验证器的连接才显示「复制验证码」。关闭验证器并确认保存，只移除当前连接的验证器设置。未配置时，如服务器要求验证码，在终端中手动输入。
- 「复制验证码」将当期验证码写入系统剪贴板。需要查看验证码时可在编辑页查看预览。密码、密钥和验证器链接由本机对话框处理。只在自己的可信设备上保存它们。

## 复制排错日志

遇到问题后，在左下角点击「复制排错日志」，把剪贴板内容粘贴到对话中即可。未连接、列表为空或重启软件后也可以复制。要排查某个具体标签，先切回该标签再复制。没有自动上传。

- 导入问题可按操作编号 `op` 和文件序号 `item` 查看来源目录类型、是否与目标同目录、字节数、校验、写入、读回和列表刷新结果。例如 `EmptyCopy` 表示文件为空或全零，`Recovered` 表示已从可用原件恢复。
- 连接问题可按随机会话编号和尝试次数查看启动、配置检查、认证方式、输出状态、退出码、清理和重连决定。自动写入成功只代表数据已交给本地终端。终端文字提供的登录信号未经过远端身份确认。
- 报告按协调世界时（Coordinated Universal Time，UTC）排序，从近期记录中提取状态、计数和错误码。排除连接名称、账号、主机地址、完整路径、命令、密码、密钥、验证码和终端正文。原始日志可能含个人信息，请勿直接发送整个目录或连接文件。
- 报告选取最近 7 天内的部分记录，最多保留最近 180 条事件，指定标签可额外保留最后 96 条。`limited=True` 表示截取了部分记录，`readErrors` 表示读取或解析时遇到的错误数。目录无法写入时，仍可复制本次运行中最近的界面操作。若设置了 `WTOP_DIAG=0`，详细记录关闭，复制时仅有基本环境信息。

## 连接中断与恢复

选中服务器，点击「连接设置」，展开「高级设置」。下列三项分别保存，已有连接默认不启用新增的两项。保存后从新连接开始生效。

| 需要解决的问题 | 设置 | 实际效果 |
| --- | --- | --- |
| 长时间无输出后失联 | 勾选「空闲保活」 | 连续 30 s 未收到数据时发送加密探测，连续 6 次没有应答会断开。命令已指定任一保活参数时按命令执行，否则使用 `ServerAliveInterval=30` 和 `ServerAliveCountMax=6`，覆盖配置文件中相应的值。参见 [OpenSSH 保活说明](https://man.openbsd.org/ssh_config#ServerAliveInterval)。 |
| 正在操作或有输出时断线 | 勾选「登录后意外断线时自动重连」 | 确认登录且传输异常中断后，在原标签重连。分屏比例和全屏状态保留。远程会话名留空时会重新登录，原进程能否继续运行取决于服务器。 |
| 需要回到原来的终端和程序 | 在「远程会话名（tmux）」中填写 `work` 等固定名称 | 服务器上的终端复用器 [tmux](https://man.openbsd.org/tmux.1#CLIENTS_AND_SESSIONS) 可以在连接断开后继续托管终端。首次手动连接会创建或接入同名会话。自动重连只接入已有的同名会话，找不到就停止。 |

**首次使用恢复功能**。先关闭自动重连并清空远程会话名，正常连接一次，通过可信渠道核对并保存主机指纹。恢复模式会严格检查已知主机密钥，遇到新密钥或密钥变化时停止。不要为了恢复连接跳过身份检查。

**在欧洲核子研究中心（CERN）的 lxplus 上使用**。只要求重新登录时，可以沿用 `ssh user@lxplus.cern.ch`，勾选自动重连。要接回原来的工作现场，请在普通连接里运行 `hostname -f` 记下实际节点。将连接中的主机改成这个完整节点名，先核验该节点指纹，再填会话名并勾选自动重连。通用入口可能分配到不同的机器，程序会拒绝在识别出的 lxplus 或 lxtunnel 公共入口上自动使用 tmux。其他服务器也应使用固定节点。不同工作请用不同名称，避免同时操作同一个远程终端。

已识别的 lxplus 固定节点首次启动会话时使用 `systemd-run --scope --user`，参考 [CERN 培训材料第 24 页](https://indico.cern.ch/event/1598797/contributions/6808829/attachments/3183490/5663835/StarterKit_Bash.pdf#page=24)。服务端需要支持相关命令。节点重启、任务被清理、会话已结束或节点不可达时，程序不能恢复已丢失的进程。按 `Ctrl+B` 后松开，再按 `D` 可以主动离开 tmux 并保留会话。正常退出不触发自动重连。

**重试何时停止**。首次登录失败、认证被拒、端口占用、明确的远端断开指令、连接设置或有效配置变化、无法确认原因时均停止。仅凭终端文字或退出码 255 不会重试。已确认断线后，如随后连接仍在建立网络连接阶段超时或网络不可达，可继续尝试。每轮最多重试 5 次，等待约 2、4、8、16、30 s，间隔随机浮动 15%。连续在线至少 60 s 后可重置连续计数，每个标签在任意 10 min 内最多自动重连 10 次。等待时可点「取消重连」，也可直接关闭标签。新连接重置本地终端画面和滚动记录，丢弃旧输入及待粘贴内容。认证按新连接的提示重新判断，不重放历史命令。需要时请按提示手动认证。

**适用范围**。桌面恢复要求支持 `LogVerbose` 的系统 OpenSSH，命令使用 `ssh` 或 `ssh.exe`，支持已核验的直连交互会话及只监听本机的 `-D`。恢复模式强制每次只建连一次，端口绑定失败即停止。跳板、外部代理、任意远程命令、自定义客户端、隧道专用命令和无法核验的配置请沿用手动方式。环境变量 `WTOP_RECONNECT=0` 可禁用自动重连。命令行入口保持手动重试。

## 如何检查两个终端互不干扰

旧版会寻找、恢复和移动已有的 Windows Terminal 窗口，还会请求在最近的窗口中打开标签。[Windows Terminal 的窗口选择说明](https://learn.microsoft.com/en-us/windows/terminal/command-line-arguments)介绍了该行为。改版前代码未发现直接改写 PowerShell 历史文件权限的操作。窗口复用与历史文件拒绝访问之间的因果关系尚未确认。

| 顺序 | 操作 | 检查结果 |
| --- | --- | --- |
| 先开本地终端 | 在 PowerShell 执行 `Get-Location`，保持窗口打开。启动新版并连接。 | 原窗口位置和标签不变，远程提示只出现在新版窗口中。 |
| 先开 wt-otp | 保持一个远程会话，再从开始菜单打开 PowerShell，运行 `Get-Location`。断开远程会话后再执行一次。 | 本地终端持续可用，能够记录历史，远端退出不会关闭本地窗口。 |
| 同时连接两次 | 开两个标签，分别执行无副作用的命令，关闭其中一个。 | 输入和输出属于各自的标签，另一个仍然响应。 |

**如果仍提示历史文件拒绝访问**，先完全退出两个版本的 wt-otp，再从开始菜单独立打开 PowerShell。PSReadLine 是 PowerShell 的交互式行编辑和历史记录模块。[微软说明](https://learn.microsoft.com/en-us/powershell/module/psreadline/about/about_psreadline?view=powershell-7.6)列出了它的历史记录机制。以下命令只查看当前身份、实际历史路径和访问权限，不打印历史内容。

```powershell
whoami
$historyFile = (Get-PSReadLineOption).HistorySavePath
$historyFile
Get-Acl -LiteralPath (Split-Path $historyFile) | Format-List Owner,AccessToString
if (Test-Path -LiteralPath $historyFile) {
    Get-Acl -LiteralPath $historyFile | Format-List Owner,AccessToString
}
```

如果完全退出后仍出现错误，需在该电脑上进一步核对账户、文件权限和进程占用。新版不会删除历史、授予额外权限或关闭其他终端。排障时可提供触发顺序、时间、错误文字和对应的会话日志，请先遮住用户名、路径和服务器标识，保留实际历史内容在本机。

## 实现与数据边界

- `gui/MainForm.cs` 处理档案、连接和关闭确认。`gui/WorkspaceView.cs` 仅向内嵌界面提供编入程序的离线资源。界面使用 xterm.js 6.0.0 和 Fit 插件 0.11.0。远程字节交给终端解析，不拼入网页代码。禁用远程剪贴板和远程超链接控制，详见 [xterm.js 安全说明](https://xtermjs.org/docs/guides/security/)。
- `gui/Web/layout.js` 保存各标签的分屏关系和比例，`gui/Web/panes.js` 调整可见终端的位置和行列数。全屏、分屏和拖动复用现有进程。拖动时最多每 80 ms 重新排版一次，松手时应用最终尺寸。隐藏标签继续处理输出，各标签保留最多 5,000 行回滚记录。
- `gui/TabSession.cs` 为每个连接直接启动同目录下独立的 `wtop.exe`。`src/WorkspaceProtocol.cs` 负责输入与尺寸消息，终端输出和状态通知使用不同管道。通过有界队列、合并尺寸变化和渲染确认限制积压。桌面工作进程等待输入、尺寸变化或退出通知，空闲的日志线程等待新记录。不调用 `wt.exe`、PowerShell 或隐藏启动脚本，不查找、激活、移动其他窗口。
- `src/PtyRunner.cs` 通过 [Windows 伪控制台](https://learn.microsoft.com/en-us/windows/console/creating-a-pseudoconsole-session)连接 OpenSSH。保留原仓库配套的 `conpty.dll` 和 `OpenConsole.exe`，后者是伪控制台宿主。每个工作进程加入自己的 [Windows 作业对象](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)，用于回收该次连接的子进程。桌面路径不设置外部控制台的标题、输入模式和代码页。
- 桌面档案只接受 `ssh`、`ssh.exe` 或可信的 `ssh.exe` 绝对路径。简写使用 Windows 系统目录下的 OpenSSH。旧的任意脚本档案可继续用于验证码，需修改连接命令才能在桌面运行。OpenSSH 自身会读取用户配置，导入前请检查自定义客户端、跳板和外部代理命令。只对满足原有认证策略的交互连接自动填充。详见[配置判定](docs/04-OpenSSH-Configuration.md)和[认证设计](docs/06-Authentication.md)。
- `data\profiles\*.bin` 沿用 Windows 数据保护接口（Data Protection Application Programming Interface，DPAPI）加密格式，通常仅原电脑上的原账户可解密，详见[微软说明](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata)。同一用户下的其他程序仍可能解密，勿外发档案。首次运行保留旧版从 `%LOCALAPPDATA%\wt-otp\profiles` 迁移缺失档案的行为。
- 开启重连或命名会话后，使用 [OpenSSH 的独立诊断输出](https://man.openbsd.org/ssh.1#E) 和 [按函数选择的日志](https://man.openbsd.org/ssh_config#LogVerbose) 核验认证、通道建立和退出状态。每次连接在当前用户临时目录生成随机命名的 `wtop-*.tmp`，可能含主机、账户和认证方式等信息。每次结束时删除，强制关标签时由桌面程序补做清理。异常断电或文件被占用时可能残留，请勿分享原始文件。排障时使用「复制排错日志」。
- `data\config.json` 保存语言、主题、字号和光标偏好，`data\WebView2` 是独立界面缓存，`data\logs` 保存运行日志。默认按会话写入 `data\logs\diag\*.jsonl`，记录阶段、错误类型和退出码等，诊断记录可能包含档案名。程序不主动保存终端全文。`WTOP_HOME` 可替换整个 `data` 目录。仅在测试时使用独立空目录。

## 命令行与开发验证

保留 `wtop.exe` 原有命令行入口。直接执行 `wtop ssh` 或 `wtop run` 会使用调用者主动选择的当前终端。日常使用内置标签请打开 `wtop-gui.exe`。使用 `wtop --help` 查看完整选项。避免把密钥或密码直接写进命令历史。

```powershell
.\wtop-gui.exe --new
.\wtop-gui.exe --edit example
.\wtop-gui.exe --connect example
.\wtop.exe list
.\wtop.exe ssh example
.\wtop.exe passwd example
.\wtop.exe passwd example --clear
.\wtop.exe lang zh
```

使用 .NET 10 开发工具和 PowerShell 7，在仓库根目录执行以下命令。`package.ps1` 以新临时目录发布自包含文件，检查必备组件并拒绝覆盖已有压缩包。`deploy.ps1` 仍可用于原有的开发部署，快捷方式直接指向桌面程序。

```powershell
dotnet build .\gui\wtop-gui.csproj -c Release
dotnet run --project .\tests\WorkspaceChecks -c Release
.\package.ps1 -Destination .\dist\wt-otp-win-x64.zip
Expand-Archive .\dist\wt-otp-win-x64.zip -DestinationPath .\dist\check
.\dist\check\wt-otp\wtop.exe selftest
dotnet run --project .\tests\WorkspaceChecks -c Release -- --windows .\dist\check\wt-otp
```

最后一项需要真实 Windows 桌面、WebView2 和 `pwsh.exe`。它只运行本地模拟客户端，使用临时加密档案和临时历史文件，测试两种启动顺序、档案导入和窗口异常退出。它不会登录真实服务器。跨平台自检会列出跳过的 Windows 专用项。

在 Linux 上可额外运行一次上面的工作区检查，再执行 `python3 tests/workspace-history.py`。该脚本在隔离目录中打开真实的交互式 PowerShell，验证两种启动顺序下连接前后和连接期间的历史读写。连接端使用模拟进程，Windows 专用的伪控制台、加密和真实服务器登录仍需在 Windows 上验证。

在有 Node.js 的开发环境中，运行 `node tests/workspace-layout.cjs` 验证分屏比例、嵌套和移除。安装开发测试依赖 `playwright-core` 并将环境变量 `CHROMIUM` 指向 Chromium 浏览器后，运行 `node tests/workspace-panes.cjs` 可以离线检查标签排序、滚动、主题切换、设置保存与取消、分屏、后台输出和焦点隔离。此测试模拟桌面宿主消息，Windows 窗口边框、任务栏及真实远程网络仍需真机检查。

设置、主题与标签排序改动前，已核对远端 `main` 提交 `60f31ce6beb495e1e0cda9d3b4e2281409eb8300`。用 `git diff 60f31ce` 对比已跟踪文件，`git status --short` 列出新增文件。

断线恢复改动前的 `main` 提交为 `46d4db834fc2884b3e2d97c29ef06f5f5e7ba63f`，可用 `git diff 46d4db8` 查看已跟踪文件的差异，用 `git status --short` 查看新增文件。分屏版基于已核对的 `main` 提交 `67cecdb8b98ebed5499b5eb70a99accaa985ed60`。用 `git status --short` 检查新增文件，`git diff 67cecdb` 查看与该提交的差异。最初的桌面改版基于 `a1fca6a1d9240ed2f01fb85648a9ff84fa3a44db`。`docs` 和 `review` 中早期设计与审查资料保留作历史参考。
