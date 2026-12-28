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

        // docs/02：只有「明确受支持的交互式 ssh 档案」才允许自动恢复与自动代填；
        // 通用 run / 带远程命令 / 转发 / 未知命令 → 一次性（OneShot）：只跑一次、不代填、不自动重试。
        var kind = CommandKind.OneShot;
        if (sshMode && opts.Positional.Count == 1 && opts.Rest.Count == 0 && IsSupportedInteractiveSsh(command))
            kind = CommandKind.InteractiveSsh;

        // 测试钩子（仅测试用；正常不设）：让 `wtop run fake -- <假对端>` 走交互式路径，
        // 这样能用假对端（不是 ssh 命令）验证自动代填/重试策略。真实交互式走 ssh 时才默认 InteractiveSsh。
        if (Environment.GetEnvironmentVariable("WTOP_TEST_FORCE_INTERACTIVE") == "1")
            kind = CommandKind.InteractiveSsh;

        return RunProxied(profile, command, kind);
    }

    /// <summary>
    /// 判断一条命令是否是“受支持的交互式 ssh”：ssh / ssh.exe + 只有选项与 destination，
    /// 没有远程命令、没有转发（-L/-R/-D/-W）、没有 -N/-T/-n/-f 这类非交互用法；无法确定 → 不算（OneShot）。
    /// </summary>
    internal static bool IsSupportedInteractiveSsh(string command)
    {
        if (!SplitSshCommand(command, out _, out var rest)) return false;
        var tokens = SplitCommandTokens(rest);
        var takesArg = new HashSet<string>(StringComparer.Ordinal)
        {
            "-B", "-b", "-c", "-D", "-E", "-e", "-F", "-I", "-i", "-J", "-L", "-l", "-m", "-O", "-o",
            "-P", "-p", "-Q", "-R", "-S", "-W", "-w", "-X",
        };
        var nonInteractive = new HashSet<string>(StringComparer.Ordinal) { "-N", "-T", "-n", "-f" };
        bool destSeen = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t == "--")
            {
                i++;
                if (i >= tokens.Count || destSeen) return false;
                destSeen = true;
                i++;
                if (i < tokens.Count) return false; // -- 之后还有东西 = 远程命令
                break;
            }
            if (t.Length > 1 && t[0] == '-')
            {
                if (t.StartsWith("-L") || t.StartsWith("-R") || t.StartsWith("-D") || t.StartsWith("-W")) return false;
                if (nonInteractive.Contains(t)) return false;
                if (takesArg.Contains(t)) i++; // 跳过它的参数
                continue;
            }
            if (!destSeen) { destSeen = true; continue; }
            return false; // destination 之后还有非选项 token → 远程命令
        }
        return destSeen;
    }

    /// <summary>按空白切分（支持双/单引号 token）—— 判断 ssh 参数结构用。</summary>
    internal static List<string> SplitCommandTokens(string s)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                else sb.Append(c);
                continue;
            }
            if (c == '"' || c == '\'') { quote = c; continue; }
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    private static int RunProxied(Profile profile, string commandLine, CommandKind kind)
    {
        var sessionId = _sessionIdOverride ?? Diag.NewSessionId();
        bool interactive = kind == CommandKind.InteractiveSsh;
        Native.SetConsoleTitleW($"wtop - {profile.Name}");

        // 防断连 1/2：给 ssh 命令补上保活参数（命令里已显式写 ServerAliveInterval 就不动）。
        // 对齐 Android SSHproxy 的做法（JSch: setServerAliveInterval(15000)、countMax(3)）：
        // 15 秒一次探测、连续 3 次无响应才判定断线——比 30 秒更快发现断线，也更不容易被 NAT/网关清掉。
        // ConnectTimeout 用 60 秒而不是 15：ProxyJump（sysu01 → lxplus）时 ssh 的 ConnectTimeout 也限制
        // “banner 交换”等待，而这段等待包含跳板机 lxplus 的整段认证（密码 + 2FA）——实测成功时到密码提示
        // 就要 2.4~13 秒，15 秒太紧：2026-12-17 17:22 断线后跳板稍慢，6 次重连全在 15 秒被掐死
        //（Connection timed out during banner exchange）。放宽到 60 秒后，跳板慢也能等到提示完成登录。
        // 注：docs/04 会把这里改成“默认继承 OpenSSH 配置”；本步（02）保持原样以免丢失对照。
        var baseCommand = AugmentKeepAlive(commandLine);

        // 节点择优：docs/02 起暂停（不再自动选点；档案旧选项保留用于迁移提示；不再写 logs\ssh-node-pick-*.cfg）。
        if (profile.NodeOptimize)
            Log.Info("wtop", "node-pick: paused by policy (docs/02) -> profile option kept for migration hint only");

        bool autoReconnect = profile.AutoReconnect
                             && Environment.GetEnvironmentVariable("WTOP_RECONNECT") != "0";
        var policy = RetryPolicy.FromEnvironment(out var policyNote);
        var tracker = new RetryTracker(policy, () => Environment.TickCount64);
        if (policyNote is not null)
        {
            Log.Warn("wtop", policyNote);
            Console.Write($"\r\n[wtop] {policyNote}\r\n");
        }
        var fingerprint = ProfileStore.Fingerprint(profile.Name);

        Diag.Event(sessionId, 0, DiagEvent.Requested, new DiagFields
        {
            Target = profile.Name, Source = "user",
            CommandKind = interactive ? "interactive" : "oneshot", Mode = "conpty", Route = "unknown", Trusted = false,
        });
        Diag.Event(sessionId, 0, DiagEvent.PlanResolved, new DiagFields
        {
            Target = profile.Name, Source = "process",
            CommandKind = interactive ? "interactive" : "oneshot", Mode = "conpty", Route = "unknown", Trusted = false,
            Phase = RetryPolicy.Mode,
        });
        if (!interactive) Log.Info("wtop", "mode: one-shot (no auto-retry, no auto-fill)");
        Log.Info("wtop", $"profile={profile.Name} session={sessionId} start autoReconnect={autoReconnect} maxAuto={policy.MaxExtra} interactive={interactive}");

        var current = profile;
        int attempts = 0;
        bool everConfirmed = false;

        while (true)
        {
            attempts++;
            var attempt = attempts;
            var attemptStartTick = Environment.TickCount64;
            var lastOutputAt = DateTime.Now;
            var sshCarry = "";
            var seenSshFaults = new HashSet<string>();

            Log.Info("wtop", $"profile={profile.Name} attempt #{attempt} starting");

            var runner = new PtyRunner();
            runner.OnChildStarted = () => Diag.Event(sessionId, attempt, DiagEvent.ChildStarted, new DiagFields
            {
                Target = profile.Name, Source = "process",
            });
            // 看到密码提示但档案没存密码 → 不自动注入（交给用户手输）；记一行日志便于核对。
            var flow = new LoginFlow(current)
            {
                OnNotice = msg => Log.Info("wtop", msg),
            };
            AutoFillInjector? injector = null;
            if (interactive)
            {
                var key = current.Key;
                injector = new AutoFillInjector(
                    flow,
                    current.Password,
                    ct => Totp.NowFresh(current.Digits, current.Period, current.Algorithm, key, ct: ct),
                    write: bytes => runner.WriteInput(bytes),
                    info: msg => Log.Info("wtop", msg),
                    warn: msg => Log.Warn("wtop", msg),
                    error: msg => Log.Error("wtop", msg),
                    sessionId: sessionId,
                    attempt: attempt);
            }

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
                    var k = ClassifyTransportFault(line);
                    if (k is not null && seenSshFaults.Add(k))
                    {
                        Diag.Event(sessionId, attempt, DiagEvent.TransportFault, new DiagFields
                        {
                            Transport = k, Source = "terminal", Trusted = false,
                        });
                    }
                }

                // 整段输出在（状态机+闸门的）锁内喂进去；动作由 injector 处理（写前复查、可取消）。
                injector?.Feed(new ReadOnlySpan<byte>(buffer, 0, count));
            };

            // 定时：窗口到期（没有新输出也要触发）/ 确认“提示后静默”的候选行。（OneShot 不代填 → 不需要定时器）
            System.Threading.Timer? tickTimer = null;
            if (injector is not null)
            {
                tickTimer = new System.Threading.Timer(_ =>
                {
                    try { injector.Tick(); } catch { /* 定时器回调不能抛 */ }
                }, null, 50, 50);
            }

            int exitCode = 0;
            try
            {
                exitCode = runner.Run(baseCommand);
                injector?.Cancel(); // 连接结束：取消还没写出去的任务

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
                    Action = "manual", Reason = "local-error", Source = "process",
                    RetriesUsed = tracker.ExtraUsed, RetriesLimit = policy.MaxExtra,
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
                try { tickTimer?.Dispose(); } catch { }
                try { runner.Dispose(); } catch { }
                Diag.Event(sessionId, attempt, DiagEvent.CleanupDone, new DiagFields
                {
                    Action = "dispose",
                    Pump = (runner.OutputPumpJoined && runner.InputPumpJoined) ? "drained" : "timeout",
                    Source = "process",
                });
            }

            var lifetimeMs = Environment.TickCount64 - attemptStartTick;
            var sinceOutput = (int)(DateTime.Now - lastOutputAt).TotalSeconds;
            // 只有正向证据确认进入过会话（Last login / shell 提示符）才算“本轮确认过”；
            // 注意：这是终端文本证据（trusted=false），不是可信的 TargetConfirmed；而且不再用「历史成功」授权重试。
            bool everConfirmedBefore = everConfirmed;
            if (flow.SessionEntered)
            {
                everConfirmed = true;
                Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved, new DiagFields
                {
                    Source = "terminal", Trusted = false, Reason = "session-entered",
                });
            }
            Log.Info("wtop", $"child exited code={exitCode} sessionEntered={flow.SessionEntered} authRejected={flow.AuthRejected} authRejectedReason={flow.AuthRejectedReason ?? "-"} passwordSent={flow.PasswordSent} otpSent={flow.OtpSent} autoFillAllowed={flow.AutoFillAllowed} session={(int)(lifetimeMs / 60000)}m{(int)(lifetimeMs % 60000 / 1000)}s lastOutput={sinceOutput}s ago");

            var facts = new RetryFacts
            {
                ExitCode = exitCode,
                AutoReconnect = autoReconnect,
                Interactive = interactive,
                SessionEntered = flow.SessionEntered,
                AuthRejected = flow.AuthRejected,
                CredentialTouched = flow.PasswordPromptSeen || flow.PasswordSent || flow.OtpSent,
                ManualInput = runner.UserInputSeen,
                ProfileChanged = ProfileStore.Fingerprint(profile.Name) != fingerprint,
                CleanupOk = runner.OutputPumpJoined && runner.InputPumpJoined,
                LifetimeMs = lifetimeMs,
                EverConfirmed = everConfirmedBefore,
            };
            var outcome = tracker.Decide(facts);

            Diag.Event(sessionId, attempt, DiagEvent.Decision, new DiagFields
            {
                Action = RetryTracker.ActionToken(outcome.Action),
                Reason = outcome.Reason,
                RetriesUsed = outcome.RetriesUsed,
                RetriesLimit = outcome.RetriesLimit,
                Target = profile.Name,
                Source = "process",
            });

            if (outcome.Action != RetryAction.Retry)
            {
                if (flow.AuthRejected)
                {
                    Log.Warn("wtop", $"exit: authentication rejected ({flow.AuthRejectedReason ?? flow.StopReason}) -> stop (code={exitCode})");
                    Console.Write("\r\n[wtop] 认证被拒绝（密码或验证码不对 / 种子过期），已停止自动填充，不再自动重连。请检查密码或密钥。\r\n");
                }
                else if (outcome.Action == RetryAction.Manual)
                {
                    Log.Warn("wtop", $"exit: manual retry needed ({outcome.Reason}) code={exitCode} autoUsed={outcome.RetriesUsed}/{outcome.RetriesLimit}");
                    Console.Write("\r\n[wtop] " + StopManualMessage(outcome, profile.Name) + "\r\n");
                }
                else
                {
                    Log.Info("wtop", $"exit: stop ({outcome.Reason}) code={exitCode}");
                }
                Diag.Event(sessionId, attempt, DiagEvent.SessionEnded, new DiagFields
                {
                    Action = "stop", Reason = outcome.Reason, ExitCode = exitCode, Source = "process",
                });
                Diag.Flush();
                return exitCode;
            }

            int wait = Math.Max(0, outcome.DelayMs);
            Log.Warn("wtop", $"disconnected (code={exitCode}) -> auto retry #{outcome.RetriesUsed + 1} in {wait}ms (limit={outcome.RetriesLimit}; mode={RetryPolicy.Mode})");
            Diag.Event(sessionId, attempt, DiagEvent.RetryScheduled, new DiagFields
            {
                Action = "retry",
                WaitMs = wait,
                RetriesUsed = outcome.RetriesUsed + 1,
                RetriesLimit = outcome.RetriesLimit,
                Source = "process",
            });
            Console.Write($"\r\n[wtop] 连接断开，{Math.Max(1, (int)Math.Round(wait / 1000.0))} 秒后自动重连（第 {outcome.RetriesUsed + 1} 次，上限 {outcome.RetriesLimit}）；按 Ctrl+C 可取消。\r\n");

            // 可取消等待：Ctrl+C → 立刻停；返回 false → 不得再启动下一轮。
            bool proceed; bool cancelled;
            using (var cts = new CancellationTokenSource())
            {
                ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
                Console.CancelKeyPress += handler;
                try { proceed = WaitForRetry(wait, out cancelled, cts.Token); }
                finally { Console.CancelKeyPress -= handler; }
            }
            if (!proceed || cancelled)
            {
                Log.Warn("wtop", "cancelled during retry wait -> stop");
                Diag.Event(sessionId, attempt, DiagEvent.Cancelled, new DiagFields { Action = "cancel", Reason = "user-cancelled", Source = "user" });
                Diag.Event(sessionId, attempt, DiagEvent.SessionEnded, new DiagFields { Action = "stop", Reason = "user-cancelled", Source = "user" });
                Console.Write("\r\n[wtop] 已取消自动重连。\r\n");
                Diag.Flush();
                return 130;
            }

            // 等待后重新核对（docs/02 2.2.4 / 2.2.6）：档案指纹是否变了 / 是否已读不了；变了/不可读 → 转人工，不再启动。
            // 同时重新读一份档案（新尝试不得沿用旧密码/旧种子 —— C04）。
            Profile? fresh = null;
            try { fresh = ProfileStore.Load(profile.Name); } catch { fresh = null; }
            if (fresh is null || ProfileStore.Fingerprint(profile.Name) != fingerprint)
            {
                var changed = new RetryOutcome(RetryAction.Manual, "profile-changed", RetriesUsed: outcome.RetriesUsed, RetriesLimit: outcome.RetriesLimit);
                Log.Warn("wtop", $"exit: profile changed/unreadable while waiting -> manual retry (code={exitCode})");
                Diag.Event(sessionId, attempt, DiagEvent.Decision, new DiagFields
                {
                    Action = "manual", Reason = "profile-changed", RetriesUsed = outcome.RetriesUsed, RetriesLimit = outcome.RetriesLimit,
                    Target = profile.Name, Source = "process",
                });
                Diag.Event(sessionId, attempt, DiagEvent.SessionEnded, new DiagFields
                {
                    Action = "stop", Reason = "profile-changed", ExitCode = exitCode, Source = "process",
                });
                Console.Write("\r\n[wtop] " + StopManualMessage(changed, profile.Name) + "\r\n");
                Diag.Flush();
                return exitCode;
            }
            current = fresh;
            tracker.NoteExtraStart(Environment.TickCount64);
            // 回到循环顶部：新的 PtyRunner 重新进入原始模式，新的 LoginFlow 重新武装检测器，重新登录。
        }
    }

    /// <summary>人工/上限停止时的提示（中文在 locale\zh.json 的 stop.* 键；缺失时回退 key 原文）。</summary>
    internal static string StopManualMessage(RetryOutcome o, string profileName)
    {
        string head = o.Reason switch
        {
            "credentials-unconfirmed" => I18n.T("stop.credentials"),
            "unknown-drop" => I18n.T("stop.unknown"),
            "limit-reached" or "rolling-limit" => I18n.T("stop.limit", o.RetriesUsed, o.RetriesLimit),
            "profile-changed" => I18n.T("stop.profile"),
            "cleanup-incomplete" => I18n.T("stop.cleanup"),
            _ => I18n.T("stop.manual"),
        };
        return head + I18n.T("stop.hint", o.RetriesUsed, o.RetriesLimit, profileName);
    }

    /// <summary>
    /// 可取消的重连等待：Ctrl+C → 立刻停（返回 false）。「取消与等待结束同刻」→ 取消优先（再查一次 token）。
    /// 返回 (proceed, cancelled)：proceed=false 表示被取消、不得再启动下一轮。
    /// </summary>
    internal static bool WaitForRetry(int waitMs, out bool cancelled, CancellationToken token)
    {
        if (waitMs > 0) token.WaitHandle.WaitOne(waitMs);
        cancelled = token.IsCancellationRequested;   // 取消与等待结束同刻 → 取消优先（绝不再启动下一轮）
        return !cancelled;
    }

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
