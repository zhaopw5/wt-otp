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

        Console.WriteLine("[9] 自动登录状态机 LoginFlow（审查 P1-1 / P1-2 / P1-3 回归）");
        var flowProfile = new Profile { Name = "t", Secret = "JBSWY3DPEHPK3PXP", Password = "pw-test" };
        static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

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
            var f = new LoginFlow(flowProfile);
            var s1 = f.Feed(B("One-time password: "));
            Check(s1 == LoginFlow.Step.Stop && !f.PasswordSent && !f.OtpSent
                  && f.StopReason is not null && f.StopReason!.Contains("ambiguous"),
                "歧义提示 One-time password: → 不填任何东西（Stop、密码/验证码均未发送）", $"step={s1} pwd={f.PasswordSent} otp={f.OtpSent} reason={f.StopReason}");
            Check(f.Feed(B("Password: ")) == LoginFlow.Step.None, "歧义停掉后，再来 Password: 也不再触发");
            Check(f.Feed(B("Your 2nd factor (pezhao): ")) == LoginFlow.Step.None, "歧义停掉后，再来 2nd factor 也不再触发");
        }

        // 正常流程：Password → 2nd factor → 进入会话
        {
            var f = new LoginFlow(flowProfile);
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
            var f = new LoginFlow(flowProfile);
            var a = f.Feed(B("Last login: Thu Dec 17 17:25:51 2026 from 1.2.3.4\r\n(pezhao@sysu01 ~)$ "));
            Check(a == LoginFlow.Step.Stop && f.SessionEntered && !f.PasswordSent && !f.OtpSent, "密钥登录（无提示）：Last login/提示符 → SessionEntered");
            Check(f.Feed(B("less README\r\npassword: something\r\n")) == LoginFlow.Step.None, "密钥登录进入会话后，password: 文档内容不再引发密码注入");
        }
        {
            var f = new LoginFlow(flowProfile);
            var a = f.Feed(B("[pezhao@host ~]$ "));
            Check(a == LoginFlow.Step.Stop && f.SessionEntered, "无 Last login 时，shell 提示符（$ 结尾）也算进入会话");
        }

        // P1-3：密码错 → Permission denied → AuthRejected（不是“成功”）
        {
            var f = new LoginFlow(flowProfile);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("Permission denied, please try again.\r\n(pezhao@lxplus.cern.ch) Password: "));
            Check(a == LoginFlow.Step.SendPassword, "错密码场景：先 SendPassword");
            Check(b == LoginFlow.Step.Stop && f.AuthRejected && !f.SessionEntered, "错密码：Permission denied → AuthRejected（不算登录成功）");
            Check(f.Feed(B("Password: ")) == LoginFlow.Step.None, "AuthRejected 后不再自动填充");
        }
        {
            var f = new LoginFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            var c = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            Check(b == LoginFlow.Step.SendOtp, "OTP 场景：SendOtp");
            Check(c == LoginFlow.Step.Stop && f.AuthRejected, "验证码被拒（2nd factor 再次出现）→ AuthRejected");
        }

        // 重复提示本身（服务器不打印 Permission denied，只是再问一遍密码 / 再要一次验证码）→ 也算认证被拒
        {
            var f = new LoginFlow(flowProfile);
            var a = f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("\r\n(pezhao@lxplus.cern.ch) Password: "));
            Check(a == LoginFlow.Step.SendPassword, "重复提示场景：先 SendPassword");
            Check(b == LoginFlow.Step.Stop && f.AuthRejected, "密码错但服务器只重复 Password:（无 Permission denied）→ 也算 AuthRejected");
            Check(f.Feed(B("Password: ")) == LoginFlow.Step.None, "重复提示拒绝后不再自动填充");
        }
        {
            var f = new LoginFlow(flowProfile);
            f.Feed(B("(pezhao@lxplus.cern.ch) Password: "));
            var b = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            var c = f.Feed(B("(pezhao@lxplus.cern.ch) Your 2nd factor (pezhao): "));
            Check(b == LoginFlow.Step.SendOtp && c == LoginFlow.Step.Stop && f.AuthRejected, "验证码提示直接重复（无其他文字）→ AuthRejected");
        }
        // 密码-only 登录：Password → Last login（验证码检测器也一并关闭）
        {
            var f = new LoginFlow(flowProfile);
            var a = f.Feed(B("user@host's password: "));
            var b = f.Feed(B("Last login: x\r\n[user@host ~]$ "));
            Check(a == LoginFlow.Step.SendPassword, "仅密码登录：SendPassword");
            Check(b == LoginFlow.Step.Stop && f.SessionEntered && !f.OtpSent, "仅密码登录：Last login → SessionEntered（未发 OTP）");
            Check(f.Feed(B("verification code: ")) == LoginFlow.Step.None, "仅密码登录进入会话后，验证码检测器也关闭（不误填）");
        }

        // 凭据发出后 10s 没被拒/没进会话（不打印 Last login、提示符也认不出）→ 兜底当作进入会话
        {
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = new LoginFlow(flowProfile, () => clock);
            var a = f.Feed(B("Password: "));
            clock = clock.AddSeconds(11);
            var b = f.Feed(B("\r\nWelcome to the machine\r\n"));
            Check(a == LoginFlow.Step.SendPassword, "兜底场景：SendPassword");
            Check(b == LoginFlow.Step.Stop && f.SessionEntered, "凭据发出后过 10s 没被拒 → 兜底视为进入会话（everHealthy 才能成立）");
        }

        // 一直没收到任何提示（提示词没配/改了）→ 120s 过期，关掉自动填充
        {
            var clock = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
            var f = new LoginFlow(flowProfile, () => clock);
            clock = clock.AddSeconds(121);
            var a = f.Feed(B("some output\r\n"));
            Check(a == LoginFlow.Step.Stop && !f.SessionEntered && !f.AuthRejected
                  && f.StopReason is not null && f.StopReason!.Contains("expired"),
                "120s 内没收到提示 → 自动填充过期停止（不填任何东西）", $"step={a} reason={f.StopReason}");
        }

        Console.WriteLine("[10] 退出后的重连判定 DecideAfterExit");
        Check(Program.DecideAfterExit(255, true, 0, 0, sessionEntered: true, authRejected: false, everHealthy: true, passwordSent: true, otpSent: true, nodeOptimize: true) == Program.ExitDecision.Reconnect, "正常掉线（已进入会话）→ 重连");
        Check(Program.DecideAfterExit(255, true, 1, 0, sessionEntered: false, authRejected: false, everHealthy: true, passwordSent: false, otpSent: false, nodeOptimize: true) == Program.ExitDecision.Reconnect, "重连时还没到提示就失败（之前 everHealthy）→ 继续重连");
        Check(Program.DecideAfterExit(255, true, 1, 0, sessionEntered: false, authRejected: true, everHealthy: true, passwordSent: true, otpSent: false, nodeOptimize: true) == Program.ExitDecision.Exit, "认证被拒（错密码）→ 不重连、不重发错误凭据");
        Check(Program.DecideAfterExit(255, true, 1, 0, sessionEntered: false, authRejected: true, everHealthy: false, passwordSent: true, otpSent: true, nodeOptimize: false) == Program.ExitDecision.Exit, "认证被拒（OTP 错）→ 不重连");
        Check(Program.DecideAfterExit(255, true, 0, 0, sessionEntered: false, authRejected: false, everHealthy: false, passwordSent: true, otpSent: true, nodeOptimize: true) == Program.ExitDecision.Exit, "填过凭据但没确认进入会话就 255（无拒绝语）→ 不重连（不再把“填过”当成功）");
        Check(Program.DecideAfterExit(255, true, 0, 0, sessionEntered: false, authRejected: false, everHealthy: false, passwordSent: false, otpSent: false, nodeOptimize: true) == Program.ExitDecision.RetryNode, "首次连接没到提示就失败 + 开了节点择优 → 换节点重试");
        Check(Program.DecideAfterExit(255, true, 3, 0, sessionEntered: false, authRejected: false, everHealthy: false, passwordSent: false, otpSent: false, nodeOptimize: true) == Program.ExitDecision.Exit, "换节点已满 3 次 → 不再换");
        Check(Program.DecideAfterExit(255, true, 0, 0, sessionEntered: false, authRejected: false, everHealthy: false, passwordSent: false, otpSent: false, nodeOptimize: false) == Program.ExitDecision.Exit, "没开节点择优 & 没登录过 → 不重连");
        Check(Program.DecideAfterExit(0, true, 0, 0, sessionEntered: true, authRejected: false, everHealthy: true, passwordSent: false, otpSent: false, nodeOptimize: false) == Program.ExitDecision.Exit, "exit 0（正常退出）→ 不重连");
        Check(Program.DecideAfterExit(255, false, 0, 0, sessionEntered: true, authRejected: false, everHealthy: true, passwordSent: true, otpSent: true, nodeOptimize: false) == Program.ExitDecision.Exit, "autoReconnect 关 → 不重连");
        Check(Program.DecideAfterExit(255, true, 2, 2, sessionEntered: true, authRejected: false, everHealthy: true, passwordSent: true, otpSent: true, nodeOptimize: false) == Program.ExitDecision.Exit, "达到 maxReconnect → 不重连");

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
