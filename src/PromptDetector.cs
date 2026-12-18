namespace Wtop;

/// <summary>
/// 在子进程的输出流里找「验证码提示」。
/// 做字节级的大小写不敏感子串匹配（只对 ASCII 字母做大小写折叠，其它字节原样比较）：
/// pattern 按 UTF-8 编码，所以中文提示词（如 --patterns "验证码"）也能匹配；
/// 不整体解码、不依赖字符边界，UTF-8 多字节跨块被切断也不会误判。
/// </summary>
public sealed class PromptDetector
{
    /// <summary>默认认的提示语。宁可少认，也不要误判把码打进错误的提示里。</summary>
    public static readonly string[] DefaultPatterns =
    {
        "verification code",
        "verificationcode",
        "verification code:",
        "passcode",
        "one-time password",
        "one time password",
        "one-time code",
        "one time code",
        "authenticator code",
        "authentication code",
        "6-digit code",
        "otp:",
        "otp code",
        "totp code",
        // CERN lxplus 网关的真实提示语是 "(user@host) Your 2nd factor (user):"
        // 这里刻意不收裸的 "2fa" / "two factor"：CERN 的 MOTD 里就有 "requires 2FA" 这类普通句子，
        // 登录后一旦误匹配，验证码会被当成命令打进 shell。
        "2nd factor",
        "second factor",
        "factor code",
        "2fa code",
        "enter 2fa",
        "two-factor code",
        "two factor code",
    };

    /// <summary>密码提示默认匹配词。刻意不包含「验证码」类词，避免和 OTP 检测器抢注入。</summary>
    public static readonly string[] DefaultPasswordPatterns =
    {
        "password:",
        "password for",
        "enter password",
        "passwd:",
    };

    private readonly byte[][] _patterns;
    private readonly byte[] _window = new byte[4096];
    private readonly int _scanTail;
    private int _len;
    private long _total;
    private long _lastFireAbs = -1;
    private DateTime _lastFireAt = DateTime.MinValue;

    public int CooldownMs { get; set; } = 5000;

    /// <summary>最近一次触发时匹配到的词（小写 ASCII），用于调试。</summary>
    public string? LastMatchedPattern { get; private set; }

    public PromptDetector(IEnumerable<string>? patterns = null, int scanTailBytes = 1024)
    {
        var list = (patterns ?? Enumerable.Empty<string>())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
        if (list.Count == 0) list.AddRange(DefaultPatterns);
        _patterns = list.Select(ToLowerBytes).ToArray();
        _scanTail = Math.Clamp(scanTailBytes, 64, _window.Length);
    }

    /// <summary>喂一段新输出；返回 true 表示「该把验证码敲进去了」。</summary>
    public bool Feed(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return false;

        if (data.Length >= _window.Length)
        {
            // 一次来了比窗口还多的数据，只留尾巴。
            data = data[^_window.Length..];
            _len = 0;
        }
        else if (_len + data.Length > _window.Length)
        {
            int drop = _len + data.Length - _window.Length;
            Buffer.BlockCopy(_window, drop, _window, 0, _len - drop);
            _len -= drop;
        }

        data.CopyTo(_window.AsSpan(_len));
        _len += data.Length;
        _total += data.Length;

        int start = Math.Max(0, _len - _scanTail);
        for (int i = start; i < _len; i++)
        {
            foreach (var pattern in _patterns)
            {
                if (i + pattern.Length > _len) continue;
                if (!MatchesAt(i, pattern)) continue;

                long abs = _total - (_len - i);
                if (abs <= _lastFireAbs) continue;

                var now = DateTime.UtcNow;
                _lastFireAbs = abs;
                if ((now - _lastFireAt).TotalMilliseconds < CooldownMs) continue;

                _lastFireAt = now;
                LastMatchedPattern = System.Text.Encoding.UTF8.GetString(pattern);
                return true;
            }
        }
        return false;
    }

    private bool MatchesAt(int index, byte[] pattern)
    {
        for (int k = 0; k < pattern.Length; k++)
        {
            if (ToLower(_window[index + k]) != pattern[k]) return false;
        }
        return true;
    }

    private static byte ToLower(byte b) => (b >= (byte)'A' && b <= (byte)'Z') ? (byte)(b + 32) : b;

    private static byte[] ToLowerBytes(string s)
    {
        // 用 UTF-8 编码（而不是 ASCII）：中文提示词才不会被转成 '?'，--patterns "验证码" 才能生效。
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        for (int i = 0; i < bytes.Length; i++) bytes[i] = ToLower(bytes[i]);
        return bytes;
    }
}
