# 04 ｜ 让实际 SSH 参数、跳板和诊断完全对得上

[总纲和审查证据](00-Audit-and-Plan.md) · [源码基线 dfd065e](https://github.com/zhaopw5/wt-otp/tree/dfd065e91e7bf30535752e41c42c8dfce59baf25) · 计划第 4/11 步

**执行方式** 先核对本地版本与前一步交接，已完成项用测试确认。先列本步 Plan，在隔离环境实施并验收。完成后写 `review/04-result.md`，附变更、实测、缺口和撤回方法。

**问题位置** `src/Program.cs` 219–236、467–472、629–634，`src/NodePicker.cs` 66–134、143–209、237–264、304–378。做完后应能回答这次用的是哪份 ssh.exe、哪个目标、哪一跳有证据、保活由谁设置。

## 4.1 用相同本地客户端重做对照

以下只在隔离配置上展开选项，不进行连接。先记录 Windows 原生客户端与实际应用使用的客户端是否相同。若该客户端不支持 `-F none`，用本次测试新建的空配置文件。检查退出码，不接受仅凭输出非空判成功。

```powershell
$sshExe = (Get-Command ssh.exe -CommandType Application | Select-Object -First 1).Source
& $sshExe -V
$fields = '^(port|proxyjump|serveraliveinterval|serveralivecountmax|connecttimeout) '
& $sshExe -F none -G -o ConnectTimeout=120 -o ServerAliveCountMax=8 host.invalid | Select-String $fields
& $sshExe -F none -G -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o TCPKeepAlive=yes -o ConnectTimeout=60 -o ConnectTimeout=120 -o ServerAliveCountMax=8 host.invalid | Select-String $fields
& $sshExe -F none -G -J jump.invalid -p 2222 host.invalid | Select-String $fields
& $sshExe -F none -G host.invalid | Select-String $fields
```

审查环境结果见 00。这里验证的是参数解析。无法由此推断远程网络质量。实际用户配置可能含 Match exec 等外部命令，默认测试只用自有夹具。

## 4.2 建立 ConnectionPlan

- [ ] 1. 将档案拆为可执行文件、结构化 SSH 参数、目标、可选远程命令、连接模式。保留原始命令作为只读迁移依据。能确定等价的旧命令才自动转换。未知、自定义 shell、远程作业、转发及复杂复用标为一次性或专用模式，不套用交互重试。
- [ ] 2. 固定本轮的 ssh.exe 完整路径和版本。诊断和运行使用相同文件。正常进程启动用 ArgumentList。若仍需 CreateProcessW，集中实现一次 Windows 参数转义，用回显子进程核对空串、中文路径、末尾反斜杠、嵌套引号。保留 `--` 参数边界。
- [ ] 3. 默认“继承 OpenSSH 配置”，不自动写用户配置，不静默前置四个 -o。单独给出可选“保活建议”预览。用户指定的某一项不能触发其他选项消失或被悄悄覆盖。显示最终有效值与覆盖来源，无法区分默认和配置来源时显示“来自 OpenSSH 有效配置”。已有用 15/3 的档案在升级时提供明确选择。
- [ ] 4. 使用同一份受支持参数构造 `-G` 只读预览，保留 -F、-J、-p、-l、-o 和别名，检查退出码、stderr 和完整结果。已知覆盖冲突提示用户。不能准确解析时保留原生方式并停用选点。包含多个同名字段的配置不塞进单值字典后声称等价。
- [ ] 5. 异步并行排空 stdout、stderr，启动时即设置超时和取消，限制输出体积；达到限制终止并回收本次辅助进程，主连接可回退。禁止 ReadToEnd 之后才等待 5 秒。辅助检查不应是连接的强制依赖。
- [ ] 6. 将直连 lxplus、目标 sysu01 经 lxplus、可选本地转发分开。分别标记跳板和最终目标的配置。顶层参数不保证向跳板传播。ConnectTimeout 作用于建立连接及初始握手，不能解释已经稳定运行数小时的掉线。保活失败只能说明未按时收到响应。
- [ ] 7. 本版默认关闭主动选点，不复制原配置到日志目录，不对所有候选地址进行测速。保留档案旧选项用于显示迁移提示。任何后续恢复该能力的提案均需证明配置与主机校验等价，且不自动绕过重试预算。

## 4.3 基准测试

| 输入 | 验收 |
|---|---|
| -J 与 -p、配置内 ProxyJump、带用户名的跳板 | 路径展示正确，无法确认的跳明确标未知 |
| 自定义 -F、Include、ProxyCommand | 保留原命令语义，不写第二份配置 |
| 命令里已有一项保活、配置覆盖、远程正文含选项名 | 不被子串误判或整体覆盖 |
| 辅助进程不退出、stderr 持续输出、非零退出带部分 stdout | 及时回收，不把残缺结果当真实计划 |
| 包含远程非幂等命令 | 网络失败及返回 255 均只启动一次 |

**交接与撤回** 提供各夹具的有效字段差异表，不交付真实配置。诊断失败可用原生且不改参的单次启动。参考 [ssh(1)](https://man.openbsd.org/ssh.1) 和 [ssh_config(5)](https://man.openbsd.org/ssh_config.5)。

---

[上一步](03-Session-Design.md) · [下一步](05-Terminal-Lifecycle.md)
