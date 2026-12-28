namespace Wtop;

/// <summary>退出后的动作：停止 / 自动重试 / 交人工（提示手动重试）。</summary>
public enum RetryAction { Stop, Retry, Manual }

/// <summary>命令类型：只有「明确受支持的交互式 ssh 档案」才允许自动重试与自动代填；其余一律一次性。</summary>
public enum CommandKind { InteractiveSsh, OneShot }

/// <summary>本轮收尾/清理的结果 —— 没有乐观默认：必须显式给出。</summary>
public enum CleanupState { Clean, Failed, Unknown }

/// <summary>最终目标被确认的来源/可信度。只有 Trusted 才算“本轮确认了最终目标”。</summary>
public enum TargetEvidence { Unknown, JumpOnly, TerminalOnly, Trusted }

/// <summary>传输故障证据的来源/可信度。终端文字只是线索（TerminalOnly），不能授权重试。</summary>
public enum FaultTrust { None, TerminalOnly, Trusted }

/// <summary>
/// 一次 attempt 结束时的全部事实（R1 复审后；纯数据、无副作用）。
/// 设计要点（docs/02 2.2 + 复审 R1）：
///   · 终端文本（Last login / shell 提示符）最多算 TerminalOnly：可以停自动填充，但不能证明目标成功、不能授权重试、不能用于稳定时长；
///   · 退出码未知 / 等待失败 / 通道错误是本地失败，不按 0 或 255 处理；
///   · 清理结果必须显式（Clean/Failed/Unknown）——缺省为 Unknown，禁止“默认 Clean”；
///   · 证据必须属于同一 session / attempt / 对应目标；缺失按 Unknown。
/// </summary>
public sealed record RetryFacts
{
    public bool ExitCodeKnown { get; init; }
    public int ExitCode { get; init; }
    public CleanupState Cleanup { get; init; } = CleanupState.Unknown;
    public string? CleanupDetail { get; init; }
    public bool WaitFailed { get; init; }
    public bool ChannelFault { get; init; }
    public TargetEvidence Target { get; init; } = TargetEvidence.Unknown;
    public long? TargetConfirmedAtMs { get; init; }
    public long? DisconnectAtMs { get; init; }
    public string? TransportFault { get; init; }
    public FaultTrust FaultTrust { get; init; } = FaultTrust.None;
    public bool AuthRejected { get; init; }
    public bool AuthOutcomeUnknown { get; init; }
    public bool CredentialTouched { get; init; }
    public bool ManualInput { get; init; }
    public CommandKind CommandKind { get; init; } = CommandKind.OneShot;
    public bool AutoReconnect { get; init; }
    public bool ProfileChanged { get; init; }
    public bool Cancelled { get; init; }
}

public sealed record RetryOutcome(
    RetryAction Action,
    string Reason,
    int DelayMs = 0,
    int RetriesUsed = 0,
    int RetriesLimit = 0,
    int RollingUsed = 0,
    int RollingMax = 0,
    int RollingWindowSec = 0,
    string? Detail = null);

/// <summary>
/// 重试策略（docs/02 首批修补 + R1 复审收紧）。默认：最多 5 次额外启动、等待 2/4/8/16/30 秒、可关的 ±15% 抖动、
/// 连续在线 60 秒才重置连续计数、滚动 10 分钟最多 10 次额外启动。
/// 环境变量：WTOP_RECONNECT=0 总停止；WTOP_RECONNECT_MAX=N（0=旧无限→默认 5 并提示）；WTOP_RETRY_JITTER=0 关抖动。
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

/// <summary>一次自动重试的“预约”。只有当前轮唯一、未取消、未消费的预约才能被消费（见 RetryBudget）。</summary>
public sealed class RetryReservation
{
    internal RetryReservation(int id) { Id = id; }
    public int Id { get; }
}

/// <summary>
/// 重试预算与授权状态（一个 RunProxied 会话一份；线程安全；时钟由调用方注入单调毫秒）。
/// 要点：
///   · 预约（TryReserve）与实际启动（CommitLaunch）分开计数：没真正创建进程不算一次额外启动；
///   · 取消、预约到期、最终许可（TryConsume）在同一把锁下串行 —— 取消优先；同一轮只有一个有效预约；
///   · RecoveryPlanActive 只有“本轮可信目标确认 + 可信暂时传输故障”才能建立；首次只见 255 不建计划；
///   · 稳定时长 = DisconnectAtMs - TargetConfirmedAtMs（同一单调时钟；可信目标确认）；达到 StableResetMs 才重置连续计数。
/// </summary>
public sealed class RetryBudget
{
    private readonly object _lock = new();
    private readonly RetryPolicy _policy;
    private readonly Func<long> _now;
    private readonly Func<double> _rng;
    private readonly List<long> _startTimes = new();
    private int _nextId;
    private int _outstandingId;
    private bool _consumed;
    private bool _cancelled;

    public RetryBudget(RetryPolicy policy, Func<long> nowMs, Func<double>? rng = null)
    {
        _policy = policy;
        _now = nowMs;
        _rng = rng ?? (() => Random.Shared.NextDouble());
    }

    public RetryPolicy Policy => _policy;
    public int ExtraLaunched { get; private set; }
    public int ReservationCount { get; private set; }
    public bool RecoveryPlanActive { get; private set; }
    public long? TrustedConfirmedAtMs { get; private set; }
    public bool Cancelled { get { lock (_lock) return _cancelled; } }
    public bool HasOutstandingReservation { get { lock (_lock) return _outstandingId != 0; } }

    /// <summary>滚动窗口内已发生的额外启动数（窗口 = [now-window, now]，边界包含）。</summary>
    public int RollingUsed(long now)
    {
        lock (_lock)
        {
            long from = now - _policy.RollingWindowMs;
            int n = 0;
            foreach (var t in _startTimes) if (t >= from && t <= now) n++;
            return n;
        }
    }

    /// <summary>预约一次额外启动；受限（连续上限/滚动上限）、已有未消费预约或已取消 → null + denyReason。</summary>
    public RetryReservation? TryReserve(long now, out string denyReason)
    {
        lock (_lock)
        {
            denyReason = "";
            if (_cancelled) { denyReason = "user-cancelled"; return null; }
            if (_outstandingId != 0) { denyReason = "busy"; return null; }
            if (ExtraLaunched + 1 > _policy.MaxExtra) { denyReason = "limit-reached"; return null; }
            if (RollingUsed(now) + 1 > _policy.RollingMaxExtra) { denyReason = "rolling-limit"; return null; }
            _nextId++;
            _outstandingId = _nextId;
            _consumed = false;
            ReservationCount++;
            return new RetryReservation(_nextId);
        }
    }

    /// <summary>最终许可：锁内复查 —— 是当前轮唯一预约、未被消费、未取消。取消与到期同刻 → 取消优先。</summary>
    public bool TryConsume(RetryReservation r, long now)
    {
        lock (_lock)
        {
            if (_cancelled || r.Id != _outstandingId || _consumed) return false;
            _consumed = true;
            return true;
        }
    }

    /// <summary>真正创建了子进程之后调用：此时才记一次额外启动（扣连续计数 + 写入滚动窗口）。</summary>
    public void CommitLaunch(RetryReservation r, long now)
    {
        lock (_lock)
        {
            if (r.Id != _outstandingId || !_consumed) return;
            ExtraLaunched++;
            _startTimes.Add(now);
            var from = now - _policy.RollingWindowMs;
            _startTimes.RemoveAll(t => t < from || t > now);
            _outstandingId = 0;
            _consumed = false;
        }
    }

    /// <summary>预约作废（取消 / 改档 / 创建失败 / 未启用）：不记启动，释放预约。</summary>
    public void AbortReservation(RetryReservation? r)
    {
        lock (_lock)
        {
            if (r is null) return;
            if (r.Id == _outstandingId)
            {
                _outstandingId = 0;
                _consumed = false;
            }
        }
    }

    /// <summary>取消：之后 TryReserve / TryConsume 一律失败（取消优先）。</summary>
    public void Cancel()
    {
        lock (_lock) _cancelled = true;
    }

    private static bool IsTransientFault(string? kind) => kind is "timeout" or "reset" or "brokenpipe" or "closed" or "unreachable";

    /// <summary>本轮结束后的纯决策（不改启动计数，只可能重置连续计数 / 建立恢复计划）。</summary>
    public RetryOutcome Decide(RetryFacts f)
    {
        lock (_lock)
        {
            long now = _now();
            int used = ExtraLaunched;
            int limit = _policy.MaxExtra;
            RetryOutcome M(string reason) => new(RetryAction.Manual, reason, RetriesUsed: used, RetriesLimit: limit);
            RetryOutcome S(string reason) => new(RetryAction.Stop, reason, RetriesUsed: used, RetriesLimit: limit);

            if (f.Cancelled) return S("user-cancelled");
            // 等待失败 / 退出码未知 / 通道错误 → 独立的本地错误（不能按 0 或 255 继续处理）
            if (!f.ExitCodeKnown || f.WaitFailed || f.ChannelFault)
                return new RetryOutcome(RetryAction.Manual, "local-error", RetriesUsed: used, RetriesLimit: limit, Detail: f.CleanupDetail);
            // 停止条件 & 命令资格（docs/02 2.2.1/2.2.2；R1 §二.3 顺序：停止条件 → 命令资格 → … → 清理/故障）
            if (f.ExitCode != 255) return S("exit-code-not-255");
            if (f.AuthRejected) return S("auth-rejected");
            if (f.CommandKind != CommandKind.InteractiveSsh) return S("one-shot-mode");
            if (!f.AutoReconnect) return S("auto-reconnect-off");
            // 清理结果：失败/未确认 → 本地问题，不重开（即使证据再有利）
            if (f.Cleanup == CleanupState.Failed) return M("cleanup-failed");
            if (f.Cleanup == CleanupState.Unknown) return M("cleanup-unconfirmed");
            if (f.ProfileChanged) return M("profile-changed");
            if ((f.CredentialTouched || f.ManualInput) && f.Target != TargetEvidence.Trusted) return M("credentials-unconfirmed");
            if (f.AuthOutcomeUnknown) return M("auth-outcome-unknown");

            // ---- 证据资格：只有两条肯定路径（docs/02 2.2.4 + 复审 R1）----
            bool trustedFault = f.FaultTrust == FaultTrust.Trusted && IsTransientFault(f.TransportFault);
            bool trustedConfirm = f.Target == TargetEvidence.Trusted && f.TargetConfirmedAtMs.HasValue && f.DisconnectAtMs.HasValue;

            bool pathA = trustedConfirm && trustedFault;                       // 本轮确认最终目标在线，随后可信暂时传输中断
            bool pathB = RecoveryPlanActive && trustedFault
                         && !f.CredentialTouched && !f.ManualInput && !f.AuthRejected && !f.AuthOutcomeUnknown; // 同一恢复计划：认证前可信暂时故障

            if (!pathA && !pathB)
            {
                if (f.Target == TargetEvidence.TerminalOnly) return M("terminal-evidence-only");
                if (f.Target == TargetEvidence.JumpOnly) return M("target-unconfirmed");
                if (f.Target == TargetEvidence.Trusted) return M("cause-unconfirmed"); // 声称可信确认但时刻缺失，或故障不是可信暂时类
                if (RecoveryPlanActive) return M("cause-unconfirmed");
                return M("unknown-cause");
            }

            if (pathA)
            {
                RecoveryPlanActive = true;
                TrustedConfirmedAtMs = f.TargetConfirmedAtMs;
                // 稳定时长：失联时刻 - 可信目标确认时刻（同一单调时钟）；未确认/先后矛盾/不完整 → 不重置。
                long c = f.TargetConfirmedAtMs!.Value;
                long d = f.DisconnectAtMs!.Value;
                if (d >= c && d - c >= _policy.StableResetMs) ExtraLaunched = 0;
                used = ExtraLaunched;
            }

            // ---- 次数（结论先于退避）----
            if (ExtraLaunched + 1 > limit) return M("limit-reached");
            int rolling = RollingUsed(now);
            if (rolling + 1 > _policy.RollingMaxExtra)
            {
                return new RetryOutcome(RetryAction.Manual, "rolling-limit", RetriesUsed: used, RetriesLimit: limit,
                    RollingUsed: rolling, RollingMax: _policy.RollingMaxExtra, RollingWindowSec: (int)(_policy.RollingWindowMs / 1000));
            }

            int baseWait = _policy.WaitsMs[Math.Min(ExtraLaunched, _policy.WaitsMs.Length - 1)];
            int wait = baseWait;
            if (_policy.Jitter)
            {
                double r = Math.Clamp(_rng(), 0.0, 1.0);
                wait = (int)Math.Round(baseWait * (1.0 + _policy.JitterRatio * (2.0 * r - 1.0)));
                if (wait < 0) wait = 0;
            }
            string reason = pathA ? "trusted-transport-fault" : "recovery-plan-transient-fault";
            return new RetryOutcome(RetryAction.Retry, reason, DelayMs: wait, RetriesUsed: used, RetriesLimit: limit);
        }
    }

    /// <summary>测试/诊断用：当前连续计数与滚动窗口计数快照。</summary>
    public (int ExtraLaunched, int RollingUsed) Snapshot(long now)
    {
        lock (_lock) return (ExtraLaunched, RollingUsed(now));
    }
}
