using System.Net;
using System.Net.Mail;

namespace APICenter.Api.Infrastructure;

/// <summary>
/// SMTP always uses STARTTLS (EnableSsl). Credentials are never sent without TLS. Plain relay (no TLS, no credentials)
/// only with Smtp:AllowPlainRelay=true, for an internal relay that is allow-listed by IP.
/// </summary>
public static class SmtpPolicy
{
    public static void Apply(SmtpClient smtp, IConfiguration cfg)
    {
        var user = cfg["Smtp:User"];
        var hasCredentials = !string.IsNullOrEmpty(user);
        var plain = cfg.GetValue<bool>("Smtp:AllowPlainRelay");
        if (plain && hasCredentials) throw new InvalidOperationException("Smtp credentials need TLS: remove Smtp:User or Smtp:AllowPlainRelay.");
        smtp.Host = cfg["Smtp:Host"]!;
        smtp.Port = cfg.GetValue<int?>("Smtp:Port") ?? 587;
        smtp.EnableSsl = !plain;
        if (hasCredentials) smtp.Credentials = new NetworkCredential(user, cfg["Smtp:Password"]);
    }
}
