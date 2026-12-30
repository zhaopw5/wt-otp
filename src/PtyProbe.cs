namespace Wtop;

/// <summary>
/// 诊断命令：用最小的子进程验证 ConPTY 在这个终端里能不能正常工作。
/// 用户在 Windows Terminal 里跑 `wtop probe`，看到 "hello-from-conpty" 和 OK 就说明环境没问题。
/// </summary>
internal static class PtyProbe
{
    public static int Workspace(int columns, int rows)
    {
        using var runner = new PtyRunner { WorkspaceSize = (columns, rows) };
        string app = Path.Combine(AppContext.BaseDirectory, "wtop.exe");
        int code = runner.Run(SshCommandLine.QuoteArg(app) + " " + WorkspaceProtocol.EchoVerb);
        return runner.ExitCodeKnown ? code : 1;
    }

    public static int Echo()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected)
            return 42;
        Console.WriteLine(WorkspaceProtocol.NormalMarker);
        Console.Error.WriteLine(WorkspaceProtocol.ErrorMarker);
        return Console.ReadLine() == WorkspaceProtocol.InputMarker ? 0 : 43;
    }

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
