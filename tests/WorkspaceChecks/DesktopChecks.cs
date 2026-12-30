using System.Text.Json;
using Wtop;

internal static class DesktopChecks
{
    public static void Run(string home, Action<bool, string> check)
    {
        CheckSettings(check);
        var plain = new Profile { Name = "private-profile", Command = "ssh example.invalid" };
        check(!plain.HasAuthenticator && plain.BuildDefaultCommand() == "ssh example.invalid", "plain connection");
        try { _ = plain.Key; throw new Exception("Missing key returned"); }
        catch (InvalidOperationException) { check(true, "no code without an authenticator"); }
        var flow = new LoginFlow(plain) { PromptSettleMs = 0 };
        check(flow.Feed("Password:"u8) == LoginFlow.Step.None && flow.PasswordPromptSeen, "manual password");
        check(flow.Feed("\r\nVerification code:"u8) == LoginFlow.Step.None && flow.OtpPromptSeen,
            "manual second factor");
        check(flow.Feed("\r\nVerification code:"u8) == LoginFlow.Step.None && !flow.OtpSent &&
            !flow.AuthRejected, "manual prompts are never rejected as a repeated automatic write");
        var saved = new Profile { Name = "private-profile", Password = "private-value", Command = plain.Command };
        var passwordOnly = new LoginFlow(saved) { PromptSettleMs = 0 };
        int writes = 0;
        var injector = new AutoFillInjector(passwordOnly, saved.Password, null, data =>
        {
            Interlocked.Increment(ref writes);
            return WriteResult.Complete(data.Length);
        });
        injector.Feed("Password:"u8);
        check(injector.WaitIdle() && writes == 1, "password-only profile still supports an eligible password prompt");
        injector.Feed("\r\nVerification code:"u8);
        check(injector.WaitIdle() && writes == 1 && !passwordOnly.OtpSent, "no empty code or extra carriage return");
        injector.Cancel();
        var legacy = JsonSerializer.Deserialize<Profile>("""{"Name":"test","Secret":"JBSWY3DPEHPK3PXP"}""")!;
        check(legacy.HasAuthenticator && new LoginFlow(legacy) { PromptSettleMs = 0 }
            .Feed("Verification code:"u8) == LoginFlow.Step.SendOtp, "existing authenticator survives migration");

        var previous = Environment.GetEnvironmentVariable("WTOP_DIAG");
        try
        {
            Environment.SetEnvironmentVariable("WTOP_DIAG", "1");
            const string sid = "s-abcd1234";
            int op = SupportReport.Begin("import");
            var original = Path.Combine(home, "privatefile.bin");
            File.WriteAllBytes(original, new byte[512]);
            var status = ProfileStore.TryImport(original, op, 1);
            SupportReport.Note("import", "result", status.ToString(), op, 1, error: new IOException("private-message"));
            SupportReport.Note("connect", "accepted", settings: saved, session: sid);
            Diag.Event(sid, 1, DiagEvent.AuthRequested, new DiagFields
                { Target = plain.Name, Auth = "password", RequestId = "r1", Phase = "queued" });
            Diag.Event(sid, 1, DiagEvent.Decision, new DiagFields { Reason = "auto-reconnect-off", ExitCode = 255 });
            check(Diag.Flush(), "diagnostics persistence");
            File.AppendAllText(Path.Combine(Diag.Dir, sid + ".jsonl"),
                """{"sessionId":"s-abcd1234","tsUtc":"2026-12-30T12:00:00.000Z","event":"Desktop","reason":"private-token","message":"private-body","secret":"private-secret","bytes":"private-data"}""" + "\n{");
            File.WriteAllText(Path.Combine(Log.Dir, "gui.log"), "private-raw-log");
            var report = SupportReport.Build(sid);
            check(report.Contains("bytes=512") && report.Contains("reason=EmptyCopy") && report.Contains("errorCode="),
                "import and read errors available without a session");
            check(report.Contains("authenticator=False") && report.Contains("savedPassword=True") &&
                report.Contains("AuthRequested") && report.Contains("request=r1") &&
                report.Contains("reason=auto-reconnect-off") && report.Contains("exitCode=255"),
                "worker and desktop timeline");
            check(!report.Contains("private") && !report.Contains(home) && !report.Contains("example.invalid"),
                "never copy private fields, raw logs, commands or unknown strings");
            check(report.Split("reason=EmptyCopy").Length == 2, "no duplicate on-disk and memory events");
            check(!SupportReport.Build("../../private").Contains("private"), "ignore invalid focus");
            Environment.SetEnvironmentVariable("WTOP_DIAG", "0");
            check(!SupportReport.Build().Contains("EmptyCopy"), "logging opt-out");
        }
        finally { Environment.SetEnvironmentVariable("WTOP_DIAG", previous); }
    }

    private static void CheckSettings(Action<bool, string> check)
    {
        Directory.CreateDirectory(ProfileStore.HomeDir);
        string path = ProfileStore.ConfigPath;
        File.WriteAllText(path, """{"Lang":"en"}""");
        check(ConfigStore.Load() is { Lang: "en", Theme: "default", FontSize: 15, CursorStyle: "bar", CursorBlink: true },
            "legacy language-only settings");
        File.WriteAllText(path, """{"Lang":"en","Theme":"other","FontSize":0,"CursorStyle":"unknown","CursorBlink":false}""");
        check(ConfigStore.Load() is { Lang: "en", Theme: "default", FontSize: 15, CursorStyle: "bar", CursorBlink: false },
            "unsupported options leave valid fields intact");
        File.WriteAllText(path, "{");
        check(ConfigStore.Load() is { Theme: "default", FontSize: 15 }, "damaged settings do not block startup");
        foreach (string id in new[] { "default", "dark-plus", "light-plus", "one-dark", "dracula", "solarized-dark" })
        {
            ConfigStore.Save(new AppConfig { Theme = id, FontSize = 18, CursorStyle = "underline", CursorBlink = false });
            var config = ConfigStore.Load();
            config.Lang = "en";
            ConfigStore.Save(config);
            var reloaded = ConfigStore.Load();
            check(reloaded.Theme == id && reloaded is { Lang: "en", FontSize: 18, CursorStyle: "underline", CursorBlink: false },
                "language change keeps " + id);
        }
        string before = File.ReadAllText(path);
        foreach (var invalid in new AppConfig[] {
            new() { Lang = "unknown" }, new() { Theme = "file:///example" }, new() { FontSize = 9 },
            new() { FontSize = 33 }, new() { CursorStyle = "invalid" }
        })
        {
            try { ConfigStore.Save(invalid); throw new Exception("Invalid setting saved"); }
            catch (ArgumentException) { check(File.ReadAllText(path) == before, "rejected settings leave file intact"); }
        }
    }
}
