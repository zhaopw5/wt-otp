using System.Windows.Forms;

namespace Wtop.Gui;

/// <summary>新建/编辑档案的对话框。所有文案走 I18n，不硬编码。</summary>
internal sealed class ProfileDialog : Form
{
    private readonly Profile? _existing;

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
    private readonly CheckBox _chkReconnect = new();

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
    private readonly Label _lblAdv = new();
    private readonly Label _lblPatterns = new();
    private readonly Label _lblPwPatterns = new();
    private readonly Label _lblReconnect = new();
    private readonly Button _btnSave = new();
    private readonly Button _btnCancel = new();

    public ProfileDialog(Profile? existing)
    {
        _existing = existing;

        Font = new Font("Segoe UI", 9.5f);
        Text = existing is null ? I18n.T("gui.dlg.new") : I18n.T("gui.dlg.edit");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(740, 650);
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

        _txtName.Dock = DockStyle.Fill;
        AddRow(_lblName, _txtName);

        _txtUri.PlaceholderText = "otpauth://totp/...";
        _txtUri.TextChanged += (_, _) => TryFillFromUri();
        AddRow(_lblUri, _txtUri);

        AddRow(_lblIssuer, _txtIssuer);
        AddRow(_lblAccount, _txtAccount);
        _txtSecret.PlaceholderText = "Base32";
        AddRow(_lblSecret, _txtSecret);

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

        _txtCommand.PlaceholderText = "ssh lxplus";
        AddRow(_lblCommand, _txtCommand);

        _txtPassword.UseSystemPasswordChar = true;
        AddRow(_lblPassword, _txtPassword);

        _chkClear.AutoSize = true;
        _chkClear.Visible = false; // 只有编辑「已存密码」的档案时才显示
        _chkClear.Margin = new Padding(0, 0, 0, 4);
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(_chkClear, 1, row);
        row++;

        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _lblAdv.AutoSize = true;
        _lblAdv.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        _lblAdv.Margin = new Padding(0, 16, 0, 4);
        table.Controls.Add(_lblAdv, 0, row);
        table.Controls.Add(new Panel { Height = 1 }, 1, row);
        row++;

        _chkReconnect.AutoSize = true;
        _chkReconnect.Checked = true;
        _chkReconnect.Margin = new Padding(0, 0, 0, 4);
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(_lblReconnect, 0, row);
        table.Controls.Add(_chkReconnect, 1, row);
        row++;

        _txtPatterns.PlaceholderText = "verification code|passcode";
        AddRow(_lblPatterns, _txtPatterns);
        _txtPwPatterns.PlaceholderText = "password:|password for";
        AddRow(_lblPwPatterns, _txtPwPatterns);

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

        if (existing is not null) LoadExisting(existing);

        ApplyTexts();
        Shown += (_, _) => _txtName.Focus();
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
        _lblAdv.Text = I18n.T("gui.dlg.advanced");
        _lblReconnect.Text = I18n.T("gui.dlg.reconnect");
        _chkReconnect.Text = I18n.T("gui.dlg.reconnectCheck");
        _lblPatterns.Text = I18n.T("gui.dlg.patterns");
        _lblPwPatterns.Text = I18n.T("gui.dlg.pwPatterns");
        _btnSave.Text = I18n.T("gui.dlg.save");
        _btnCancel.Text = I18n.T("gui.dlg.cancel");
    }

    private void LoadExisting(Profile p)
    {
        _txtName.Text = p.Name;
        _txtIssuer.Text = p.Issuer;
        _txtAccount.Text = p.Account;
        _txtSecret.Text = p.Secret;
        _numDigits.Value = Math.Clamp(p.Digits, (int)_numDigits.Minimum, (int)_numDigits.Maximum);
        _numPeriod.Value = Math.Clamp(p.Period, (int)_numPeriod.Minimum, (int)_numPeriod.Maximum);
        _cmbAlgo.SelectedIndex = p.Algorithm switch { "SHA256" => 1, "SHA512" => 2, _ => 0 };
        _txtCommand.Text = p.Command ?? p.BuildDefaultCommand();
        _txtPatterns.Text = string.Join("|", p.Patterns);
        _txtPwPatterns.Text = string.Join("|", p.PasswordPatterns);
        _chkReconnect.Checked = p.AutoReconnect;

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

    private bool _filling;

    private void TryFillFromUri()
    {
        if (_filling) return;
        var text = _txtUri.Text.Trim();
        if (text.Length == 0) return;

        try
        {
            var u = OtpAuthUri.Parse(text);
            _filling = true;
            if (!string.IsNullOrEmpty(u.Issuer)) _txtIssuer.Text = u.Issuer;
            if (!string.IsNullOrEmpty(u.Account)) _txtAccount.Text = u.Account;
            _txtSecret.Text = u.Secret;
            _numDigits.Value = Math.Clamp(u.Digits, (int)_numDigits.Minimum, (int)_numDigits.Maximum);
            _numPeriod.Value = Math.Clamp(u.Period, (int)_numPeriod.Minimum, (int)_numPeriod.Maximum);
            _cmbAlgo.SelectedIndex = u.Algorithm switch { "SHA256" => 1, "SHA512" => 2, _ => 0 };
            _filling = false;
        }
        catch
        {
            // 用户还在输入中间的半截 URI，解析失败忽略即可。
        }
    }

    private void OnSave()
    {
        var name = _txtName.Text.Trim();
        if (!ProfileStore.IsValidName(name))
        {
            Warn(I18n.T("gui.err.name"));
            return;
        }

        var secretText = _txtSecret.Text.Trim();
        byte[] key;
        try
        {
            key = Totp.Base32Decode(secretText);
        }
        catch (Exception ex)
        {
            Warn(I18n.T("gui.err.secret", ex.Message));
            return;
        }
        if (key.Length == 0)
        {
            Warn(I18n.T("gui.err.secret", "empty"));
            return;
        }

        var profile = new Profile
        {
            Name = name,
            Uri = SafeUriText(),
            Issuer = _txtIssuer.Text.Trim(),
            Account = _txtAccount.Text.Trim(),
            Secret = OtpAuthUri.NormalizeSecret(secretText),
            Digits = (int)_numDigits.Value,
            Period = (int)_numPeriod.Value,
            Algorithm = _cmbAlgo.SelectedItem as string ?? Totp.DefaultAlgorithm,
            Command = NullIfBlank(_txtCommand.Text),
            Patterns = SplitList(_txtPatterns.Text),
            PasswordPatterns = SplitList(_txtPwPatterns.Text),
            AutoReconnect = _chkReconnect.Checked,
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

    private string SafeUriText()
    {
        var text = _txtUri.Text.Trim();
        if (text.Length == 0) return "";
        try
        {
            _ = OtpAuthUri.Parse(text);
            return text;
        }
        catch
        {
            return "";
        }
    }

    private static string? NullIfBlank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static List<string> SplitList(string s) =>
        s.Split(new[] { '|', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private void Warn(string message) =>
        MessageBox.Show(this, message, I18n.T("gui.errorTitle"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
