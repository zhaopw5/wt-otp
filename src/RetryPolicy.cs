namespace Wtop;

/// <summary>退出后的动作：停止 / 自动重试 / 交人工（提示手动重试）。</summary>
public enum RetryAction { Stop, Retry, Manual }

/// <summary>命令类型：只有「明确受支持的交互式 ssh 档案」才允许自动重连与自动代填；其余一律一次性。</summary>
public enum CommandKind { InteractiveSsh, OneShot }

/// <summary>一次 attempt 结束时的全部事实（docs/02）。由调用方从本轮观测填充；纯数据、无副作用。</summary>
public sealed record RetryFacts
{
    public int ExitCode { get; init; }
    /// <summary>profile.AutoReconnect && WTOP_RECONNECT != "0"（统一停止开关）。</summary>
    public bool AutoReconnect { get; init; }
    /// <summary>是否“明确受支持的交互式 ssh 档案”（ssh 模式、无额外参数/远程命令/转发、命令是 ssh …）。</summary>
    public bool Interactive { get; init; }
    /// <summary>本轮确认进入会话（终端证据：Last login / shell 提示符；不是可信目标确认）。</summary>
    public bool SessionEntered { get; init; }
    public bool AuthRejected { get; init; }
    /// <summary>本轮出现过凭据请求 / 已发送或已排队凭据 / 投递结果不明。</summary>
    public bool CredentialTouched { get; init; }
    /// <summary>本轮用户手动输入过（键盘字节转给了子进程）。</summary>
    public bool ManualInput { get; init; }
    /// <summary>档案密文指纹变了 / 被删 / 读不了。</summary>
    public bool ProfileChanged { get; init; }
    /// <summary>旧进程、读写泵、清理是否都确认完成。</summary>
    public bool CleanupOk { get; init; } = true;
    public long LifetimeMs { get; init; }
    /// <summary>历史上曾确认进入过会话（只用于原因码/诊断，不再授权重试）。</summary>
    public bool EverConfirmed { get; init; }
}

public sealed record RetryOutcome(RetryAction Action, string Reason, int DelayMs = 0, int RetriesUsed = 0, int RetriesLimit = 0);

/// <summary>
/// 重试策略（docs/02 首批修补；docs/07 之前为「临时保守模式」：旧后端没有可信传输证据）。
/// 默认值：最多 5 次额外启动（初次不算）、等待 2/4/8/16/30 秒、可关的 ±15% 抖动、连续在线 60 秒才重置连续计数、
/// 滚动 10 分钟最多 10 次额外启动。可用环境变量调：WTOP_RECONNECT=0 总停止、WTOP_RECONNECT_MAX=N（0=旧无限→默认 5 并提示）、
/// WTOP_RETRY_JITTER=0 关抖动。
/// </summary>
public sealed class RetryPolicy
{
    public const string Mode = "conservative";

    public int MaxExtra { get; init; } = 5;
    public int[] WaitsMs { get; init; } = { 2000, 4000, 8000, 16000, 30000 };
    public bool Jitter { get; init; } = true;
    public double JitterRatio { get; init; } = 0.15;
    public long StableResetMs { get; init; } = 60_000;
    public long RollingWindowMs { get; init; } = 600_000;
    public int RollingMaxExtra { get; init; } = 10;

    /// <summary>从环境变量读策略；`note` 非空时要向用户提示（例如旧的 MAX=0 无限被改为有限默认）。</summary>
    public static RetryPolicy FromEnvironment(out string? note)
    {
        note = null;
        int max = 5;
        var raw = Environment.GetEnvironmentVariable("WTOP_RECONNECT_MAX");
        if (!string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out var m))
        {
            if (m == 0)
                note = "原 WTOP_RECONNECT_MAX=0（无限）已改为有限默认：最多 5 次额外启动。要关闭自动重连请用 WTOP_RECONNECT=0。";
            else if (m > 0) max = m;
        }
        bool jitter = Environment.GetEnvironmentVariable("WTOP_RETRY_JITTER") != "0";
        return new RetryPolicy { MaxExtra = max, Jitter = jitter };
    }
}

/// <summary>
/// 重试预算 / 决策（一个 RunProxied 会话一份；纯逻辑，时间用单调毫秒 nowMs，随机源可注入）。
/// 规则顺序（首个命中即止，docs/02 2.2；07 会换成更完整的决策表）：
///   1 清理未确认 → 人工（LocalFailure）
///   2 exit != 255 / 认证被拒 → 停（不自动重试）
///   3 非受支持交互式档案（run / 远程命令 / 转发 / 未知命令）→ 停（只跑一次）
///   4 自动重连关（profile.AutoReconnect=false 或 WTOP_RECONNECT=0）→ 停
///   5 档案指纹变了/不可读 → 人工
///   6 本轮碰过凭据/手工输入 且 本轮未确认进入会话 → 人工（不重复提交）
///   7 之前成功过、本轮只有 255 无成功证据 → 人工（不再用 everHealthy 授权）
///   8 预算：连续计数（连续在线 ≥60s 才重置）超过 MaxExtra → 人工（已达上限）
///   9 滚动窗口（10 分钟）超过 RollingMaxExtra → 人工
///   10 否则 → 自动重试（本轮确认过 → 掉线重连；从未确认过 → 首连重试，都受同一预算）
/// </summary>
public sealed class RetryTracker
{
    private readonly RetryPolicy _policy;
    private readonly Func<long> _nowMs;
    private readonly Func<double> _rng;
    private readonly List<long> _extraStarts = new();
    private int _usedSinceReset;

    public RetryTracker(RetryPolicy policy, Func<long> nowMs, Func<double>? rng = null)
    {
        _policy = policy;
        _nowMs = nowMs;
        _rng = rng ?? (() => Random.Shared.NextDouble());
    }

    public RetryPolicy Policy => _policy;
    public int ExtraUsed => _usedSinceReset;

    /// <summary>当前滚动窗口（RollingWindowMs）内已发生的额外启动数。</summary>
    public int RollingUsed(long nowMs)
    {
        var cutoff = nowMs - _policy.RollingWindowMs;
        int n = 0;
        foreach (var t in _extraStarts) if (t >= cutoff) n++;
        return n;
    }

    /// <summary>开始一次额外启动（真正启动下一轮之前调用）：扣连续预算 + 记滚动窗口。</summary>
    public void NoteExtraStart(long nowMs)
    {
        _usedSinceReset++;
        _extraStarts.Add(nowMs);
        var cutoff = nowMs - _policy.RollingWindowMs;
        _extraStarts.RemoveAll(t => t < cutoff);
    }

    /// <summary>本轮结束后的决定（纯计算；不启动任何东西）。</summary>
    public RetryOutcome Decide(RetryFacts f)
    {
        long now = _nowMs();
        // 连续在线 ≥60 秒 → 重置「连续故障期」的额外启动计数；短暂成功（<60s）不重置。
        if (f.SessionEntered && f.LifetimeMs >= _policy.StableResetMs) _usedSinceReset = 0;

        if (f.ExitCode != 255) return new RetryOutcome(RetryAction.Stop, "exit-code-not-255", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if (f.AuthRejected) return new RetryOutcome(RetryAction.Stop, "auth-rejected", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if (!f.Interactive) return new RetryOutcome(RetryAction.Stop, "one-shot-mode", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if (!f.AutoReconnect) return new RetryOutcome(RetryAction.Stop, "auto-reconnect-off", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        // 旧进程/读写泵/清理没有确认完成 → 不自动重连（docs/02 2.2.6；当前 ConPTY 的泵回收要到 05 才彻底解决）
        if (!f.CleanupOk) return new RetryOutcome(RetryAction.Manual, "cleanup-incomplete", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if (f.ProfileChanged) return new RetryOutcome(RetryAction.Manual, "profile-changed", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if ((f.CredentialTouched || f.ManualInput) && !f.SessionEntered)
            return new RetryOutcome(RetryAction.Manual, "credentials-unconfirmed", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if (!f.SessionEntered && f.EverConfirmed)
            return new RetryOutcome(RetryAction.Manual, "unknown-drop", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);

        // 到了这里：本轮确认过进入会话（sessionEntered）或从未确认过（首连重试）。
        int next = _usedSinceReset + 1;
        if (next > _policy.MaxExtra)
            return new RetryOutcome(RetryAction.Manual, "limit-reached", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
        if (RollingUsed(now) + 1 > _policy.RollingMaxExtra)
            return new RetryOutcome(RetryAction.Manual, "rolling-limit", RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);

        int baseWait = _policy.WaitsMs[Math.Min(_usedSinceReset, _policy.WaitsMs.Length - 1)];
        int wait = baseWait;
        if (_policy.Jitter)
        {
            double r = Math.Clamp(_rng(), 0.0, 1.0);
            wait = (int)Math.Round(baseWait * (1.0 + _policy.JitterRatio * (2.0 * r - 1.0)));
            if (wait < 0) wait = 0;
        }
        string reason = f.SessionEntered ? "session-dropped" : "first-connect-retry";
        return new RetryOutcome(RetryAction.Retry, reason, DelayMs: wait, RetriesUsed: _usedSinceReset, RetriesLimit: _policy.MaxExtra);
    }

    /// <summary>把策略结果转成诊断/提示用的动作 token。</summary>
    public static string ActionToken(RetryAction a) => a switch
    {
        RetryAction.Retry => "retry",
        RetryAction.Manual => "manual",
        _ => "stop",
    };
}
