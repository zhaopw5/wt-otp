using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Wtop;

/// <summary>
/// 实验功能（档案开关 Profile.NodeOptimize，或环境变量 WTOP_NODE_OPTIMIZE=1/0 强制开关）：
/// 针对 lxplus 这类「一个域名对应多个登录节点」的 ssh 目标做两件事：
///   1) 多节点择优：解析出全部候选 IPv4（有 ProxyJump 时取跳板机的 IP —— sysu01 走 lxplus 那一跳），
///      并行探测每个候选（TCP 连接 + 等 SSH banner，按耗时排序），第一次连最低延迟的节点；
///   2) 重连换节点：之后每次尝试（重连）尽量换一个没用过的节点 —— 避开上次用的那个。
/// 选定 IP 靠一份临时 ssh 配置实现：在用户 ~/.ssh/config 原文最前面插一段
///   Host &lt;别名&gt;
///       HostName &lt;IP&gt;
/// （ssh 配置「先出现的值生效」，所以只覆盖了主机地址），再用 ssh -F &lt;临时配置&gt; 连接。
/// Host 匹配、known_hosts 主机键校验、IdentityFile、HostKeyAlias 等全部保持原样。
/// 任何一步失败都退回原始 ssh 命令（不改变默认行为）。
/// </summary>
internal sealed class NodePicker
{
    private const int ProbeConnectTimeoutMs = 1500;
    private const int ProbeBannerTimeoutMs = 1500;

    private readonly string _configPath;
    private readonly string _userConfigText;
    private string? _lastUsedIp;

    /// <summary>ssh 命令里的目标 token，如 sysu01 / pezhao@lxplus.cern.ch。</summary>
    public string Destination { get; }

    /// <summary>ProxyJump 的别名（如 lxplus）；没有 ProxyJump 时为 null。</summary>
    public string? JumpAlias { get; }

    /// <summary>要解析 IP 的域名（lxplus.cern.ch）。</summary>
    public string TargetHostName { get; }

    /// <summary>临时配置里要覆盖的 Host 名（lxplus 或 lxplus.cern.ch）。</summary>
    public string OverridePattern { get; }

    /// <summary>目标端口（探测用）。</summary>
    public int Port { get; }

    public string LastUsedIp => _lastUsedIp ?? "-";

    private NodePicker(string destination, string? jumpAlias, string targetHostName, string overridePattern, int port, string configPath, string userConfigText)
    {
        Destination = destination;
        JumpAlias = jumpAlias;
        TargetHostName = targetHostName;
        OverridePattern = overridePattern;
        Port = port;
        _configPath = configPath;
        _userConfigText = userConfigText;
    }

    public sealed record Pick(string Ip, int RttMs, int Rank, int Reachable, int Total, bool Switched);

    private sealed record ProbeResult(string Ip, bool Ok, int Ms, string Error);

    private static string UserSshConfigPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    /// <summary>解析一条 ssh 命令，判断能否做节点优化；不能时返回 null 并给出 reason。</summary>
    public static NodePicker? Create(string sshCommand, out string reason)
    {
        reason = "";
        try
        {
            var destination = ExtractDestination(sshCommand);
            if (destination is null)
            {
                reason = "不是 ssh 命令";
                return null;
            }

            var g = SshG(destination);
            if (g is null)
            {
                reason = "ssh -G 失败";
                return null;
            }
            g.TryGetValue("hostname", out var hostname);
            g.TryGetValue("proxyjump", out var jump);
            g.TryGetValue("proxycommand", out var proxyCommand);
            if (!string.IsNullOrWhiteSpace(proxyCommand))
            {
                reason = "用了 ProxyCommand（不支持）";
                return null;
            }

            string? jumpAlias = null;
            string targetHost;
            string overridePattern;
            int port = ParsePort(g, 22);

            if (!string.IsNullOrWhiteSpace(jump))
            {
                jump = jump!.Trim();
                if (jump.Contains(',') || jump.Contains(':'))
                {
                    reason = "ProxyJump 是复杂写法（不支持）";
                    return null;
                }
                jumpAlias = jump;
                var hop = jump.Contains('@') ? jump[(jump.IndexOf('@') + 1)..] : jump;
                var gj = SshG(hop);
                targetHost = gj is not null && gj.TryGetValue("hostname", out var jh) && !string.IsNullOrWhiteSpace(jh) ? jh : hop;
                overridePattern = hop;
                if (gj is not null) port = ParsePort(gj, port);
            }
            else
            {
                targetHost = !string.IsNullOrWhiteSpace(hostname) ? hostname : StripUser(destination);
                overridePattern = StripUser(destination);
            }

            if (!File.Exists(UserSshConfigPath))
            {
                reason = "没有 ~/.ssh/config（用 -F 临时配置会丢掉用户配置，放弃）";
                return null;
            }
            var userConfigText = File.ReadAllText(UserSshConfigPath);
            if (System.Text.RegularExpressions.Regex.IsMatch(userConfigText, @"(?im)^\s*Include\s"))
            {
                reason = "~/.ssh/config 里有 Include（相对路径在 -F 下会失效，放弃）";
                return null;
            }

            // 临时配置放在数据目录 logs 下（应用自己的目录，读写稳定）。
            var configPath = Path.Combine(ProfileStore.HomeDir, "logs", $"ssh-node-pick-{Environment.ProcessId}.cfg");
            return new NodePicker(destination, jumpAlias, targetHost, overridePattern, port, configPath, userConfigText);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    /// <summary>探测全部候选（重新解析 DNS → 并行 TCP+banner 探测 → 选节点 → 写出临时配置）。失败返回 null（调用方退回原始命令）。</summary>
    public Pick? PickNext()
    {
        List<string> ips;
        try
        {
            ips = Dns.GetHostAddresses(TargetHostName)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .Distinct()
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Warn("wtop", $"node-pick: DNS resolve failed: {Diag.ErrorSummary(ex)}");
            ips = new List<string>();
        }
        if (ips.Count == 0)
        {
            Log.Warn("wtop", $"node-pick: {TargetHostName} 没有 IPv4 候选 -> 退回默认 ssh");
            return null;
        }

        var tasks = ips.Select(ip => Task.Run(() => Probe(ip, Port))).ToArray();
        try { Task.WaitAll(tasks, 8000); } catch { /* 忽略超时的探测 */ }
        var probes = tasks.Where(t => t.IsCompletedSuccessfully).Select(t => t.Result).ToList();
        var ok = probes.Where(p => p.Ok).OrderBy(p => p.Ms).ToList();
        var failed = probes.Where(p => !p.Ok).Select(p => p.Error).ToList();

        Log.Info("wtop", $"node-pick: probe {TargetHostName}: ok={ok.Count}/{ips.Count} [" +
                         string.Join(", ", ok.Select(p => $"{p.Ip}:{p.Ms}ms")) + "]" +
                         (failed.Count > 0 ? " fail=[" + string.Join(", ", failed) + "]" : ""));

        if (ok.Count == 0)
        {
            Log.Warn("wtop", "node-pick: 没有可用节点 -> 退回默认 ssh");
            return null;
        }

        Pick chosen = default!;
        bool reused = false;
        for (int k = 0; k < ok.Count; k++)
        {
            if (_lastUsedIp is not null && ok[k].Ip == _lastUsedIp) continue;
            chosen = new Pick(ok[k].Ip, ok[k].Ms, k + 1, ok.Count, ips.Count, _lastUsedIp is not null);
            break;
        }
        if (chosen is null)
        {
            // 只有上次那个节点可用 —— 只能复用
            chosen = new Pick(ok[0].Ip, ok[0].Ms, 1, ok.Count, ips.Count, _lastUsedIp is not null);
            reused = true;
        }

        if (_lastUsedIp is null)
            Log.Info("wtop", $"node-pick: choose {OverridePattern}={chosen.Ip} (rtt={chosen.RttMs}ms, #{chosen.Rank}/{chosen.Reachable})");
        else if (reused || chosen.Ip == _lastUsedIp)
            Log.Info("wtop", $"node-pick: only {chosen.Ip} reachable -> reuse (rtt={chosen.RttMs}ms)");
        else
            Log.Info("wtop", $"node-pick: switch {OverridePattern} {_lastUsedIp} -> {chosen.Ip} (rtt={chosen.RttMs}ms, #{chosen.Rank}/{chosen.Reachable}; 避开上次用的节点)");

        if (!WriteConfig(chosen.Ip))
        {
            Log.Warn("wtop", "node-pick: 写临时 ssh 配置失败 -> 退回默认 ssh");
            return null;
        }
        _lastUsedIp = chosen.Ip;
        return chosen;
    }

    /// <summary>把 -F "&lt;临时配置&gt;" 插到 ssh 可执行文件后面（其余参数原样不动）。</summary>
    public string BuildCommand(string baseCommand) => InsertConfigFlag(baseCommand, _configPath);

    /// <summary>
    /// 在 ssh / ssh.exe / "C:\...\ssh.exe" 后面插 -F "&lt;cfg&gt;"，其余参数一个字符都不改。
    /// 不能像以前那样硬删前 3 个字符：`ssh.exe lxplus` 会被删成 `.exe lxplus`。
    /// </summary>
    internal static string InsertConfigFlag(string baseCommand, string configPath)
    {
        if (Program.SplitSshCommand(baseCommand, out var exe, out var rest))
            return $"{exe} -F \"{configPath}\" {rest}";

        // 兜底（正常走不到：Create 只对 ssh/ssh.exe 命令生效）：按第一个空白拆，保留原可执行文件 token。
        var trimmed = baseCommand.TrimStart();
        int sp = trimmed.IndexOfAny(new[] { ' ', '\t' });
        if (sp < 0) return $"{trimmed} -F \"{configPath}\"";
        return $"{trimmed[..sp]} -F \"{configPath}\" {trimmed[(sp + 1)..].TrimStart()}";
    }

    /// <summary>
    /// 拼临时 ssh 配置：覆盖块（Host/HostName/HostKeyAlias）+ 原 ~/.ssh/config 原文。
    /// 覆盖块后面补一个 `Host *` 把作用域关掉 —— 否则原文件开头那些“全局设置”（不在任何 Host 块里）
    /// 会被吞进我们的 Host 块，变成只对 override 主机生效。补上后它们恢复为对所有主机生效，
    /// 与原配置的生效结果一致（用 ssh -G 对比验证，见 SelfTest）。
    /// </summary>
    internal static string BuildTempConfigText(string userConfigText, string overridePattern, string ip, string hostKeyAlias)
    {
        var sb = new StringBuilder();
        sb.Append("# wtop node-pick override (auto-generated; do not edit)\n");
        sb.Append("Host ").Append(overridePattern).Append('\n');
        sb.Append("    HostName ").Append(ip).Append('\n');
        sb.Append("    HostKeyAlias ").Append(hostKeyAlias).Append('\n');
        sb.Append('\n');
        sb.Append("Host *\n");
        sb.Append(userConfigText);
        if (!userConfigText.EndsWith('\n')) sb.Append('\n');
        return sb.ToString();
    }

    private bool WriteConfig(string ip)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            // 换到 IP 之后 known_hosts 的查找键会变成 IP（没有条目 → 会弹 “Are you sure you want to continue connecting”）；
            // 用 HostKeyAlias 让主机键仍按原域名（lxplus.cern.ch）校验 —— 各 lxplus 节点共用同一主机键。
            File.WriteAllText(_configPath, BuildTempConfigText(_userConfigText, OverridePattern, ip, TargetHostName), new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("wtop", "node-pick: write config failed: " + Diag.ErrorSummary(ex));
            return false;
        }
    }

    private static ProbeResult Probe(string ip, int port)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            var connect = tcp.ConnectAsync(ip, port);
            if (!connect.Wait(ProbeConnectTimeoutMs))
                return new ProbeResult(ip, false, (int)sw.ElapsedMilliseconds, $"{ip}:tcp-timeout");
            tcp.ReceiveTimeout = ProbeBannerTimeoutMs;
            var buf = new byte[512];
            int n = 0;
            try { n = tcp.GetStream().Read(buf, 0, buf.Length); } catch (IOException) { }
            sw.Stop();
            var text = Encoding.ASCII.GetString(buf, 0, n);
            if (!text.Contains("SSH-", StringComparison.Ordinal))
                return new ProbeResult(ip, false, (int)sw.ElapsedMilliseconds, $"{ip}:no-banner({sw.ElapsedMilliseconds}ms)");
            return new ProbeResult(ip, true, (int)sw.ElapsedMilliseconds, "");
        }
        catch (Exception ex)
        {
            var inner = ex is AggregateException agg && agg.InnerException is not null ? agg.InnerException : ex;
            return new ProbeResult(ip, false, (int)sw.ElapsedMilliseconds, $"{ip}:{inner.Message.Split('\n')[0].Trim()}");
        }
    }

    private static int ParsePort(Dictionary<string, string> g, int fallback)
        => g.TryGetValue("port", out var p) && int.TryParse(p, out var v) && v > 0 ? v : fallback;

    private static string StripUser(string token)
    {
        var at = token.IndexOf('@');
        return at >= 0 ? token[(at + 1)..] : token;
    }

    /// <summary>ssh 命令里的目标（第一个非选项参数；跳过 -o xxx、-p 22 这类带参数的选项）。</summary>
    internal static string? ExtractDestination(string commandLine)
    {
        var tokens = Tokenize(commandLine);
        if (tokens.Count < 2) return null;
        var exe = tokens[0].Trim('"');
        if (!string.Equals(exe, "ssh", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(exe, "ssh.exe", StringComparison.OrdinalIgnoreCase)
            && !exe.EndsWith("\\ssh.exe", StringComparison.OrdinalIgnoreCase))
            return null;
        int i = 1;
        const string takesArg = "bcDEeFIiJLlmOopQRSWw";
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t == "--") { i++; break; }
            if (t.StartsWith('-'))
            {
                if (t.Length == 2 && takesArg.Contains(t[1])) i += 2; else i++;
                continue;
            }
            break;
        }
        return i < tokens.Count ? tokens[i] : null;
    }

    private static List<string> Tokenize(string s)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (var ch in s)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(ch);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    /// <summary>跑 `ssh -G &lt;target&gt;`（只读本地配置，不联网），返回第一处出现的 key→value。</summary>
    private static Dictionary<string, string>? SshG(string target)
    {
        try
        {
            var psi = new ProcessStartInfo("ssh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-G");
            psi.ArgumentList.Add(target);
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in output.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                var idx = line.IndexOf(' ');
                var key = idx < 0 ? line : line[..idx];
                var val = idx < 0 ? "" : line[(idx + 1)..].Trim();
                if (key.Length == 0) continue;
                if (!d.ContainsKey(key)) d[key] = val;
            }
            return d.Count > 0 ? d : null;
        }
        catch
        {
            return null;
        }
    }
}
