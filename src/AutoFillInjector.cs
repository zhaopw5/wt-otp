using System.Text;

namespace Wtop;

/// <summary>
/// 把 LoginFlow 产出的动作接到「发送闸门 + 真实写入」（便于 SelfTest 做“发送集成测试”）：
///   · SendPassword / SendOtp → 后台任务里用 InjectionGate.TryWrite（锁内复查状态）写 runner.WriteInput；
///     OTP 的 _makeOtp 可等待下一个时间窗，且接受取消（状态机一停就取消 → 不写）。
///   · Stop → 取消还没写出去的任务 + 记日志（区分：会话进入 / 认证被拒（含“超时后才观察到拒绝”）/ 超时 / 歧义）。
/// R3 写入结果：AuthRequested{phase=queued} 在排队时记；真正写入后按 WriteResult 记唯一终态
///   AuthDeliveryResult{action=written|short-write|write-failed|cancelled|skipped|unknown}；
///   只有 Complete 记 written（仅表示本地完整写入，不代表远端收到/认证通过/进入目标）。
///   短写/失败/未知后关闭后续自动写入（_gate.Cancel），不对同一内容重发；排队后取消不留下成功记录。
///   生产对象不再保存任何写入字节；测试替身只记录调用次数与是否符合预期。
/// 诊断（docs/01）走 Diag 白名单字段，不写种子/密码/验证码原文、不写提示正文。
/// </summary>
internal sealed class AutoFillInjector
{
    private readonly LoginFlow _flow;
    private readonly InjectionGate _gate = new();
    private readonly Func<byte[], WriteResult> _write;
    private readonly string _password;
    private readonly Func<CancellationToken, string>? _makeOtp;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;
    private readonly Action<string> _error;
    private readonly string? _sessionId;
    private readonly int _attempt;
    private readonly object _handleLock = new();
    private readonly List<Task> _tasks = new();
    private int _requestSeq;

    public AutoFillInjector(LoginFlow flow, string? password, Func<CancellationToken, string>? makeOtp,
        Func<byte[], WriteResult> write,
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

    private void AuthEvent(DiagEvent ev, string auth, string requestId, string? action = null, string? phase = null,
        string? category = null, int? code = null)
    {
        Diag.Event(_sessionId, _attempt, ev, new DiagFields
        {
            Auth = auth,
            AuthKind = auth,
            RequestId = requestId,
            HopId = "unknown",
            Action = action,
            Phase = phase,
            Source = "auth-request",
            ErrorCategory = category,
            ErrorCode = code,
        });
    }

    private static string ActionOf(WriteStatus s) => s switch
    {
        WriteStatus.Complete => "written",
        WriteStatus.ShortWrite => "short-write",
        WriteStatus.Failed => "write-failed",
        WriteStatus.Cancelled => "cancelled",
        WriteStatus.NotStarted => "skipped",
        _ => "unknown",
    };

    /// <summary>每个请求唯一终态：按写结果记一条 AuthDeliveryResult；非完整写入时关闭后续自动写入。</summary>
    private void RecordDelivery(string auth, string requestId, WriteResult r)
    {
        var action = ActionOf(r.Status);
        AuthEvent(DiagEvent.AuthDeliveryResult, auth, requestId, action: action, phase: "result", category: r.ErrorCategory, code: r.ErrorCode);
        switch (r.Status)
        {
            case WriteStatus.Complete:
                _info($"{auth} write complete (local only)");
                break;
            case WriteStatus.ShortWrite:
                _warn($"{auth} write short -> auto-fill disabled for this attempt");
                _gate.Cancel();
                break;
            case WriteStatus.Failed:
                _error($"{auth} write failed ({r.ErrorCategory} errorCode={r.ErrorCode}) -> auto-fill disabled for this attempt");
                _gate.Cancel();
                break;
            case WriteStatus.Cancelled:
                _info($"{auth} write cancelled (auto-fill stopped before write)");
                break;
            case WriteStatus.NotStarted:
                _info($"{auth} write skipped: auto-fill stopped before write");
                break;
            default:
                _warn($"{auth} write result unknown ({r.ErrorCategory} errorCode={r.ErrorCode}) -> auto-fill disabled for this attempt");
                _gate.Cancel();
                break;
        }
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
                    AuthEvent(DiagEvent.AuthRequested, "password", reqId, phase: "queued");
                    _info($"auth request: password (request={reqId}) -> queued");
                    _tasks.Add(Task.Run(() =>
                    {
                        byte[]? b = null;
                        try
                        {
                            b = Encoding.UTF8.GetBytes(_password + "\r");
                            var r = _gate.TryWrite(_flow, () => _write(b));
                            RecordDelivery("password", reqId, r);
                        }
                        catch (Exception ex)
                        {
                            // 写入回调抛异常：无法确认是否已部分写出 → 结果未知，不当作成功、不重发。
                            RecordDelivery("password", reqId, WriteResult.UnknownW(Diag.ErrorCategoryOf(ex), Diag.ErrorCodeOf(ex)));
                        }
                        finally { if (b is not null) Array.Clear(b); }
                    }));
                }
                else if (step == LoginFlow.Step.SendOtp)
                {
                    if (_makeOtp == null) continue;
                    var reqId = NextRequestId();
                    AuthEvent(DiagEvent.AuthRequested, "otp", reqId, phase: "queued");
                    _info($"auth request: otp (request={reqId}) -> queued");
                    _tasks.Add(Task.Run(() =>
                    {
                        byte[]? b = null;
                        try
                        {
                            var code = _makeOtp(_gate.Token);
                            if (string.IsNullOrEmpty(code))
                            {
                                RecordDelivery("otp", reqId, WriteResult.NotStarted);
                                return;
                            }
                            b = Encoding.ASCII.GetBytes(code + "\r");
                            var r = _gate.TryWrite(_flow, () => _write(b));
                            RecordDelivery("otp", reqId, r);
                        }
                        catch (OperationCanceledException)
                        {
                            RecordDelivery("otp", reqId, WriteResult.Cancelled);
                        }
                        catch (Exception ex)
                        {
                            RecordDelivery("otp", reqId, WriteResult.UnknownW(Diag.ErrorCategoryOf(ex), Diag.ErrorCodeOf(ex)));
                        }
                        finally { if (b is not null) Array.Clear(b); }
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
