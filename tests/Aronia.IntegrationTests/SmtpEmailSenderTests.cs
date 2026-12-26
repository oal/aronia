using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit.Security;
using Aronia.Email;
using Aronia.Identity;

namespace Aronia.IntegrationTests;

/// <summary>The SMTP sender (Aronia:Email:Smtp) against a minimal SMTP server on loopback, and its TLS choices.</summary>
public sealed class SmtpEmailSenderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Just enough of an SMTP server (RFC 5321) to take one message: no TLS, no authentication.</summary>
    private static async Task<string> ServeOneAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync(Ct);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII);
        await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 localhost ESMTP test");
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(Ct) is { } line)
        {
            var verb = line.Split(' ')[0].ToUpperInvariant();
            switch (verb)
            {
                case "EHLO":
                    await writer.WriteLineAsync("250-localhost");
                    await writer.WriteLineAsync("250 8BITMIME");
                    break;
                case "DATA":
                    await writer.WriteLineAsync("354 go on");
                    while (await reader.ReadLineAsync(Ct) is { } body && body != ".")
                    {
                        data.Append(body).Append('\n');
                    }
                    await writer.WriteLineAsync("250 queued");
                    break;
                case "QUIT":
                    await writer.WriteLineAsync("221 bye");
                    return data.ToString();
                default:
                    data.Append("> ").Append(line).Append('\n');
                    await writer.WriteLineAsync("250 ok");
                    break;
            }
        }
        return data.ToString();
    }

    [Fact]
    public async Task It_sends_a_plain_text_message_over_smtp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var served = ServeOneAsync(listener);
            var sender = new SmtpEmailSender(new EmailOptions
            {
                From = "Aronia <no-reply@example.com>",
                Smtp = new SmtpOptions { Host = "127.0.0.1", Port = port, Security = "none" },
            });
            await sender.SendAsync(new EmailMessage("ola@example.com", "You're invited to cms.example.com", "Set up a passkey: https://cms.example.com/auth/invitation?token=abc") { ToName = "Ola Nørdmann", ReplyTo = "support@example.com" }, Ct);
            var message = await served;
            Assert.Contains("> MAIL FROM:<no-reply@example.com>", message, StringComparison.Ordinal);
            Assert.Contains("> RCPT TO:<ola@example.com>", message, StringComparison.Ordinal);
            Assert.Contains("Subject: You're invited to cms.example.com", message, StringComparison.Ordinal);
            Assert.Contains("Reply-To: support@example.com", message, StringComparison.Ordinal);
            Assert.Contains("ola@example.com", message, StringComparison.Ordinal);
            Assert.Contains("https://cms.example.com/auth/invitation?token=abc", message, StringComparison.Ordinal);
            Assert.Contains("Content-Type: text/plain", message, StringComparison.Ordinal);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void Auto_security_requires_tls_except_to_a_relay_on_loopback()
    {
        Assert.Equal(SecureSocketOptions.SslOnConnect, SmtpEmailSender.SecurityOf(new SmtpOptions { Host = "smtp.example.com", Port = 465 }));
        Assert.Equal(SecureSocketOptions.StartTls, SmtpEmailSender.SecurityOf(new SmtpOptions { Host = "smtp.example.com", Port = 587 }));
        Assert.Equal(SecureSocketOptions.StartTlsWhenAvailable, SmtpEmailSender.SecurityOf(new SmtpOptions { Host = "localhost", Port = 25 }));
        Assert.Equal(SecureSocketOptions.None, SmtpEmailSender.SecurityOf(new SmtpOptions { Host = "relay.internal", Security = "none" }));
    }
}
