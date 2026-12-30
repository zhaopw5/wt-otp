using System.Windows.Forms;

namespace Wtop.Gui;

/// <summary>新建/编辑档案的对话框。所有文案走 I18n，不硬编码。</summary>
internal sealed class ProfileDialog : Form
{
    private readonly Profile? _existing;
    private readonly int _operation;

    public Profile? Result { get; private set; }

    private readonly TextBox _txtName = new();
    private readonly TextBox _txtUri = new();
    private readonly TextBox _txtIssuer = new();
    private readonly TextBox _txtAccount = new();
    private readonly TextBox _txtSecret = new();
    private readonly TextBox _txtCommand = new();
    private readonly TextBox _txtPassword = new();
    private readonly TextBox _txtPatterns = new();
    private readonly TextBox _txtPwPatterns = new();
    private readonly NumericUpDown _numDigits = new();
    private readonly NumericUpDown _numPeriod = new();
    private readonly ComboBox _cmbAlgo = new();
    private readonly CheckBox _chkClear = new();

    private readonly Label _lblName = new();
    private readonly Label _lblUri = new();
    private readonly Label _lblIssuer = new();
    private readonly Label _lblAccount = new();
    private readonly Label _lblSecret = new();
    private readonly Label _lblDigits = new();
    private readonly Label _lblPeriod = new();
    private readonly Label _lblAlgorithm = new();
    private readonly Label _lblCommand = new();
    private readonly Label _lblPassword = new();
    private readonly CheckBox _authenticator = new() { AutoSize = true };
    private readonly CheckBox _advanced = new();
    private readonly CheckBox _keepAlive = new() { AutoSize = true };
    private readonly CheckBox _reconnect = new() { AutoSize = true };
    private readonly TextBox _tmux = new();
    private readonly Label _lblPatterns = new();
    private readonly Label _lblPwPatterns = new();
    private readonly Label _lblCode = new();
    private readonly Label _lblCodeCaption = new();
    private readonly System.Windows.Forms.Timer _codeTimer = new();
    private readonly Button _btnSave = new();
    private readonly Button _btnCancel = new();

    public ProfileDialog(Profile? existing, int operation)
    {
        _existing = existing;
        _operation = operation;

        Font = new Font("Segoe UI", 9.5f);
        Text = existing is null ? I18n.T("gui.dlg.new") : I18n.T("gui.dlg.edit");
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.White;
        MinimumSize = new Size(580, 380);
        ClientSize = new Size(716, Math.Min(existing?.HasAuthenticator == true ? 544 : 315, Screen.FromControl(this).WorkingArea.Height - 90));
        _btnSave.BackColor = Color.FromArgb(26, 99, 94);
        _btnSave.ForeColor = Color.White;
        _btnSave.FlatStyle = FlatStyle.Flat;
        _btnSave.FlatAppearance.BorderSize = 0;
        AutoScaleMode = AutoScaleMode.Font;

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Padding = new Padding(16, 12, 16, 8),
            AutoScroll = true,
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        int row = 0;
        void AddRow(Label label, Control control)
        {
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            label.AutoSize = true;
            label.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            label.Margin = new Padding(0, 7, 8, 0);
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(0, 4, 0, 4);
            table.Controls.Add(label, 0, row);
            table.Controls.Add(control, 1, row);
            row++;
        }

        _txtName.MaxLength = 64;
        _txtName.Dock = DockStyle.Fill;
        AddRow(_lblName, _txtName);
        _txtCommand.PlaceholderText = "ssh user@host";
        AddRow(_lblCommand, _txtCommand);
        _txtPassword.PlaceholderText = I18n.T("ui.optional");
        _txtPassword.UseSystemPasswordChar = true;
        AddRow(_lblPassword, _txtPassword);

        _chkClear.AutoSize = true;
        _chkClear.Visible = false; // Only offer removal when a password is stored.
        _chkClear.Margin = new Padding(0, 0, 0, 4);
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(_chkClear, 1, row);
        row++;

        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _authenticator.Text = I18n.T("gui.dlg.enableAuthenticator");
        _authenticator.Checked = existing?.HasAuthenticator == true;
        _authenticator.Margin = new Padding(0, 10, 0, 6);
        table.Controls.Add(_authenticator, 1, row++);
        int firstCodeRow = row;
        _txtSecret.UseSystemPasswordChar = true;
        _txtUri.UseSystemPasswordChar = true;

        _txtUri.PlaceholderText = "otpauth://totp/...";
        _txtUri.TextChanged += (_, _) => TryFillFromUri();
        AddRow(_lblUri, _txtUri);

        AddRow(_lblIssuer, _txtIssuer);
        AddRow(_lblAccount, _txtAccount);
        _txtSecret.PlaceholderText = "Base32";
        AddRow(_lblSecret, _txtSecret);

        _lblCode.ForeColor = Color.FromArgb(18, 109, 98);
        _lblCode.Font = new Font(Font, FontStyle.Bold);
        _lblCode.AutoSize = true;
        AddRow(_lblCodeCaption, _lblCode);

        int afterCodeRow = row;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _advanced.AutoSize = true;
        _advanced.Margin = new Padding(0, 14, 0, 8);
        _advanced.ForeColor = _lblCode.ForeColor;
        table.Controls.Add(_advanced, 1, row++);
        int firstAdvancedRow = row;

        AddRow(new Label { Text = I18n.T("gui.dlg.connection") }, _keepAlive);
        _reconnect.Text = I18n.T("gui.dlg.reconnectCheck");
        AddRow(new Label { Text = I18n.T("gui.dlg.reconnect") }, _reconnect);
        _tmux.PlaceholderText = I18n.T("gui.dlg.tmuxHint");
        AddRow(new Label { Text = I18n.T("gui.dlg.tmux") }, _tmux);
        _txtCommand.TextChanged += (_, _) => UpdateKeepAlive();
        UpdateKeepAlive();

        int firstAdvancedCodeRow = row;
        _numDigits.Minimum = 4;
        _numDigits.Maximum = 10;
        _numDigits.Value = 6;
        _numDigits.Width = 70;
        AddRow(_lblDigits, _numDigits);

        _numPeriod.Minimum = 1;
        _numPeriod.Maximum = 300;
        _numPeriod.Value = 30;
        _numPeriod.Width = 70;
        AddRow(_lblPeriod, _numPeriod);

        _cmbAlgo.DropDownStyle = ComboBoxStyle.DropDownList;
        _cmbAlgo.Items.AddRange(new object[] { "SHA1", "SHA256", "SHA512" });
        _cmbAlgo.SelectedIndex = 0;
        _cmbAlgo.Width = 120;
        AddRow(_lblAlgorithm, _cmbAlgo);

        // 实时算码预览：改完密钥/链接就能一眼核对是不是和 Aegis 上的一致，不用先保存再试登录。
        _txtPatterns.PlaceholderText = "verification code|passcode";
        AddRow(_lblPatterns, _txtPatterns);
        int afterAdvancedCodeRow = row;
        _txtPwPatterns.PlaceholderText = "password:|password for";
        AddRow(_lblPwPatterns, _txtPwPatterns);

        void UpdateFields()
        {
            table.SuspendLayout();
            foreach (Control field in table.Controls)
            {
                int index = table.GetRow(field);
                if (index >= firstCodeRow && index < afterCodeRow)
                    field.Visible = _authenticator.Checked;
                if (index >= firstAdvancedRow)
                    field.Visible = _advanced.Checked &&
                        (index < firstAdvancedCodeRow || index >= afterAdvancedCodeRow || _authenticator.Checked);
            }
            table.ResumeLayout(true);
            _codeTimer.Enabled = _authenticator.Checked;
            if (_authenticator.Checked) UpdateCodePreview();
            int preferred = (_authenticator.Checked, _advanced.Checked) switch
            {
                (true, true) => 760, (true, false) => 544, (false, true) => 510, _ => 315
            };
            int height = Math.Min(preferred, Screen.FromControl(this).WorkingArea.Height - 90);
            if (height > ClientSize.Height) ClientSize = new Size(ClientSize.Width, height);
        }
        _authenticator.CheckedChanged += (_, _) =>
        {
            UpdateFields();
            if (_authenticator.Checked) _txtUri.Focus();
        };
        _advanced.CheckedChanged += (_, _) =>
        {
            UpdateFields();
            if (_advanced.Checked) table.ScrollControlIntoView(_txtPwPatterns);
        };

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 52,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(12, 10, 14, 8),
            WrapContents = false,
        };
        _btnCancel.AutoSize = true;
        _btnCancel.MinimumSize = new Size(88, 30);
        _btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        _btnSave.AutoSize = true;
        _btnSave.MinimumSize = new Size(88, 30);
        _btnSave.Click += (_, _) => OnSave();
        buttons.Controls.Add(_btnCancel);
        buttons.Controls.Add(_btnSave);

        Controls.Add(table);
        Controls.Add(buttons);

        AcceptButton = _btnSave;
        CancelButton = _btnCancel;

        // 字段 ↔ 链接 双向同步：改密钥/参数/签发者/账号，链接跟着重算；改链接，字段自动填。
        foreach (var tb in new[] { _txtSecret, _txtIssuer, _txtAccount })
            tb.TextChanged += (_, _) => RebuildUriFromFields();
        _numDigits.ValueChanged += (_, _) => RebuildUriFromFields();
        _numPeriod.ValueChanged += (_, _) => RebuildUriFromFields();
        _cmbAlgo.SelectedIndexChanged += (_, _) => RebuildUriFromFields();

        _codeTimer.Interval = 500;
        _codeTimer.Tick += (_, _) => UpdateCodePreview();
        FormClosed += (_, _) => _codeTimer.Dispose();

        if (existing is not null)
        {
            LoadExisting(existing);
            _keepAlive.Checked = _keepAlive.Enabled && existing.DesktopKeepAlive;
            _reconnect.Checked = existing.DesktopReconnect;
            _tmux.Text = existing.DesktopTmuxSession ?? "";
        }

        ApplyTexts();
        UpdateFields();
        Shown += (_, _) => _txtName.Focus();
    }

    private void UpdateKeepAlive()
    {
        var command = SshCommandLine.TryParse(_txtCommand.Text);
        _reconnect.Enabled = _tmux.Enabled = WorkspaceProtocol.IsSsh(command);
        _keepAlive.Enabled = WorkspaceProtocol.CanSetKeepAlive(command);
        _keepAlive.Text = I18n.T(!_keepAlive.Enabled && WorkspaceProtocol.IsSsh(command)
            ? "gui.dlg.keepAliveCommand" : "gui.dlg.keepAlive");
    }

    private void ApplyTexts()
    {
        Text = _existing is null ? I18n.T("gui.dlg.new") : I18n.T("gui.dlg.edit");
        _lblName.Text = I18n.T("gui.dlg.name");
        _lblUri.Text = I18n.T("gui.dlg.uri");
        _lblIssuer.Text = I18n.T("gui.dlg.issuer");
        _lblAccount.Text = I18n.T("gui.dlg.account");
        _lblSecret.Text = I18n.T("gui.dlg.secret");
        _lblDigits.Text = I18n.T("gui.dlg.digits");
        _lblPeriod.Text = I18n.T("gui.dlg.period");
        _lblAlgorithm.Text = I18n.T("gui.dlg.algorithm");
        _lblCommand.Text = I18n.T("gui.dlg.command");
        _lblPassword.Text = I18n.T("gui.dlg.password");
        _chkClear.Text = I18n.T("gui.dlg.clearPassword");
        _advanced.Text = I18n.T("gui.dlg.advanced");
        _lblCodeCaption.Text = I18n.T("gui.dlg.code");
        _lblPatterns.Text = I18n.T("gui.dlg.patterns");
        _lblPwPatterns.Text = I18n.T("gui.dlg.pwPatterns");
        _btnSave.Text = I18n.T("gui.dlg.save");
        _btnCancel.Text = I18n.T("gui.dlg.cancel");
    }

    private void LoadExisting(Profile p)
    {
        _filling = true;
        try
        {
            _txtName.Text = p.Name;
            _txtIssuer.Text = p.Issuer;
            _txtAccount.Text = p.Account;
            // 密钥不直接显示明文（防截图泄露）：只露首尾各 4 位，中间遮住。
            _effectiveSecret = p.Secret;
            _txtSecret.Text = Log.Mask(p.Secret);
            _numDigits.Value = Math.Clamp(p.Digits, (int)_numDigits.Minimum, (int)_numDigits.Maximum);
            _numPeriod.Value = Math.Clamp(p.Period, (int)_numPeriod.Minimum, (int)_numPeriod.Maximum);
            _cmbAlgo.SelectedIndex = p.Algorithm switch { "SHA256" => 1, "SHA512" => 2, _ => 0 };
            _txtCommand.Text = p.Command ?? p.BuildDefaultCommand();
            _txtPatterns.Text = string.Join("|", p.Patterns);
            _txtPwPatterns.Text = string.Join("|", p.PasswordPatterns);

            if (p.HasAuthenticator)
                _txtUri.Text = Log.MaskUri(OtpAuthUri.Build(p.Issuer, p.Account, p.Secret, p.Digits, p.Period, p.Algorithm));

            if (!string.IsNullOrEmpty(p.Password))
            {
                _chkClear.Visible = true;
                _txtPassword.PlaceholderText = I18n.T("gui.dlg.passwordSavedHint");
            }
            else
            {
                _chkClear.Visible = false;
            }
        }
        finally
        {
            _filling = false;
        }
        UpdateCodePreview();
    }

    private bool _filling;

    /// <summary>当前生效的密钥（脱敏显示时用它；用户直接把密钥栏改成明文时另算）。</summary>
    private string _effectiveSecret = "";

    /// <summary>当前真正生效的密钥：脱敏显示时取 _effectiveSecret；用户直接改了密钥栏就用栏里的明文。</summary>
    private string CurrentSecret()
    {
        var t = _txtSecret.Text.Trim();
        if (Log.HasMask(t))
            return _effectiveSecret.Length > 0 && t == Log.Mask(_effectiveSecret) ? _effectiveSecret : "";
        return t;
    }

    private void TryFillFromUri()
    {
        if (_filling) return;
        var text = _txtUri.Text.Trim();
        if (text.Length == 0) return;
        if (Log.HasMask(text)) return; // 脱敏展示中的链接（或改了一半的脱敏文本）不解析

        try
        {
            var u = OtpAuthUri.Parse(text);
            if (!OtpAuthUri.IsTotp(u))
            {
                // 只支持 TOTP：HOTP 等链接不自动填充（保存时也会明确拒绝，不会把它重建成 TOTP 链接）。
                Log.Warn("gui", "unsupported authenticator type");
                return;
            }
            _effectiveSecret = u.Secret;
            _filling = true;
            try
            {
                if (!string.IsNullOrEmpty(u.Issuer)) _txtIssuer.Text = u.Issuer;
                if (!string.IsNullOrEmpty(u.Account)) _txtAccount.Text = u.Account;
                _txtSecret.Text = Log.Mask(u.Secret);
                _numDigits.Value = Math.Clamp(u.Digits, (int)_numDigits.Minimum, (int)_numDigits.Maximum);
                _numPeriod.Value = Math.Clamp(u.Period, (int)_numPeriod.Minimum, (int)_numPeriod.Maximum);
                _cmbAlgo.SelectedIndex = u.Algorithm switch { "SHA256" => 1, "SHA512" => 2, _ => 0 };
                // 链接栏马上换成脱敏后的规范链接：刚粘贴的明文密钥不留在界面上。
                _txtUri.Text = Log.MaskUri(OtpAuthUri.Build(u.Issuer, u.Account, u.Secret, u.Digits, u.Period, u.Algorithm));
            }
            finally
            {
                _filling = false;
            }
        }
        catch
        {
            // 用户还在输入中间的半截 URI，解析失败先忽略；保存时会再校验并明确报错（不会悄悄沿用旧密钥）。
        }
        UpdateCodePreview();
    }

    /// <summary>改了密钥/参数/签发者/账号时，重算「双因子链接」栏，保证链接和实际生效值一致。</summary>
    private void RebuildUriFromFields()
    {
        if (_filling) return;
        var secret = CurrentSecret();
        if (secret.Length == 0) return;
        byte[] key;
        try { key = Totp.Base32Decode(secret); }
        catch { return; } // 密钥还没输完/不合法，先别动链接
        if (key.Length == 0) return;

        _filling = true;
        try
        {
            _txtUri.Text = Log.MaskUri(OtpAuthUri.Build(
                _txtIssuer.Text.Trim(), _txtAccount.Text.Trim(), secret,
                (int)_numDigits.Value, (int)_numPeriod.Value,
                _cmbAlgo.SelectedItem as string ?? Totp.DefaultAlgorithm));
        }
        finally
        {
            _filling = false;
        }
        UpdateCodePreview();
    }

    /// <summary>实时显示当前参数算出的 6 位验证码（和 Aegis 对照用）。</summary>
    private void UpdateCodePreview()
    {
        try
        {
            var secret = CurrentSecret();
            if (secret.Length == 0) { _lblCode.Text = "—"; return; }
            var key = Totp.Base32Decode(secret);
            if (key.Length == 0) { _lblCode.Text = "—"; return; }
            var digits = (int)_numDigits.Value;
            var period = (int)_numPeriod.Value;
            var algo = _cmbAlgo.SelectedItem as string ?? Totp.DefaultAlgorithm;
            var code = Totp.Now(key, digits, period, algo);
            _lblCode.Text = I18n.T("gui.dlg.codeValue", code, Totp.SecondsRemaining(period));
        }
        catch
        {
            _lblCode.Text = "—";
        }
    }

    private void OnSave()
    {
        var name = _txtName.Text.Trim();
        if (!ProfileStore.IsValidName(name))
        {
            Warn("name", I18n.T("gui.err.name"));
            return;
        }

        // 链接栏里如果留着解析不了的文字（比如粘贴不完整），必须明确报错——
        // 绝不能悄悄沿用「密钥」栏里的旧密钥去保存（之前“保存成功但验证码还是旧的”就是这么来的）。
        var uriText = _authenticator.Checked ? _txtUri.Text.Trim() : "";
        if (uriText.Length > 0 && !Log.HasMask(uriText)) // 带 mask 的是我们自己的脱敏展示，不算用户输入
        {
            try
            {
                var parsedUri = OtpAuthUri.Parse(uriText);
                if (!OtpAuthUri.IsTotp(parsedUri))
                {
                    Warn("link", I18n.T("error.notTotp", parsedUri.Type));
                    return;
                }
            }
            catch (Exception)
            {
                Warn("link", I18n.T("gui.err.needAuthenticator"));
                return;
            }
        }

        var command = NullIfBlank(_txtCommand.Text);
        if (command == null && !_authenticator.Checked)
        {
            Warn("empty", I18n.T("gui.err.needConnection"));
            return;
        }
        if (command is not null && !WorkspaceProtocol.IsSsh(SshCommandLine.TryParse(command)))
        {
            Warn("command", I18n.T("ui.unsupported"));
            return;
        }

        string? session = _tmux.Enabled ? NullIfBlank(_tmux.Text) : null;
        if (session != null && !WorkspaceProtocol.ValidSessionName(session))
        {
            Warn("session", I18n.T("gui.err.tmux"));
            return;
        }

        var secret = "";
        if (_authenticator.Checked)
        {
            secret = OtpAuthUri.NormalizeSecret(CurrentSecret());
            try
            {
                var key = Totp.Base32Decode(secret);
                if (key.Length == 0) throw new FormatException();
                Array.Clear(key);
            }
            catch (FormatException)
            {
                Warn("secret", I18n.T("gui.err.needAuthenticator"));
                return;
            }
        }
        else if (_existing?.HasAuthenticator == true &&
            MessageBox.Show(this, I18n.T("gui.dlg.removeAuthenticator"), Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        var issuer = _authenticator.Checked ? _txtIssuer.Text.Trim() : "";
        var account = _authenticator.Checked ? _txtAccount.Text.Trim() : "";
        var digits = (int)_numDigits.Value;
        var period = (int)_numPeriod.Value;
        var algorithm = _cmbAlgo.SelectedItem as string ?? Totp.DefaultAlgorithm;

        var profile = new Profile
        {
            Name = name,
            Uri = _authenticator.Checked ? OtpAuthUri.Build(issuer, account, secret, digits, period, algorithm) : "",
            Issuer = issuer,
            Account = account,
            Secret = secret,
            Digits = digits,
            Period = period,
            Algorithm = algorithm,
            Command = _existing?.Command is null && command == _existing?.BuildDefaultCommand() ? null : command,
            DesktopKeepAlive = _keepAlive.Enabled && _keepAlive.Checked,
            DesktopReconnect = _reconnect.Enabled && _reconnect.Checked,
            DesktopTmuxSession = session,
            Host = command is null ? null : _existing?.Host,
            User = command is null ? null : _existing?.User,
            Patterns = _authenticator.Checked ? SplitList(_txtPatterns.Text) : [],
            PasswordPatterns = SplitList(_txtPwPatterns.Text),
            AutoReconnect = _existing?.AutoReconnect ?? true,
            NodeOptimize = _existing?.NodeOptimize ?? false,
        };

        // 新输入的密码优先于「清除」勾选：填了新密码就按新密码算，避免勾了清除又填密码时被悄悄清掉。
        var typed = _txtPassword.Text;
        if (typed.Length > 0)
        {
            profile.Password = typed;
        }
        else if (_chkClear.Checked)
        {
            profile.Password = null;
        }
        else
        {
            profile.Password = _existing?.Password;
        }

        if (_existing is not null) profile.CreatedAt = _existing.CreatedAt;

        Result = profile;
        DialogResult = DialogResult.OK;
        Close();
    }

    private static string? NullIfBlank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static List<string> SplitList(string s) =>
        s.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void Warn(string reason, string message)
    {
        SupportReport.Note("save", "validate", reason, _operation);
        MessageBox.Show(this, message, I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}
