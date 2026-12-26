using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Aronia.Email;

namespace Aronia.Identity;

/// <summary>
/// Sends email over SMTP (<c>Aronia:Email:Smtp</c>) with MailKit: implicit TLS on 465 or STARTTLS (required, also with
/// <c>auto</c> except to a relay on loopback), with the server's certificate checked by the platform, and
/// authentication when a user name is set. MailKit rather than <c>System.Net.Mail.SmtpClient</c>: Microsoft's own docs
/// recommend it over SmtpClient, which has no implicit TLS (port 465) and isn't developed further; MimeKit encodes
/// non-ASCII names and subjects correctly. One connection per message: invitations and recovery are rare.
/// </summary>
public sealed class SmtpEmailSender(EmailOptions options) : IEmailSender
{
    public async ValueTask SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var smtp = options.Smtp;
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(options.From ?? throw new InvalidOperationException("Aronia:Email:From isn't set.")));
        mime.To.Add(new MailboxAddress(message.ToName ?? "", message.To));
        if (message.ReplyTo is { } replyTo)
        {
            mime.ReplyTo.Add(new MailboxAddress("", replyTo));
        }
        mime.Subject = message.Subject;
        mime.Body = new TextPart("plain") { Text = message.Text };
        if (message.Language is { } language)
        {
            mime.Headers.Add(HeaderId.ContentLanguage, language);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(smtp.Timeout);
        using var client = new SmtpClient { Timeout = (int)smtp.Timeout.TotalMilliseconds };
        await client.ConnectAsync(smtp.Host ?? throw new InvalidOperationException("Aronia:Email:Smtp:Host isn't set."), smtp.Port, SecurityOf(smtp), timeout.Token).ConfigureAwait(false);
        if (smtp.UserName is { Length: > 0 } user)
        {
            await client.AuthenticateAsync(user, smtp.Password ?? "", timeout.Token).ConfigureAwait(false);
        }
        await client.SendAsync(mime, timeout.Token).ConfigureAwait(false);
        await client.DisconnectAsync(quit: true, timeout.Token).ConfigureAwait(false);
    }

    internal static SecureSocketOptions SecurityOf(SmtpOptions smtp) => smtp.Security.ToLowerInvariant() switch
    {
        "none" => SecureSocketOptions.None,
        "starttls" => SecureSocketOptions.StartTls,
        "tls" => SecureSocketOptions.SslOnConnect,
        // auto: implicit TLS on 465; elsewhere STARTTLS, required (a stripped STARTTLS fails rather than sending in the
        // clear), except to a relay on this machine, which may not offer it.
        _ => smtp.Port == 465 ? SecureSocketOptions.SslOnConnect
            : smtp.Host is "localhost" or "127.0.0.1" or "::1" ? SecureSocketOptions.StartTlsWhenAvailable : SecureSocketOptions.StartTls,
    };
}
