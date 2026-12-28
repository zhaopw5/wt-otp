using System.Text;
using System.Text.Json;

namespace WtopTestHost;

/// <summary>
/// 测试宿主（R2）：不是产品代码，不引用 wtop。测试脚本把它复制成临时目录里的 ssh.exe 并置于 PATH 最前，
/// 用来独立复核「应用最终传给子进程的 argv 数组」与「模拟交互写入流程」。
///
/// 行为只由环境变量控制（测试专用；生产程序不读取这些变量）：
///   WTOP_TESTHOST_LOG            每次被调用都追加一行 JSON：{"mode":"probe|run","args":[...]}（原样 argv，不含 exe）
///   WTOP_TESTHOST_G              -G 时输出的虚构有效配置，用 | 分行；未设置为默认的普通交互配置；设为 FAIL 时 exit 1
///   WTOP_TESTHOST_MODE           oneshot（默认）| interactive
///   WTOP_TESTHOST_PRINT          oneshot 时先输出的文本（\n / \r 转义）
///   WTOP_TESTHOST_EXIT           退出码（默认 0）
///   WTOP_TESTHOST_EXPECT_PASSWORD interactive 时用于比对的虚构密码（只记布尔结果，绝不记录输入内容）
///   WTOP_TESTHOST_RESULT         interactive 时追加一行 JSON：只含 prompt 名与布尔结果，不含任何输入字节
///
/// 不连接任何主机、不读取用户 SSH 配置、不写 wtop 数据目录。
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
        bool probe = Array.IndexOf(args, "-G") >= 0;

        var logPath = Environment.GetEnvironmentVariable("WTOP_TESTHOST_LOG");
        if (!string.IsNullOrEmpty(logPath))
        {
            try
            {
                var rec = new Dictionary<string, object?> { ["mode"] = probe ? "probe" : "run", ["args"] = args };
                File.AppendAllText(logPath, JsonSerializer.Serialize(rec) + "\n", new UTF8Encoding(false));
            }
            catch { /* 测试宿主不能因记录失败影响行为 */ }
        }

        if (probe) return Probe();

        var mode = Environment.GetEnvironmentVariable("WTOP_TESTHOST_MODE") ?? "oneshot";
        if (string.Equals(mode, "interactive", StringComparison.OrdinalIgnoreCase)) return Interactive();
        return OneShot();
    }

    private static int ExitFromEnv(int fallback = 0)
        => int.TryParse(Environment.GetEnvironmentVariable("WTOP_TESTHOST_EXIT"), out var code) ? code : fallback;

    private static int Probe()
    {
        var g = Environment.GetEnvironmentVariable("WTOP_TESTHOST_G");
        if (string.Equals(g, "FAIL", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.IsNullOrEmpty(g))
            g = "hostname demo.invalid|forwardx11 no|requesttty auto|sessiontype default";
        Console.Out.Write(g.Replace('|', '\n') + "\n");
        Console.Out.Flush();
        return 0;
    }

    private static int OneShot()
    {
        var print = Environment.GetEnvironmentVariable("WTOP_TESTHOST_PRINT");
        if (!string.IsNullOrEmpty(print))
        {
            Console.Out.Write(print.Replace("\\n", "\n").Replace("\\r", "\r"));
            Console.Out.Flush();
        }
        return ExitFromEnv();
    }

    private static string? ReadLineWithin(int ms)
    {
        try
        {
            var t = Task.Run(() => Console.In.ReadLine());
            return t.Wait(ms) ? t.Result : null;
        }
        catch { return null; }
    }

    private static void Result(Dictionary<string, object?> rec)
    {
        var path = Environment.GetEnvironmentVariable("WTOP_TESTHOST_RESULT");
        if (string.IsNullOrEmpty(path)) return;
        try { File.AppendAllText(path, JsonSerializer.Serialize(rec) + "\n", new UTF8Encoding(false)); } catch { }
    }

    private static int Interactive()
    {
        var expectPw = Environment.GetEnvironmentVariable("WTOP_TESTHOST_EXPECT_PASSWORD") ?? "";
        var outw = Console.Out;

        outw.Write("Password: "); outw.Flush();
        var pw = ReadLineWithin(8000);
        Result(new Dictionary<string, object?>
        {
            ["prompt"] = "password", ["got"] = pw is not null,
            ["matched"] = pw is not null && expectPw.Length > 0 && pw.Trim() == expectPw,
        });

        outw.Write("\r\nYour 2nd factor (user): "); outw.Flush();
        var otp = ReadLineWithin(8000);
        Result(new Dictionary<string, object?>
        {
            ["prompt"] = "otp", ["got"] = otp is not null,
            ["sixDigits"] = otp is not null && System.Text.RegularExpressions.Regex.IsMatch(otp.Trim(), @"^\d{6}$"),
        });

        outw.Write("\r\nLast login: Fri Dec 19 13:00:00 2026 from 1.2.3.4\r\n");
        outw.Write("[user@fakehost ~]$ "); outw.Flush();
        Thread.Sleep(700);
        return ExitFromEnv();
    }
}
