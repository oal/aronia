using Microsoft.Extensions.Logging;
using Aronia.Email;
using Aronia.Operations.Users;

namespace Aronia.Core.Tests;

/// <summary>The email message's rules and the development sender (docs/spec/10-platform.md#email).</summary>
public sealed class EmailSenderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Captured : ILogger<DevelopmentEmailSender>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private static EmailMessage With(string property, string value) => property switch
    {
        "To" => new EmailMessage(value, "Subject", "Text"),
        "ToName" => new EmailMessage("ola@example.com", "Subject", "Text") { ToName = value },
        "Subject" => new EmailMessage("ola@example.com", value, "Text"),
        "Language" => new EmailMessage("ola@example.com", "Subject", "Text") { Language = value },
        "ReplyTo" => new EmailMessage("ola@example.com", "Subject", "Text") { ReplyTo = value },
        _ => throw new ArgumentOutOfRangeException(nameof(property), property, null),
    };

    [Theory]
    [InlineData("To", "\r")]
    [InlineData("To", "\n")]
    [InlineData("To", "\t")]
    [InlineData("To", "\u2028")]
    [InlineData("To", "\u2029")]
    [InlineData("ToName", "\r")]
    [InlineData("ToName", "\n")]
    [InlineData("ToName", "\t")]
    [InlineData("ToName", "\u2028")]
    [InlineData("ToName", "\u2029")]
    [InlineData("Subject", "\r")]
    [InlineData("Subject", "\n")]
    [InlineData("Subject", "\t")]
    [InlineData("Subject", "\u2028")]
    [InlineData("Subject", "\u2029")]
    [InlineData("Language", "\r")]
    [InlineData("Language", "\n")]
    [InlineData("Language", "\t")]
    [InlineData("Language", "\u2028")]
    [InlineData("Language", "\u2029")]
    [InlineData("ReplyTo", "\r")]
    [InlineData("ReplyTo", "\n")]
    [InlineData("ReplyTo", "\t")]
    [InlineData("ReplyTo", "\u2028")]
    [InlineData("ReplyTo", "\u2029")]
    public void A_control_character_in_a_header_is_refused_without_repeating_its_value(string property, string control)
    {
        var value = $"secret-{property}-value{control}injected";
        var error = Assert.Throws<ArgumentException>(() => With(property, value));
        Assert.Contains(property, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"secret-{property}-value", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("injected", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("ola@example.com", true)]
    [InlineData("Ola@Example.COM", true)]
    [InlineData("kari.nordmann+news@mail.example.org", true)]
    [InlineData("o_la@example.com", true)]
    [InlineData("üser@example.com", false)]
    [InlineData("\U00010428ser@example.com", false)]
    [InlineData("a@exämple.com", true)]
    [InlineData("a@\U00010428xample.com", true)]
    [InlineData("a@c\u037ad.e", false)]
    [InlineData("a@c\uFC5Ed.e", false)]
    [InlineData("a@c\uFC5Fd.e", false)]
    [InlineData("a@c\uFC60d.e", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(" ola@example.com", false)]
    [InlineData("ola@example.com ", false)]
    [InlineData("a@b@c", false)]
    [InlineData("a@b.c,d@e.f", false)]
    [InlineData("a@b.c;d@e.f", false)]
    [InlineData("Ola <a@b.c>", false)]
    [InlineData("\"Ola\" <a@b.c>", false)]
    [InlineData("\"a\"@b.c", false)]
    [InlineData("a b@c.d", false)]
    [InlineData("a@b.c.", false)]
    [InlineData("a..b@c.d", false)]
    [InlineData("a@b..c", false)]
    [InlineData("a@b", false)]
    [InlineData("@b.c", false)]
    [InlineData("a@", false)]
    public void Reply_to_is_null_or_one_plain_address_in_the_initializer_and_with(string? address, bool valid)
    {
        Assert.Equal(valid, EmailMessage.IsValidReplyTo(address));
        if (valid)
        {
            var message = new EmailMessage("ola@example.com", "Subject", "Text") { ReplyTo = address };
            Assert.Equal(address, message.ReplyTo);
            Assert.Equal(address, (message with { ToName = "Ola" }).ReplyTo);
            return;
        }
        var initializer = Assert.Throws<ArgumentException>(() => new EmailMessage("ola@example.com", "Subject", "Text") { ReplyTo = address });
        Assert.Contains("ReplyTo", initializer.Message, StringComparison.Ordinal);
        var existing = new EmailMessage("ola@example.com", "Subject", "Text");
        var with = Assert.Throws<ArgumentException>(() => existing with { ReplyTo = address });
        Assert.Contains("ReplyTo", with.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_reply_to_refusal_does_not_repeat_the_address()
    {
        const string address = "secret-value@bad";
        var error = Assert.Throws<ArgumentException>(() => new EmailMessage("ola@example.com", "Subject", "Text") { ReplyTo = address });
        Assert.Contains("ReplyTo", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(address, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(" Ola@Example.com ", "ola@example.com")]
    [InlineData("a@b_c.com", "a@b_c.com")]
    [InlineData("a@b.com.", "a@b.com.")]
    [InlineData("\"a\"@b.c", "\"a\"@b.c")]
    [InlineData("user@[192.0.2.1]", "user@[192.0.2.1]")]
    public void User_email_normalization_keeps_its_old_answers(string input, string normalized) =>
        Assert.Equal(normalized, UserEmails.Normalize(input));

    [Theory]
    [InlineData("a@b_c.com")]
    [InlineData("a@b.com.")]
    [InlineData("\"a\"@b.c")]
    [InlineData("user@[192.0.2.1]")]
    public void To_keeps_any_account_address_without_the_reply_to_rule(string address)
    {
        Assert.False(EmailMessage.IsValidReplyTo(address));
        var message = new EmailMessage(address, "Subject", "Text");
        Assert.Equal(address, message.To);
        Assert.Equal(address, (message with { To = address }).To);
    }

    [Theory]
    [InlineData("\U00010428ser@example.com", false)]
    [InlineData("a@\U00010428xample.com", true)]
    [InlineData("üser@example.com", false)]
    [InlineData("a@exämple.com", true)]
    public void Reply_to_uses_runes_and_allows_letters_outside_ascii_only_in_the_domain(string address, bool valid)
    {
        Assert.Equal(valid, EmailMessage.IsValidReplyTo(address));
        if (valid)
        {
            var message = new EmailMessage("ola@example.com", "Subject", "Text") { ReplyTo = address };
            Assert.Equal(address, message.ReplyTo);
            return;
        }
        Assert.Throws<ArgumentException>(() => new EmailMessage("ola@example.com", "Subject", "Text") { ReplyTo = address });
    }

    [Fact]
    public async Task The_development_sender_writes_a_reply_to_header()
    {
        var directory = Directory.CreateTempSubdirectory("aronia-email-");
        try
        {
            var sender = new DevelopmentEmailSender(new EmailOptions { Directory = directory.FullName }, TimeProvider.System, new Captured());
            var message = new EmailMessage("ola@example.com", "Hello", "Body") { ReplyTo = "support@example.com" };
            await sender.SendAsync(message, Ct);

            var eml = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(directory.FullName)), Ct);
            Assert.Contains("Reply-To: support@example.com\r\n", eml, StringComparison.Ordinal);
            Assert.Equal("support@example.com", Assert.Single(sender.Sent).ReplyTo);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_private_message_leaves_its_text_out_of_the_log_but_keeps_it_in_Sent_and_the_eml_file()
    {
        var directory = Directory.CreateTempSubdirectory("aronia-email-");
        try
        {
            var logger = new Captured();
            var sender = new DevelopmentEmailSender(new EmailOptions { Directory = directory.FullName }, TimeProvider.System, logger);
            var message = new EmailMessage("ola@example.com", "Contact form", "secret-answer-text") { Private = true };
            Assert.DoesNotContain("secret-answer-text", message.ToString(), StringComparison.Ordinal);
            Assert.Contains("ola@example.com", message.ToString(), StringComparison.Ordinal);
            Assert.Contains("secret-answer-text", new EmailMessage("ola@example.com", "Contact form", "secret-answer-text").ToString(), StringComparison.Ordinal);
            await sender.SendAsync(message, Ct);

            var log = Assert.Single(logger.Lines);
            Assert.Contains("ola@example.com", log, StringComparison.Ordinal);
            Assert.Contains("Contact form", log, StringComparison.Ordinal);
            Assert.Contains("left out", log, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-answer-text", log, StringComparison.Ordinal);
            Assert.Equal("secret-answer-text", Assert.Single(sender.Sent).Text);
            var eml = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(directory.FullName)), Ct);
            Assert.Contains("secret-answer-text", eml, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
