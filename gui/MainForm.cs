using System.Diagnostics;
using System.Text;
using System.Windows.Forms;

namespace Wtop.Gui;

/// <summary>
/// 主窗口：档案列表 + 当前验证码 + 连接按钮 + 语言开关。
/// 真正的 ssh 会话由 Windows Terminal 新标签页里的 wtop.exe 负责，
/// 本窗口只做管理和启动，不自己抢控制台。
/// </summary>
internal sealed class MainForm : Form
{
    private readonly bool _openNew;
    private readonly string? _connectName;
    private readonly string? _editName;

    private readonly ListView _list;
    private readonly Button _btnNew;
    private readonly Button _btnEdit;
    private readonly Button _btnDelete;
    private readonly Button _btnCopy;
    private readonly Button _btnConnect;
    private readonly Button _btnFolder;
    private readonly Button _btnLogs;
    private readonly ComboBox _langCombo;
    private readonly Label _lblLang;
    private readonly Label _lblManualOnly;
    private readonly StatusStrip _status;
    private readonly ToolStripStatusLabel _statusMsg;
    private readonly ToolStripStatusLabel _statusCode;
    private readonly System.Windows.Forms.Timer _timer;

    private List<Profile> _profiles = new();
    private bool _loading;

    public MainForm(bool openNew, string? connectName, string? editName = null)
    {
        _openNew = openNew;
        _connectName = connectName;
        _editName = editName;

        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(880, 540);
        MinimumSize = new Size(720, 400);
        StartPosition = FormStartPosition.CenterScreen;

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = false,
            HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle,
            Margin = new Padding(0),
        };
        _list.Columns.Add("", 150);
        _list.Columns.Add("", 230);
        _list.Columns.Add("", 260);
        _list.Columns.Add("", 90);
        _list.SelectedIndexChanged += (_, _) => UpdateCode();
        _list.DoubleClick += (_, _) => ConnectSelected();

        var top = new Panel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(10, 8, 10, 6) };

        var left = new FlowLayoutPanel
        {
            Dock = DockStyle.Left,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0),
        };
        _lblLang = new Label { AutoSize = true, Margin = new Padding(0, 7, 6, 0) };
        _langCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 110,
            Margin = new Padding(0, 3, 0, 0),
        };
        _langCombo.Items.AddRange(new object[] { "中文", "English" });
        _langCombo.SelectedIndexChanged += (_, _) => OnLanguageChanged();
        left.Controls.Add(_lblLang);
        left.Controls.Add(_langCombo);

        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = new Padding(0),
        };
        _btnConnect = MakeButton(ConnectSelected);
        _btnCopy = MakeButton(CopyCode);
        _btnDelete = MakeButton(DeleteSelected);
        _btnEdit = MakeButton(EditSelected);
        _btnNew = MakeButton(NewProfile);
        _btnFolder = MakeButton(OpenInstallFolder);
        _btnLogs = MakeButton(OpenLogsFolder);
        // RightToLeft 流式布局：先加的靠右，视觉顺序是 打开所在文件夹/日志/新建/编辑/删除/复制/连接
        right.Controls.AddRange(new Control[] { _btnConnect, _btnCopy, _btnDelete, _btnEdit, _btnNew, _btnFolder, _btnLogs });

        top.Controls.Add(right);
        top.Controls.Add(left);

        _status = new StatusStrip { SizingGrip = false };
        _statusMsg = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        _statusCode = new ToolStripStatusLabel { TextAlign = ContentAlignment.MiddleRight };
        _status.Items.Add(_statusMsg);
        _status.Items.Add(_statusCode);

        // R4：用户选择连接之前就说明——当前版本断开后只能手动重试（自动重连暂停；自动填写不受影响）。
        _lblManualOnly = new Label
        {
            Dock = DockStyle.Bottom,
            Height = 26,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(12, 0, 0, 0),
            AutoEllipsis = true,
        };

        Controls.Add(_list);
        Controls.Add(top);
        Controls.Add(_lblManualOnly);
        Controls.Add(_status);

        _timer = new System.Windows.Forms.Timer { Interval = 1000 };
        _timer.Tick += (_, _) => UpdateCode();

        Load += (_, _) =>
        {
            ApplyTexts();
            RefreshProfiles();
            Log.Info("gui", $"manager start: profiles={_list.Items.Count}");
            _timer.Start();
            BeginInvoke(new Action(() =>
            {
                if (_openNew) NewProfile();
                else if (_connectName is { Length: > 0 }) ConnectByName(_connectName);
                else if (_editName is { Length: > 0 }) EditByName(_editName);
            }));
        };
        FormClosed += (_, _) =>
        {
            _timer.Stop();
            Log.Info("gui", "manager closed");
        };
    }

    private Button MakeButton(Action onClick)
    {
        var b = new Button
        {
            AutoSize = true,
            Height = 30,
            Margin = new Padding(6, 2, 0, 0),
            Padding = new Padding(8, 2, 8, 2),
            UseVisualStyleBackColor = true,
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    // ---------- 文案 ----------

    private void ApplyTexts()
    {
        _loading = true;
        try
        {
            Text = I18n.T("gui.title");
            _lblLang.Text = I18n.T("gui.lang");
            _langCombo.SelectedIndex = I18n.Lang == "en" ? 1 : 0;

            _btnNew.Text = I18n.T("gui.new");
            _btnEdit.Text = I18n.T("gui.edit");
            _btnDelete.Text = I18n.T("gui.delete");
            _btnCopy.Text = I18n.T("gui.copyCode");
            _btnConnect.Text = I18n.T("gui.connect");
            _btnFolder.Text = I18n.T("gui.openFolder");
            _btnLogs.Text = I18n.T("gui.openLogs");
            _lblManualOnly.Text = I18n.T("gui.manualOnlyNote");

            _list.Columns[0].Text = I18n.T("gui.col.name");
            _list.Columns[1].Text = I18n.T("gui.col.account");
            _list.Columns[2].Text = I18n.T("gui.col.command");
            _list.Columns[3].Text = I18n.T("gui.col.password");
        }
        finally
        {
            _loading = false;
        }
        RefreshProfiles(SelectedProfile?.Name);
    }

    private void OnLanguageChanged()
    {
        if (_loading) return;
        var lang = _langCombo.SelectedIndex == 1 ? "en" : "zh";
        var cfg = ConfigStore.Load();
        cfg.Lang = lang;
        ConfigStore.Save(cfg);
        I18n.Load(lang);
        ApplyTexts();
    }

    // ---------- 列表 ----------

    private Profile? SelectedProfile =>
        _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as Profile : null;

    private void RefreshProfiles(string? selectName = null)
    {
        _profiles = ProfileStore.LoadAll().ToList();

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var p in _profiles)
        {
            var item = new ListViewItem(p.Name);
            item.SubItems.Add(string.IsNullOrEmpty(p.Issuer) ? p.Account : $"{p.Issuer}:{p.Account}");
            item.SubItems.Add(p.BuildDefaultCommand());
            item.SubItems.Add(string.IsNullOrEmpty(p.Password) ? I18n.T("gui.col.passwordNo") : I18n.T("gui.col.passwordYes"));
            item.Tag = p;
            _list.Items.Add(item);
        }
        _list.EndUpdate();

        var index = selectName is null ? -1 : _profiles.FindIndex(p => string.Equals(p.Name, selectName, StringComparison.OrdinalIgnoreCase));
        if (index < 0 && _list.Items.Count > 0) index = 0;
        if (index >= 0 && index < _list.Items.Count)
        {
            _list.Items[index].Selected = true;
            _list.Items[index].Focused = true;
        }

        _statusMsg.Text = _profiles.Count == 0 ? I18n.T("gui.empty") : "";
        UpdateCode();
    }

    private void UpdateCode()
    {
        var p = SelectedProfile;
        if (p is null)
        {
            _statusCode.Text = I18n.T("gui.noSelection");
            return;
        }

        try
        {
            var code = Totp.TotpAt(p.Key, DateTimeOffset.UtcNow, p.Digits, p.Period, p.Algorithm);
            _statusCode.Text = I18n.T("gui.code", code, Totp.SecondsRemaining(p.Period));
        }
        catch
        {
            _statusCode.Text = "";
        }
    }

    // ---------- 动作 ----------

    private void NewProfile()
    {
        using var dlg = new ProfileDialog(null);
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result is null) return;

        if (ProfileStore.Exists(dlg.Result.Name))
        {
            var ans = MessageBox.Show(this, I18n.T("gui.confirmOverwrite", dlg.Result.Name), I18n.T("gui.title"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans != DialogResult.Yes) return;
        }

        if (!TrySaveProfile(dlg.Result)) return;
        RefreshProfiles(dlg.Result.Name);
        _statusMsg.Text = I18n.T("gui.saved", dlg.Result.Name);
    }

    /// <summary>保存档案；失败时写日志并弹窗（绝不静默失败——之前“点保存没反应/没生效”就是被吞掉了）。</summary>
    private bool TrySaveProfile(Profile profile)
    {
        try
        {
            ProfileStore.Save(profile);
            GuiLog($"saved: {profile.Name}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("gui", $"save failed: {Diag.ErrorSummary(ex)}");
            MessageBox.Show(this, I18n.T("gui.err.saveFailed", Diag.ErrorSummary(ex)), I18n.T("gui.errorTitle"),
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private void EditSelected()
    {
        var current = SelectedProfile;
        GuiLog($"edit requested: profile={(current?.Name ?? "<null>")}");
        if (current is null) return;

        using var dlg = new ProfileDialog(current);
        var dr = dlg.ShowDialog(this);
        GuiLog($"edit dialog closed: result={dr} name={dlg.Result?.Name ?? "<null>"}");
        if (dr != DialogResult.OK || dlg.Result is null) return;

        var result = dlg.Result;
        if (!string.Equals(result.Name, current.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (ProfileStore.Exists(result.Name))
            {
                var ans = MessageBox.Show(this, I18n.T("gui.confirmOverwrite", result.Name), I18n.T("gui.title"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (ans != DialogResult.Yes) return;
            }
            if (!TrySaveProfile(result)) return;
            try { ProfileStore.Delete(current.Name); } catch (Exception ex) { Log.Error("gui", $"delete old failed: {Diag.ErrorSummary(ex)}"); }
        }
        else
        {
            if (!TrySaveProfile(result)) return;
        }

        RefreshProfiles(result.Name);
        _statusMsg.Text = I18n.T("gui.saved", result.Name);
        MaybeSyncSharedKey(current, result);
    }

    /// <summary>管理器的动作日志：写 logs\gui.log。</summary>
    private static void GuiLog(string message) => Log.Info("gui", message);

    /// <summary>
    /// 换了新密钥后，顺手问一下要不要把用同一套旧密钥的其它档案也改掉
    /// （比如 cern 和 sysu01 共用同一套 CERN 种子：只改一个的话另一个登录还是会失败）。
    /// 只同步密钥相关字段（Uri/Issuer/Account/Secret/Digits/Period/Algorithm），命令、密码、匹配词等保持不动。
    /// </summary>
    private void MaybeSyncSharedKey(Profile oldProfile, Profile newProfile)
    {
        if (string.Equals(oldProfile.Secret, newProfile.Secret, StringComparison.Ordinal)) return;
        if (string.IsNullOrEmpty(oldProfile.Secret)) return;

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

        RefreshProfiles(newProfile.Name);
        _statusMsg.Text = I18n.T("gui.synced", names);
    }

    private void DeleteSelected()
    {
        var p = SelectedProfile;
        if (p is null) return;

        var ans = MessageBox.Show(this, I18n.T("gui.confirmDelete", p.Name), I18n.T("gui.delete"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (ans != DialogResult.Yes) return;

        ProfileStore.Delete(p.Name);
        RefreshProfiles();
        _statusMsg.Text = I18n.T("gui.deleted", p.Name);
    }

    private void CopyCode()
    {
        var p = SelectedProfile;
        if (p is null) return;

        try
        {
            var code = Totp.TotpAt(p.Key, DateTimeOffset.UtcNow, p.Digits, p.Period, p.Algorithm);
            Clipboard.SetText(code);
            _statusMsg.Text = I18n.T("gui.copied", code);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, I18n.T("gui.err.copyFailed", Diag.ErrorSummary(ex)), I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ConnectByName(string name)
    {
        ConnectLog($"connectByName: items={_list.Items.Count}");
        for (int i = 0; i < _list.Items.Count; i++)
        {
            if (_list.Items[i].Tag is Profile p && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                _list.Items[i].Selected = true;
                _list.Items[i].Focused = true;
                ConnectSelected();
                return;
            }
        }
        ConnectLog("connectByName: profile not found");
    }

    private void OpenInstallFolder()
    {
        try
        {
            var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
            _statusMsg.Text = I18n.T("gui.openedFolder", dir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, I18n.T("gui.err.openInstallFailed", Diag.ErrorSummary(ex)), I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenLogsFolder()
    {
        try
        {
            var dir = Log.Dir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
            _statusMsg.Text = I18n.T("gui.openedLogs", dir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, I18n.T("gui.err.openLogsFailed", Diag.ErrorSummary(ex)), I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void EditByName(string name)
    {
        for (int i = 0; i < _list.Items.Count; i++)
        {
            if (_list.Items[i].Tag is Profile p && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                _list.Items[i].Selected = true;
                _list.Items[i].Focused = true;
                EditSelected();
                return;
            }
        }
    }

    // 统一写 logs\gui.log（Log 内部吞掉一切异常，日志失败不影响连接）。
    private static void ConnectLog(string message) => Log.Info("gui", message);

    private void ConnectSelected()
    {
        var p = SelectedProfile;
        ConnectLog($"connect requested: selected={_list.SelectedItems.Count}");
        if (p is null) return;

        var command = p.BuildDefaultCommand();
        if (string.IsNullOrWhiteSpace(command))
        {
            MessageBox.Show(this, I18n.T("gui.warn.noCommand", p.Name), I18n.T("gui.title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var wtop = Path.Combine(AppContext.BaseDirectory, "wtop.exe");
        if (!File.Exists(wtop))
        {
            // R3：GUI 发起但启动程序失败 → 明确结束原因（同一用户动作一条逻辑请求）。
            var failSid = Diag.NewSessionId();
            Diag.Event(failSid, 0, DiagEvent.Requested, new DiagFields { Target = p.Name, Source = "gui", Phase = "initiated", CommandKind = "unknown", Mode = "conpty", Route = "unknown", Trusted = false });
            Diag.Event(failSid, 0, DiagEvent.SessionEnded, new DiagFields { Action = "stop", Reason = "gui-start-failed", Source = "gui" });
            try { Diag.Flush(500); } catch { }
            MessageBox.Show(this, I18n.T("gui.warn.noWtop", wtop), I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 一次用户连接 = 一个 sessionId：GUI 生成并写 Requested，然后随 --session-id 传给 wtop.exe，
        // 同一 sessionId 串起 GUI / CLI / 子进程的诊断事件（docs/01）。
        var sid = Diag.NewSessionId();
        // R3：GUI 记录“发起”（source=gui/phase=initiated）；CLI 收到同一 session 时记录“接收”（received）。
        Diag.Event(sid, 0, DiagEvent.Requested, new DiagFields { Target = p.Name, Source = "gui", Phase = "initiated", CommandKind = "unknown", Mode = "conpty", Route = "unknown", Trusted = false });
        ConnectLog($"session={sid} connect");

        var title = $"wtop - {p.Name}";
        try
        {
            // 在 Windows Terminal 里跑：那里有真实控制台，代理才能正常工作。
            // 几个踩过的坑：
            //   · wt 的参数形式：可执行文件单独一个带引号的参数、参数放在引号外；
            //     整个 "exe 参数..." 塞进一个引号里，WT 会把整串当可执行文件路径，报 0x80070002。
            //   · 用默认的 new-tab（加到最近的 WT 窗口）。别加 -w -1：本机上从 GUI 进程调
            //     `wt -w -1` 会挂住不出窗口。若原窗口最小化/在屏幕外，下面 BringToFront 会处理。
            var wtArgs = $"new-tab --title {Quote(title)} {Quote(wtop)} --session-id {sid} ssh {p.Name}";
            ConnectLog("starting terminal tab");
            // 先把已有 WT 窗口从最小化/屏幕外找回来，保证新标签一出来就在眼前。
            WindowFocus.RestoreExisting();
            Process.Start(new ProcessStartInfo("wt.exe", wtArgs) { UseShellExecute = true });
            ConnectLog("wt started");
            _statusMsg.Text = I18n.T("gui.connected", p.Name);

            // 等新标签的窗口出现后把它拉回屏幕内并置前（解决「窗口最小化/跑到屏幕外，标签开了却看不见」）。
            _ = Task.Run(() => WindowFocus.BringToFront(title));
        }
        catch (Exception ex)
        {
            ConnectLog($"wt failed: {Diag.ErrorSummary(ex)} -> fallback direct wtop");
            // 没装 Windows Terminal（或不在 PATH）：直接起一个控制台窗口。
            try
            {
                Process.Start(new ProcessStartInfo(wtop, $"--session-id {sid} ssh {p.Name}") { UseShellExecute = false });
                ConnectLog("direct wtop started");
                _statusMsg.Text = I18n.T("gui.connected", p.Name);
            }
            catch (Exception ex2)
            {
                ConnectLog($"direct wtop failed: {Diag.ErrorSummary(ex2)}");
                Diag.Event(sid, 0, DiagEvent.SessionEnded, new DiagFields { Action = "stop", Reason = "gui-start-failed", Source = "gui" });
                try { Diag.Flush(500); } catch { }
                MessageBox.Show(this, I18n.T("gui.connectFailed", Diag.ErrorSummary(ex2)), I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    private static string Quote(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
}
