using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Aronia.Email;

/// <summary>A plain-text email to one address (invitations, recovery links and notices about a user's sign-in methods).</summary>
public sealed record EmailMessage
{
    public EmailMessage(string To, string Subject, string Text)
    {
        this.To = To;
        this.Subject = Subject;
        this.Text = Text;
    }

    /// <summary>The recipient's address.</summary>
    public string To { get; init => field = Check(value, nameof(To)); }

    /// <summary>The subject.</summary>
    public string Subject { get; init => field = Check(value, nameof(Subject)); }

    /// <summary>The plain-text body.</summary>
    public string Text { get; init; }

    /// <summary>The recipient's name, when known.</summary>
    public string? ToName { get; init => field = CheckNullable(value, nameof(ToName)); }

    /// <summary>The address a reply goes to, when it differs from <see cref="To"/>: null, or one plain address.</summary>
    public string? ReplyTo { get; init => field = CheckReplyTo(value); }

    /// <summary>The language it is written in (<c>en</c>, <c>nb</c>), sent as <c>Content-Language</c>; null when not said.</summary>
    public string? Language { get; init => field = CheckNullable(value, nameof(Language)); }

    /// <summary>Whether the text mustn't be logged (a form's answers, for example). Sent and kept as usual.</summary>
    public bool Private { get; init; }

    /// <summary>Whether an address can be set as <see cref="ReplyTo"/>: null, or exactly one plain address with no display name or list.</summary>
    public static bool IsValidReplyTo(string? address) => address is null || IsPlainAddress(address);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("To = ").Append(To);
        builder.Append(", Subject = ").Append(Subject);
        if (!Private)
        {
            builder.Append(", Text = ").Append(Text);
        }
        builder.Append(", ToName = ").Append(ToName);
        builder.Append(", ReplyTo = ").Append(ReplyTo);
        builder.Append(", Language = ").Append(Language);
        builder.Append(", Private = ").Append(Private);
        return true;
    }

    private static bool IsHeaderBreak(char c) => char.IsControl(c) || c is '\u2028' or '\u2029';

    private static string Check(string? value, string property) =>
        value?.Any(IsHeaderBreak) == true
            ? throw new ArgumentException($"The email's {property} can't contain a line break or another control character.", property)
            : value!;

    private static string? CheckNullable(string? value, string property) =>
        value is null ? null : Check(value, property);

    private static string? CheckReplyTo(string? value)
    {
        if (value is null)
        {
            return null;
        }
        _ = Check(value, nameof(ReplyTo));
        return IsPlainAddress(value)
            ? value
            : throw new ArgumentException("The email's ReplyTo must be one plain email address, with no display name or list.", nameof(ReplyTo));
    }

    /// <summary>
    /// Exactly one plain address (<c>name@example.com</c>): one <c>@</c>, no display name or list, a dotted domain,
    /// and only characters a mail parser reads as an <c>addr-spec</c>. The local part is ASCII, since it is sent as
    /// written without SMTPUTF8. The domain may have letters outside ASCII, which are written as punycode, unless its
    /// compatibility normal form has whitespace, which would make the header more than one address.
    /// </summary>
    private static bool IsPlainAddress(string? email)
    {
        if (email is not { Length: > 2 and <= 254 })
        {
            return false;
        }
        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1)
        {
            return false;
        }
        var local = email[..at];
        var domain = email[(at + 1)..];
        if (local[0] == '.' || local[^1] == '.' || local.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (var rune in local.EnumerateRunes())
        {
            if (rune.Value > 0x7F)
            {
                return false;
            }
            var c = (char)rune.Value;
            if (!(char.IsAsciiLetterOrDigit(c) || ".!#$%&'*+-/=?^_`{|}~".Contains(c)))
            {
                return false;
            }
        }
        var labels = domain.Split('.');
        if (labels.Length < 2)
        {
            return false;
        }
        foreach (var label in labels)
        {
            if (label.Length == 0 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }
            foreach (var rune in label.EnumerateRunes())
            {
                if (rune.Value <= 0x7F)
                {
                    var c = (char)rune.Value;
                    if (!(char.IsAsciiLetterOrDigit(c) || c == '-'))
                    {
                        return false;
                    }
                }
                else if (!IsLetterOrDigitOrMark(rune))
                {
                    return false;
                }
            }
        }
        return !domain.Normalize(NormalizationForm.FormKC).Any(char.IsWhiteSpace);
    }

    private static bool IsLetterOrDigitOrMark(Rune rune) =>
        Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
}

/// <summary>
/// Sends email (docs/spec/09-security.md#identity, 10-platform.md): invitations and recovery links. The domain core
/// sends through this; <see cref="DevelopmentEmailSender"/> logs (and keeps) messages in development and tests, and
/// <c>Aronia.Identity</c> brings an SMTP sender (<c>Aronia:Email:Smtp</c>). A send that throws fails the operation that
/// sent it.
/// </summary>
public interface IEmailSender
{
    ValueTask SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary><c>Aronia:Email</c>: who mail comes from, and which sender sends it.</summary>
public sealed class EmailOptions
{
    /// <summary>The From address, optionally with a name (<c>Aronia &lt;no-reply@example.com&gt;</c>). Required for SMTP.</summary>
    public string? From { get; set; }

    /// <summary>
    /// <c>development</c> (log the message and keep it in memory, and write it to <see cref="Directory"/> when set) or
    /// <c>smtp</c> (<see cref="Smtp"/>). Default: <c>smtp</c> when an SMTP host is set, else <c>development</c> in a
    /// development environment, else none (invitations and recovery are then unavailable).
    /// </summary>
    public string? Sender { get; set; }

    /// <summary>The development sender writes each message here as a <c>.eml</c> file, when set.</summary>
    public string? Directory { get; set; }

    public SmtpOptions Smtp { get; set; } = new();
}

/// <summary><c>Aronia:Email:Smtp</c>: an SMTP server (a relay, or a provider's SMTP endpoint).</summary>
public sealed class SmtpOptions
{
    public string? Host { get; set; }

    /// <summary>Default 587 (submission with STARTTLS); 465 for implicit TLS.</summary>
    public int Port { get; set; } = 587;

    /// <summary>
    /// <c>auto</c> (the default: implicit TLS on 465, else STARTTLS, required except to a relay on loopback),
    /// <c>starttls</c> (required), <c>tls</c> (implicit) or <c>none</c> (plain text: a relay in the same private network only).
    /// </summary>
    public string Security { get; set; } = "auto";

    public string? UserName { get; set; }

    /// <summary>Keep it in user secrets or the environment.</summary>
    public string? Password { get; set; }

    /// <summary>How long a send may take. Default 30 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The development sender: each message goes to the log (at Information, links included, so it is for development
/// only), is kept in memory (<see cref="Sent"/>, the last 100, which tests read), and is written to
/// <c>Aronia:Email:Directory</c> as a <c>.eml</c> file when that is set.
/// </summary>
public sealed partial class DevelopmentEmailSender(EmailOptions options, TimeProvider clock, ILogger<DevelopmentEmailSender> logger) : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    /// <summary>The messages sent, oldest first (at most the last 100).</summary>
    public IReadOnlyList<EmailMessage> Sent => [.. _sent];

    public async ValueTask SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        _sent.Enqueue(message);
        while (_sent.Count > 100)
        {
            _sent.TryDequeue(out _);
        }
        if (message.Private)
        {
            Log.SentPrivate(logger, message.To, message.Subject);
        }
        else
        {
            Log.Sent(logger, message.To, message.Subject, message.Text);
        }
        if (options.Directory is { Length: > 0 } directory)
        {
            System.IO.Directory.CreateDirectory(directory);
            var now = clock.GetUtcNow();
            var name = $"{now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.eml";
            var eml = new StringBuilder()
                .Append("Date: ").Append(now.ToString("r", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n")
                .Append("From: ").Append(options.From ?? "aronia@localhost").Append("\r\n")
                .Append("To: ").Append(message.To).Append("\r\n")
                .Append(message.ReplyTo is { } replyTo ? $"Reply-To: {replyTo}\r\n" : "")
                .Append("Subject: ").Append(message.Subject).Append("\r\n")
                .Append(message.Language is { } language ? $"Content-Language: {language}\r\n" : "")
                .Append("Content-Type: text/plain; charset=utf-8\r\n\r\n")
                .Append(message.Text.ReplaceLineEndings("\r\n"));
            await File.WriteAllTextAsync(Path.Combine(directory, name), eml.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Email (development sender) to {To}: {Subject}\n{Text}")]
        public static partial void Sent(ILogger logger, string to, string subject, string text);

        [LoggerMessage(Level = LogLevel.Information, Message = "Email (development sender) to {To}: {Subject}\n(the text was left out: the message is private)")]
        public static partial void SentPrivate(ILogger logger, string to, string subject);
    }
}
