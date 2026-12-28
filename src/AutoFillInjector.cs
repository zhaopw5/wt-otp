using System.Text;

namespace Wtop;

/// <summary>
/// 把 LoginFlow 产出的动作接到「发送闸门 + 真实写入」（从 Program 里抽出来，便于 SelfTest 做“发送集成测试”）：
///   · SendPassword / SendOtp → 后台任务里用 InjectionGate.TryWrite（锁内复查状态）写 runner.WriteInput；
///     OTP 的 _makeOtp 可等待下一个时间窗，且接受取消（状态机一停就取消 → 不写）。
///   · Stop → 取消还没写出去的任务 + 记日志（区分：会话进入 / 认证被拒（含“超时后才观察到拒绝”）/ 超时 / 歧义）。
/// 诊断（docs/01）：AuthRequested / AuthDeliveryResult 走 Diag（白名单字段，不写种子/密码/验证码原文、不写提示正文）。
/// 人读日志（info/warn/error 回调）只留固定文案与关键词，不再打印种子（哪怕脱敏后的首尾 4 位）。
/// </summary>
internal sealed class AutoFillInjector
{
    private readonly LoginFlow _flow;
    private readonly InjectionGate _gate = new();
    private readonly Action<byte[]> _write;
    private readonly string _password;
    private readonly Func<CancellationToken, string> _makeOtp;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;
    private readonly Action<string> _error;
    private readonly string? _sessionId;
    private readonly int _attempt;
    private readonly object _handleLock = new();
    private readonly List<Task> _tasks = new();
    private int _requestSeq;

    /// <summary>实际写出的原始字节（按写入顺序）。供测试假接收器断言；生产日志不再打印它。</summary>
    public List<byte[]> Writes { get; } = new();

    public AutoFillInjector(LoginFlow flow, string? password, Func<CancellationToken, string> makeOtp,
        Action<byte[]> write,
        Action<string>? info = null, Action<string>? warn = null, Action<string>? error = null,
        string? sessionId = null, int attempt = 0)
    {
        _flow = flow;
        _password = password ?? "";
        _makeOtp = makeOtp;
        _write = write;
        _info = info ?? (_ => { });
        _warn = warn ?? (_ => { });
        _error = error ?? (_ => { });
        _sessionId = sessionId;
        _attempt = attempt;
    }

    public void Feed(ReadOnlySpan<byte> data) => Handle(_gate.Feed(_flow, data));
    public void Tick() => Handle(_gate.Tick(_flow));
    public void Cancel() => _gate.Cancel();

    /// <summary>测试用：等所有已排队的写入任务跑完（返回是否都完成）。</summary>
    public bool WaitIdle(int timeoutMs = 8000)
    {
        Task[] arr;
        lock (_handleLock) arr = _tasks.ToArray();
        try { return Task.WaitAll(arr, timeoutMs); } catch { return false; }
    }

    private string NextRequestId() => "r" + (++_requestSeq);

    private void AuthEvent(DiagEvent ev, string auth, string requestId, string? action = null, Exception? ex = null)
    {
        Diag.Event(_sessionId, _attempt, ev, new DiagFields
        {
            Auth = auth,
            AuthKind = auth,
            RequestId = requestId,
            HopId = "unknown",
            Action = action,
            Source = "auth-request",
            ErrorCategory = ex is null ? null : Diag.ErrorCategoryOf(ex),
            ErrorCode = ex is null ? null : Diag.ErrorCodeOf(ex),
        });
    }

    private void Handle(List<LoginFlow.Step> steps)
    {
        if (steps.Count == 0) return;
        lock (_handleLock)
        {
            foreach (var step in steps)
            {
                if (step == LoginFlow.Step.SendPassword)
                {
                    if (string.IsNullOrEmpty(_password))
                    {
                        // 第二道保险：状态机在未保存密码时不会产生 SendPassword；万一产生了也绝不写空回车。
                        _warn("auto-fill: SendPassword ignored (no saved password) -> nothing written");
                        continue;
                    }
                    var reqId = NextRequestId();
                    AuthEvent(DiagEvent.AuthRequested, "password", reqId);
                    _info($"auth request: password (request={reqId}) -> injecting");
                    _tasks.Add(Task.Run(() =>
                    {
                        try
                        {
                            if (_gate.TryWrite(_flow, () =>
                                {
                                    var b = Encoding.UTF8.GetBytes(_password + "\r");
                                    _write(b);
                                    Writes.Add(b);
                                }))
                            {
                                AuthEvent(DiagEvent.AuthDeliveryResult, "password", reqId, action: "delivered");
                                _info("password injected");
                            }
                            else
                            {
                                AuthEvent(DiagEvent.AuthDeliveryResult, "password", reqId, action: "skipped");
                                _info("password inject skipped: auto-fill stopped/cancelled before write");
                            }
                        }
                        catch (Exception ex)
                        {
                            AuthEvent(DiagEvent.AuthDeliveryResult, "password", reqId, action: "failed", ex: ex);
                            _error($"password inject failed: {Diag.ErrorSummary(ex)}");
                        }
                    }));
                }
                else if (step == LoginFlow.Step.SendOtp)
                {
                    var reqId = NextRequestId();
                    AuthEvent(DiagEvent.AuthRequested, "otp", reqId);
                    _info($"auth request: otp (request={reqId}) -> injecting");
                    _tasks.Add(Task.Run(() =>
                    {
                        try
                        {
                            var code = _makeOtp(_gate.Token);
                            if (_gate.TryWrite(_flow, () =>
                                {
                                    var b = Encoding.ASCII.GetBytes(code + "\r");
                                    _write(b);
                                    Writes.Add(b);
                                }))
                            {
                                AuthEvent(DiagEvent.AuthDeliveryResult, "otp", reqId, action: "delivered");
                                _info("otp injected");
                            }
                            else
                            {
                                AuthEvent(DiagEvent.AuthDeliveryResult, "otp", reqId, action: "skipped");
                                _info("otp inject skipped: auto-fill stopped/cancelled before write");
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            AuthEvent(DiagEvent.AuthDeliveryResult, "otp", reqId, action: "cancelled");
                            _info("otp inject cancelled (auto-fill stopped before write)");
                        }
                        catch (Exception ex)
                        {
                            AuthEvent(DiagEvent.AuthDeliveryResult, "otp", reqId, action: "failed", ex: ex);
                            _error($"otp inject failed: {Diag.ErrorSummary(ex)}");
                        }
                    }));
                }
                else if (step == LoginFlow.Step.Stop)
                {
                    _gate.Cancel(); // 取消还没写出去的注入任务
                    if (_flow.AuthRejected)
                    {
                        var after = _flow.StopReason is not null && _flow.StopReason != _flow.AuthRejectedReason
                            ? $"(observed after auto-fill stopped: {_flow.StopReason}) "
                            : "";
                        _warn($"auth rejected {after}: {_flow.AuthRejectedReason} -> 不再自动重连");
                    }
                    else if (_flow.SessionEntered)
                    {
                        _info($"session entered ({_flow.StopReason}) -> auto-fill disabled");
                    }
                    else
                    {
                        _warn($"auto-fill stopped: {_flow.StopReason}");
                    }
                }
            }
        }
    }
}
