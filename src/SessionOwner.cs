namespace Wtop;

/// <summary>
/// R3：一轮 attempt 的观测顺序与终态事件的唯一所有者。
/// 正常结束 / 异常 / 取消都走这里：每个观测在检测点取时间并立即记下（atMs 可晚于写盘时间），
/// 终态事件（Decision / SessionEnded / RetryCancelled / Cancelled）每个最多一次 —— 不允许同一轮第二条决策。
/// 纯逻辑可测：sink 可注入（null 时只留在 Entries 里），时钟可注入。
/// </summary>
public sealed class SessionOwner
{
    public readonly record struct Entry(DiagEvent Event, DiagFields Fields, long AtMs);

    private readonly object _lock = new();
    private readonly List<Entry> _entries = new();
    private readonly Action<DiagEvent, DiagFields, long>? _sink;
    private readonly Func<long> _now;
    private readonly string _profile;
    private bool _childStarted, _childExit, _outEnd, _inEnd, _joined, _cleanup, _sealed, _decision, _ended, _retryCancelled, _cancelled;
    private bool _outJoined, _inJoined;

    public SessionOwner(string profileName, Func<long> now, Action<DiagEvent, DiagFields, long>? sink = null)
    {
        _profile = profileName ?? "";
        _now = now;
        _sink = sink;
    }

    public IReadOnlyList<Entry> Entries { get { lock (_lock) return _entries.ToArray(); } }
    public bool ChildStartedEmitted { get { lock (_lock) return _childStarted; } }
    public bool ChildExitSeen { get { lock (_lock) return _childExit; } }
    public bool DecisionEmitted { get { lock (_lock) return _decision; } }
    public bool SessionEndedEmitted { get { lock (_lock) return _ended; } }
    public bool OutputEndObserved { get { lock (_lock) return _outEnd; } }
    public bool InputEndObserved { get { lock (_lock) return _inEnd; } }

    private void Emit(DiagEvent ev, DiagFields fields)
    {
        long at = _now();
        lock (_lock) _entries.Add(new Entry(ev, fields, at));
        try { _sink?.Invoke(ev, fields, at); } catch { /* 诊断失败不影响主流程 */ }
    }

    /// <summary>子进程创建成功（在启动泵之前）。重复调用忽略。</summary>
    public void ChildStarted()
    {
        lock (_lock) { if (_sealed || _childStarted) return; _childStarted = true; }
        Emit(DiagEvent.ChildStarted, new DiagFields { Target = _profile, Source = "process" });
    }

    /// <summary>等待子进程结束的实际检测点（WaitForSingleObject 返回 + 尝试取退出码之后立即调用）。</summary>
    public void ChildExitObserved(bool waitOk, bool exitKnown, int exitCode)
    {
        lock (_lock) { if (_sealed || _childExit) return; _childExit = true; }
        Emit(DiagEvent.ChildExited, new DiagFields
        {
            ExitCode = exitKnown ? exitCode : (int?)null,
            ErrorCategory = exitKnown ? null : (waitOk ? "exitcode-unknown" : "wait-failed"),
            Phase = exitKnown ? "exit-known" : "exit-unknown",
            Source = "process",
        });
    }

    /// <summary>输出通道实际结束（EOF / 读失败 / 关闭伪控制台导致的正常收尾）。status: eof | read-failed | closed。</summary>
    public void OutputEnded(string status)
    {
        lock (_lock) { if (_sealed || _outEnd) return; _outEnd = true; }
        Emit(DiagEvent.PumpEnded, new DiagFields { Pump = "output", Phase = "end", Action = status, Source = "process" });
    }

    /// <summary>输入通道实际结束（EOF / 读失败）。status: eof | read-failed。</summary>
    public void InputEnded(string status)
    {
        lock (_lock) { if (_sealed || _inEnd) return; _inEnd = true; }
        Emit(DiagEvent.PumpEnded, new DiagFields { Pump = "input", Phase = "end", Action = status, Source = "process" });
    }

    /// <summary>Join 的观察结果（在 Join 返回后立即调用）：joined=在时限内确认结束；timeout=未确认（不代表已结束）。</summary>
    public void PumpJoined(bool outputJoined, bool inputJoined)
    {
        lock (_lock)
        {
            if (_sealed || _joined) return;
            _joined = true; _outJoined = outputJoined; _inJoined = inputJoined;
        }
        Emit(DiagEvent.PumpEnded, new DiagFields { Pump = "output", Phase = "join", Action = outputJoined ? "joined" : "timeout", Source = "process" });
        Emit(DiagEvent.PumpEnded, new DiagFields { Pump = "input", Phase = "join", Action = inputJoined ? "joined" : "timeout", Source = "process" });
    }

    /// <summary>回收（timer/injector 已封住、runner.Dispose 已尝试）之后的清理结果。cleanup 必须是显式状态。</summary>
    public void CleanupDone(CleanupState cleanup, bool disposeFailed)
    {
        bool outJ, inJ;
        lock (_lock)
        {
            if (_sealed || _cleanup) return;
            _cleanup = true; outJ = _outJoined; inJ = _inJoined;
        }
        Emit(DiagEvent.CleanupDone, new DiagFields
        {
            Action = cleanup switch { CleanupState.Clean => "dispose", CleanupState.Failed => "failed", _ => "unconfirmed" },
            Pump = (outJ && inJ) ? "drained" : "timeout",
            Phase = "cleanup",
            Source = "process",
            ErrorCategory = cleanup switch
            {
                CleanupState.Failed => disposeFailed ? "dispose-failed" : "local-error",
                CleanupState.Unknown => "unconfirmed",
                _ => null,
            },
        });
    }

    /// <summary>
    /// 封口：之后不再接受观测回调。子进程确实启动过、但某通道到此时没有观察到结束 → 记 action=not-observed
    /// （“未观察到”不是成功结束；也没有 timeout 事件冒充结束）。
    /// </summary>
    public void Seal()
    {
        bool started, outEnd, inEnd;
        lock (_lock)
        {
            if (_sealed) return;
            _sealed = true; started = _childStarted; outEnd = _outEnd; inEnd = _inEnd;
        }
        if (!started) return;
        if (!outEnd) Emit(DiagEvent.PumpEnded, new DiagFields { Pump = "output", Phase = "end", Action = "not-observed", Source = "process" });
        if (!inEnd) Emit(DiagEvent.PumpEnded, new DiagFields { Pump = "input", Phase = "end", Action = "not-observed", Source = "process" });
    }

    /// <summary>唯一最终决策：每个 attempt 最多一条；写入后返回 true，重复调用返回 false 且不写第二条。</summary>
    public bool Decide(RetryOutcome outcome)
    {
        lock (_lock) { if (_decision || _ended) return false; _decision = true; }
        Emit(DiagEvent.Decision, new DiagFields
        {
            Action = outcome.Action switch { RetryAction.Retry => "retry", RetryAction.Manual => "manual", _ => "stop" },
            Reason = outcome.Reason,
            RetriesUsed = outcome.RetriesUsed,
            RetriesLimit = outcome.RetriesLimit,
            Target = _profile,
            Source = "process",
        });
        return true;
    }

    /// <summary>会话结束（终态）：每个 attempt 最多一条；必须在清理与 Decision 之后由所有者发。</summary>
    public bool Ended(string reason, bool exitKnown, int exitCode, string action = "stop", string source = "process")
    {
        lock (_lock) { if (_ended) return false; _ended = true; }
        Emit(DiagEvent.SessionEnded, new DiagFields
        {
            Action = action,
            Reason = reason,
            ExitCode = exitKnown ? exitCode : (int?)null,
            Source = source,
        });
        return true;
    }

    /// <summary>等待期间改档/取消等：撤销预约用会话级事件（带原预约 ID 与原因），不是第二条 Decision。</summary>
    public bool RetryCancelled(string reason, string requestId, string source)
    {
        lock (_lock) { if (_retryCancelled || _ended) return false; _retryCancelled = true; }
        Emit(DiagEvent.RetryCancelled, new DiagFields { Action = "cancel", Reason = reason, RequestId = requestId, Source = source });
        return true;
    }

    /// <summary>用户取消（等待期间 Ctrl+C 等）。</summary>
    public bool Cancelled(string reason, string source)
    {
        lock (_lock) { if (_cancelled || _ended) return false; _cancelled = true; }
        Emit(DiagEvent.Cancelled, new DiagFields { Action = "cancel", Reason = reason, Source = source });
        return true;
    }
}
