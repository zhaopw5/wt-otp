using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ImportStatus = Wtop.ProfileStore.ImportStatus;

namespace Wtop.Gui;

internal sealed partial class MainForm : Form
{
    private readonly WorkspaceView _view = new() { Dock = DockStyle.Fill };
    private readonly Dictionary<string, TabSession> _sessions = new();
    private readonly System.Windows.Forms.Timer _loading = new() { Interval = 30000 };
    private readonly bool _openNew;
    private readonly string? _connect, _edit;
    private AppConfig _config;
    private bool _ready, _quitting, _copyingReport;
    private Rectangle _windowBounds;
    private FormWindowState _windowState;

    public MainForm(bool openNew, string? connectName, string? editName, AppConfig config)
    {
        _config = config;
        _openNew = openNew;
        _connect = connectName;
        _edit = editName;
        Text = "wt-otp  " + typeof(MainForm).Assembly.GetName().Version;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(760, 520);
        ClientSize = new Size(1120, 712);
        BackColor = Color.FromArgb(243, 246, 247);
        Controls.Add(_view);
        Shown += async (_, _) =>
        {
            _loading.Tick += (_, _) => FailView();
            _loading.Start();
            try { await _view.InitializeAsync(Receive, FailView); }
            catch (Exception ex)
            {
                Log.Error("gui", "view initialization failed: " + Diag.ErrorSummary(ex));
                FailView();
            }
        };
    }

    private void SetFullScreen(bool enabled)
    {
        if (enabled == (FormBorderStyle == FormBorderStyle.None)) return;
        SuspendLayout();
        try
        {
            if (enabled)
            {
                var screen = Screen.FromControl(this);
                _windowState = WindowState;
                _windowBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.None;
                Bounds = screen.Bounds;
            }
            else
            {
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.Sizable;
                if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(_windowBounds)))
                    _windowBounds.Location = Screen.FromControl(this).WorkingArea.Location;
                Bounds = _windowBounds;
                WindowState = _windowState;
            }
        }
        finally { ResumeLayout(true); }
    }

    private void FailView()
    {
        if (_quitting || IsDisposed) return;
        _loading.Stop();
        SupportReport.Note("app", "view", "failed");
        _quitting = true;
        foreach (var session in _sessions.Values.ToArray()) session.Stop();
        MessageBox.Show(this, I18n.T("ui.viewError"), Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_quitting && _sessions.Count != 0 && e.CloseReason == CloseReason.UserClosing
            && !Confirm(I18n.T("ui.closeAll", _sessions.Count)))
        {
            e.Cancel = true;
            return;
        }
        _quitting = true;
        _loading.Dispose();
        foreach (var session in _sessions.Values.ToArray()) session.Stop();
        base.OnFormClosing(e);
    }

    private bool Confirm(string message) => MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo,
        MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private void Send(object message)
    {
        if (!_quitting && !IsDisposed) _view.Send(message);
    }

    private void Notify(string key) => Send(new { type = "notice", key });

    private static Profile? GetProfile(string name)
    {
        var error = ProfileStore.SnapshotError.Invalid;
        if (ProfileStore.IsValidName(name) && ProfileStore.TryReadSnapshot(name, out var snapshot, out error))
            return snapshot?.Profile;
        SupportReport.Note("list", "unreadable", error.ToString());
        return null;
    }

    private async void CopyDiagnostics(string focus)
    {
        if (_copyingReport) return;
        _copyingReport = true;
        try
        {
            var report = await Task.Run(() => SupportReport.Build(focus));
            if (_quitting || IsDisposed) return;
            Clipboard.SetText(report);
            Notify(Diag.Enabled ? "reportCopied" : "reportDisabled");
        }
        catch (Exception ex)
        {
            Log.Warn("gui", "diagnostic clipboard failed: " + Diag.ErrorSummary(ex));
            Notify("reportFailed");
        }
        finally { _copyingReport = false; }
    }

    private void RefreshProfiles(string? select = null)
    {
        var names = Directory.Exists(ProfileStore.ProfilesDir)
            ? Directory.EnumerateFiles(ProfileStore.ProfilesDir, "*.bin").Select(f => Path.GetFileNameWithoutExtension(f))
                .Order(StringComparer.OrdinalIgnoreCase).ToArray() : [];
        var profiles = new List<object>();
        SupportReport.Note("list", "found", count: names.Length);
        foreach (string name in names)
        {
            if (GetProfile(name) is not { } p) continue;
            if (string.Equals(select, p.Name, StringComparison.OrdinalIgnoreCase)) select = p.Name;
            var command = p.BuildDefaultCommand();
            var spec = SshCommandLine.TryParse(command);
            // Whitelist metadata. Never serialize a profile, password, seed or command line to the renderer.
            string destination = "";
            if (WorkspaceProtocol.IsSsh(spec) && SshClassifier.Classify(spec!, null).Kind == CommandKind.InteractiveSsh)
            {
                string target = spec!.Args[^1];
                if (target.Length <= 255 && target.All(c => char.IsLetterOrDigit(c) || "@._-:[]".Contains(c)))
                    destination = target;
            }
            profiles.Add(new {
                destination,
                name = p.Name, issuer = p.Issuer, account = p.Account,
                saved = !string.IsNullOrEmpty(p.Password), period = p.HasAuthenticator ? p.Period : 0,
                hasAuthenticator = p.HasAuthenticator,
                canConnect = WorkspaceProtocol.IsSsh(spec), hasCommand = command.Length > 0
            });
        }
        SupportReport.Note("list", "loaded", count: profiles.Count);
        Send(new { type = "profiles", profiles, select, unreadable = names.Length - profiles.Count,
            merged = _merged, maximized = WindowState == FormWindowState.Maximized,
            version = typeof(MainForm).Assembly.GetName().Version?.ToString(),
            settings = ViewSettings(), language = I18n.Lang, labels = I18n.WorkspaceLabels() });
    }

    private object ViewSettings() => new {
        theme = _config.Theme, fontSize = _config.FontSize,
        cursorStyle = _config.CursorStyle, cursorBlink = _config.CursorBlink
    };

    private void SaveSettings(JsonElement root)
    {
        try
        {
            var next = new AppConfig {
                Lang = root.GetProperty("language").GetString() ?? "",
                Theme = root.GetProperty("theme").GetString() ?? "",
                FontSize = root.GetProperty("fontSize").GetInt32(),
                CursorStyle = root.GetProperty("cursorStyle").GetString() ?? "",
                CursorBlink = root.GetProperty("cursorBlink").GetBoolean()
            };
            ConfigStore.Save(next);
            _config = next;
        }
        catch (Exception ex)
        {
            SupportReport.Note("settings", "failed", error: ex);
            Send(new { type = "settingsFailed" });
            return;
        }
        SupportReport.Note("settings", "saved");
        if (_config.Lang != I18n.Lang) I18n.Load(_config.Lang);
        Send(new { type = "settingsSaved", settings = ViewSettings(),
            language = I18n.Lang, labels = I18n.WorkspaceLabels() });
    }

    private void Receive(string message)
    {
        if (_quitting) return;
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            string TextOf(string key) => root.TryGetProperty(key, out var prop) ? prop.GetString() ?? "" : "";
            int Number(string key) => root.TryGetProperty(key, out var prop) && prop.TryGetInt32(out int n) ? n : 0;
            string type = TextOf("type"), id = TextOf("id"), name = TextOf("name");
            if (type == "ready" && !_ready)
            {
                _loading.Stop();
                _ready = true;
                EnableTabFrame();
                RefreshProfiles(_connect ?? _edit);
                if (_openNew) Edit(null);
                else if (_connect != null || _edit != null)
                {
                    var p = GetProfile(_connect ?? _edit!);
                    if (p is null) Notify("missing");
                    else if (_connect != null) Connect(p);
                    else Edit(p);
                }
                return;
            }
            if (!_ready) return;
            switch (type)
            {
                case "window":
                    if (_merged && FormBorderStyle != FormBorderStyle.None)
                    {
                        switch (TextOf("action"))
                        {
                            case "minimize": WindowState = FormWindowState.Minimized; break;
                            case "maximize": WindowState = WindowState == FormWindowState.Maximized
                                ? FormWindowState.Normal : FormWindowState.Maximized; break;
                            case "close": Close(); break;
                        }
                    }
                    return;
                case "fullscreen":
                    SetFullScreen(root.GetProperty("enabled").GetBoolean());
                    return;
                case "add": Edit(null); return;
                case "import": Import(); return;
                case "diagnostics": CopyDiagnostics(id); return;
                case "refresh": RefreshProfiles(); Notify("refreshed"); return;
                case "saveSettings": SaveSettings(root); return;
                case "logs": case "folder":
                    string dir = type == "logs" ? Log.Dir : AppContext.BaseDirectory;
                    Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
                    return;
                case "copy":
                    string text = TextOf("data");
                    if (text.Length is > 0 and <= 65536) { Clipboard.SetText(text); Notify("copied"); }
                    else Notify("selectText");
                    return;
                case "cancelRetry":
                    if (_sessions.TryGetValue(id, out var retry)) retry.CancelRetry();
                    return;
                case "close":
                    if (_sessions.TryGetValue(id, out var tab))
                    {
                        if (!tab.Retrying && !Confirm(I18n.T("ui.closeOne", tab.Name))) return;
                        if (_sessions.Remove(id)) tab.Stop();
                    }
                    Send(new { type = "closed", id });
                    return;
                case "input": case "resize": case "ack": case "paste":
                    if (!_sessions.TryGetValue(id, out var session)) return;
                    if (type == "ack") session.Acknowledge();
                    else if (type == "resize")
                    {
                        int cols = Number("cols"), rows = Number("rows");
                        if (WorkspaceProtocol.ValidSize(cols, rows))
                            session.Resize(cols, rows);
                    }
                    else if (session.Retrying || Number("generation") != session.Generation) return;
                    else if (type == "paste")
                    {
                        int generation = session.Generation;
                        string paste = Clipboard.GetText();
                        if (paste.Length == 0) return;
                        if (Encoding.UTF8.GetByteCount(paste) > WorkspaceProtocol.MaxInput - 16)
                        { Notify("tooLarge"); return; }
                        if (paste.Any(char.IsControl) && !Confirm(I18n.T("ui.pasteConfirm", session.Name))) return;
                        if (_sessions.ContainsKey(id) && session.Generation == generation && !session.Retrying)
                            Send(new { type = "paste", id, data = paste, generation });
                    }
                    else
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(TextOf("data"));
                        if (bytes.Length is > 0 and <= WorkspaceProtocol.MaxInput)
                            session.Enqueue(WorkspaceProtocol.Input(bytes));
                        else Notify("tooLarge");
                    }
                    return;
                case "edit": case "delete": case "code": case "connect":
                    if (type == "connect") SupportReport.Note("connect", "request");
                    if (GetProfile(name) is not { } p) { RefreshProfiles(); Notify("missing"); return; }
                    if (type == "connect") Connect(p, TextOf("anchor"), TextOf("placement"));
                    else if (type == "edit") Edit(p);
                    else if (type == "code")
                    {
                        if (!p.HasAuthenticator) { Notify("noAuthenticator"); return; }
                        Clipboard.SetText(Totp.TotpAt(p.Key, DateTimeOffset.UtcNow, p.Digits, p.Period, p.Algorithm));
                        Notify("codeCopied");
                    }
                    else if (Confirm(I18n.T("gui.confirmDelete", name)))
                    {
                        ProfileStore.Delete(name);
                        SupportReport.Note("delete", "removed");
                        RefreshProfiles();
                        Notify("removed");
                    }
                    return;
            }
        }
        catch (Exception ex)
        {
            SupportReport.Note("app", "failure", error: ex);
            Log.Error("gui", "action failed: " + Diag.ErrorSummary(ex));
            MessageBox.Show(this, I18n.T("ui.actionFailed", Diag.ErrorSummary(ex)), Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Connect(Profile p, string anchor = "", string placement = "")
    {
        if (!WorkspaceProtocol.IsSsh(SshCommandLine.TryParse(p.BuildDefaultCommand())))
        { SupportReport.Note("connect", "refused", "unsupported"); Notify("unsupported"); return; }
        if (p.DesktopTmuxSession != null && _sessions.Values.Any(tab =>
            tab.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
        { SupportReport.Note("connect", "refused", "workspaceBusy"); Notify("workspaceBusy"); return; }
        var tab = new TabSession(p.Name, AppContext.BaseDirectory, Send, id => _sessions.Remove(id));
        SupportReport.Note("connect", "accepted", settings: p, session: tab.Id);
        _sessions.Add(tab.Id, tab);
        // Echo the placement with its own result. Several opens may be in flight at once.
        if (!Diag.IsValidSessionId(anchor) || placement is not ("x" or "y" or "replace"))
            anchor = placement = "";
        Send(new { type = "open", id = tab.Id, name = p.Name, anchor, placement });
        _ = tab.RunAsync(100, 30);
    }

    private void Import()
    {
        int op = SupportReport.Begin("import");
        using var dialog = new OpenFileDialog { Title = I18n.T("gui.chooseImport"), Multiselect = true,
            Filter = I18n.T("ui.profileFiles") + " (*.bin)|*.bin", RestoreDirectory = true };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        { SupportReport.Note("import", "cancelled", op: op); return; }
        var files = dialog.FileNames;
        SupportReport.Note("import", "selected", op: op, count: files.Length);
        var results = new List<(string File, ImportStatus Status)>();
        string? selected = null;
        bool failed = false;
        foreach (var file in files)
        {
            int index = results.Count + 1;
            long start = Environment.TickCount64;
            ImportStatus status;
            try
            {
                string? directory = Path.GetDirectoryName(file);
                var sameFolder = string.Equals(directory, Path.GetFullPath(ProfileStore.ProfilesDir),
                    StringComparison.OrdinalIgnoreCase);
                string kind = string.Equals(Path.GetFileName(directory), "profiles", StringComparison.OrdinalIgnoreCase)
                    ? string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "data", StringComparison.OrdinalIgnoreCase)
                        ? "data-profiles" : "profiles-folder"
                    : "other-folder";
                SupportReport.Note("import", "prepare", kind, op, index, sameFolder: sameFolder);
                status = ProfileStore.TryImport(file, op, index);
            }
            catch (Exception ex)
            {
                SupportReport.Note("import", "unexpected", op: op, item: index, error: ex);
                Log.Warn("gui", "unexpected import error: " + Diag.ErrorSummary(ex));
                status = ImportStatus.Unexpected;
            }
            SupportReport.Note("import", "result", status.ToString(), op, index,
                duration: Environment.TickCount64 - start);
            results.Add((Path.GetFileName(file), status));
            Log.Info("gui", $"import item={results.Count}/{files.Length} status={status}");
            if (status is ImportStatus.Imported or ImportStatus.Recovered)
                selected = Path.GetFileNameWithoutExtension(file);
            else if (status == ImportStatus.AlreadyHere)
                selected ??= Path.GetFileNameWithoutExtension(file);
            else failed = true;
        }
        RefreshProfiles(selected);
        SupportReport.Note("import", "complete", failed ? "failed" : "passed", op, count: files.Length);
        var groups = results.GroupBy(r => r.Status).Select(group =>
        {
            var names = string.Join(", ", group.Take(4).Select(r => r.File));
            if (group.Count() > 4) names += " …";
            return I18n.T("gui.import." + group.Key, group.Count()) + Environment.NewLine + names;
        });
        var summary = string.Join(Environment.NewLine + Environment.NewLine, groups);
        if (failed) summary += Environment.NewLine + Environment.NewLine + I18n.T("gui.importHelp");
        MessageBox.Show(this, summary,
            I18n.T("ui.import"), MessageBoxButtons.OK, failed ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    private void Edit(Profile? current)
    {
        int op = SupportReport.Begin(current == null ? "add" : "edit");
        using var dialog = new ProfileDialog(current, op);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Result is not { } result)
        { SupportReport.Note("save", "cancelled", op: op); return; }
        bool changed = !string.Equals(result.Name, current?.Name, StringComparison.OrdinalIgnoreCase);
        if (changed && ProfileStore.Exists(result.Name) && !Confirm(I18n.T("gui.confirmOverwrite", result.Name)))
        { SupportReport.Note("save", "declined", "conflict", op); return; }
        SupportReport.Note("save", "write", op: op, settings: result);
        try { ProfileStore.Save(result); }
        catch (Exception ex)
        {
            SupportReport.Note("save", "failed", op: op, error: ex);
            throw;
        }
        SupportReport.Note("save", "saved", op: op);
        if (current is not null)
        {
            if (changed) ProfileStore.Delete(current.Name);
            MaybeSyncSharedKey(current, result);
        }
        RefreshProfiles(result.Name);
        Notify("saved");
    }

    private void MaybeSyncSharedKey(Profile oldProfile, Profile newProfile)
    {
        if (string.Equals(oldProfile.Secret, newProfile.Secret, StringComparison.Ordinal)) return;
        if (!oldProfile.HasAuthenticator || !newProfile.HasAuthenticator) return;

        var others = ProfileStore.LoadAll()
            .Where(p => !string.Equals(p.Name, newProfile.Name, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(p.Name, oldProfile.Name, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.Secret, oldProfile.Secret, StringComparison.Ordinal))
            .ToList();
        if (others.Count == 0) return;

        var names = string.Join(", ", others.Select(p => p.Name));
        var ans = MessageBox.Show(this, I18n.T("gui.confirmSyncKey", names), I18n.T("gui.title"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (ans != DialogResult.Yes) return;

        foreach (var p in others)
        {
            p.Uri = newProfile.Uri;
            p.Issuer = newProfile.Issuer;
            p.Account = newProfile.Account;
            p.Secret = newProfile.Secret;
            p.Digits = newProfile.Digits;
            p.Period = newProfile.Period;
            p.Algorithm = newProfile.Algorithm;
            ProfileStore.Save(p);
        }

    }
}
