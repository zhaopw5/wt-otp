using System.Diagnostics;
using System.Text;

namespace Wtop;

public static class Program
{
    /// <summary>GUI 通过 `--session-id` 传进来的会话 ID（一次用户连接一个；缺省由 RunProxied 自己生成）。</summary>
    private static string? _sessionIdOverride;
    private static (int Columns, int Rows)? _workspaceSize;

    public static int Main(string[] argv)
    {
        bool hosted = argv.FirstOrDefault() is WorkspaceProtocol.Verb or WorkspaceProtocol.CheckVerb;
        uint oldPage = OperatingSystem.IsWindows() && !hosted ? Native.GetConsoleOutputCP() : 0;
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        try
        {
            if (argv is [WorkspaceProtocol.EchoVerb]) return PtyProbe.Echo();
            if (hosted)
            {
                if (argv.Length != 5 || !Diag.IsValidSessionId(argv[1]) || !ProfileStore.IsValidName(argv[2])
                    || !int.TryParse(argv[3],out int columns) || !int.TryParse(argv[4],out int rows)
                    || !WorkspaceProtocol.ValidSize(columns,rows)
                    || !Console.IsInputRedirected || !Console.IsOutputRedirected || !Console.IsErrorRedirected)
                    return 2;
                _sessionIdOverride = argv[1];
                WorkspaceJob.BindCurrentWorker();
                _workspaceSize = (columns,rows);
                if (argv[0] == WorkspaceProtocol.CheckVerb)
                    return PtyProbe.Workspace(columns, rows);
                I18n.Load(ConfigStore.Load().Lang);
                return CmdProxy([argv[2]],sshMode: true);
            }
            return Dispatch(argv);
        }
        catch (Exception ex)
        {
            // 我们自己抛的 ArgumentException / InvalidOperationException / FileNotFoundException 是给用户看的文案；
            // 其它异常只输出类别 + 系统错误码（不打印 ex.Message 原文 —— 可能带路径/命令/远端文本）。
            if (hosted)
            {
                string reason = ex is FileNotFoundException ? "client-missing" : "worker-start-failed";
                Console.Error.WriteLine("wtop:" + reason);
                Log.Error("wtop","workspace failed: " + Diag.ErrorSummary(ex));
                Diag.Event(_sessionIdOverride,0,DiagEvent.SessionEnded,new DiagFields {
                    Source = "process", Action = "stop", Reason = reason,
                    ErrorCategory = Diag.ErrorCategoryOf(ex), ErrorCode = Diag.ErrorCodeOf(ex) });
                return 1;
            }
            if (ex is ArgumentException or InvalidOperationException or FileNotFoundException)
            {
                Console.Error.WriteLine($"wtop: {ex.Message}");
            }
            else
            {
                try { Log.Error("wtop", $"unhandled: {Diag.ErrorSummary(ex)}"); } catch { }
                Console.Error.WriteLine($"wtop: internal error ({Diag.ErrorSummary(ex)})");
            }
            return 1;
        }
        finally
        {
            // R3：日志改为后台写盘 → 进程退出前做一次有界 Flush（慢盘最多等到超时，不无限等）。
            try { Log.Flush(1500); } catch { }
            if (hosted) { try { Diag.Flush(500); } catch { } }
            if (oldPage != 0) Native.SetConsoleOutputCP(oldPage);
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
            if (Totp.Base32Decode(normalized).Length == 0)
                throw new ArgumentException(I18n.T("error.needUriOrSecret"));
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
        else if (!string.IsNullOrWhiteSpace(opts.Get("command")) || !string.IsNullOrWhiteSpace(opts.Get("host")))
            parsed = new OtpAuthUri();
        else throw new ArgumentException(I18n.T("error.needUriOrSecret"));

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
            var codeSettings = p.HasAuthenticator ? $"{p.Digits}x{p.Period}s" : "-";
            Console.WriteLine($"  {p.Name,-14} {display,-30} {codeSettings}  {command}{pwMark}");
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
        var opts = _workspaceSize.HasValue ? new Options() : Options.Parse(args);
        if (_workspaceSize.HasValue) opts.Positional.Add(args.Single());
        if (opts.Positional.Count == 0)
            throw new ArgumentException(I18n.T("error.missingName"));

        var name = opts.Positional[0];

        // 单次读取快照（R1）：命令 / 类型 / 重连开关 / 凭据材料必须来自同一版本（不允许“先读版本、再读档案”两次读）。
        if (!ProfileStore.TryReadSnapshot(name, out var snapshot, out var snapErr) || snapshot is null)
            throw new InvalidOperationException(snapErr == ProfileStore.SnapshotError.NotFound
                ? I18n.T("error.profileNotFound", name)
                : I18n.T("error.profileReadFailed", name, snapErr.ToString()));
        var profile = snapshot.Profile;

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

        // R2：命令分类（argv 严格白名单 + 有效配置只读核验）。只认可已验证的有限结构；未知/不确定 → OneShot（不删参数、不猜）。
        CommandDecision decision;
        DesktopRecovery? recovery = null;
        var execCommand = command;
        if (sshMode && opts.Positional.Count == 1 && opts.Rest.Count == 0)
        {
            var spec = SshCommandLine.TryParse(command);
            if (_workspaceSize.HasValue)
            {
                if (!WorkspaceProtocol.IsSsh(spec))
                {
                    Console.Error.WriteLine(WorkspaceProtocol.Refused);
                    Diag.Event(_sessionIdOverride,0,DiagEvent.SessionEnded,new DiagFields {
                        Source = "process", Action = "stop", Reason = "unsupported-command" });
                    return 2;
                }
                string? token = Environment.GetEnvironmentVariable(WorkspaceProtocol.TraceToken);
                Environment.SetEnvironmentVariable(WorkspaceProtocol.TraceToken, null);
                bool recover = profile.DesktopTmuxSession != null ||
                    profile.DesktopReconnect && Environment.GetEnvironmentVariable("WTOP_RECONNECT") != "0";
                if (recover && (token == null || Path.IsPathFullyQualified(spec!.Exe) ||
                    SshClassifier.Classify(spec, null).Kind != CommandKind.InteractiveSsh))
                {
                    Console.Error.WriteLine(WorkspaceProtocol.RecoveryRefused);
                    return 2;
                }
                spec = WorkspaceProtocol.WithKeepAlive(WorkspaceProtocol.Resolve(spec!), profile.DesktopKeepAlive);
                if (recover)
                    recovery = new DesktopRecovery(spec, profile.DesktopTmuxSession, WorkspaceProtocol.TraceFile(token!));
            }
            if (spec is null)
            {
                decision = new CommandDecision { Kind = CommandKind.OneShot, Reason = "unparsable-command" };
            }
            else
            {
                decision = SshClassifier.Classify(spec, null);   // argv 层；cfg=null 时若 argv 通过 → InteractiveSsh / config-unknown
                if (decision.Kind == CommandKind.InteractiveSsh)
                {
                    var probeStarted = Environment.TickCount64;
                    var cfg = SshConfigProbe.TryRead(recovery?.ProbeCommand() ?? spec, out var why);
                    Diag.Event(_sessionIdOverride, 0, DiagEvent.ConfigChecked, new DiagFields {
                        Source = "process", Action = cfg == null ? "failed" : "passed",
                        Reason = cfg == null ? why : null, DurationMs = Environment.TickCount64 - probeStarted });
                    if (recovery?.Validate(cfg) is { } refusal)
                    {
                        Console.Error.WriteLine(refusal);
                        return 2;
                    }
                    decision = SshClassifier.Classify(spec, cfg);   // 有效配置层（ssh -G，只读、3s 超时、失败 → 未知 → 仅手动连接）
                    if (cfg is null)
                        Log.Info("wtop", $"ssh config probe: unknown ({why}) -> manual connect only (no auto-fill / no auto-retry)");
                    else
                        Log.Info("wtop", $"ssh config verified: kind={decision.Kind} route={decision.Route} reason={decision.Reason} autofill={decision.AutoFill} autoretry={decision.AutoRetry}");
                }
                // The desktop must execute the same options it checked with ssh -G.
                execCommand = SshCommandLine.Render(_workspaceSize.HasValue ? spec : SshCommandLine.AugmentKeepAlive(spec));
            }
        }
        else
        {
            decision = new CommandDecision { Kind = CommandKind.OneShot, Reason = sshMode ? "extra-arguments" : "run" };
            execCommand = AugmentKeepAlive(command);   // 非交互一次性命令：保持原字符串路径（仍只对 ssh 命令补保活）
        }

        // R4：临时只能手动恢复——在发起连接前就告诉用户；自动填写认证材料不受影响（WTOP_RECONNECT=0 只停自动重试）。
        if (sshMode && !_workspaceSize.HasValue)
            Console.Write("\r\n[wtop] " + I18n.T("start.manualOnly") + "\r\n");

        return RunProxied(snapshot, execCommand, decision, recovery);
    }

    private static int RunProxied(ProfileStore.ProfileSnapshot snapshot, string commandLine, CommandDecision decision,
        DesktopRecovery? recovery = null)
    {
        var sessionId = _sessionIdOverride ?? Diag.NewSessionId();
        using var sessionScope = Diag.TrackSession(sessionId);   // R3：活动会话登记 + 退出时有界 Flush
        bool fromCaller = _sessionIdOverride is not null;
        var profile = snapshot.Profile;
        var version = snapshot.Version;
        var kind = decision.Kind;
        bool interactive = kind == CommandKind.InteractiveSsh;
        bool autoFill = decision.AutoFill && (profile.HasAuthenticator || !string.IsNullOrEmpty(profile.Password));

        // Do not change the options after the effective configuration check.
        var baseCommand = commandLine;

        // 节点择优：docs/02 起暂停（不再自动选点；档案旧选项保留用于迁移提示；不再写 logs\ssh-node-pick-*.cfg）。
        if (profile.NodeOptimize)
            Log.Info("wtop", "node-pick: paused by policy (docs/02) -> profile option kept for migration hint only");

        bool autoReconnect = (_workspaceSize.HasValue ? recovery != null && profile.DesktopReconnect
                                                     : decision.AutoRetry && profile.AutoReconnect)
                             && Environment.GetEnvironmentVariable("WTOP_RECONNECT") != "0";
        string? policyNote = null;
        var policy = _workspaceSize.HasValue ? new RetryPolicy() : RetryPolicy.FromEnvironment(out policyNote);
        var budget = new RetryBudget(policy, () => Environment.TickCount64);
        if (policyNote is not null)
        {
            Log.Warn("wtop", policyNote);
            Console.Write($"\r\n[wtop] {policyNote}\r\n");
        }

        Diag.Event(sessionId, 0, DiagEvent.Requested, new DiagFields
        {
            Target = profile.Name, Source = "cli", Phase = fromCaller ? "received" : "initiated",
            CommandKind = interactive ? "interactive" : "oneshot", Mode = "conpty", Route = decision.Route, Trusted = false,
        });
        Diag.Event(sessionId, 0, DiagEvent.PlanResolved, new DiagFields
        {
            Target = profile.Name, Source = "process",
            CommandKind = interactive ? "interactive" : "oneshot", Mode = "conpty", Route = decision.Route, Trusted = false,
            Phase = RetryPolicy.Mode, Reason = decision.Reason, Reconnect = autoReconnect,
            Authenticator = profile.HasAuthenticator, SavedPassword = !string.IsNullOrEmpty(profile.Password),
        });
        Log.Info("wtop", $"session={sessionId} start autoReconnect={autoReconnect} maxAuto={policy.MaxExtra} kind={kind} autoFill={autoFill} route={decision.Route} reason={decision.Reason}");

        int attempts = 0;
        RetryReservation? pendingReservation = null;   // 已许可、等待下一轮 OnChildStarted 提交（CommitLaunch）

        while (true)
        {
            attempts++;
            var attempt = attempts;
            var attemptStartMs = Environment.TickCount64;
            long? lastOutputAt = null;
            var terminal = new TerminalEvidence {
                OnTransport = fault => Diag.Event(sessionId, attempt, DiagEvent.TransportFault, new DiagFields {
                    Transport = fault, Source = "terminal", Trusted = false })
            };

            var owner = new SessionOwner(profile.Name, () => Diag.ElapsedMs(sessionId),
                (ev, f, atMs) => Diag.Event(sessionId, attempt, ev, f, atMs));
            long? childExitTick = null;
            bool evidenceEmitted = false;

            Log.Info("wtop", $"session={sessionId} attempt #{attempt} starting");

            var runner = new PtyRunner { WorkspaceSize = _workspaceSize, Restartable = recovery != null && autoReconnect };
            runner.OnChildStarted = () =>
            {
                if (pendingReservation is not null)
                {
                    // 真正创建成功后才记一次额外启动（预约≠启动，R1 复审）。
                    budget.CommitLaunch(pendingReservation, Environment.TickCount64);
                    pendingReservation = null;
                }
                owner.ChildStarted();
                if (_workspaceSize.HasValue)
                {
                    Console.Error.WriteLine(autoFill ? WorkspaceProtocol.Automatic : WorkspaceProtocol.Manual);
                    Console.Error.WriteLine(WorkspaceProtocol.Ready);
                }
            };
            runner.OnChildExitedObserved = (waitOk, exitKnownFlag, code) =>
            {
                childExitTick = Environment.TickCount64;   // RetryFacts 的单调毫秒（与 TickCount64 同源）
                owner.ChildExitObserved(waitOk, exitKnownFlag, code);
            };
            runner.OnOutputEnded = status => owner.OutputEnded(status);
            runner.OnInputEnded = status => owner.InputEnded(status);
            runner.OnPumpJoined = (o, i) => owner.PumpJoined(o, i);
            var flow = new LoginFlow(profile)
            {
                OnNotice = msg => Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved,
                    new DiagFields { Source = "terminal", Reason = msg, Trusted = false }),
            };
            AutoFillInjector? injector = null;
            if (decision.AutoFill)
            {
                var key = profile.HasAuthenticator ? profile.Key : null;
                injector = new AutoFillInjector(
                    flow,
                    profile.Password,
                    key == null ? null : ct => Totp.NowFresh(profile.Digits, profile.Period, profile.Algorithm, key, ct: ct),
                    write: bytes => recovery != null && !recovery.Read().PromptAllowed
                        ? WriteResult.NotStarted : runner.WriteInput(bytes),
                    info: msg => Log.Info("wtop", msg),
                    warn: msg => Log.Warn("wtop", msg),
                    error: msg => Log.Error("wtop", msg),
                    sessionId: sessionId,
                    attempt: attempt);
            }

            runner.OnOutput = (buffer, count) =>
            {
                lastOutputAt = Environment.TickCount64;
                bool firstText = !terminal.Visible;
                terminal.Observe(buffer.AsSpan(0, count));
                if (firstText && terminal.Visible && _workspaceSize.HasValue)
                    Console.Error.WriteLine(WorkspaceProtocol.Visible);
                injector?.Feed(new ReadOnlySpan<byte>(buffer, 0, count));
                // 进入会话的证据在真正看到时（tail 输出也算）记；只作终端线索，trusted=false。
                if (!evidenceEmitted && flow.SessionEntered)
                {
                    evidenceEmitted = true;
                    Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved, new DiagFields
                    {
                        Source = "terminal", Trusted = false, Reason = "session-entered",
                    });
                }
            };

            System.Threading.Timer? tickTimer = null;
            if (injector is not null)
            {
                tickTimer = new System.Threading.Timer(_ =>
                {
                    try
                    {
                        injector.Tick();
                        // Later output still reaches Feed. A completed login needs no timer.
                        if (!flow.StillObservingAuth) tickTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    }
                    catch { }
                }, null, 50, 50);
            }

            int exitCode = 0;
            bool exitKnown = false;
            string? localError = null;
            ClientStatus? client = null;
            CleanupState cleanup = CleanupState.Unknown;
            try
            {
                exitCode = runner.Run(recovery?.Start(attempt > 1) ?? baseCommand);
                exitKnown = runner.ExitCodeKnown;
            }
            catch (Exception ex)
            {
                if (_workspaceSize.HasValue) Console.Error.WriteLine("wtop:worker-start-failed");
                localError = Diag.ErrorCategoryOf(ex);
                Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved, new DiagFields {
                    Source = "process", Action = "failed", ErrorCategory = localError, ErrorCode = Diag.ErrorCodeOf(ex) });
                Log.Error("wtop", $"attempt failed: {Diag.ErrorSummary(ex)}");
            }
            finally
            {
                // R3：正常/异常/取消统一走这里 —— 先封住新写入与定时回调，再回收；回收结果显式记录。
                try { injector?.Cancel(); } catch { }
                try { tickTimer?.Dispose(); } catch { }
                try { runner.Dispose(); } catch (Exception ex) { runner.MarkDisposeFailed(ex); }
                if (runner.OutputPumpJoined) terminal.Finish();
                if (recovery != null)
                {
                    if (exitKnown) client = recovery.Read(terminal.PeerClosed);
                    recovery.Dispose();
                }
                if (pendingReservation is not null)
                {
                    budget.AbortReservation(pendingReservation);
                    pendingReservation = null;
                }
                cleanup = CleanupState.Clean;
                if (localError is not null || runner.DisposeFailed) cleanup = CleanupState.Failed;
                // 输入通道读失败（如 stdin 不是控制台）表示该泵已结束，不算“未确认退出”；输出通道读失败才是通道错误。
                else if (runner.WaitFailed || runner.OutputReadFailed || !runner.OutputPumpJoined || !runner.InputPumpJoined) cleanup = CleanupState.Unknown;
                owner.CleanupDone(cleanup, runner.DisposeFailed);
                owner.Seal();   // 此后不再接受观测回调
            }

            // ---- 汇总本轮事实（R1：来源可信度分开；没有可信来源就一律 Unknown）----
            bool channelFault = runner.OutputReadFailed || runner.Restartable && (runner.InputReadFailed || !runner.InputDrained);
            bool profileChanged = true;
            if (ProfileStore.TryReadSnapshot(profile.Name, out var nowSnap, out _) && nowSnap is not null)
                profileChanged = nowSnap.Version != version;

            if (flow.SessionEntered && !evidenceEmitted)
            {
                evidenceEmitted = true;
                // 终端文本只是观察线索（trusted=false）：不能证明最终目标确认、不能授权重试/稳定时长。
                Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved, new DiagFields { Source = "terminal", Trusted = false, Reason = "session-entered" });
            }
            var lifetimeMs = Environment.TickCount64 - attemptStartMs;
            var lastFault = terminal.LastTransport;
            var hint = runner.OutputPumpJoined ? terminal.Hint : TerminalHint.None;
            if (client != null && client.Hint != TerminalHint.None) hint = client.Hint;
            if (client?.Accepted == true)
                Diag.Event(sessionId, attempt, DiagEvent.TargetConfirmed, new DiagFields { Source = "ssh-diag", Trusted = true });
            if (client?.Fault != null)
                Diag.Event(sessionId, attempt, DiagEvent.TransportFault, new DiagFields {
                    Source = "ssh-diag", Transport = client.Fault, Trusted = true });
            if (exitKnown && exitCode != 0 && _workspaceSize.HasValue)
                Console.Error.WriteLine(WorkspaceProtocol.HintPrefix + hint);
            string last = lastOutputAt is long at ? (Environment.TickCount64 - at) + "ms" : "none";
            Log.Info("wtop", $"session={sessionId} child exited code={exitCode} exitKnown={exitKnown} sessionEntered={flow.SessionEntered} authRejected={flow.AuthRejected} sessionMs={lifetimeMs} lastOutputAgo={last} cleanup={cleanup}");
            Log.Info("wtop", $"session={sessionId} terminalBytes={terminal.Bytes} visibleText={terminal.Visible} terminalHint={hint} inputJoined={runner.InputPumpJoined} outputJoined={runner.OutputPumpJoined} inputFault={runner.InputReadFailed} outputFault={runner.OutputReadFailed}");
            Diag.Event(sessionId, attempt, DiagEvent.EvidenceObserved, new DiagFields {
                Source = "terminal", Phase = "terminal-summary", Reason = hint.ToString(), Trusted = false,
                DurationMs = lifetimeMs, Bytes = terminal.Bytes, Visible = terminal.Visible,
                LastOutputAgoMs = lastOutputAt is long when ? Environment.TickCount64 - when : null,
                AuthRejected = flow.AuthRejected, SessionEntered = flow.SessionEntered });

            var facts = new RetryFacts
            {
                ExitCodeKnown = exitKnown,
                ExitCode = exitCode,
                Cleanup = cleanup,
                CleanupDetail = localError ?? (runner.DisposeFailed ? "dispose" : null),
                WaitFailed = runner.WaitFailed,
                ChannelFault = channelFault,
                Target = client?.Accepted == true ? TargetEvidence.Trusted :
                    flow.SessionEntered ? TargetEvidence.TerminalOnly : TargetEvidence.Unknown,
                TargetConfirmedAtMs = client?.Accepted == true ? childExitTick - Math.Min(lifetimeMs, client.OnlineMs) : null,
                DisconnectAtMs = exitKnown ? childExitTick : null,
                TransportFault = client?.Fault ?? lastFault,
                FaultTrust = client?.Fault != null ? FaultTrust.Trusted :
                    lastFault is not null ? FaultTrust.TerminalOnly : FaultTrust.None,
                AuthRejected = flow.AuthRejected || client?.Hint == TerminalHint.Authentication,
                AuthOutcomeUnknown = recovery != null && client?.Accepted != true && (flow.PasswordSent || flow.OtpSent),
                CredentialTouched = flow.PasswordPromptSeen || flow.OtpPromptSeen || flow.PasswordSent || flow.OtpSent,
                ManualInput = runner.UserInputSeen,
                CommandKind = kind,
                AutoReconnect = autoReconnect,
                ProfileChanged = profileChanged,
                Cancelled = false,
            };
            var outcome = budget.Decide(facts);
            owner.Decide(outcome);   // 唯一最终决策（每 attempt 最多一条）

            if (outcome.Action != RetryAction.Retry)
            {
                if (recovery != null)
                {
                    if (outcome.Reason is "limit-reached" or "rolling-limit") Console.Error.WriteLine(WorkspaceProtocol.Limit);
                    if (outcome.Reason == "profile-changed") Console.Error.WriteLine(WorkspaceProtocol.Changed);
                    Log.Info("wtop", $"exit: stop ({outcome.Reason}) code={exitCode} retries={budget.ExtraLaunched}");
                }
                else if (flow.AuthRejected)
                {
                    Log.Warn("wtop", $"exit: authentication rejected -> stop (code={exitCode})");
                    Console.Write("\r\n[wtop] " + I18n.T("stop.auth") + "\r\n");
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
                owner.Ended(outcome.Reason, exitKnown, exitCode, "stop", "process");
                Diag.Flush();
                return exitKnown ? exitCode : 1;   // 退出码未知 → 本地错误码 1，不按 0/255 处理
            }

            // ---- 预约（不是启动）----
            var res = budget.TryReserve(Environment.TickCount64, out var denyReason);
            if (res is null)
            {
                var denied = new RetryOutcome(RetryAction.Manual, denyReason == "rolling-limit" ? "rolling-limit" : "limit-reached",
                    RetriesUsed: budget.ExtraLaunched, RetriesLimit: policy.MaxExtra,
                    RollingUsed: budget.RollingUsed(Environment.TickCount64), RollingMax: policy.RollingMaxExtra,
                    RollingWindowSec: (int)(policy.RollingWindowMs / 1000));
                Log.Warn("wtop", $"exit: cannot reserve retry ({denyReason})");
                owner.Ended(denied.Reason, exitKnown, exitCode, "stop", "process");
                if (recovery == null) Console.Write("\r\n[wtop] " + StopManualMessage(denied, profile.Name) + "\r\n");
                else Console.Error.WriteLine(WorkspaceProtocol.Limit);
                Diag.Flush();
                return exitCode;
            }

            int wait = Math.Max(0, outcome.DelayMs);
            Log.Warn("wtop", $"disconnected (code={exitCode}) -> auto retry reserved #{res.Id} in {wait}ms (limit={outcome.RetriesLimit}; mode={RetryPolicy.Mode})");
            Diag.Event(sessionId, attempt, DiagEvent.RetryScheduled, new DiagFields
            {
                Action = "retry",
                WaitMs = wait,
                RetriesUsed = budget.ExtraLaunched,
                RetriesLimit = outcome.RetriesLimit,
                RequestId = "res-" + res.Id,
                Source = "process",
            });
            bool proceed; bool cancelledWait;
            if (recovery != null)
            {
                Console.Error.WriteLine($"{WorkspaceProtocol.RetryPrefix}{wait}:{budget.ExtraLaunched + 1}:{outcome.RetriesLimit}");
                // The parent supplies the latest dimensions after the delay. EOF
                // (parent closed) or any stale input cancels the reservation.
                using var pipe = Console.OpenStandardInput();
                try
                {
                    var frame = WorkspaceProtocol.Read(pipe);
                    proceed = frame.Data == null;
                    if (proceed) _workspaceSize = (frame.Columns, frame.Rows);
                }
                catch (IOException) { proceed = false; }
                cancelledWait = !proceed;
            }
            else
            using (var cts = new CancellationTokenSource())
            {
                Console.Write("\r\n[wtop] " + I18n.T("retry.wait", Math.Max(1, (int)Math.Round(wait / 1000.0)),
                    budget.ExtraLaunched + 1, outcome.RetriesLimit) + "\r\n");
                ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
                Console.CancelKeyPress += handler;
                try { proceed = WaitForRetry(wait, out cancelledWait, cts.Token); }
                finally { Console.CancelKeyPress -= handler; }
            }
            if (!proceed || cancelledWait)
            {
                budget.Cancel();                       // 取消优先：之后 TryConsume 必失败
                budget.AbortReservation(res);
                Log.Warn("wtop", "cancelled during retry wait -> stop");
                owner.Cancelled("user-cancelled", "user");
                owner.RetryCancelled("user-cancelled", "res-" + res.Id, "user");
                owner.Ended("user-cancelled", false, 0, "stop", "user");
                if (recovery == null) Console.Write("\r\n[wtop] " + I18n.T("retry.cancelled") + "\r\n");
                Diag.Flush();
                return 130;
            }

            // 等待后重读快照：版本必须与本轮计划一致（不一致/删除/读不了 → 转人工，不混用旧命令与新档案）。
            ProfileStore.ProfileSnapshot? afterSnap = null;
            if (!ProfileStore.TryReadSnapshot(profile.Name, out afterSnap, out _) || afterSnap is null || afterSnap.Version != version
                || recovery != null && recovery.Validate(SshConfigProbe.TryRead(recovery.ProbeCommand(), out _)) != null)
            {
                budget.AbortReservation(res);
                var changed = new RetryOutcome(RetryAction.Manual, "profile-changed", RetriesUsed: budget.ExtraLaunched, RetriesLimit: policy.MaxExtra);
                Log.Warn("wtop", "exit: profile changed/unreadable while waiting -> manual retry");
                owner.RetryCancelled("profile-changed", "res-" + res.Id, "process");
                owner.Ended("profile-changed", exitKnown, exitCode, "stop", "process");
                if (recovery == null) Console.Write("\r\n[wtop] " + StopManualMessage(changed, profile.Name) + "\r\n");
                else Console.Error.WriteLine(WorkspaceProtocol.Changed);
                Diag.Flush();
                return exitCode;
            }

            // 最终许可：锁内复查 —— 仍是当前轮唯一预约、未取消、未消费（取消与到期同刻 → 取消优先）。
            if (!budget.TryConsume(res, Environment.TickCount64))
            {
                budget.AbortReservation(res);
                Log.Warn("wtop", "exit: retry reservation no longer valid -> stop");
                owner.RetryCancelled("reservation-invalid", "res-" + res.Id, "process");
                owner.Ended("user-cancelled", false, 0, "stop", "user");
                Diag.Flush();
                return 130;
            }

            pendingReservation = res;
            profile = afterSnap.Profile;   // 同一版本 → 同一份档案
            // 回到循环顶部：新的 PtyRunner 重新进入原始模式，新的 LoginFlow 重新武装检测器，重新登录。
        }
    }

    /// <summary>人工/上限停止时的提示（文案在 locale\zh.json / en.json 的 stop.* 键）。</summary>
    internal static string StopManualMessage(RetryOutcome o, string profileName)
    {
        string head = o.Reason switch
        {
            "cleanup-failed" => I18n.T("stop.cleanupFailed"),
            "cleanup-unconfirmed" => I18n.T("stop.cleanupUnconfirmed"),
            "local-error" => I18n.T("stop.localError", o.Detail ?? "local"),
            "terminal-evidence-only" => I18n.T("stop.terminalOnly"),
            "target-unconfirmed" => I18n.T("stop.targetUnconfirmed"),
            "cause-unconfirmed" => I18n.T("stop.causeUnconfirmed"),
            "unknown-cause" => I18n.T("stop.unknownCause"),
            "unknown-drop" => I18n.T("stop.unknownDrop"),
            "auth-outcome-unknown" => I18n.T("stop.authUnknown"),
            "credentials-unconfirmed" => I18n.T("stop.credentials"),
            "profile-changed" => I18n.T("stop.profile"),
            "limit-reached" => I18n.T("stop.limit", o.RetriesUsed, o.RetriesLimit),
            "rolling-limit" => I18n.T("stop.rolling", o.RollingUsed, o.RollingMax, o.RollingWindowSec),
            _ => I18n.T("stop.manual"),
        };
        // 滚动上限：只显示滚动计数与时间窗（不能出现「已用 0/5 却已达上限」）；其它原因附连续已用数。
        if (o.Reason == "rolling-limit") return head + I18n.T("stop.retryHint", profileName);
        return head + I18n.T("stop.hint", o.RetriesUsed, o.RetriesLimit, profileName);
    }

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
