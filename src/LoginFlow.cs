using System.Text;

namespace Wtop;

/// <summary>
/// 自动登录的「提示识别 + 状态机」（第二版：复审 P1-1 / P1-2 / P1-3 后按“整行分类 + 硬性时间窗”重做）。
///
/// 设计要点：
///   · 一次提示只允许产生一种输入。提示 = **一整行**（带跨块拼行；UTF-8 用 Decoder 增量解码），
///     同一行只判定一次；一行里同时命中「密码提示」和「验证码提示」→ 按歧义处理 —— 什么都不填并停掉自动填充。
///     因为按整行判定，终端输出怎么分块都不会改变结果（"One-time password" + ":" 也仍是同一条歧义提示）。
///   · 行还必须“像提示”：CleanLine 后以 `:` / `：` / `?` / `？` 结尾。文档里的 `password: xxx`（行尾不是冒号）
///     不会被当成提示；纯文本流里这是能把“正文里出现关键词”挡掉的那一层。
///   · 「停止填充」与「已确认登录」严格分开：
///       - SessionEntered 只在**正向证据**（`Last login` / `Last failed login` 横幅，或 shell 提示符行）时置 true；
///         只有它让调用方记 everHealthy / 允许自动重连。
///       - 超时（自动填充窗口）只停填充，**绝不**当成登录成功；因此超时后出现的验证码提示 / 认证失败
///         仍会被正常识别（前提是还在窗口内）。
///   · 自动填充有**硬窗口** AutoFillWindowSeconds（默认 60s，从本次连接开始算），并且**先于一切匹配检查**：
///     窗口一到就不再接收任何提示，不管有没有认出横幅 / 提示符样式。
///   · 认证被拒（Permission denied 等，或“同种提示再次出现”）→ AuthRejected：停填充 + 调用方不再自动重连。
///
/// 纯逻辑、不碰 PTY：SelfTest 可以直接喂字节（含各种切分）做失败场景测试。
/// </summary>
internal sealed class LoginFlow
{
    public enum Step
    {
        None,
        SendPassword,
        SendOtp,
        /// <summary>停止自动填充（看 StopReason / SessionEntered / AuthRejected）。</summary>
        Stop,
    }

    private readonly string[] _pwdPatterns;
    private readonly string[] _otpPatterns;
    private readonly Func<DateTime> _now;
    private readonly DateTime _startedAt;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly Queue<Step> _pending = new();

    private string _line = "";        // 当前未结束的行（跨块累积）
    private bool _lineConsumed;       // 当前行已作为提示判定过（同一行不重复触发）
    private string? _candidateLine;   // “像提示且命中关键词”的候选行 —— 要等它后面出现静默（PromptSettleMs）才算提示
    private DateTime _lastDataAt;     // 最近一次收到输出字节的时间（判断“提示后静默”）
    private string _textTail = "";    // 最近文本（用于 Last login / 认证失败短语判断，可跨块）
    private DateTime _lastCredentialSentAt;
    private bool _signaledStop;

    public bool PasswordSent { get; private set; }
    public bool OtpSent { get; private set; }
    public bool SessionEntered { get; private set; }
    public bool AuthRejected { get; private set; }
    public string? StopReason { get; private set; }
    public string? LastMatchedPattern { get; private set; }

    /// <summary>自动填充硬窗口（秒）：从本次连接开始算，超过就再也不自动填（先于一切匹配检查，不依赖样式识别）。</summary>
    public int AutoFillWindowSeconds { get; set; } = 60;

    /// <summary>
    /// “像提示”的行要再静默这么久（毫秒）才被确认为提示（调用方用定时器调 Tick()）。
    /// 提示 = 以冒号/问号结尾、命中关键词、**且后面出现停顿（ssh 在等你输入）**；
    /// 文档里那种 “password: hunter2” 后面紧跟文字（没有停顿）→ 候选被作废，不当作提示。
    /// 设为 0 时退化为“到冒号就立即判定”（仅供单测做同步验证）。
    /// </summary>
    public int PromptSettleMs { get; set; } = 150;

    /// <summary>状态机是否还允许自动填充（未进入会话 / 未被拒 / 未停止）。写入前要复查它。</summary>
    public bool CanAutoFill => !SessionEntered && !AuthRejected && StopReason is null;

    public bool HasPending => _pending.Count > 0;

    private static readonly string[] AuthRejectedPhrases =
    {
        "Permission denied",
        "Authentication failed",
        "Authentication failure",
        "Login incorrect",
        "Login failed",
        "Too many authentication failures",
        "Access denied",
        "Invalid verification code",
        "Invalid OTP",
        "Invalid passcode",
        "Verification code is invalid",
    };

    private static readonly string[] SessionEnteredPhrases =
    {
        "Last login",
        "Last failed login",
    };

    /// <summary>shell 提示符常见结尾字符（CleanLine+Trim 后的最后一行）。</summary>
    private static readonly char[] ShellPromptEnds = { '$', '#', '>', '%', '~', '❯', '➜', '→', '»', 'λ' };

    /// <summary>「像提示」的行尾：冒号/问号（中英文）。</summary>
    private static readonly char[] PromptPunctEnds = { ':', '：', '?', '？' };

    public LoginFlow(Profile profile, Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _startedAt = _now();
        _pwdPatterns = (profile.PasswordPatterns.Count > 0 ? profile.PasswordPatterns : PromptDetector.DefaultPasswordPatterns.ToList())
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        _otpPatterns = (profile.Patterns.Count > 0 ? profile.Patterns : PromptDetector.DefaultPatterns.ToList())
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
    }

    /// <summary>喂一段新输出；返回下一个待执行动作（同一段输出可能产生多个动作，用 NextPending()/HasPending 取完）。</summary>
    public Step Feed(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return NextPending();
        if (!CanAutoFill) return NextPending();

        _lastDataAt = _now();
        var text = Decode(data);
        _textTail += text;
        if (_textTail.Length > 2048) _textTail = _textTail[^2048..];

        // 0) 自动填充硬窗口 —— 最先检查，先于一切匹配 / 识别（不依赖是否认出横幅或提示符样式）。
        //    到点只是“停止填充”；不设 SessionEntered（那要正向证据）。
        if ((_now() - _startedAt).TotalSeconds >= AutoFillWindowSeconds)
        {
            SignalStop("auto-fill window expired (" + AutoFillWindowSeconds + "s)");
            return NextPending();
        }

        // 1) 认证失败迹象 → 停填充，调用方据此也不再自动重连
        foreach (var phrase in AuthRejectedPhrases)
        {
            if (_textTail.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                AuthRejected = true;
                SignalStop("auth rejected: " + phrase);
                return NextPending();
            }
        }
        if (OtpSent && (Contains(_textTail, "2nd factor") || Contains(_textTail, "two-factor") || Contains(_textTail, "two factor")))
        {
            AuthRejected = true;
            SignalStop("auth rejected: 2nd factor prompt appeared again (code rejected / seed outdated)");
            return NextPending();
        }

        // 2) 「已确认登录」的正向证据：Last login 横幅 / shell 提示符行。只有这里把 SessionEntered 置 true。
        if (LooksLikeSessionEntered(_textTail))
        {
            SessionEntered = true;
            SignalStop("session entered");
            return NextPending();
        }

        // 3) 按整行统一分类（跨块拼行；同一行只判定一次）
        ProcessText(text);
        return NextPending();
    }

    public Step NextPending() => _pending.Count > 0 ? _pending.Dequeue() : Step.None;

    private string Decode(ReadOnlySpan<byte> data)
    {
        int n = _decoder.GetCharCount(data, flush: false);
        if (n <= 0) return "";
        var chars = new char[n];
        _decoder.GetChars(data, chars, flush: false);
        return new string(chars);
    }

    private void ProcessText(string text)
    {
        foreach (char c in text)
        {
            if (!CanAutoFill) return;
            if (c == '\n')
            {
                // 行被换行结束 = 这一行已经完整：若它是“像提示且命中关键词”的候选 → 现在可以判定。
                if (_candidateLine is not null)
                {
                    var cand = _candidateLine;
                    _candidateLine = null;
                    _line = "";
                    _lineConsumed = true;
                    ClassifyLine(cand);
                    if (!CanAutoFill) return;
                    _lineConsumed = false;
                }
                _line = "";
                _lineConsumed = false;
                continue;
            }
            if (c == '\r') continue;
            if (_line.Length < 1024) _line += c;
            if (_lineConsumed) continue;

            if (_candidateLine is not null)
            {
                // 已有一个“像提示”的候选：后面只允许空白；再来非空白字符 = 这一行还在继续（不是提示后的停顿）→ 候选作废。
                if (char.IsWhiteSpace(c)) continue;
                _candidateLine = null;
            }
            if (char.IsWhiteSpace(c)) continue;

            var clean = Program.CleanLine(_line).Trim();
            if (clean.Length == 0 || !EndsWithAny(clean, PromptPunctEnds)) continue;
            if (!MatchesAny(clean)) continue;

            if (PromptSettleMs <= 0)
            {
                // 测试模式：到冒号/问号就立即判定（同步）。
                _lineConsumed = true;
                ClassifyLine(clean);
                if (!CanAutoFill) return;
                _line = "";
                _lineConsumed = false;
            }
            else
            {
                // 生产模式：先记候选，等 Tick() 看到后面静默了再判定（文档里 “password: xxx” 不会命中）。
                _candidateLine = clean;
            }
        }
    }

    /// <summary>
    /// 定时器调用：候选提示行后面若已静默 ≥ PromptSettleMs → 确认它是一条提示并判定。
    /// （提示 = 以冒号/问号结尾 + 命中关键词 + 后面 ssh 在等你输入、没有更多输出。）
    /// </summary>
    public Step Tick()
    {
        if (!CanAutoFill) return NextPending();
        // 硬窗口在这里也要兜底：候选提示若是在窗口边缘来的，静默确认时同样可能已经过期。
        if ((_now() - _startedAt).TotalSeconds >= AutoFillWindowSeconds)
        {
            SignalStop("auto-fill window expired (" + AutoFillWindowSeconds + "s)");
            return NextPending();
        }
        if (_candidateLine is null || PromptSettleMs <= 0) return NextPending();
        if ((_now() - _lastDataAt).TotalMilliseconds < PromptSettleMs) return NextPending();

        var line = _candidateLine;
        _candidateLine = null;
        _line = ""; // 这一行已作为提示处理完；后续字符从头算（直到下一个换行）
        _lineConsumed = false;
        ClassifyLine(line);
        return NextPending();
    }

    private bool MatchesAny(string line)
    {
        foreach (var p in _pwdPatterns) if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in _otpPatterns) if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>把一“行”当作提示候选统一分类；返回是否产生了动作（发送 / 停止）。</summary>
    private bool ClassifyLine(string line)
    {
        bool isPwd = false, isOtp = false;
        string? pwdPat = null, otpPat = null;
        foreach (var p in _pwdPatterns)
            if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) { isPwd = true; pwdPat = p; break; }
        foreach (var p in _otpPatterns)
            if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) { isOtp = true; otpPat = p; break; }
        if (!isPwd && !isOtp) return false;

        if (isPwd && isOtp)
        {
            // 同一个提示同时含两类关键词 → 歧义：谁都不填、停掉自动填充（“一次提示只产生一种输入”）。
            LastMatchedPattern = pwdPat + " / " + otpPat;
            SignalStop("ambiguous prompt: same line matches both password and OTP patterns -> not injecting anything");
            return true;
        }

        // 已经发过这种凭据、同种提示又出现 → 被拒了（服务器可能只是再问一遍，不打印 Permission denied）。
        if (isPwd && PasswordSent)
        {
            AuthRejected = true;
            SignalStop("auth rejected: password prompt appeared again after injecting password (wrong password?)");
            return true;
        }
        if (isOtp && OtpSent)
        {
            AuthRejected = true;
            SignalStop("auth rejected: verification prompt appeared again after injecting code (code rejected / seed outdated?)");
            return true;
        }

        LastMatchedPattern = isPwd ? pwdPat : otpPat;
        _lastCredentialSentAt = _now();
        _textTail = ""; // 旧文本不再参与后续短语判定

        if (isPwd)
        {
            PasswordSent = true;
            _pending.Enqueue(Step.SendPassword);
        }
        else
        {
            OtpSent = true;
            _pending.Enqueue(Step.SendOtp);
        }
        return true;
    }

    /// <summary>停止自动填充（幂等）。清掉还没执行的动作，只发一次 Stop 信号。不改变“是否已确认登录”。</summary>
    private void SignalStop(string reason)
    {
        if (StopReason is null)
        {
            StopReason = reason;
            _pending.Clear();
        }
        if (!_signaledStop)
        {
            _signaledStop = true;
            _pending.Enqueue(Step.Stop);
        }
    }

    private static bool Contains(string text, string phrase) =>
        text.Contains(phrase, StringComparison.OrdinalIgnoreCase);

    private static bool EndsWithAny(string s, char[] ends) => s.Length > 0 && Array.IndexOf(ends, s[^1]) >= 0;

    /// <summary>
    /// 是否已“进入会话”（正向证据）：
    ///   · Last login / Last failed login 横幅（sshd 在认证通过后才打印）；
    ///   · 或最后一行看起来是 shell 提示符（去掉尾部空行后，以 $ # > % ~ ❯ ➜ → » λ 结尾）。
    /// 这只是“已确认登录”的**必要证据**之一；认不出的提示符只影响 everHealthy/重连，不会让填充超时变成功。
    /// </summary>
    private static bool LooksLikeSessionEntered(string text)
    {
        foreach (var ph in SessionEnteredPhrases)
            if (text.Contains(ph, StringComparison.OrdinalIgnoreCase)) return true;

        var t = text.TrimEnd('\r', '\n', ' ');
        int nl = t.LastIndexOf('\n');
        if (nl >= 0) t = t[(nl + 1)..];
        t = Program.CleanLine(t).Trim();
        if (t.Length == 0) return false;
        return EndsWithAny(t, ShellPromptEnds);
    }
}

/// <summary>
/// 自动填充的“检查 + 写入”原子闸门（复审 P1-4）：状态机一停（进入会话 / 被拒 / 超时 / 连接结束）就取消
/// 还没写出去的任务，并且**真正写入前在锁内复查状态** —— 不能出现“等时间窗的 OTP 任务醒来后把验证码打进已登录终端”。
/// 状态机的 Feed 与写入共用同一把锁，所以“停止”与“写入”不会交错。
/// </summary>
internal sealed class InjectionGate
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private bool _cancelled;

    public CancellationToken Token => _cts.Token;

    public void Cancel()
    {
        lock (_gate)
        {
            _cancelled = true;
            try { _cts.Cancel(); } catch { /* ignore */ }
        }
    }

    /// <summary>在锁内喂状态机并取出这轮产生的全部动作。</summary>
    public List<LoginFlow.Step> Feed(LoginFlow flow, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            var list = new List<LoginFlow.Step>();
            var s = flow.Feed(data);
            if (s != LoginFlow.Step.None) list.Add(s);
            while (flow.HasPending)
            {
                s = flow.NextPending();
                if (s != LoginFlow.Step.None) list.Add(s);
            }
            return list;
        }
    }

    /// <summary>在锁内调 flow.Tick()（定时器用：确认“提示后静默”的候选行），并取出这轮产生的全部动作。</summary>
    public List<LoginFlow.Step> Tick(LoginFlow flow)
    {
        lock (_gate)
        {
            var list = new List<LoginFlow.Step>();
            if (_cancelled) return list;
            var s = flow.Tick();
            if (s != LoginFlow.Step.None) list.Add(s);
            while (flow.HasPending)
            {
                s = flow.NextPending();
                if (s != LoginFlow.Step.None) list.Add(s);
            }
            return list;
        }
    }

    /// <summary>
    /// 在锁内复查状态（未取消、已取消？）后执行写入动作。返回是否真的写了。
    /// 写入用 Action 包起来：调用方在委托里调用 runner.WriteInput。
    /// </summary>
    public bool TryWrite(LoginFlow flow, Action write)
    {
        lock (_gate)
        {
            if (_cancelled || Token.IsCancellationRequested || !flow.CanAutoFill) return false;
            write();
            return true;
        }
    }
}
