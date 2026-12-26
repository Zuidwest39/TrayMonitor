using System.Net;
using System.Net.Mail;
using System.Runtime.InteropServices;
using System.Text;
using TrayMonitor.Sensors;

namespace TrayMonitor.Notifications;

/// <summary>Immutable notification settings; password is kept only in memory after decryption.</summary>
internal sealed record FanAlertConfig(
    bool Enabled,
    string RecipientEmail,
    string SmtpHost,
    int SmtpPort,
    bool UseSsl,
    string SmtpUser,
    string Password)
{
    public bool IsConfigured =>
        IsValidEmail(RecipientEmail)
        && !string.IsNullOrWhiteSpace(SmtpHost)
        && SmtpPort is >= 1 and <= 65535;

    public bool IsComplete => Enabled && IsConfigured;

    public string FromAddress =>
        IsValidEmail(SmtpUser) ? SmtpUser.Trim() : RecipientEmail.Trim();

    public static bool IsValidEmail(string? value) =>
        !string.IsNullOrWhiteSpace(value) && MailAddress.TryCreate(value.Trim(), out _);

    public static FanAlertConfig FromSettings(AppSettings settings) =>
        new(
            settings.FanAlertEnabled,
            (settings.FanAlertEmail ?? string.Empty).Trim(),
            (settings.SmtpHost ?? string.Empty).Trim(),
            settings.SmtpPort,
            settings.SmtpUseSsl,
            (settings.SmtpUser ?? string.Empty).Trim(),
            SecretProtector.Unprotect(settings.SmtpPasswordProtected));
}

/// <summary>Protects the SMTP password for the current Windows user with DPAPI.</summary>
internal static class SecretProtector
{
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(plainText);
        IntPtr inputPtr = IntPtr.Zero;
        DATA_BLOB output = default;
        try
        {
            inputPtr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, inputPtr, bytes.Length);
            var input = new DATA_BLOB { cbData = bytes.Length, pbData = inputPtr };
            if (!CryptProtectData(
                    ref input,
                    "TrayMonitor SMTP password",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN,
                    out output)
                || output.pbData == IntPtr.Zero)
            {
                return string.Empty;
            }

            byte[] protectedBytes = new byte[output.cbData];
            Marshal.Copy(output.pbData, protectedBytes, 0, output.cbData);
            return Convert.ToBase64String(protectedBytes);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }

    public static string Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return string.Empty;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(protectedBase64);
        }
        catch
        {
            return string.Empty;
        }

        IntPtr inputPtr = IntPtr.Zero;
        DATA_BLOB output = default;
        try
        {
            inputPtr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, inputPtr, bytes.Length);
            var input = new DATA_BLOB { cbData = bytes.Length, pbData = inputPtr };
            if (!CryptUnprotectData(
                    ref input,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CRYPTPROTECT_UI_FORBIDDEN,
                    out output)
                || output.pbData == IntPtr.Zero)
            {
                return string.Empty;
            }

            byte[] plain = new byte[output.cbData];
            Marshal.Copy(output.pbData, plain, 0, output.cbData);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (inputPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(inputPtr);
            }

            if (output.pbData != IntPtr.Zero)
            {
                LocalFree(output.pbData);
            }
        }
    }
}

internal static class FanAlertEmailSender
{
    public static Task SendFanStoppedAsync(FanAlertConfig config, SensorSnapshot snapshot, CancellationToken cancellationToken)
    {
        string gpuName = string.IsNullOrWhiteSpace(snapshot.GpuName)
            ? Loc.L("Видеокарта", "Graphics card")
            : snapshot.GpuName;
        string temperature = snapshot.GpuTempC is double tempC && double.IsFinite(tempC)
            ? $"{tempC:F1} °C"
            : Loc.L("н/д", "n/a");
        string body =
            Loc.L(
                "Вентилятор видеокарты остановлен (0 об/мин).",
                "The graphics card fan has stopped (0 rpm).") + Environment.NewLine + Environment.NewLine +
            Loc.L("Видеокарта: ", "Graphics card: ") + gpuName + Environment.NewLine +
            Loc.L("Температура ГП: ", "GPU temperature: ") + temperature + Environment.NewLine +
            Loc.L("Время: ", "Time: ") + $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}" + Environment.NewLine +
            Loc.L("Компьютер: ", "Computer: ") + Environment.MachineName + Environment.NewLine;

        return SendAsync(
            config,
            Loc.L(
                "TrayMonitor: вентилятор видеокарты остановлен",
                "TrayMonitor: GPU fan stopped"),
            body,
            cancellationToken);
    }

    public static Task SendTestAsync(FanAlertConfig config, CancellationToken cancellationToken) =>
        SendAsync(
            config,
            Loc.L("TrayMonitor: тестовое письмо", "TrayMonitor: test email"),
            Loc.L(
                "Это тестовое письмо от TrayMonitor. Оповещения о вентиляторе настроены.",
                "This is a test email from TrayMonitor. Fan alerts are configured.") + Environment.NewLine,
            cancellationToken);

    private static async Task SendAsync(
        FanAlertConfig config,
        string subject,
        string body,
        CancellationToken cancellationToken)
    {
        if (!config.IsConfigured)
        {
            throw new InvalidOperationException(Loc.L(
                "Не заполнены email получателя или SMTP-сервер.",
                "Recipient email or SMTP server is not configured."));
        }

        using var message = new MailMessage();
        message.From = new MailAddress(config.FromAddress);
        message.To.Add(new MailAddress(config.RecipientEmail));
        message.Subject = subject;
        message.Body = body;
        message.BodyEncoding = Encoding.UTF8;
        message.SubjectEncoding = Encoding.UTF8;

        using var client = new SmtpClient(config.SmtpHost, config.SmtpPort)
        {
            EnableSsl = config.UseSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 15_000,
            UseDefaultCredentials = false,
        };
        if (!string.IsNullOrWhiteSpace(config.SmtpUser))
        {
            client.Credentials = new NetworkCredential(config.SmtpUser, config.Password);
        }

        await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Monitors GPU fan RPM snapshots and sends one email per stop episode (re-armed after the fan spins up again;
/// cooldown prevents spam from 0-RPM idle cycling).
/// </summary>
internal sealed class FanAlertService : IDisposable
{
    private static readonly TimeSpan MinAlertInterval = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation = new();
    private FanAlertConfig? _config;
    private bool _alertedForStop;
    private DateTime _lastAlertUtc = DateTime.MinValue;
    private bool _disposed;

    public void UpdateConfig(FanAlertConfig config)
    {
        lock (_gate)
        {
            _config = config;
            if (!config.IsComplete)
            {
                _alertedForStop = false;
            }
        }
    }

    public void Observe(SensorSnapshot snapshot)
    {
        int? rpm = snapshot.GpuFanRpm;
        if (rpm is null)
        {
            return;
        }

        FanAlertConfig? configToSend = null;
        SensorSnapshot? snapshotToSend = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            FanAlertConfig? config = _config;
            if (config is null || !config.IsComplete)
            {
                _alertedForStop = false;
                return;
            }

            if (rpm.Value > 0)
            {
                _alertedForStop = false;
                return;
            }

            if (rpm.Value != 0 || _alertedForStop)
            {
                return;
            }

            _alertedForStop = true;
            DateTime now = DateTime.UtcNow;
            if (now - _lastAlertUtc < MinAlertInterval)
            {
                return;
            }

            _lastAlertUtc = now;
            configToSend = config;
            snapshotToSend = snapshot;
        }

        if (configToSend is not null && snapshotToSend is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await FanAlertEmailSender
                        .SendFanStoppedAsync(configToSend, snapshotToSend, _cancellation.Token)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Email delivery must never crash or block the monitor.
                }
            });
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try { _cancellation.Cancel(); } catch { /* ignore */ }
        _cancellation.Dispose();
    }
}
