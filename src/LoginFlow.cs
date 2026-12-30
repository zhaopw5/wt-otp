using System.Text;

namespace Wtop;

/// <summary>
/// 自动登录的「提示识别 + 状态机」（第三版：复审 7b36e7a 的 4 条意见后重做）。
///
/// 关心的几个状态是分开的（复盘 P1-1「未保存密码」/ P1-2「停止填充后仍要观察认证结果」）：
///   · AutoFillAllowed   —— 还允许自动发送凭据吗？（窗口到期 / 歧义 / 被拒 / 已进入会话 之后 = false，永不重开）
///   · StillObservingAuth—— 还要继续看认证结果吗？（进入会话 或 确认被拒 之后 = false）
///   · SessionEntered    —— 有正向证据确认进入会话（Last login 横幅 / shell 提示符）
///   · AuthRejected      —— 有明确认证拒绝（Permission denied / Invalid verification code …，或“同种提示再次出现”）
///   · PasswordSent / OtpSent —— 真的自动发过密码 / 验证码（未保存密码时不置 PasswordSent）
///
/// 规则：
///   1. 提示 = 一整行（跨块拼行，UTF-8 增量解码；终端控制序列先经 AnsiTextFilter 过滤成可见文本）。
///      同一行同时命中「密码提示」和「验证码提示」→ 歧义 → 谁都不填、停掉自动填充。
///      候选还要“冒号/问号结尾 + 命中关键词 + 后面静默 ≥ PromptSettleMs（Tick 确认）”。
///   2. **没有保存密码就不发密码**：仍识别“密码提示”（参与歧义判定、记 PasswordPromptSeen），
///      但不产生 SendPassword、不置 PasswordSent、不发空回车、也不把重复密码提示当“被拒”；验证码照常自动填。
///   3. **自动填充窗口（默认 60s，先于一切匹配检查）到期只关“填充”**；认证结果继续观察：
///      之后再出现明确拒绝仍记 AuthRejected（调用方据此不再重连）；再出现 Last login / 提示符仍可确认进入会话。
///   4. 进入会话（SessionEntered）之后不再观察——远端命令输出的 Permission denied 不是 SSH 认证失败。
///   5. “双因素”普通说明（如 "Please set up two-factor authentication…"）不算拒绝；重复的验证码**提示**
///      才按“提示再次出现（被拒）”处理（结构性判断：整行像提示 + 命中验证码关键词 + 已 OtpSent）。
///
/// 纯逻辑、不碰 PTY：SelfTest 用可控时钟 + 字节块直接测；发送闸门与写入见 InjectionGate / AutoFillInjector。
/// </summary>
internal sealed class LoginFlow
{
    public enum Step
    {
        None,
        SendPassword,
        SendOtp,
        /// <summary>状态变化（停止自动填充 / 认证被拒 / 进入会话）——调用方按 StopReason/AuthRejected/SessionEntered 记日志。</summary>
        Stop,
    }

    private readonly bool _hasPassword; // 是否保存了密码（null 或空字符串 = 没存；不 Trim，含空格的密码算保存了）
    private readonly bool _hasAuthenticator;
    private readonly string[] _pwdPatterns;
    private readonly string[] _otpPatterns;
    private readonly Func<DateTime> _now;
    private readonly DateTime _startedAt;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly AnsiTextFilter _ansi = new();
    private readonly Queue<Step> _pending = new();

    private string _line = "";        // 当前未结束的“可见行”（跨块累积；控制序列已过滤）
    private bool _lineConsumed;       // 当前行已作为提示判定过（同一行不重复触发）
    private string? _candidateLine;   // “像提示且命中关键词”的候选行 —— 等后面静默（PromptSettleMs）才算提示
    private DateTime _lastDataAt;     // 最近一次收到输出字节的时间（判断“提示后静默”）
    private string _textTail = "";    // 最近可见文本（Last login / 认证失败短语判断，可跨块）

    public bool PasswordSent { get; private set; }
    public bool OtpSent { get; private set; }
    /// <summary>见过“像密码提示”的行（不管有没有保存密码）——诊断用。</summary>
    public bool PasswordPromptSeen { get; private set; }
    public bool OtpPromptSeen { get; private set; }
    public bool SessionEntered { get; private set; }
    public bool AuthRejected { get; private set; }
    /// <summary>认证被拒的具体原因（AuthRejected=true 时非空）。</summary>
    public string? AuthRejectedReason { get; private set; }
    /// <summary>自动填充停止的原因（窗口到期 / 歧义 / 被拒 / 进入会话）；与后续 AuthRejected 可能同时存在。</summary>
    public string? StopReason { get; private set; }
    public string? LastMatchedPattern { get; private set; }

    /// <summary>自动填充是否还允许（窗口到期/歧义/被拒/进入会话之后 = false，永不重开）。</summary>
    public bool AutoFillAllowed { get; private set; } = true;

    /// <summary>是否还允许自动发送凭据（= 允许填充 且 未进入会话 且 未被拒）。写入前要复查它。</summary>
    public bool CanAutoFill => AutoFillAllowed && !SessionEntered && !AuthRejected;

    /// <summary>是否还要继续观察认证结果（进入会话 或 确认被拒 之后 = false）。</summary>
    public bool StillObservingAuth => !SessionEntered && !AuthRejected;

    /// <summary>自动填充硬窗口（秒）：从本次连接开始算；到期只关填充，不判成功也不判失败。</summary>
    public int AutoFillWindowSeconds { get; set; } = 60;

    /// <summary>“像提示”的行要再静默这么久（毫秒）才被确认为提示（调用方用定时器调 Tick()）；0 = 同步模式（仅测试用）。</summary>
    public int PromptSettleMs { get; set; } = 150;

    public bool HasPending => _pending.Count > 0;

    /// <summary>诊断通知（例如“看到密码提示但没存密码 -> 不注入”）；不参与状态。可为 null。</summary>
    public Action<string>? OnNotice { get; set; }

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

    /// <summary>shell 提示符常见结尾字符（可见文本最后一行，Trim 后）。</summary>
    private static readonly char[] ShellPromptEnds = { '$', '#', '>', '%', '~', '❯', '➜', '→', '»', 'λ' };

    /// <summary>「像提示」的行尾：冒号/问号（中英文）。</summary>
    private static readonly char[] PromptPunctEnds = { ':', '：', '?', '？' };

    public LoginFlow(Profile profile, Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _startedAt = _now();
        _hasAuthenticator = profile.HasAuthenticator;
        _hasPassword = !string.IsNullOrEmpty(profile.Password); // 不 Trim：空串/空白串要区分开
        _pwdPatterns = (profile.PasswordPatterns.Count > 0 ? profile.PasswordPatterns : PromptDetector.DefaultPasswordPatterns.ToList())
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        _otpPatterns = (profile.Patterns.Count > 0 ? profile.Patterns : PromptDetector.DefaultPatterns.ToList())
            .Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
    }

    /// <summary>喂一段新输出；返回下一个待执行动作（同一段输出可能产生多个动作，用 NextPending()/HasPending 取完）。</summary>
    public Step Feed(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return NextPending();
        if (!StillObservingAuth) return NextPending();

        _lastDataAt = _now();
        var text = Decode(data);
        var visible = _ansi.Feed(text);
        // 先把这轮可见文本整段并进 _textTail，再做事件判定；判定完没有事件才裁（见 TrimTextTailForScan）。
        // 以前这里是 append 后立刻截到 2048：整段输出 >2048 时，早先的 “Last login”/“Permission denied”
        // 会先被截掉 → 整段喂与分块喂得到不同结论（结果依赖输入分块）。现在「先扫后裁」：
        // 事件一出现（无论在第几个块）当场就判；裁掉的只是「已确认不含可判定事件」的旧前缀。
        if (visible.Length > 0) _textTail += visible;

        // 0) 自动填充硬窗口 —— 先于一切匹配检查。到期只关“填充”；认证结果继续观察（下面 2/3 步照走）。
        if (AutoFillAllowed && (_now() - _startedAt).TotalSeconds >= AutoFillWindowSeconds)
            CloseAutoFill("auto-fill window expired (" + AutoFillWindowSeconds + "s)");

        // 1) 按「事件在输出流里出现的先后」推进状态：在累计可见文本里分别找“最早的拒绝短语”和
        //    “最早的进入会话证据”（Last login 横幅 / shell 提示符行），谁在前谁生效。
        //    不能先查拒绝再看成功——否则同一块里 “Last login … + 登录后远端 Permission denied”
        //    会被先判成认证拒绝，而同一内容拆成两块到达时又会被正确忽略（结果依赖分块）。
        var rej = FindEarliestPhrase(_textTail, AuthRejectedPhrases);
        var sessIdx = SessionEvidenceIndex(_textTail);
        if (sessIdx >= 0 && (rej.Index < 0 || sessIdx < rej.Index))
        {
            EnterSession();
            return NextPending();
        }
        if (rej.Index >= 0)
        {
            Reject("auth rejected: " + rej.Phrase);
            return NextPending();
        }

        // 本轮没判出事件 → 旧前缀里已确认没有可判定事件，可以裁掉（只保留跨块拼短语的尾巴 + 最后一段可见文本）。
        TrimTextTailForScan();

        // 2) 提示分类：只要还在观察认证结果就做。窗口到期 / 自动填充已停时（AutoFillAllowed=false）
        //    ClassifyLine 只认“重复索取已发过的凭据 → 被拒”，绝不发送（观察 ≠ 允许发送）。
        ProcessText(visible);
        return NextPending();
    }

    public Step NextPending() => _pending.Count > 0 ? _pending.Dequeue() : Step.None;

    /// <summary>
    /// 定时器调用：① 硬窗口到期（即使没有任何新输出）→ 关填充；② 候选提示行后面静默够了 → 确认并判定。
    /// </summary>
    public Step Tick()
    {
        if (AutoFillAllowed && (_now() - _startedAt).TotalSeconds >= AutoFillWindowSeconds)
        {
            CloseAutoFill("auto-fill window expired (" + AutoFillWindowSeconds + "s)");
            return NextPending();
        }
        if (!StillObservingAuth) return NextPending();
        if (_candidateLine is null || PromptSettleMs <= 0) return NextPending();
        if (_ansi.HasPending) return NextPending(); // 控制序列还没收完（跨块）→ 保守：先不确认提示
        if ((_now() - _lastDataAt).TotalMilliseconds < PromptSettleMs) return NextPending();

        var line = _candidateLine;
        _candidateLine = null;
        _line = ""; // 这一行已作为提示处理完；后续可见字符从头算（直到下一个换行）
        _lineConsumed = false;
        ClassifyLine(line);
        return NextPending();
    }

    private string Decode(ReadOnlySpan<byte> data)
    {
        int n = _decoder.GetCharCount(data, flush: false);
        if (n <= 0) return "";
        var chars = new char[n];
        _decoder.GetChars(data, chars, flush: false);
        return new string(chars);
    }

    /// <summary>处理“可见文本”（已经过 AnsiTextFilter）：按行拼、找“像提示”的候选/立即判定。</summary>
    private void ProcessText(string text)
    {
        foreach (char c in text)
        {
            if (!StillObservingAuth) return;
            if (c == '\n')
            {
                // 行被换行结束：若它是“像提示且命中关键词”的候选 → 现在可以判定。
                if (_candidateLine is not null)
                {
                    var cand = _candidateLine;
                    _candidateLine = null;
                    _line = "";
                    _lineConsumed = true;
                    ClassifyLine(cand);
                    if (!StillObservingAuth) return;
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
                // 已有候选：后面只允许空白；再来非空白可见字符 = 这一行还在继续（不是提示后的停顿）→ 候选作废。
                if (char.IsWhiteSpace(c)) continue;
                _candidateLine = null;
            }
            if (char.IsWhiteSpace(c)) continue;

            var clean = Program.CleanLine(_line).Trim();
            if (clean.Length == 0 || !EndsWithAny(clean, PromptPunctEnds)) continue;
            if (!MatchesAny(clean)) continue;

            if (PromptSettleMs <= 0)
            {
                // 同步模式（测试用）：到冒号/问号就立即判定。
                _lineConsumed = true;
                ClassifyLine(clean);
                if (!StillObservingAuth) return;
                _line = "";
                _lineConsumed = false;
            }
            else
            {
                // 生产模式：先记候选，等 Tick() 看到后面静默了再判定。
                _candidateLine = clean;
            }
        }
    }

    private bool MatchesAny(string line)
    {
        foreach (var p in _pwdPatterns) if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var p in _otpPatterns) if (line.Contains(p, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>把一“行”当作提示候选统一分类；返回是否被当作提示处理了（产生动作或记了“见过提示”）。</summary>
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
            CloseAutoFill("ambiguous prompt: same line matches both password and OTP patterns -> not injecting anything");
            return true;
        }

        if (isPwd)
        {
            PasswordPromptSeen = true;
            LastMatchedPattern = pwdPat;
            if (!_hasPassword)
            {
                // 档案没保存密码：识别到提示但不自动发（也不发空回车）→ 交给用户手输；
                // 之后的验证码提示照常自动填；重复的密码提示也不当作“自动密码被拒”。
                _textTail = "";
                OnNotice?.Invoke("password-manual");
                return true;
            }
            if (PasswordSent)
            {
                // 已自动发过密码、同种提示又出现 → 服务器没接受（CERN 有时只是再打一遍提示，不打印 Permission denied）。
                Reject("auth rejected: password prompt appeared again after injecting password (wrong password?)");
                return true;
            }
            if (!AutoFillAllowed)
            {
                // 自动填充窗口已过 / 已停填充：仍观察（单次密码提示不是“重复索取”，不算被拒），但绝不再发。
                _textTail = "";
                OnNotice?.Invoke("password-stopped");
                return true;
            }
            _textTail = "";
            PasswordSent = true;
            _pending.Enqueue(Step.SendPassword);
            return true;
        }

        // isOtp
        LastMatchedPattern = otpPat;
        OtpPromptSeen = true;
        if (!_hasAuthenticator)
        {
            _textTail = "";
            OnNotice?.Invoke("otp-manual");
            return true;
        }
        if (OtpSent)
        {
            // 已发过验证码、又出现“像提示”的验证码行 → 认证被拒（普通 announcement 不在此列）。
            // 没有独立证据时不推断“种子过期/时间不同步”等具体原因（R4）；用户文案只说检查当前登录步骤。
            Reject("auth rejected: verification prompt appeared again after injecting code (code rejected)");
            return true;
        }
        if (!AutoFillAllowed)
        {
            // 窗口已过：不再发验证码；单次验证码提示也不算被拒（用户可手动输入）。
            _textTail = "";
            OnNotice?.Invoke("otp-stopped");
            return true;
        }
        _textTail = "";
        OtpSent = true;
        _pending.Enqueue(Step.SendOtp);
        return true;
    }

    /// <summary>关掉自动填充（窗口到期 / 歧义）：只关“填充”；不动 SessionEntered/AuthRejected，继续观察认证结果。</summary>
    private void CloseAutoFill(string reason)
    {
        if (!AutoFillAllowed) return;
        AutoFillAllowed = false;
        StopReason ??= reason;
        _candidateLine = null;
        _line = "";
        _lineConsumed = false;
        _pending.Clear();
        _pending.Enqueue(Step.Stop);
    }

    /// <summary>确认进入会话（正向证据）：关填充、停止观察。</summary>
    private void EnterSession()
    {
        SessionEntered = true;
        if (AutoFillAllowed)
        {
            AutoFillAllowed = false;
            StopReason ??= "session entered";
        }
        _candidateLine = null;
        _pending.Clear();
        _pending.Enqueue(Step.Stop);
    }

    /// <summary>确认认证被拒：记录原因、关填充、停止观察（此后不再把远端输出当认证信号）。</summary>
    private void Reject(string reason)
    {
        if (AuthRejected) return;
        AuthRejected = true;
        AuthRejectedReason = reason;
        if (AutoFillAllowed)
        {
            AutoFillAllowed = false;
            StopReason ??= reason;
        }
        _candidateLine = null;
        _line = "";
        _lineConsumed = false;
        _pending.Clear();
        _pending.Enqueue(Step.Stop);
    }

    private static bool EndsWithAny(string s, char[] ends) => s.Length > 0 && Array.IndexOf(ends, s[^1]) >= 0;

    /// <summary>短语最长长度（跨块拼短语时保留的尾巴长度）。</summary>
    private static readonly int MaxPhraseLen = ComputeMaxPhraseLen();

    private static int ComputeMaxPhraseLen()
    {
        int m = 1;
        foreach (var p in AuthRejectedPhrases) if (p.Length > m) m = p.Length;
        foreach (var p in SessionEnteredPhrases) if (p.Length > m) m = p.Length;
        return m;
    }

    /// <summary>
    /// 在「本轮没判出事件」之后精简 _textTail：保留 (a) 跨块拼短语需要的尾巴 MaxPhraseLen-1 个字符，
    /// (b) 最后 ≥4096 个可见字符（保证“最后一行像 shell 提示符”这类行级证据仍可判断）。
    /// 裁之前已经对**未截断**的整段 _textTail 做过判定 —— 任何已出现的短语 / 成功证据都当场生效了 ——
    /// 所以被裁掉的旧前缀可证明不含可判定事件，裁不裁不影响结论：整段输入与任意分块输入结果一致。
    /// </summary>
    private void TrimTextTailForScan()
    {
        int keep = Math.Max(MaxPhraseLen - 1, 4096);
        if (_textTail.Length > keep) _textTail = _textTail[^keep..];
    }

    /// <summary>在可见文本里找“最早出现的明确认证拒绝短语”：返回 (下标, 短语)，没有则下标 -1。</summary>
    private static (int Index, string? Phrase) FindEarliestPhrase(string text, string[] phrases)
    {
        int best = -1;
        string? bestPhrase = null;
        foreach (var ph in phrases)
        {
            int i = text.IndexOf(ph, StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && (best < 0 || i < best)) { best = i; bestPhrase = ph; }
        }
        return (best, bestPhrase);
    }

    /// <summary>
    /// “进入会话”的正面证据在 text 里最早出现的位置（没有则 -1）：
    ///   · Last login / Last failed login 横幅（sshd 在认证通过后才打印）；
    ///   · 或**某一行**看起来是 shell 提示符（trim 后以 $ # > % ~ ❯ ➜ → » λ 结尾）—— 位置按该行起点算。
    ///     每一行都要看（完整行，以 \n 结束；以及尚未结束的末行 —— 真实 shell 提示符后面没有换行），
    ///     不能只看最后一行：否则 “提示符 → 权限错误 → 提示符”（没有 Last login 横幅）整段到达时
    ///     只剩最后一个提示符作证据（排在 Permission denied 之后 → 误判认证拒绝），
    ///     而同一内容先到第一行时又已经确认进入会话 —— 结果会依赖输入分块。
    ///     判定仍要求“整行以提示符字符结尾”，不是行内任意位置出现 $/#/> 就算。
    /// 认不出的提示符只影响 everHealthy/重连；不会让超时变成功。
    /// 这是文本启发式：一行正文恰好以提示符字符结尾也可能被当成提示符（见 README 已知限制）。
    /// </summary>
    private static int SessionEvidenceIndex(string text)
    {
        int best = -1;
        foreach (var ph in SessionEnteredPhrases)
        {
            int i = text.IndexOf(ph, StringComparison.OrdinalIgnoreCase);
            if (i >= 0 && (best < 0 || i < best)) best = i;
        }

        int pos = 0;
        while (true)
        {
            int nl = text.IndexOf('\n', pos);
            int lineEnd = nl < 0 ? text.Length : nl;
            var line = Program.CleanLine(text[pos..lineEnd]).Trim();
            if (line.Length > 0 && EndsWithAny(line, ShellPromptEnds))
            {
                if (best < 0 || pos < best) best = pos;
            }
            if (nl < 0) break;
            pos = nl + 1;
        }
        return best;
    }
}

/// <summary>
/// 自动填充的“检查 + 写入”原子闸门：状态机一停（进入会话 / 被拒 / 超时 / 连接结束）就取消还没写出去的任务，
/// 并且**真正写入前在锁内复查状态** —— 不能出现“等时间窗的 OTP 任务醒来后把验证码打进已登录终端”。
/// 状态机的 Feed/Tick 与写入共用同一把锁，所以“停止”与“写入”不会交错；
/// 观察状态的后续更新（窗口到期后又看到 Permission denied 等）只改 AuthRejected/AuthRejectedReason，
/// 不会把已关闭的 AutoFillAllowed 重新打开。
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

    /// <summary>在锁内调 flow.Tick()（定时器用：窗口到期 / 确认“提示后静默”的候选行），并取出这轮产生的全部动作。</summary>
    public List<LoginFlow.Step> Tick(LoginFlow flow)
    {
        lock (_gate)
        {
            var list = new List<LoginFlow.Step>();
            // NOTE: _cancelled only closes the *send* permission (TryWrite re-checks it); Tick must keep
            // running in observe mode after auto-fill stopped, otherwise "repeated prompt after timeout"
            // could never be recognised as auth rejection.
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
    /// 在锁内复查状态（未取消 + flow 仍允许填充）后执行写入动作（R3：返回明确写结果）。
    /// 取消/停止 → Cancelled；flow 不再允许 → NotStarted（两者都未调用写入）；否则原样返回写入结果。
    /// </summary>
    public WriteResult TryWrite(LoginFlow flow, Func<WriteResult> write)
    {
        lock (_gate)
        {
            if (_cancelled || Token.IsCancellationRequested) return WriteResult.Cancelled;
            if (!flow.CanAutoFill) return WriteResult.NotStarted;
            var r = write();
            // R3：短写/失败/未知 → 在同一把锁里立刻关闭后续自动写入（禁止对同一份内容重发；
            // 也防止并发排队的下一个请求在“记录失败”与“取消”之间抢写）。
            if (r.Status is WriteStatus.ShortWrite or WriteStatus.Failed or WriteStatus.Unknown)
            {
                _cancelled = true;
                try { _cts.Cancel(); } catch { }
            }
            return r;
        }
    }
}
