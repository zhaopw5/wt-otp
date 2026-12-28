# 01 ｜ 先定位第一次断开，建立可对照的事件时间线

[总纲和审查证据](00-Audit-and-Plan.md) · [源码基线 dfd065e](https://github.com/zhaopw5/wt-otp/tree/dfd065e91e7bf30535752e41c42c8dfce59baf25) · 计划第 1/11 步

**执行方式** 先核对本地版本与前一步交接，已完成项用测试确认。先列本步 Plan，在隔离环境实施并验收。完成后写 `review/01-result.md`，附变更、实测、缺口和撤回方法。

**产物** 一份使用者能读懂的故障时间线、一套默认不含敏感信息的诊断事件、一份当前安装版本与源代码版本对照。此次任务不调整保活和重试间隔，以免丢失原始对照。

## 按顺序执行

- [ ] 1. 从项目目录记录 `git rev-parse HEAD`、`git status --short`、实际安装位置、桌面快捷方式的目标与工作目录、运行进程的映像路径和启动时间。检查是否存在多份 wtop。如果安装路径与项目下 app 不一致，分别记录两份版本。只看本产品进程，别转储进程命令行。用 `Get-FileHash -Algorithm SHA256` 记录 EXE、DLL、随包运行时。没有嵌入 SHA 时标为“安装构建未知”，不要用文件时间猜版本。分别记录新开窗口和正在运行旧窗口。
- [ ] 2. 只读检查当前有效的数据目录。区分进程环境中的 `WTOP_HOME`、程序旁的 data 和旧版目录。记录 `WTOP_RECONNECT`、`WTOP_RECONNECT_MAX`、`WTOP_NODE_OPTIMIZE` 的有效开关值和来源，不导出整个环境。既有文件缺失时标为未取得。
- [ ] 3. 在本机按故障时间截取前后约 2 分钟的 `wtop.log` 和 `gui.log`。按进程、时间、attempt 序号分组。旧日志没有关联 ID 且多个窗口混写时，明确哪些事件无法归属。只输出归类后的记录。不要复制原始命令、用户名、密钥片段、IP、终端正文、SSH 配置、验证码、档案和崩溃转储。
- [ ] 4. 检查第一次异常之前是否有用户退出、睡眠唤醒、网络接口切换、VPN 变化、子进程结束或读写泵停止。仅使用本机已有且可读的事件。没有证据就写 Unknown。断开后的 TCP 测试、最后一次终端文本时间都不能证明当时链路为何中断。
- [ ] 5. 在 `src/Log.cs` 添加仅接收白名单字段的诊断接口。替换 `src/Program.cs` 276–277、330–348、372–406、`gui/MainForm.cs` 275、295、460–490 和 `AutoFillInjector` 的相关日志。默认关掉硬编码的外站探测与原样调试文本。把原始异常映射为错误类别和系统错误码。每会话独立滚动文件，限制数量、大小和留存。日志队列满则计数降级，写日志失败不阻塞输出或阻止退出。
- [ ] 6. 以一次用户连接为 sessionId，启动子进程前创建 attemptId，进程退出、泵终止、回收完成后再记录决策。记录 UTC 和单调经过时间，用新 ID 串联 GUI、CLI、子进程。严禁记录按键。旧版本不能观测到的字段留空。

```json
{"schema":1,"sessionId":"demo","attempt":2,"elapsedMs":3421,"event":"AttemptEnded","target":"unknown","auth":"requested","transport":"unknown","exitCode":255,"pump":"drained","source":"process"}
{"schema":1,"sessionId":"demo","attempt":2,"elapsedMs":3422,"event":"Decision","action":"NeedsUser","reason":"AuthOutcomeUnknown","retriesUsed":1,"retriesLimit":5}
```

上述为格式示例。必备事件包括 Requested、PlanResolved、ChildStarted、AuthRequested、AuthDeliveryResult、TargetConfirmed、TransportFault、PumpEnded、ChildExited、CleanupDone、Decision、RetryScheduled、Cancelled 和 SessionEnded。没有提供该能力的适配器不伪造 TargetConfirmed。对每个 Attempt 规定最多一次最终决策，重启前前一轮必须已回收。

## 诊断分流

| 现象 | 先查什么 | 不能据此推断 |
|---|---|---|
| 标签开着，键入无响应 | 子进程是否退出、读泵是否先停、写是否卡住、终端是否处于选择模式 | 只因没有输出就判掉线 |
| 第一次连接已稳定，随后 exit 255 | 本轮本地 SSH 诊断、是否是远程命令、用户是否主动关闭 | 255 一定是网络中断 |
| 重试停在认证前 | 本轮启动时间、目标和跳板的有效配置、是否启动了子进程 | 跳板认证慢等于目标掉线 |
| 重试提示不同或再次要密码 | 当前是跳板还是目标、是否有手动接管、投递结果 | 两次密码提示一定是密码错误 |
| 重试成功但任务不见 | 最终主机是否变化、tmux 是否仍在该主机 | 新 SSH 连接继承旧进程 |

## 分组对照

使用同一台 Windows、同一版本 ssh.exe、同一组可控测试目标。A 为直接原生 SSH，B 为 wtop 继承控制台并关闭代填、选点、重连，C 为现有 ConPTY 同样关闭增强功能，D 逐一打开单个增强功能。B 若尚未实现先留空，05 补齐。每组固定等效配置，直连与单跳分别测。每次只改一个变量。优先用本地假进程和受控测试服务，真实 CERN 只观察经用户正常使用产生的会话。

## 验收与撤回

- [ ] 能从日志还原“一次打开、一次实际断开、每次重试、停止原因”。若现场资料不足，给出下一次能补齐的字段，不阻塞 02。
- [ ] 用唯一虚构标记覆盖命令参数、提示词、远端正文、异常、OTP 和种子，检查普通日志、调试、GUI、临时文件、导出包均不含标记。导出只按字段重建，禁止打包整个 logs。
- [ ] 只读目录和慢日志接收器都不影响终端输入输出。撤回时关闭新采集，保留脱敏，不恢复敏感日志。

---

[上一步](00-Audit-and-Plan.md) · [下一步](02-Stop-Retry-Loops.md)
