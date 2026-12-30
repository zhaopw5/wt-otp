# wt-otp · Windows 远程终端

**解压整个便携包，打开 `wt-otp\wtop-gui.exe`。** 每个连接对应一个标签，可单独全屏，也能与其他标签并排或上下显示。可同时使用原本的 Windows Terminal 和 PowerShell。桌面版支持安全外壳协议（Secure Shell，SSH），用于连接远程服务器。动态验证码使用基于时间的一次性密码（Time-based One-Time Password，TOTP），根据本机时间和已保存的密钥生成。

## 第一次使用

1. 将新版解压到当前 Windows 账户可写的新目录，保留旧目录。便携包包含 64 位 .NET 桌面运行环境。界面需要 [Microsoft Edge WebView2 运行时](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/distribution)，连接需要 [Windows OpenSSH 客户端](https://learn.microsoft.com/en-us/windows-server/administration/openssh/openssh_install_firstuse)。只需客户端组件。程序未做代码签名，使用前请核对来源。
2. **已有档案**时，用原电脑、原账户点击左下方「导入旧档案」，在旧版 `app\data\profiles` 里多选 `.bin` 文件。程序逐个解密、核对名称，再复制兼容的档案。同名、损坏或不能解密的文件会跳过。原文件保留。如果曾设置 `WTOP_HOME`，请检查它是否已指向需要的数据目录。
3. **首次建档**时，点击「添加档案」，填写名称和连接命令，例如 `ssh user@host` 或 `ssh -p 2222 user@host`。粘贴验证器提供的 `otpauth://totp/…` 链接或 Base32 密钥，核对验证码预览后保存。密码可留空。只需要验证码时，连接命令也可留空。
4. 选中档案，点击「连接服务器」。首次连接请通过可信渠道核对服务器指纹。界面显示「会话运行中」表示客户端进程已经启动。**登录是否成功，以远端返回的提示和命令执行结果为准。** 如果自动填写条件不足，按终端提示手动输入。
5. 新版入口确认可用后，可自行将快捷方式指向 `wtop-gui.exe`。旧版启动脚本和旧快捷方式不会被便携包接管。请保持程序目录中的文件完整。

## 全屏与分屏

- **单个标签全屏**。选中标签，按 `F11` 或点击「全屏」。也可以双击标签名或窗格标题。再按 `F11` 返回原布局。全屏时把鼠标移到屏幕顶部中央，可以看到退出按钮。`Esc` 仍可交给远程编辑器。
- **左右或上下分屏**。在当前窗格点击「左右分屏」或「上下分屏」，选择「移入已打开的标签」可沿用连接和滚动记录。选择「新建连接」会另开一个会话。例如已有 `ssh -D 1080 user@host` 的标签时，移入它即可继续使用本机端口 1080，无需再次启动同一条转发命令。
- **多个窗格**。选中右侧窗格再点「上下分屏」，就能形成左一右二的布局。绿色标题栏标出当前输入位置。标签编号用于区分同名连接。拖动分隔线可调比例，双击可恢复等分，也可用键盘聚焦分隔线后按方向键微调。
- **整组全屏**。分屏时按 `Shift+F11`，或在单个标签全屏时点击顶部「显示全部分屏」。按 `F11` 退出。点击窗格标题右侧的斜箭头可移出分屏，原连接继续运行。布局只在本次运行期间保留。

## 日常操作

- 点击左上方「连接管理」选择其他档案，切换时保留现有会话。点击标签栏最左侧的侧栏图标扩大终端区域。`Ctrl+Shift+F` 定位到搜索框，`Ctrl+Tab` 循环切换标签。
- 选中文字后用 `Ctrl+Shift+C` 复制，`Ctrl+Shift+V` 粘贴。粘贴包含换行或控制字符的内容时需确认。终端中的 `Ctrl+C` 保留给远端程序。
- 断开运行中的标签或退出整个窗口需要确认。会话结束后，最后的输出和退出码留在原标签里。手动点击「重新连接」会在原窗格位置新建连接，旧标签独立保留供查错，之前的输入不会重放。出现失败时，可点击「复制诊断」分享不含终端正文的摘要。
- 如果空闲时经常断线，可在该档案的「设置」中展开「高级设置」，勾选「空闲保活」，保存后在新连接中生效。默认关闭，沿用已有配置。开启后桌面版使用 `ServerAliveInterval=30` 和 `ServerAliveCountMax=6`，会覆盖配置文件中对应的值。若命令已写入其中任一参数，则以命令为准。按 [OpenSSH 客户端手册](https://man.openbsd.org/ssh_config.5#ServerAliveInterval)，连续 30 s 未收到服务器数据时发送一次加密探测，连续 6 次未收到应答会断开。保活不能恢复已经中断的远程任务，软件仍需手动重连。
- 「复制验证码」将当期验证码写入系统剪贴板。需要查看验证码时可在编辑页查看预览。密码、密钥和验证器链接由本机对话框处理。只在自己的可信设备上保存它们。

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
- `data\config.json` 保存语言，`data\WebView2` 是独立界面缓存，`data\logs` 保存运行日志。默认按会话写入 `data\logs\diag\*.jsonl`，记录阶段、错误类型和退出码等，诊断记录可能包含档案名。程序不主动保存终端全文。`WTOP_HOME` 可替换整个 `data` 目录。仅在测试时使用独立空目录。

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

在有 Node.js 的开发环境中，运行 `node tests/workspace-layout.cjs` 验证分屏比例、嵌套和移除。安装开发测试依赖 `playwright-core` 并将环境变量 `CHROMIUM` 指向 Chromium 浏览器后，运行 `node tests/workspace-panes.cjs` 可以离线检查真实终端界面的鼠标、键盘、后台输出和焦点隔离。此测试模拟桌面宿主消息，Windows 窗口边框、任务栏及真实远程网络仍需真机检查。

分屏版基于已核对的 `main` 提交 `67cecdb8b98ebed5499b5eb70a99accaa985ed60`。用 `git status --short` 检查新增文件，`git diff 67cecdb` 查看与该提交的差异。最初的桌面改版基于 `a1fca6a1d9240ed2f01fb85648a9ff84fa3a44db`。`docs` 和 `review` 中早期设计与审查资料保留作历史参考。
