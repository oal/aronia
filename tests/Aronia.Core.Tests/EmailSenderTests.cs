using Microsoft.Extensions.Logging;
using Aronia.Email;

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
    [InlineData("ToName", "\r")]
    [InlineData("ToName", "\n")]
    [InlineData("ToName", "\t")]
    [InlineData("Subject", "\r")]
    [InlineData("Subject", "\n")]
    [InlineData("Subject", "\t")]
    [InlineData("Language", "\r")]
    [InlineData("Language", "\n")]
    [InlineData("Language", "\t")]
    [InlineData("ReplyTo", "\r")]
    [InlineData("ReplyTo", "\n")]
    [InlineData("ReplyTo", "\t")]
    public void A_control_character_in_a_header_is_refused_without_repeating_its_value(string property, string control)
    {
        var value = $"secret-{property}-value{control}injected";
        var error = Assert.Throws<ArgumentException>(() => With(property, value));
        Assert.Contains(property, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"secret-{property}-value", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("injected", error.Message, StringComparison.Ordinal);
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
