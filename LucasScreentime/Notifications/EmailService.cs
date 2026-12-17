using System.IO;
using LucasScreentime.Logging;
using LucasScreentime.Settings;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace LucasScreentime.Notifications;

public class EmailService
{
    private const int SmtpTimeoutMs = 30_000;

    private readonly AppSettings _settings;

    public EmailService(AppSettings settings) => _settings = settings;

    public async Task SendAsync(string subject, string textBody, string htmlBody,
        List<string>? attachmentPaths = null)
    {
        if (_settings.ToAddresses.Count == 0)
            throw new InvalidOperationException("No recipient email addresses configured.");

        using var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Lucas Screentime", _settings.SmtpUsername));
        foreach (var addr in _settings.ToAddresses)
            message.To.Add(MailboxAddress.Parse(addr));
        message.Subject = subject;

        // Build the rich body (text + html alternatives)
        var alternative = new Multipart("alternative")
        {
            new TextPart("plain") { Text = textBody },
            new TextPart("html")  { Text = htmlBody },
        };

        // Attach log files if any
        if (attachmentPaths != null && attachmentPaths.Count > 0)
        {
            var mixed = new Multipart("mixed") { alternative };
            foreach (var path in attachmentPaths)
            {
                if (File.Exists(path))
                {
                    // Attach a copy held in memory. An open handle on the live log
                    // file would make every log write fail until it was released.
                    var content = new MemoryStream(AppLogger.ReadAllBytesShared(path));
                    var attachment = new MimePart("text", "plain")
                    {
                        Content = new MimeContent(content, ContentEncoding.Default),
                        ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
                        ContentTransferEncoding = ContentEncoding.Base64,
                        FileName = Path.GetFileName(path)
                    };
                    mixed.Add(attachment);
                }
            }
            message.Body = mixed;
        }
        else
        {
            message.Body = alternative;
        }

        // Port 465 expects TLS from the first byte; everything else upgrades via STARTTLS.
        var socketOptions = _settings.SmtpPort == 465
            ? SecureSocketOptions.SslOnConnect
            : SecureSocketOptions.StartTls;

        using var client = new SmtpClient { Timeout = SmtpTimeoutMs };
        await client.ConnectAsync(_settings.SmtpHost, _settings.SmtpPort, socketOptions);
        await client.AuthenticateAsync(_settings.SmtpUsername, _settings.SmtpPassword);
        await client.SendAsync(message);
        await client.DisconnectAsync(true);
    }
}
