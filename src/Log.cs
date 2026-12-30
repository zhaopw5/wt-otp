using System.Collections.Concurrent;
using System.Text;

namespace Wtop;

/// <summary>
/// 统一日志（验收排障用）：写在数据目录的 logs\ 下（app\data\logs），按组件分文件、按大小滚动。
/// 约定：只记事件与状态，绝不记密码、TOTP 种子或验证码原文。
/// R3：写入改为「有界队列 + 后台单线程写盘」——调用方（终端 I/O 主循环）只入队，不碰磁盘；
/// 队列满丢日志并计数（丢日志不影响主流程）；Flush 有超时，慢磁盘拖不住退出/输入。
/// </summary>
public static class Log
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private const int QueueCap = 2048;
    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<(string Component, string Line)> Queue = new();
    private static readonly AutoResetEvent HasWork = new(false);
    private static int _pending;
    private static long _dropped;
    private static int _workerStarted;
    private static int _envPaused;

    /// <summary>测试用：暂停 writer 线程（验证入队不阻塞、队列满丢弃计数、Flush 有界）。生产代码不设置。</summary>
    internal static volatile bool WriterPausedForTest;

    /// <summary>测试缝（环境变量 WTOP_TEST_LOG_PAUSE=1）：只暂停文件写入，不改变程序行为/能力。供真实进程验证“慢日志不拖终端”。</summary>
    internal static bool PausedByEnv => Volatile.Read(ref _envPaused) == 1;

    /// <summary>日志目录：&lt;数据目录&gt;\logs</summary>
    public static string Dir => Path.Combine(ProfileStore.HomeDir, "logs");

    /// <summary>因队列满被丢弃的日志条数（测试/诊断用）。</summary>
    public static long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>尚未写完的日志条数（测试用）。</summary>
    public static int PendingCount => Volatile.Read(ref _pending);

    static Log()
    {
        try { _envPaused = Environment.GetEnvironmentVariable("WTOP_TEST_LOG_PAUSE") == "1" ? 1 : 0; } catch { }
    }

    public static void Info(string component, string message) => Write(component, "INFO ", message);
    public static void Warn(string component, string message) => Write(component, "WARN ", message);
    public static void Error(string component, string message) => Write(component, "ERROR", message);

    /// <summary>写一条日志；component 决定文件名：wtop.log / gui.log / host.log。只格式化并入队，不做磁盘 IO。</summary>
    public static void Write(string component, string level, string message)
    {
        try
        {
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
            int q = Interlocked.Increment(ref _pending);
            if (q > QueueCap)
            {
                Interlocked.Decrement(ref _pending);
                Interlocked.Increment(ref _dropped);
                return;
            }
            Queue.Enqueue((component, line));
            EnsureWorker();
            HasWork.Set();
        }
        catch
        {
            // 日志写不了也不能影响主流程
        }
    }

    /// <summary>等队列写完（最多 timeoutMs）。测试/退出前用；超时返回 false，不影响主流程。</summary>
    public static bool Flush(int timeoutMs = 2000)
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref _pending) > 0 && sw.ElapsedMilliseconds < timeoutMs) Thread.Sleep(10);
            return Volatile.Read(ref _pending) == 0;
        }
        catch { return false; }
    }

    private static void EnsureWorker()
    {
        if (Interlocked.Exchange(ref _workerStarted, 1) != 0) return;
        var t = new Thread(Worker) { IsBackground = true, Name = "wtop-log" };
        t.Start();
    }

    private static void Worker()
    {
        while (true)
        {
            try
            {
                if (WriterPausedForTest || PausedByEnv)
                {
                    Thread.Sleep(25);
                    continue;
                }
                int n = 0;
                while (n < 64 && Queue.TryDequeue(out var item))
                {
                    n++;
                    try { Append(item.Component, item.Line); }
                    finally { Interlocked.Decrement(ref _pending); }
                }
                if (n == 0) HasWork.WaitOne();
            }
            catch
            {
                Thread.Sleep(25);
            }
        }
    }

    private static void Append(string component, string line)
    {
        try
        {
            var dir = Dir;
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, component + ".log");
            lock (Gate)
            {
                try
                {
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        var old = file + ".1";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(file, old);
                    }
                }
                catch
                {
                    // 滚动失败不影响写日志
                }
                File.AppendAllText(file, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写不了也不能影响主流程
        }
    }

    /// <summary>脱敏占位符：密钥/密码中间部分用它遮住。</summary>
    public const char MaskChar = '•';

    /// <summary>
    /// 脱敏：只露首尾各 keep 位（默认 4），中间全部遮住（长度保持不变，方便看出换没换过、多长）。
    /// 用于界面、日志、命令行输出，防止截图/日志泄露完整密钥或密码。
    /// 例：JR4XCS3M...CS3M → JR4X••••••••••••••••••••••••CS3M
    /// </summary>
    public static string Mask(string? s, int keep = 4)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s!;
        if (t.Length <= keep * 2) return new string(MaskChar, Math.Max(1, t.Length));
        return t[..keep] + new string(MaskChar, t.Length - keep * 2) + t[^keep..];
    }

    /// <summary>文本里是否带脱敏占位符（说明这是展示用的脱敏值，而不是用户新贴进来的明文）。</summary>
    public static bool HasMask(string? s) => !string.IsNullOrEmpty(s) && s!.IndexOf(MaskChar) >= 0;

    /// <summary>把 otpauth 链接里的 secret=… 值脱敏（其余部分原样）。</summary>
    public static string MaskUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return "";
        return System.Text.RegularExpressions.Regex.Replace(uri!, @"(secret=)([A-Za-z2-7]+)",
            m => m.Groups[1].Value + Mask(m.Groups[2].Value));
    }
}
