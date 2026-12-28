using System.Diagnostics;
using System.Text;

namespace Wtop;

public static class Program
{
    /// <summary>GUI 通过 `--session-id` 传进来的会话 ID（一次用户连接一个；缺省由 RunProxied 自己生成）。</summary>
    private static string? _sessionIdOverride;

    public static int Main(string[] argv)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 无控制台时忽略 */ }

        try
        {
            return Dispatch(argv);
        }
        catch (Exception ex)
        {
            // 我们自己抛的 ArgumentException / InvalidOperationException / FileNotFoundException 是给用户看的文案；
            // 其它异常只输出类别 + 系统错误码（不打印 ex.Message 原文 —— 可能带路径/命令/远端文本）。
            if (ex is ArgumentException or InvalidOperationException or FileNotFoundException)
            {
                Console.Error.WriteLine($"wtop: {ex.Message}");
            }
            else
            {
                try { Log.Error("wtop", $"unhandled: {Diag.ErrorSummary(ex)}"); } catch { }
                Console.Error.WriteLine($"wtop: 内部错误 ({Diag.ErrorSummary(ex)})");
            }
            return 1;
        }
    }

    /// <summary>
    /// 摘掉全局参数 `--session-id &lt;id&gt;`（只处理 `--` 之前；同 --lang 的边界规则），返回 id。
    /// 校验失败或缺失 → 返回 null（忽略非法值，不让它变成 ssh 的参数）。
    /// </summary>
    internal static string? ExtractSessionId(List<string> args)
    {
        int boundary = args.IndexOf("--");
        if (boundary < 0) boundary = args.Count;
        for (int i = 0; i < boundary; i++)
        {
            if (args[i] != "--session-id") continue;
            string? v = i + 1 < boundary ? args[i + 1].Trim() : null;
            args.RemoveAt(i); boundary--;
            if (v is not null) { args.RemoveAt(i); boundary--; }
            return (v is not null && Diag.IsValidSessionId(v)) ? v : null;
        }
        return null;
    }

    private static int Dispatch(string[] argv)
    {
        var argList = argv.ToList();
        _sessionIdOverride = ExtractSessionId(argList);
        var args = StripGlobalOptions(argList, out var langOverride);

        var config = ConfigStore.Load();
        I18n.Load(langOverride ?? config.Lang);

        if (args.Count == 0 || args[0] is "help" or "-h" or "--help" or "/?")
        {
            Console.WriteLine(I18n.T("help.body"));
            return 0;
        }

        var verb = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();

        return verb switch
        {
            "add" or "new" => CmdAdd(rest),
            "list" or "ls" => CmdList(),
            "rm" or "remove" or "del" => CmdRemove(rest),
            "code" or "show" => CmdCode(rest),
            "ssh" => CmdProxy(rest, sshMode: true),
            "run" => CmdProxy(rest, sshMode: false),
            "passwd" or "password" or "setpass" => CmdPasswd(rest),
            "gui" or "ui" => CmdGui(),
            "lang" => CmdLang(rest, config),
            "selftest" or "test" => SelfTest.Run(),
            "probe" => PtyProbe.Run(),
            _ => throw new ArgumentException(I18n.T("error.unknownVerb", verb)),
        };
    }

    /// <summary>
    /// 摘掉全局选项（--lang &lt;lang&gt;；-l &lt;lang&gt; 只在它是第一个参数时认），返回剩下的业务参数。
    ///   · 只处理 `--` 之前的参数 —— `--` 之后是子命令自己的命令行，原样保留（修：以前会把
    ///     `wtop run cern -- ssh -l pezhao lxplus` 里的 `-l pezhao` 当全局参数删掉，ssh 用户名就丢了）；
    ///   · 子命令后面的 `-l` 可能是 ssh 的 user 参数（`wtop ssh cern -l pezhao`），不当全局语言开关；
    ///   · `--lang` 在 `--` 之前任何位置都认（`wtop code cern --lang en` 这种用法照旧可用）。
    /// </summary>
    internal static List<string> StripGlobalOptions(List<string> args, out string? langOverride)
    {
        langOverride = null;
        int boundary = args.IndexOf("--");
        if (boundary < 0) boundary = args.Count;

        for (int i = 0; i < boundary; i++)
        {
            bool isLang = args[i] == "--lang" || (i == 0 && args[i] == "-l");
            if (!isLang) continue;
            if (i + 1 < boundary)
            {
                langOverride = args[i + 1];
                args.RemoveAt(i + 1);
                boundary--;
            }
            args.RemoveAt(i);
            boundary--;
            i--;
        }
        return args;
    }

    private static int CmdAdd(List<string> args)
    {
        var opts = Options.Parse(args);
        if (opts.Positional.Count == 0)
            throw new ArgumentException(I18n.T("error.missingName"));

        var name = opts.Positional[0];
        if (!ProfileStore.IsValidName(name))
            throw new ArgumentException(I18n.T("error.badName", name));

        if (ProfileStore.Exists(name) && !opts.Has("force"))
            throw new InvalidOperationException(I18n.T("error.profileExists", name));

        OtpAuthUri parsed;
        if (opts.Get("uri") is { Length: > 0 } uriText)
        {
            parsed = OtpAuthUri.Parse(uriText);
        }
        else if (opts.Get("secret") is { Length: > 0 } rawSecret)
        {
            var normalized = OtpAuthUri.NormalizeSecret(rawSecret);
            _ = Totp.Base32Decode(normalized); // 验证合法性，坏 secret 现在就炸
            parsed = new OtpAuthUri
            {
                Type = "totp",
                Secret = normalized,
                Issuer = opts.Get("issuer") ?? "",
                Account = opts.Get("account") ?? "",
                Algorithm = Totp.NormalizeAlgorithm(opts.Get("algorithm")),
                Digits = int.TryParse(opts.Get("digits"), out var d) ? d : Totp.DefaultDigits,
                Period = int.TryParse(opts.Get("period"), out var p) ? p : Totp.DefaultPeriod,
            };
        }
        else
        {
            throw new ArgumentException(I18n.T("error.needUriOrSecret"));
        }

        if (!OtpAuthUri.IsTotp(parsed))
            throw new NotSupportedException(I18n.T("error.notTotp", parsed.Type));

        var profile = new Profile
        {
            Name = name,
            Uri = opts.Get("uri") ?? "",
            Issuer = parsed.Issuer,
            Account = parsed.Account,
            Secret = parsed.Secret,
            Algorithm = parsed.Algorithm,
            Digits = parsed.Digits,
            Period = parsed.Period,
            Command = opts.Get("command"),
            Host = opts.Get("host"),
            User = opts.Get("user"),
            Patterns = (opts.Get("patterns") ?? "")
                .Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList(),
            PasswordPatterns = (opts.Get("password-patterns") ?? "")
                .Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList(),
        };

        ProfileStore.Save(profile);

        var display = string.IsNullOrEmpty(profile.Issuer) ? profile.Account : $"{profile.Issuer}:{profile.Account}";
        Console.WriteLine(I18n.T("add.saved", profile.Name, display));
        if (!string.IsNullOrWhiteSpace(profile.BuildDefaultCommand()))
            Console.WriteLine(I18n.T("add.tip", profile.Name));
        return 0;
    }

    private static int CmdList()
    {
        var profiles = ProfileStore.LoadAll();
        if (profiles.Count == 0)
        {
            Console.WriteLine(I18n.T("list.empty", ProfileStore.ProfilesDir));
            return 0;
        }

        Console.WriteLine(I18n.T("list.header"));
        foreach (var p in profiles)
        {
            var display = string.IsNullOrEmpty(p.Issuer) ? p.Account : $"{p.Issuer}:{p.Account}";
            var command = p.BuildDefaultCommand();
            var pwMark = string.IsNullOrEmpty(p.Password) ? "" : " [pw]";
            Console.WriteLine($"  {p.Name,-14} {display,-30} {p.Digits}x{p.Period}s  {command}{pwMark}");
        }
        return 0;
    }

    private static int CmdRemove(List<string> args)
    {
        var opts = Options.Parse(args);
        if (opts.Positional.Count == 0)
            throw new ArgumentException(I18n.T("error.missingName"));

        var name = opts.Positional[0];
        Console.WriteLine(ProfileStore.Delete(name) ? I18n.T("rm.ok", name) : I18n.T("rm.missing", name));
        return 0;
    }

    private static int CmdCode(List<string> args)
    {
        var opts = Options.Parse(args);
        if (opts.Positional.Count == 0)
            throw new ArgumentException(I18n.T("error.missingName"));

        var name = opts.Positional[0];
        var profile = ProfileStore.Load(name);

        var when = DateTimeOffset.UtcNow;
        if (opts.Get("at") is { Length: > 0 } atText)
        {
            if (!long.TryParse(atText, out var unix))
                throw new ArgumentException(I18n.T("error.badUnix", atText));
            when = DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        var code = Totp.TotpAt(profile.Key, when, profile.Digits, profile.Period, profile.Algorithm);
        Console.WriteLine(I18n.T("code.line", profile.Name, code, Totp.SecondsRemaining(profile.Period)));
        return 0;
    }

    private static int CmdProxy(List<string> args, bool sshMode)
    {
        var opts = Options.Parse(args);
        if (opts.Positional.Count == 0)
            throw new ArgumentException(I18n.T("error.missingName"));

        var name = opts.Positional[0];
        var profile = ProfileStore.Load(name);

        string command;
        var extras = opts.Positional.Skip(1).Select(QuoteArg).ToList();

        if (!sshMode && opts.Rest.Count > 0)
        {
            // wtop run <档案> -- <命令>：命令就是 -- 后面的东西，档案只负责提供种子。
            command = string.Join(' ', opts.Rest.Select(QuoteArg));
        }
        else
        {
            command = profile.BuildDefaultCommand();
            if (string.IsNullOrWhiteSpace(command))
                throw new InvalidOperationException(I18n.T("error.emptyCommand", name));
            extras.AddRange(opts.Rest.Select(QuoteArg));
            if (extras.Count > 0) command = command + " " + string.Join(' ', extras);
        }

        return RunProxied(profile, command);
    }

    private static int RunProxied(Profile profile, string commandLine)
    {
        var sessionId = _sessionIdOverride ?? Diag.NewSessionId();
        var key = profile.Key;
        Native.SetConsoleTitleW($"wtop - {profile.Name}");

        // 防断连 1/2：给 ssh 命令补上保活参数（命令里已显式写 ServerAliveInterval 就不动）。
        // 对齐 Android SSHproxy 的做法（JSch: setServerAliveInterval(15000)、countMax(3)）：
        // 15 秒一次探测、连续 3 次无响应才判定断线——比 30 秒更快发现断线，也更不容易被 NAT/网关清掉。
        // ConnectTimeout 用 60 秒而不是 15：ProxyJump（sysu01 → lxplus）时 ssh 的 ConnectTimeout 也限制
        // “banner 交换”等待，而这段等待包含跳板机 lxplus 的整段认证（密码 + 2FA）——实测成功时到密码提示
        // 就要 2.4~13 秒，15 秒太紧：2026-12-17 17:22 断线后跳板稍慢，6 次重连全在 15 秒被掐死
        //（Connection timed out during banner exchange）。放宽到 60 秒后，跳板慢也能等到提示完成登录。
        var baseCommand = AugmentKeepAlive(commandLine);

        // 实验开关：lxplus 多节点择优 / 重连换节点（档案字段 NodeOptimize；环境变量 WTOP_NODE_OPTIMIZE=1/0 可强制开关，CLI 测试用）。
        bool nodeOptimize = profile.NodeOptimize;
        var envNodeOpt = Environment.GetEnvironmentVariable("WTOP_NODE_OPTIMIZE");
        if (envNodeOpt is "1" or "true" or "on" or "yes") nodeOptimize = true;
        else if (envNodeOpt is "0" or "false" or "off" or "no") nodeOptimize = false;
        NodePicker? nodePicker = null;
        if (nodeOptimize)
        {
            nodePicker = NodePicker.Create(baseCommand, out var nodeWhy);
            if (nodePicker is null)
                Log.Warn("wtop", "node-pick: not applicable -> default ssh");
            else
                Log.Info("wtop", "node-pick: enabled");
        }

        // 防断连 2/2：ssh 因连接丢失退出（exit 255）时自动重连，密码/验证码照旧自动填。
        // 只有这一场确实完成过登录（填过密码或验证码）才重连，避免把"密码输错 / Ctrl+C"当成掉线。
        bool autoReconnect = profile.AutoReconnect
                             && Environment.GetEnvironmentVariable("WTOP_RECONNECT") != "0";
        int maxReconnect = 0;
        if (int.TryParse(Environment.GetEnvironmentVariable("WTOP_RECONNECT_MAX"), out var mr) && mr >= 0)
            maxReconnect = mr;

        // 诊断（docs/01）：结构化事件只写白名单字段；命令原文、密钥、终端正文不进日志。
        Diag.Event(sessionId, 0, DiagEvent.Requested, new DiagFields
        {
            Target = profile.Name, Source = "user", CommandKind = "unknown", Mode = "conpty", Route = "unknown", Trusted = false,
        });
        Diag.Event(sessionId, 0, DiagEvent.PlanResolved, new DiagFields
        {
            Target = profile.Name, Source = "process", CommandKind = "unknown", Mode = "conpty", Route = "unknown", Trusted = false,
        });
        Log.Info("wtop", $"profile={profile.Name} session={sessionId} start autoReconnect={autoReconnect} maxReconnect={maxReconnect} nodeOptimize={nodeOptimize}");

        int reconnectCount = 0;
        int delaySeconds = 1;
        bool everHealthy = false;

        while (true)
        {
            // 下面这些状态每场连接独立：重连后 LoginFlow 重新建一个，检测器重新武装，才能再自动填密码/验证码。
            var attempt = reconnectCount + 1;
            var attemptStart = DateTime.Now;
            var lastOutputAt = attemptStart;
            var sshCarry = "";
            var seenSshFaults = new HashSet<string>();

            // 节点优化：每次尝试前重新解析候选、并行探测（TCP+SSH banner），首次选最快、重连避开上次用的节点。
            string attemptCommand = baseCommand;
            string nodeTag = "";
            if (nodePicker is not null)
            {
                var pick = nodePicker.PickNext();
                if (pick is not null)
                {
                    attemptCommand = nodePicker.BuildCommand(baseCommand);
                    nodeTag = " node=selected";
                }
            }
            Log.Info("wtop", $"profile={profile.Name} attempt #{attempt} starting{nodeTag}");

            var runner = new PtyRunner();
            runner.OnChildStarted = () => Diag.Event(sessionId, attempt, DiagEvent.ChildStarted, new DiagFields
            {
                Target = profile.Name, Source = "process",
            });
            // 看到密码提示但档案没存密码 → 不自动注入（交给用户手输）；记一行日志便于核对。
            var flow = new LoginFlow(profile)
            {
                OnNotice = msg => Log.Info("wtop", msg),
            };
            var injector = new AutoFillInjector(
                flow,
                profile.Password,
                ct => Totp.NowFresh(profile.Digits, profile.Period, profile.Algorithm, key, ct: ct),
                write: bytes => runner.WriteInput(bytes),
                info: msg => Log.Info("wtop", msg),
                warn: msg => Log.Warn("wtop", msg),
                error: msg => Log.Error("wtop", msg),
                sessionId: sessionId,
                attempt: attempt);

            // runner.OnLog：诊断日志写 stderr 的旧回调已不再使用（原始文本不再输出）。
            runner.OnOutput = (buffer, count) =>
            {
                lastOutputAt = DateTime.Now;
                // 把 ssh 自己的报错行归类成 TransportFault 事件（只记类别，不记原文/不记用户名/IP）。
                var chunkText = Encoding.UTF8.GetString(buffer, 0, count);
                var lines = (sshCarry + chunkText).Split('\n');
                sshCarry = lines[^1].Length <= 300 ? lines[^1] : "";
                for (int li = 0; li < lines.Length - 1; li++)
                {
                    var line = CleanLine(lines[li]);
                    if (line.Length == 0 || line.Length > 300) continue;
                    var kind = ClassifyTransportFault(line);
                    if (kind is not null && seenSshFaults.Add(kind))
                    {
                        Diag.Event(sessionId, attempt, DiagEvent.TransportFault, new DiagFields
                        {
                            Transport = kind, Source = "terminal", Trusted = false,
                        });
                    }
                }

                // 整段输出在（状态机+闸门的）锁内喂进去；动作由 injector 处理（写前复查、可取消）。
                injector.Feed(new ReadOnlySpan<byte>(buffer, 0, count));
            };

            // 定时：窗口到期（没有新输出也要触发）/ 确认“提示后静默”的候选行。
            using var tickTimer = new System.Threading.Timer(_ =>
            {
                try { injector.Tick(); } catch { /* 定时器回调不能抛 */ }
            }, null, 50, 50);

            int exitCode = 0;
            try
            {
                exitCode = runner.Run(attemptCommand);
                injector.Cancel(); // 连接结束：取消还没写出去的任务

                // 事实顺序：子进程退出 → 泵结束（输出/输入线程是否在时限内结束）→ 清理（finally 里 Dispose 后）
                Diag.Event(sessionId, attempt, DiagEvent.ChildExited, new DiagFields
                {
                    ExitCode = runner.ExitCodeKnown ? exitCode : (int?)null,
                    ErrorCategory = runner.ExitCodeKnown ? null : "exitcode-unknown",
                    Source = "process",
                });
                Diag.Event(sessionId, attempt, DiagEvent.PumpEnded, new DiagFields
                {
                    Pump = (runner.OutputPumpJoined && runner.InputPumpJoined) ? "drained" : "timeout",
                    Source = "process",
                });
            }
            catch (Exception ex)
            {
                // 本地异常：映射成类别 + 系统错误码（不写 ex.Message 原文），然后交回 Main 的兜底。
                Diag.Event(sessionId, attempt, DiagEvent.TransportFault, new DiagFields
                {
                    Transport = "local-error", Source = "process",
                    ErrorCategory = Diag.ErrorCategoryOf(ex), ErrorCode = Diag.ErrorCodeOf(ex), Trusted = true,
                });
                Log.Error("wtop", $"attempt failed: {Diag.ErrorSummary(ex)}");
                Diag.Event(sessionId, attempt, DiagEvent.Decision, new DiagFields
                {
                    Action = "stop", Reason = "local-error", Source = "process",
                    RetriesUsed = reconnectCount, RetriesLimit = maxReconnect,
                });
                Diag.Event(sessionId, attempt, DiagEvent.SessionEnded, new DiagFields
                {
                    Action = "stop", Reason = "local-error", Source = "process",
                });
                Diag.Flush();
                throw;
            }
            finally
            {
                try { tickTimer.Dispose(); } catch { }
                try { runner.Dispose(); } catch { }
                Diag.Event(sessionId, attempt, DiagEvent.CleanupDone, new DiagFields
                {
                    Action = "dispose",
                    Pump = (runner.OutputPumpJoined && runner.InputPumpJoined) ? "drained" : "timeout",
                    Source = "process",
                });
            }

            var lifetime = DateTime.Now - attemptStart;
            var sinceOutput = (int)(DateTime.Now - lastOutputAt).TotalSeconds;
            // 只有正向证据确认进入过会话（Last login / shell 提示符）才算 everHealthy；
            // “发了密码/验证码”和“超时”都不算登录成功。注意：这是终端文本证据（trusted=false），不是可信的 TargetConfirmed。
            if (flow.SessionEntered)
            {
                everHealthy = true;
                delaySeconds = 1; // 这一场真登录成功了，重连退避清零
                Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved, new DiagFields
                {
                    Source = "terminal", Trusted = false, Reason = "session-entered",
                });
            }
            Log.Info("wtop", $"child exited code={exitCode} sessionEntered={flow.SessionEntered} authRejected={flow.AuthRejected} authRejectedReason={flow.AuthRejectedReason ?? "-"} passwordSent={flow.PasswordSent} otpSent={flow.OtpSent} autoFillAllowed={flow.AutoFillAllowed} session={(int)lifetime.TotalMinutes}m{lifetime.Seconds}s lastOutput={sinceOutput}s ago everHealthy={everHealthy} stop={flow.StopReason ?? "-"}");

            var decision = DecideAfterExit(exitCode, autoReconnect, reconnectCount, maxReconnect,
                flow.SessionEntered, flow.AuthRejected, everHealthy, flow.PasswordSent, flow.OtpSent, nodePicker is not null);
            var reason = DecisionReasonCode(decision, exitCode, autoReconnect, reconnectCount, maxReconnect,
                flow.SessionEntered, flow.AuthRejected, everHealthy, flow.PasswordSent, flow.OtpSent, nodePicker is not null);

            Diag.Event(sessionId, attempt, DiagEvent.Decision, new DiagFields
            {
                Action = decision == ExitDecision.Exit ? "stop" : (decision == ExitDecision.RetryNode ? "retry-node" : "retry"),
                Reason = reason,
                RetriesUsed = reconnectCount,
                RetriesLimit = maxReconnect,
                Target = profile.Name,
                Source = "process",
            });

            if (decision == ExitDecision.Exit)
            {
                if (flow.AuthRejected)
                {
                    Log.Warn("wtop", $"exit: authentication rejected ({flow.AuthRejectedReason ?? flow.StopReason}) -> no auto-reconnect (code={exitCode})");
                    Console.Write("\r\n[wtop] 认证被拒绝（密码或验证码不对 / 种子过期），已停止自动填充，不再自动重连。请检查密码或密钥。\r\n");
                }
                else
                {
                    Log.Info("wtop", $"exit: not reconnecting (code={exitCode} reason={reason})");
                }
                Diag.Event(sessionId, attempt, DiagEvent.SessionEnded, new DiagFields
                {
                    Action = "stop", Reason = reason, ExitCode = exitCode, Source = "process",
                });
                Diag.Flush();
                return exitCode;
            }

            reconnectCount++;
            int wait = Math.Clamp(delaySeconds, 1, 30);
            delaySeconds = Math.Min(delaySeconds * 2, 30);
            bool nodeRetry = decision == ExitDecision.RetryNode;
            if (nodeRetry)
            {
                wait = 1;
                Log.Warn("wtop", $"node-pick: attempt failed before any prompt (code={exitCode}) -> try another node");
            }
            Log.Warn("wtop", $"disconnected (code={exitCode}) -> reconnect #{reconnectCount} in {wait}s (max={maxReconnect})" + (nodeRetry ? " [node switch]" : ""));
            Diag.Event(sessionId, attempt, DiagEvent.RetryScheduled, new DiagFields
            {
                Action = nodeRetry ? "retry-node" : "retry",
                WaitMs = wait * 1000,
                RetriesUsed = reconnectCount,
                RetriesLimit = maxReconnect,
                Source = "process",
            });

            // 断线时在后台探一下网络（不挡重连）—— docs/01：硬编码外站探测（lxplus/baidu）默认关闭，不再外连。
            Console.Write($"\r\n[wtop] 连接断开，{wait} 秒后自动重连（第 {reconnectCount} 次）；按 Ctrl+C 可取消。\r\n");
            Thread.Sleep(wait * 1000);
            // 回到循环顶部：新的 PtyRunner 重新进入原始模式，新的 LoginFlow 重新武装检测器，重新登录。
        }
    }

    /// <summary>把退出后的重连判定归成一个短原因码（诊断用；不改判定本身）。</summary>
    internal static string DecisionReasonCode(ExitDecision decision, int exitCode, bool autoReconnect, int reconnectCount, int maxReconnect,
        bool sessionEntered, bool authRejected, bool everHealthy, bool passwordSent, bool otpSent, bool nodeOptimize)
    {
        bool attemptedCreds = passwordSent || otpSent;
        if (decision == ExitDecision.RetryNode) return "node-retry";
        if (decision == ExitDecision.Reconnect) return "session-dropped";
        if (exitCode != 255) return "exit-code-not-255";
        if (authRejected) return "auth-rejected";
        if (!everHealthy && !sessionEntered && !attemptedCreds && nodeOptimize && reconnectCount < 3) return "node-retry";
        bool dropped = sessionEntered || everHealthy;
        if (!dropped) return "no-session-evidence";
        if (!autoReconnect) return "auto-reconnect-off";
        if (maxReconnect > 0 && reconnectCount >= maxReconnect) return "limit-reached";
        return "other";
    }

    internal enum ExitDecision { Exit, Reconnect, RetryNode }

    /// <summary>
    /// 子进程退出后该干什么（纯函数，SelfTest 覆盖各种失败场景）。
    ///   · 认证被拒（AuthRejected）→ 直接退出，不重发同一套错误凭据；
    ///   · 还没成功登录过、连提示都没见到（多半节点连不上）且开了节点择优 → 换节点再试（最多 3 次）；
    ///   · 只有「确认进入过会话（本次或之前）」才算掉线才重连 —— 仅“填过密码/验证码”不算；
    ///   · 其他（密码错但服务端没打印拒绝语、正常 exit、autoReconnect 关、达到上限）→ 退出。
    /// </summary>
    internal static ExitDecision DecideAfterExit(int exitCode, bool autoReconnect, int reconnectCount, int maxReconnect,
        bool sessionEntered, bool authRejected, bool everHealthy, bool passwordSent, bool otpSent, bool nodeOptimize)
    {
        if (exitCode != 255) return ExitDecision.Exit;
        if (authRejected) return ExitDecision.Exit;

        bool attemptedCreds = passwordSent || otpSent;
        if (nodeOptimize && !everHealthy && !attemptedCreds && !sessionEntered && reconnectCount < 3)
            return ExitDecision.RetryNode;

        bool dropped = sessionEntered || everHealthy;
        if (!dropped) return ExitDecision.Exit;
        if (!autoReconnect) return ExitDecision.Exit;
        if (maxReconnect > 0 && reconnectCount >= maxReconnect) return ExitDecision.Exit;
        return ExitDecision.Reconnect;
    }

    /// <summary>把 ssh 命令拆成「可执行文件 token」和「其余参数」；不是 ssh / ssh.exe 的返回 false。</summary>
    internal static bool SplitSshCommand(string command, out string exe, out string args)
    {
        exe = "";
        args = "";
        var trimmed = command.TrimStart();
        if (trimmed.Length == 0) return false;

        int i;
        if (trimmed[0] == '"')
        {
            int q = trimmed.IndexOf('"', 1);
            if (q < 0) return false;
            exe = trimmed[..(q + 1)];
            i = q + 1;
        }
        else
        {
            i = 0;
            while (i < trimmed.Length && !char.IsWhiteSpace(trimmed[i])) i++;
            exe = trimmed[..i];
        }

        var name = Path.GetFileName(exe.Trim('"')).ToLowerInvariant();
        if (name is not ("ssh" or "ssh.exe")) return false;
        args = trimmed[i..].TrimStart();
        return true;
    }

    /// <summary>给 ssh 命令补上保活参数；不是 ssh 命令、或用户已显式设置 ServerAliveInterval 时原样返回。</summary>
    internal static string AugmentKeepAlive(string command)
    {
        if (!SplitSshCommand(command, out var exe, out var rest)) return command;
        if (rest.IndexOf("ServerAliveInterval", StringComparison.OrdinalIgnoreCase) >= 0) return command;
        return exe + " -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o TCPKeepAlive=yes -o ConnectTimeout=60 " + rest;
    }

    /// <summary>把 ssh 的本地报错文本行归成 TransportFault 类别（只记类别 token，不记原文）。非报错行返回 null。</summary>
    internal static string? ClassifyTransportFault(string line)
    {
        if (line.Contains("Connection timed out", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (line.Contains("Operation timed out", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (line.Contains("Timeout, server", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (line.Contains("not responding", StringComparison.OrdinalIgnoreCase)) return "timeout";
        if (line.Contains("Broken pipe", StringComparison.OrdinalIgnoreCase)) return "brokenpipe";
        if (line.Contains("Connection reset", StringComparison.OrdinalIgnoreCase)) return "reset";
        if (line.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)) return "refused";
        if (line.Contains("Network is unreachable", StringComparison.OrdinalIgnoreCase)) return "unreachable";
        if (line.Contains("No route to host", StringComparison.OrdinalIgnoreCase)) return "unreachable";
        if (line.Contains("Connection closed", StringComparison.OrdinalIgnoreCase)) return "closed";
        if (line.Contains("closed by remote host", StringComparison.OrdinalIgnoreCase)) return "closed";
        if (line.Contains("client_loop", StringComparison.OrdinalIgnoreCase)) return "unknown";
        if (line.Contains("ssh_dispatch_run_fatal", StringComparison.OrdinalIgnoreCase)) return "unknown";
        if (line.Contains("Killed by signal", StringComparison.OrdinalIgnoreCase)) return "unknown";
        return null;
    }
    private static readonly System.Text.RegularExpressions.Regex AnsiSeqRe =
        new(@"\x1b\[[0-9;?]*[A-Za-z]|\x1b[()][0-9A-Za-z]|\x1b[@-_]|\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>去掉终端控制序列（ConPTY 的 ESC 序列等），日志里只留可读文字。</summary>
    internal static string CleanLine(string s)
    {
        s = AnsiSeqRe.Replace(s, "");
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var ch in s)
            if (ch >= 0x20 && ch != 0x7f) sb.Append(ch);
        return sb.ToString().Trim();
    }

    private static int CmdPasswd(List<string> args)
    {
        var opts = Options.Parse(args);
        if (opts.Positional.Count == 0)
            throw new ArgumentException(I18n.T("error.missingName"));

        var name = opts.Positional[0];
        var profile = ProfileStore.Load(name);

        if (opts.Has("clear"))
        {
            profile.Password = null;
            ProfileStore.Save(profile);
            Console.WriteLine(I18n.T("passwd.cleared", name));
            return 0;
        }

        string? password;
        if (opts.Has("stdin"))
        {
            password = Console.In.ReadLine();
        }
        else
        {
            password = ReadHiddenPassword(I18n.T("passwd.prompt", name));
        }

        if (string.IsNullOrEmpty(password))
        {
            Console.WriteLine(I18n.T("passwd.empty"));
            return 1;
        }

        profile.Password = password;
        ProfileStore.Save(profile);
        Console.WriteLine(I18n.T("passwd.saved", name));
        return 0;
    }

    /// <summary>从控制台读密码，不回显。输入被重定向时退化成读一行（便于脚本/测试）。</summary>
    private static string ReadHiddenPassword(string prompt)
    {
        Console.Error.Write(prompt);
        if (Console.IsInputRedirected)
        {
            var line = Console.In.ReadLine() ?? "";
            return line;
        }

        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                break;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) sb.Length--;
                continue;
            }
            if (key.KeyChar != '\0') sb.Append(key.KeyChar);
        }
        return sb.ToString();
    }

    private static int CmdGui()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "wtop-gui.exe");
        if (!File.Exists(path))
            throw new FileNotFoundException(I18n.T("error.guiMissing"));
        // 不走 ShellExecute：经过外壳可能触发 SmartScreen 检查，白白卡住几秒。
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        return 0;
    }

    private static int CmdLang(List<string> args, AppConfig config)
    {
        if (args.Count == 0)
        {
            Console.WriteLine(I18n.T("lang.current", I18n.Lang));
            return 0;
        }

        var lang = args[0].ToLowerInvariant();
        if (!I18n.SupportedLangs.Contains(lang))
        {
            Console.WriteLine(I18n.T("lang.bad", lang));
            return 1;
        }

        config.Lang = lang;
        ConfigStore.Save(config);
        I18n.Load(lang);
        Console.WriteLine(I18n.T("lang.set", lang));
        return 0;
    }

    private static string QuoteArg(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        return "\"" + arg.Replace("\"", "\\\"") + "\"";
    }

    private sealed class Options
    {
        public List<string> Positional { get; } = new();
        public Dictionary<string, string?> Named { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Rest { get; } = new();

        public bool Has(string key) => Named.ContainsKey(key);

        public string? Get(string key) => Named.TryGetValue(key, out var v) ? v : null;

        public static Options Parse(IReadOnlyList<string> args)
        {
            var o = new Options();
            for (int i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (a == "--")
                {
                    for (int j = i + 1; j < args.Count; j++) o.Rest.Add(args[j]);
                    break;
                }

                if (a.StartsWith("--") && a.Length > 2)
                {
                    var key = a[2..];
                    bool isFlag = key is "force" or "verbose" or "quiet" or "help";
                    if (!isFlag && i + 1 < args.Count && !args[i + 1].StartsWith("--"))
                    {
                        o.Named[key] = args[i + 1];
                        i++;
                    }
                    else
                    {
                        o.Named[key] = null;
                    }
                }
                else
                {
                    o.Positional.Add(a);
                }
            }
            return o;
        }
    }
}
