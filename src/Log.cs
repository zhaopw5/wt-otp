using System.Text;

namespace Wtop;

/// <summary>
/// 统一日志（验收排障用）：写在数据目录的 logs\ 下（app\data\logs），按组件分文件、按大小滚动。
/// 约定：只记事件与状态，绝不记密码、TOTP 种子或验证码原文。
/// 写日志失败不能影响主流程（全部吞掉）。
/// </summary>
public static class Log
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private static readonly object Gate = new();

    /// <summary>日志目录：&lt;数据目录&gt;\logs</summary>
    public static string Dir => Path.Combine(ProfileStore.HomeDir, "logs");

    public static void Info(string component, string message) => Write(component, "INFO ", message);
    public static void Warn(string component, string message) => Write(component, "WARN ", message);
    public static void Error(string component, string message) => Write(component, "ERROR", message);

    /// <summary>写一条日志；component 决定文件名：wtop.log / gui.log / host.log。</summary>
    public static void Write(string component, string level, string message)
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
                var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(file, line, Encoding.UTF8);
            }
        }
        catch
        {
            // 日志写不了也不能影响主流程
        }
    }

    /// <summary>脱敏：只保留前 6 位（核对自己是不是换成了新种子用）。</summary>
    public static string Head(string? s) => string.IsNullOrEmpty(s) ? "-" : s.Length <= 6 ? s : s[..6] + "…";
}
