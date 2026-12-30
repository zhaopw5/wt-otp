using System.Text;
using System.Text.Json;
using Wtop;

internal static class RecoveryChecks
{
    public static void Run(string home, Action<bool, string> check)
    {
        var old = JsonSerializer.Deserialize<Profile>("""{"AutoReconnect":true}""")!;
        check(!old.DesktopReconnect && old.DesktopTmuxSession == null, "legacy settings never opt in");
        check(WorkspaceProtocol.ValidSessionName("work_2026-1"), "session name");
        foreach (string bad in new[] { "", "-x", "=work", "work:test", "work.name", "a b", "a;echo", "x\ny", new string('x', 33) })
            check(!WorkspaceProtocol.ValidSessionName(bad), "reject nonliteral session name");
        const string cfg = """
            hostname lxplus123.cern.ch
            user demo
            port 22
            requesttty auto
            sessiontype default
            batchmode no
            forwardx11 no
            controlmaster false
            permitlocalcommand no
            tunnel false
            forkafterauthentication no
            gatewayports no
            """;
        var plain = SshCommandLine.TryParse("ssh demo@node")!;
        var forward = SshCommandLine.TryParse("ssh -D 1080 demo@node")!;
        bool Eligible(SshCommandSpec spec, string text) => DesktopRecovery.Eligible(spec, SshEffectiveConfig.TryParse(text));
        check(Eligible(plain, cfg), "direct recovery");
        check(Eligible(forward, cfg + "\ndynamicforward 1080"), "verified local dynamic forward");
        check(!Eligible(forward, cfg + "\ndynamicforward *:1080"), "no external binds");
        foreach (string extra in new[] { "localcommand helper", "proxyjump jump", "proxycommand helper", "controlpath path",
            "remotecommand cmd", "dynamicforward 1080", "remoteforward 80", "knownhostscommand helper" })
            check(!Eligible(plain, cfg + "\n" + extra), "exclude " + extra);
        foreach (string arg in new[] { "-N host", "-J jump host", "host command", "-q host", "-v host" })
            check(!Eligible(SshCommandLine.TryParse("ssh " + arg)!, cfg), "no replay for " + arg);
        var path = Path.Combine(home, "temporary trace");
        using var plan = new DesktopRecovery(plain, "work", path);
        check(plan.Validate(SshEffectiveConfig.TryParse(cfg)) == null, "fixed host");
        check(plan.Validate(SshEffectiveConfig.TryParse(cfg.Replace("port 22", "port 2200"))) == WorkspaceProtocol.Changed,
            "refuse changed effective config");
        foreach (string pool in new[] { "lxplus", "lxplus.cern.ch", "LXPLUS9.cern.ch.", "lxtunnel.cern.ch" })
        {
            var pooled = new DesktopRecovery(plain, "work", path);
            check(pooled.Validate(SshEffectiveConfig.TryParse(cfg.Replace("lxplus123.cern.ch", pool))) ==
                WorkspaceProtocol.PoolRefused, "fixed host required");
        }
        var first = SshCommandLine.TryParse(plan.Start(false))!;
        check(first.Args[1] == path && first.Args.Contains("StrictHostKeyChecking=yes") && first.Args.Contains("-tt")
            && first.Args[^1] == "systemd-run --scope --user tmux new-session -A -s work", "fixed tmux command");
        plan.Dispose();
        check(!File.Exists(path), "temporary trace removed");
        check(SshCommandLine.TryParse(plan.Start(true))!.Args[^1] == "tmux attach-session -t =work", "resume only");

        const string method = "debug1: sshconnect2.c:authmethod_get():125 (pid=22): Next authentication method: keyboard-interactive\n";
        const string auth = "Authenticated to host ([127.0.0.1]:22) using \"keyboard-interactive\".\n";
        const string accept = "debug2: clientloop.c:client_status_confirm():40 (bin=ssh, pid=22): shell request accepted on channel 1\n";
        const string transfer = "clientloop.c:client_loop():20 (pid=22): Transferred: sent 5, received 9 bytes, in 82.4 seconds\n";
        const string noStatus = "debug1: clientloop.c:client_loop():21 (pid=22): Exit status -1\n";
        const string approved = method + auth + accept;
        ClientStatus Read(string text, bool peer = true) => ClientStatus.Parse(new StringReader(text), false, peer);
        check(Read(method).PromptAllowed && !Read(method + auth).PromptAllowed && !Read("").PromptAllowed,
            "stop sending credentials when login completes or evidence is missing");
        var lost = Read(approved + transfer + noStatus);
        check(lost is { Accepted: true, PromptAllowed: false, Fault: "closed", OnlineMs: 82400 }, "established session lost");
        check(Read(approved + noStatus, false).Fault == null, "no local escape recovery");
        check(Read(approved + noStatus.Replace("-1", "255")).Fault == null, "explicit 255");
        check(Read(approved + "debug2: channel 1: rcvd close\n" + noStatus).Fault == null, "clean close with no status");
        check(Read(approved + "Received disconnect from host port 22:11: bye\n" + noStatus).Fault == null, "policy disconnect");
        check(Read(approved + "Timeout, server host not responding.\n").Fault == "timeout", "probe timeout");
        check(Read(approved + "clientloop.c:client_loop():400 (pid=22): send disconnect: Broken pipe\n").Fault ==
            "brokenpipe", "send failure after active use");
        check(Read(approved + "clientloop.c:client_loop():400 (pid=22): sent 1 bytes, in seconds\n").OnlineMs == 0,
            "ignore incomplete duration");
        check(Read("ssh: connect to host host port 22: Network is unreachable\n").Fault == "unreachable", "pre-login network loss");
        check(Read("Permission denied (publickey).\n").Hint == TerminalHint.Authentication, "auth refusal");
        check(Read(accept + noStatus).Fault == null && Read(auth + noStatus).Fault == null, "partial client evidence");
        check(Read("Last login\nConnection closed by remote host\n").Fault == null, "untrusted banner");
        var terminal = new TerminalEvidence();
        terminal.Observe(Encoding.UTF8.GetBytes("\u001b[32mConnection to host closed by rem"));
        terminal.Observe(Encoding.UTF8.GetBytes("ote host.\u001b[0m\r\n"));
        terminal.Finish();
        check(terminal.PeerClosed, "fragmented disconnect");
        terminal.Observe("Connection to host closed.\r\n"u8);
        check(terminal.PeerClosed, "generic PTY close trailer");
        terminal.Observe("more output\r\n"u8);
        check(!terminal.PeerClosed, "old disconnect text is stale");
        File.WriteAllText(path, approved.Replace("shell request", "exec request") + noStatus);
        check(plan.Read(true).Fault == "closed", "tmux session evidence");
    }
}
