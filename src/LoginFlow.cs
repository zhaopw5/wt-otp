using System.Text;

namespace Wtop;

/// <summary>
/// 自动登录的「提示识别 + 状态机」。把审查指出的三个问题在结构上解决掉：
///
///   · 一次提示只允许产生一种输入：同一段输出同时命中「密码提示」和「验证码提示」时按歧义处理 ——
///     谁都不填、停掉本轮自动填充（例如 "One-time password:" 同时含 "password:" 和 "one-time password"）。
///   · 区分「认证中」和「已进入会话」：看到登录成功迹象（Last login / shell 提示符）就关掉所有检测器并
///     不再接收任何输出；凭据发出后过一段 grace 还没被拒/没进会话也按已进入会话处理；一直没收到任何提示
///     则到 AutoFillWindowSeconds 自动过期。这样用 SSH 密钥登录（根本没有提示）时不会挂着一颗
///     「看到 password: 就填密码」的雷，远端普通输出（文档、脚本内容）也就不会再诱发误填。
///   · 区分「发了凭据」和「登录成功」：只有确认进入会话才由调用方记 everHealthy；看到认证失败迹象
///     （Permission denied / Authentication failed / 验证码被拒后又出现 2nd factor 提示 …）就
///     置 AuthRejected，调用方据此停止自动重连（不再重发同一套错误凭据、也不再把退避重置回 1 秒）。
///
/// 纯逻辑、不碰 PTY：SelfTest 可以直接喂字节做失败场景测试。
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

    private PromptDetector? _passwordDetector;
    private PromptDetector? _otpDetector;
    private readonly Func<DateTime> _now;
    private readonly DateTime _startedAt;
    private string _textTail = "";
    private DateTime _lastCredentialSentAt;
    private bool _signaledStop;

    public bool PasswordSent { get; private set; }
    public bool OtpSent { get; private set; }
    public bool SessionEntered { get; private set; }
    public bool AuthRejected { get; private set; }
    public string? StopReason { get; private set; }
    public string? LastMatchedPattern { get; private set; }

    /// <summary>还没收到任何提示就超时：这个时长之后关掉自动填充（防“密钥登录/根本没提示”时长期挂着检测器）。</summary>
    public int AutoFillWindowSeconds { get; set; } = 120;

    /// <summary>凭据发出去以后过这么久，没有“认证失败”也没有进会话 → 视为已进入会话（不打印 Last login、提示符也认不出的兜底）。</summary>
    public int PostCredentialGraceSeconds { get; set; } = 10;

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

    public LoginFlow(Profile profile, Func<DateTime>? now = null)
    {
        _now = now ?? (() => DateTime.UtcNow);
        _startedAt = _now();
        if (!string.IsNullOrEmpty(profile.Password))
        {
            _passwordDetector = new PromptDetector(
                profile.PasswordPatterns.Count > 0 ? profile.PasswordPatterns : PromptDetector.DefaultPasswordPatterns)
            {
                // 密码提示可能连续出现（输错重试），冷却时间比验证码短。（同一场仍然最多只填一次，见 Feed。）
                CooldownMs = 1500,
            };
        }
        _otpDetector = new PromptDetector(profile.Patterns);
    }

    public Step Feed(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return Step.None;
        if (SessionEntered || AuthRejected || StopReason is not null) return Step.None;

        var chunkText = Encoding.UTF8.GetString(data);
        _textTail += chunkText;
        if (_textTail.Length > 2048) _textTail = _textTail[^2048..];

        // 1) 认证失败迹象 → 停自动填充；调用方据此也不自动重连
        foreach (var phrase in AuthRejectedPhrases)
        {
            if (_textTail.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                return Reject("auth rejected: " + phrase);
        }
        if (OtpSent && (Contains(_textTail, "2nd factor") || Contains(_textTail, "two-factor") || Contains(_textTail, "two factor")))
            return Reject("auth rejected: 2nd factor prompt appeared again (code rejected / seed outdated)");

        // 2) 登录成功迹象：Last login / shell 提示符 → 关掉所有检测器，之后不再动作
        if (LooksLikeSessionEntered(_textTail))
            return EnterSession("session entered");

        // 3) 提示识别：两种检测器都喂这一块；同时命中 = 歧义 → 谁都不填、停掉自动填充
        bool wantPassword = _passwordDetector?.Feed(data) ?? false;
        bool wantOtp = _otpDetector?.Feed(data) ?? false;

        // 3a) 已经发过这种凭据、同样的提示又出现 → 说明被拒了。CERN 的 lxplus 在密码错时只是把
        //     "(pezhao@lxplus.cern.ch) Password:" 再打一遍（不一定打印 Permission denied），
        //     所以“提示重复出现”本身也要当作认证失败处理，不能当没看见（更不能重发）。
        if (PasswordSent && wantPassword)
            return Reject("auth rejected: password prompt appeared again after injecting password (wrong password?)");
        if (OtpSent && wantOtp)
            return Reject("auth rejected: verification prompt appeared again after injecting code (code rejected / seed outdated?)");

        if (wantPassword && wantOtp)
        {
            LastMatchedPattern = _passwordDetector?.LastMatchedPattern;
            StopReason = "ambiguous prompt: matched both password and OTP patterns -> not injecting anything";
            _passwordDetector = null;
            _otpDetector = null;
            return SignalStop();
        }
        if (wantPassword)
        {
            LastMatchedPattern = _passwordDetector?.LastMatchedPattern;
            // 检测器保留（不再自动填 —— 靠上面的“重复提示 = 被拒”分支处理）；冷却清零以便尽快识别重复提示。
            if (_passwordDetector is not null) _passwordDetector.CooldownMs = 0;
            PasswordSent = true;
            _lastCredentialSentAt = _now();
            _textTail = ""; // 旧提示文字不再参与后续判定（否则 "2nd factor" 旧字样会被当成“验证码被拒”）
            return Step.SendPassword;
        }
        if (wantOtp)
        {
            LastMatchedPattern = _otpDetector?.LastMatchedPattern;
            // 同上：保留检测器用于识别“验证码提示再次出现 = 被拒”，但不会再自动填第二次。
            if (_otpDetector is not null) _otpDetector.CooldownMs = 0;
            OtpSent = true;
            _lastCredentialSentAt = _now();
            _textTail = "";
            return Step.SendOtp;
        }

        // 4) 凭据发出后的兜底：过了 grace 还没被拒、也没再出现提示 → 当作已经进入会话
        if ((PasswordSent || OtpSent) && (_now() - _lastCredentialSentAt).TotalSeconds >= PostCredentialGraceSeconds)
            return EnterSession("session assumed (no rejection after credentials)");

        // 5) 从没收到任何提示就超时 → 关掉自动填充（防密钥登录/无提示场景下长期挂着检测器）
        if (!PasswordSent && !OtpSent && (_now() - _startedAt).TotalSeconds >= AutoFillWindowSeconds)
        {
            StopReason = "auto-fill window expired (no prompt seen)";
            _passwordDetector = null;
            _otpDetector = null;
            return SignalStop();
        }

        return Step.None;
    }

    private Step Reject(string reason)
    {
        AuthRejected = true;
        StopReason = reason;
        _passwordDetector = null;
        _otpDetector = null;
        return SignalStop();
    }

    private Step EnterSession(string reason)
    {
        SessionEntered = true;
        StopReason = reason;
        _passwordDetector = null;
        _otpDetector = null;
        return SignalStop();
    }

    private Step SignalStop()
    {
        if (_signaledStop) return Step.None;
        _signaledStop = true;
        return Step.Stop;
    }

    private static bool Contains(string text, string phrase) =>
        text.Contains(phrase, StringComparison.OrdinalIgnoreCase);

    /// <summary>是否已“进入会话”：Last login 横幅，或最后一行是常见 shell 提示符（以 $ 结尾，或以 # / > 结尾且行里有 @）。</summary>
    private static bool LooksLikeSessionEntered(string text)
    {
        foreach (var ph in SessionEnteredPhrases)
            if (text.Contains(ph, StringComparison.OrdinalIgnoreCase)) return true;

        var tail = text;
        int nl = tail.LastIndexOf('\n');
        if (nl >= 0) tail = tail[(nl + 1)..];
        tail = Program.CleanLine(tail);
        if (tail.Length == 0) return false;
        char c = tail[^1];
        if (c == '$') return true;
        if ((c == '#' || c == '>') && tail.Contains('@')) return true;
        return false;
    }
}
