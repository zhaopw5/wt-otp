using System.Net;
using System.Text;

namespace Wtop;

/// <summary>
/// otpauth:// URI 解析器（Google Authenticator Key URI Format）。
/// 例：otpauth://totp/CERN%3Apezhao?period=30&amp;digits=6&amp;algorithm=SHA1&amp;secret=BASE32&amp;issuer=CERN
/// </summary>
public sealed class OtpAuthUri
{
    public string Type { get; init; } = "totp";
    public string Issuer { get; init; } = "";
    public string Account { get; init; } = "";
    public string Secret { get; init; } = "";
    public string Algorithm { get; init; } = Totp.DefaultAlgorithm;
    public int Digits { get; init; } = Totp.DefaultDigits;
    public int Period { get; init; } = Totp.DefaultPeriod;
    public long Counter { get; init; }

    /// <summary>只支持 TOTP（HOTP 等其它类型：CLI 建档和 GUI 导入都拒绝，避免被悄悄重建成 TOTP 链接）。</summary>
    public static bool IsTotp(OtpAuthUri u) => string.Equals(u.Type, "totp", StringComparison.OrdinalIgnoreCase);

    public static OtpAuthUri Parse(string uriText)
    {
        var text = uriText.Trim();
        if (!text.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("not an otpauth:// URI");

        var uri = new Uri(text);
        var type = uri.Host.ToLowerInvariant();          // totp / hotp
        var label = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));

        var query = ParseQuery(uri.Query);

        string issuer = query.TryGetValue("issuer", out var qIssuer) ? qIssuer : "";
        string account = label;
        if (label.Contains(':'))
        {
            var idx = label.IndexOf(':');
            var prefix = label[..idx].Trim();
            account = label[(idx + 1)..].Trim();
            if (string.IsNullOrEmpty(issuer))
                issuer = prefix;
        }

        if (!query.TryGetValue("secret", out var secret) || string.IsNullOrWhiteSpace(secret))
            throw new FormatException("otpauth URI has no secret");

        var digits = query.TryGetValue("digits", out var d) && int.TryParse(d, out var dv) ? dv : Totp.DefaultDigits;
        var period = query.TryGetValue("period", out var p) && int.TryParse(p, out var pv) ? pv : Totp.DefaultPeriod;
        var algorithm = Totp.NormalizeAlgorithm(query.TryGetValue("algorithm", out var a) ? a : null);
        var counter = query.TryGetValue("counter", out var c) && long.TryParse(c, out var cv) ? cv : 0;

        // 先用一次解码验证 secret 合法，坏 secret 在建档阶段就要炸出来。
        _ = Totp.Base32Decode(secret);

        return new OtpAuthUri
        {
            Type = type,
            Issuer = issuer,
            Account = account,
            Secret = NormalizeSecret(secret),
            Algorithm = algorithm,
            Digits = digits,
            Period = period,
            Counter = counter,
        };
    }

    public static string NormalizeSecret(string secret)
        => secret.Replace(" ", "").Replace("-", "").TrimEnd('=').ToUpperInvariant();

    /// <summary>
    /// 用当前参数拼出规范化的 otpauth:// URI（label = Issuer:Account，query 带 secret/issuer/digits/period/algorithm）。
    /// 编辑对话框保存时用它保证「链接」永远和真正生效的密钥/参数一致；空密钥返回空串。
    /// </summary>
    public static string Build(string? issuer, string? account, string? secret, int digits, int period, string? algorithm)
    {
        var normalized = NormalizeSecret(secret ?? "");
        if (normalized.Length == 0) return "";

        var iss = (issuer ?? "").Trim();
        var acc = (account ?? "").Trim();
        var label = iss.Length > 0 && acc.Length > 0 ? $"{iss}:{acc}" : (iss.Length > 0 ? iss : acc);
        var algo = Totp.NormalizeAlgorithm(algorithm);

        var sb = new StringBuilder();
        sb.Append("otpauth://totp/").Append(Uri.EscapeDataString(label));
        sb.Append("?secret=").Append(normalized);
        if (iss.Length > 0) sb.Append("&issuer=").Append(Uri.EscapeDataString(iss));
        sb.Append("&algorithm=").Append(algo);
        sb.Append("&digits=").Append(digits);
        sb.Append("&period=").Append(period);
        return sb.ToString();
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var q = query.TrimStart('?');
        if (q.Length == 0) return result;
        foreach (var pair in q.Split('&'))
        {
            if (pair.Length == 0) continue;
            var eq = pair.IndexOf('=');
            if (eq < 0) { result[WebUtility.UrlDecode(pair)] = ""; continue; }
            var k = WebUtility.UrlDecode(pair[..eq]);
            var v = WebUtility.UrlDecode(pair[(eq + 1)..]);
            result[k] = v;
        }
        return result;
    }

    public string DisplayName
    {
        get
        {
            var who = string.IsNullOrEmpty(Issuer) ? Account : $"{Issuer}:{Account}";
            return who;
        }
    }
}
