using System.Text;
using System.Text.Json;
using Wtop;
using Wtop.Gui;
using ImportStatus = Wtop.ProfileStore.ImportStatus;

if (Path.GetFileName(Environment.ProcessPath) == "ssh.exe" && Environment.GetEnvironmentVariable("WORKSPACE_CHECK_ROOT") is { } scratch)
    return WindowsChecks.RunLocalClient(scratch, args);

if (args.FirstOrDefault() == "--workspace-check-v1")
{
    using var input = Console.OpenStandardInput();
    var data = WorkspaceProtocol.Read(input).Data!;
    if (Encoding.UTF8.GetString(data) != "probe-input\r") return 43;
    Console.Write("probe-standard-output\r\nprobe-standard-error\r\n");
    return 0;
}

if (args.FirstOrDefault() == WorkspaceProtocol.Verb)
{
    // This disposable worker only echoes framed test data. It cannot access a real profile.
    if (args.Length != 5 || Environment.GetEnvironmentVariable("WT_SESSION") != null) return 9;
    Console.Error.WriteLine(WorkspaceProtocol.Automatic);
    Console.Error.WriteLine(WorkspaceProtocol.Ready);
    if (args[2] == "blank")
    {
        Console.Write("\x1b[2J\x1b[H");
        Console.Error.WriteLine(WorkspaceProtocol.HintPrefix + "NoText");
        return 255;
    }
    if (args[2] == "stderr")
    {
        Console.Error.WriteLine("ssh: Could not resolve hostname private-host.invalid: marker");
        Console.Error.WriteLine(WorkspaceProtocol.HintPrefix + "NoText");
        return 255;
    }
    if (args[2] == "refused")
    {
        Console.Error.WriteLine(WorkspaceProtocol.Visible);
        Console.Error.WriteLine(WorkspaceProtocol.HintPrefix + "Refused");
        Console.Write("demo-private-marker: Connection refused");
        return 255;
    }
    using var input = Console.OpenStandardInput();
    if (args[2] is "recover" or "cancel")
    {
        var token = Environment.GetEnvironmentVariable(WorkspaceProtocol.TraceToken)!;
        if (args[2] == "cancel")
        {
            File.WriteAllText(WorkspaceProtocol.TraceFile(token), "test");
            File.WriteAllText("cancel.token", token);
        }
        Console.Error.WriteLine(WorkspaceProtocol.Pause);
        while (WorkspaceProtocol.Read(input, true) is not (null, 0, 0)) { }
        int wait = args[2] == "cancel" ? 30000 : 300;
        Console.Error.WriteLine($"{WorkspaceProtocol.RetryPrefix}{wait}:1:5");
        if (WorkspaceProtocol.Read(input) != (null, 132, 40)) return 93;
        Console.Error.WriteLine(WorkspaceProtocol.Automatic);
        Console.Error.WriteLine(WorkspaceProtocol.Ready);
        while (true)
        {
            var frame = WorkspaceProtocol.Read(input);
            if (frame.Data == null) continue;
            Console.Write(Encoding.UTF8.GetString(frame.Data));
            return 0;
        }
    }
    if (args[2] == "slow")
    {
        // Let a burst accumulate before reading. The latest resize and all
        // keystrokes must arrive, even if the pipe could not keep up.
        await Task.Delay(200);
        var keys = new StringBuilder();
        var size = (Cols: 0, Rows: 0);
        int count = 0;
        while (keys.Length < 60 || size != (351, 93))
        {
            var entry = WorkspaceProtocol.Read(input);
            if (entry.Data != null) keys.Append(Encoding.UTF8.GetString(entry.Data));
            else { count++; size = (entry.Columns, entry.Rows); }
        }
        Console.Error.WriteLine(WorkspaceProtocol.InputClosed);
        if (input.ReadByte() != -1) return 91;
        Console.Write($"final:{size.Cols}x{size.Rows}:{keys}");
        return count < 10000 ? 0 : 92;
    }
    for (;;)
    {
        var frame = WorkspaceProtocol.Read(input);
        if (frame.Data == null) continue;
        string line = Encoding.UTF8.GetString(frame.Data);
        if (line == "exit") return 23;
        Console.Write(args[2] + ":" + line);
        Console.Out.Flush();
    }
}

int total = 0;
void Check(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
    total++;
}

void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { total++; return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

void CheckImports(string home)
{
    foreach (var lang in I18n.SupportedLangs)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "locale", lang + ".json");
        using var labels = JsonDocument.Parse(File.ReadAllBytes(path));
        foreach (var result in Enum.GetValues<ImportStatus>())
        {
            var message = labels.RootElement.GetProperty("gui.import." + result).GetString();
            Check(message != null && string.Format(message, 31).Contains("31"), "localized import status " + result);
        }
    }
    var legacy = Directory.CreateDirectory(Path.Combine(home, "old app", "data", "profiles")).FullName;
    var source = Path.Combine(legacy, "sample.bin");
    var target = Path.Combine(ProfileStore.ProfilesDir, "sample.bin");
    Check(ProfileStore.TryImport(source) == ImportStatus.CannotRead, "missing original");
    Check(ProfileStore.TryImport(Path.Combine(legacy, "sample (1).bin")) == ImportStatus.InvalidFile,
        "copied file with a changed name");
    File.WriteAllBytes(source, new byte[1_048_577]);
    Check(ProfileStore.TryImport(source) == ImportStatus.InvalidFile, "oversized source");
    File.WriteAllBytes(source, new byte[32]);
    Check(ProfileStore.TryImport(source) == ImportStatus.EmptyCopy && !File.Exists(target),
        "never install a zero-filled source");
    var bytes = "opaque sample"u8.ToArray();
    Reject<InvalidDataException>(() => ProfileStore.PublishImport("sample", new byte[bytes.Length]));
    Check(ProfileStore.PublishImport("sample", bytes) == ImportStatus.Imported &&
        File.ReadAllBytes(target).SequenceEqual(bytes), "copy exact bytes");
    Check(ProfileStore.PublishImport("sample", bytes) == ImportStatus.AlreadyHere, "idempotent import");
    Check(ProfileStore.PublishImport("sample", [1, 2]) == ImportStatus.Conflict &&
        File.ReadAllBytes(target).SequenceEqual(bytes), "never overwrite nonzero data");
    File.WriteAllBytes(target, new byte[bytes.Length]);
    Check(!ProfileStore.TryReadSnapshot("sample", out _, out var error) &&
        error == ProfileStore.SnapshotError.EmptyCopy, "detect a damaged import on the first list refresh");
    Check(ProfileStore.PublishImport("sample", bytes) == ImportStatus.Recovered &&
        File.ReadAllBytes(target).SequenceEqual(bytes), "recover a zero-filled previous import");
    var backup = Directory.GetFiles(ProfileStore.ProfilesDir, "sample.bin.*.bak").Single();
    Check(File.ReadAllBytes(backup).SequenceEqual(new byte[bytes.Length]) &&
        Directory.GetFiles(ProfileStore.ProfilesDir, "*.tmp").Length == 0, "preserve only the damaged backup");
    if (OperatingSystem.IsWindows())
    {
        ProfileStore.Save(new Profile { Name = "sample", Command = "ssh example.invalid" });
        File.Move(target, source, overwrite: true);
        var original = File.ReadAllBytes(source);
        Check(ProfileStore.TryImport(source) == ImportStatus.Imported &&
            File.ReadAllBytes(target).SequenceEqual(original), "decryption must not erase published ciphertext");
        Check(ProfileStore.TryImport(source) == ImportStatus.AlreadyHere, "repeat encrypted import");
        File.WriteAllBytes(target, new byte[original.Length]);
        Check(ProfileStore.TryImport(source) == ImportStatus.Recovered &&
            ProfileStore.Load("sample").Command == "ssh example.invalid" &&
            File.ReadAllBytes(source).SequenceEqual(original), "repair and reopen encrypted connection");
        var wrong = Path.Combine(legacy, "wrong.bin");
        File.Copy(source, wrong);
        Check(ProfileStore.TryImport(wrong) == ImportStatus.NameMismatch && !ProfileStore.Exists("wrong"),
            "reject mismatched encrypted names");
    }
    else Console.WriteLine("SKIP Windows encrypted connection import");
}

var home = Directory.CreateTempSubdirectory("workspace-tests-").FullName;
try
{
    Environment.SetEnvironmentVariable("WTOP_HOME", Path.Combine(home, "data"));
    Environment.SetEnvironmentVariable("WT_SESSION", "unrelated-window");
    Environment.SetEnvironmentVariable("WT_PROFILE_ID", "unrelated-profile");
    Environment.SetEnvironmentVariable("WTOP_DIAG", "0");
    var info = WorkspaceProtocol.StartInfo(home, "s-test", "--name", 82, 24);
    Check(info.FileName == Path.Combine(home, "wtop.exe"), "worker path");
    Check(!info.UseShellExecute && info.CreateNoWindow, "no shared window");
    Check(info.RedirectStandardInput && info.RedirectStandardError && info.RedirectStandardOutput,
        "all standard handles must be redirected");
    Check(info.ArgumentList.SequenceEqual(new[] { WorkspaceProtocol.Verb, "s-test", "--name", "82", "24" }),
        "separate arguments");
    Check(!info.Environment.ContainsKey("WT_SESSION") && !info.Environment.ContainsKey("WT_PROFILE_ID"),
        "Terminal identifiers must not leak into child sessions");
    Check(Environment.GetEnvironmentVariable("WT_SESSION") == "unrelated-window", "parent environment unchanged");
    Reject<ArgumentException>(() => WorkspaceProtocol.StartInfo(home, "s-test", "../bad", 80, 25));
    Reject<ArgumentException>(() => WorkspaceProtocol.StartInfo(home, "s/test", "good", 80, 25));
    foreach (string command in new[] { "pwsh -NoProfile", "wt -w 0", "powershell.exe", "cmd /c echo",
        "ssh", "ssh \"broken", "./ssh.exe alias", "ssh.cmd example.invalid" })
        Check(!WorkspaceProtocol.IsSsh(SshCommandLine.TryParse(command)), "refuse " + command);
    Check(WorkspaceProtocol.IsSsh(SshCommandLine.TryParse("ssh -p 2222 user@host")), "ssh accepted");
    Check(WorkspaceProtocol.IsSsh(SshCommandLine.TryParse("SSH.EXE alias")), "Windows case folding");
    var plain = SshCommandLine.TryParse("ssh -D 1080 -p 2222 user@host")!;
    Check(ReferenceEquals(plain, WorkspaceProtocol.WithKeepAlive(plain, new Profile().DesktopKeepAlive)),
        "existing profiles do not change");
    var keep = WorkspaceProtocol.WithKeepAlive(plain, true);
    Check(keep.Args.SequenceEqual(new[] { "-o", "ServerAliveInterval=30", "-o", "ServerAliveCountMax=6" }
        .Concat(plain.Args)), "optional keepalive preserves target, forwarding and port options");
    Check(ReferenceEquals(keep, WorkspaceProtocol.WithKeepAlive(keep, true)), "no duplicate keepalive");
    foreach (string custom in new[] { "-oSERVERALIVEINTERVAL=0", "-o ServerAliveCountMax=9" })
    {
        var spec = SshCommandLine.TryParse("ssh " + custom + " alias")!;
        Check(ReferenceEquals(spec, WorkspaceProtocol.WithKeepAlive(spec, true)), "respect command keepalive");
    }
    var payload = Encoding.UTF8.GetBytes("\u2603\r\n\u001b[A\0");
    using var frames = new SingleByteReader([..WorkspaceProtocol.Input(payload), ..WorkspaceProtocol.Resize(89, 42)]);
    Check(WorkspaceProtocol.Read(frames).Data!.SequenceEqual(payload), "partial reads and binary data");
    Check(WorkspaceProtocol.Read(frames) == (null, 89, 42), "partial resize frame");
    Reject<EndOfStreamException>(() => WorkspaceProtocol.Read(new MemoryStream([1,0,0,0])));
    Reject<InvalidDataException>(() => WorkspaceProtocol.Read(new MemoryStream([0,0,2,0])));
    Reject<InvalidDataException>(() => WorkspaceProtocol.Read(new MemoryStream([255,255,255,255])));
    Reject<InvalidDataException>(() => WorkspaceProtocol.Read(new MemoryStream(new byte[8])));
    Reject<ArgumentOutOfRangeException>(() => WorkspaceProtocol.Resize(513, 10));
    Reject<ArgumentOutOfRangeException>(() => WorkspaceProtocol.Input(new byte[65537]));
    RecoveryChecks.Run(home, Check);

    foreach (var file in new[]{"WorkspaceChecks.dll","WorkspaceChecks.runtimeconfig.json","WorkspaceChecks.deps.json","wtop.dll"})
        File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(home, file));
    var host = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "WorkspaceChecks.exe" : "WorkspaceChecks");
    File.Copy(host, Path.Combine(home, "wtop.exe"));
    if (args is ["--coexist"])
    {
        // Let a terminal integration harness choose which application starts first.
        var tab = new EchoSession("probe", home);
        try
        {
            await tab.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine("READY");
            if (Console.ReadLine() != "check") return 1;
            tab.Write("ping");
            Check(await tab.Expect("probe:ping"), "worker channel while PowerShell is active");
            tab.Write("exit");
            await tab.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(tab.Exit == 23, "worker exited normally");
            Console.WriteLine("PASS");
            return 0;
        }
        finally { if (!tab.Task.IsCompleted) tab.Session.Stop(); }
    }
    CheckImports(home);
    DesktopChecks.Run(home, Check);
    foreach (string name in new[] { "recover", "cancel" })
    {
        var tab = new EchoSession(name, home);
        try
        {
            await tab.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            tab.Write("stale");
            tab.Session.Resize(132, 40);
            if (name == "cancel")
            {
                tab.Session.CancelRetry();
                await tab.Task.WaitAsync(TimeSpan.FromSeconds(3));
                Check(tab.Report.Contains("retryCancelled") && !tab.Restarted.Task.IsCompleted, "cancel during backoff");
                string token = File.ReadAllText(Path.Combine(home, "cancel.token"));
                Check(!File.Exists(WorkspaceProtocol.TraceFile(token)), "forced exit discards temporary trace");
            }
            else
            {
                await tab.Restarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                tab.Write("fresh");
                await tab.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Check(tab.Exit == 0 && await tab.Expect("fresh") && tab.Report.Contains("retries=1"),
                    "same tab resumes with latest dimensions and no stale input");
            }
        }
        finally { if (!tab.Task.IsCompleted) tab.Session.Stop(); }
    }
    var slow = new EchoSession("slow", home);
    try
    {
        await slow.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string keys = string.Concat(Enumerable.Repeat("abcdef", 10));
        for (int i = 0; i < 60000; i++)
        {
            slow.Session.Resize(20 + i % 250, 10 + i % 80);
            if (i % 1000 == 0) slow.Write(keys[i / 1000].ToString());
        }
        slow.Session.Resize(351, 93);
        await slow.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Check(slow.Exit == 0, "rapid resizes coalesced without stopping the worker");
        Check(await slow.Expect("final:351x93:" + keys), "ordered input, last resize and output after stdin closed");
    }
    finally { if (!slow.Task.IsCompleted) slow.Session.Stop(); }

    var blank = new EchoSession("blank", home);
    await blank.Task.WaitAsync(TimeSpan.FromSeconds(12));
    Check(blank.Exit == 255 && blank.Report.Contains("hint=NoText") && blank.Report.Contains("localCheck=passed")
        && blank.Report.Contains("visibleText=False"), "blank exit runs a local check");
    var stderr = new EchoSession("stderr", home);
    await stderr.Task.WaitAsync(TimeSpan.FromSeconds(12));
    Check(stderr.Exit == 255 && stderr.Report.Contains("hint=UnknownHost") && stderr.Report.Contains("extraStderr=True")
        && !stderr.Report.Contains("private-host") && !stderr.Report.Contains("marker"), "redacted stderr fallback");
    var refused = new EchoSession("refused", home);
    await refused.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Check(refused.Exit == 255 && refused.Report.Contains("hint=Refused") && refused.Report.Contains("localCheck=not-run"),
        "visible failure does not retry or probe");
    Check(!refused.Report.Contains("demo-private-marker") && refused.Report.Contains("mode=automatic"),
        "safe copy report excludes terminal text");
    foreach (bool terminalFirst in new[] { true, false })
    {
        string file = Path.Combine(home, "fake-history-" + terminalFirst);
        File.WriteAllText(file, "unchanged");
        using var before = terminalFirst ? File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var first = new EchoSession("first", home);
        var second = new EchoSession("second", home);
        try
        {
            await Task.WhenAll(first.Ready.Task, second.Ready.Task).WaitAsync(TimeSpan.FromSeconds(10));
            using var after = terminalFirst ? null : File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var history = (before ?? after)!;
            Check(history.CanWrite && history.CanRead, "independent file still open");
            first.Session.Resize(147, 42);
            first.Write("A");
            second.Write("B");
            Check(await first.Expect("first:A") && await second.Expect("second:B"), "isolated channels");
            first.Session.Stop();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second.Write("C");
            Check(await second.Expect("second:Bsecond:C"), "other session survives close");
            second.Write("exit");
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(second.Exit == 23, "actual process exit code");
            using var reader = new StreamReader(history);
            Check(reader.ReadToEnd() == "unchanged", "unrelated file unchanged");
        }
        finally
        {
            if (!first.Task.IsCompleted) first.Session.Stop();
            if (!second.Task.IsCompleted) second.Session.Stop();
        }
    }
    Console.WriteLine($"PASS {total} workspace checks using isolated worker processes");
    if (args is ["--windows", var binaries])
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows desktop required");
        await WindowsChecks.RunAsync(home, Path.GetFullPath(binaries));
    }
    return 0;
}
finally
{
    // WebView2 may need a moment to release its temporary browser profile after a simulated crash.
    for (int i = 0; ; i++)
    {
        try { Directory.Delete(home, true); break; }
        catch (IOException) when (i < 40) { await Task.Delay(250); }
        catch (UnauthorizedAccessException) when (i < 40) { await Task.Delay(250); }
    }
}

sealed class SingleByteReader(byte[] bytes) : MemoryStream(bytes)
{
    public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);
}

sealed class EchoSession
{
    public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Restarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TabSession Session;
    public readonly Task Task;
    public int Exit;
    public string Report = "";
    private readonly MemoryStream _buffer = new();

    public EchoSession(string name, string home)
    {
        Session = new(name, home, Receive, _ => {});
        Task = Session.RunAsync(100, 30);
    }

    public void Write(string text) => Session.Enqueue(WorkspaceProtocol.Input(Encoding.UTF8.GetBytes(text)));

    public async Task<bool> Expect(string value)
    {
        for (int i = 0; i < 200; i++)
        {
            lock (_buffer)
                if (Encoding.UTF8.GetString(_buffer.ToArray()) == value) return true;
            await System.Threading.Tasks.Task.Delay(20);
        }
        return false;
    }

    private void Receive(object message)
    {
        var data = JsonSerializer.SerializeToElement(message);
        if (data.GetProperty("id").GetString() != Session.Id) throw new InvalidDataException();
        switch (data.GetProperty("type").GetString())
        {
            case "retrying": Waiting.TrySetResult(); break;
            case "running":
                if (!Ready.TrySetResult()) Restarted.TrySetResult();
                break;
            case "exit":
                Exit = data.GetProperty("code").GetInt32();
                Report = data.GetProperty("report").GetString()!;
                break;
            case "data":
                lock (_buffer) _buffer.Write(data.GetProperty("data").GetBytesFromBase64());
                Session.Acknowledge();
                break;
        }
    }
}
