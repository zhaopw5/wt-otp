using System.Text;

namespace Wtop;

// Only fixed labels leave this parser. Terminal text is untrusted, never a reason to
// send a credential, accept a host key, change routing or start another connection.
public enum TerminalHint
{
    None, NoText, UnknownHost, HostKey, LocalPort, Configuration, Authentication,
    Timeout, Refused, Unreachable, Reset, Closed, Negotiation
}

internal sealed class TerminalEvidence
{
    private readonly AnsiTextFilter _filter = new();
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();
    private readonly char[] _buffer = new char[8192];
    private readonly HashSet<string> _seen = new();
    public bool Visible { get; private set; }
    public long Bytes { get; private set; }
    public TerminalHint Hint { get; private set; }
    public string? LastTransport { get; private set; }
    public bool PeerClosed { get; private set; }
    public Action<string>? OnTransport { get; init; }

    public void Observe(ReadOnlySpan<byte> bytes)
    {
        Bytes += bytes.Length;
        while (!bytes.IsEmpty)
        {
            _decoder.Convert(bytes, _buffer, false, out int consumed, out int length, out _);
            bytes = bytes[consumed..];
            var text = new string(_buffer, 0, length).Replace('\r', '\n');
            foreach (char ch in _filter.Feed(text))
            {
                if (ch == '\n') { FinishLine(); continue; }
                if (!char.IsWhiteSpace(ch)) Visible = true;
                if (_line.Length >= 1024) _line.Remove(0, 512);
                _line.Append(ch);
            }
        }
    }

    public void Finish()
    {
        FinishLine();
        if (!Visible) Hint = TerminalHint.NoText;
    }

    private void FinishLine()
    {
        if (_line.Length == 0) return;
        var line = _line.ToString();
        _line.Clear();
        // With a terminal allocated, OpenSSH can append a generic "Connection
        // to <host> closed." after its more specific peer-disconnect line.
        var text = line.AsSpan().Trim().TrimEnd('.');
        if (!text.IsEmpty && !(PeerClosed && text.StartsWith("Connection to ") && text.EndsWith(" closed")))
            PeerClosed = text.EndsWith("closed by remote host", StringComparison.OrdinalIgnoreCase);
        var fault = Program.ClassifyTransportFault(line);
        if (fault != null && _seen.Add(fault))
        {
            LastTransport = fault;
            OnTransport?.Invoke(fault);
        }
        var hint = Identify(line, fault);
        if (hint == TerminalHint.None) return;
        // The generic disconnect often follows a more specific error.
        if (Hint != TerminalHint.None && (hint is TerminalHint.Closed or TerminalHint.Reset or TerminalHint.Negotiation)) return;
        Hint = hint;
    }

    internal static TerminalHint Identify(string line, string? transport)
    {
        bool Has(string fragment) => line.Contains(fragment, StringComparison.OrdinalIgnoreCase);
        if (Has("host key verification failed") || Has("remote host identification has changed") ||
            Has("no matching host key type")) return TerminalHint.HostKey;
        if (Has("could not resolve hostname") || Has("name or service not known") ||
            Has("temporary failure in name resolution")) return TerminalHint.UnknownHost;
        if (Has("could not request local forwarding") || Has("cannot listen to port") ||
            Has("address already in use") || (Has("bind [") && Has("permission denied"))) return TerminalHint.LocalPort;
        if (Has("bad configuration option") || Has("bad owner or permissions") || Has("bad dynamic forwarding") ||
            Has("unknown option") || Has("bad port '") || Has("invalid port:") ||
            line.StartsWith("Invalid port ", StringComparison.OrdinalIgnoreCase) ||
            Has("cannot open user config") || Has("could not open user config")) return TerminalHint.Configuration;
        if (Has("permission denied (") || Has("too many authentication failures") ||
            Has("authentication failed") || Has("permission denied, please try again")) return TerminalHint.Authentication;
        return transport switch {
            "timeout" => TerminalHint.Timeout,
            "refused" => TerminalHint.Refused,
            "unreachable" => TerminalHint.Unreachable,
            "reset" or "brokenpipe" => TerminalHint.Reset,
            "closed" => TerminalHint.Closed,
            _ when Has("kex_exchange_identification") || Has("unable to negotiate") => TerminalHint.Negotiation,
            _ => TerminalHint.None
        };
    }
}
