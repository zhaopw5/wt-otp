using System.Windows.Forms;

namespace Wtop.Gui;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // 界面程序没有控制台，崩溃信息落到日志文件里，方便排查。
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash(e.ExceptionObject as Exception);

        try
        {
            var config = ConfigStore.Load();
            I18n.Load(config.Lang);
        }
        catch
        {
            I18n.Load(I18n.FallbackLang);
        }

        bool openNew = false;
        string? connectName = null;
        string? editName = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--new" or "-n") openNew = true;
            if (args[i] is "--connect" or "-c" && i + 1 < args.Length) connectName = args[i + 1];
            if (args[i] is "--edit" or "-e" && i + 1 < args.Length) editName = args[i + 1];
        }

        // R3 测试缝：GUI 启动后由 UI 线程抛出一个受控异常（值应为虚构标记），用于验证 LogCrash 不记录异常原文。
        // 只在标记测试里设置；不改变任何连接行为/能力。
        var throwMarker = Environment.GetEnvironmentVariable("WTOP_TEST_GUI_THROW");
        System.Windows.Forms.Timer? throwTimer = null;
        if (!string.IsNullOrEmpty(throwMarker))
        {
            throwTimer = new System.Windows.Forms.Timer { Interval = 300 };
            throwTimer.Tick += (_, _) =>
            {
                throwTimer!.Stop();
                throwTimer.Dispose();
                throw new InvalidOperationException(throwMarker!);
            };
            throwTimer.Start();
        }

        try
        {
            Application.Run(new MainForm(openNew, connectName, editName));
        }
        finally
        {
            // R3：日志后台写盘 → 退出前有界 Flush（慢盘最多等到超时）。
            try { Wtop.Log.Flush(1500); } catch { }
        }
        return 0;
    }

    /// <summary>R3：崩溃只记有限错误类别 + 安全错误码（不写 ex.Message / ToString / 堆栈 / 路径 / 环境）。</summary>
    private static void LogCrash(Exception? ex)
    {
        var summary = ex is null ? "unknown errorCode=0" : Wtop.Diag.ErrorSummary(ex);
        try { Wtop.Log.Error("gui", "unhandled exception: " + summary); } catch { }
        try { Wtop.Log.Flush(800); } catch { }
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "wt-otp-gui-error.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] unhandled exception: {summary}\n");
        }
        catch
        {
            // 临时文件也写不了就没办法了；主日志已尝试写 logs\gui.log。
        }
    }
}
