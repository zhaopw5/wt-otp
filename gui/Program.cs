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

        Application.Run(new MainForm(openNew, connectName, editName));
        return 0;
    }

    private static void LogCrash(Exception? ex)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n";
        try
        {
            var dir = ProfileStore.HomeDir;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "gui-error.log"), line);
            return;
        }
        catch
        {
            // 数据目录写不了就退到临时目录
        }

        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "wt-otp-gui-error.log"), line);
        }
        catch
        {
            // 日志都写不了就没办法了。
        }
    }
}
