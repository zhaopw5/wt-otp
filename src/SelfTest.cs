using System.Text;
using System.Diagnostics;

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
        if (OperatingSystem.IsWindows())
        {
            var plain = Encoding.UTF8.GetBytes("{\"secret\":\"round-trip\"}");
            var sealedBytes = Dpapi.Protect(plain);
            var opened = Dpapi.Unprotect(sealedBytes);
            Check(Encoding.UTF8.GetString(opened) == "{\"secret\":\"round-trip\"}", "Protected data round trip");
            Check(!sealedBytes.SequenceEqual(opened), "Protected data differs from the input");
        }
        else Console.WriteLine("SKIP Windows data protection round trip");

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

        Console.WriteLine("[9] 自动登录状态机 LoginFlow v2（复审 P1-1 / P1-2 / P1-3 回归）");
        var flowProfile = new Profile { Name = "t", Secret = "JBSWY3DPEHPK3PXP", Password = "pw-test" };
        static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

        // 自检里的 flow 用同步模式（PromptSettleMs = 0：到冒号/问号就立即判定，不用定时器）；
        // “提示后静默”的异步候选逻辑另有专门用例（PromptSettleMs = 150 + Tick）。
        LoginFlow NewFlow(Profile prof, Func<DateTime>? now = null) => new LoginFlow(prof, now) { PromptSettleMs = 0 };

        // 临时目录：先试 %TEMP%；在某些沙箱里子进程写 %TEMP% 会被拒 → 退回 exe 同级目录。
        string MakeTempDir(string prefix)
        {
            foreach (var b in new[] { Path.GetTempPath(), AppContext.BaseDirectory })
            {
                try
                {
                    var d = Path.Combine(b, prefix + Guid.NewGuid().ToString("N")[..8]);
                    Directory.CreateDirectory(d);
                    return d;
                }
                catch { }
            }
            throw new IOException("no writable temp dir");
        }

        // P1-1：同一提示同时命中密码与验证码 → 歧义 → 什么都不填、停掉自动填充
        {
            var f = NewFlow(flowProfile);
            var s1 = f.Feed(B("One-time password: "));
            Check(s1 == LoginFlow.Step.Stop && !f.PasswordSent && !f.OtpSent
                  && f.StopReason is not null && f.StopReason!.Contains("ambiguous"),
                "歧义提示 One-time password: → 不填任何东西（Stop、密码/验证码均未发送）", $"step={s1} pwd={f.PasswordSent} otp={f.OtpSent} reason={f.StopReason}");
            Check(f.Feed(B("Password: ")) == LoginFlow.Step.None, "歧义停掉后，再来 Password: 也不再触发");
            Check(f.Feed(B("Your 2nd factor (pezhao): ")) == LoginFlow.Step.None, "歧义停掉后，再来 2nd factor 也不再触发");
        }

        // 正常流程：Password → 2nd factor → 进入会话
        {
            var f = NewFlow(flowProfile);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            bool pwdAfterA = f.PasswordSent, otpAfterA = f.OtpSent;
            var b = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            var c = f.Feed(B("Last login: Thu Dec 17 17:25:51 2026 from 1.2.3.4\r\n[pezhao@lxplus926 ~]$ "));
            Check(a == LoginFlow.Step.SendPassword && pwdAfterA && !otpAfterA, "正常：Password: → SendPassword（此时只发密码，不发验证码）", $"a={a} pwd={pwdAfterA} otp={otpAfterA}");
            Check(b == LoginFlow.Step.SendOtp && f.OtpSent, "正常：Your 2nd factor → SendOtp");
            Check(c == LoginFlow.Step.Stop && f.SessionEntered && !f.AuthRejected, "正常：Last login / 提示符 → SessionEntered", $"c={c} sess={f.SessionEntered} rej={f.AuthRejected} reason={f.StopReason}");
            Check(f.Feed(B("cat notes.txt\r\npassword: hunter2\r\nverification code: 123456\r\n")) == LoginFlow.Step.None,
                "进入会话后远端输出里有 password: / verification code: 也不再触发");
        }

        // P1-2：SSH 密钥直接登录（没有任何提示）→ 见到 Last login / 提示符就关闭检测器
        {
            var f = NewFlow(flowProfile);
            var a = f.Feed(B("Last login: Thu Dec 17 17:25:51 2026 from 1.2.3.4\r\n(pezhao@sysu01 ~)$ "));
            Check(a == LoginFlow.Step.Stop && f.SessionEntered && !f.PasswordSent && !f.OtpSent, "密钥登录（无提示）：Last login/提示符 → SessionEntered");
            Check(f.Feed(B("less README\r\npassword: something\r\n")) == LoginFlow.Step.None, "密钥登录进入会话后，password: 文档内容不再引发密码注入");
        }
        {
            var f = NewFlow(flowProfile);
            var a = f.Feed(B("[pezhao@host ~]$ "));
            Check(a == LoginFlow.Step.Stop && f.SessionEntered, "无 Last login 时，shell 提示符（$ 结尾）也算进入会话");
        }

        // P1-3：密码错 → Permission denied → AuthRejected（不是“成功”）
        {
            var f = NewFlow(flowProfile);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("Permission denied, please try again.\r\n(pezhao@lxplus.cern.ch) Password: "));
            Check(a == LoginFlow.Step.SendPassword, "错密码场景：先 SendPassword");
            Check(b == LoginFlow.Step.Stop && f.AuthRejected && !f.SessionEntered, "错密码：Permission denied → AuthRejected（不算登录成功）");
            Check(f.Feed(B("Password: ")) == LoginFlow.Step.None, "AuthRejected 后不再自动填充");
        }
        {
            var f = NewFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            var c = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            Check(b == LoginFlow.Step.SendOtp, "OTP 场景：SendOtp");
            Check(c == LoginFlow.Step.Stop && f.AuthRejected, "验证码被拒（2nd factor 再次出现）→ AuthRejected");
        }

        // 重复提示本身（服务器不打印 Permission denied，只是再问一遍密码 / 再要一次验证码）→ 也算认证被拒
        {
            var f = NewFlow(flowProfile);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("\r\n(pezhao@lxplus.cern.ch) Password: "));
            Check(a == LoginFlow.Step.SendPassword, "重复提示场景：先 SendPassword");
            Check(b == LoginFlow.Step.Stop && f.AuthRejected, "密码错但服务器只重复 Password:（无 Permission denied）→ 也算 AuthRejected");
            Check(f.Feed(B("Password: ")) == LoginFlow.Step.None, "重复提示拒绝后不再自动填充");
        }
        {
            var f = NewFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            var c = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            Check(b == LoginFlow.Step.SendOtp && c == LoginFlow.Step.Stop && f.AuthRejected, "验证码提示直接重复（无其他文字）→ AuthRejected");
        }
        // 密码-only 登录：Password → Last login（验证码检测器也一并关闭）
        {
            var f = NewFlow(flowProfile);
            var a = f.Feed(B("user@host's password: "));
            var b = f.Feed(B("Last login: x\r\n[user@host ~]$ "));
            Check(a == LoginFlow.Step.SendPassword, "仅密码登录：SendPassword");
            Check(b == LoginFlow.Step.Stop && f.SessionEntered && !f.OtpSent, "仅密码登录：Last login → SessionEntered（未发 OTP）");
            Check(f.Feed(B("verification code: ")) == LoginFlow.Step.None, "仅密码登录进入会话后，验证码检测器也关闭（不误填）");
        }

        // P1-2（复审）：安静/超时 ≠ 登录成功。「发密码 → 11 秒后普通文本」不得 SessionEntered；
        // 后续真正的验证码提示仍要响应；认证失败仍要判被拒。
        {
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            clock = clock.AddSeconds(11);
            var b = f.Feed(B("Welcome to the machine\r\n"));
            Check(a == LoginFlow.Step.SendPassword, "P1-2 场景：先 SendPassword");
            Check(b == LoginFlow.Step.None && !f.SessionEntered && !f.AuthRejected && f.CanAutoFill,
                "P1-2：发密码 11 秒后收到普通文本 → 不算 SessionEntered（只是没消息，不是成功）", $"step={b} sess={f.SessionEntered} reason={f.StopReason}");
            var c = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            Check(c == LoginFlow.Step.SendOtp, "P1-2：11 秒后的真正验证码提示仍会被识别（没被提前“成功”吞掉）", $"step={c}");
            var d = f.Feed(B("Last login: x\r\n[pezhao@lxplus.cern.ch ~]$ "));
            Check(d == LoginFlow.Step.Stop && f.SessionEntered, "P1-2：直到 Last login/提示符出现才 SessionEntered");
        }
        {
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            clock = clock.AddSeconds(11);
            var b = f.Feed(B("Permission denied, please try again.\r\n"));
            Check(a == LoginFlow.Step.SendPassword, "P1-2 失败场景：先 SendPassword");
            Check(b == LoginFlow.Step.Stop && f.AuthRejected && !f.SessionEntered, "P1-2：11 秒后的认证失败信息仍被判为 AuthRejected（不会被“超时成功”吞掉）");
        }

        // P1-3（复审）：自动填充硬窗口先于匹配检查；超时只停填充、不算成功；正文里的 password: 不触发。
        {
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            clock = clock.AddSeconds(61); // 默认 AutoFillWindowSeconds = 60
            var a = f.Feed(B("password: hunter2\r\n"));
            Check(a == LoginFlow.Step.Stop && !f.PasswordSent && f.StopReason is not null && f.StopReason!.Contains("expired"),
                "P1-3：超过自动填充窗口（>60s）→ 先于匹配判定：Stop、不填（即使内容像提示）", $"step={a} pwd={f.PasswordSent} reason={f.StopReason}");
            Check(!f.SessionEntered && !f.AuthRejected, "P1-3：窗口过期只是停止填充，不算登录成功");
            var b = f.Feed(B("Password: "));
            Check(b == LoginFlow.Step.None && !f.PasswordSent, "P1-3：过期后再像的提示也不再填");
        }
        {
            // 生产模式（PromptSettleMs = 150 + Tick）：提示 = 冒号/问号结尾、命中关键词、**且后面静默**。
            // 正文里 “password: hunter2” 后面紧跟文字（没有停顿）→ 候选被作废，不当作提示。
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = new LoginFlow(flowProfile, () => clock) { PromptSettleMs = 150 };
            var a = f.Feed(B("See the config: password: hunter2\r\n"));
            clock = clock.AddMilliseconds(500);
            var b = f.Tick();
            Check(a == LoginFlow.Step.None && b == LoginFlow.Step.None && !f.PasswordSent,
                "P1-3：正文里的 password:（后面紧跟文字、没有停顿）不当作提示", $"a={a} b={b} pwd={f.PasswordSent}");
            // 对照：真正的提示行（冒号结尾 + 后面静默）→ 静默够了 Tick 才确认
            var c = f.Feed(B("Password: "));
            var d0 = f.Tick(); // 刚收到输出，静默还没到 150ms → 不确认
            clock = clock.AddMilliseconds(500);
            var d = f.Tick();
            Check(c == LoginFlow.Step.None && d0 == LoginFlow.Step.None && d == LoginFlow.Step.SendPassword && f.PasswordSent,
                "P1-3 对照：冒号结尾 + 后面静默 ≥150ms → Tick 确认后 SendPassword", $"c={c} d0={d0} d={d}");
        }
        {
            // 候选行后面又来非空白字符（文档正文）→ 候选作废；换行结束也不触发。
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = new LoginFlow(flowProfile, () => clock) { PromptSettleMs = 150 };
            var a = f.Feed(B("Password: "));
            var b = f.Feed(B("not-a-prompt\r\n")); // 紧接着跑来文字 → 之前那条只是普通文本
            clock = clock.AddMilliseconds(500);
            var c = f.Tick();
            Check(a == LoginFlow.Step.None && b == LoginFlow.Step.None && c == LoginFlow.Step.None && !f.PasswordSent,
                "P1-3：冒号后马上又来非空白文字 → 候选作废（不是“提示后静默”）");
        }
        {
            // 认不出任何“登录成功”提示符（密钥登录 + 提示符风格不认识）→ 仍由硬窗口兜底（到点先于匹配停止）
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var g = NewFlow(flowProfile, () => clock);
            var s1 = g.Feed(B("Welcome\r\n[my-host] "));
            Check(s1 == LoginFlow.Step.None && !g.SessionEntered, "无法识别的提示符（] 结尾）→ 不判 SessionEntered（不假装成功）");
            clock = clock.AddSeconds(61);
            var s2 = g.Feed(B("See docs: password: hunter2\r\n"));
            Check(s2 == LoginFlow.Step.Stop && !g.PasswordSent && g.StopReason is not null && g.StopReason!.Contains("expired"),
                "P1-3：认不出提示符时，硬窗口到点仍停（先于匹配，不依赖横幅/提示符样式）");
        }

        // P1-1（复审）：按整行分类 —— 任意字节切分不得改变结果（尤其 "One-time password" + ":"）。
        (string steps, bool pwd, bool otp, bool sess, bool rej, string? stop) RunChunks(Profile prof, params byte[][] chunks)
        {
            var ff = NewFlow(prof);
            var all = new List<string>();
            foreach (var ch in chunks)
            {
                var s = ff.Feed(ch);
                while (s != LoginFlow.Step.None)
                {
                    all.Add(s.ToString());
                    s = ff.HasPending ? ff.NextPending() : LoginFlow.Step.None;
                }
            }
            return (string.Join(",", all), ff.PasswordSent, ff.OtpSent, ff.SessionEntered, ff.AuthRejected, ff.StopReason);
        }
        {
            var bytes = B("One-time password: ");
            var whole = RunChunks(flowProfile, bytes);
            Check(whole.steps == "Stop" && !whole.pwd && !whole.otp, "P1-1：整段 One-time password: → 歧义 Stop、都不填", $"{whole.steps} pwd={whole.pwd} otp={whole.otp}");
            var bad = new List<int>();
            for (int i = 1; i < bytes.Length; i++)
                if (!RunChunks(flowProfile, bytes[..i], bytes[i..]).Equals(whole)) bad.Add(i);
            Check(bad.Count == 0, $"P1-1：One-time password: 在全部 {bytes.Length - 1} 个字节切分点结果一致（不会先发验证码再发密码）",
                bad.Count > 0 ? "不一致切分点: " + string.Join(",", bad) : null);
        }
        {
            // 复核者给的场景：第一块 "One-time password"、第二块 ":"（甚至逐字节）→ 仍必须只是歧义 Stop
            var a = RunChunks(flowProfile, B("One-time password"), B(":"));
            Check(a.steps == "Stop" && !a.pwd && !a.otp, "P1-1：'One-time password' + ':' 两块 → 仍歧义 Stop（不先发 OTP 再发密码）", $"{a.steps} pwd={a.pwd} otp={a.otp}");
            var b = RunChunks(flowProfile, B("One-time pass"), B("word:"), B(" "));
            Check(b.steps == "Stop" && !b.pwd && !b.otp, "P1-1：'One-time pass' + 'word:' + ' ' → 同样歧义 Stop");
        }
        {
            // 其他提示/序列：所有切分点结果与整段一致
            foreach (var text in new[] { "Password: ", "Your 2nd factor (pezhao): ", "Password: \nYour 2nd factor (pezhao): " })
            {
                var bytes = B(text);
                var whole = RunChunks(flowProfile, bytes);
                var bad = new List<int>();
                for (int i = 1; i < bytes.Length; i++)
                    if (!RunChunks(flowProfile, bytes[..i], bytes[i..]).Equals(whole)) bad.Add(i);
                Check(bad.Count == 0, $"切分不变性：「{text.Replace("\n", "\\n")}」全部 {bytes.Length - 1} 个切分点结果一致（{whole.steps}）",
                    bad.Count > 0 ? "不一致切分点: " + string.Join(",", bad) : null);
            }
        }
        {
            // 中文提示词 + 多字节被切断：整行分类要能拼出「验证码：」
            var zhProfile = new Profile { Name = "z", Secret = "JBSWY3DPEHPK3PXP", Password = "pw", Patterns = new List<string> { "验证码" } };
            var bytes = B("请输入验证码：");
            var whole = RunChunks(zhProfile, bytes);
            Check(whole.steps == "SendOtp", "中文提示词「验证码」（全角冒号结尾）→ SendOtp", whole.steps);
            var bad = new List<int>();
            for (int i = 1; i < bytes.Length; i++)
                if (!RunChunks(zhProfile, bytes[..i], bytes[i..]).Equals(whole)) bad.Add(i);
            Check(bad.Count == 0, $"中文提示词在所有 {bytes.Length - 1} 个字节切分点（含多字节中间）结果一致");
        }

        {
            // 生产模式（PromptSettleMs = 150 + Tick）下切分也不变：同一条提示怎么切都得到同一结果。
            (string steps, bool pwd, bool otp, string? reason) RunProd(byte[][] chunks)
            {
                var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
                var ff = new LoginFlow(flowProfile, () => clock) { PromptSettleMs = 150 };
                var all = new List<string>();
                foreach (var ch in chunks)
                {
                    var s = ff.Feed(ch);
                    while (s != LoginFlow.Step.None) { all.Add(s.ToString()); s = ff.HasPending ? ff.NextPending() : LoginFlow.Step.None; }
                }
                clock = clock.AddMilliseconds(500);
                var t = ff.Tick();
                while (t != LoginFlow.Step.None) { all.Add(t.ToString()); t = ff.HasPending ? ff.NextPending() : LoginFlow.Step.None; }
                return (string.Join(",", all), ff.PasswordSent, ff.OtpSent, ff.StopReason);
            }
            var badProd = new List<string>();
            foreach (var text in new[] { "Password: ", "One-time password: ", "Your 2nd factor (pezhao): " })
            {
                var bytes = B(text);
                var whole = RunProd(new[] { bytes });
                for (int i = 1; i < bytes.Length; i++)
                    if (!RunProd(new[] { bytes[..i], bytes[i..] }).Equals(whole)) badProd.Add(text + "@" + i);
            }
            Check(badProd.Count == 0, "P1-1（生产模式 settle+Tick）：Password: / One-time password: / 2nd factor 任意切分结果一致",
                badProd.Count > 0 ? string.Join("; ", badProd) : null);
        }

        Console.WriteLine("[9b] 注入闸门 InjectionGate（复审 P1-4：可取消 + 写前锁内复查）");
        {
            var gate = new InjectionGate();
            var f = NewFlow(flowProfile);
            var steps = gate.Feed(f, B("Password: "));
            Check(steps.Contains(LoginFlow.Step.SendPassword), "闸门：Password: → SendPassword 动作");
            bool wrote = false;
            var r = gate.TryWrite(f, () => { wrote = true; return WriteResult.Complete(1); });
            Check(r.IsComplete && wrote, "闸门：状态还在认证中 → TryWrite 写入成功（Complete）");
        }
        {
            // 复核者场景：OTP 提示 → 任务在等下一个时间窗；期间用户手动输入验证码并成功（Last login 出现）→ 取消 → 不写
            var gate = new InjectionGate();
            var f = NewFlow(flowProfile);
            var s1 = gate.Feed(f, B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            Check(s1.Contains(LoginFlow.Step.SendOtp), "闸门：OTP 提示 → SendOtp（任务排队/等待时间窗中）");
            var s2 = gate.Feed(f, B("Last login: x\r\n[pezhao@lxplus.cern.ch ~]$ "));
            Check(s2.Contains(LoginFlow.Step.Stop) && f.SessionEntered, "闸门：用户已登录（Last login 出现）→ Stop");
            gate.Cancel();
            bool wrote = false;
            var r = gate.TryWrite(f, () => { wrote = true; return WriteResult.Complete(1); });
            Check(r.Status == WriteStatus.Cancelled && !wrote, "P1-4：等待中的 OTP 任务被取消后，TryWrite 锁内复查 → 不写（不会把验证码打进已登录终端）");
        }
        {
            var gate = new InjectionGate();
            var f = NewFlow(flowProfile);
            gate.Feed(f, B("Password: "));
            gate.Cancel(); // 连接结束
            bool wrote = false;
            Check(gate.TryWrite(f, () => { wrote = true; return WriteResult.Complete(1); }).Status == WriteStatus.Cancelled && !wrote, "P1-4：连接结束时 Cancel → 之后 TryWrite 不写");
        }
        {
            var gate = new InjectionGate();
            var f = NewFlow(flowProfile);
            gate.Feed(f, B("Password: "));
            bool wrote = false;
            gate.Cancel();
            // 取消后即使 flow 仍 CanAutoFill（连接结束时的典型情形）也不许写
            Check(gate.TryWrite(f, () => { wrote = true; return WriteResult.Complete(1); }).Status == WriteStatus.Cancelled && !wrote, "P1-4：Cancel 后即使 flow 仍可填也不写（取消优先）");
        }
        {
            var cts = new CancellationTokenSource();
            cts.Cancel();
            bool cancelled = false;
            try { Totp.NowFresh(6, 30, "SHA1", flowProfile.Key, 4, cts.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            Check(cancelled, "P1-4：Totp.NowFresh 接受 CancellationToken，已取消时立即抛出（等时间窗可被打断）");
        }

        Console.WriteLine("[10] 重试资格与预算（R1 复审后：可信证据资格 / 清理结果 / 本地错误 / 预算）");
        {
            RetryPolicy P(int max = 5, int[]? waits = null, long stable = 60_000, long win = 600_000, int rollMax = 10, bool jitter = false)
                => new RetryPolicy { MaxExtra = max, WaitsMs = waits ?? new[] { 2000, 4000, 8000, 16000, 30000 }, Jitter = jitter, StableResetMs = stable, RollingWindowMs = win, RollingMaxExtra = rollMax };
            RetryFacts F(
                bool exitKnown = true, int exit = 255, CleanupState cleanup = CleanupState.Clean, TargetEvidence target = TargetEvidence.Unknown,
                long? targetAt = null, long? disconnectAt = null, string? fault = null, FaultTrust faultTrust = FaultTrust.None,
                bool authRej = false, bool authUnknown = false, bool cred = false, bool manual = false,
                CommandKind kind = CommandKind.InteractiveSsh, bool auto = true, bool changed = false, bool cancelled = false,
                bool waitFailed = false, bool channelFault = false)
                => new RetryFacts
                {
                    ExitCodeKnown = exitKnown, ExitCode = exit, Cleanup = cleanup, Target = target, TargetConfirmedAtMs = targetAt, DisconnectAtMs = disconnectAt,
                    TransportFault = fault, FaultTrust = faultTrust, AuthRejected = authRej, AuthOutcomeUnknown = authUnknown, CredentialTouched = cred, ManualInput = manual,
                    CommandKind = kind, AutoReconnect = auto, ProfileChanged = changed, Cancelled = cancelled, WaitFailed = waitFailed, ChannelFault = channelFault,
                };
            long now = 1_000_000;
            var b0 = new RetryBudget(P(), () => now);
            RetryOutcome D(RetryFacts f, RetryBudget? b = null) => (b ?? new RetryBudget(P(), () => now)).Decide(f);

            // T01–T10（负例；每条都断言“没有预约”）
            Check(D(F()).Action == RetryAction.Manual && D(F()).Reason == "unknown-cause" && !b0.HasOutstandingReservation, "T01 无历史/无提示/无凭据，仅 255 → 人工（unknown-cause），零预约");
            Check(D(F(target: TargetEvidence.TerminalOnly)).Reason == "terminal-evidence-only", "T02 仅终端 shell 提示符 / Last login 后 255 → 人工（terminal-evidence-only），不授权");
            Check(D(F(target: TargetEvidence.TerminalOnly, cred: true)).Reason == "credentials-unconfirmed", "T03 已排队凭据/手工输入 + 仅终端提示符 → 人工（credentials-unconfirmed），不再发、不再拉");
            Check(D(F(target: TargetEvidence.JumpOnly)).Reason == "target-unconfirmed", "T08 只确认跳板、目标未知 → 人工（target-unconfirmed），零预约");
            Check(D(F(target: TargetEvidence.TerminalOnly, fault: "timeout", faultTrust: FaultTrust.TerminalOnly)).Reason == "terminal-evidence-only", "T05 终端文字含超时/重置（FaultTrust=TerminalOnly）→ 不授权（零预约）");
            // T06：清理失败/未确认——其他条件再有利也不重开（用“可信证据齐全”做对照）
            var favourable = F(target: TargetEvidence.Trusted, targetAt: 1000, disconnectAt: 2000, fault: "timeout", faultTrust: FaultTrust.Trusted);
            Check(D(favourable with { Cleanup = CleanupState.Failed }).Reason == "cleanup-failed", "T06a 清理失败 → 人工（cleanup-failed），即使目标/故障证据齐全也不重开");
            Check(D(favourable with { Cleanup = CleanupState.Unknown }).Reason == "cleanup-unconfirmed", "T06b 清理未确认 → 人工（cleanup-unconfirmed），不重开");
            Check(D(favourable with { Cleanup = CleanupState.Clean }).Action == RetryAction.Retry, "对照：同样的可信证据 + 清理成功 → 才允许重试");
            // T09：本地失败（退出码未知 / 等待失败 / 通道错误）
            Check(D(F(exitKnown: false)).Reason == "local-error", "T09a 退出码未知 → local-error（不按 0/255 处理）");
            Check(D(F(waitFailed: true)).Reason == "local-error", "T09b 进程等待失败 → local-error");
            Check(D(F(channelFault: true)).Reason == "local-error", "T09c 通道错误（读失败）→ local-error");
            // T10：正常退出 / 认证拒绝 / 关闭重连 / 单次命令
            Check(D(F(exit: 0)).Action == RetryAction.Stop && D(F(exit: 0)).Reason == "exit-code-not-255", "T10a 正常退出 → Stop");
            Check(D(F(authRej: true)).Reason == "auth-rejected", "T10b 认证拒绝 → Stop");
            Check(D(F(auto: false)).Reason == "auto-reconnect-off", "T10c 重连开关关 → Stop");
            Check(D(F(kind: CommandKind.OneShot)).Reason == "one-shot-mode", "T10d 单次命令 → Stop");
            Check(D(F(changed: true)).Reason == "profile-changed", "T10e 档案版本变了 → 人工");
            Check(D(F(authUnknown: true, target: TargetEvidence.TerminalOnly)).Reason == "auth-outcome-unknown", "T10f 认证结果未知 → 人工");
            Check(D(F(cancelled: true)).Action == RetryAction.Stop && D(F(cancelled: true)).Reason == "user-cancelled", "T10g 取消 → Stop");

            // ---- 两条肯定路径（只允许纯逻辑注入可信事实）----
            {
                long t = 100_000;
                var bud = new RetryBudget(P(), () => t);
                var oA = bud.Decide(F(target: TargetEvidence.Trusted, targetAt: 90_000, disconnectAt: t, fault: "timeout", faultTrust: FaultTrust.Trusted));
                Check(oA.Action == RetryAction.Retry && oA.Reason == "trusted-transport-fault" && oA.DelayMs == 2000 && oA.RetriesUsed == 0, "路径 A：可信目标确认 + 可信暂时传输故障 → Retry（2s，第 1 次）", $"{oA}");
                var r = bud.TryReserve(t, out _); Check(r is not null, "路径 A：可预约"); bud.TryConsume(r!, t); bud.CommitLaunch(r!, t);
                Check(bud.ExtraLaunched == 1 && !bud.HasOutstandingReservation, "CommitLaunch 后 ExtraLaunched=1、预约已消费");
                t += 2000;
                var oB = bud.Decide(F(target: TargetEvidence.Unknown, fault: "reset", faultTrust: FaultTrust.Trusted, disconnectAt: t));
                Check(oB.Action == RetryAction.Retry && oB.Reason == "recovery-plan-transient-fault" && oB.DelayMs == 4000 && oB.RetriesUsed == 1, "路径 B：同一恢复计划内、认证前可信暂时故障 → Retry（4s，第 2 次）", $"{oB}");
                Check(bud.Decide(F(target: TargetEvidence.Unknown, fault: "reset", faultTrust: FaultTrust.Trusted, cred: true)).Reason == "credentials-unconfirmed", "路径 B 中若本轮碰过凭据 → 不重试（credentials-unconfirmed）");
                Check(bud.Decide(F(target: TargetEvidence.Unknown, fault: "timeout", faultTrust: FaultTrust.TerminalOnly)).Reason == "cause-unconfirmed", "恢复计划内但只有终端文字故障 → 人工（cause-unconfirmed）");
            }
            // T07 / 稳定时长：用“失联时刻 - 可信确认时刻”，等待登录与清理时间不进公式
            {
                long nowMs = 1_000_000;
                RetryBudget FreshUsed5()
                {
                    var b = new RetryBudget(P(max: 5), () => nowMs);
                    // 先建立恢复计划（1 次可信确认 + 故障），然后连续 5 次额外启动（每次都走路径 A、在线很短=<60s）
                    for (int i = 0; i < 5; i++)
                    {
                        var d = b.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 20_000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                        var rr = b.TryReserve(nowMs, out _);
                        if (d.Action != RetryAction.Retry || rr is null) break;
                        b.TryConsume(rr, nowMs); b.CommitLaunch(rr, nowMs);
                        nowMs += 1000;
                    }
                    return b;
                }
                var b7 = FreshUsed5();
                Check(b7.ExtraLaunched == 5, "T07 准备：已用 5 次额外启动", $"used={b7.ExtraLaunched}");
                // 登录等 58s + 确认目标后只在线 1s + 清理 2s：可信确认时刻 = 失联前 1s → 不重置
                var o7 = b7.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 1000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                Check(o7.Action == RetryAction.Manual && o7.Reason == "limit-reached" && o7.RetriesUsed == 5, "T07 登录等 58s、确认后在线 1s、清理 2s → 在线仅 1s，不清零（仍 5/5）→ limit-reached", $"{o7.Action}/{o7.Reason} used={o7.RetriesUsed}");
                // 边界：59_999 不重置；60_000 重置
                var bA = FreshUsed5();
                var o59999 = bA.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 59_999, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                Check(o59999.Action == RetryAction.Manual && o59999.Reason == "limit-reached", "边界 59,999 ms（在线）→ 不重置，limit-reached");
                var bB = FreshUsed5();
                var o60000 = bB.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 60_000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                Check(o60000.Action == RetryAction.Retry && o60000.RetriesUsed == 0 && bB.ExtraLaunched == 0, "边界 60,000 ms（在线）→ 重置连续计数（RetriesUsed=0，可再重试）", $"{o60000.Action} used={o60000.RetriesUsed}");
                // 先后矛盾/缺失 → 不重置
                var bC = FreshUsed5();
                Check(bC.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs + 5000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted)).Reason == "limit-reached", "时间先后矛盾（确认时刻晚于失联）→ 不重置");
                var bD = FreshUsed5();
                Check(bD.Decide(F(target: TargetEvidence.Trusted, targetAt: null, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted)).Reason == "limit-reached", "缺可信确认时刻 → 不算可信确认、不重置（仍 5/5 → limit-reached）");
                var bE = new RetryBudget(P(), () => nowMs);
                Check(bE.Decide(F(target: TargetEvidence.Trusted, targetAt: null, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted)).Reason == "cause-unconfirmed", "无恢复计划 + 缺可信确认时刻 → 人工（cause-unconfirmed）");
            }
            // 预算：5 次后 limit-reached；滚动窗口 10 次与边界；退避序列；抖动边界
            {
                long nowMs = 5_000_000;
                var b = new RetryBudget(P(max: 5), () => nowMs);
                var waits = new List<int>();
                int commits = 0;
                for (int i = 0; i < 10; i++)
                {
                    // 每次都走“路径 A + 60s 稳定”：连续计数被重置，专测滚动窗口
                    var o = b.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 60_000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                    if (o.Action != RetryAction.Retry) { Check(o.Reason == "rolling-limit" && o.RollingUsed == 10 && o.RollingMax == 10 && o.RollingWindowSec == 600, "滚动上限：10 分钟内第 11 次 → rolling-limit，并带滚动计数/窗口", $"{o.Reason} used={o.RollingUsed}/{o.RollingMax} win={o.RollingWindowSec}"); break; }
                    waits.Add(o.DelayMs);
                    var rr = b.TryReserve(nowMs, out _); if (rr is null) { Check(false, "预算测试：TryReserve 不应失败"); break; }
                    b.TryConsume(rr, nowMs); b.CommitLaunch(rr, nowMs); commits++;
                    nowMs += 5000;
                }
                Check(commits == 10 && b.RollingUsed(nowMs) == 10, "滚动窗口内恰好允许 10 次额外启动（即使连续计数每次都被 60s 稳定重置）", $"commits={commits} rolling={b.RollingUsed(nowMs)}");
                Check(b.TryReserve(nowMs, out var deny) is null && deny == "rolling-limit", "TryReserve：滚动窗口满 → 拒绝（rolling-limit）", $"deny={deny}");
                // 窗口边界：恰好 600_000ms 前的启动仍算在内（[now-window, now]）；超过 1ms 不再算
                var b2 = new RetryBudget(P(max: 100), () => nowMs);
                // 手工建立 10 次启动（直接走 reserve/consume/commit）
                for (int i = 0; i < 10; i++) { var rr = b2.TryReserve(nowMs, out _); if (rr is null) break; b2.TryConsume(rr, nowMs); b2.CommitLaunch(rr, nowMs); }
                Check(b2.RollingUsed(nowMs + 600_000) == 10, "窗口边界：恰好 600,000 ms 前的启动仍计入滚动窗口（边界包含）", $"{b2.RollingUsed(nowMs + 600_000)}");
                Check(b2.RollingUsed(nowMs + 600_001) == 0, "窗口边界：超过 600,000 ms 的启动不再计入", $"{b2.RollingUsed(nowMs + 600_001)}");
            }
            {
                long nowMs = 7_000_000;
                var b = new RetryBudget(P(max: 5, waits: new[] { 2000, 4000, 8000, 16000, 30000 }), () => nowMs);
                var got = new List<int>();
                for (int i = 0; i < 5; i++)
                {
                    var o = b.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 1000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                    got.Add(o.DelayMs);
                    var rr = b.TryReserve(nowMs, out _)!; b.TryConsume(rr, nowMs); b.CommitLaunch(rr, nowMs);
                }
                Check(got.SequenceEqual(new[] { 2000, 4000, 8000, 16000, 30000 }), "退避序列：2/4/8/16/30 秒（连续短连接不重置）", string.Join(',', got));
                var oLast = b.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 1000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted));
                Check(oLast.Action == RetryAction.Manual && oLast.Reason == "limit-reached" && oLast.RetriesUsed == 5 && oLast.RetriesLimit == 5, "额外 5 次已满 → 第 6 次 limit-reached（已用 5/5）", $"{oLast.Reason} {oLast.RetriesUsed}/{oLast.RetriesLimit}");
                var bJ = new RetryBudget(P(max: 5, jitter: true), () => nowMs, () => 1.0);
                Check(bJ.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 1000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted)).DelayMs == 2300, "抖动：rng=1 → 2s × 1.15 = 2300ms");
                var bJ0 = new RetryBudget(P(max: 5, jitter: true), () => nowMs, () => 0.0);
                Check(bJ0.Decide(F(target: TargetEvidence.Trusted, targetAt: nowMs - 1000, disconnectAt: nowMs, fault: "timeout", faultTrust: FaultTrust.Trusted)).DelayMs == 1700, "抖动：rng=0 → 2s × 0.85 = 1700ms");
            }
            // 预约/取消/竞态（R1 §三：可控屏障的最小逻辑版）
            {
                long t = 9_000_000;
                var b = new RetryBudget(P(max: 5), () => t);
                var r1 = b.TryReserve(t, out var deny1);
                Check(r1 is not null && b.HasOutstandingReservation, "TryReserve 成功 → 有未消费预约");
                Check(b.TryReserve(t, out var deny2) is null && deny2 == "busy", "已有未消费预约 → 第二次 TryReserve 拒绝（busy）");
                b.Cancel();
                Check(!b.TryConsume(r1!, t) && b.TryReserve(t, out var deny3) is null && deny3 == "user-cancelled", "取消后：TryConsume 失败、TryReserve 失败（取消优先）");
                Check(b.ExtraLaunched == 0 && b.ReservationCount == 1, "取消/未提交的预约不计启动（ExtraLaunched=0）");
                // 重复计时唤醒：同一预约只能被消费一次
                var b2 = new RetryBudget(P(max: 5), () => t);
                var r2 = b2.TryReserve(t, out _)!;
                Check(b2.TryConsume(r2, t) && !b2.TryConsume(r2, t), "同一预约 TryConsume 只有第一次成功（重复唤醒不会重复创建）");
                b2.CommitLaunch(r2, t);
                Check(b2.ExtraLaunched == 1, "CommitLaunch 后记 1 次启动");
                // Abort（创建失败/未消费）→ 不记启动、释放预约
                var b3 = new RetryBudget(P(max: 5), () => t);
                var r3 = b3.TryReserve(t, out _)!;
                b3.AbortReservation(r3);
                Check(b3.ExtraLaunched == 0 && !b3.HasOutstandingReservation && b3.TryReserve(t, out _) is not null, "AbortReservation（创建失败）→ 不计启动、释放预约、可再预约");
                // 限次：5 次启动后 TryReserve 拒绝
                var b4 = new RetryBudget(P(max: 2), () => t);
                for (int i = 0; i < 2; i++) { var rr = b4.TryReserve(t, out _)!; b4.TryConsume(rr, t); b4.CommitLaunch(rr, t); }
                Check(b4.TryReserve(t, out var d4) is null && d4 == "limit-reached", "2/2 次已用 → TryReserve 拒绝（limit-reached）", $"deny={d4}");
            }
        }

        Console.WriteLine("[11] 全局参数边界 / ssh.exe 命令重建 / 临时配置作用域");
        {
            string? lo;
            var a1 = Program.StripGlobalOptions(new List<string> { "run", "cern", "--", "ssh", "-l", "pezhao", "lxplus" }, out lo);
            Check(lo is null && string.Join(" ", a1) == "run cern -- ssh -l pezhao lxplus", "`--` 之后的 `-l pezhao` 原样保留（wtop run cern -- ssh -l pezhao lxplus）");
            var a2 = Program.StripGlobalOptions(new List<string> { "--lang", "en", "list" }, out lo);
            Check(lo == "en" && string.Join(" ", a2) == "list", "开头 --lang en 被摘掉");
            var a3 = Program.StripGlobalOptions(new List<string> { "list", "--lang", "en" }, out lo);
            Check(lo == "en" && string.Join(" ", a3) == "list", "命令后 --lang en 照旧可用");
            var a4 = Program.StripGlobalOptions(new List<string> { "-l", "en", "ssh", "cern" }, out lo);
            Check(lo == "en" && string.Join(" ", a4) == "ssh cern", "开头的 -l en 当全局语言");
            var a5 = Program.StripGlobalOptions(new List<string> { "ssh", "cern", "-l", "pezhao" }, out lo);
            Check(lo is null && string.Join(" ", a5) == "ssh cern -l pezhao", "子命令后面的 -l pezhao 留给 ssh，不当语言开关");
        }
        Check(NodePicker.InsertConfigFlag("ssh.exe -o Foo=1 lxplus", @"C:\t\a.cfg") == "ssh.exe -F \"C:\\t\\a.cfg\" -o Foo=1 lxplus", "ssh.exe 命令重建保留可执行文件名（不再删成 .exe）");
        Check(NodePicker.InsertConfigFlag("ssh lxplus", @"C:\t\a.cfg") == "ssh -F \"C:\\t\\a.cfg\" lxplus", "ssh 命令重建正常");
        Check(Program.AugmentKeepAlive("ssh.exe lxplus").StartsWith("ssh.exe -o ServerAliveInterval=15 "), "ssh.exe 命令也补保活参数（不再只认 ssh 前缀）");

        {
            var sampleCfg = string.Join("\n", new[]
            {
                "ServerAliveInterval 11",
                "ServerAliveCountMax 2",
                "Host foo",
                "    HostName foo.example",
                "    User u1",
                "Host lxplus",
                "    HostName lxplus.cern.ch",
                "    User pezhao",
                "    ServerAliveInterval 60",
                "",
            });
            var builtCfgText = NodePicker.BuildTempConfigText(sampleCfg, "lxplus", "10.11.12.13", "lxplus.cern.ch");
            Check(builtCfgText.StartsWith("# wtop node-pick override") && builtCfgText.Contains("\nHost lxplus\n    HostName 10.11.12.13\n    HostKeyAlias lxplus.cern.ch\n\nHost *\nServerAliveInterval 11\n"),
                "临时配置：覆盖块后用 `Host *` 关闭作用域，原文接在后面");

            Dictionary<string, string>? SshG(string cfgPath, string host)
            {
                try
                {
                    var psi = new ProcessStartInfo("ssh")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                    };
                    psi.ArgumentList.Add("-G");
                    psi.ArgumentList.Add("-F"); psi.ArgumentList.Add(cfgPath);
                    psi.ArgumentList.Add(host);
                    using var pr = Process.Start(psi);
                    if (pr is null) return null;
                    var outp = pr.StandardOutput.ReadToEnd();
                    if (!pr.WaitForExit(8000) || pr.ExitCode != 0) return null;
                    var d = new Dictionary<string, string>();
                    foreach (var line in outp.Split('\n'))
                    {
                        var t = line.Trim();
                        if (t.Length == 0) continue;
                        int sp = t.IndexOf(' ');
                        if (sp < 0) d[t] = ""; else d[t[..sp]] = t[(sp + 1)..];
                    }
                    return d;
                }
                catch { return null; }
            }
            bool SameConfig(Dictionary<string, string> x, Dictionary<string, string> y)
            {
                if (x.Count != y.Count) return false;
                foreach (var kv in x)
                    if (!y.TryGetValue(kv.Key, out var v) || v != kv.Value) return false;
                return true;
            }

            var td = MakeTempDir("wtop-selftest-cfg-");
            try
            {
                Directory.CreateDirectory(td);
                var origPath = Path.Combine(td, "orig.cfg");
                var builtPath = Path.Combine(td, "built.cfg");
                File.WriteAllText(origPath, sampleCfg);
                File.WriteAllText(builtPath, builtCfgText);
                var gOrigFoo = SshG(origPath, "foo");
                var gBuiltFoo = SshG(builtPath, "foo");
                var sshOk = gOrigFoo is not null && gBuiltFoo is not null;
                if (sshOk)
                {
                    Check(SameConfig(gOrigFoo!, gBuiltFoo!), "ssh -G 对比：非 override 主机（foo）的有效配置与原配置完全一致（全局设置没被吞）");
                    var gOrigLx = SshG(origPath, "lxplus");
                    var gBuiltLx = SshG(builtPath, "lxplus");
                    Check(gBuiltLx is not null && gBuiltLx.GetValueOrDefault("hostname") == "10.11.12.13" && gBuiltLx.GetValueOrDefault("hostkeyalias") == "lxplus.cern.ch",
                        "ssh -G：override 主机 hostname=所选 IP、hostkeyalias=原域名");
                    Check(gBuiltLx is not null && gOrigLx is not null
                          && gBuiltLx.GetValueOrDefault("user") == gOrigLx.GetValueOrDefault("user")
                          && gBuiltLx.GetValueOrDefault("serveraliveinterval") == gOrigLx.GetValueOrDefault("serveraliveinterval")
                          && gBuiltLx.GetValueOrDefault("serveralivecountmax") == gOrigLx.GetValueOrDefault("serveralivecountmax"),
                        "ssh -G：override 主机的其余有效选项（user / keepalive）与原配置一致");
                }
                else
                {
                    Console.WriteLine("  (跳过 ssh -G 对比：本机 ssh 不可用)");
                }
            }
            catch (Exception ex)
            {
                Check(false, "ssh -G 对比临时配置", ex.Message);
            }
            finally
            {
                try { Directory.Delete(td, true); } catch { }
            }
        }

        Console.WriteLine("[12] 档案保存原子性 / 旧档案迁移标记 / HOTP 拒绝");
        if (OperatingSystem.IsWindows())
        {
            var oldHome = Environment.GetEnvironmentVariable("WTOP_HOME");
            var th = MakeTempDir("wtop-selftest-home-");
            Environment.SetEnvironmentVariable("WTOP_HOME", th);
            try
            {
                var p1 = new Profile { Name = "t1", Secret = "JBSWY3DPEHPK3PXP", Issuer = "I", Account = "a", Password = "pw", NodeOptimize = true };
                ProfileStore.Save(p1);
                var loaded = ProfileStore.Load("t1");
                Check(loaded.Secret == p1.Secret && loaded.Password == "pw" && loaded.NodeOptimize, "Save → Load 往返正常（临时 WTOP_HOME）");
                var file = Path.Combine(ProfileStore.ProfilesDir, "t1.bin");
                var before = File.ReadAllBytes(file);
                bool threw = false;
                using (var lockFs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    try { ProfileStore.Save(p1); }
                    catch (IOException) { threw = true; }
                    catch (UnauthorizedAccessException) { threw = true; }
                }
                Check(threw, "目标档案被占用（模拟写入失败）→ Save 抛异常而不是悄悄成功");
                Check(File.ReadAllBytes(file).SequenceEqual(before), "保存失败后原档案字节完好（没有被截断/覆盖）");
                Check(Directory.GetFiles(ProfileStore.ProfilesDir, "*.tmp").Length == 0, "保存失败不留下临时文件");
            }
            finally
            {
                Environment.SetEnvironmentVariable("WTOP_HOME", oldHome);
                try { Directory.Delete(th, true); } catch { }
            }
        }
        else Console.WriteLine("SKIP Windows encrypted profile replacement");
        {
            var root = MakeTempDir("wtop-selftest-mig-");
            try
            {
                // 场景：data 目录已被部署脚本/启动器提前创建（空、无档案），旧目录有档案 → 仍应迁移
                var dataDir = Path.Combine(root, "data");
                Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
                var legacyDir = Path.Combine(root, "legacy", "profiles");
                Directory.CreateDirectory(legacyDir);
                File.WriteAllBytes(Path.Combine(legacyDir, "cern.bin"), new byte[] { 1, 2, 3 });
                var did = ProfileStore.MigrateLegacyOnce(dataDir, legacyDir);
                Check(did && File.Exists(Path.Combine(dataDir, "profiles", "cern.bin")), "data 目录已存在（启动器预建）也仍会迁移旧档案");
                Check(File.Exists(Path.Combine(dataDir, ".migration-v1")), "迁移后写独立标记文件 .migration-v1");
                Directory.Delete(Path.Combine(dataDir, "profiles"), true);
                var did2 = ProfileStore.MigrateLegacyOnce(dataDir, legacyDir);
                Check(!did2 && !Directory.Exists(Path.Combine(dataDir, "profiles")), "有标记后不再迁移（清空新档案也不会复活旧种子）");
                var dataDir2 = Path.Combine(root, "data2");
                var did3 = ProfileStore.MigrateLegacyOnce(dataDir2, legacyDir);
                Check(did3 && File.Exists(Path.Combine(dataDir2, "profiles", "cern.bin")), "全新（data 目录不存在）也迁移");
                var dataDir3 = Path.Combine(root, "data3");
                var did4 = ProfileStore.MigrateLegacyOnce(dataDir3, Path.Combine(root, "no-such-legacy"));
                Check(!did4 && File.Exists(Path.Combine(dataDir3, ".migration-v1")), "无旧数据时不复制、只写标记");

                // 续传（复审：迁移中途失败恢复）：第 1 个复制成功、第 2 个失败 → 不写标记；下次只补缺的那个
                var dataDir4 = Path.Combine(root, "data4");
                var legacyDir4 = Path.Combine(root, "legacy4");
                Directory.CreateDirectory(legacyDir4);
                File.WriteAllBytes(Path.Combine(legacyDir4, "a.bin"), new byte[] { 1 });
                File.WriteAllBytes(Path.Combine(legacyDir4, "b.bin"), new byte[] { 2 });
                Directory.CreateDirectory(Path.Combine(dataDir4, "profiles", "b.bin")); // 同名目录挡住 → 复制 b 失败
                bool threwOnPartial = false;
                try { ProfileStore.MigrateLegacyOnce(dataDir4, legacyDir4); }
                catch (IOException) { threwOnPartial = true; }
                catch (UnauthorizedAccessException) { threwOnPartial = true; }
                Check(threwOnPartial, "迁移中途失败（第 2 个档案复制失败）→ 抛异常");
                Check(File.Exists(Path.Combine(dataDir4, "profiles", "a.bin")) && !File.Exists(Path.Combine(dataDir4, ".migration-v1")),
                    "中途失败：已复制的第 1 个保留，但不写完成标记");
                Directory.Delete(Path.Combine(dataDir4, "profiles", "b.bin")); // 障碍拿掉
                var did5 = ProfileStore.MigrateLegacyOnce(dataDir4, legacyDir4);
                Check(did5 && File.Exists(Path.Combine(dataDir4, "profiles", "b.bin")) && File.Exists(Path.Combine(dataDir4, ".migration-v1")),
                    "下次启动续传：只补缺的第 2 个档案，成功后写标记");
                var did6 = ProfileStore.MigrateLegacyOnce(dataDir4, legacyDir4);
                Check(!did6, "续传完成后再调用不会重复复制");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }
        Check(!OtpAuthUri.IsTotp(OtpAuthUri.Parse("otpauth://hotp/CERN%3Apezhao?secret=JBSWY3DPEHPK3PXP&counter=1")), "HOTP 链接被识别为非 TOTP（GUI/CLI 统一拒绝，不会重建成 TOTP）");
        Check(OtpAuthUri.IsTotp(OtpAuthUri.Parse("otpauth://totp/CERN%3Apezhao?secret=JBSWY3DPEHPK3PXP")), "TOTP 链接正常");

        Console.WriteLine("[13] 中文提示词（UTF-8 字节匹配）");
        {
            var dc = new PromptDetector(new[] { "验证码" });
            Check(dc.Feed(Encoding.UTF8.GetBytes("请输入验证码：")), "中文提示词「验证码」能匹配中文输出");
            var dc2 = new PromptDetector(new[] { "验证码" });
            var bytes = Encoding.UTF8.GetBytes("请输入验证码：");
            Check(!dc2.Feed(bytes.AsSpan(0, 10)), "中文提示词跨块：前半段不触发");
            Check(dc2.Feed(bytes.AsSpan(10)), "中文提示词跨块：UTF-8 多字节被切断也能拼出来");
        }

        Console.WriteLine("[14] 复审回归（HEAD 7b36e7a 的 4 条意见）—— 修复前这些应失败");
        {
            // ① 未保存密码时不得产生 SendPassword / PasswordSent
            var noPwd = new Profile { Name = "np", Secret = "JBSWY3DPEHPK3PXP", Password = null };
            var f = NewFlow(noPwd);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            Check(a == LoginFlow.Step.None && !f.PasswordSent, "① Password=null 收到 Password: → 不产生 SendPassword、PasswordSent=false", $"step={a} pwdSent={f.PasswordSent}");
            var f2 = NewFlow(new Profile { Name = "np2", Secret = "JBSWY3DPEHPK3PXP", Password = "" });
            var a2 = f2.Feed(B("Password: "));
            Check(a2 == LoginFlow.Step.None && !f2.PasswordSent, "① Password=\"\" 收到 Password: → 同上", $"step={a2} pwdSent={f2.PasswordSent}");
            var f3 = NewFlow(noPwd);
            var s1 = f3.Feed(B("user@host's password: "));
            var s2 = f3.Feed(B("Your 2nd factor (pezhao): "));
            Check(s1 == LoginFlow.Step.None && s2 == LoginFlow.Step.SendOtp && !f3.PasswordSent && f3.OtpSent, "① 未保存密码：密码提示后 CERN 验证码提示 → 只发验证码", $"s1={s1} s2={s2}");
            var f4 = NewFlow(noPwd);
            f4.Feed(B("Password: "));
            var rep = f4.Feed(B("\r\nPassword: "));
            Check(rep == LoginFlow.Step.None && !f4.AuthRejected, "① 未保存密码、密码提示重复 → 不因“自动密码重复”判 AuthRejected", $"step={rep} rej={f4.AuthRejected}");
        }
        {
            // ② 窗口过期后仍要观察认证拒绝
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            var a = f.Feed(B("Password: "));
            clock = clock.AddSeconds(61);
            var b = f.Feed(B("some text\r\n"));
            var c = f.Feed(B("Permission denied, please try again.\r\n"));
            Check(a == LoginFlow.Step.SendPassword, "② 场景：先发密码");
            Check(b == LoginFlow.Step.Stop && f.StopReason is not null && f.StopReason!.Contains("expired"), "② 61s 后 → 窗口过期 Stop", $"b={b} reason={f.StopReason}");
            Check(f.AuthRejected, "② 窗口过期后收到 Permission denied → 仍记录 AuthRejected", $"rej={f.AuthRejected} reason={f.StopReason}");
            Check(new RetryBudget(new RetryPolicy { Jitter = false }, () => 0).Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, Target = TargetEvidence.TerminalOnly, AuthRejected = f.AuthRejected, CredentialTouched = f.PasswordSent || f.OtpSent || f.PasswordPromptSeen }).Action == RetryAction.Stop,
                "② 历史 everHealthy=true + 本轮超时后认证拒绝 + 255 → 不重连（authRejected → Stop）");
        }
        {
            // ③ 提示后带终端控制序列
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = new LoginFlow(flowProfile, () => clock) { PromptSettleMs = 150 };
            var a = f.Feed(Encoding.ASCII.GetBytes("Password: \x1b[?25h"));
            clock = clock.AddMilliseconds(500);
            var b = f.Tick();
            Check(b == LoginFlow.Step.SendPassword && f.PasswordSent, "③ Password: 后带光标显示序列 \\x1b[?25h → Tick 后仍 SendPassword", $"a={a} b={b} pwd={f.PasswordSent}");
        }
        {
            // ④ 普通 two-factor 说明不算验证码被拒
            var f = NewFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            f.Feed(B("Your 2nd factor (pezhao): "));
            var a = f.Feed(B("Please set up two-factor authentication on your account\r\n"));
            Check(a == LoginFlow.Step.None && !f.AuthRejected, "④ 发 OTP 后出现普通 two-factor 说明 → 不判 AuthRejected", $"step={a} rej={f.AuthRejected}");
            var b = f.Feed(B("Last login: Thu Dec 18 10:00:00 2026 from 1.2.3.4\r\n[pezhao@host ~]$ "));
            Check(b == LoginFlow.Step.Stop && f.SessionEntered, "④ 该说明后出现 Last login → 正常进入会话", $"b={b} sess={f.SessionEntered}");
        }


        Console.WriteLine("[15] 发送集成测试：状态机 + 闸门 + 假写入器（断言写出的字节/次数；生产默认 PromptSettleMs=150 + Tick）");
        {
            // ① Password=null：密码提示（等满静默确认）→ 零写入、无回车
            var rig = new FlowRig(new Profile { Name = "n1", Secret = "JBSWY3DPEHPK3PXP", Password = null });
            rig.Feed("(pezhao@lxplus.cern.ch) Password: ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && !rig.Flow.PasswordSent && rig.Flow.PasswordPromptSeen,
                "① Password=null + Password:（Tick 确认后）→ 零写入、无空回车；仍识别到密码提示", $"writes={rig.WriteCalls} pwdSent={rig.Flow.PasswordSent} seen={rig.Flow.PasswordPromptSeen}");
        }
        {
            var rig = new FlowRig(new Profile { Name = "n2", Secret = "JBSWY3DPEHPK3PXP", Password = "" });
            rig.Feed("Password: ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && !rig.Flow.PasswordSent, "① Password=\"\" + 密码提示 → 零写入（不写空回车）");
        }
        {
            // ① 未保存密码：密码提示 → CERN 验证码提示 → 只写出验证码一次
            var rig = new FlowRig(new Profile { Name = "n3", Secret = "JBSWY3DPEHPK3PXP", Password = null });
            rig.Feed("(pezhao@lxplus.cern.ch) Password: ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && rig.Flow.PasswordPromptSeen && !rig.Flow.PasswordSent, "① 未保存密码：密码提示后没有写任何东西");
            rig.Feed("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && rig.SawOtp && !rig.SawOther && rig.Flow.OtpSent && !rig.Flow.PasswordSent,
                "① 未保存密码：随后 CERN 验证码提示 → 只写出验证码一次（6 位 + 回车）", $"calls={rig.WriteCalls} pw={rig.SawPassword} otp={rig.SawOtp} other={rig.SawOther}");
        }
        {
            // ① 未保存密码 + 密码提示重复 → 无写入、不 AuthRejected
            var rig = new FlowRig(new Profile { Name = "n4", Secret = "JBSWY3DPEHPK3PXP", Password = null });
            rig.Feed("Password: "); rig.AdvanceTick(500); rig.Finish();
            rig.Feed("\r\nPassword: "); rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && !rig.Flow.AuthRejected, "① 未保存密码 + 密码提示重复 → 零写入、不 AuthRejected", $"writes={rig.WriteCalls} rej={rig.Flow.AuthRejected}");
        }
        {
            // ① 已保存非空密码（含空格、末尾有空格）：原样发一次，不 Trim
            var rig = new FlowRig(new Profile { Name = "s1", Secret = "JBSWY3DPEHPK3PXP", Password = "pw with space " });
            rig.Feed("(pezhao@lxplus.cern.ch) Password: ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && rig.SawPassword && !rig.SawOther && rig.Flow.PasswordSent,
                "已保存密码：密码提示 → 写出一次密码原文（不 Trim，含空格）+ 回车", $"calls={rig.WriteCalls} pw={rig.SawPassword} otp={rig.SawOtp} other={rig.SawOther}");
            rig.Feed("\r\n(pezhao@lxplus.cern.ch) Password: "); rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && rig.Flow.AuthRejected,
                "已保存密码：密码提示重复 → 不写第二次，记 AuthRejected（自动密码被拒）", $"writes={rig.WriteCalls} rej={rig.Flow.AuthRejected}");
        }
        {
            // ① 歧义提示 → 零写入（不双填，也不发空回车）
            var rig = new FlowRig(flowProfile);
            rig.Feed("One-time password: ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && !rig.Flow.PasswordSent && !rig.Flow.OtpSent,
                "① 歧义 One-time password: → 零写入（密码/验证码都不发）", $"calls={rig.WriteCalls} pw={rig.SawPassword} otp={rig.SawOtp} other={rig.SawOther}");
        }

        Console.WriteLine("[15b] 发送集成测试：窗口到期之后（不再写 / 仍观察 / 取消等待中的任务 / 日志一致）");
        {
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: "); rig.AdvanceTick(500); rig.Finish();   // 已写 1 次密码
            rig.AdvanceTick(61000);                                        // 窗口到期（无新输出，Tick 触发）
            rig.Feed("Your 2nd factor (pezhao): "); rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && !rig.Flow.OtpSent,
                "② 窗口到期后出现验证码提示 → 不再发送验证码（总写入仍只有先前那次密码）", $"writes={rig.WriteCalls} otpSent={rig.Flow.OtpSent}");
        }
        {
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: "); rig.AdvanceTick(500); rig.Finish();
            rig.AdvanceTick(61000);
            rig.Feed("Permission denied, please try again.\r\n"); rig.Finish();
            Check(rig.Flow.AuthRejected && rig.Flow.AuthRejectedReason is not null && rig.Flow.AuthRejectedReason!.Contains("Permission denied"),
                "② 窗口到期后 Permission denied → AuthRejected 仍被记录", $"rej={rig.Flow.AuthRejected} reason={rig.Flow.AuthRejectedReason}");
            Check(rig.Flow.StopReason is not null && rig.Flow.StopReason!.Contains("expired") && !rig.Flow.SessionEntered && !rig.Flow.CanAutoFill,
                "② 状态一致：StopReason 仍是窗口到期；未确认登录；不可再填充", $"stop={rig.Flow.StopReason}");
            Check(rig.Logs.Any(l => l.Contains("observed after auto-fill stopped") && l.Contains("Permission denied") && l.Contains("expired")),
                "② 日志表达这个过程：auth rejected (observed after auto-fill stopped: auto-fill window expired …): … Permission denied …", string.Join(" || ", rig.Logs));
            Check(rig.WriteCalls == 1, "② 到期+被拒后没有额外写入（总写入 1 次）");
        }
        {
            // ② 窗口到期时 OTP 任务还在等（假 makeOtp 阻塞到取消）→ 取消 → 最终写入 0
            Func<CancellationToken, string> slowOtp = ct =>
            {
                ct.WaitHandle.WaitOne(5000);
                ct.ThrowIfCancellationRequested();
                return "111111";
            };
            var rig = new FlowRig(flowProfile, slowOtp);
            rig.Feed("Your 2nd factor (pezhao): "); rig.AdvanceTick(500);   // OTP 任务已启动、在等
            rig.AdvanceTick(61000);                                          // 窗口到期 → Stop → gate.Cancel → 任务取消
            var idle = rig.Finish();
            Check(rig.WriteCalls == 0 && idle && rig.Flow.OtpSent, "② 窗口到期时验证码任务仍在等待 → 被取消，最终写入 0 次", $"writes={rig.WriteCalls} idle={idle}");
            Check(rig.Logs.Any(l => l.Contains("otp write cancelled")), "② 日志里有 otp write cancelled（取消路径）", string.Join(" || ", rig.Logs));
        }
        {
            // ② 首次连接就超时、没有任何成功证据 → 不能 SessionEntered / everHealthy（由调用方按 SessionEntered 判）
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            clock = clock.AddSeconds(61);
            var a = f.Feed(B("Welcome\r\n[machine] ")); // 认不出的提示符
            Check(a == LoginFlow.Step.Stop && !f.SessionEntered && !f.AuthRejected, "② 首次连接超时且无成功证据 → 只停填充；SessionEntered=false、AuthRejected=false");
            f.Feed(B("more output\r\n"));
            Check(!f.SessionEntered && !f.AuthRejected, "② 超时之后普通输出也不会让 SessionEntered / AuthRejected 变 true");
        }
        {
            // ② 已确认登录后，远端命令输出 Permission denied 不算 SSH 认证失败
            var f = NewFlow(flowProfile);
            f.Feed(B("Password: "));
            f.Feed(B("Your 2nd factor (pezhao): "));
            var c = f.Feed(B("Last login: x\r\n[user@host ~]$ "));
            Check(c == LoginFlow.Step.Stop && f.SessionEntered, "② 先确认进入会话");
            var d = f.Feed(B("cat /etc/shadow: Permission denied\r\n"));
            Check(d == LoginFlow.Step.None && !f.AuthRejected, "② 已确认登录后，远端命令输出 Permission denied → 不改判为 SSH 认证失败", $"d={d} rej={f.AuthRejected}");
        }

        Console.WriteLine("[16] 复审回归：two-factor 说明 vs 重复提示 vs 明文拒绝（整块 / 分块一致）");
        {
            var f = NewFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            f.Feed(B("Your 2nd factor (pezhao): "));
            Check(f.OtpSent, "④ 前情：OTP 已发送");
            var a = f.Feed(B("Please set up two-factor authentication on your account\r\n"));
            Check(a == LoginFlow.Step.None && !f.AuthRejected, "④ 发 OTP 后出现普通 two-factor 说明 → 不 AuthRejected", $"a={a} rej={f.AuthRejected}");
            var b = f.Feed(B("Last login: x\r\n[pezhao@host ~]$ "));
            Check(b == LoginFlow.Step.Stop && f.SessionEntered, "④ 该说明后出现 Last login → 正常 SessionEntered", $"b={b} sess={f.SessionEntered}");
        }
        {
            var f = NewFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            f.Feed(B("Your 2nd factor (pezhao): "));
            var c = f.Feed(B("Your 2nd factor (pezhao): "));
            Check(c == LoginFlow.Step.Stop && f.AuthRejected, "④ 发 OTP 后真正的 CERN 验证码提示再次出现 → 按重复提示判 AuthRejected");
        }
        {
            var f = NewFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            f.Feed(B("Your 2nd factor (pezhao): "));
            var c = f.Feed(B("Invalid verification code\r\n"));
            Check(c == LoginFlow.Step.Stop && f.AuthRejected && f.AuthRejectedReason is not null && f.AuthRejectedReason!.Contains("Invalid verification code"),
                "④ 发 OTP 后 Invalid verification code → AuthRejected", $"c={c} why={f.AuthRejectedReason}");
        }
        {
            // 同一段尾随输入：整块 vs 逐字节 → 最终状态一致
            (bool rej, bool sess, string? why) Trailing(string text, bool byteByByte)
            {
                var f = NewFlow(flowProfile);
                f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
                f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
                var bytes = B(text);
                if (byteByByte) { for (int i = 0; i < bytes.Length; i++) f.Feed(bytes[i..(i + 1)]); }
                else f.Feed(bytes);
                return (f.AuthRejected, f.SessionEntered, f.AuthRejectedReason);
            }
            var cases = new[]
            {
                "Please set up two-factor authentication on your account\r\nLast login: x\r\n[user@host ~]$ ",
                "Please set up two-factor authentication on your account\r\nYour 2nd factor (pezhao): ",
                "Invalid verification code\r\n",
            };
            var mism = new List<string>();
            foreach (var t in cases)
            {
                var whole = Trailing(t, false);
                var byByte = Trailing(t, true);
                if (!whole.Equals(byByte)) mism.Add(t.Replace("\r", "\\r").Replace("\n", "\\n"));
                Check(whole.rej == byByte.rej && whole.sess == byByte.sess && whole.why == byByte.why,
                    $"④ 整块 vs 逐字节一致：{t.Replace("\r", "\\r").Replace("\n", "\\n")[..Math.Min(36, t.Length)]}… → rej={whole.rej} sess={whole.sess}", $"{whole} vs {byByte}");
            }
            Check(mism.Count == 0, "④ 三条尾随输入的整块/分块结果完全一致", string.Join(" ; ", mism));
        }

        Console.WriteLine("[17] 复审回归：终端控制序列（默认 PromptSettleMs=150 + Tick；跨块；不完整序列保守）");
        {
            // 过滤器的直接单测
            Check(new AnsiTextFilter().Feed("A\x1b[31mB\x1b[0mC") == "ABC", "AnsiTextFilter：颜色设置/重置被过滤，可见文本不变");
            Check(new AnsiTextFilter().Feed("A\x1b]0;title\x07" + "B") == "AB", "AnsiTextFilter：OSC 窗口标题（BEL 结束）被过滤");
            Check(new AnsiTextFilter().Feed("A\x1b(B" + "B") == "AB", "AnsiTextFilter：字符集选择 ESC ( B 被过滤");
            var flt = new AnsiTextFilter();
            var v1 = flt.Feed("A\x1b[3");
            var v2 = flt.Feed("1mB");
            Check(v1 == "A" && v2 == "B" && !flt.HasPending, "AnsiTextFilter：CSI 跨块（\\x1b[3 | 1m）拼起来才过滤 → 不出垃圾可见字符");
            Check(new AnsiTextFilter().Feed("A\x1b[?25hB") == "AB", "AnsiTextFilter：光标显示 \\x1b[?25h 被过滤");
        }
        {
            // ③ 提示后带光标显示序列（复核者给的例子）
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: \x1b[?25h");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && rig.SawPassword && !rig.SawOther, "③ Password: + 光标显示控制序列 → Tick 后仍写出密码一次", $"calls={rig.WriteCalls} pw={rig.SawPassword} otp={rig.SawOtp} other={rig.SawOther}");
        }
        {
            // ③ 提示前后带颜色设置和重置
            var rig = new FlowRig(flowProfile);
            rig.Feed("\x1b[1;31mPassword:\x1b[0m ");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && rig.SawPassword && !rig.SawOther, "③ 提示前后带颜色设置/重置 → 正常写出密码一次", $"calls={rig.WriteCalls} pw={rig.SawPassword} otp={rig.SawOtp} other={rig.SawOther}");
        }
        {
            // ③ 控制序列后出现真实正文 → 不算提示（保留 Password: hunter2 的保护）
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: \x1b[?25h hunter2\r\n");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && !rig.Flow.PasswordSent, "③ 控制序列后还有真实正文（Password: … hunter2）→ 不当作提示、不写密码", $"writes={rig.WriteCalls}");
        }
        {
            // ③ 不完整控制序列：先不确认（保守），补齐后正常触发
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: \x1b[?25");
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 0 && !rig.Flow.PasswordSent, "③ 不完整控制序列（\\x1b[?25 未收完）→ 保守：不确认提示、不写密码", $"writes={rig.WriteCalls}");
            rig.Feed("h"); // 补齐 CSI 终止字节
            rig.AdvanceTick(500); rig.Finish();
            Check(rig.WriteCalls == 1 && rig.SawPassword && !rig.SawOther, "③ 序列补齐后（同一候选）→ 正常写出密码一次", $"calls={rig.WriteCalls} pw={rig.SawPassword} otp={rig.SawOtp} other={rig.SawOther}");
        }
        {
            // ③ 控制序列在不同字节位置被切分：逐切分点喂（中间穿插 Tick）→ 结果与整块一致（写且只写一次）
            var variants = new[]
            {
                "Password: \x1b[?25h",
                "\x1b[?25l\x1b[1;32mPassword: \x1b[0m\x1b[?25h",
                "Pass\x1b[1mword\x1b[0m: ",
            };
            var bad = new List<string>();
            foreach (var text in variants)
            {
                var bytes = B(text);
                for (int i = 1; i < bytes.Length; i++)
                {
                    var rig = new FlowRig(flowProfile);
                    rig.Feed(bytes[..i]);
                    rig.AdvanceTick(200);       // 块间发生 Tick：不该因此误判/漏判
                    rig.Feed(bytes[i..]);
                    rig.AdvanceTick(500);
                    rig.Finish();
                    if (!(rig.WriteCalls == 1 && rig.SawPassword && !rig.SawOther)) bad.Add($"{text.Replace("\x1b", "ESC")}@{i} -> writes={rig.WriteCalls}");
                }
            }
            Check(bad.Count == 0, "③ 三种带控制序列的提示在全部字节切分点（块间穿插 Tick）结果都一致：恰好写出密码一次", bad.Count > 0 ? string.Join(" ; ", bad.Take(6)) : null);
        }
        {
            // ③ 可见文本等价：无控制序列 vs 各种控制序列/切分 → 写出完全相同的字节
            var rigPlain = new FlowRig(flowProfile);
            rigPlain.Feed("Password: "); rigPlain.AdvanceTick(500); rigPlain.Finish();
            var baseline = (rigPlain.WriteCalls, rigPlain.SawPassword, rigPlain.SawOtp, rigPlain.SawOther);
            Check(rigPlain.WriteCalls == 1 && rigPlain.SawPassword && !rigPlain.SawOther, "③ 基线（无控制序列）写出密码一次（与预期完全一致）");
            var bad = new List<string>();
            foreach (var text in new[] { "\x1b[?25hPassword: \x1b[0m", "Password:\x1b[0m ", "\x1b[2K\x1b[1mPassword: " })
            {
                var rig = new FlowRig(flowProfile);
                rig.Feed(text); rig.AdvanceTick(500); rig.Finish();
                if ((rig.WriteCalls, rig.SawPassword, rig.SawOtp, rig.SawOther) != baseline) bad.Add(text.Replace("\x1b", "ESC"));
            }
            Check(bad.Count == 0, "③ 可见文本等价的几种控制序列写法 → 写出与基线一致的字节", string.Join(" ; ", bad));
        }
        {
            // ③ 同块 vs 不同块：提示与控制序列分两块到达 → 与整块一致
            var rigWhole = new FlowRig(flowProfile);
            rigWhole.Feed("\x1b[?25lPassword: \x1b[?25h"); rigWhole.AdvanceTick(500); rigWhole.Finish();
            var rigSplit = new FlowRig(flowProfile);
            rigSplit.Feed("\x1b[?25lPassword: "); rigSplit.AdvanceTick(200); rigSplit.Tick();
            rigSplit.Feed("\x1b[?25h"); rigSplit.AdvanceTick(500); rigSplit.Finish();
            Check(rigWhole.WriteCalls == 1 && rigWhole.SawPassword && (rigWhole.WriteCalls, rigWhole.SawPassword, rigWhole.SawOtp, rigWhole.SawOther) == (rigSplit.WriteCalls, rigSplit.SawPassword, rigSplit.SawOtp, rigSplit.SawOther),
                "③ 提示与控制序列同块 / 分两块（块间 Tick）→ 写出相同字节", $"whole={$"calls={rigWhole.WriteCalls} pw={rigWhole.SawPassword} otp={rigWhole.SawOtp} other={rigWhole.SawOther}"} split={$"calls={rigSplit.WriteCalls} pw={rigSplit.SawPassword} otp={rigSplit.SawOtp} other={rigSplit.SawOther}"}");
        }


        Console.WriteLine("[18] 复审（8760815）：超时后重复提示 = 被拒；同块“成功+权限错误”按事件顺序");
        {
            // ③ 窗口到期后（没有任何 Permission denied）收到重复 Password: → 仍记 AuthRejected
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            clock = clock.AddSeconds(61);
            var a = f.Feed(B("some text\r\n"));
            Check(a == LoginFlow.Step.Stop && f.StopReason is not null && f.StopReason!.Contains("expired") && !f.AuthRejected,
                "③ 先触发窗口到期（无拒绝语）", $"a={a} rej={f.AuthRejected} stop={f.StopReason}");
            var b = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            Check(f.AuthRejected && f.AuthRejectedReason is not null && f.AuthRejectedReason!.Contains("password prompt appeared again"),
                "③ 超时后重复 Password:（无 Permission denied）→ 仍记 AuthRejected", $"step={b} rej={f.AuthRejected} why={f.AuthRejectedReason}");
            Check(!f.SessionEntered && !f.CanAutoFill, "③ 仍未确认登录、不可再填充");
            Check(new RetryBudget(new RetryPolicy { Jitter = false }, () => 0).Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, Target = TargetEvidence.TerminalOnly, AuthRejected = f.AuthRejected, CredentialTouched = true }).Action == RetryAction.Stop,
                "③ 历史 everHealthy=true + 本轮已发凭据 + 超时后重复提示 + 255 → 不重连");
        }
        {
            // ③ 窗口到期后重复 CERN 2nd factor 提示 → AuthRejected
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            f.Feed(B("Password: "));
            f.Feed(B("Your 2nd factor (pezhao): "));
            clock = clock.AddSeconds(61);
            f.Feed(B("x\r\n"));
            f.Feed(B("Your 2nd factor (pezhao): "));
            Check(f.AuthRejected && f.AuthRejectedReason is not null && f.AuthRejectedReason!.Contains("verification prompt appeared again"),
                "③ 超时后重复 CERN 2nd factor 提示（无拒绝语）→ AuthRejected", $"rej={f.AuthRejected} why={f.AuthRejectedReason}");
            Check(!f.SessionEntered, "③ 未被判为进入会话");
        }
        {
            // ③ 未保存密码（用户手输）：超时后出现密码提示 → 不误判被拒、也不发送
            var noPwd = new Profile { Name = "np", Secret = "JBSWY3DPEHPK3PXP", Password = null };
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(noPwd, () => clock);
            clock = clock.AddSeconds(61);
            f.Feed(B("Password: "));
            Check(!f.AuthRejected && !f.PasswordSent && f.PasswordPromptSeen,
                "③ 未保存密码 + 超时后密码提示 → 不误判被拒、不发送", $"rej={f.AuthRejected} pwdSent={f.PasswordSent} seen={f.PasswordPromptSeen}");
        }
        {
            // ③ 超时后“第一次”收到 OTP 提示（此前只发了密码）→ 不发送、不算被拒
            var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
            var f = NewFlow(flowProfile, () => clock);
            f.Feed(B("Password: "));
            clock = clock.AddSeconds(61);
            f.Feed(B("x\r\n"));
            var b = f.Feed(B("Your 2nd factor (pezhao): "));
            Check(b == LoginFlow.Step.None && !f.OtpSent && !f.AuthRejected && !f.CanAutoFill,
                "③ 超时后首次出现 OTP 提示 → 不发送、不算被拒", $"b={b} otpSent={f.OtpSent} rej={f.AuthRejected}");
        }
        {
            // ③ 生产路径（settle=150 + Tick）：超时后重复 Password: → Tick 确认后判 AuthRejected，且不再写入
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: "); rig.AdvanceTick(500); rig.Finish();
            rig.AdvanceTick(61000);
            rig.Feed("(pezhao@lxplus.cern.ch) Password: "); rig.AdvanceTick(500); rig.Finish();
            Check(rig.Flow.AuthRejected && rig.Flow.AuthRejectedReason is not null && rig.Flow.AuthRejectedReason!.Contains("password prompt appeared again"),
                "③ 生产路径：超时后重复 Password: → Tick 后仍判 AuthRejected", $"rej={rig.Flow.AuthRejected} why={rig.Flow.AuthRejectedReason}");
            Check(rig.WriteCalls == 1, "③ 超时后重复提示不再写入（总写入仍只有先前那次密码）", $"writes={rig.WriteCalls}");
        }
        {
            // ③ 生产路径：OTP 已发 + 超时 + 重复 2nd factor 提示 → AuthRejected
            var rig = new FlowRig(flowProfile);
            rig.Feed("Password: "); rig.AdvanceTick(500); rig.Finish();
            rig.Feed("Your 2nd factor (pezhao): "); rig.AdvanceTick(500); rig.Finish();
            rig.AdvanceTick(61000);
            rig.Feed("Your 2nd factor (pezhao): "); rig.AdvanceTick(500); rig.Finish();
            Check(rig.Flow.AuthRejected && rig.Flow.AuthRejectedReason is not null && rig.Flow.AuthRejectedReason!.Contains("verification prompt appeared again"),
                "③ 生产路径：OTP 已发 + 超时 + 重复 2nd factor 提示 → AuthRejected", $"rej={rig.Flow.AuthRejected} why={rig.Flow.AuthRejectedReason}");
        }
        {
            // ④ 同块：Last login + 登录后远端 Permission denied + 提示符 → 按事件先后判进入会话（不判认证失败）
            var f = NewFlow(flowProfile);
            f.Feed(B("Password: ")); f.Feed(B("Your 2nd factor (pezhao): "));
            var c = f.Feed(B("Last login: x\r\ncat: /some/file: Permission denied\r\n[user@host ~]$ "));
            Check(c == LoginFlow.Step.Stop && f.SessionEntered && !f.AuthRejected,
                "④ 同块：Last login + Permission denied + 提示符 → 按事件顺序判进入会话、不判认证失败", $"c={c} sess={f.SessionEntered} rej={f.AuthRejected}");
        }
        {
            // ④ 反向（拒绝在前）→ 判认证拒绝（不是“成功优先”）
            var f = NewFlow(flowProfile);
            f.Feed(B("Password: "));
            var c = f.Feed(B("Permission denied, please try again.\r\nLast login: x\r\n[user@host ~]$ "));
            Check(c == LoginFlow.Step.Stop && f.AuthRejected && !f.SessionEntered,
                "④ 同块反向：Permission denied 在前 → 判认证拒绝（不是成功优先）", $"c={c} sess={f.SessionEntered} rej={f.AuthRejected}");
        }
        {
            // ④ 整块 vs 所有字节切分位置 → 结果一致
            (bool sess, bool rej, string? why) RunAfterAuth(string text, int splitAt)
            {
                var f = NewFlow(flowProfile);
                f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
                f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
                var bytes = B(text);
                if (splitAt < 0) f.Feed(bytes);
                else { f.Feed(bytes[..splitAt]); f.Feed(bytes[splitAt..]); }
                return (f.SessionEntered, f.AuthRejected, f.AuthRejectedReason);
            }
            var cases = new[]
            {
                "Last login: x\r\ncat: /some/file: Permission denied\r\n[user@host ~]$ ",
                "cat: /some/file: Permission denied\r\nLast login: x\r\n[user@host ~]$ ",
            };
            foreach (var text in cases)
            {
                var whole = RunAfterAuth(text, -1);
                var bad = new List<int>();
                for (int i = 1; i < B(text).Length; i++)
                    if (!RunAfterAuth(text, i).Equals(whole)) bad.Add(i);
                Check(bad.Count == 0, $"④ 整块与全部 {B(text).Length - 1} 个字节切分结果一致 → sess={whole.sess} rej={whole.rej}",
                    bad.Count > 0 ? "不一致切分点: " + string.Join(",", bad) : null);
            }
        }


        Console.WriteLine("[19] 复审（4b8d8a3）：长输出（>2048 字符）下识别结果不随输入分块方式改变");
        {
            (bool sess, bool rej) LongRun(string text, int chunkSize)
            {
                var f = NewFlow(flowProfile);
                var bytes = B(text);
                if (chunkSize <= 0) { f.Feed(bytes); }
                else
                {
                    for (int i = 0; i < bytes.Length; i += chunkSize)
                        f.Feed(bytes[i..Math.Min(i + chunkSize, bytes.Length)]);
                }
                return (f.SessionEntered, f.AuthRejected);
            }
            var pad = new string('A', 2500);
            var pad2 = new string('B', 3000);
            var cases = new (string name, string text, bool sess, bool rej)[]
            {
                ("Last login + 2500 填充", "Last login: x\r\n" + pad, true, false),
                ("Permission denied + 2500 + Last login", "Permission denied\r\n" + pad + "Last login: x\r\n", false, true),
                ("Last login + 2500 + Permission denied", "Last login: x\r\n" + pad + "Permission denied\r\n", true, false),
                ("3000 填充 + 提示符", pad2 + "\r\n[user@host ~]$ ", true, false),
                ("Permission denied + 3000 + 提示符", "Permission denied\r\n" + pad2 + "\r\n[user@host ~]$ ", false, true),
                ("2500 填充 + Password: 提示后跟 Last login", pad + "\r\nPassword: \r\nLast login: x\r\n", true, false),
            };
            foreach (var c in cases)
            {
                var whole = LongRun(c.text, 0);
                Check(whole.sess == c.sess && whole.rej == c.rej,
                    $"长输出整段：{c.name} → 期望 sess={c.sess} rej={c.rej}", $"got sess={whole.sess} rej={whole.rej}");
                var bad = new List<string>();
                foreach (var cs in new[] { 1, 7, 100, 1000, 2048, 2049 })
                {
                    var got = LongRun(c.text, cs);
                    if (got.sess != whole.sess || got.rej != whole.rej) bad.Add($"chunk={cs}:{got.sess}/{got.rej}");
                }
                Check(bad.Count == 0, $"长输出分块一致：{c.name}（chunk=1/7/100/1000/2048/2049 与整段同结果）", string.Join(" ; ", bad));
            }
        }


        Console.WriteLine("[20] 复审（48adf3c）：无 Last login 横幅时，shell 提示符与权限错误按事件顺序（整段/切分/逐字节一致）");
        {
            (bool sess, bool rej) SplitRun(string text, int[] cuts)
            {
                var f = NewFlow(flowProfile);
                var bytes = B(text);
                int prev = 0;
                foreach (var c in cuts) { f.Feed(bytes[prev..c]); prev = c; }
                f.Feed(bytes[prev..]);
                return (f.SessionEntered, f.AuthRejected);
            }
            string out1 = "[user@host ~]$ \r\ncat: /some/file: Permission denied\r\n[user@host ~]$ ";
            var whole1 = SplitRun(out1, Array.Empty<int>());
            Check(whole1.sess && !whole1.rej, "⑳ 整段：提示符→Permission denied→提示符（无 Last login）→ 进入会话、不判拒绝", $"sess={whole1.sess} rej={whole1.rej}");
            var firstLineCut = B("[user@host ~]$ \r\n").Length;
            var atLine1 = SplitRun(out1, new[] { firstLineCut });
            Check(atLine1.sess && !atLine1.rej, "⑳ 第一行之后切分 → 同一结果（进入会话）", $"sess={atLine1.sess} rej={atLine1.rej}");
            var bad1 = new List<int>();
            for (int i = 1; i < B(out1).Length; i++) { var r = SplitRun(out1, new[] { i }); if (r.sess != whole1.sess || r.rej != whole1.rej) bad1.Add(i); }
            Check(bad1.Count == 0, "⑳ 全部两段切分与整段结果一致", "不同切分点: " + string.Join(",", bad1));
            var byte1 = SplitRun(out1, Enumerable.Range(1, B(out1).Length - 1).ToArray());
            Check(byte1.sess == whole1.sess && byte1.rej == whole1.rej, "⑳ 逐字节输入（每字节一次 Feed）与整段一致", $"sess={byte1.sess} rej={byte1.rej}");

            string out2 = "Permission denied, please try again.\r\n[user@host ~]$ ";
            var whole2 = SplitRun(out2, Array.Empty<int>());
            Check(!whole2.sess && whole2.rej, "⑳ 反向整段：Permission denied 在前、提示符在后 → 未进入会话、判认证拒绝", $"sess={whole2.sess} rej={whole2.rej}");
            var bad2 = new List<int>();
            for (int i = 1; i < B(out2).Length; i++) { var r = SplitRun(out2, new[] { i }); if (r.sess != whole2.sess || r.rej != whole2.rej) bad2.Add(i); }
            Check(bad2.Count == 0, "⑳ 反向全部两段切分一致", "不同切分点: " + string.Join(",", bad2));
            var byte2 = SplitRun(out2, Enumerable.Range(1, B(out2).Length - 1).ToArray());
            Check(byte2.sess == whole2.sess && byte2.rej == whole2.rej, "⑳ 反向逐字节一致", $"sess={byte2.sess} rej={byte2.rej}");
        }
        {
            // 生产默认等待时间（PromptSettleMs=150）+ 可控时钟（FlowRig）：整段 / 第一行后切分 / 逐字节 → 最终状态一致
            (bool sess, bool rej, int writes) RigRun(string text, int[] cuts)
            {
                var rig = new FlowRig(flowProfile);
                int prev = 0;
                foreach (var c in cuts) { rig.Feed(text[prev..c]); prev = c; }
                rig.Feed(text[prev..]);
                rig.AdvanceTick(500);
                rig.Finish();
                return (rig.Flow.SessionEntered, rig.Flow.AuthRejected, rig.WriteCalls);
            }
            string o1 = "[user@host ~]$ \r\ncat: /some/file: Permission denied\r\n[user@host ~]$ ";
            var w1 = RigRun(o1, Array.Empty<int>());
            Check(w1.sess && !w1.rej, "⑳ 生产路径（settle=150+可控时钟）整段：SessionEntered=true AuthRejected=false", $"sess={w1.sess} rej={w1.rej}");
            var s1 = RigRun(o1, new[] { "[user@host ~]$ \r\n".Length });
            Check(s1.sess == w1.sess && s1.rej == w1.rej, "⑳ 生产路径 第一行后切分 → 与整段同结果", $"sess={s1.sess} rej={s1.rej}");
            var b1 = RigRun(o1, Enumerable.Range(1, o1.Length - 1).ToArray());
            Check(b1.sess == w1.sess && b1.rej == w1.rej, "⑳ 生产路径 逐字节 → 与整段同结果", $"sess={b1.sess} rej={b1.rej}");
            Check(w1.writes == 0 && s1.writes == 0 && b1.writes == 0, "⑳ 这些文本没有凭据提示 → 三种输入都没有任何凭据写入", $"w={w1.writes}/{s1.writes}/{b1.writes}");
            string o2 = "Permission denied, please try again.\r\n[user@host ~]$ ";
            var w2 = RigRun(o2, Array.Empty<int>());
            Check(!w2.sess && w2.rej, "⑳ 生产路径 反向整段：AuthRejected=true", $"sess={w2.sess} rej={w2.rej}");
            var b2 = RigRun(o2, Enumerable.Range(1, o2.Length - 1).ToArray());
            Check(b2.sess == w2.sess && b2.rej == w2.rej, "⑳ 生产路径 反向逐字节 → 同结果", $"sess={b2.sess} rej={b2.rej}");
        }


        Console.WriteLine("[21] 诊断事件（docs/01）：白名单字段 / 会话文件 / 队列降级 / 写失败不阻塞 / 无自由文本");
        {
            // 白名单值校验：只允许短枚举 token；带空格/中文/路径/引号 → invalid
            Check(Diag.Sanitize("password") == "password" && Diag.Sanitize("exit-code-not-255") == "exit-code-not-255", "Diag.Sanitize：枚举 token 原样保留");
            Check(Diag.Sanitize("C:\\Users\\zpw\\secret.txt") == "invalid" && Diag.Sanitize("远程输出 Permission denied") == "invalid" && Diag.Sanitize("a b") == "invalid", "Diag.Sanitize：路径/中文/空格 → invalid（自由文本进不来）");
            Check(Diag.IsValidSessionId("s-1a2b3c4d") && !Diag.IsValidSessionId("../x") && !Diag.IsValidSessionId("S-ABCD") && !Diag.IsValidSessionId(""), "IsValidSessionId：仅小写 [a-z0-9-] 4..32");

            // --session-id 全局参数：`--` 之前摘掉并校验；`--` 之后原样保留（属于子命令参数）
            var sl1 = new List<string> { "--session-id", "s-abcd1234", "ssh", "cern" };
            Check(Program.ExtractSessionId(sl1) == "s-abcd1234" && string.Join(" ", sl1) == "ssh cern", "--session-id 在子命令前：摘除并返回 id");
            var sl2 = new List<string> { "ssh", "cern", "--", "echo", "--session-id", "s-abcd9999" };
            Check(Program.ExtractSessionId(sl2) == null && sl2.Count == 6, "-- 之后的 --session-id 不动（属于远程命令参数）");
            var sl3 = new List<string> { "--session-id", "BAD ID!", "list" };
            Check(Program.ExtractSessionId(sl3) == null && string.Join(" ", sl3) == "list", "--session-id 值非法：摘掉并忽略（不会传给 ssh）");
            var sl4 = new List<string> { "list" };
            Check(Program.ExtractSessionId(sl4) == null, "没有 --session-id：返回 null");

            // 隔离数据目录写诊断事件
            var oldHome = Environment.GetEnvironmentVariable("WTOP_HOME");
            var oldDiag = Environment.GetEnvironmentVariable("WTOP_DIAG");
            var tmpHome = MakeTempDir("wtop-diagtest-");
            Environment.SetEnvironmentVariable("WTOP_HOME", tmpHome);
            Environment.SetEnvironmentVariable("WTOP_DIAG", "1");
            try
            {
                var sid = "s-t3st0001";
                var marker = "MARKER DIAG 9f3a7c";
                Diag.Event(sid, 1, DiagEvent.Requested, new DiagFields { Target = "demo", Source = "user", CommandKind = "unknown", Mode = "conpty", Route = "unknown", Trusted = false });
                Diag.Event(sid, 1, DiagEvent.ChildStarted, new DiagFields { Target = "demo", Source = "process" });
                Diag.Event(sid, 1, DiagEvent.AuthRequested, new DiagFields { Auth = "password", AuthKind = "password", RequestId = "r1", HopId = "unknown", Source = "auth-request" });
                Diag.Event(sid, 1, DiagEvent.AuthDeliveryResult, new DiagFields { Auth = "password", AuthKind = "password", RequestId = "r1", HopId = "unknown", Action = "delivered", Source = "auth-request" });
                Diag.Event(sid, 1, DiagEvent.TransportFault, new DiagFields { Transport = "timeout", Source = "terminal", Trusted = false });
                Diag.Event(sid, 1, DiagEvent.ChildExited, new DiagFields { ExitCode = 255, Source = "process" });
                Diag.Event(sid, 1, DiagEvent.PumpEnded, new DiagFields { Pump = "drained", Source = "process" });
                Diag.Event(sid, 1, DiagEvent.CleanupDone, new DiagFields { Action = "dispose", Pump = "drained", Source = "process" });
                // 把标记塞进白名单字段 → 必须被 Sanitize 成 invalid，绝不原样落盘
                Diag.Event(sid, 1, DiagEvent.Requested, new DiagFields { Target = marker, Source = "user", Reason = "C:\\Users\\demo\\" + marker });
                Diag.Event(sid, 1, DiagEvent.Decision, new DiagFields { Action = "stop", Reason = "exit-code-not-255", RetriesUsed = 0, RetriesLimit = 0, Target = "demo", Source = "process" });
                Diag.Event(sid, 1, DiagEvent.SessionEnded, new DiagFields { Action = "stop", Reason = "exit-code-not-255", ExitCode = 255, Source = "process" });
                // 无效 sessionId → 不写
                Diag.Event("../evil", 1, DiagEvent.Requested, new DiagFields { Target = "x" });
                var flushOk = Diag.Flush(3000);
                var file = Path.Combine(tmpHome, "logs", "diag", sid + ".jsonl");
                Check(flushOk && File.Exists(file), "Diag.Flush 后生成了每会话独立文件 logs\\diag\\<sessionId>.jsonl", $"flush={flushOk} exists={File.Exists(file)}");
                var lines = File.Exists(file) ? File.ReadAllLines(file) : Array.Empty<string>();
                Check(lines.Length == 11, "事件行数正确（11 条；无效 sessionId 的那条没写）", $"lines={lines.Length}");
                bool allJson = true;
                foreach (var ln in lines)
                {
                    try { using var doc = System.Text.Json.JsonDocument.Parse(ln); var r = doc.RootElement; if (r.GetProperty("schema").GetInt32() != 1 || r.GetProperty("sessionId").GetString() != sid || !r.TryGetProperty("elapsedMs", out _) || !r.TryGetProperty("tsUtc", out _)) allJson = false; }
                    catch { allJson = false; }
                }
                Check(allJson, "每行都是合法 JSON：schema=1 / sessionId / elapsedMs / tsUtc 齐备");
                Check(lines.Any(l => l.Contains("\"event\":\"ChildExited\"") && l.Contains("\"exitCode\":255") && l.Contains("\"source\":\"process\"")), "ChildExited 带 exitCode/source 字段");
                Check(lines.Any(l => l.Contains("\"event\":\"AuthRequested\"") && l.Contains("\"requestId\":\"r1\"") && l.Contains("\"hopId\":\"unknown\"")), "AuthRequested 带 requestId/hopId（不写提示正文）");
                var text = string.Join("\n", lines);
                Check(!text.Contains(marker) && text.Contains("\"invalid\""), "自由文本标记塞进字段 → 落盘变成 invalid（标记不出现）");
                Check(!text.Contains("C:\\\\Users") && !text.Contains("pw-fake") && !text.Contains("JBSWY3DP"), "诊断文件里没有路径 / 密码 / 种子");
                Check(lines.Any(l => l.Contains("\"event\":\"SessionEnded\"")) && lines[^1].Contains("SessionEnded"), "SessionEnded 是最后一条");

                // 队列上限：暂停 writer → 灌满 1024 → 后续被丢弃并计数 → 恢复后下一条带 dropped
                Diag.WorkerPausedForTest = true;
                for (int i = 0; i < 1030; i++) Diag.Event(sid, 2, DiagEvent.ChildStarted, new DiagFields { Source = "process" });
                for (int i = 0; i < 20; i++) Diag.Event(sid, 2, DiagEvent.PumpEnded, new DiagFields { Pump = "drained", Source = "process" });
                Diag.WorkerPausedForTest = false;
                var flush2 = Diag.Flush(20000);
                Diag.Event(sid, 2, DiagEvent.Decision, new DiagFields { Action = "stop", Reason = "queue-drain-test", Source = "process" });
                Diag.Flush(3000);
                var lines2 = File.ReadAllLines(file);
                Check(flush2 && lines2.Length > 11 && lines2.Length < 11 + 1030 + 20 + 5, "队列满 → 丢弃而不是无限堆积（行数明显少于灌入数）", $"lines={lines2.Length}");
                Check(lines2.Any(l => l.Contains("\"dropped\":")), "丢弃计数带在后续事件上（dropped=N）");

                // 写不进去（WTOP_HOME 指向一个文件下的子路径）→ 不抛、不阻塞；Flush 超时返回 false 也不影响主流程
                Environment.SetEnvironmentVariable("WTOP_HOME", Path.Combine(tmpHome, "blocker.txt", "sub"));
                File.WriteAllText(Path.Combine(tmpHome, "blocker.txt"), "x");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Diag.Event(sid, 3, DiagEvent.ChildStarted, new DiagFields { Source = "process" });
                var flush3 = Diag.Flush(800);
                sw.Stop();
                Check(sw.ElapsedMilliseconds < 3000, "写日志失败/慢时 Event+Flush 不阻塞主流程（有超时）", $"elapsed={sw.ElapsedMilliseconds}ms flush={flush3}");
            }
            finally
            {
                Environment.SetEnvironmentVariable("WTOP_HOME", oldHome);
                Environment.SetEnvironmentVariable("WTOP_DIAG", oldDiag);
                try { if (Directory.Exists(tmpHome)) Directory.Delete(tmpHome, true); } catch { }
            }
        }


        Console.WriteLine("[22] docs/02 C 表（R1 收紧：预算正例注入可信前提；旧输入保留为反例）+ 快照 + 取消 + 红灯对照");
        {
            RetryPolicy P(int max = 5) => new RetryPolicy { MaxExtra = max, Jitter = false };
            RetryFacts TrustedFault(long nowMs, long onlineMs = 1000) => new RetryFacts
            {
                ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true,
                Target = TargetEvidence.Trusted, TargetConfirmedAtMs = nowMs - onlineMs, DisconnectAtMs = nowMs,
                TransportFault = "timeout", FaultTrust = FaultTrust.Trusted,
            };
            RetryFacts PlanFault(long nowMs) => new RetryFacts
            {
                ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true,
                Target = TargetEvidence.Unknown, DisconnectAtMs = nowMs, TransportFault = "timeout", FaultTrust = FaultTrust.Trusted,
            };
            // C01：自动重连关 + 旧选点配置（已暂停）→ Stop、零预约
            {
                var b = new RetryBudget(P(), () => 1000);
                var o = b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = false });
                Check(o.Action == RetryAction.Stop && o.Reason == "auto-reconnect-off" && !b.HasOutstandingReservation, "C01 自动重连关 → Stop；零预约");
            }
            // C02：预算断言（注入可信前提）：max=1，已用 1/1 次，同 plan 内再有可信预认证故障 → limit-reached
            {
                long t = 1000;
                var b = new RetryBudget(P(max: 1), () => t);
                var o1 = b.Decide(TrustedFault(t));
                Check(o1.Action == RetryAction.Retry, "C02 前提：可信确认 + 可信故障 → Retry");
                var r = b.TryReserve(t, out _)!; b.TryConsume(r, t); b.CommitLaunch(r, t);
                t += 1000;
                var o2 = b.Decide(PlanFault(t));
                Check(o2.Action == RetryAction.Manual && o2.Reason == "limit-reached", "C02 max=1 已用 1/1 次 → 第 2 次额外启动被拒（limit-reached）", $"{o2.Action}/{o2.Reason}");
                Check(b.TryReserve(t, out var deny) is null && deny == "limit-reached", "C02 TryReserve 亦拒绝（limit-reached）");
            }
            // C03：先成功后某轮请求结果不明（已排队 OTP / 碰过凭据但未确认）→ 人工
            {
                long t = 1000;
                var b = new RetryBudget(P(), () => t);
                b.Decide(TrustedFault(t));
                var r = b.TryReserve(t, out _)!; b.TryConsume(r, t); b.CommitLaunch(r, t); t += 1000;
                var o = b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, Target = TargetEvidence.TerminalOnly, CredentialTouched = true, TransportFault = "timeout", FaultTrust = FaultTrust.TerminalOnly });
                Check(o.Action == RetryAction.Manual && o.Reason == "credentials-unconfirmed", "C03 先成功后：本轮已排队 OTP/凭据未确认 → 人工（credentials-unconfirmed）");
            }
            // C04：档案版本变了 → 人工（profile-changed）
            {
                var b = new RetryBudget(P(), () => 1000);
                var o = b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, Target = TargetEvidence.Trusted, TargetConfirmedAtMs = 0, DisconnectAtMs = 1000, TransportFault = "timeout", FaultTrust = FaultTrust.Trusted, ProfileChanged = true });
                Check(o.Action == RetryAction.Manual && o.Reason == "profile-changed", "C04 档案版本变了 → 人工（profile-changed）");
            }
            // C05：OneShot → Stop
            {
                var b = new RetryBudget(P(), () => 1000);
                var o = b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.OneShot, AutoReconnect = true, Target = TargetEvidence.TerminalOnly });
                Check(o.Action == RetryAction.Stop && o.Reason == "one-shot-mode", "C05 OneShot 255 → Stop（不自动重试）");
            }
            // C06：恢复计划内、本轮只有 255 无证据 → 人工
            {
                long t = 1000;
                var b = new RetryBudget(P(), () => t);
                b.Decide(TrustedFault(t));
                var r = b.TryReserve(t, out _)!; b.TryConsume(r, t); b.CommitLaunch(r, t); t += 1000;
                var o = b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, Target = TargetEvidence.Unknown });
                Check(o.Action == RetryAction.Manual && o.Reason == "cause-unconfirmed", "C06 恢复计划内、本轮只有 255 无证据 → 人工（cause-unconfirmed）");
            }
            // C07：持续 <60s 短连接（每次都可信确认 + 可信故障）→ 预算不重置；1+5=6 次启动后 limit-reached
            {
                long t = 1000;
                var b = new RetryBudget(P(max: 5), () => t);
                int starts = 1; var waits = new List<int>();
                for (int i = 0; i < 10; i++)
                {
                    var o = b.Decide(TrustedFault(t, onlineMs: 20_000));   // 在线 20s < 60s → 不重置
                    if (o.Action != RetryAction.Retry) { Check(o.Reason == "limit-reached", "C07 短连接预算不重置 → limit-reached", $"{o.Action}/{o.Reason} starts={starts}"); break; }
                    waits.Add(o.DelayMs);
                    var r = b.TryReserve(t, out _)!; b.TryConsume(r, t); b.CommitLaunch(r, t); starts++;
                    t += 1000;
                }
                Check(starts == 6 && waits.SequenceEqual(new[] { 2000, 4000, 8000, 16000, 30000 }), "C07 持续 <60s 短连接：共启动 6 次（初次 + 5 次重试）后上限；等待 2/4/8/16/30s", $"starts={starts} waits={string.Join(',', waits)}");
            }
            // C08：正常退出 / 认证拒绝 → 停
            {
                var b = new RetryBudget(P(), () => 1000);
                Check(b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 0, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true }).Action == RetryAction.Stop, "C08a 正常退出 → Stop");
                Check(b.Decide(new RetryFacts { ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, AuthRejected = true, CredentialTouched = true }).Action == RetryAction.Stop, "C08b 认证拒绝 → Stop");
            }
            // R1 红灯对照：旧逻辑（修复前 DecideAfterExit）对同一批输入给出错误动作（旧代码原样镜像；新断言见 [10]）
            {
                static string LegacyDecide(int exitCode, bool autoReconnect, int reconnectCount, int maxReconnect, bool sessionEntered, bool authRejected, bool everHealthy, bool passwordSent, bool otpSent, bool nodeOptimize)
                {
                    if (exitCode != 255) return "Exit";
                    if (authRejected) return "Exit";
                    bool attemptedCreds = passwordSent || otpSent;
                    if (nodeOptimize && !everHealthy && !attemptedCreds && !sessionEntered && reconnectCount < 3) return "RetryNode";
                    bool dropped = sessionEntered || everHealthy;
                    if (!dropped) return "Exit";
                    if (!autoReconnect) return "Exit";
                    if (maxReconnect > 0 && reconnectCount >= maxReconnect) return "Exit";
                    return "Reconnect";
                }
                Check(LegacyDecide(255, false, 0, 0, false, false, false, false, false, true) == "RetryNode", "红灯 T01 旧逻辑：autoReconnect 关 + 选点开 + 255 → RetryNode（新规则：manual/unknown-cause）");
                Check(LegacyDecide(255, true, 0, 0, true, false, true, true, true, false) == "Reconnect", "红灯 T02 旧逻辑：仅终端提示符（旧 sessionEntered）+ 历史成功 → Reconnect（新规则：manual/terminal-evidence-only）");
                Check(LegacyDecide(255, true, 0, 0, false, false, true, false, true, true) == "Reconnect", "红灯 C03 旧逻辑：已排队 OTP 未确认 + 历史成功 → Reconnect（新规则：manual/credentials-unconfirmed）");
                Check(LegacyDecide(255, true, 0, 0, false, false, true, false, false, false) == "Reconnect", "红灯 C06 旧逻辑：everHealthy=true、本轮无证据 → Reconnect（新规则：manual/cause-unconfirmed）");
                Check(LegacyDecide(255, true, 5, 0, true, false, true, true, true, false) == "Reconnect", "红灯 C07 旧逻辑：max=0 无限 → 第 6 次仍 Reconnect（新规则：limit-reached）");
            }
            // 取消优先（R1 §三）：令牌已取消 / 等待中被取消 / 未取消
            {
                using (var c0 = new CancellationTokenSource()) { c0.Cancel(); Check(!Program.WaitForRetry(1000, out var cc0, c0.Token) && cc0, "取消优先：令牌已取消 → 立刻返回 cancelled（不等待）"); }
                using (var c1 = new CancellationTokenSource(150)) { Check(!Program.WaitForRetry(5000, out var cc1, c1.Token) && cc1, "等待中被取消 → 立刻返回 cancelled（不等满 5 秒）"); }
                using (var c2 = new CancellationTokenSource()) { Check(Program.WaitForRetry(30, out var cc2, c2.Token) && !cc2, "未取消 → 等满后继续"); }
            }
            // R1：ProfileStore 单次读取快照（版本 = 同一份密文字节 SHA-256；失败明确；不返回空版本）
            if (OperatingSystem.IsWindows())
            {
                var oldHome = Environment.GetEnvironmentVariable("WTOP_HOME");
                var th = MakeTempDir("wtop-r1-snap-");
                Environment.SetEnvironmentVariable("WTOP_HOME", th);
                try
                {
                    var p = new Profile { Name = "snap1", Secret = "JBSWY3DPEHPK3PXP", Password = "pw-snap" };
                    ProfileStore.Save(p);
                    ProfileStore.TryReadSnapshot("snap1", out var s1, out var e1);
                    Check(s1 is not null && e1 == ProfileStore.SnapshotError.None && s1.Version.Length == 64 && s1.Profile.Secret == p.Secret && s1.Profile.Password == "pw-snap", "快照：读取一次 → Version(SHA-256) + 解密后档案一致");
                    ProfileStore.TryReadSnapshot("no-such", out var s2, out var e2);
                    Check(s2 is null && e2 == ProfileStore.SnapshotError.NotFound, "快照：不存在 → 明确 NotFound（不返回空版本）");
                    var p2 = new Profile { Name = "snap1", Secret = "JBSWY3DPEHPK3PXP", Password = "pw-snap2" };
                    ProfileStore.Save(p2);
                    ProfileStore.TryReadSnapshot("snap1", out var s3, out _);
                    Check(s3 is not null && s1 is not null && s3.Version != s1.Version && s3.Profile.Password == "pw-snap2", "快照：保存新版本 → 版本变化；新档案来自同一新版本（不混用）");
                    File.Copy(Path.Combine(ProfileStore.ProfilesDir, "snap1.bin"), Path.Combine(ProfileStore.ProfilesDir, "snap2.bin"));
                    ProfileStore.TryReadSnapshot("snap2", out var s4, out var e4);
                    Check(s4 is null && e4 == ProfileStore.SnapshotError.NameMismatch, "快照：载荷名称与请求不一致 → NameMismatch（拒绝）");
                    File.WriteAllBytes(Path.Combine(ProfileStore.ProfilesDir, "broken.bin"), new byte[] { 1, 2, 3, 4, 5 });
                    ProfileStore.TryReadSnapshot("broken", out var s5, out var e5);
                    Check(s5 is null && e5 == ProfileStore.SnapshotError.DecryptFailed, "快照：损坏密文 → DecryptFailed（明确失败）");
                    ProfileStore.Delete("snap1");
                    ProfileStore.TryReadSnapshot("snap1", out var s6, out var e6);
                    Check(s6 is null && e6 == ProfileStore.SnapshotError.NotFound, "快照：删除后 → NotFound");
                }
                finally { Environment.SetEnvironmentVariable("WTOP_HOME", oldHome); try { Directory.Delete(th, true); } catch { } }
            }
            else Console.WriteLine("SKIP Windows encrypted profile snapshots");
        }

        Console.WriteLine("Terminal output and exit hints");
        {
            var samples = new (string Text, TerminalHint Hint)[]
            {
                ("\x1b[2J\x1b[H\x1b]0;title\x07\r\n ", TerminalHint.NoText),
                ("ssh: Could not resolve hostname example.invalid: no such host", TerminalHint.UnknownHost),
                ("bind [127.0.0.1]:1080: Address already in use", TerminalHint.LocalPort),
                ("Host key verification failed.\rConnection closed by remote host", TerminalHint.HostKey),
                ("Permission denied (publickey,keyboard-interactive).", TerminalHint.Authentication),
                ("ssh: connect to host example.invalid port 22: Connection re\x1b[0mfused", TerminalHint.Refused),
                ("ssh: connect to host example.invalid port 22: Connection timed out", TerminalHint.Timeout),
                ("Network is unreachable", TerminalHint.Unreachable),
                ("client_loop: send disconnect: Broken pipe", TerminalHint.Reset),
                ("Unable to negotiate with peer", TerminalHint.Negotiation),
                ("config line 1: Bad configuration option: Invalid", TerminalHint.Configuration),
                ("This server is ready\r\n", TerminalHint.None)
            };
            foreach (var (message, expected) in samples)
            {
                var bytes = Encoding.UTF8.GetBytes(message);
                var evidence = new TerminalEvidence();
                for (int i = 0; i < bytes.Length; i++) evidence.Observe(bytes.AsSpan(i, 1));
                evidence.Finish();
                Check(evidence.Hint == expected && evidence.Bytes == bytes.Length &&
                    evidence.Visible == (expected != TerminalHint.NoText), "Terminal hint: " + expected);
            }
        }

        Console.WriteLine("[23] R2 命令分类：argv 严格白名单 / 有效配置 / 解析-渲染 / 未知配置只保留手动连接");
        {
            CommandDecision C(string cmd, SshEffectiveConfig? cfg = null) => SshClassifier.Classify(SshCommandLine.TryParse(cmd)!, cfg);
            SshEffectiveConfig Cfg(string? remote = null, string session = "default", string tty = "auto", string x11 = "no", string? jump = null)
                => new SshEffectiveConfig { RemoteCommand = remote, SessionType = session, RequestTty = tty, ForwardX11 = x11, ProxyJump = jump, Fields = 10 };

            // ---- R2 §一 表格（argv 可判定的部分；cfg=null 时 argv 通过 → InteractiveSsh/config-unknown）----
            var mustOne = new (string cmd, string? why)[]
            {
                ("ssh demo.invalid uptime", "remote-command"),
                ("ssh -N demo.invalid", "unsupported-option"),
                ("ssh -NT demo.invalid", "unsupported-option"),
                ("ssh -X demo.invalid uptime", "unsupported-option"),
                ("ssh -L 8080:localhost:80 demo.invalid", "unsupported-option"),
                ("ssh -R 9090:localhost:22 demo.invalid", "unsupported-option"),
                ("ssh -D 1080 -N demo.invalid", "unsupported-option"),
                ("ssh -D1080 demo.invalid uptime", "remote-command"),
                ("ssh -D 65536 demo.invalid", "unsupported-dynamic-bind"),
                ("ssh -D *:1080 demo.invalid", "unsupported-dynamic-bind"),
                ("ssh -D 0.0.0.0:1080 demo.invalid", "unsupported-dynamic-bind"),
                ("ssh -D", "missing-option-value"),
                ("ssh -T demo.invalid", "unsupported-option"),
                ("ssh -f demo.invalid", "unsupported-option"),
                ("ssh -o RemoteCommand=uptime demo.invalid", "config-remote-command"),
                ("ssh -oRemoteCommand=uptime demo.invalid", "config-remote-command"),
                ("ssh -o SessionType=none demo.invalid", "config-session-type"),
                ("ssh -o RequestTTY=no demo.invalid", "config-requesttty-no"),
                ("ssh -o RequestTTY=false demo.invalid", "config-requesttty-no"),
                ("ssh -o BatchMode=yes demo.invalid", "config-batchmode"),
                ("ssh -o LocalForward=8080:localhost:80 demo.invalid", null),
                ("ssh demo.invalid -- ls", "remote-command"),
                ("ssh -- demo.invalid ls", "remote-command"),
                ("ssh", "missing-destination"),
                ("ssh -p 99999 demo.invalid", "bad-port"),
                ("ssh -o UnknownOption=1 demo.invalid", "unknown-o-option"),
                ("tmux new -s x", "not-ssh"),
                ("ssh -o \"RemoteCommand uptime\" demo.invalid", "config-remote-command"),
                ("ssh -o \"SessionType none\" demo.invalid", "config-session-type"),
            };
            foreach (var (cmd, why) in mustOne)
            {
                var d = C(cmd);
                bool ok = d.Kind == CommandKind.OneShot && !d.AutoFill && !d.AutoRetry && (why is null || d.Reason == why);
                Check(ok, $"OneShot：{cmd}", $"kind={d.Kind} reason={d.Reason} fill={d.AutoFill} retry={d.AutoRetry}");
            }
            Check(C("ssh demo.invalid").Kind == CommandKind.InteractiveSsh && !C("ssh demo.invalid").AutoFill && !C("ssh demo.invalid").AutoRetry && C("ssh demo.invalid").Reason == "config-unknown",
                "ssh demo.invalid（无有效配置）→ InteractiveSsh / config-unknown：只保留手动连接（不自动填充/不自动重试）");
            var dj = C("ssh -J jump.invalid demo.invalid");
            Check(dj.Kind == CommandKind.InteractiveSsh && dj.Route == "jump" && !dj.AutoFill, "ssh -J jump.invalid demo.invalid → 交互候选（route=jump），未验证配置时不自动填充；跳板与目标另行判断（06）");
            Check(C("ssh -- demo.invalid").Kind == CommandKind.InteractiveSsh, "ssh -- demo.invalid → 交互候选（-- 边界保留）");
            Check(C("ssh -p 2222 -l someone -o ServerAliveInterval=15 demo.invalid").Kind == CommandKind.InteractiveSsh, "ssh -p 2222 -l someone -o ServerAliveInterval=15 demo.invalid → 交互候选（安全选项）");

            // ---- 有效配置（ssh -G 输出解析）----
            var gPlain = SshEffectiveConfig.TryParse("hostname demo.invalid\nforwardx11 no\nrequesttty auto\nsessiontype default\n");
            Check(gPlain is not null && gPlain.SessionType == "default" && gPlain.RequestTty == "auto" && gPlain.RemoteCommand is null && gPlain.Fields == 4, "ssh -G 解析：default/auto/forwardx11 no → 字段正确");
            var gRemote = SshEffectiveConfig.TryParse("hostname demo.invalid\nforwardx11 no\nrequesttty auto\nsessiontype default\nremotecommand uptime\n");
            var gNone = SshEffectiveConfig.TryParse("hostname demo.invalid\nforwardx11 no\nrequesttty false\nsessiontype none\n");
            var gX11 = SshEffectiveConfig.TryParse("hostname demo.invalid\nforwardx11 yes\nrequesttty auto\nsessiontype default\n");
            var gJump = SshEffectiveConfig.TryParse("hostname demo.invalid\nforwardx11 no\nrequesttty auto\nsessiontype default\nproxyjump jump.invalid\n");
            Check(SshEffectiveConfig.TryParse("hostname a\nsessiontype none\nsessiontype default\n") is null, "ssh -G 重复且冲突的字段 → 视为未知（null）");
            var gDup = SshEffectiveConfig.TryParse("hostname demo.invalid\nidentityfile C:\\a\nidentityfile C:\\b\nforwardx11 no\nrequesttty auto\nsessiontype default\n");
            Check(gDup is not null && gDup.RequestTty == "auto" && gDup.SessionType == "default" && gDup.Fields == 5, "ssh -G 无关重复键（如 identityfile）不视为歧义：仍解析相关字段（真实输出 7 个 identityfile）");
            const string direct = "hostname demo.invalid\nforwardx11 no\nrequesttty auto\nsessiontype default\nbatchmode no\ngatewayports no\n";
            foreach (var option in new[] { "-D 1080", "-D1080", "-D localhost:1080", "-D127.0.0.1:1080", "-D [::1]:1080" })
            {
                string command = "ssh " + option + " demo.invalid";
                var d = C(command, SshEffectiveConfig.TryParse(direct));
                Check(d.Kind == CommandKind.InteractiveSsh && d.AutoFill && !d.AutoRetry && d.Route == "direct",
                    "Verified interactive dynamic forward: " + option);
                Check(!C(command).AutoFill && !C(command, gPlain).AutoFill && !C(command, gJump).AutoFill
                    && !C(command, SshEffectiveConfig.TryParse(direct + "proxycommand other\n")).AutoFill
                    && !C(command, SshEffectiveConfig.TryParse(direct.Replace("gatewayports no", "gatewayports yes"))).AutoFill
                    && !C(command, SshEffectiveConfig.TryParse(direct.Replace("batchmode no", "batchmode yes"))).AutoFill,
                    "Unverified or indirect dynamic forward requires manual input: " + option);
            }
            var vOk = C("ssh demo.invalid", Cfg());
            Check(vOk.Kind == CommandKind.InteractiveSsh && vOk.AutoFill && vOk.AutoRetry && vOk.Reason == "interactive-verified" && vOk.Route == "direct", "有效配置验证通过（default/auto/no）→ InteractiveSsh + AutoFill=true + AutoRetry=true（资格候选；实际重试仍过 R1 证据）", $"{vOk.Kind}/{vOk.Reason}/{vOk.Route}");
            var vRem = C("ssh demo.invalid", gRemote);
            Check(vRem.Kind == CommandKind.OneShot && vRem.Reason == "config-remote-command" && !vRem.AutoFill, "有效配置 remotecommand uptime → OneShot");
            var vNone = C("ssh demo.invalid", gNone);
            Check(vNone.Kind == CommandKind.OneShot && vNone.Reason == "config-session-type", "有效配置 sessiontype none → OneShot");
            var vTty = C("ssh demo.invalid", Cfg(tty: "false"));
            Check(vTty.Kind == CommandKind.OneShot && vTty.Reason == "config-requesttty-no", "有效配置 requesttty false → OneShot");
            var vX = C("ssh demo.invalid", gX11);
            Check(vX.Kind == CommandKind.OneShot && vX.Reason == "config-forwardx11", "有效配置 forwardx11 yes → OneShot");
            var vJ = C("ssh demo.invalid", gJump);
            Check(vJ.Kind == CommandKind.InteractiveSsh && !vJ.AutoFill && !vJ.AutoRetry && vJ.Route == "jump" && vJ.Reason == "jump-manual",
                "有效配置 proxyjump → InteractiveSsh route=jump，但多跳只保留手动连接（AutoFill=false / AutoRetry=false）");
            var dj2 = C("ssh -J jump.invalid demo.invalid", Cfg());
            Check(dj2.Kind == CommandKind.InteractiveSsh && !dj2.AutoFill && !dj2.AutoRetry && dj2.Route == "jump" && dj2.Reason == "jump-manual",
                "ssh -J （有效配置通过）→ InteractiveSsh route=jump / jump-manual（不自动填充、不自动重试）");

            // ---- tokenizer / 渲染往返（引号、空参数、带空格路径、末尾反斜杠、嵌套引号）----
            var t1 = SshCommandLine.TryTokenize("ssh \"a b\" \"\" c");
            Check(t1 is not null && t1.Count == 4 && t1[1] == "a b" && t1[2] == "" && t1[3] == "c", "TryTokenize：双引号 token / 空参数");
            Check(SshCommandLine.TryTokenize("ssh \"unclosed") is null && SshCommandLine.TryTokenize("ssh \"a\\\"b\"") is not null, "TryTokenize：未闭合引号 → null（不猜）；转义引号可解析");
            var spec = new SshCommandSpec
            {
                Exe = "ssh",
                Args = new List<string> { "-o", "User=John Doe", "-J", "jump host", "-F", "C:\\Program Files\\cfg", "demo.invalid", "with space", "trail\\", "quote\"inside", "" },
            };
            var line = SshCommandLine.Render(spec);
            var back = SshCommandLine.TryParse(line);
            Check(back is not null && back.Exe == "ssh" && back.Args.SequenceEqual(spec.Args), "Render → TryParse 往返：带空格/引号/末尾反斜杠/空参数/带空格路径 全部保持", line);
            var aug = SshCommandLine.AugmentKeepAlive(back!);
            Check(aug.Args.SequenceEqual(new[] { "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3", "-o", "TCPKeepAlive=yes", "-o", "ConnectTimeout=60" }.Concat(spec.Args)),
                "AugmentKeepAlive(spec)：补 15/3/yes/60 四组参数，原参数顺序不变");
            var already = SshCommandLine.TryParse("ssh -o ServerAliveInterval=30 demo.invalid")!;
            Check(SshCommandLine.AugmentKeepAlive(already).Args.SequenceEqual(already.Args), "已有 ServerAliveInterval → 不重复补保活");
        }

        Console.WriteLine("[24] R3：观测时序 / 唯一终态 / 写入结果 / 维护清理 / 日志队列 / atMs");
        {
            // ---- 24.1 子进程先退出、最后一段输出稍后到达：尾部事实参与汇总，汇总后只做一次决定 ----
            {
                var rig = new FlowRig(flowProfile);
                long clock = 0;
                var owner = new SessionOwner("p", () => clock);
                owner.ChildStarted();
                clock = 100; owner.ChildExitObserved(true, true, 255);
                rig.Feed("\r\nLast login: Fri Dec 19 13:00:00 2026 from 1.2.3.4\r\n[pezhao@lxplus.cern.ch ~]$ ");
                Check(rig.Flow.SessionEntered, "R3 尾部：子进程退出后到达的最后一段输出仍参与本轮汇总（进入会话证据在尾部输出里被识别）");
                clock = 200; owner.OutputEnded("eof"); owner.InputEnded("eof"); owner.PumpJoined(true, true);
                clock = 300; owner.CleanupDone(CleanupState.Clean, false); owner.Seal();
                var facts = new RetryFacts
                {
                    ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true,
                    Target = rig.Flow.SessionEntered ? TargetEvidence.TerminalOnly : TargetEvidence.Unknown, TargetConfirmedAtMs = null,
                    DisconnectAtMs = 100, FaultTrust = FaultTrust.None,
                    CredentialTouched = rig.Flow.PasswordPromptSeen || rig.Flow.PasswordSent || rig.Flow.OtpSent,
                };
                var o1 = new RetryBudget(new RetryPolicy { Jitter = false }, () => 1000).Decide(facts);
                Check(o1.Action == RetryAction.Manual && o1.Reason == "terminal-evidence-only", "R3 尾部：用汇总后的事实做决定 → manual/terminal-evidence-only（终端文本不授权重试）", $"{o1.Action}/{o1.Reason}");
                Check(owner.Decide(o1) && !owner.Decide(o1), "R3 唯一决策：同一 attempt 第二次 Decide 被拒绝（不写第二条 Decision）");
                Check(owner.Ended(o1.Reason, true, 255) && !owner.Ended(o1.Reason, true, 255), "R3 唯一终态：SessionEnded 只能发一次");
                var seq = string.Join(">", owner.Entries.Select(e => e.Event.ToString()));
                Check(seq == "ChildStarted>ChildExited>PumpEnded>PumpEnded>PumpEnded>PumpEnded>CleanupDone>Decision>SessionEnded",
                    "R3 顺序：ChildStarted>ChildExited>(output/input end + join×2)>CleanupDone>Decision>SessionEnded", seq);
                Check(owner.Entries.First(e => e.Event == DiagEvent.ChildExited).AtMs == 100, "R3 时间：ChildExited 的 atMs 是检测点时间（100），不是后续写盘/汇总时间");
            }

            // ---- 24.2 输出先异常结束、子进程尚活着：先看到通道错误；不能声称已恢复 ----
            {
                long clock = 0;
                var owner = new SessionOwner("p", () => clock);
                owner.ChildStarted();
                clock = 50; owner.OutputEnded("read-failed");
                Check(owner.OutputEndObserved && !owner.ChildExitSeen, "R3 通道先失败：输出通道 read-failed 先被记下（子进程此时仍活着，退出尚未观察）");
                clock = 400; owner.ChildExitObserved(true, true, 255);
                owner.InputEnded("eof"); owner.PumpJoined(false, true);
                clock = 500; owner.CleanupDone(CleanupState.Unknown, false); owner.Seal();
                var o = new RetryBudget(new RetryPolicy { Jitter = false }, () => 1000).Decide(new RetryFacts
                {
                    ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Unknown, ChannelFault = true,
                    CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true, Target = TargetEvidence.Unknown, DisconnectAtMs = 400,
                });
                Check(o.Action == RetryAction.Manual && o.Reason == "local-error", "R3 通道先失败：含通道错误 → manual/local-error（不得自动重开）", $"{o.Action}/{o.Reason}");
                owner.Decide(o); owner.Ended(o.Reason, true, 255);
                var list = owner.Entries.ToList();
                var idxFail = list.FindIndex(e => e.Event == DiagEvent.PumpEnded && e.Fields.Action == "read-failed");
                var idxExit = list.FindIndex(e => e.Event == DiagEvent.ChildExited);
                Check(idxFail >= 0 && idxExit > idxFail, "R3 通道先失败：事件顺序上先看到通道错误，再看到子进程退出", $"failIdx={idxFail} exitIdx={idxExit}");
                Check(!owner.Entries.Any(e => e.Event == DiagEvent.RetryScheduled), "R3 通道先失败：没有重试/恢复声明（05 实现有界收尾前如实报告缺口）");
            }

            // ---- 24.3 创建子进程失败：没有虚假的 ChildStarted/ChildExited；CleanupDone 先于 Decision，SessionEnded 最后 ----
            {
                long clock = 0;
                var owner = new SessionOwner("p", () => clock);
                clock = 10; owner.CleanupDone(CleanupState.Failed, false); owner.Seal();
                var o = new RetryBudget(new RetryPolicy { Jitter = false }, () => 100).Decide(new RetryFacts
                {
                    ExitCodeKnown = false, Cleanup = CleanupState.Failed, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true,
                });
                clock = 20; owner.Decide(o); owner.Ended(o.Reason, false, 0);
                var seq = string.Join(">", owner.Entries.Select(e => e.Event.ToString()));
                Check(seq == "CleanupDone>Decision>SessionEnded", "R3 创建失败：没有虚假的 ChildStarted/ChildExited；CleanupDone 先于 Decision，SessionEnded 最后", seq);
                Check(o.Action == RetryAction.Manual && o.Reason == "local-error", "R3 创建失败：退出码未知 → manual/local-error", $"{o.Action}/{o.Reason}");
            }

            // ---- 24.4 已预约后取消 / 改档：没有第二条本轮 Decision、没有新增启动、SessionEnded 恰好一次 ----
            {
                RetryFacts Trusted(long now) => new RetryFacts
                {
                    ExitCodeKnown = true, ExitCode = 255, Cleanup = CleanupState.Clean, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true,
                    Target = TargetEvidence.Trusted, TargetConfirmedAtMs = now - 1000, DisconnectAtMs = now, TransportFault = "timeout", FaultTrust = FaultTrust.Trusted,
                };
                long now = 5000;
                var budget = new RetryBudget(new RetryPolicy { MaxExtra = 2, Jitter = false }, () => now);
                var owner = new SessionOwner("p", () => now);
                owner.ChildStarted(); owner.ChildExitObserved(true, true, 255); owner.OutputEnded("eof"); owner.InputEnded("eof");
                owner.PumpJoined(true, true); owner.CleanupDone(CleanupState.Clean, false); owner.Seal();
                var o = budget.Decide(Trusted(now));
                Check(o.Action == RetryAction.Retry, "R3 预约：可信正例 → Retry（只有纯逻辑可注入可信来源）", $"{o.Action}/{o.Reason}");
                owner.Decide(o);
                var res = budget.TryReserve(now, out _)!;
                now += 1000;
                budget.AbortReservation(res);
                owner.RetryCancelled("profile-changed", "res-" + res.Id, "process");
                owner.Ended("profile-changed", true, 255);
                Check(owner.Entries.Count(e => e.Event == DiagEvent.Decision) == 1, "R3 改档：本轮 Decision 仍只有 1 条（没有第二条）");
                Check(owner.Entries.Count(e => e.Event == DiagEvent.RetryCancelled) == 1 && owner.Entries.Count(e => e.Event == DiagEvent.SessionEnded) == 1,
                    "R3 改档：RetryCancelled 带原预约 ID + 原因，SessionEnded 恰好一次");
                Check(budget.ExtraLaunched == 0, "R3 改档：预约 ≠ 启动（ExtraLaunched=0，没有新增启动）");

                long now2 = 6000;
                var budget2 = new RetryBudget(new RetryPolicy { MaxExtra = 2, Jitter = false }, () => now2);
                var owner2 = new SessionOwner("p", () => now2);
                var o2 = budget2.Decide(Trusted(now2));
                owner2.Decide(o2);
                var res2 = budget2.TryReserve(now2, out _)!;
                budget2.Cancel(); budget2.AbortReservation(res2);
                owner2.Cancelled("user-cancelled", "user");
                owner2.RetryCancelled("user-cancelled", "res-" + res2.Id, "user");
                owner2.Ended("user-cancelled", false, 0, "stop", "user");
                Check(owner2.Entries.Count(e => e.Event == DiagEvent.Decision) == 1 && owner2.Entries.Count(e => e.Event == DiagEvent.SessionEnded) == 1 &&
                      budget2.ExtraLaunched == 0 && !budget2.TryConsume(res2, now2),
                    "R3 等待中取消：没有第二条 Decision、SessionEnded 恰好一次、无新增启动、取消后 TryConsume 必失败");
            }

            // ---- 24.5 写入结果：全写/短写/失败/未知(零写)/无效句柄/取消/异常/晚到结果 + 诊断动作 ----
            var oldHome24 = Environment.GetEnvironmentVariable("WTOP_HOME");
            var oldDiag24 = Environment.GetEnvironmentVariable("WTOP_DIAG");
            var home24 = MakeTempDir("wtop-r3w-");
            Environment.SetEnvironmentVariable("WTOP_HOME", home24);
            Environment.SetEnvironmentVariable("WTOP_DIAG", "1");
            try
            {
                string[] Lines24(string sid)
                {
                    var path = Path.Combine(home24, "logs", "diag", sid + ".jsonl");
                    return File.Exists(path) ? File.ReadAllLines(path) : Array.Empty<string>();
                }
                int CountAct(string[] lines, string action) => lines.Count(l => l.Contains("\"event\":\"AuthDeliveryResult\"") && l.Contains("\"action\":\"" + action + "\""));

                (string[] lines, int calls) RunInj(string sid, string prompt, Func<byte[], WriteResult> writer,
                    Action<AutoFillInjector>? during = null, Func<CancellationToken, string>? otp = null, bool tick = true)
                {
                    int calls = 0;
                    var prof = new Profile { Name = "w", Secret = "JBSWY3DPEHPK3PXP", Password = "pw-fake-r3" };
                    var clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
                    var flow = new LoginFlow(prof, () => clock);
                    var inj = new AutoFillInjector(flow, prof.Password, otp ?? (_ => "246810"), b => { Interlocked.Increment(ref calls); return writer(b); }, sessionId: sid, attempt: 1);
                    inj.Feed(Encoding.UTF8.GetBytes(prompt));
                    if (tick) { clock = clock.AddMilliseconds(500); inj.Tick(); }
                    during?.Invoke(inj);
                    inj.WaitIdle(8000);
                    Diag.Flush(3000);
                    return (Lines24(sid), calls);
                }

                var full = RunInj("s-r3w0001", "Password: ", b => WriteResult.Complete(b.Length));
                Check(full.calls == 1 && CountAct(full.lines, "written") == 1 && full.lines.Any(l => l.Contains("\"event\":\"AuthRequested\"") && l.Contains("\"phase\":\"queued\"")),
                    "R3 写入全写：1 次调用 → AuthDeliveryResult action=written（排队 phase=queued 另有事件）", $"calls={full.calls} written={CountAct(full.lines, "written")}");

                var shortW = RunInj("s-r3w0002", "Password: ", b => WriteResult.Short(1));
                Check(shortW.calls == 1 && CountAct(shortW.lines, "short-write") == 1 && CountAct(shortW.lines, "written") == 0,
                    "R3 写入短写：action=short-write（不记 written；不重发）", $"calls={shortW.calls} short={CountAct(shortW.lines, "short-write")} written={CountAct(shortW.lines, "written")}");

                var failedW = RunInj("s-r3w0003", "Password: ", b => WriteResult.FailedW("win32", 109));
                Check(failedW.calls == 1 && CountAct(failedW.lines, "write-failed") == 1 && failedW.lines.Any(l => l.Contains("\"errorCode\":109")),
                    "R3 写入失败：action=write-failed + 错误类别/码（不记 delivered/written）", $"calls={failedW.calls}");

                var zeroW = RunInj("s-r3w0004", "Password: ", b => WriteResult.UnknownW("win32", 0));
                Check(zeroW.calls == 1 && CountAct(zeroW.lines, "unknown") == 1 && CountAct(zeroW.lines, "written") == 0,
                    "R3 写入零写/无法确认：action=unknown（不填 written）", $"calls={zeroW.calls} unknown={CountAct(zeroW.lines, "unknown")}");

                var proc = new PtyRunner();
                var invalid = proc.WriteInput(new byte[] { 1, 2, 3 });
                Check(invalid.Status == WriteStatus.NotStarted, "R3 无效句柄：PtyRunner.WriteInput（未启动）→ NotStarted（不假装写入成功）", invalid.Status.ToString());
                var nsW = RunInj("s-r3w0005", "Password: ", b => WriteResult.NotStarted);
                Check(nsW.calls == 1 && CountAct(nsW.lines, "skipped") == 1, "R3 闸门拒绝：WriteResult NotStarted → action=skipped（未写）", $"calls={nsW.calls}");

                // 取消：OTP 任务在等时间窗（_makeOtp 阻塞在可取消等待上）→ Cancel → cancelled，0 次写入
                var cancelW = RunInj("s-r3w0006", "Your 2nd factor (user): ",
                    b => WriteResult.Complete(b.Length), during: inj => { Thread.Sleep(120); inj.Cancel(); },
                    otp: ct => { using var wait = new ManualResetEventSlim(false); wait.Wait(ct); return "246810"; });
                Check(cancelW.calls == 0 && CountAct(cancelW.lines, "cancelled") == 1 && CountAct(cancelW.lines, "written") == 0,
                    "R3 写入取消：排队后取消 → action=cancelled、0 次实际写入、无成功记录", $"calls={cancelW.calls} cancelled={CountAct(cancelW.lines, "cancelled")}");

                // 异常：写入回调抛异常 → unknown（不当作成功，不重发）
                var exW = RunInj("s-r3w0007", "Password: ", b => throw new InvalidOperationException("boom"), tick: true);
                Check(exW.calls == 1 && CountAct(exW.lines, "unknown") == 1 && exW.lines.Any(l => l.Contains("\"errorCategory\":\"invalidop\"")),
                    "R3 写入异常：action=unknown + 错误类别（不记 written）", $"calls={exW.calls}");

                // 晚到结果：写入正在阻塞时请求取消 → 释放后该写入仍只记一条 written（不丢、不重复）
                using var started = new ManualResetEventSlim(false);
                using var release = new ManualResetEventSlim(false);
                Task? cancelTask = null;
                var lateW = RunInj("s-r3w0008", "Password: ", b => { started.Set(); release.Wait(3000); return WriteResult.Complete(b.Length); },
                    during: inj =>
                    {
                        if (!started.Wait(3000)) return;
                        cancelTask = Task.Run(() => inj.Cancel());
                        Thread.Sleep(80);
                        release.Set();
                    });
                try { cancelTask?.Wait(3000); } catch { }
                Check(lateW.calls == 1 && CountAct(lateW.lines, "written") == 1 && CountAct(lateW.lines, "short-write") == 0 && CountAct(lateW.lines, "cancelled") == 0,
                    "R3 晚到结果：已在进行的写入完成后只记 1 条 written（取消请求不产生重复终态）", $"calls={lateW.calls} written={CountAct(lateW.lines, "written")} cancelled={CountAct(lateW.lines, "cancelled")}");

                // 短写后关闭后续自动写入：同一会话密码短写 → 随后的验证码提示不再写（0 额外调用）
                {
                    var prof2 = new Profile { Name = "w", Secret = "JBSWY3DPEHPK3PXP", Password = "pw-fake-r3" };
                    var clock2 = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
                    var flow2 = new LoginFlow(prof2, () => clock2);
                    int calls2 = 0;
                    var inj2 = new AutoFillInjector(flow2, prof2.Password, _ => "246810", b => { calls2++; return WriteResult.Short(1); }, sessionId: "s-r3w0009", attempt: 1);
                    inj2.Feed(Encoding.UTF8.GetBytes("Password: "));
                    clock2 = clock2.AddMilliseconds(500); inj2.Tick();
                    inj2.Feed(Encoding.UTF8.GetBytes("\r\nYour 2nd factor (user): "));
                    clock2 = clock2.AddMilliseconds(500); inj2.Tick();
                    inj2.WaitIdle(8000); Diag.Flush(3000);
                    var l9 = Lines24("s-r3w0009");
                    Check(calls2 == 1 && CountAct(l9, "short-write") == 1 && CountAct(l9, "written") == 0,
                        "R3 短写后关闭后续自动写入：随后验证码提示不再写入（总调用仍 1 次，不重发整份内容）", $"calls={calls2}");
                }

                // ---- 24.6 Diag atMs：写盘延迟不改变实际发生时间 ----
                var sidAt = "s-r3at0001";
                _ = Diag.ElapsedMs(sidAt);
                Diag.Event(sidAt, 1, DiagEvent.ChildStarted, new DiagFields { Source = "process" }, atMs: 5);
                Diag.Event(sidAt, 1, DiagEvent.ChildExited, new DiagFields { ExitCode = 255, Source = "process" }, atMs: 12);
                Diag.Flush(3000);
                var atLines = Lines24(sidAt);
                int ElapsedOf(string ev) { var l = atLines.FirstOrDefault(x => x.Contains("\"event\":\"" + ev + "\"")); if (l is null) return -1; using var d = System.Text.Json.JsonDocument.Parse(l); return d.RootElement.GetProperty("elapsedMs").GetInt32(); }
                DateTime TsOf(string ev) { var l = atLines.First(x => x.Contains("\"event\":\"" + ev + "\"")); using var d = System.Text.Json.JsonDocument.Parse(l); return DateTime.Parse(d.RootElement.GetProperty("tsUtc").GetString()!, null, System.Globalization.DateTimeStyles.AdjustToUniversal); }
                var dt = (TsOf("ChildExited") - TsOf("ChildStarted")).TotalMilliseconds;
                Check(ElapsedOf("ChildStarted") == 5 && ElapsedOf("ChildExited") == 12, "R3 atMs：elapsedMs 取事件实际发生时间（5 / 12），不是写盘时间", $"start={ElapsedOf("ChildStarted")} exit={ElapsedOf("ChildExited")}");
                Check(dt >= 4 && dt <= 10, "R3 atMs：tsUtc 由同一差值回推（两次事件相差 7ms 左右）", $"dt={dt}ms");
            }
            finally
            {
                Environment.SetEnvironmentVariable("WTOP_HOME", oldHome24);
                Environment.SetEnvironmentVariable("WTOP_DIAG", oldDiag24);
                try { if (Directory.Exists(home24)) Directory.Delete(home24, true); } catch { }
            }

            // ---- 24.7 诊断维护：只删可证明归属、非活动、非重解析点的文件 ----
            {
                var dir = MakeTempDir("wtop-maint-");
                try
                {
                    var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
                    for (int i = 0; i < 5; i++)
                    {
                        var n = $"s-old{i:D5}";
                        var f = Path.Combine(dir, n + ".jsonl");
                        File.WriteAllText(f, "x"); File.SetLastWriteTimeUtc(f, now.AddDays(-10));
                        var f1 = f + ".1";
                        File.WriteAllText(f1, "y"); File.SetLastWriteTimeUtc(f1, now.AddDays(-10));
                    }
                    var unrelated = new[] { "notes.txt", "ab.jsonl", "s-abcdef01.jsonl.bak", "s-abcdef01.jsonl.3", new string('x', 40) + ".jsonl", "wtop.log" };
                    foreach (var n in unrelated)
                    {
                        var p = Path.Combine(dir, n);
                        File.WriteAllText(p, "KEEP-" + n); File.SetLastWriteTimeUtc(p, now.AddDays(-30));
                    }
                    var actFile = Path.Combine(dir, "s-active01.jsonl");
                    File.WriteAllText(actFile, "a"); File.SetLastWriteTimeUtc(actFile, now.AddDays(-10));
                    var recentFile = Path.Combine(dir, "s-recent01.jsonl");
                    File.WriteAllText(recentFile, "r"); File.SetLastWriteTimeUtc(recentFile, now.AddSeconds(-30));
                    var dirLike = Path.Combine(dir, "s-dirfile1.jsonl");
                    Directory.CreateDirectory(dirLike); Directory.SetLastWriteTimeUtc(dirLike, now.AddDays(-10));
                    var active = new HashSet<string> { "s-active01" };
                    var deleted = Diag.Maintain(dir, now, active, 50, TimeSpan.FromDays(7));
                    Check(deleted == 10, "R3 维护：超过留存期的可归属会话组（jsonl + .1 滚动分片）被删（10 个文件）", $"deleted={deleted}");
                    Check(!File.Exists(Path.Combine(dir, "s-old00000.jsonl")) && !File.Exists(Path.Combine(dir, "s-old00000.jsonl.1")), "R3 维护：旧会话与其滚动分片都删掉");
                    Check(File.Exists(actFile), "R3 维护：进程内 active 集合里的活动会话即使超期也不删");
                    Check(File.Exists(recentFile), "R3 维护：最近 2 分钟仍有写入的会话即使超期也不删");
                    var keepOk = true;
                    foreach (var n in unrelated)
                    {
                        var p = Path.Combine(dir, n);
                        if (!File.Exists(p) || File.ReadAllText(p) != "KEEP-" + n || File.GetLastWriteTimeUtc(p) != now.AddDays(-30)) keepOk = false;
                    }
                    Check(keepOk, "R3 维护：无关文件/同名前缀/未知后缀的内容与时间戳保持不变");
                    Check(Directory.Exists(dirLike), "R3 维护：名字像会话的目录不删除（只处理普通文件）");
                }
                finally { try { Directory.Delete(dir, true); } catch { } }
            }
            {
                var dir = MakeTempDir("wtop-maint50-");
                try
                {
                    var now = new DateTime(2026, 12, 28, 12, 0, 0, DateTimeKind.Utc);
                    for (int i = 0; i < 55; i++)
                    {
                        var f = Path.Combine(dir, $"s-g{i:D5}.jsonl");
                        File.WriteAllText(f, "x"); File.SetLastWriteTimeUtc(f, now.AddHours(-i - 1));
                    }
                    var active = new HashSet<string> { "s-g00054" };   // 最旧的一组是活动会话 → 不能删，也不占 50 个名额
                    var deleted = Diag.Maintain(dir, now, active, 50, TimeSpan.FromDays(7));
                    Check(deleted == 4, "R3 维护：超过最近 50 组 → 只删最旧的 4 个非活动组（活动组跳过、不占名额）", $"deleted={deleted}");
                    Check(File.Exists(Path.Combine(dir, "s-g00054.jsonl")) && File.Exists(Path.Combine(dir, "s-g00049.jsonl")) && !File.Exists(Path.Combine(dir, "s-g00050.jsonl")),
                        "R3 维护：50 组边界正确（活动的最旧组保留；第 51 组起删除）");
                }
                finally { try { Directory.Delete(dir, true); } catch { } }
            }

            // ---- 24.8 日志有界队列 + 后台写盘：暂停 writer 时入队不阻塞、队列满丢弃计数、Flush 有界 ----
            {
                var oldHomeLog = Environment.GetEnvironmentVariable("WTOP_HOME");
                var homeLog = MakeTempDir("wtop-r3log-");
                Environment.SetEnvironmentVariable("WTOP_HOME", homeLog);
                Log.WriterPausedForTest = true;
                try
                {
                    var before = Log.DroppedCount;
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; i < 5000; i++) Log.Info("r3logtest", "line " + i);
                    sw.Stop();
                    Check(sw.ElapsedMilliseconds < 2000, "R3 日志：writer 暂停时 5000 条日志入队不阻塞调用线程", $"elapsed={sw.ElapsedMilliseconds}ms");
                    Check(Log.DroppedCount - before >= 5000 - 2048 - 5, "R3 日志：超过队列上限（2048）的日志被丢弃并计数", $"dropped={Log.DroppedCount - before}");
                    var flushed = Log.Flush(200);
                    Check(!flushed, "R3 日志：writer 暂停时 Flush 有界（200ms 超时返回 false，不无限等）", "flush=" + flushed);
                    Log.WriterPausedForTest = false;
                    var flushed2 = Log.Flush(8000);
                    Check(flushed2, "R3 日志：恢复 writer 后队列可写完（Flush true）", "flush=" + flushed2);
                    Check(File.Exists(Path.Combine(homeLog, "logs", "r3logtest.log")), "R3 日志：后台线程把日志写到隔离的 logs\\r3logtest.log");
                }
                finally
                {
                    Log.WriterPausedForTest = false;
                    Environment.SetEnvironmentVariable("WTOP_HOME", oldHomeLog);
                    try { if (Directory.Exists(homeLog)) Directory.Delete(homeLog, true); } catch { }
                }
            }
        }

        Console.WriteLine("[25] R4：清理失败 vs 原因未确认（两条分开断言）/ MAX=0 迁移提示 / 两种限制可辨别 / 中英文案");
        {
            var oldLang = I18n.Lang;
            I18n.Load("zh");
            try
            {
                RetryPolicy P() => new RetryPolicy { Jitter = false };
                RetryFacts F(CleanupState cleanup, TargetEvidence target, FaultTrust ft = FaultTrust.None, string? fault = null) => new RetryFacts
                {
                    ExitCodeKnown = true, ExitCode = 255, Cleanup = cleanup, CommandKind = CommandKind.InteractiveSsh, AutoReconnect = true,
                    Target = target, TargetConfirmedAtMs = null, DisconnectAtMs = 1000, TransportFault = fault, FaultTrust = ft,
                };
                // (1) 清理失败 → 本地异常（cleanup-failed；不是网络原因未确认）
                var o1 = new RetryBudget(P(), () => 1000).Decide(F(CleanupState.Failed, TargetEvidence.Trusted, FaultTrust.Trusted, "timeout"));
                Check(o1.Action == RetryAction.Manual && o1.Reason == "cleanup-failed", "R4-A2a 清理失败 → manual/cleanup-failed（本地异常；即使目标/故障证据齐全也不重开）", $"{o1.Action}/{o1.Reason}");
                // (2) 清理成功但仅有 255 / 只有终端文本 → 原因未确认（manual；不是本地清理问题）
                var o2 = new RetryBudget(P(), () => 1000).Decide(F(CleanupState.Clean, TargetEvidence.Unknown));
                var o3 = new RetryBudget(P(), () => 1000).Decide(F(CleanupState.Clean, TargetEvidence.TerminalOnly, FaultTrust.TerminalOnly, "timeout"));
                Check(o2.Action == RetryAction.Manual && o2.Reason == "unknown-cause" && o3.Action == RetryAction.Manual && o3.Reason == "terminal-evidence-only",
                    "R4-A2b 清理成功但仅有 255（无证据 / 仅终端文字）→ manual unknown-cause / terminal-evidence-only（原因未确认，不是本地清理问题）", $"{o2.Reason}/{o3.Reason}");
                var msgCleanup = Program.StopManualMessage(o1, "demo");
                var msgCause = Program.StopManualMessage(o2, "demo");
                Check(msgCleanup != msgCause && msgCleanup.Contains("本地清理失败") && msgCause.Contains("断开原因未确认") && !msgCause.Contains("本地清理"),
                    "R4 文案：本地清理失败 与 断开原因未确认 是两条不同提示", msgCause);
                // MAX=0 迁移提示（R4-A9）
                var oldMax = Environment.GetEnvironmentVariable("WTOP_RECONNECT_MAX");
                var oldJit = Environment.GetEnvironmentVariable("WTOP_RETRY_JITTER");
                try
                {
                    Environment.SetEnvironmentVariable("WTOP_RECONNECT_MAX", "0");
                    Environment.SetEnvironmentVariable("WTOP_RETRY_JITTER", "0");
                    var pol = RetryPolicy.FromEnvironment(out var note);
                    Check(pol.MaxExtra == 5 && note is not null && note.Contains("5") && note.Contains("WTOP_RECONNECT=0"),
                        "R4-A9 旧 WTOP_RECONNECT_MAX=0（无限）→ 有限默认 5 + 迁移提示（要关闭自动重连用 WTOP_RECONNECT=0）", $"{pol.MaxExtra} {note}");
                }
                finally
                {
                    Environment.SetEnvironmentVariable("WTOP_RECONNECT_MAX", oldMax);
                    Environment.SetEnvironmentVariable("WTOP_RETRY_JITTER", oldJit);
                }
                // 限制原因可辨别：limit-reached vs rolling-limit 的文案不同
                var limitMsg = Program.StopManualMessage(new RetryOutcome(RetryAction.Manual, "limit-reached", RetriesUsed: 5, RetriesLimit: 5), "demo");
                var rollingMsg = Program.StopManualMessage(new RetryOutcome(RetryAction.Manual, "rolling-limit", RollingUsed: 10, RollingMax: 10, RollingWindowSec: 600), "demo");
                Check(limitMsg != rollingMsg && limitMsg.Contains("已达上限") && rollingMsg.Contains("滚动上限"),
                    "R4-A6 文案：连续上限（已达上限 N/M）与滚动上限（10 分钟内已用 X/Y）可辨别", limitMsg + " | " + rollingMsg);
                // 中英文案键一致 + 关键措辞
                var zh = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "locale", "zh.json"), Encoding.UTF8));
                var en = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "locale", "en.json"), Encoding.UTF8));
                var keys = new[] { "stop.auth", "stop.cleanupFailed", "stop.cleanupUnconfirmed", "stop.unknownCause", "stop.causeUnconfirmed", "stop.terminalOnly", "stop.limit", "stop.rolling", "stop.hint", "gui.manualOnlyNote", "start.manualOnly", "gui.dlg.reconnectCheck", "gui.dlg.nodeOptimizeCheck", "gui.err.copyFailed" };
                var missing = new List<string>();
                foreach (var k in keys) { if (!zh.RootElement.TryGetProperty(k, out _) || !en.RootElement.TryGetProperty(k, out _)) missing.Add(k); }
                Check(missing.Count == 0, "R4-A9 中英文案键齐全（stop.* / 手动重试提示 / 暂停标注 / GUI 错误）", string.Join(",", missing));
                Check(zh.RootElement.GetProperty("stop.auth").GetString() == "认证未通过，请检查当前登录步骤。" && en.RootElement.GetProperty("stop.auth").GetString()!.Contains("check the current login step"),
                    "R4 认证提示：中文“认证未通过，请检查当前登录步骤。”/ 英文同义（不推断种子过期）");
                Check(zh.RootElement.GetProperty("start.manualOnly").GetString()!.Contains("自动重连暂停") && en.RootElement.GetProperty("start.manualOnly").GetString()!.Contains("auto-reconnect paused")
                    && zh.RootElement.GetProperty("gui.manualOnlyNote").GetString()!.Contains("仅支持手动重试") && en.RootElement.GetProperty("gui.manualOnlyNote").GetString()!.Contains("only manual retry"),
                    "R4-A9 手动重试说明：中英文都说明自动重连暂停且自动填写不受影响", "");
                Check(zh.RootElement.GetProperty("gui.manualOnlyNote").GetString()!.Contains("自动填写认证材料不受影响") && en.RootElement.GetProperty("gui.manualOnlyNote").GetString()!.Contains("credential fill is unaffected"),
                    "R4-A9 文案：禁自动重试不等于禁自动填写（中英文都写明自动填写不受影响）", "");
                Check(zh.RootElement.GetProperty("stop.cleanupUnconfirmed").GetString()!.Contains("本地问题，不是网络掉线") && en.RootElement.GetProperty("stop.cleanupUnconfirmed").GetString()!.Contains("not a network drop"),
                    "R4 文案：本地清理未确认明确标为本地问题、不是网络掉线（中英文）");
            }
            finally { I18n.Load(oldLang); }
        }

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

/// <summary>自检用夹具：可控时钟 + 生产默认 PromptSettleMs(150) 的 LoginFlow + AutoFillInjector + 假写入器。</summary>
internal sealed class FlowRig
{
    public readonly LoginFlow Flow;
    public readonly AutoFillInjector Injector;
    public DateTime Clock;
    public readonly List<string> Logs = new();
    private readonly object _lock = new();
    private readonly string _expectedPassword;
    private readonly string _expectedOtp;

    /// <summary>R3：替身只记录调用次数与“是否符合预期”，不保存任何写入内容/长度。</summary>
    public int WriteCalls { get; private set; }
    public bool SawPassword { get; private set; }
    public bool SawOtp { get; private set; }
    public bool SawOther { get; private set; }

    /// <summary>替身要模拟的写入结果（默认完整写入）。</summary>
    public WriteStatus NextStatus { get; set; } = WriteStatus.Complete;

    public FlowRig(Profile profile, Func<CancellationToken, string>? makeOtp = null, string expectedOtp = "246810")
    {
        Clock = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
        Flow = new LoginFlow(profile, () => Clock);
        _expectedPassword = (profile.Password ?? "") + "\r";
        _expectedOtp = expectedOtp + "\r";
        Injector = new AutoFillInjector(Flow, profile.Password, makeOtp ?? (_ => "246810"),
            write: b =>
            {
                var s = Encoding.UTF8.GetString(b);
                lock (_lock)
                {
                    WriteCalls++;
                    if (profile.Password is { Length: > 0 } && s == _expectedPassword) SawPassword = true;
                    else if (s == _expectedOtp) SawOtp = true;
                    else SawOther = true;
                }
                return NextStatus switch
                {
                    WriteStatus.Complete => WriteResult.Complete(b.Length),
                    WriteStatus.ShortWrite => WriteResult.Short(Math.Max(1, b.Length - 1)),
                    WriteStatus.Failed => WriteResult.FailedW("win32", 109),
                    WriteStatus.Unknown => WriteResult.UnknownW("io", 0),
                    WriteStatus.NotStarted => WriteResult.NotStarted,
                    WriteStatus.Cancelled => WriteResult.Cancelled,
                    _ => WriteResult.Complete(b.Length),
                };
            },
            info: m => Logs.Add("I " + m), warn: m => Logs.Add("W " + m), error: m => Logs.Add("E " + m));
    }

    public void Feed(string s) => Injector.Feed(Encoding.UTF8.GetBytes(s));
    public void Feed(byte[] b) => Injector.Feed(b);
    public void Tick() => Injector.Tick();
    public void Advance(double ms) => Clock = Clock.AddMilliseconds(ms);
    public void AdvanceTick(double ms) { Advance(ms); Injector.Tick(); }
    public bool Finish() => Injector.WaitIdle();
}
