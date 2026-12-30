using System.Diagnostics;
using System.Threading.Channels;

namespace Wtop.Gui;

// A tab owns one hidden worker. All UI callbacks run on the form's synchronization context.
internal sealed class TabSession(string name, string directory, Action<object> send, Action<string> finished)
{
    public string Id { get; } = Diag.NewSessionId();
    public string Name { get; } = name;
    private readonly Process _worker = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _credits = new(16, 16);
    private readonly Channel<byte[]> _input = Channel.CreateBounded<byte[]>(128);
    private byte[]? _pendingResize;
    private string? _trace;
    private bool _inputClosed;
    private int _cols, _rows;
    public int Generation { get; private set; }
    public bool Retrying { get; private set; }
    private string _reason = "";
    private bool _started, _visible;
    private TerminalHint _hint, _errorHint;
    private bool _unexpectedError;
    private string _mode = "unknown", _check = "not-run";
    private long _received;

    public async Task RunAsync(int columns, int rows)
    {
        long startedAt = Environment.TickCount64;
        Diag.Event(Id, 0, DiagEvent.Requested, new DiagFields {
            Target = Name, Source = "gui", Phase = "initiated", CommandKind = "unknown",
            Mode = "conpty", Route = "unknown", Trusted = false });
        int exit = -1;
        _cols = columns;
        _rows = rows;
        try
        {
            _worker.StartInfo = WorkspaceProtocol.StartInfo(directory, Id, Name, columns, rows);
            _trace = WorkspaceProtocol.TraceFile(_worker.StartInfo.Environment[WorkspaceProtocol.TraceToken]!);
            if (!_worker.Start()) throw new InvalidOperationException();
            _started = true;
            SupportReport.Note("worker", "started", session: Id);
            Task writer = WriteAsync(_worker.StandardInput.BaseStream);
            var output = ReadAsync(_worker.StandardOutput.BaseStream);
            var status = ReadStatusAsync(_worker.StandardError);
            await _worker.WaitForExitAsync();
            exit = _worker.ExitCode;
            _input.Writer.TryComplete();
            await Task.WhenAll(output, status, writer);
            if (_hint is TerminalHint.None or TerminalHint.NoText && _errorHint != TerminalHint.None)
                _hint = _errorHint;
            if (exit == 255 && !_visible && _reason.Length == 0 && !_stop.IsCancellationRequested)
            {
                send(new { type = "checking", id = Id });
                _check = await WorkspaceProtocol.CheckAsync(directory, _stop.Token);
                SupportReport.Note("worker", "check", _check, session: Id);
                if (_hint == TerminalHint.None) _hint = TerminalHint.NoText;
            }
        }
        catch (Exception ex)
        {
            SupportReport.Note("worker", "failed", session: Id, error: ex);
            Log.Error("gui", "worker failed: " + Diag.ErrorSummary(ex));
            _reason = "startFailed";
            Diag.Event(Id, 0, DiagEvent.SessionEnded, new DiagFields {
                Action = "stop", Reason = "gui-start-failed", Source = "gui" });
        }
        finally
        {
            Stop();
            _worker.Dispose();
            _credits.Dispose();
            _stop.Dispose();
            SupportReport.Note("worker", "exit", _reason.Length == 0 ? _hint.ToString() : _reason,
                session: Id, exit: exit, duration: Environment.TickCount64 - startedAt,
                count: Generation, bytes: _received, visible: _visible, mode: _mode);
            if (_unexpectedError) SupportReport.Note("worker", "extra-stderr", _errorHint.ToString(), session: Id);
            Diag.ReleaseSessionClock(Id);
            finished(Id);
            string report = $"version={typeof(WorkspaceProtocol).Assembly.GetName().Version} session={Id} exit={exit} retries={Generation} mode={_mode} receivedBytes={_received} visibleText={_visible} extraStderr={_unexpectedError} hint={_hint} localCheck={_check} worker={(_reason.Length > 0 ? _reason : "started")}";
            if (exit != 0) Log.Info("gui", report);
            send(new { type = "exit", id = Id, code = exit, reason = _reason,
                hint = _hint.ToString(), check = _check, report });
        }
    }

    // A forced worker exit skips its finally block. On a sharing violation
    // finish cleanup even if the form's message loop has already stopped.
    private void RemoveTrace()
    {
        if (_trace is not { } path || !File.Exists(path)) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            new Thread(() =>
            {
                Thread.Sleep(300);
                try { File.Delete(path); }
                catch (Exception e) { Log.Warn("gui", "trace cleanup: " + Diag.ErrorSummary(e)); }
            }) { Name = "wtop-cleanup" }.Start();
        }
    }

    public void CancelRetry()
    {
        if (!Retrying) return;
        _reason = "retryCancelled";
        Stop();
    }

    public void Enqueue(byte[] frame)
    {
        if (!_inputClosed && !_stop.IsCancellationRequested && !_input.Writer.TryWrite(frame))
            FailPipe();
    }

    public void Resize(int cols, int rows)
    {
        _cols = cols;
        _rows = rows;
        if (_inputClosed || _stop.IsCancellationRequested) return;
        // One wake-up per burst, even if the worker is blocked. A full input queue
        // already wakes the writer, which also checks the size when it drains.
        if (Interlocked.Exchange(ref _pendingResize, WorkspaceProtocol.Resize(cols, rows)) == null)
            _input.Writer.TryWrite(Array.Empty<byte>());
    }

    public void Acknowledge()
    {
        if (_credits.CurrentCount < 16) _credits.Release();
    }

    public void Stop()
    {
        if (_stop.IsCancellationRequested) return;
        _input.Writer.TryComplete();
        _stop.Cancel();
        try
        {
            // The worker's private job also releases the SSH child. Never enumerate or kill other consoles.
            if (_started && !_worker.HasExited)
            {
                _worker.Kill();
                Diag.Event(Id, 0, DiagEvent.SessionEnded, new DiagFields {
                    Action = "stop", Source = "gui", Reason = _reason switch {
                        "retryCancelled" => "user-cancelled", "" => "tab-closed", _ => "pipe-failed" } });
            }
        }
        catch (Exception ex) { Log.Error("gui", "worker stop failed: " + Diag.ErrorSummary(ex)); }
        finally { RemoveTrace(); }
    }

    private void FailPipe()
    {
        if (_stop.IsCancellationRequested || _worker.HasExited) return;
        _reason = "transportFailed";
        Stop();
    }

    private async Task WriteAsync(Stream stream)
    {
        try
        {
            await foreach (var frame in _input.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                if (frame.Length != 0) await stream.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
                if (frame.Length == 0 || !_input.Reader.TryPeek(out _))
                {
                    var resize = Interlocked.Exchange(ref _pendingResize, null);
                    if (resize != null) await stream.WriteAsync(resize, _stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { /* The worker closes its pipe on exit. */ }
        finally { stream.Dispose(); }
    }

    private async Task ReadAsync(Stream stream)
    {
        var buffer = new byte[16384];
        try
        {
            while (true)
            {
                await _credits.WaitAsync(_stop.Token);
                int n = await stream.ReadAsync(buffer, _stop.Token);
                if (n == 0) return;
                _received += n;
                send(new { type = "data", id = Id, data = Convert.ToBase64String(buffer, 0, n) });
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { FailPipe(); }
    }

    private async Task ReadStatusAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                switch (line)
                {
                    case WorkspaceProtocol.Pause:
                        _inputClosed = true;
                        Interlocked.Exchange(ref _pendingResize, null);
                        await _input.Writer.WriteAsync(WorkspaceProtocol.EndAttempt(), _stop.Token);
                        break;
                    case string value when value.StartsWith(WorkspaceProtocol.RetryPrefix, StringComparison.Ordinal):
                        var parts = value[WorkspaceProtocol.RetryPrefix.Length..].Split(':');
                        if (!_inputClosed || parts.Length != 3 || !int.TryParse(parts[0], out int wait) ||
                            wait is < 1 or > 35000 || !int.TryParse(parts[1], out int next) ||
                            !int.TryParse(parts[2], out int limit) || next < 1 || next > limit || limit > 5)
                        { FailPipe(); return; }
                        Retrying = true;
                        SupportReport.Note("worker", "retrying", session: Id, count: next, duration: wait);
                        send(new { type = "retrying", id = Id, wait, next, limit });
                        await Task.Delay(wait, _stop.Token);
                        send(new { type = "restarting", id = Id });
                        await _input.Writer.WriteAsync(WorkspaceProtocol.Resize(_cols, _rows), _stop.Token);
                        break;
                    case WorkspaceProtocol.InputClosed:
                        _inputClosed = true;
                        _input.Writer.TryComplete();
                        break;
                    case WorkspaceProtocol.Automatic: _mode = "automatic"; break;
                    case WorkspaceProtocol.Manual: _mode = "manual"; break;
                    case WorkspaceProtocol.Ready:
                        if (Retrying)
                        {
                            Generation++;
                            _visible = _inputClosed = Retrying = false;
                            _hint = _errorHint = TerminalHint.None;
                            Resize(_cols, _rows);
                        }
                        SupportReport.Note("worker", "running", session: Id, mode: _mode, count: Generation);
                        send(new { type = "running", id = Id, mode = _mode, generation = Generation });
                        break;
                    case WorkspaceProtocol.Visible:
                        _visible = true;
                        SupportReport.Note("worker", "visible", session: Id);
                        send(new { type = "visible", id = Id });
                        break;
                    case string value when value.StartsWith(WorkspaceProtocol.HintPrefix, StringComparison.Ordinal):
                        if (Enum.TryParse<TerminalHint>(value[WorkspaceProtocol.HintPrefix.Length..], out var hint)
                            && Enum.IsDefined(hint)) _hint = hint;
                        break;
                    case WorkspaceProtocol.Refused: _reason = "unsupported"; break;
                    case WorkspaceProtocol.RecoveryRefused: _reason = "recoveryRefused"; break;
                    case WorkspaceProtocol.PoolRefused: _reason = "fixedHost"; break;
                    case WorkspaceProtocol.Changed: _reason = "settingsChanged"; break;
                    case WorkspaceProtocol.Limit: _reason = "retryLimit"; break;
                    case "wtop:client-missing": _reason = "missingClient"; break;
                    case "wtop:worker-start-failed": _reason = "startFailed"; break;
                    default:
                        // Preserve only the category if a client writes outside the terminal.
                        _unexpectedError = true;
                        var fallback = WorkspaceProtocol.ErrorHint(line);
                        if (fallback != TerminalHint.None) _errorHint = fallback;
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
        catch (IOException) { FailPipe(); }
    }
}
