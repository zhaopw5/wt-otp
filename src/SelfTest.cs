using System.Text;

namespace Wtop;

internal static class SelfTest
{
    public static int Run()
    {
        int total = 0;
        int failed = 0;
        var failures = new List<string>();

        void Check(bool ok, string name, string? detail = null)
        {
            total++;
            if (ok)
            {
                Console.WriteLine($"  ok   {name}");
                return;
            }
            failed++;
            failures.Add(name + (detail is null ? "" : $" ({detail})"));
            Console.WriteLine($"  FAIL {name}{(detail is null ? "" : " - " + detail)}");
        }

        Console.WriteLine("[1] Base32");

        var rfcSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
        var key = Totp.Base32Decode(rfcSecret);
        Check(Encoding.ASCII.GetString(key) == "12345678901234567890", "base32 解出 RFC 测试密钥");
        Check(Encoding.ASCII.GetString(Totp.Base32Decode("MZXW6===")) == "foo", "base32 容忍填充符");
        Check(Encoding.ASCII.GetString(Totp.Base32Decode("mzxw6")) == "foo", "base32 容忍小写/无填充");
        Check(Totp.Base32Decode(rfcSecret).Length == 20, "base32 长度正确");

        Console.WriteLine("[2] RFC 6238 SHA1 向量（8 位）");
        var sha1Vectors = new (long unix, string expected)[]
        {
            (59L, "94287082"),
            (1111111109L, "07081804"),
            (1111111111L, "14050471"),
            (1234567890L, "89005924"),
            (2000000000L, "69279037"),
            (20000000000L, "65353130"),
        };
        foreach (var (unix, expected) in sha1Vectors)
        {
            var got = Totp.TotpAt(key, DateTimeOffset.FromUnixTimeSeconds(unix), 8, 30, "SHA1");
            Check(got == expected, $"T={unix}", $"got {got} want {expected}");
        }

        Check(Totp.TotpAt(key, DateTimeOffset.FromUnixTimeSeconds(59), 6, 30, "SHA1") == "287082", "SHA1 6 位截断");

        Console.WriteLine("[3] RFC 6238 SHA256 / SHA512 向量");
        var key256 = Encoding.ASCII.GetBytes("12345678901234567890123456789012");
        Check(Totp.TotpAt(key256, DateTimeOffset.FromUnixTimeSeconds(59), 8, 30, "SHA256") == "46119246", "SHA256 T=59");

        var key512 = Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234");
        Check(Totp.TotpAt(key512, DateTimeOffset.FromUnixTimeSeconds(59), 8, 30, "SHA512") == "90693936", "SHA512 T=59");

        Console.WriteLine("[4] otpauth URI 解析");
        var uri = OtpAuthUri.Parse(
            "otpauth://totp/CERN%3Apezhao?period=30&digits=6&algorithm=SHA1&secret=" + rfcSecret + "&issuer=CERN");
        Check(uri.Issuer == "CERN", "issuer", uri.Issuer);
        Check(uri.Account == "pezhao", "account", uri.Account);
        Check(uri.Digits == 6, "digits");
        Check(uri.Period == 30, "period");
        Check(uri.Algorithm == "SHA1", "algorithm");

        var bare = OtpAuthUri.Parse("otpauth://totp/pezhao?secret=" + rfcSecret);
        Check(bare.Period == 30 && bare.Digits == 6, "缺省 period/digits 回落到 30/6");

        var sha256Uri = OtpAuthUri.Parse("otpauth://totp/x?secret=" + rfcSecret + "&algorithm=SHA-256&digits=8");
        Check(sha256Uri.Algorithm == "SHA256" && sha256Uri.Digits == 8, "SHA-256 别名与 8 位");

        Console.WriteLine("[5] 验证码提示识别");
        var d1 = new PromptDetector(new[] { "verification code" });
        Check(!d1.Feed("Password: "u8), "不把 Password 误认成验证码");
        Check(d1.Feed("Verification code: "u8), "认出 Verification code");
        Check(!d1.Feed(" 123456\r\n"u8), "同一条提示不重复触发");

        var d2 = new PromptDetector(new[] { "verification code" });
        Check(!d2.Feed("Verif"u8), "跨块第一半不触发");
        Check(d2.Feed("ication code: "u8), "跨块拼起来后触发");

        var d3 = new PromptDetector(null);
        Check(d3.Feed("Enter PASSCODE: "u8), "默认模式认得 PASSCODE");

        Console.WriteLine("[5b] 密码提示识别（与验证码区分）");
        var pw = new PromptDetector(PromptDetector.DefaultPasswordPatterns) { CooldownMs = 0 };
        Check(!pw.Feed("Verification code: "u8), "密码检测器不误认验证码提示");
        Check(pw.Feed("Password: "u8), "密码检测器认出 Password:");
        Check(!pw.Feed(" some more output"u8), "旧提示留在缓冲里也不重复触发");

        var pw2 = new PromptDetector(PromptDetector.DefaultPasswordPatterns);
        Check(pw2.Feed("pezhao@lxplus.cern.ch's password: "u8), "认得 host's password 形式");

        var otpD = new PromptDetector(null);
        Check(!otpD.Feed("Password: "u8), "验证码检测器不误认 Password:");
        Check(otpD.Feed("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "u8), "认得 CERN 的 Your 2nd factor 提示");

        var motdD = new PromptDetector(null);
        Check(!motdD.Feed("LxPlus now requires 2FA from outside of CERN"u8), "MOTD 里提到 2FA 不误触发");
        Check(!motdD.Feed("Please set up two-factor authentication on your account"u8), "散文里的 two-factor 不误触发");

        Console.WriteLine("[6] DPAPI 加解密回环");
        var plain = Encoding.UTF8.GetBytes("{\"secret\":\"round-trip\"}");
        var sealedBytes = Dpapi.Protect(plain);
        var opened = Dpapi.Unprotect(sealedBytes);
        Check(Encoding.UTF8.GetString(opened) == "{\"secret\":\"round-trip\"}", "加密后能解回原文");
        Check(!sealedBytes.SequenceEqual(opened), "密文与明文不同");

        Console.WriteLine("[7] 防断连：保活参数注入");
        Check(Program.AugmentKeepAlive("ssh sysu01") == "ssh -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o TCPKeepAlive=yes -o ConnectTimeout=60 sysu01", "ssh 命令前补保活参数（ConnectTimeout=60：ProxyJump 时要把跳板认证时间算进去）");
        Check(Program.AugmentKeepAlive("ssh pezhao@lxplus.cern.ch") == "ssh -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -o TCPKeepAlive=yes -o ConnectTimeout=60 pezhao@lxplus.cern.ch", "带用户名的 ssh 也补");
        Check(Program.AugmentKeepAlive("ssh -o ServerAliveInterval=60 x") == "ssh -o ServerAliveInterval=60 x", "用户已设保活时不改动");
        Check(Program.AugmentKeepAlive("cmd.exe /c dir") == "cmd.exe /c dir", "非 ssh 命令原样返回");
        Check(Program.CleanLine("\x1b[1t\x1b[c\x1b[?1004h\x1b[0mssh_dispatch_run_fatal: Connection to 188.184.119.24 port 22: Connection timed out\x1b[0m") == "ssh_dispatch_run_fatal: Connection to 188.184.119.24 port 22: Connection timed out", "日志行去掉终端控制序列");

        Console.WriteLine("[7b] 实验：多节点择优（NodePicker 解析 ssh 命令）");
        Check(NodePicker.ExtractDestination("ssh -o ServerAliveInterval=15 -o ConnectTimeout=15 sysu01") == "sysu01", "从 ssh 选项后取目标 sysu01");
        Check(NodePicker.ExtractDestination("ssh -o Foo=bar pezhao@lxplus.cern.ch") == "pezhao@lxplus.cern.ch", "user@host 目标");
        Check(NodePicker.ExtractDestination("cmd.exe /c dir") is null, "非 ssh 命令返回 null");

        Console.WriteLine("[7c] 敏感信息脱敏（密钥只露首尾各 4 位，中间遮住）");
        Check(Log.Mask("JBSWY3DPEHPK3PXP") == "JBSW" + new string('•', 8) + "3PXP", "Mask：首尾各 4 位、中间遮住、长度不变");
        Check(Log.Mask("ABCD") == "••••", "Mask：短于 9 位全部遮住");
        Check(Log.Mask("") == "", "Mask：空值返回空");
        Check(Log.HasMask(Log.Mask("JBSWY3DPEHPK3PXP")) && !Log.HasMask("JBSWY3DPEHPK3PXP"), "HasMask 能区分脱敏值/明文");
        var maskedUri = Log.MaskUri("otpauth://totp/CERN%3Apezhao?period=30&digits=6&algorithm=SHA1&secret=JBSWY3DPEHPK3PXP&issuer=CERN");
        Check(maskedUri.Contains("secret=JBSW••••••••3PXP") && !maskedUri.Contains("JBSWY3DPEHPK3PXP"), "MaskUri：只遮 secret 值，其余原样");
        Check(OtpAuthUri.Parse(maskedUri.Replace("JBSW••••••••3PXP", "JBSWY3DPEHPK3PXP")).Secret == "JBSWY3DPEHPK3PXP", "脱敏链接还原明文后可正常解析");

        Console.WriteLine("[8] otpauth URI 规范化构建（编辑框保存/链接回显用）");
        var builtUri = OtpAuthUri.Build("CERN", "pezhao", "JBSWY3DPEHPK3PXP", 6, 30, "SHA1");
        Check(builtUri.StartsWith("otpauth://totp/CERN%3Apezhao?secret=JBSWY3DPEHPK3PXP", StringComparison.Ordinal), "Build：label 正确转义、secret 规范化");
        var rt = OtpAuthUri.Parse(builtUri);
        Check(rt.Issuer == "CERN" && rt.Account == "pezhao" && rt.Secret == "JBSWY3DPEHPK3PXP" && rt.Digits == 6 && rt.Period == 30 && rt.Algorithm == "SHA1", "Build → Parse 往返字段一致");
        var legacy = OtpAuthUri.Parse("otpauth://totp/CERN%3Apezhao?period=30&digits=6&algorithm=SHA1&secret=JBSWY3DPEHPK3PXP&issuer=CERN");
        Check(legacy.Secret == "JBSWY3DPEHPK3PXP" && legacy.Issuer == "CERN" && legacy.Account == "pezhao", "旧顺序的 URI 解析不变");
        Check(OtpAuthUri.Build("CERN", "pezhao", "", 6, 30, "SHA1") == "", "空密钥不拼链接");
        var withSpace = OtpAuthUri.Parse(OtpAuthUri.Build("CERN", "pe zhao", "JBSWY3DPEHPK3PXP", 6, 30, "SHA1"));
        Check(withSpace.Account == "pe zhao", "账号带空格也能往返");

        Console.WriteLine();
        if (failed == 0)
        {
            Console.WriteLine(I18n.T("selftest.pass", total, total));
            return 0;
        }

        Console.WriteLine(I18n.T("selftest.fail", failed, total));
        foreach (var f in failures) Console.WriteLine("  - " + f);
        return 1;
    }
}

