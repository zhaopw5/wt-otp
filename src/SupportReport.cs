using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wtop;

// A shareable timeline built only from structured events. Never concatenate raw logs,
// renderer data, file paths, exception messages, command lines or terminal output.
public static class SupportReport
{
    private static readonly string Run = "ui-" + Guid.NewGuid().ToString("N")[..8];
    private static readonly Queue<string> Recent = new();
    private static int _sequence;
    private static readonly Regex Id = new(@"\A(?:ui|s)-[a-f0-9]{8}\z");
    private static readonly Regex FileName = new(@"\A(?:ui|s)-[a-f0-9]{8}\.jsonl(?:\.[12])?\z");
    private static readonly HashSet<string> Labels = new("""
        app startup ready merged native default custom shutdown failure crash view frame settings
        list refresh found loaded unreadable lookup missing add edit save delete validate
        accepted declined cancelled saved removed invalid name command session authenticator
        link secret empty disabled enabled changed conflict import select selected read decrypt
        match prepare existing write verify result complete start end failed unexpected
        filename oversize data-profiles profiles-folder other-folder
        connect request refused unsupported workspaceBusy worker started running visible
        exit close retrying restart cancel cancelRetry check passed input output extra-stderr
        startFailed transportFailed retryCancelled recoveryRefused fixedHost settingsChanged
        retryLimit missingClient tab-closed pipe-failed gui-start-failed worker-start-failed
        gui cli process terminal auth-request ssh-diag user os-network manual automatic
        password otp received initiated interactive oneshot unknown conpty direct jump proxy-command
        queued written short-write write-failed skipped result cancelled dispose cleanup unconfirmed
        joined timeout drained eof closed brokenpipe reset unreachable broken-pipe error stop retry
        exit-known exit-unknown session-entered terminal-summary password-manual otp-manual
        password-stopped otp-stopped auth-rejected auth-outcome-unknown auto-reconnect-off
        cause-unconfirmed cleanup-failed cleanup-unconfirmed config-batchmode config-forwardx11
        config-remote-command config-requesttty-no config-session-type config-unknown
        credentials-unconfirmed dynamic-interactive dynamic-manual exit-code-not-255
        interactive-verified jump-manual limit-reached local-error not-observed one-shot-mode
        profile-changed proxy-command-manual recovery-plan-transient-fault rolling-limit
        target-unconfirmed terminal-evidence-only trusted-transport-fault unknown-cause
        unsupported-command unsupported-dynamic-bind unsupported-option user-cancelled
        win32 io access argument invalidop invalid not-run join transport-error output-error
        start-failed redirected input-failed output-failed wait-failed exitcode-unknown dispose-failed
        conservative client-missing read-failed probe-timeout probe-start-failed probe-output-too-large
        probe-unparsable probe-error-io probe-error-win32 probe-error-access probe-error-invalidop
        bad-boundary bad-o-option bad-port empty-destination empty-o-option empty-option-value
        extra-arguments missing-destination missing-option-value not-ssh remote-command unknown-o-option
        unparsable-command unsupported-dynamic-bind unknown-drop
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
        .Concat(Enum.GetNames<ProfileStore.ImportStatus>())
        .Concat(Enum.GetNames<ProfileStore.SnapshotError>())
        .Concat(Enum.GetNames<TerminalHint>()), StringComparer.Ordinal);

    public static int Begin(string action)
    {
        int op = Interlocked.Increment(ref _sequence);
        Note(action, "start", op: op);
        return op;
    }

    public static void Note(string action, string phase, string? reason = null, int? op = null,
        int? item = null, int? count = null, long? bytes = null, bool? sameFolder = null,
        Profile? settings = null, string? session = null, Exception? error = null, int? exit = null,
        long? duration = null, bool? visible = null, string? mode = null)
    {
        if (!Diag.Enabled) return;
        Diag.Event(session ?? Run, 0, DiagEvent.Desktop, new DiagFields
        {
            Source = "gui", Action = action, Phase = phase, Reason = reason, Operation = op,
            Item = item, Count = count, Bytes = bytes, SameFolder = sameFolder, Mode = mode,
            Authenticator = settings?.HasAuthenticator,
            SavedPassword = settings == null ? null : !string.IsNullOrEmpty(settings.Password),
            Reconnect = settings?.DesktopReconnect, KeepAlive = settings?.DesktopKeepAlive,
            NamedSession = settings == null ? null : settings.DesktopTmuxSession != null,
            ErrorCategory = error == null ? null : Diag.ErrorCategoryOf(error),
            ErrorCode = error == null ? null : Diag.ErrorCodeOf(error),
            ExitCode = exit, DurationMs = duration, Visible = visible
        });
    }

    // Keep recent desktop actions available even if the data folder is read-only.
    internal static void Retain(string line)
    {
        lock (Recent)
        {
            if (Recent.Count == 192) Recent.Dequeue();
            Recent.Enqueue(line);
        }
    }

    public static string Build(string? focus = null)
    {
        if (focus == null || !Id.IsMatch(focus)) focus = null;
        string header = $"wt-otp {typeof(Diag).Assembly.GetName().Version} build={typeof(Diag).Module.ModuleVersionId:N} " +
            $"os={Environment.OSVersion.Version} runtime={Environment.Version} " +
            $"utc={DateTime.UtcNow:O} focus={focus ?? "recent"} detailed={Diag.Enabled}";
        if (!Diag.Enabled) return header;

        var lines = new HashSet<string>(StringComparer.Ordinal);
        int errors = 0;
        bool limited = false;
        void Add(string line)
        {
            try { if (Format(line) is { } formatted) lines.Add(formatted); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            { errors++; }
        }
        string[] recent;
        lock (Recent) recent = Recent.ToArray();
        foreach (string line in recent) Add(line);
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-7);
            var files = new DirectoryInfo(Diag.Dir).EnumerateFiles("*.jsonl*")
                .Where(f => FileName.IsMatch(f.Name) && (f.Attributes & FileAttributes.ReparsePoint) == 0
                    && f.LastWriteTimeUtc >= cutoff)
                .OrderByDescending(f => f.LastWriteTimeUtc).ToArray();
            var chosen = files.Where(f => f.Name.StartsWith("ui-")).Take(3)
                .Concat(files.Where(f => f.Name.StartsWith("s-")).Take(10))
                .Concat(files.Where(f => focus != null && f.Name.StartsWith(focus + "."))).Distinct().ToArray();
            limited = chosen.Length < files.Length;
            foreach (var file in chosen)
            {
                try
                {
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    long end = stream.Length;
                    int size = (int)Math.Min(end, 65536);
                    stream.Position = end - size;
                    var data = new byte[size];
                    stream.ReadExactly(data);
                    var records = Encoding.UTF8.GetString(data).Split('\n');
                    if (end > size) limited = true;
                    foreach (var record in records.Skip(end > size ? 1 : 0))
                        if (record.Length is > 0 and <= 4096) Add(record);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors++; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors++; }

        var ordered = lines.OrderBy(l => l[..24], StringComparer.Ordinal).ToArray();
        var keep = ordered.TakeLast(180);
        if (focus != null) keep = keep.Union(ordered.Where(l => l.Contains(" " + focus + " ")).TakeLast(96));
        var output = keep.OrderBy(l => l[..24], StringComparer.Ordinal).ToArray();
        return header + $" events={output.Length} readErrors={errors} limited={limited || output.Length < lines.Count} " +
            $"logDropped={Log.DroppedCount}\r\n" + string.Join("\r\n", output);
    }

    private static string? Format(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var row = doc.RootElement;
        var sid = row.GetProperty("sessionId").GetString();
        var stamp = row.GetProperty("tsUtc").GetString();
        var kind = row.GetProperty("event").GetString();
        if (sid == null || !Id.IsMatch(sid) || kind == null || !Enum.IsDefined(typeof(DiagEvent), kind)
            || !DateTime.TryParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)) return null;
        var result = new StringBuilder($"{stamp} {sid} {kind}");
        foreach (var field in row.EnumerateObject())
        {
            var value = field.Value;
            switch (field.Name)
            {
                case "attempt" or "op" or "item" or "count" or "bytes" or "durationMs" or "exitCode"
                    or "retriesUsed" or "retriesLimit" or "errorCode" or "waitMs" or "dropped" or "lastOutputAgoMs":
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
                        result.Append($" {field.Name}={number}");
                    break;
                case "authenticator" or "savedPassword" or "keepAlive" or "reconnect" or "namedSession"
                    or "visible" or "sameFolder" or "trusted" or "sessionEntered" or "authRejected":
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        result.Append($" {field.Name}={value.GetBoolean()}");
                    break;
                case "requestId":
                    if (value.GetString() is { } request && Regex.IsMatch(request, @"\A(?:r|res-)[0-9]{1,5}\z"))
                        result.Append($" request={request}");
                    break;
                case "action" or "phase" or "reason" or "source" or "mode" or "auth" or "route"
                    or "transport" or "pump" or "commandKind" or "errorCategory":
                    if (value.GetString() is { } label && (Labels.Contains(label) ||
                        field.Name == "reason" && Regex.IsMatch(label, @"\Aprobe-exit--?\d{1,10}\z")))
                        result.Append($" {field.Name}={label}");
                    break;
            }
        }
        return result.ToString();
    }
}
