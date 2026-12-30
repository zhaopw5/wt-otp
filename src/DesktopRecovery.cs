using System.Globalization;

namespace Wtop;

// Keep the normal command untouched. Recovery uses a separate OpenSSH diagnostic
// stream so terminal output, including a forged login banner, cannot grant a retry.
internal sealed class DesktopRecovery(SshCommandSpec original, string? session, string trace) : IDisposable
{
    private const string Filters = "*:client_status_confirm*:*,*:client_loop():*,*:chan_rcvd_ieof*:*,*:chan_rcvd_oclose*:*,*:client_input_channel_req*:*,*:authmethod_get():*";
    private string? _config;
    private bool _scope;
    private bool _created;

    internal static bool Eligible(SshCommandSpec spec, SshEffectiveConfig? config)
    {
        if (config is not { RecoverySafe: true } || spec.Args.Any(a => a is "-q" or "-v" or "-vv")) return false;
        var decision = SshClassifier.Classify(spec, config);
        return decision.Route == "direct" && decision.AutoFill &&
            (decision.AutoRetry && !config.HasDynamicForward || decision.Reason == "dynamic-interactive" && config.HasDynamicForward);
    }

    internal static bool IsPool(string host)
    {
        string name = host.Split('.')[0].ToLowerInvariant();
        return name.StartsWith("lxtunnel", StringComparison.Ordinal) ||
            name.StartsWith("lxplus", StringComparison.Ordinal) &&
            (name.Length < 9 || !name[6..].All(char.IsAsciiDigit));
    }

    public SshCommandSpec ProbeCommand()
    {
        var options = new List<string> {
            "-o", "StrictHostKeyChecking=yes", "-o", "LogLevel=VERBOSE", "-o", "LogVerbose=" + Filters,
            "-o", "ExitOnForwardFailure=yes", "-o", "ConnectionAttempts=1"
        };
        if (session != null) options.Add("-tt");
        return new SshCommandSpec { Exe = original.Exe, Args = [..options, ..original.Args] };
    }

    public string? Validate(SshEffectiveConfig? config)
    {
        if (!Eligible(original, config) || session != null && !WorkspaceProtocol.ValidSessionName(session))
            return WorkspaceProtocol.RecoveryRefused;
        if (_config != null && _config != config!.ConfigText) return WorkspaceProtocol.Changed;
        _config = config!.ConfigText;
        if (session != null)
        {
            string host = config.HostName!.TrimEnd('.').ToLowerInvariant();
            if (IsPool(host)) return WorkspaceProtocol.PoolRefused;
            _scope = host.StartsWith("lxplus", StringComparison.Ordinal) && host.EndsWith(".cern.ch", StringComparison.Ordinal);
        }
        return null;
    }

    public string Start(bool resume)
    {
        using (new FileStream(trace, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        _created = true;
        var command = ProbeCommand();
        command.Args.InsertRange(0, ["-E", trace]);
        if (session != null)
        {
            // Only a validated name enters this fixed command. Reconnection must
            // never silently replace a lost workspace with a fresh shell.
            command.Args.Add(resume ? "tmux attach-session -t =" + session :
                (_scope ? "systemd-run --scope --user " : "") + "tmux new-session -A -s " + session);
        }
        return SshCommandLine.Render(command);
    }

    public ClientStatus Read(bool peerClosed = false)
    {
        try
        {
            using var file = new FileStream(trace, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (file.Length > 256 * 1024) return new();
            using var reader = new StreamReader(file);
            return ClientStatus.Parse(reader, session != null, peerClosed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }

    public void Dispose()
    {
        if (!_created) return;
        File.Delete(trace);
        _created = false;
    }
}

// Match the selected client events only. A normal channel close without a
// remote exit status also returns 255, as does an explicit "exit 255".
internal sealed class ClientStatus
{
    public bool PromptAllowed { get; private set; }
    public bool Accepted { get; private set; }
    public string? Fault { get; private set; }
    public long OnlineMs { get; private set; }
    public TerminalHint Hint { get; private set; }

    public static ClientStatus Parse(TextReader reader, bool tmux, bool peerClosed)
    {
        var result = new ClientStatus();
        bool authenticated = false, ended = false, noStatus = false;
        string accepted = tmux ? ": exec request accepted on channel " : ": shell request accepted on channel ";
        string? channel = null;
        for (int size = 0; reader.ReadLine() is { } line; )
        {
            if ((size += line.Length + 1) > 256 * 1024) return new();
            if (line.StartsWith("Authenticated to ", StringComparison.Ordinal)) authenticated = true;
            if (line.Contains(":client_loop()") || line.Contains(":client_status_confirm()") || line.Contains("Authenticated to "))
                result.PromptAllowed = false;
            if (line.StartsWith("debug1: ") && line.Contains(":authmethod_get()") && line.Contains(": Next authentication method: "))
                result.PromptAllowed = line.EndsWith(": keyboard-interactive") || line.EndsWith(": password");
            int at = line.LastIndexOf(accepted, StringComparison.Ordinal);
            if (authenticated && line.StartsWith("debug2: ") && line.Contains(":client_status_confirm()") && at >= 0)
            {
                string id = line[(at + accepted.Length)..];
                if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _) || channel != null) return new();
                channel = "channel " + id;
                result.Accepted = true;
            }
            if (channel != null && (line.Contains(channel + ": rcvd ") || line.Contains(channel + " rtype exit-") ||
                line.Contains(":client_loop()") && line.Contains(": Exit status ") && !line.EndsWith(": Exit status -1")))
                ended = true;
            if (channel != null && line.Contains(":client_loop()"))
            {
                if (line.StartsWith("debug1: ") && line.EndsWith(": Exit status -1")) noStatus = true;
                const string duration = " bytes, in ", suffix = " seconds";
                int start = line.LastIndexOf(duration, StringComparison.Ordinal);
                if (start >= 0 && start + duration.Length + suffix.Length < line.Length && line.EndsWith(suffix) &&
                    double.TryParse(line.AsSpan()[(start + duration.Length)..^suffix.Length],
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds) && seconds is >= 0 and < 1e9)
                    result.OnlineMs = (long)(seconds * 1000);
            }
            if (line.StartsWith("Received disconnect ") || line.StartsWith("Disconnected from ") ||
                line.Contains("Killed by signal") || line.Contains("request failed on channel")) ended = true;
            if (line.StartsWith("debug", StringComparison.Ordinal)) continue;
            int tag = line.IndexOf("): ", StringComparison.Ordinal);
            if (tag >= 0 && line.Contains(":client_loop()"))
                line = "client_loop: " + line[(tag + 3)..];
            var hint = WorkspaceProtocol.ErrorHint(line);
            if (hint is TerminalHint.Authentication or TerminalHint.HostKey or TerminalHint.Configuration or TerminalHint.LocalPort)
            {
                result.Hint = hint;
                ended = true;
            }
            if (hint != TerminalHint.None && result.Hint == TerminalHint.None) result.Hint = hint;
            // Pre-login failures are eligible only at the TCP connect stage
            // and only if the retry budget already has an active recovery plan.
            if ((!authenticated && line.StartsWith("ssh: connect to host ")) ||
                (result.Accepted && (line.StartsWith("Timeout, server ") || line.StartsWith("client_loop: ") ||
                    line.StartsWith("ssh_dispatch_run_fatal: ") || line.StartsWith("Connection reset by "))))
                result.Fault = Program.ClassifyTransportFault(line);
        }
        result.PromptAllowed &= !authenticated && !ended && result.Fault == null;
        // A local escape (~.) may also lack a remote status. Only accept an
        // abrupt channel loss corroborated by the client's final peer-close message.
        if (noStatus && !ended && peerClosed) result.Fault = "closed";
        if (ended) result.Fault = null;
        if (result.Hint == TerminalHint.None && result.Fault == "closed") result.Hint = TerminalHint.Closed;
        return result;
    }
}
