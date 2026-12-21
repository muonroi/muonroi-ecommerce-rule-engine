using System.Net;
using System.Net.Mail;

namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Sends one email through Gmail SMTP (smtp.gmail.com:587, STARTTLS) using
/// the shop's Gmail address + 16-character app password from the vault.
/// Behind an interface so tests fake the network leg while everything else
/// (vault, validation, delivery log) stays real. The app password is used
/// only as the SMTP credential — never logged or returned.
/// </summary>
public interface IGmailSmtpSender
{
    Task SendAsync(string fromEmail, string appPassword, string toEmail,
        string subject, string body, CancellationToken ct);
}

public sealed class GmailSmtpSender : IGmailSmtpSender
{
    public async Task SendAsync(string fromEmail, string appPassword, string toEmail,
        string subject, string body, CancellationToken ct)
    {
        using var message = new MailMessage(fromEmail, toEmail, subject, body);
        using var smtp = new SmtpClient("smtp.gmail.com", 587)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(fromEmail, appPassword),
            Timeout = 15_000
        };
        await smtp.SendMailAsync(message, ct);
    }
}
