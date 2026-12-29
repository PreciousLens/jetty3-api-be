using System.Net;
using System.Net.Mail;

namespace Jetty3.Api.Services;

/// <summary>Sends the app's emails (Cadence follow-ups, nudges, assignment and access-request notices).</summary>
public interface IMailer
{
    /// <summary>False when no mail server is configured: nothing is sent and follow-up runs are not recorded.</summary>
    bool Enabled { get; }
    Task SendAsync(string to, string subject, string html, CancellationToken ct = default);
}

/// <summary>SMTP (e.g. Exchange Online / the NLNG relay). Configure Mail:Host (and Mail:User / Mail:Password if the relay needs
/// them) in App Service settings; never in appsettings.json. From defaults to t7orcsu@nlng.com, the address the follow-up emails show.</summary>
public sealed class SmtpMailer(IConfiguration cfg, ILogger<SmtpMailer> log) : IMailer
{
    private readonly string _host = cfg["Mail:Host"] ?? "";
    public bool Enabled => _host.Length > 0;

    public async Task SendAsync(string to, string subject, string html, CancellationToken ct = default)
    {
        if (!Enabled) { log.LogDebug("Mail not configured; not sending \"{Subject}\" to {To}", subject, to); return; }
        if (TestAccounts.Undeliverable(to)) { log.LogDebug("Not sending \"{Subject}\" to a test address", subject); return; } // §6: never to .invalid
        using var msg = new MailMessage
        {
            From = new MailAddress(cfg["Mail:From"] ?? "t7orcsu@nlng.com", cfg["Mail:FromName"] ?? "T7 Start-Up"),
            Subject = subject, Body = html, IsBodyHtml = true,
            BodyEncoding = System.Text.Encoding.UTF8, SubjectEncoding = System.Text.Encoding.UTF8,
        };
        msg.To.Add(to);
        using var smtp = new SmtpClient(_host, cfg.GetValue("Mail:Port", 587)) { EnableSsl = cfg.GetValue("Mail:EnableSsl", true), DeliveryMethod = SmtpDeliveryMethod.Network };
        var user = cfg["Mail:User"];
        if (!string.IsNullOrEmpty(user)) smtp.Credentials = new NetworkCredential(user, cfg["Mail:Password"]);
        await smtp.SendMailAsync(msg, ct);
    }
}
