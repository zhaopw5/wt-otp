using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Wtop;

/// <summary>One private pipe pair per window tab. No shell command line is built by the UI.</summary>
public static class WorkspaceProtocol
{
    internal const string CheckVerb = "--workspace-check-v1";
    internal const string EchoVerb = "--console-echo-v1";
    internal const string InputMarker = "probe-input";
    internal const string NormalMarker = "probe-standard-output";
    internal const string ErrorMarker = "probe-standard-error";
    public const string Verb = "--workspace-v1";
    public const int MaxInput = 64 * 1024;
    public const string Visible = "wtop:visible-output";
    public const string Automatic = "wtop:automatic";
    public const string Manual = "wtop:manual";
    public const string HintPrefix = "wtop:hint:";
    public const string Ready = "wtop:pty-ready";
    public const string InputClosed = "wtop:input-closed";
    public const string Pause = "wtop:pause-input";
    public const string RetryPrefix = "wtop:retry:";
    public const string RecoveryRefused = "wtop:recovery-unsupported";
    public const string PoolRefused = "wtop:fixed-host-required";
    public const string Changed = "wtop:settings-changed";
    public const string Limit = "wtop:retry-limit";
    public const string TraceToken = "WTOP_WORKSPACE_TOKEN";
    public const string Refused = "wtop:unsupported-command";

    public static ProcessStartInfo StartInfo(string directory, string sessionId, string profile, int cols, int rows)
    {
        if (!Diag.IsValidSessionId(sessionId) || !ProfileStore.IsValidName(profile) || !ValidSize(cols,rows))
            throw new ArgumentException("Invalid session parameters");
        string root = Path.GetFullPath(directory);
        var start = new ProcessStartInfo(Path.Combine(root,"wtop.exe"))
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string value in new[] { Verb, sessionId, profile, cols.ToString(), rows.ToString() })
            start.ArgumentList.Add(value);
        foreach (var key in new[] { "WT_SESSION","WT_PROFILE_ID","WTOP_TEST_GUI_THROW" })
            start.Environment.Remove(key);
        start.Environment["WTOP_HOME"] = Path.GetFullPath(ProfileStore.HomeDir);
        start.Environment[TraceToken] = Guid.NewGuid().ToString("N");
        return start;
    }

    public static bool ValidSessionName(string name) => name.Length is > 0 and <= 32 &&
        char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string TraceFile(string token)
    {
        if (!Guid.TryParseExact(token, "N", out _)) throw new ArgumentException("Invalid trace token");
        return Path.Combine(Path.GetTempPath(), "wtop-" + token + ".tmp");
    }

    // An isolated, bounded, local check. It uses the workspace pipe and pseudoconsole
    // with a built-in echo client. No profile is loaded and no SSH process is started.
    public static async Task<string> CheckAsync(string directory, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        var token = deadline.Token;
        using var worker = new Process();
        bool started = false;
        try
        {
            worker.StartInfo = StartInfo(directory, Diag.NewSessionId(), "probe", 100, 30);
            worker.StartInfo.ArgumentList[0] = CheckVerb;
            if (!(started = worker.Start())) return "start-failed";
            var output = worker.StandardOutput.ReadToEndAsync(token);
            async Task DrainStatus()
            {
                while (await worker.StandardError.ReadLineAsync(token) is { } line)
                    if (line == InputClosed) worker.StandardInput.Close();
            }
            var status = DrainStatus();
            await worker.StandardInput.BaseStream.WriteAsync(Input(Encoding.UTF8.GetBytes(InputMarker + "\r")), token);
            await worker.WaitForExitAsync(token);
            var text = await output.WaitAsync(token);
            await status.WaitAsync(token);
            if (worker.ExitCode == 42) return "redirected";
            if (!text.Contains(NormalMarker) || !text.Contains(ErrorMarker)) return "output-failed";
            return worker.ExitCode == 0 ? "passed" : "input-failed";
        }
        catch (OperationCanceledException) { return stop.IsCancellationRequested ? "cancelled" : "timeout"; }
        catch (Exception ex)
        {
            Log.Error("gui", "local terminal check: " + Diag.ErrorSummary(ex));
            return "start-failed";
        }
        finally
        {
            try { if (started && !worker.HasExited) worker.Kill(); }
            catch (Exception ex) { Log.Warn("gui", "terminal check cleanup: " + Diag.ErrorSummary(ex)); }
        }
    }

    public static TerminalHint ErrorHint(string line)
    {
        string text = Program.CleanLine(line);
        return TerminalEvidence.Identify(text, Program.ClassifyTransportFault(text));
    }

    public static bool ValidSize(int cols, int rows) => cols is >= 2 and <= 512 && rows is >= 1 and <= 240;

    // A positive size precedes UTF-8 input. Size zero precedes two uint16 dimensions.
    public static byte[] Input(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxInput) throw new ArgumentOutOfRangeException(nameof(bytes));
        var frame = new byte[bytes.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame,bytes.Length);
        bytes.CopyTo(frame.AsSpan(4));
        return frame;
    }

    public static byte[] Resize(int cols, int rows)
    {
        if (!ValidSize(cols,rows)) throw new ArgumentOutOfRangeException(nameof(cols));
        var frame = new byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4),(ushort)cols);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6),(ushort)rows);
        return frame;
    }

    // Only a managed desktop worker can accept a boundary between two SSH processes.
    public static byte[] EndAttempt() => [255, 255, 255, 255];

    public static (byte[]? Data, int Columns, int Rows) Read(Stream stream, bool allowBoundary = false)
    {
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (allowBoundary && count == -1) return (null, 0, 0);
        if (count < 0 || count > MaxInput) throw new InvalidDataException("Invalid frame size");
        if (count > 0)
        {
            var bytes = new byte[count];
            stream.ReadExactly(bytes);
            return (bytes,0,0);
        }
        stream.ReadExactly(header);
        int cols = BinaryPrimitives.ReadUInt16LittleEndian(header);
        int rows = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
        if (!ValidSize(cols,rows)) throw new InvalidDataException("Invalid terminal dimensions");
        return (null,cols,rows);
    }

    public static bool IsSsh(SshCommandSpec? spec)
    {
        if (spec is null || spec.Args.Count == 0) return false;
        if (spec.Exe.Equals("ssh",StringComparison.OrdinalIgnoreCase) ||
            spec.Exe.Equals("ssh.exe",StringComparison.OrdinalIgnoreCase)) return true;
        return Path.IsPathFullyQualified(spec.Exe) &&
               Path.GetFileName(spec.Exe).Equals("ssh.exe",StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanSetKeepAlive(SshCommandSpec? spec) => IsSsh(spec) &&
        !spec!.Args.Any(a => a.Contains("ServerAliveInterval", StringComparison.OrdinalIgnoreCase) ||
                             a.Contains("ServerAliveCountMax", StringComparison.OrdinalIgnoreCase));

    // Opt-in only. Preserve the full original argument vector, including any custom keepalive.
    public static SshCommandSpec WithKeepAlive(SshCommandSpec spec, bool enabled)
    {
        if (!enabled || !CanSetKeepAlive(spec)) return spec;
        return new SshCommandSpec {
            Exe = spec.Exe,
            Args = ["-o", "ServerAliveInterval=30", "-o", "ServerAliveCountMax=6", ..spec.Args]
        };
    }

    internal static SshCommandSpec Resolve(SshCommandSpec spec)
    {
        if (!IsSsh(spec)) throw new ArgumentException("SSH profiles only");
        var exe = Path.IsPathFullyQualified(spec.Exe) ? spec.Exe
            : Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("OpenSSH client unavailable");
        return new SshCommandSpec { Exe = exe, Args = spec.Args };
    }
}
