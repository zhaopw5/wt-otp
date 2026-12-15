namespace Wtop;

/// <summary>
/// 诊断命令：用最小的子进程验证 ConPTY 在这个终端里能不能正常工作。
/// 用户在 Windows Terminal 里跑 `wtop probe`，看到 "hello-from-conpty" 和 OK 就说明环境没问题。
/// </summary>
internal static class PtyProbe
{
    public static int Run()
    {
        using var runner = new PtyRunner();
        var captured = new System.Text.StringBuilder();
        runner.OnOutput = (buffer, count) => captured.Append(System.Text.Encoding.UTF8.GetString(buffer, 0, count));

        int exitCode = runner.Run("cmd.exe /c \"echo hello-from-conpty\"");

        var text = captured.ToString();
        bool ok = exitCode == 0 && text.Contains("hello-from-conpty", StringComparison.Ordinal);

        Console.WriteLine();
        Console.WriteLine(ok ? I18n.T("probe.ok") : I18n.T("probe.fail", exitCode));
        Console.WriteLine(I18n.T("probe.host", Conpty.UsingBundled ? "OpenConsole (bundled)" : "conhost (system)"));
        return ok ? 0 : 1;
    }
}
