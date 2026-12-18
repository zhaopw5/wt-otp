using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Wtop;

/// <summary>
/// RFC 4226 (HOTP) + RFC 6238 (TOTP)。全部自实现，不依赖任何第三方包。
/// </summary>
public static class Totp
{
    public const int DefaultPeriod = 30;
    public const int DefaultDigits = 6;
    public const string DefaultAlgorithm = "SHA1";

    /// <summary>RFC 4648 Base32 解码。容忍空格、短横线、大小写和缺失的 '=' 填充。</summary>
    public static byte[] Base32Decode(string input)
    {
        var s = input.Trim().Replace(" ", "").Replace("-", "").TrimEnd('=').ToUpperInvariant();
        if (s.Length == 0)
            throw new FormatException("empty Base32 secret");

        var output = new List<byte>(s.Length * 5 / 8);
        int buffer = 0;
        int bits = 0;
        foreach (var c in s)
        {
            int value = c switch
            {
                >= 'A' and <= 'Z' => c - 'A',
                >= '2' and <= '7' => c - '2' + 26,
                _ => throw new FormatException($"illegal Base32 character '{c}'"),
            };
            buffer = ((buffer << 5) | value) & 0xFFFF;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                output.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        return output.ToArray();
    }

    /// <summary>HOTP：HMAC(key, counter) → 动态截断 → 取模。</summary>
    public static string Hotp(byte[] key, long counter, int digits = DefaultDigits, string algorithm = DefaultAlgorithm)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(digits, 4);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(digits, 10);

        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);

        using var hmac = IncrementalHash.CreateHMAC(MapAlgorithm(algorithm), key);
        hmac.AppendData(counterBytes);
        var hash = hmac.GetHashAndReset();

        int offset = hash[^1] & 0x0F;
        if (offset + 4 > hash.Length)
            throw new CryptographicException("HMAC output too short for dynamic truncation");

        int binary =
            ((hash[offset] & 0x7F) << 24) |
            ((hash[offset + 1] & 0xFF) << 16) |
            ((hash[offset + 2] & 0xFF) << 8) |
            (hash[offset + 3] & 0xFF);

        long modulus = 1;
        for (int i = 0; i < digits; i++) modulus *= 10;
        return (binary % modulus).ToString().PadLeft(digits, '0');
    }

    /// <summary>TOTP：把 Unix 时间切成 period 秒的窗口。</summary>
    public static string TotpAt(byte[] key, DateTimeOffset when, int digits = DefaultDigits, int period = DefaultPeriod, string algorithm = DefaultAlgorithm)
    {
        if (period <= 0) throw new ArgumentOutOfRangeException(nameof(period));
        long counter = when.ToUnixTimeSeconds() / period;
        return Hotp(key, counter, digits, algorithm);
    }

    public static string Now(byte[] key, int digits = DefaultDigits, int period = DefaultPeriod, string algorithm = DefaultAlgorithm)
        => TotpAt(key, DateTimeOffset.UtcNow, digits, period, algorithm);

    /// <summary>距离当前窗口结束还有多少秒。</summary>
    public static int SecondsRemaining(int period = DefaultPeriod)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return (int)(period - now % period);
    }

    /// <summary>
    /// 等到一个「时间还够用」的窗口再算码，避免刚算出来就过期。
    /// 远端提示通常有 60 秒宽容期，所以最多等一个周期是安全的。
    /// </summary>
    public static string NowFresh(int digits = DefaultDigits, int period = DefaultPeriod, string algorithm = DefaultAlgorithm, byte[]? key = null, int minRemainingSeconds = 4, CancellationToken ct = default)
    {
        if (key is null) throw new ArgumentNullException(nameof(key));
        if (SecondsRemaining(period) < minRemainingSeconds)
        {
            // 等下一个时间窗；等待期间可被取消（自动填充已停止 / 连接结束 → 不能再把码写进终端）。
            var until = DateTime.UtcNow.AddMilliseconds((SecondsRemaining(period) + 1) * 1000);
            while (DateTime.UtcNow < until)
            {
                ct.ThrowIfCancellationRequested();
                var step = (int)Math.Min(200, Math.Max(1, (until - DateTime.UtcNow).TotalMilliseconds));
                Thread.Sleep(step);
            }
        }
        ct.ThrowIfCancellationRequested();
        return Now(key, digits, period, algorithm);
    }

    public static HashAlgorithmName MapAlgorithm(string name) => name.Trim().ToUpperInvariant() switch
    {
        "SHA1" or "" => HashAlgorithmName.SHA1,
        "SHA256" => HashAlgorithmName.SHA256,
        "SHA512" => HashAlgorithmName.SHA512,
        _ => throw new NotSupportedException($"unsupported TOTP algorithm '{name}'"),
    };

    public static string NormalizeAlgorithm(string? name)
    {
        var v = (name ?? DefaultAlgorithm).Trim().ToUpperInvariant().Replace("-", "");
        return v switch
        {
            "SHA1" or "" => "SHA1",
            "SHA256" => "SHA256",
            "SHA512" => "SHA512",
            _ => throw new NotSupportedException($"unsupported TOTP algorithm '{name}'"),
        };
    }
}
