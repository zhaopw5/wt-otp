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
