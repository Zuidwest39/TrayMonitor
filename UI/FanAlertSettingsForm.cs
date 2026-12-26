using System.Drawing;
using System.Windows.Forms;
using TrayMonitor.Notifications;

namespace TrayMonitor.UI;

/// <summary>Modal dialog for the fan-stopped email notification and SMTP settings.</summary>
internal sealed class FanAlertSettingsForm : Form
{
    private readonly Font _dialogFont = new("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
    private readonly CheckBox _enabled;
    private readonly TextBox _email;
    private readonly TextBox _host;
    private readonly NumericUpDown _port;
    private readonly CheckBox _ssl;
    private readonly TextBox _user;
    private readonly TextBox _password;
    private readonly Button _testButton;
    private readonly Button _saveButton;
    private readonly Button _cancelButton;

    public FanAlertConfig Result { get; private set; }

    public FanAlertSettingsForm(FanAlertConfig initial)
    {
        Result = initial;
        Text = Loc.L("Оповещение о вентиляторе", "Fan alert");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(430, 338);
        Font = _dialogFont;
        BackColor = Theme.Bg;
        ForeColor = Theme.TextPrimary;
        TopMost = true;

        _enabled = new CheckBox
        {
            Text = Loc.L(
                "Оповещать письмом, если вентилятор остановлен",
                "Email me if the fan stops"),
            AutoSize = true,
            Location = new Point(16, 14),
            ForeColor = Theme.TextPrimary,
            BackColor = Theme.Bg,
            FlatStyle = FlatStyle.Flat,
            Checked = initial.Enabled,
        };
        Controls.Add(_enabled);

        Controls.Add(MakeLabel(Loc.L("Email получателя:", "Recipient email:"), 16, 48));
        _email = MakeTextBox(16, 66, 398, initial.RecipientEmail);
        Controls.Add(_email);

        Controls.Add(MakeLabel(Loc.L("SMTP-сервер:", "SMTP server:"), 16, 102));
        _host = MakeTextBox(16, 120, 274, initial.SmtpHost);
        Controls.Add(_host);
        Controls.Add(MakeLabel(Loc.L("Порт:", "Port:"), 306, 102));
        _port = new NumericUpDown
        {
            Minimum = 1,
            Maximum = 65535,
            Value = Math.Clamp(initial.SmtpPort, 1, 65535),
            Location = new Point(306, 120),
            Size = new Size(108, 25),
            BackColor = Theme.CardBg,
            ForeColor = Theme.TextPrimary,
            BorderStyle = BorderStyle.FixedSingle,
            Font = _dialogFont,
        };
        Controls.Add(_port);

        _ssl = new CheckBox
        {
            Text = Loc.L("SSL/TLS (обычно порт 587)", "SSL/TLS (usually port 587)"),
            AutoSize = true,
            Location = new Point(16, 152),
            ForeColor = Theme.TextSecondary,
            BackColor = Theme.Bg,
            FlatStyle = FlatStyle.Flat,
            Checked = initial.UseSsl,
        };
        Controls.Add(_ssl);

        Controls.Add(MakeLabel(
            Loc.L("Логин SMTP (обычно email отправителя):", "SMTP login (usually sender email):"),
            16,
            180));
        _user = MakeTextBox(16, 198, 398, initial.SmtpUser);
        Controls.Add(_user);

        Controls.Add(MakeLabel(
            Loc.L(
                "Пароль SMTP (хранится в защищённом виде Windows):",
                "SMTP password (stored encrypted by Windows):"),
            16,
            232));
        _password = MakeTextBox(16, 250, 398, initial.Password);
        _password.UseSystemPasswordChar = true;
        Controls.Add(_password);

        _testButton = MakeButton(Loc.L("Отправить тестовое письмо", "Send test email"), 16, 292, 194, primary: false);
        _testButton.Click += OnTestClick;
        Controls.Add(_testButton);

        _saveButton = MakeButton(Loc.L("Сохранить", "Save"), 222, 292, 92, primary: true);
        _saveButton.Click += OnSaveClick;
        Controls.Add(_saveButton);

        _cancelButton = MakeButton(Loc.L("Отмена", "Cancel"), 322, 292, 92, primary: false);
        _cancelButton.DialogResult = DialogResult.Cancel;
        Controls.Add(_cancelButton);

        AcceptButton = _saveButton;
        CancelButton = _cancelButton;
    }

    private Label MakeLabel(string text, int x, int y) => new()
    {
        Text = text,
        AutoSize = true,
        Location = new Point(x, y),
        ForeColor = Theme.TextSecondary,
        BackColor = Theme.Bg,
        Font = _dialogFont,
    };

    private TextBox MakeTextBox(int x, int y, int width, string value) => new()
    {
        Text = value,
        Location = new Point(x, y),
        Size = new Size(width, 25),
        BackColor = Theme.CardBg,
        ForeColor = Theme.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle,
        Font = _dialogFont,
    };

    private Button MakeButton(string text, int x, int y, int width, bool primary)
    {
        var button = new Button
        {
            Text = text,
            Location = new Point(x, y),
            Size = new Size(width, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Theme.PrimaryButton : Theme.CardBg,
            ForeColor = primary ? Color.White : Theme.TextPrimary,
            Font = _dialogFont,
            UseVisualStyleBackColor = false,
        };
        button.FlatAppearance.BorderColor = primary ? Theme.PrimaryButton : Theme.CardBorder;
        button.FlatAppearance.MouseOverBackColor = primary ? Theme.PrimaryButtonHover : Theme.ButtonHover;
        return button;
    }

    private FanAlertConfig BuildConfig(bool forceEnabled = false) =>
        new(
            forceEnabled || _enabled.Checked,
            _email.Text.Trim(),
            _host.Text.Trim(),
            (int)_port.Value,
            _ssl.Checked,
            _user.Text.Trim(),
            _password.Text);

    private void OnSaveClick(object? sender, EventArgs e)
    {
        FanAlertConfig config = BuildConfig();
        if (config.Enabled)
        {
            if (!FanAlertConfig.IsValidEmail(config.RecipientEmail))
            {
                ShowError(Loc.L("Укажите корректный email получателя.", "Enter a valid recipient email."));
                _email.Focus();
                return;
            }

            if (string.IsNullOrWhiteSpace(config.SmtpHost))
            {
                ShowError(Loc.L(
                    "Укажите SMTP-сервер, например smtp.example.com.",
                    "Enter the SMTP server, for example smtp.example.com."));
                _host.Focus();
                return;
            }
        }

        Result = config;
        DialogResult = DialogResult.OK;
        Close();
    }

    private async void OnTestClick(object? sender, EventArgs e)
    {
        FanAlertConfig config = BuildConfig(forceEnabled: true);
        if (!FanAlertConfig.IsValidEmail(config.RecipientEmail))
        {
            ShowError(Loc.L("Укажите корректный email получателя.", "Enter a valid recipient email."));
            _email.Focus();
            return;
        }

        if (string.IsNullOrWhiteSpace(config.SmtpHost))
        {
            ShowError(Loc.L(
                "Укажите SMTP-сервер, например smtp.example.com.",
                "Enter the SMTP server, for example smtp.example.com."));
            _host.Focus();
            return;
        }

        _testButton.Enabled = false;
        Cursor = Cursors.WaitCursor;
        try
        {
            await FanAlertEmailSender.SendTestAsync(config, CancellationToken.None);
            if (!IsDisposed)
            {
                MessageBox.Show(
                    this,
                    Loc.L("Тестовое письмо отправлено.", "Test email sent."),
                    "TrayMonitor",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed)
            {
                MessageBox.Show(
                    this,
                    Loc.L("Не удалось отправить письмо:\n", "Failed to send email:\n") + ex.Message,
                    "TrayMonitor",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            if (!IsDisposed)
            {
                Cursor = Cursors.Default;
                _testButton.Enabled = true;
            }
        }
    }

    private void ShowError(string message) =>
        MessageBox.Show(this, message, "TrayMonitor", MessageBoxButtons.OK, MessageBoxIcon.Warning);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _dialogFont.Dispose();
        }

        base.Dispose(disposing);
    }
}
