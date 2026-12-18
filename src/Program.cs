using System.Diagnostics;
using System.Text;

namespace Wtop;

public static class Program
{
    public static int Main(string[] argv)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 无控制台时忽略 */ }

        try
        {
            return Dispatch(argv);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"wtop: {ex.Message}");
            return 1;
        }
    }

    private static int Dispatch(string[] argv)
    {
        var args = StripGlobalOptions(argv.ToList(), out var langOverride);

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
                Log.Warn("wtop", $"node-pick: 不适用（{nodeWhy}）-> 用默认 ssh");
            else
                Log.Info("wtop", $"node-pick: enabled target={nodePicker.TargetHostName} jump={nodePicker.JumpAlias ?? "-"} override={nodePicker.OverridePattern} first=最快节点 reconnect=换节点");
        }

        // 防断连 2/2：ssh 因连接丢失退出（exit 255）时自动重连，密码/验证码照旧自动填。
        // 只有这一场确实完成过登录（填过密码或验证码）才重连，避免把"密码输错 / Ctrl+C"当成掉线。
        bool autoReconnect = profile.AutoReconnect
                             && Environment.GetEnvironmentVariable("WTOP_RECONNECT") != "0";
        int maxReconnect = 0;
        if (int.TryParse(Environment.GetEnvironmentVariable("WTOP_RECONNECT_MAX"), out var mr) && mr >= 0)
            maxReconnect = mr;

        PtyRunner.Debug($"command: {baseCommand}  autoReconnect={autoReconnect} maxReconnect={maxReconnect}");
        Log.Info("wtop", $"profile={profile.Name} run: cmd=[{baseCommand}] autoReconnect={autoReconnect} maxReconnect={maxReconnect} nodeOptimize={nodeOptimize} digits={profile.Digits} period={profile.Period} algo={profile.Algorithm} havePassword={(string.IsNullOrEmpty(profile.Password) ? 0 : 1)} secret={Log.Mask(profile.Secret)}");

        int reconnectCount = 0;
        int delaySeconds = 1;
        bool everHealthy = false;

        while (true)
        {
            // 下面这些状态每场连接独立：重连后 LoginFlow 重新建一个，检测器重新武装，才能再自动填密码/验证码。
            var attemptStart = DateTime.Now;
            var lastOutputAt = attemptStart;
            var sshCarry = "";
            var seenSshLines = new HashSet<string>();

            // 节点优化：每次尝试前重新解析候选、并行探测（TCP+SSH banner），首次选最快、重连避开上次用的节点。
            string attemptCommand = baseCommand;
            string nodeTag = "";
            if (nodePicker is not null)
            {
                var pick = nodePicker.PickNext();
                if (pick is not null)
                {
                    attemptCommand = nodePicker.BuildCommand(baseCommand);
                    nodeTag = $" node={pick.Ip}";
                }
            }
            Log.Info("wtop", $"profile={profile.Name} attempt #{reconnectCount + 1} starting{nodeTag}");

            using var runner = new PtyRunner();
            var flow = new LoginFlow(profile);
            var gate = new InjectionGate(); // 自动填充的“检查+写入”原子闸门（取消未完成的任务，防竞态）
            var password = profile.Password ?? "";

            // 处理状态机产出的动作：密码/验证码各只发一次；停止即取消未写出的任务。
            void HandleSteps(List<LoginFlow.Step> steps)
            {
                foreach (var step in steps)
                {
                    if (step == LoginFlow.Step.SendPassword)
                    {
                        // 注意：密码不写进调试日志。
                        PtyRunner.Debug($"password prompt detected ({flow.LastMatchedPattern}) -> injecting");
                        Log.Info("wtop", $"password prompt detected (pattern={flow.LastMatchedPattern}) -> injecting");
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                // 锁内复查状态后才写：状态机若已停（会话/被拒/超时/连接结束）就不写。
                                if (gate.TryWrite(flow, () => runner.WriteInput(Encoding.UTF8.GetBytes(password + "\r"))))
                                    Log.Info("wtop", "password injected");
                                else
                                    Log.Info("wtop", "password inject skipped: auto-fill stopped/cancelled before write");
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine("[wtop] " + ex.Message);
                                Log.Error("wtop", $"password inject failed: {ex.Message}");
                            }
                        });
                    }
                    else if (step == LoginFlow.Step.SendOtp)
                    {
                        PtyRunner.Debug($"otp prompt detected ({flow.LastMatchedPattern}) -> injecting");
                        Log.Info("wtop", $"otp prompt detected (pattern={flow.LastMatchedPattern}) -> injecting otp (secret={Log.Mask(profile.Secret)})");

                        // 放到后台线程算：如果要等下一个时间窗，绝不能卡住输出转发。
                        // 等待期间随时可能被取消（用户手动输了验证码并登录成功 / 被拒 / 超时 / 连接结束）——
                        // 取消后绝不能把验证码写进已经登录的终端。
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                var code = Totp.NowFresh(profile.Digits, profile.Period, profile.Algorithm, key, ct: gate.Token);
                                if (gate.TryWrite(flow, () => runner.WriteInput(Encoding.ASCII.GetBytes(code + "\r"))))
                                    Log.Info("wtop", "otp injected");
                                else
                                    Log.Info("wtop", "otp inject skipped: auto-fill stopped/cancelled before write");
                            }
                            catch (OperationCanceledException)
                            {
                                Log.Info("wtop", "otp inject cancelled (auto-fill stopped before write)");
                            }
                            catch (Exception ex)
                            {
                                Console.Error.WriteLine("[wtop] " + ex.Message);
                                Log.Error("wtop", $"otp inject failed: {ex.Message}");
                            }
                        });
                    }
                    else if (step == LoginFlow.Step.Stop)
                    {
                        gate.Cancel(); // 取消还没写出去的注入任务
                        if (flow.AuthRejected)
                            Log.Warn("wtop", $"auto-fill stopped: {flow.StopReason} -> 不再自动重连");
                        else if (flow.SessionEntered)
                            Log.Info("wtop", $"session entered ({flow.StopReason}) -> auto-fill disabled");
                        else
                            Log.Warn("wtop", $"auto-fill stopped: {flow.StopReason}");
                    }
                }
            }

            // 提示识别与自动填充的状态机都在 LoginFlow 里（见 LoginFlow.cs）：
            //   · 按“整行”统一分类（跨块拼行，同一行只判定一次）：同一行同时命中密码+验证码 → 歧义 → 谁都不填；
            //   · 提示 = 冒号/问号结尾、命中关键词、且后面静默 ≥150ms（定时器 Tick 确认；文档里的 “password: xxx” 不算）；
            //   · 只有正向证据（Last login / shell 提示符）才算 SessionEntered；超时只停填充，不算登录成功；
            //   · 自动填充有硬窗口（60s，先于一切匹配检查）——不依赖样式识别；认证被拒 → AuthRejected → 不自动重连；
            //   · 注入任务可被取消：状态机一停（会话/被拒/超时/退出）就 Cancel，真正写入前在锁内复查状态。
            runner.OnLog = msg => Console.Error.WriteLine("[wtop] " + msg);
            runner.OnOutput = (buffer, count) =>
            {
                lastOutputAt = DateTime.Now;
                // 把 ssh 自己的报错行（Connection reset / timed out / client_loop / Connection closed 等）
                // 记进日志，事后能判断掉线是“被重置”还是“超时无响应”。
                var chunkText = Encoding.UTF8.GetString(buffer, 0, count);
                var lines = (sshCarry + chunkText).Split('\n');
                sshCarry = lines[^1].Length <= 300 ? lines[^1] : "";
                for (int li = 0; li < lines.Length - 1; li++)
                {
                    var line = CleanLine(lines[li]);
                    if (line.Length == 0 || line.Length > 300) continue;
                    if (IsSshErrorLine(line) && seenSshLines.Add(line))
                    {
                        Log.Warn("wtop", $"ssh: {line}");
                        if (line.Contains("banner exchange", StringComparison.OrdinalIgnoreCase) && seenSshLines.Add("__banner_hint"))
                            Log.Warn("wtop", "hint: \"banner exchange\" 超时常见于 ProxyJump 场景——顶层 ssh 的 ConnectTimeout 把跳板机(lxplus)的认证时间也算在内；现 ConnectTimeout=60");
                    }
                }

                // 整段输出在锁内喂状态机；可能一次产生多个动作（例：拼行后同时出现密码提示与验证码提示）。
                HandleSteps(gate.Feed(flow, new ReadOnlySpan<byte>(buffer, 0, count)));
            };

            // 定时确认“提示后静默”的候选行（提示 = 冒号/问号结尾 + 命中关键词 + 后面 ssh 在等你输入）。
            using var tickTimer = new System.Threading.Timer(_ =>
            {
                try { HandleSteps(gate.Tick(flow)); } catch { /* 定时器回调不能抛 */ }
            }, null, 50, 50);
            int exitCode = runner.Run(attemptCommand);
            gate.Cancel(); // 连接结束：取消还没写出去的任务
            PtyRunner.Debug($"child exited code={exitCode}");
            var lifetime = DateTime.Now - attemptStart;
            var sinceOutput = (int)(DateTime.Now - lastOutputAt).TotalSeconds;
            // 只有正向证据确认进入过会话（Last login / shell 提示符）才算 everHealthy；
            // “发了密码/验证码”和“超时”都不算登录成功。
            if (flow.SessionEntered)
            {
                everHealthy = true;
                delaySeconds = 1; // 这一场真登录成功了，重连退避清零
            }
            Log.Info("wtop", $"child exited code={exitCode} sessionEntered={flow.SessionEntered} authRejected={flow.AuthRejected} passwordSent={flow.PasswordSent} otpSent={flow.OtpSent} session={(int)lifetime.TotalMinutes}m{lifetime.Seconds}s lastOutput={sinceOutput}s ago everHealthy={everHealthy} stop={flow.StopReason ?? "-"}");

            var decision = DecideAfterExit(exitCode, autoReconnect, reconnectCount, maxReconnect,
                flow.SessionEntered, flow.AuthRejected, everHealthy, flow.PasswordSent, flow.OtpSent, nodePicker is not null);

            if (decision == ExitDecision.Exit)
            {
                if (flow.AuthRejected)
                {
                    Log.Warn("wtop", $"exit: authentication rejected ({flow.StopReason}) -> no auto-reconnect (code={exitCode})");
                    Console.Write("\r\n[wtop] 认证被拒绝（密码或验证码不对 / 种子过期），已停止自动填充，不再自动重连。请检查密码或密钥。\r\n");
                }
                else
                {
                    Log.Info("wtop", $"exit: not reconnecting (code={exitCode} autoReconnect={autoReconnect} sessionEntered={flow.SessionEntered} authRejected={flow.AuthRejected} passwordSent={flow.PasswordSent} otpSent={flow.OtpSent} everHealthy={everHealthy})");
                }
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
            Log.Warn("wtop", $"disconnected (code={exitCode}) sessionEntered={flow.SessionEntered} authRejected={flow.AuthRejected} everHealthy={everHealthy} -> reconnect #{reconnectCount} in {wait}s (max={maxReconnect})" + (nodeRetry ? " [node switch]" : ""));

            // 断线时在后台探一下网络（不挡重连）：区分「本机外网不通」还是「只有 CERN 不通」。
            _ = Task.Run(() => Log.Warn("wtop", "probe at disconnect: " + ProbeOnDisconnect()));

            Console.Write($"\r\n[wtop] 连接断开，{wait} 秒后自动重连（第 {reconnectCount} 次）；按 Ctrl+C 可取消。\r\n");
            Thread.Sleep(wait * 1000);
            // 回到循环顶部：新的 PtyRunner 重新进入原始模式，新的 LoginFlow 重新武装检测器，重新登录。
        }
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

    private static readonly string[] SshErrorMarkers =
    {
        "client_loop", "ssh_dispatch_run_fatal", "Connection reset", "Connection timed out",
        "Connection closed", "Connection to ", "Timeout, server", "not responding",
        "Broken pipe", "Connection refused", "Network is unreachable", "No route to host",
        "Operation timed out", "Killed by signal",
    };

    private static bool IsSshErrorLine(string line)
    {
        foreach (var m in SshErrorMarkers)
            if (line.Contains(m, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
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

    /// <summary>断线时快速探测：CERN lxplus:22 与外网对照（www.baidu.com:80），区分「外网断了」还是「只有 CERN 不通」。</summary>
    private static string ProbeOnDisconnect()
    {
        var parts = new List<string>
        {
            "lxplus.cern.ch:22=" + TcpProbe("lxplus.cern.ch", 22),
            "www.baidu.com:80=" + TcpProbe("www.baidu.com", 80),
        };
        return string.Join(" ", parts);
    }

    private static string TcpProbe(string host, int port)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            var task = c.ConnectAsync(host, port);
            if (!task.Wait(5000)) return "timeout(5s)";
            return c.Connected ? "ok" : "fail";
        }
        catch (Exception ex)
        {
            return "err(" + (ex.InnerException?.Message ?? ex.Message) + ")";
        }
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
