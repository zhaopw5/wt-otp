using System.Diagnostics;
using Wtop;

// Run interactively on a Windows desktop. The local test apphost is the only SSH client.
internal static class WindowsChecks
{
    private const string Probe = """
        $ErrorActionPreference = 'Stop'
        if (!(Test-Path -LiteralPath '.isolated-workspace-check')) { throw 'Not in the temporary workspace' }
        $file = Join-Path (Get-Location).Path 'ConsoleHost_history.txt'
        Import-Module PSReadLine -ErrorAction Stop
        Set-PSReadLineOption -HistorySavePath $file
        if ((Get-PSReadLineOption).HistorySavePath -ne $file) { throw 'Unexpected history path' }
        $stream = [System.IO.File]::Open($file, 'OpenOrCreate', 'ReadWrite', 'None')
        try {
            $stream.WriteByte(65)
            $stream.Flush()
            New-Item -Path local.ready -ItemType File | Out-Null
            $deadline = (Get-Date).AddSeconds(60)
            while (!(Test-Path -LiteralPath local.release)) {
                if ((Get-Date) -gt $deadline) { throw 'Test timed out' }
                Start-Sleep -Milliseconds 100
            }
            $stream.WriteByte(66)
        } finally { $stream.Dispose() }
        """;

    public static int RunLocalClient(string root, string[] args)
    {
        if (args.Contains("-G"))
        {
            Console.WriteLine("hostname workstation.invalid\nforwardx11 no\nrequesttty auto\nsessiontype default\ngatewayports no\nbatchmode no");
            return 0;
        }
        if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected ||
            Environment.GetEnvironmentVariable("WT_SESSION") != null ||
            Environment.GetEnvironmentVariable("WT_PROFILE_ID") != null)
            return 42;
        string[] expected = Path.GetFileName(root) == "app"
            ? ["-D", "1080", "workstation.invalid"] : ["workstation.invalid"];
        if (!args.SequenceEqual(expected)) return 44;
        Console.WriteLine("Local workspace regression fixture. No network traffic.");
        File.WriteAllText(Path.Combine(root, "client.ready"), Environment.ProcessId.ToString());
        for (int i = 0; i < 600; i++)
        {
            if (File.Exists(Path.Combine(root, "client.release"))) return 0;
            Thread.Sleep(100);
        }
        return 43;
    }

    public static async Task RunAsync(string home, string bin)
    {
        var channel = await WorkspaceProtocol.CheckAsync(bin, CancellationToken.None);
        if (channel != "passed") throw new InvalidOperationException("Desktop terminal check failed: " + channel);
        Console.WriteLine("PASS redirected desktop worker and all three pseudoconsole streams");
        var fake = Path.Combine(home, "ssh.exe");
        File.Copy(Path.Combine(home, "wtop.exe"), fake);
        var source = new Profile {
            Name = "test", Command = SshCommandLine.QuoteArg(fake) + " workstation.invalid",
            Secret = "JBSWY3DPEHPK3PXP"
        };
        ProfileStore.Save(source);
        var original = Path.Combine(ProfileStore.ProfilesDir, "test.bin");
        var copy = Path.Combine(home, "test.bin");
        File.Move(original, copy);
        if (ProfileStore.Import(copy) != "test" || ProfileStore.Load("test").Command != source.Command)
            throw new InvalidDataException("Encrypted profile import failed");
        try { ProfileStore.Import(copy); throw new InvalidOperationException("Duplicate profile replaced"); }
        catch (IOException) { }
        if (!File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(original)))
            throw new InvalidDataException("Source profile changed");

        foreach (bool terminalFirst in new[] { true, false })
        {
            if (!terminalFirst)
            {
                source.Command = SshCommandLine.QuoteArg(fake) + " -D 1080 workstation.invalid";
                source.Secret = "";
                ProfileStore.Save(source);
                if (ProfileStore.Load(source.Name).HasAuthenticator)
                    throw new InvalidDataException("A plain connection acquired an authenticator");
            }
            var root = Directory.CreateDirectory(Path.Combine(home, terminalFirst ? "terminal" : "app")).FullName;
            string Marker(string file) => Path.Combine(root, file);
            File.WriteAllText(Marker(".isolated-workspace-check"), "");
            var desktop = new ProcessStartInfo(Path.Combine(bin, "wtop-gui.exe"))
            {
                UseShellExecute = false, WorkingDirectory = bin, ArgumentList = { "--connect", "test" }
            };
            desktop.Environment["WT_SESSION"] = "existing-terminal";
            desktop.Environment["WT_PROFILE_ID"] = "existing-profile";
            desktop.Environment["WORKSPACE_CHECK_ROOT"] = root;
            desktop.Environment["WTOP_DIAG"] = "1";
            var shell = new ProcessStartInfo("pwsh.exe")
            {
                UseShellExecute = true, WorkingDirectory = root,
                ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-WorkingDirectory", root, "-Command", Probe }
            };
            Process? local = null, app = null;
            try
            {
                if (terminalFirst)
                {
                    local = Process.Start(shell)!;
                    await WaitForFile(local, Marker("local.ready"));
                }
                app = Process.Start(desktop)!;
                await WaitForFile(app, Marker("client.ready"));
                string expectedMode = terminalFirst ? "interactive-verified" : "dynamic-interactive";
                var logPath = Path.Combine(ProfileStore.HomeDir, "logs", "wtop.log");
                for (int i = 0; ; i++)
                {
                    if (File.Exists(logPath) && File.ReadAllText(logPath).Contains("reason=" + expectedMode)) break;
                    if (i >= 50) throw new InvalidOperationException("Missing expected mode: " + expectedMode);
                    await Task.Delay(100);
                }
                using var remote = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(Marker("client.ready"))));
                if (!terminalFirst)
                {
                    local = Process.Start(shell)!;
                    await WaitForFile(local, Marker("local.ready"));
                }
                if (app.HasExited || local!.HasExited || remote.HasExited)
                    throw new InvalidOperationException("Expected three independent processes");
                if (terminalFirst)
                {
                    File.WriteAllText(Marker("client.release"), "");
                    await remote.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    if (remote.ExitCode != 0) throw new InvalidOperationException("Fake client failed");
                    await Task.Delay(3000);
                    if (!app.CloseMainWindow()) throw new InvalidOperationException("Missing desktop window");
                    await app.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                else
                {
                    // Crash just the test manager. Its worker must release only its own child.
                    app.Kill();
                    await remote.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                File.WriteAllText(Marker("local.release"), "");
                await local.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                if (local.ExitCode != 0 || File.ReadAllText(Marker("ConsoleHost_history.txt")) != "AB")
                    throw new InvalidOperationException("PowerShell lost access to the isolated history file");
                Console.WriteLine(terminalFirst ? "PASS PowerShell first" : "PASS workspace first and manager crash");
            }
            finally
            {
                File.WriteAllText(Marker("client.release"), "");
                File.WriteAllText(Marker("local.release"), "");
                foreach (var p in new[] { local, app })
                {
                    if (p == null) continue;
                    if (!p.WaitForExit(3000)) { p.Kill(); p.WaitForExit(3000); }
                    p.Dispose();
                }
            }
        }
    }

    private static async Task WaitForFile(Process process, string path)
    {
        for (int i = 0; i < 350 && !process.HasExited; i++)
        {
            if (File.Exists(path)) { await Task.Delay(100); return; }
            await Task.Delay(100);
        }
        throw new TimeoutException("Did not observe " + Path.GetFileName(path));
    }
}
