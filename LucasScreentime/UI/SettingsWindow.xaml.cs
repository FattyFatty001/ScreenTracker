using System.Reflection;
using System.Windows;
using Brushes = System.Windows.Media.Brushes;
using LucasScreentime.Notifications;
using LucasScreentime.Settings;
using LucasScreentime.Update;
using System.Linq;

namespace LucasScreentime.UI;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly EmailService _email;
    private readonly AutoUpdater? _updater;

    public SettingsWindow(AppSettings settings, EmailService email, AutoUpdater? updater = null)
    {
        InitializeComponent();
        _settings = settings;
        _email = email;
        _updater = updater;
        LoadSettings();

        string versionText;
        if (_updater?.CurrentVersion is string cv)
            versionText = $"v{cv}";
        else
        {
            var v = Assembly.GetEntryAssembly()?.GetName().Version;
            versionText = v is null ? "" : $"v{v.Major}.{v.Minor}.{v.Build}";
        }

        // Read build date from assembly metadata
        var buildDate = Assembly.GetEntryAssembly()
            ?.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildDate")?.Value;
        var buildDateText = buildDate is null ? "" : $"  ·  built {buildDate}";

        var mins = _updater?.MinutesUntilNextCheck;
        var updateText = mins is null ? "" : $" · next check in {mins}min";
        TxtVersion.Text = versionText + buildDateText + updateText;

        if (_updater?.LastCheckAt is DateTime checkedAt)
        {
            var ago = (int)Math.Round((DateTime.Now - checkedAt).TotalMinutes);
            var agoText = ago < 1 ? "just now" : $"{ago}min ago";
            if (_updater.LastCheckError is string err)
            {
                TxtUpdateStatus.Text = $"Last check {agoText} — error: {err}";
                TxtUpdateStatus.Foreground = Brushes.Red;
            }
            else
            {
                TxtUpdateStatus.Text = $"Last check {agoText} — up to date";
                TxtUpdateStatus.Foreground = Brushes.Gray;
            }
        }
    }

    private void LoadSettings()
    {
        TxtSmtpHost.Text = _settings.SmtpHost;
        TxtSmtpPort.Text = _settings.SmtpPort.ToString();
        TxtSmtpUser.Text = _settings.SmtpUsername;
        PbSmtpPassword.Password = _settings.SmtpPassword;
        TxtParent1.Text = _settings.ToAddresses.Count > 0 ? _settings.ToAddresses[0] : "";
        TxtParent2.Text = _settings.ToAddresses.Count > 1 ? _settings.ToAddresses[1] : "";
        TxtNotifyStart.Text = _settings.NotifyWindowStart;
        TxtNotifyEnd.Text = _settings.NotifyWindowEnd;
        TxtGitHubRepo.Text = _settings.GitHubRepo;
        TxtUpdateInterval.Text = _settings.UpdateCheckIntervalMinutes.ToString();
        PbGitHubPat.Password = _settings.GitHubPat;
        TxtLogRepo.Text = _settings.LogGitHubRepo;
    }

    private bool SaveSettings()
    {
        if (!int.TryParse(TxtSmtpPort.Text.Trim(), out int port) || port is <= 0 or > 65535)
        {
            ShowStatus("Invalid SMTP port.", isError: true);
            return false;
        }
        if (!int.TryParse(TxtUpdateInterval.Text.Trim(), out int interval) || interval < 1)
        {
            ShowStatus("Update interval must be at least 1 minute.", isError: true);
            return false;
        }

        // Catch these here: a bad address or time would otherwise only surface
        // as a failed (or mistimed) send that nobody is watching for.
        var recipients = new[] { TxtParent1.Text.Trim(), TxtParent2.Text.Trim() }
            .Where(a => a.Length > 0)
            .ToList();
        foreach (var address in recipients)
        {
            if (!MimeKit.MailboxAddress.TryParse(address, out var parsed) || !parsed.Address.Contains('@'))
            {
                ShowStatus($"\"{address}\" is not a valid email address.", isError: true);
                return false;
            }
        }

        var oneDay = TimeSpan.FromDays(1);
        if (!TimeSpan.TryParse(TxtNotifyStart.Text.Trim(), out var notifyStart) ||
            !TimeSpan.TryParse(TxtNotifyEnd.Text.Trim(), out var notifyEnd) ||
            notifyStart < TimeSpan.Zero || notifyEnd >= oneDay || notifyStart >= notifyEnd)
        {
            ShowStatus("Notification window must be two times as HH:MM, with the start before the end.", isError: true);
            return false;
        }

        _settings.SmtpHost = TxtSmtpHost.Text.Trim();
        _settings.SmtpPort = port;
        _settings.SmtpUsername = TxtSmtpUser.Text.Trim();

        if (!string.IsNullOrEmpty(PbSmtpPassword.Password))
            _settings.SmtpPassword = PbSmtpPassword.Password;

        // Swap the list rather than editing it in place; the report timer may be reading it.
        _settings.ToAddresses = recipients;

        _settings.NotifyWindowStart = TxtNotifyStart.Text.Trim();
        _settings.NotifyWindowEnd = TxtNotifyEnd.Text.Trim();
        _settings.GitHubRepo = TxtGitHubRepo.Text.Trim();
        _settings.UpdateCheckIntervalMinutes = interval;
        if (!string.IsNullOrEmpty(PbGitHubPat.Password))
            _settings.GitHubPat = PbGitHubPat.Password;
        _settings.LogGitHubRepo = TxtLogRepo.Text.Trim();
        _settings.IsConfigured = _settings.ToAddresses.Count > 0
            && !string.IsNullOrEmpty(_settings.SmtpUsername)
            && !string.IsNullOrEmpty(_settings.SmtpPasswordEncrypted);

        _settings.Save();
        return true;
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (SaveSettings())
        {
            ShowStatus("Settings saved.");
            Close();
        }
    }

    private async void BtnTest_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveSettings()) return;
        BtnTest.IsEnabled = false;
        ShowStatus("Sending…");
        try
        {
            // Dummy data: active 3–5 pm and 7–9 pm, totalling 3h 25m
            var dummyHours = new int[24];
            dummyHours[15] = 48; // 3pm
            dummyHours[16] = 60; // 4pm
            dummyHours[17] = 32; // 5pm
            dummyHours[19] = 55; // 7pm
            dummyHours[20] = 50; // 8pm

            var totalMinutes = dummyHours.Sum();
            int hours = totalMinutes / 60;
            int minutes = totalMinutes % 60;
            string timeBig = $"{hours}h {minutes}m";
            string timeText = $"{hours} hours and {minutes} minutes";
            string dateText = DateTime.Now.ToString("dddd, MMMM d") + " (sample)";

            string htmlBody = DailyReportJob.BuildHtml(timeBig, timeText, dateText, dummyHours);
            string plainBody = $"[TEST] Lucas had {timeText} of screen time today ({dateText}).";

            await _email.SendAsync("Lucas's Screen Time Today (Test)", plainBody, htmlBody);
            ShowStatus("Test email sent successfully!", isError: false);
        }
        catch (Exception ex)
        {
            ShowStatus($"Failed: {ex.Message}", isError: true);
        }
        finally
        {
            BtnTest.IsEnabled = true;
        }
    }

    private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updater is null)
        {
            ShowStatus("Auto-updater is not running.", isError: true);
            return;
        }
        BtnCheckUpdate.IsEnabled = false;
        ShowStatus("Checking for updates…");
        try
        {
            await _updater.CheckNowAsync();
            ShowStatus("Up to date.");
        }
        catch (Exception ex)
        {
            ShowStatus($"Update check failed: {ex.Message}", isError: true);
        }
        finally
        {
            BtnCheckUpdate.IsEnabled = true;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // Allow close normally
    }

    private void ShowStatus(string message, bool isError = false)
    {
        TxtStatus.Text = message;
        TxtStatus.Foreground = isError ? Brushes.Red : Brushes.Green;
    }
}
