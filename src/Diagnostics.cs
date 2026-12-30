using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Wtop;

/// <summary>诊断事件名（白名单）。14 个必备事件 + EvidenceObserved（终端文本证据，source=terminal/trusted=false）。</summary>
public enum DiagEvent
{
    Requested, PlanResolved, ChildStarted, AuthRequested, AuthDeliveryResult, TargetConfirmed,
    EvidenceObserved, TransportFault, PumpEnded, ChildExited, CleanupDone, Decision, RetryScheduled,
    RetryCancelled, Cancelled, SessionEnded, Desktop, ConfigChecked,
}

/// <summary>
/// 诊断事件的字段（白名单，固定字段名；字符串值还会被 Diag.Sanitize 限制成短枚举 token —— 没有传任意文本的入口）。
/// 新增字段必须在这里显式声明；null 字段不写进 JSON。
/// </summary>
public sealed class DiagFields
{
    public string? Target { get; init; }        // 档案名（不是 host / user / IP）
    public string? Auth { get; init; }          // password | otp | none | unknown
    public string? AuthKind { get; init; }      // password | otp | unknown
    public string? Transport { get; init; }     // timeout | reset | closed | refused | unreachable | brokenpipe | unknown | local-error
    public int? ExitCode { get; init; }
    public string? Pump { get; init; }          // drained | timeout | unknown
    public string? Action { get; init; }        // delivered | skipped | cancelled | failed | retry | retry-node | stop | cleanup | dispose | exit
    public string? Reason { get; init; }        // 短枚举 token
    public int? RetriesUsed { get; init; }
    public int? RetriesLimit { get; init; }
    public string? Source { get; init; }        // user | process | terminal | auth-request | os-network | ssh-diag
    public string? ErrorCategory { get; init; } // win32 | io | access | timeout | cancel | exitcode-unknown | ...
    public int? ErrorCode { get; init; }
    public string? HopId { get; init; }         // unknown（01 无法区分哪一跳）
    public string? RequestId { get; init; }
    public string? Phase { get; init; }
    public string? CommandKind { get; init; }   // interactive | oneshot | unknown
    public string? Route { get; init; }         // direct | jump | unknown
    public string? Mode { get; init; }          // conpty | native | unknown
    public bool? Trusted { get; init; }
    public int? WaitMs { get; init; }
    public int? Operation { get; init; }
    public int? Item { get; init; }
    public int? Count { get; init; }
    public long? Bytes { get; init; }
    public long? DurationMs { get; init; }
    public bool? Authenticator { get; init; }
    public bool? SavedPassword { get; init; }
    public bool? Reconnect { get; init; }
    public bool? KeepAlive { get; init; }
    public bool? NamedSession { get; init; }
    public bool? Visible { get; init; }
    public bool? SameFolder { get; init; }
    public long? LastOutputAgoMs { get; init; }
    public bool? AuthRejected { get; init; }
    public bool? SessionEntered { get; init; }
}

/// <summary>
/// 诊断日志（docs/01）：一行一个 JSON 事件，写到 &lt;data&gt;\logs\diag\&lt;sessionId&gt;.jsonl，每会话独立。
/// 约束：
///   · 只接收白名单字段（DiagFields）+ 枚举 token（Diag.Sanitize 会拒绝任意自由文本/中文/路径/IP 之类）；
///   · 每会话独立文件、单文件 1MB 滚动（保留当前 + .1 + .2）、>7 天或超过 50 个会话的文件清理；
///   · 有界队列（1024）：满了丢事件并计数（下一个写入的事件带 dropped=N），写日志失败不阻塞、不抛、不影响退出；
///   · 不是阻塞调用方：Event() 只入队；进程退出/会话结束前可 Flush()（有超时，失败也无所谓）。
/// 关闭开关：环境变量 WTOP_DIAG=0（撤回诊断采集时用；不恢复任何敏感日志）。
/// </summary>
public static class Diag
{
    public const int SchemaVersion = 1;

    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxRotations = 2;       // .1 .2
    private const int MaxSessions = 50;
    private const int QueueCap = 1024;

    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly Regex TokenRe = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.Compiled);
    private static readonly Regex SessionRe = new("^[a-z0-9][a-z0-9-]{3,31}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions JsonOpts = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly ConcurrentQueue<(string Sid, string Line)> Queue = new();
    private static readonly AutoResetEvent HasWork = new(false);
    private static int _queued;
    private static int _dropped;
    private static int _workerStarted;
    private static int _maintDone;
    private static readonly ConcurrentDictionary<string, long> SessionStart = new();
    private static readonly ConcurrentDictionary<string, int> ActiveSessions = new();

    /// <summary>测试用：暂停 writer 线程（验证「队列满 → 丢弃并计数」）。生产代码不设置。</summary>
    internal static volatile bool WorkerPausedForTest;

    public static bool Enabled => Environment.GetEnvironmentVariable("WTOP_DIAG") != "0";

    /// <summary>诊断日志目录：&lt;数据目录&gt;\logs\diag</summary>
    public static string Dir => Path.Combine(ProfileStore.HomeDir, "logs", "diag");

    public static string NewSessionId() => "s-" + Guid.NewGuid().ToString("N")[..8];

    public static bool IsValidSessionId(string? s) => !string.IsNullOrEmpty(s) && SessionRe.IsMatch(s!);

    // The desktop lives across many short-lived workers. Queued records already
    // contain their timestamps, so a finished tab needs no in-memory clock.
    public static void ReleaseSessionClock(string id) => SessionStart.TryRemove(id, out _);

    /// <summary>会话内单调时钟（毫秒，自该 session 首个事件起）。只在本进程内有意义；跨进程用 tsUtc。</summary>
    internal static long ElapsedMs(string sessionId)
    {
        var now = Stopwatch.GetTimestamp();
        var start = SessionStart.GetOrAdd(sessionId, now);
        return (long)((now - start) * 1000.0 / Stopwatch.Frequency);
    }

    /// <summary>登记活动会话（清理维护跳过它）。返回的 scope 在 Dispose 时注销并做一次有界 Flush。</summary>
    public static IDisposable TrackSession(string sessionId)
    {
        if (IsValidSessionId(sessionId)) ActiveSessions[sessionId] = 1;
        return new SessionScope(sessionId);
    }

    private sealed class SessionScope : IDisposable
    {
        private readonly string _sid;
        private int _done;
        public SessionScope(string sid) { _sid = sid; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            try { ActiveSessions.TryRemove(_sid, out _); } catch { }
            try { Flush(1500); } catch { }
        }
    }

    /// <summary>把字符串值限制成短枚举 token；带空格/中文/路径/引号等一律变成 "invalid"（防自由文本混入）。</summary>
    public static string Sanitize(string? v)
    {
        if (string.IsNullOrEmpty(v)) return "";
        return TokenRe.IsMatch(v!) ? v! : "invalid";
    }

    /// <summary>异常 → 类别 + 系统错误码（不写 ex.Message / 堆栈原文）。</summary>
    public static string ErrorSummary(Exception ex) => ErrorCategoryOf(ex) + " errorCode=" + ErrorCodeOf(ex);

    public static string ErrorCategoryOf(Exception ex)
    {
        try
        {
            if (ex is System.ComponentModel.Win32Exception) return "win32";
            if (ex is System.IO.IOException) return "io";
            if (ex is UnauthorizedAccessException) return "access";
            if (ex is TimeoutException) return "timeout";
            if (ex is OperationCanceledException) return "cancel";
            if (ex is ArgumentException) return "argument";
            if (ex is InvalidOperationException) return "invalidop";
            return Sanitize(ex.GetType().Name.Replace("Exception", ""));
        }
        catch { return "unknown"; }
    }

    public static int ErrorCodeOf(Exception ex)
    {
        try
        {
            if (ex is System.ComponentModel.Win32Exception w) return w.NativeErrorCode;
            if (ex is System.IO.IOException io) return unchecked((int)io.HResult);
            if (ex is UnauthorizedAccessException ua) return unchecked((int)ua.HResult);
            return 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 记一个诊断事件。sessionId 无效/未启用/队列满时静默丢弃（满则计数，带在下一个事件上）。
    /// atMs（R3）：事件实际发生时的会话内时间（毫秒）。写盘延迟不改变 elapsedMs；tsUtc 由同一差值回推。
    /// </summary>
    public static void Event(string? sessionId, int attempt, DiagEvent ev, DiagFields? f = null, long? atMs = null)
    {
        if (!Enabled || !IsValidSessionId(sessionId)) return;
        try
        {
            var sid = sessionId!;
            var now = Stopwatch.GetTimestamp();
            var start = SessionStart.GetOrAdd(sid, now);
            var nowElapsed = (long)((now - start) * 1000.0 / Stopwatch.Frequency);
            var elapsedMs = atMs.HasValue ? Math.Max(0, atMs.Value) : nowElapsed;
            var wall = DateTimeOffset.UtcNow;
            if (atMs.HasValue) wall = wall.AddMilliseconds(atMs.Value - nowElapsed);

            var d = new Dictionary<string, object?>();
            d["schema"] = SchemaVersion;
            d["tsUtc"] = wall.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            d["elapsedMs"] = elapsedMs;
            d["sessionId"] = sid;
            d["attempt"] = attempt;
            d["event"] = ev.ToString();

            if (f is not null)
            {
                Put(d, "target", f.Target); Put(d, "auth", f.Auth); Put(d, "authKind", f.AuthKind);
                Put(d, "transport", f.Transport); Put(d, "pump", f.Pump); Put(d, "action", f.Action);
                Put(d, "reason", f.Reason); Put(d, "source", f.Source); Put(d, "errorCategory", f.ErrorCategory);
                Put(d, "hopId", f.HopId); Put(d, "requestId", f.RequestId); Put(d, "phase", f.Phase);
                Put(d, "commandKind", f.CommandKind); Put(d, "route", f.Route); Put(d, "mode", f.Mode);
                if (f.ExitCode.HasValue) d["exitCode"] = f.ExitCode.Value;
                if (f.RetriesUsed.HasValue) d["retriesUsed"] = f.RetriesUsed.Value;
                if (f.RetriesLimit.HasValue) d["retriesLimit"] = f.RetriesLimit.Value;
                if (f.ErrorCode.HasValue) d["errorCode"] = f.ErrorCode.Value;
                if (f.Trusted.HasValue) d["trusted"] = f.Trusted.Value;
                if (f.WaitMs.HasValue) d["waitMs"] = f.WaitMs.Value;
                if (f.Operation.HasValue) d["op"] = f.Operation.Value;
                if (f.Item.HasValue) d["item"] = f.Item.Value;
                if (f.Count.HasValue) d["count"] = f.Count.Value;
                if (f.Bytes.HasValue) d["bytes"] = f.Bytes.Value;
                if (f.DurationMs.HasValue) d["durationMs"] = f.DurationMs.Value;
                if (f.Authenticator.HasValue) d["authenticator"] = f.Authenticator.Value;
                if (f.SavedPassword.HasValue) d["savedPassword"] = f.SavedPassword.Value;
                if (f.Reconnect.HasValue) d["reconnect"] = f.Reconnect.Value;
                if (f.KeepAlive.HasValue) d["keepAlive"] = f.KeepAlive.Value;
                if (f.NamedSession.HasValue) d["namedSession"] = f.NamedSession.Value;
                if (f.Visible.HasValue) d["visible"] = f.Visible.Value;
                if (f.SameFolder.HasValue) d["sameFolder"] = f.SameFolder.Value;
                if (f.LastOutputAgoMs.HasValue) d["lastOutputAgoMs"] = f.LastOutputAgoMs.Value;
                if (f.AuthRejected.HasValue) d["authRejected"] = f.AuthRejected.Value;
                if (f.SessionEntered.HasValue) d["sessionEntered"] = f.SessionEntered.Value;
            }

            // 入队。队列满 → 丢弃并计数；下次成功入队的事件带 dropped=N。
            int q = Interlocked.Increment(ref _queued);
            if (q > QueueCap)
            {
                Interlocked.Decrement(ref _queued);
                Interlocked.Increment(ref _dropped);
                return;
            }
            int dropped = Interlocked.Exchange(ref _dropped, 0);
            if (dropped > 0) d["dropped"] = dropped;

            var line = JsonSerializer.Serialize(d, JsonOpts);
            if (ev == DiagEvent.Desktop) SupportReport.Retain(line);
            Queue.Enqueue((sid, line));
            EnsureWorker();
            HasWork.Set();
        }
        catch
        {
            // 诊断日志失败不能影响主流程
        }
    }

    private static void Put(Dictionary<string, object?> d, string key, string? val)
    {
        if (string.IsNullOrEmpty(val)) return;
        d[key] = Sanitize(val);
    }

    /// <summary>等队列写完（最多 timeoutMs）。测试/退出前用；超时返回 false，不影响主流程。</summary>
    public static bool Flush(int timeoutMs = 2000)
    {
        try
        {
            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref _queued) > 0 && sw.ElapsedMilliseconds < timeoutMs) Thread.Sleep(10);
            return Volatile.Read(ref _queued) == 0;
        }
        catch { return false; }
    }

    private static void EnsureWorker()
    {
        if (Interlocked.Exchange(ref _workerStarted, 1) != 0) return;
        var t = new Thread(() =>
        {
            // R3：目录维护移出调用线程（首次事件只入队；慢磁盘/维护不拖终端关键路径）。
            try { MaintenanceOnce(); } catch { }
            while (true)
            {
                try
                {
                    if (WorkerPausedForTest) { Thread.Sleep(25); continue; }
                    while (Queue.TryDequeue(out var item)) WriteRecord(item.Sid, item.Line);
                    HasWork.WaitOne();
                }
                catch { Thread.Sleep(25); }
            }
        }) { IsBackground = true, Name = "wtop-diag" };
        t.Start();
    }

    private static void WriteRecord(string sid, string line)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var file = Path.Combine(Dir, sid + ".jsonl");
            try
            {
                var fi = new FileInfo(file);
                if (fi.Exists && fi.Length > MaxFileBytes)
                {
                    for (int i = MaxRotations; i >= 1; i--)
                    {
                        var src = i == 1 ? file : file + "." + (i - 1);
                        var dst = file + "." + i;
                        if (File.Exists(dst)) File.Delete(dst);
                        if (File.Exists(src)) File.Move(src, dst);
                    }
                }
            }
            catch { /* 滚动失败不影响写 */ }
            using var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var sw = new StreamWriter(fs, new UTF8Encoding(false));
            sw.Write(line);
            sw.Write('\n');
        }
        catch { /* 写失败吞掉 */ }
        finally { Interlocked.Decrement(ref _queued); }
    }

    private static void MaintenanceOnce()
    {
        if (Interlocked.Exchange(ref _maintDone, 1) != 0) return;
        try { Maintain(Dir, DateTime.UtcNow, new HashSet<string>(ActiveSessions.Keys, StringComparer.Ordinal), MaxSessions, Retention); }
        catch { }
    }

    /// <summary>只允许本产品可证明归属的诊断文件及滚动分片：sessionId（4–32 位小写字母数字连字符）+ .jsonl + 可选 .1/.2。</summary>
    internal static readonly Regex DiagFileRe = new(@"^[a-z0-9][a-z0-9-]{3,31}\.jsonl(\.[12])?$", RegexOptions.Compiled);

    /// <summary>
    /// R3 维护（测试可直接调用，针对临时目录）：
    ///   · 只看严格匹配 DiagFileRe 的普通文件；无关文件、同名前缀、未知后缀、目录、重解析点一律不碰；
    ///   · 跳过活动会话（进程内 active 集合，或组内任何分片最近 2 分钟仍有写入）；
    ///   · 超过留存期（默认 7 天）的归属文件删除；按“会话组”保留最近 maxSessions 组，多出的整组删除；
    ///   · 活动会话永远跳过（也不占 maxSessions 名额）。
    /// 返回删除的文件数。
    /// </summary>
    internal static int Maintain(string dir, DateTime nowUtc, ISet<string>? active, int maxSessions = MaxSessions, TimeSpan? retention = null)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            var cutoff = nowUtc - (retention ?? Retention);
            var recent = nowUtc - TimeSpan.FromMinutes(2);
            var groups = new Dictionary<string, List<(string Path, DateTime Mtime)>>(StringComparer.Ordinal);
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(f);
                if (!DiagFileRe.IsMatch(name)) continue;
                try
                {
                    var attrs = File.GetAttributes(f);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0) continue;
                    var mt = File.GetLastWriteTimeUtc(f);
                    int idx = name.IndexOf(".jsonl", StringComparison.Ordinal);
                    var sid = idx > 0 ? name[..idx] : name;
                    if (!groups.TryGetValue(sid, out var list)) { list = new List<(string, DateTime)>(); groups[sid] = list; }
                    list.Add((f, mt));
                }
                catch { /* 单项读不了就跳过，不当作空文件/空目录 */ }
            }
            bool IsActive(string sid, List<(string Path, DateTime Mtime)> files)
            {
                if (active is not null && active.Contains(sid)) return true;
                foreach (var x in files) if (x.Mtime >= recent) return true;
                return false;
            }

            // 1) 超过留存期
            foreach (var kv in groups)
            {
                if (IsActive(kv.Key, kv.Value)) continue;
                foreach (var x in kv.Value)
                {
                    if (x.Mtime >= cutoff) continue;
                    try { File.Delete(x.Path); deleted++; } catch { }
                }
            }

            // 2) 只留最近 maxSessions 组（活动会话的组永远保留、不占名额）
            var remaining = new List<(string Sid, List<(string Path, DateTime Mtime)> Files, DateTime Newest)>();
            foreach (var kv in groups)
            {
                var alive = kv.Value.Where(x => File.Exists(x.Path)).ToList();
                if (alive.Count == 0) continue;
                remaining.Add((kv.Key, alive, alive.Max(x => x.Mtime)));
            }
            remaining.Sort((a, b) => b.Newest.CompareTo(a.Newest));
            int kept = 0;
            foreach (var g in remaining)
            {
                if (IsActive(g.Sid, g.Files)) continue;
                if (kept < maxSessions) { kept++; continue; }
                foreach (var x in g.Files)
                {
                    try { File.Delete(x.Path); deleted++; } catch { }
                }
            }
        }
        catch { }
        return deleted;
    }
}
