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
    private string _reason = "";
    private bool _started;

    public async Task RunAsync(int columns, int rows)
    {
        Diag.Event(Id, 0, DiagEvent.Requested, new DiagFields {
            Target = Name, Source = "gui", Phase = "initiated", CommandKind = "unknown",
            Mode = "conpty", Route = "unknown", Trusted = false });
        int exit = -1;
        try
        {
            _worker.StartInfo = WorkspaceProtocol.StartInfo(directory, Id, Name, columns, rows);
            if (!_worker.Start()) throw new InvalidOperationException();
            _started = true;
            Task writer = WriteAsync(_worker.StandardInput.BaseStream);
            var output = ReadAsync(_worker.StandardOutput.BaseStream);
            var status = ReadStatusAsync(_worker.StandardError);
            await _worker.WaitForExitAsync();
            exit = _worker.ExitCode;
            _input.Writer.TryComplete();
            await Task.WhenAll(output, status, writer);
        }
        catch (Exception ex)
        {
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
            finished(Id);
            send(new { type = "exit", id = Id, code = exit, reason = _reason });
        }
    }

    public void Enqueue(byte[] frame)
    {
        if (!_stop.IsCancellationRequested && !_input.Writer.TryWrite(frame))
            FailPipe();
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
                    Action = "stop", Source = "gui", Reason = _reason == "" ? "tab-closed" : "pipe-failed" });
            }
        }
        catch (Exception ex) { Log.Error("gui", "worker stop failed: " + Diag.ErrorSummary(ex)); }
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
                await stream.WriteAsync(frame, _stop.Token).ConfigureAwait(false);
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
                    case WorkspaceProtocol.Ready: send(new { type = "running", id = Id }); break;
                    case WorkspaceProtocol.Refused: _reason = "unsupported"; break;
                    case "wtop:client-missing": _reason = "missingClient"; break;
                    case "wtop:worker-start-failed": _reason = "startFailed"; break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { FailPipe(); }
    }
}
