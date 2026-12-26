using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit.Security;
using MimeKit;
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
        using var reader = new StreamReader(stream, new UTF8Encoding(false));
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

    private static async Task<string> SendSmtpAsync(string? replyTo)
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
            await sender.SendAsync(new EmailMessage("ola@example.com", "Hello", "Body") { ReplyTo = replyTo }, Ct);
            return await served;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Both_senders_refuse_odd_reply_to_addresses_or_write_the_header()
    {
        string[] invalid =
        [
            "a@b@c",
            "a@b.c,d@e.f",
            "a@b.c;d@e.f",
            "Ola <a@b.c>",
            "\"Ola\" <a@b.c>",
            "\"a\"@b.c",
            "a b@c.d",
            "üser@example.com",
            "\U00010428ser@example.com",
            "a@c\u037ad.e",
            "a@c\uFC5Ed.e",
            "a@c\uFC5Fd.e",
            "a@c\uFC60d.e",
            "",
            new string('a', 300) + "@example.com",
        ];
        foreach (var address in invalid)
        {
            var error = Assert.Throws<ArgumentException>(() => new EmailMessage("ola@example.com", "Hello", "Body") { ReplyTo = address });
            Assert.Contains("ReplyTo", error.Message, StringComparison.Ordinal);
        }

        string[] valid =
        [
            "a@b.c",
            "a@exämple.com",
            "a@\U00010428xample.com",
            new string('a', 200) + "@example.com",
        ];
        var directory = Directory.CreateTempSubdirectory("aronia-email-");
        try
        {
            var development = new DevelopmentEmailSender(new EmailOptions { Directory = directory.FullName }, TimeProvider.System, new SilentLogger());
            foreach (var address in valid)
            {
                var before = Directory.GetFiles(directory.FullName).ToHashSet(StringComparer.Ordinal);
                await development.SendAsync(new EmailMessage("ola@example.com", "Hello", "Body") { ReplyTo = address }, Ct);
                var eml = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(directory.FullName).Except(before)), Ct);
                Assert.Contains($"Reply-To: {address}\r\n", eml, StringComparison.Ordinal);
                var smtp = await SendSmtpAsync(address);
                Assert.Contains($"Reply-To: {ReplyToWritten(address)}\n", smtp, StringComparison.Ordinal);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string ReplyToWritten(string address) => address switch
    {
        "a@exämple.com" => "a@xn--exmple-cua.com",
        "a@\U00010428xample.com" => "a@xn--xample-o339a.com",
        _ => address,
    };

    [Fact]
    public void Whatever_reply_to_the_rule_accepts_MimeKit_writes_and_reads_back_as_one_mailbox()
    {
        foreach (var address in Enumerable.Range(0, 128).Select(i => (char)i).Append('ü').Append('é').SelectMany(c => new[] { $"a{c}b@c.d", $"a@c{c}d.e" }))
        {
            if (!EmailMessage.IsValidReplyTo(address))
            {
                continue;
            }
            AssertOneMailbox(new MailboxAddress("", address));
        }
        foreach (var address in new[] { "a@\U00010428xample.com" })
        {
            Assert.True(EmailMessage.IsValidReplyTo(address));
            AssertOneMailbox(new MailboxAddress("", address));
        }
        foreach (var address in new[] { "a@c\u037ad.e", "a@c\uFC5Ed.e", "a@c\uFC5Fd.e", "a@c\uFC60d.e" })
        {
            Assert.False(EmailMessage.IsValidReplyTo(address));
        }
    }

    private static void AssertOneMailbox(MailboxAddress expected)
    {
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress("Aronia", "no-reply@example.com"));
        mime.To.Add(new MailboxAddress("", "ola@example.com"));
        mime.ReplyTo.Add(expected);
        mime.Subject = "Hello";
        mime.Body = new TextPart("plain") { Text = "Body" };
        using var stream = new MemoryStream();
        mime.WriteTo(stream, default);
        stream.Position = 0;
        var loaded = MimeMessage.Load(stream);
        Assert.Single(loaded.ReplyTo);
        var mailbox = Assert.Single(loaded.ReplyTo.Mailboxes);
        Assert.Equal(expected.Address, mailbox.Address);
        Assert.Equal(expected.Name, mailbox.Name);
    }

    private sealed class SilentLogger : Microsoft.Extensions.Logging.ILogger<DevelopmentEmailSender>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => false;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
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
