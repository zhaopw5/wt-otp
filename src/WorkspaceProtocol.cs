using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;

namespace Wtop;

/// <summary>One private pipe pair per window tab. No shell command line is built by the UI.</summary>
public static class WorkspaceProtocol
{
    public const string Verb = "--workspace-v1";
    public const int MaxInput = 64 * 1024;
    public const string Ready = "wtop:pty-ready";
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
        start.Environment["WTOP_RECONNECT"] = "0";
        return start;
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

    public static (byte[]? Data, int Columns, int Rows) Read(Stream stream)
    {
        Span<byte> header = stackalloc byte[4];
        stream.ReadExactly(header);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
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

    internal static SshCommandSpec Resolve(SshCommandSpec spec)
    {
        if (!IsSsh(spec)) throw new ArgumentException("SSH profiles only");
        var exe = Path.IsPathFullyQualified(spec.Exe) ? spec.Exe
            : Path.Combine(Environment.SystemDirectory,"OpenSSH","ssh.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("OpenSSH client unavailable");
        return new SshCommandSpec { Exe = exe, Args = spec.Args };
    }
}
