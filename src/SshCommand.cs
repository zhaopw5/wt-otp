using System.Diagnostics;
using System.Text;

namespace Wtop;

/// <summary>解析后的 ssh 命令：可执行文件 token + 参数数组（R2；不再用“字符串拼接+子串判断”）。</summary>
public sealed class SshCommandSpec
{
    public string Exe { get; init; } = "";
    public List<string> Args { get; init; } = new();
}

/// <summary>
/// 命令分类结果（R2：把「命令类型 / 是否允许自动填充 / 是否允许自动重试」分开记录）。
/// AutoFill/AutoRetry 只是“资格候选”：真正发送/重试还要过 R1 的证据判定与 06 的认证请求状态。
/// </summary>
public sealed class CommandDecision
{
    public CommandKind Kind { get; init; } = CommandKind.OneShot;
    public bool AutoFill { get; init; }
    public bool AutoRetry { get; init; }
    public string Reason { get; init; } = "";
    public string Route { get; init; } = "unknown";   // direct | jump | proxy-command | unknown
}

/// <summary>ssh -G 的有效配置里与分类有关的那几个字段（只读、无网络）。</summary>
public sealed class SshEffectiveConfig
{
    public string? RemoteCommand { get; init; }
    public string? SessionType { get; init; }
    public string? RequestTty { get; init; }
    public string? ForwardX11 { get; init; }
    public string? ForwardX11Trusted { get; init; }
    public string? ProxyJump { get; init; }
    public string? ProxyCommand { get; init; }
    public string? GatewayPorts { get; init; }
    public string? BatchMode { get; init; }
    internal string? HostName { get; init; }
    internal bool RecoverySafe { get; init; }
    internal bool HasDynamicForward { get; init; }
    internal string? ConfigText { get; init; }
    public int Fields { get; init; }

    /// <summary>
    /// 解析 ssh -G 的 stdout（"key value" 行）。真实 OpenSSH 会输出多个 identityfile 等无关重复键 —— 这些忽略；
    /// 只有与分类有关的字段重复且取值不同才有歧义 → 返回 null = 未知（不猜）。
    /// </summary>
    public static SshEffectiveConfig? TryParse(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        var relevant = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "remotecommand", "sessiontype", "requesttty", "forwardx11", "forwardx11trusted", "proxyjump", "proxycommand", "gatewayports", "batchmode",
            "hostname", "user", "port", "controlmaster", "permitlocalcommand", "tunnel", "forkafterauthentication",
        };
        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int count = 0;
        bool unsafeForward = false;
        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            int sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            var key = line[..sp];
            var val = line[(sp + 1)..].Trim();
            if (key.Equals("dynamicforward", StringComparison.OrdinalIgnoreCase) && !SshClassifier.LocalDynamicForward(val))
                unsafeForward = true;
            if (seen.TryGetValue(key, out var old))
            {
                // 无关键的重复（真实 ssh -G 的 identityfile 等）忽略；分类相关键重复且不同 → 有歧义，当未知
                if (relevant.Contains(key) && !string.Equals(old, val, StringComparison.Ordinal)) return null;
                continue;
            }
            seen[key] = val;
            count++;
        }
        if (count == 0) return null;
        string? G(string k) => seen.TryGetValue(k, out var v) ? v : null;
        bool Off(string key) => G(key) is "no" or "false" or "none";
        return new SshEffectiveConfig
        {
            HostName = G("hostname"),
            ConfigText = stdout,
            HasDynamicForward = seen.ContainsKey("dynamicforward"),
            RecoverySafe = !string.IsNullOrEmpty(G("hostname")) && !string.IsNullOrEmpty(G("user"))
                && int.TryParse(G("port"), out int port) && port is >= 1 and <= 65535
                && G("sessiontype") is "default" or "shell" && G("requesttty") is "auto" or "yes" or "true" or "force"
                && Off("batchmode") && Off("controlmaster") && Off("permitlocalcommand") && Off("tunnel")
                && Off("forkafterauthentication") && Off("forwardx11")
                && !seen.ContainsKey("localcommand") && !seen.ContainsKey("controlpath")
                && !seen.ContainsKey("localforward") && !seen.ContainsKey("remoteforward")
                && !unsafeForward && !seen.ContainsKey("knownhostscommand"),
            RemoteCommand = G("remotecommand"),
            SessionType = G("sessiontype"),
            RequestTty = G("requesttty"),
            ForwardX11 = G("forwardx11"),
            ForwardX11Trusted = G("forwardx11trusted"),
            ProxyJump = G("proxyjump"),
            ProxyCommand = G("proxycommand"),
            GatewayPorts = G("gatewayports"),
            BatchMode = G("batchmode"),
            Fields = count,
        };
    }
}

/// <summary>命令行的解析 / 引用 / 渲染（R2；Windows argv 规则：双引号与反斜杠转义，不支持的引号视为普通字符 → 解析失败由调用方降级 OneShot）。</summary>
public static class SshCommandLine
{
    /// <summary>按 Windows 规则切分（CommandLineToArgvW 语义）；引号不配对 / 以反斜杠结尾的引号 → null（不能猜）。</summary>
    public static List<string>? TryTokenize(string s)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool inQuote = false, any = false;
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (!inQuote && char.IsWhiteSpace(c))
            {
                if (any) { list.Add(sb.ToString()); sb.Clear(); any = false; }
                i++;
                continue;
            }
            any = true;
            if (c == '"')
            {
                inQuote = !inQuote;
                i++;
                continue;
            }
            if (c == '\\')
            {
                int b = 0;
                while (i + b < s.Length && s[i + b] == '\\') b++;
                if (i + b < s.Length && s[i + b] == '"')
                {
                    sb.Append('\\', b / 2);
                    if (b % 2 == 1) { sb.Append('"'); i += b + 1; continue; }
                    inQuote = !inQuote;   // 偶数反斜杠 + 引号 → 引号开销/闭
                    i += b + 1;
                    continue;
                }
                sb.Append('\\', b);
                i += b;
                continue;
            }
            sb.Append(c);
            i++;
        }
        if (inQuote) return null;   // 引号未闭合 → 不猜
        if (any) list.Add(sb.ToString());
        return list;
    }

    public static SshCommandSpec? TryParse(string commandLine)
    {
        var tokens = TryTokenize(commandLine);
        if (tokens is null || tokens.Count == 0) return null;
        return new SshCommandSpec { Exe = tokens[0], Args = tokens.GetRange(1, tokens.Count - 1) };
    }

    /// <summary>Windows 参数引用：空串 → ""；含空白/引号 → 双引号包裹，按规则转义反斜杠与引号。</summary>
    public static string QuoteArg(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder();
        sb.Append('"');
        int bs = 0;
        foreach (char c in arg)
        {
            if (c == '\\') { bs++; continue; }
            if (c == '"')
            {
                sb.Append('\\', bs * 2 + 1);
                sb.Append('"');
                bs = 0;
                continue;
            }
            sb.Append('\\', bs);
            bs = 0;
            sb.Append(c);
        }
        sb.Append('\\', bs * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public static string Render(SshCommandSpec spec) => QuoteArg(spec.Exe) + (spec.Args.Count > 0 ? " " + string.Join(' ', spec.Args.Select(QuoteArg)) : "");

    /// <summary>保活注入（值保持 docs/02 的旧默认：15/3/TCPKeepAlive=yes/ConnectTimeout=60；04 再改继承）。只对 ssh 命令生效。</summary>
    public static SshCommandSpec AugmentKeepAlive(SshCommandSpec spec)
    {
        var name = Path.GetFileName(spec.Exe.Trim('"')).ToLowerInvariant();
        if (name is not ("ssh" or "ssh.exe")) return spec;
        foreach (var a in spec.Args)
            if (a.Contains("ServerAliveInterval", StringComparison.OrdinalIgnoreCase)) return spec;
        var n = new List<string> { "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", "-o", "TCPKeepAlive=yes", "-o", "ConnectTimeout=60" };
        n.AddRange(spec.Args);
        return new SshCommandSpec { Exe = spec.Exe, Args = n };
    }
}

/// <summary>Apply the argument and effective configuration checks separately.
/// Only eligible direct interactive shells can use automatic input. Dynamic
/// forwarding requires an additional check for a local-only listener.</summary>
public static class SshClassifier
{
    private static readonly HashSet<string> NoArgOk = new(StringComparer.Ordinal) { "-v", "-vv", "-q", "-4", "-6", "-C", "-a", "-A" };
    private static readonly HashSet<string> ValueOk = new(StringComparer.Ordinal) { "-J", "-p", "-l", "-i", "-F", "-o" };

    private static readonly HashSet<string> NonInteractiveO = new(StringComparer.OrdinalIgnoreCase)
    {
        "RemoteCommand", "SessionType", "RequestTTY", "ForwardX11", "ForwardX11Trusted",
        "LocalForward", "RemoteForward", "DynamicForward", "ControlMaster", "ControlPath", "ControlPersist",
        "BatchMode", "LocalCommand", "PermitLocalCommand", "Tunnel",
    };

    // `-o` 的安全键白名单（其余一律 OneShot：未知配置不猜）
    private static readonly HashSet<string> SafeO = new(StringComparer.OrdinalIgnoreCase)
    {
        "ServerAliveInterval", "ServerAliveCountMax", "TCPKeepAlive", "ConnectTimeout", "ConnectionAttempts",
        "StrictHostKeyChecking", "UserKnownHostsFile", "GlobalKnownHostsFile", "HashKnownHosts", "UpdateHostKeys",
        "User", "Port", "HostName", "IdentityFile", "CertificateFile", "IdentitiesOnly", "AddKeysToAgent",
        "PreferredAuthentications", "PubkeyAuthentication", "PasswordAuthentication", "KbdInteractiveAuthentication",
        "ChallengeResponseAuthentication", "NumberOfPasswordPrompts", "Compression", "LogLevel", "ProxyJump", "ProxyCommand",
        "ForwardAgent", "SendEnv", "SetEnv", "AddressFamily", "CanonicalizeHostname", "HostKeyAlgorithms",
        "PubkeyAcceptedAlgorithms", "PubkeyAcceptedKeyTypes", "BindAddress", "BindInterface", "EscapeChar",
    };

    // A local dynamic forward can accompany a normal interactive shell. Do not
    // broaden the eligible set to wildcard binds, remote jobs or tunnel-only sessions.
    internal static bool LocalDynamicForward(string value)
    {
        int colon = value.LastIndexOf(':');
        if (colon >= 0)
        {
            string bind = value[..colon];
            if (bind != "127.0.0.1" && bind != "[::1]" && !bind.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        var port = value.AsSpan(colon + 1);
        return port.Length is >= 1 and <= 5 && int.TryParse(port, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 65535;
    }

    private static CommandDecision One(string reason, string route = "unknown") => new() { Kind = CommandKind.OneShot, AutoFill = false, AutoRetry = false, Reason = reason, Route = route };

    /// <summary>完整分类：argv 规则 + 可选有效配置（cfg=null 表示未知配置 → 只保留手动连接，不自动填充/重试）。</summary>
    public static CommandDecision Classify(SshCommandSpec spec, SshEffectiveConfig? cfg)
    {
        var name = Path.GetFileName(spec.Exe.Trim('"')).ToLowerInvariant();
        if (name is not ("ssh" or "ssh.exe")) return One("not-ssh");
        if (spec.Args.Count == 0) return One("missing-destination");

        string route = "unknown";
        bool destSeen = false;
        bool dynamicForward = false;
        for (int i = 0; i < spec.Args.Count; i++)
        {
            var t = spec.Args[i];
            // `--` 只有在目标之前才是“选项结束”边界；目标之后的 `--` 只是远程命令的一部分（ssh 在第一个非选项处就停止解析选项）。
            if (t == "--" && !destSeen)
            {
                i++;
                if (i >= spec.Args.Count || destSeen) return One("bad-boundary", route);
                if (spec.Args[i].Length == 0) return One("empty-destination", route);
                destSeen = true;
                i++;
                if (i < spec.Args.Count) return One("remote-command", route);
                break;
            }
            if (!destSeen && t.Length > 1 && t[0] == '-')
            {
                if (t.StartsWith("-D", StringComparison.Ordinal))
                {
                    if (t == "-D" && i + 1 >= spec.Args.Count) return One("missing-option-value", route);
                    string value = t == "-D" ? spec.Args[++i] : t[2..];
                    if (!LocalDynamicForward(value)) return One("unsupported-dynamic-bind", route);
                    dynamicForward = true;
                    continue;
                }
                if (t.StartsWith("-o") && t.Length > 2) { var bad = CheckO(t[2..], ref route); if (bad is not null) return One(bad, route); continue; }
                if (t == "-J" || t == "-p" || t == "-l" || t == "-i" || t == "-F" || t == "-o")
                {
                    if (i + 1 >= spec.Args.Count) return One("missing-option-value", route);
                    var v = spec.Args[i + 1];
                    if (v.Length == 0) return One("empty-option-value", route);
                    if (t == "-p" && (!int.TryParse(v, out var port) || port < 1 || port > 65535)) return One("bad-port", route);
                    if (t == "-J") route = "jump";
                    if (t == "-o") { var bad = CheckO(v, ref route); if (bad is not null) return One(bad, route); }
                    i++;
                    continue;
                }
                if (NoArgOk.Contains(t)) continue;
                return One("unsupported-option", route);
            }
            if (!destSeen) { if (t.Length == 0) return One("empty-destination", route); destSeen = true; continue; }
            return One("remote-command", route);
        }
        if (!destSeen) return One("missing-destination", route);

        // argv 通过：有有效配置才继续；未知配置 → 只保留手动连接
        var routeFromArgv = route;   // -J → jump，否则 unknown
        if (cfg is null)
            return new CommandDecision { Kind = CommandKind.InteractiveSsh, AutoFill = false, AutoRetry = false, Reason = "config-unknown", Route = routeFromArgv };

        var rc = cfg.RemoteCommand?.Trim();
        if (!string.IsNullOrEmpty(rc) && !string.Equals(rc, "none", StringComparison.OrdinalIgnoreCase)) return One("config-remote-command");
        var st = cfg.SessionType?.Trim();
        if (!string.IsNullOrEmpty(st) && !(st.Equals("default", StringComparison.OrdinalIgnoreCase) || st.Equals("shell", StringComparison.OrdinalIgnoreCase))) return One("config-session-type");
        var rt = cfg.RequestTty?.Trim();
        if (!string.IsNullOrEmpty(rt) && (rt.Equals("no", StringComparison.OrdinalIgnoreCase) || rt.Equals("false", StringComparison.OrdinalIgnoreCase))) return One("config-requesttty-no");
        var f11 = cfg.ForwardX11?.Trim();
        if (!string.IsNullOrEmpty(f11) && (f11.Equals("yes", StringComparison.OrdinalIgnoreCase) || f11.Equals("true", StringComparison.OrdinalIgnoreCase))) return One("config-forwardx11");
        var f11t = cfg.ForwardX11Trusted?.Trim();
        if (!string.IsNullOrEmpty(f11t) && (f11t.Equals("yes", StringComparison.OrdinalIgnoreCase) || f11t.Equals("true", StringComparison.OrdinalIgnoreCase))) return One("config-forwardx11");

        var pj = cfg.ProxyJump?.Trim();
        if (!string.IsNullOrEmpty(pj) && !pj.Equals("none", StringComparison.OrdinalIgnoreCase)) route = "jump";
        else if (route == "unknown")
        {
            var pc = cfg.ProxyCommand?.Trim();
            route = (!string.IsNullOrEmpty(pc) && !pc.Equals("none", StringComparison.OrdinalIgnoreCase)) ? "proxy-command" : "direct";
        }
        // 多跳 / 代理命令：有效配置本身合法，但提示来自哪一跳、最终目标是谁需 06 单独判断 → 本轮只保留手动连接。
        if (route is "jump" or "proxy-command")
            return new CommandDecision { Kind = CommandKind.InteractiveSsh, AutoFill = false, AutoRetry = false, Reason = route == "jump" ? "jump-manual" : "proxy-command-manual", Route = route };
        if (dynamicForward)
        {
            bool verified = cfg.GatewayPorts is "no" or "false" && cfg.BatchMode is "no" or "false"
                && st is "default" or "shell" && rt is "auto" or "yes" or "true" or "force"
                && f11 is "no" or "false";
            return new CommandDecision { Kind = CommandKind.InteractiveSsh, AutoFill = verified, AutoRetry = false,
                Reason = verified ? "dynamic-interactive" : "dynamic-manual", Route = route };
        }
        return new CommandDecision { Kind = CommandKind.InteractiveSsh, AutoFill = true, AutoRetry = true, Reason = "interactive-verified", Route = route };
    }

    /// <summary>检查 -o 的 Key=Value（或 "Key Value"）；返回 null=可接受，否则原因。route 可能被更新为 jump。</summary>
    private static string? CheckO(string opt, ref string route)
    {
        var s = opt.Trim();
        if (s.Length == 0) return "empty-o-option";
        int eq = s.IndexOf('=');
        string key, val;
        if (eq > 0) { key = s[..eq].Trim(); val = s[(eq + 1)..].Trim(); }
        else
        {
            int sp = s.IndexOfAny(new[] { ' ', '\t' });
            if (sp <= 0) { key = s; val = ""; }
            else { key = s[..sp].Trim(); val = s[(sp + 1)..].Trim(); }
        }
        if (key.Length == 0) return "bad-o-option";
        if (NonInteractiveO.Contains(key))
        {
            if (key.Equals("RemoteCommand", StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrEmpty(val) || val.Equals("none", StringComparison.OrdinalIgnoreCase) ? null : "config-remote-command";
            if (key.Equals("SessionType", StringComparison.OrdinalIgnoreCase))
                return (val.Equals("default", StringComparison.OrdinalIgnoreCase) || val.Equals("shell", StringComparison.OrdinalIgnoreCase)) ? null : "config-session-type";
            if (key.Equals("RequestTTY", StringComparison.OrdinalIgnoreCase))
                return (val.Equals("no", StringComparison.OrdinalIgnoreCase) || val.Equals("false", StringComparison.OrdinalIgnoreCase)) ? "config-requesttty-no" : null;
            if (key.Equals("ForwardX11", StringComparison.OrdinalIgnoreCase) || key.Equals("ForwardX11Trusted", StringComparison.OrdinalIgnoreCase))
                return (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase)) ? "config-forwardx11" : null;
            if (key.Equals("BatchMode", StringComparison.OrdinalIgnoreCase))
                return (val.Equals("yes", StringComparison.OrdinalIgnoreCase) || val.Equals("true", StringComparison.OrdinalIgnoreCase)) ? "config-batchmode" : null;
            if (key.Equals("ControlMaster", StringComparison.OrdinalIgnoreCase) && val.Equals("no", StringComparison.OrdinalIgnoreCase)) return null;
            if (key.Equals("PermitLocalCommand", StringComparison.OrdinalIgnoreCase) && !val.Equals("yes", StringComparison.OrdinalIgnoreCase)) return null;
            return "config-" + key.ToLowerInvariant();
        }
        if (key.Equals("ProxyJump", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(val) && !val.Equals("none", StringComparison.OrdinalIgnoreCase)) route = "jump";
            return null;
        }
        if (!SafeO.Contains(key)) return "unknown-o-option";
        return null;
    }
}

/// <summary>
/// 最小只读 `ssh -G` 有效配置读取（R2）：只在用户已发起 `wtop ssh` 且 argv 通过严格校验后调用一次。
/// 不连接、不改配置；3 秒超时、输出上限 256KB、异步排空 stdout/stderr、超时杀该子进程并回收；任何失败 → null（未知配置 → 只保留手动连接）。
/// </summary>
public static class SshConfigProbe
{
    public const int DefaultTimeoutMs = 3000;
    private const int MaxOutputChars = 256 * 1024;

    public static SshEffectiveConfig? TryRead(SshCommandSpec spec, out string reason, int timeoutMs = DefaultTimeoutMs)
    {
        reason = "";
        try
        {
            var psi = new ProcessStartInfo(spec.Exe)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-G");
            foreach (var a in spec.Args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p is null) { reason = "probe-start-failed"; return null; }
            var outTask = ReadLimited(p.StandardOutput);
            var errTask = ReadLimited(p.StandardError);
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(2000); } catch { }
                reason = "probe-timeout";
                return null;
            }
            var so = outTask.GetAwaiter().GetResult();
            _ = errTask.GetAwaiter().GetResult();
            if (so is null || so.Truncated) { reason = "probe-output-too-large"; return null; }
            if (p.ExitCode != 0) { reason = "probe-exit-" + p.ExitCode; return null; }
            var cfg = SshEffectiveConfig.TryParse(so.Text);
            if (cfg is null) { reason = "probe-unparsable"; return null; }
            reason = "ok";
            return cfg;
        }
        catch (Exception ex)
        {
            reason = "probe-error-" + Diag.ErrorCategoryOf(ex);
            return null;
        }
    }

    private sealed class LimitedText { public string Text = ""; public bool Truncated; }

    private static async Task<LimitedText?> ReadLimited(StreamReader r)
    {
        try
        {
            var sb = new StringBuilder();
            var buf = new char[4096];
            int n;
            while ((n = await r.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                sb.Append(buf, 0, n);
                if (sb.Length > MaxOutputChars) return new LimitedText { Text = sb.ToString(), Truncated = true };
            }
            return new LimitedText { Text = sb.ToString() };
        }
        catch { return null; }
    }
}
