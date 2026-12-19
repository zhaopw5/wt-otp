using System.Text;

namespace Wtop;

/// <summary>
/// 把 LoginFlow 产出的动作接到「发送闸门 + 真实写入」（从 Program 里抽出来，便于 SelfTest 做“发送集成测试”）：
///   · SendPassword / SendOtp → 后台任务里用 InjectionGate.TryWrite（锁内复查状态）写 runner.WriteInput；
///     OTP 的 _makeOtp 可等待下一个时间窗，且接受取消（状态机一停就取消 → 不写）。
///   · Stop → 取消还没写出去的任务 + 记日志（区分：会话进入 / 认证被拒（含“超时后才观察到拒绝”）/ 超时 / 歧义）。
/// Writes 记录实际写出的字节（测试断言“写了什么、写了几次”）。
/// </summary>
internal sealed class AutoFillInjector
{
    private readonly LoginFlow _flow;
    private readonly InjectionGate _gate = new();
    private readonly Action<byte[]> _write;
    private readonly string _password;
    private readonly Func<CancellationToken, string> _makeOtp;
    private readonly string _secretMask;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;
    private readonly Action<string> _error;
    private readonly object _handleLock = new();
    private readonly List<Task> _tasks = new();

    /// <summary>实际写出的原始字节（按写入顺序）。</summary>
    public List<byte[]> Writes { get; } = new();

    public AutoFillInjector(LoginFlow flow, string? password, Func<CancellationToken, string> makeOtp, string secretMask,
        Action<byte[]> write,
        Action<string>? info = null, Action<string>? warn = null, Action<string>? error = null)
    {
        _flow = flow;
        _password = password ?? "";
        _makeOtp = makeOtp;
        _secretMask = secretMask;
        _write = write;
        _info = info ?? (_ => { });
        _warn = warn ?? (_ => { });
        _error = error ?? (_ => { });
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
                    _info($"password prompt detected (pattern={_flow.LastMatchedPattern}) -> injecting");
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
                                _info("password injected");
                            else
                                _info("password inject skipped: auto-fill stopped/cancelled before write");
                        }
                        catch (Exception ex) { _error($"password inject failed: {ex.Message}"); }
                    }));
                }
                else if (step == LoginFlow.Step.SendOtp)
                {
                    _info($"otp prompt detected (pattern={_flow.LastMatchedPattern}) -> injecting otp (secret={_secretMask})");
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
                                _info("otp injected");
                            else
                                _info("otp inject skipped: auto-fill stopped/cancelled before write");
                        }
                        catch (OperationCanceledException) { _info("otp inject cancelled (auto-fill stopped before write)"); }
                        catch (Exception ex) { _error($"otp inject failed: {ex.Message}"); }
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
