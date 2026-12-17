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
        var args = argv.ToList();

        // 全局 --lang 先摘掉，剩下的都当业务参数
        string? langOverride = null;
        for (int i = args.Count - 1; i >= 0; i--)
        {
            if (args[i] is "--lang" or "-l")
            {
                if (i + 1 < args.Count)
                {
                    langOverride = args[i + 1];
                    args.RemoveAt(i + 1);
                }
                args.RemoveAt(i);
            }
        }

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

        if (parsed.Type != "totp")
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
        bool secondFactorAgain = false;
        bool everHealthy = false;

        while (true)
        {
            // 下面这些状态每场连接独立：重连后检测器要重新武装，才能再自动填密码/验证码。
            var attemptStart = DateTime.Now;
            var lastOutputAt = attemptStart;
            bool authDone = false;
            bool passwordInjected = false;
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
                    attemptCommand = nodePicker.BuildCommand(baseCommand, pick);
                    nodeTag = $" node={pick.Ip}";
                }
            }
            Log.Info("wtop", $"profile={profile.Name} attempt #{reconnectCount + 1} starting{nodeTag}");

            using var runner = new PtyRunner();
            var otpDetector = new PromptDetector(profile.Patterns);

            // 只有存了密码才启用密码自动填充；两套检测器各自独立，互不抢触发。
            var password = profile.Password;
            PromptDetector? passwordDetector = null;
            if (!string.IsNullOrEmpty(password))
            {
                passwordDetector = new PromptDetector(
                    profile.PasswordPatterns.Count > 0 ? profile.PasswordPatterns : PromptDetector.DefaultPasswordPatterns)
                {
                    // 密码提示可能连续出现（输错重试），冷却时间比验证码短。
                    CooldownMs = 1500,
                };
            }

            // 注入策略（防止把敏感信息打进 shell 命令行）：
            //   · 密码每场只自动填一次；填错时 ssh 会重试，后续提示交还给用户手动输入。
            //   · 验证码是登录的最后一步，注入后本场不再做任何匹配（后面已经是 shell 了，
            //     MOTD / 命令输出里出现 "password:"、"2FA" 之类的普通文字不能触发注入）。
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

                if (authDone)
                {
                    // 填过验证码之后又出现 “2nd factor / two-factor” 提示 → 多半是种子过期/验证码被拒。
                    if (!secondFactorAgain)
                    {
                        if (chunkText.Contains("2nd factor", StringComparison.OrdinalIgnoreCase)
                            || chunkText.Contains("two-factor", StringComparison.OrdinalIgnoreCase)
                            || chunkText.Contains("two factor", StringComparison.OrdinalIgnoreCase))
                        {
                            secondFactorAgain = true;
                            Log.Warn("wtop", "2nd factor prompt appeared again after OTP injection -> code likely rejected (seed outdated?)");
                        }
                    }
                    return;
                }

                var chunk = buffer.AsSpan(0, count);

                bool wantPassword = passwordDetector?.Feed(chunk) ?? false;
                bool wantOtp = otpDetector.Feed(chunk);

                if (wantPassword)
                {
                    var pwdPattern = passwordDetector?.LastMatchedPattern;
                    passwordDetector = null; // 只自动填一次
                    passwordInjected = true;
                    // 注意：密码不写进调试日志。
                    PtyRunner.Debug("password prompt detected -> injecting");
                    Log.Info("wtop", $"password prompt detected (pattern={pwdPattern}) -> injecting");
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            runner.WriteInput(Encoding.UTF8.GetBytes(password + "\r"));
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine("[wtop] " + ex.Message);
                            Log.Error("wtop", $"password inject failed: {ex.Message}");
                        }
                    });
                }

                if (wantOtp)
                {
                    authDone = true; // 登录流程结束，后续输出不再匹配
                    delaySeconds = 1; // 这一场登录成功，重连退避清零
                    PtyRunner.Debug($"otp prompt detected ({otpDetector.LastMatchedPattern}) -> injecting");
                    Log.Info("wtop", $"otp prompt detected (pattern={otpDetector.LastMatchedPattern}) -> injecting otp (secret={Log.Mask(profile.Secret)})");

                    // 放到后台线程算：如果要等下一个时间窗，绝不能卡住输出转发。
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            var code = Totp.NowFresh(profile.Digits, profile.Period, profile.Algorithm, key);
                            runner.WriteInput(Encoding.ASCII.GetBytes(code + "\r"));
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine("[wtop] " + ex.Message);
                            Log.Error("wtop", $"otp inject failed: {ex.Message}");
                        }
                    });
                }
            };

            int exitCode = runner.Run(attemptCommand);
            PtyRunner.Debug($"child exited code={exitCode}");
            var lifetime = DateTime.Now - attemptStart;
            var sinceOutput = (int)(DateTime.Now - lastOutputAt).TotalSeconds;
            if (authDone || passwordInjected) everHealthy = true;
            Log.Info("wtop", $"child exited code={exitCode} authDone={authDone} passwordInjected={passwordInjected} session={(int)lifetime.TotalMinutes}m{lifetime.Seconds}s lastOutput={sinceOutput}s ago everHealthy={everHealthy}");

            // “掉线”的判定：本场登录过，或这一场之前曾经登录成功（重连尝试中途网络还没恢复时，
            // 这一场不会出现密码/验证码提示，但会话已经断过一次了——要继续重试，不能一次失败就放弃）。
            bool dropped = exitCode == 255 && (authDone || passwordInjected || everHealthy);
            // 节点优化时：还没成功登录过、且这次连密码/验证码提示都没见到（多半是选中的节点连不上）→ 换下一个节点再试（最多 3 次）。
            bool nodeAttemptFailure = exitCode == 255 && !authDone && !passwordInjected;
            bool initialNodeRetry = nodePicker is not null && nodeAttemptFailure && !everHealthy && reconnectCount < 3;

            if (dropped)
            {
                if (!autoReconnect)
                {
                    Log.Info("wtop", $"exit: autoReconnect disabled (code={exitCode})");
                    return exitCode;
                }
                if (maxReconnect > 0 && reconnectCount >= maxReconnect)
                {
                    Log.Warn("wtop", $"reconnect limit reached (max={maxReconnect}) -> exit {exitCode}");
                    return exitCode;
                }
            }
            else if (initialNodeRetry)
            {
                Log.Warn("wtop", $"node-pick: attempt failed before any prompt (code={exitCode}) -> try another node");
            }
            else
            {
                Log.Info("wtop", $"exit: not reconnecting (code={exitCode} autoReconnect={autoReconnect} dropped={dropped} authDone={authDone} passwordInjected={passwordInjected})");
                return exitCode;
            }

            reconnectCount++;
            int wait = Math.Clamp(delaySeconds, 1, 30);
            delaySeconds = Math.Min(delaySeconds * 2, 30);
            if (initialNodeRetry) wait = 1;
            Log.Warn("wtop", $"disconnected (code={exitCode}) authDone={authDone} passwordInjected={passwordInjected} everHealthy={everHealthy} -> reconnect #{reconnectCount} in {wait}s (max={maxReconnect})" + (initialNodeRetry ? " [node switch]" : ""));

            // 断线时在后台探一下网络（不挡重连）：区分「本机外网不通」还是「只有 CERN 不通」。
            _ = Task.Run(() => Log.Warn("wtop", "probe at disconnect: " + ProbeOnDisconnect()));

            Console.Write($"\r\n[wtop] 连接断开，{wait} 秒后自动重连（第 {reconnectCount} 次）；按 Ctrl+C 可取消。\r\n");
            Thread.Sleep(wait * 1000);
            // 回到循环顶部：新的 PtyRunner 重新进入原始模式，检测器重新武装，重新登录。
        }
    }

    /// <summary>给 ssh 命令补上保活参数；不是 ssh 命令、或用户已显式设置 ServerAliveInterval 时原样返回。</summary>
    internal static string AugmentKeepAlive(string command)
    {
        var trimmed = command.TrimStart();
        if (trimmed.Length <= 4 || !trimmed.StartsWith("ssh ", StringComparison.OrdinalIgnoreCase))
            return command;
        if (trimmed.IndexOf("ServerAliveInterval", StringComparison.OrdinalIgnoreCase) >= 0)
            return command;

        var rest = trimmed.Substring(3).TrimStart();
        return "ssh -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o TCPKeepAlive=yes -o ConnectTimeout=60 " + rest;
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
