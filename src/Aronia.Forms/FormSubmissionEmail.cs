using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Email;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>The input of the <c>forms.email</c> job: only the submission's id, never an answer or an address.</summary>
public sealed record FormSubmissionEmailInput(Guid Submission);

/// <summary>
/// <c>forms.email</c>: emails one form submission to its stored recipients, one message each. It reads no form
/// content: the title, labels, answers and reply-to's key are stored with the submission and the recipients are in
/// <c>forms_recipients</c>, so an unpublished or deleted form still sends while its recipients are stored. It remembers
/// which recipients got theirs by a submission-keyed hash of the address, so a retry sends only to the rest. A failure
/// that ends records only our reason code and how many recipients missed it, never the mail server's text.
/// </summary>
internal sealed partial class FormSubmissionEmailJob(
    FormsOptions options,
    FormMessagesRegistry messages,
    IConfiguration configuration,
    ILogger<FormSubmissionEmailJob> logger,
    IEmailSender? sender = null,
    EnvironmentState? environment = null) : IJob<FormSubmissionEmailInput>
{
    public const string JobName = "forms.email";

    /// <summary>The most one recipient's send may take.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long one attempt may spend sending, well below the job's own timeout.</summary>
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromMinutes(5);

    /// <summary>A slow mail server stops being tried after this many timeouts in a row in one attempt.</summary>
    internal const int MaxConsecutiveTimeouts = 3;

    public static JobDefinition Definition => new(JobName, null)
    {
        // Eight attempts, spread over about an hour by the scheduler's backoff (30 s doubling).
        MaxAttempts = 8,
        Timeout = TimeSpan.FromMinutes(15),
        Description = "Email a form submission to the form's recipients.",
    };

    public static JsonTypeInfo<FormSubmissionEmailInput> InputType => FormsJsonContext.Default.FormSubmissionEmailInput;

    /// <summary>One run at a time per submission, so one slow mail server doesn't hold up another submission's email.</summary>
    public static string ConcurrencyKey(Guid submission) => $"{JobName}:{submission:D}";

    public async Task<JsonNode?> RunAsync(JobContext context, FormSubmissionEmailInput? input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (input is null || input.Submission == Guid.Empty)
        {
            return Skipped("missingInput");
        }
        var id = input.Submission;
        if (context.Run.Trigger == JobRunTriggers.Manual)
        {
            // A run started by hand has the job's own concurrency key: queue one with the submission's, so it never sends beside a retry.
            var queued = await context.Services.GetRequiredService<IJobQueue>().QueueAsync<FormSubmissionEmailJob, FormSubmissionEmailInput>(
                input, new JobQueueOptions { ConcurrencyKey = ConcurrencyKey(id) }, cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["queued"] = queued.Run.ToString() };
        }
        var now = context.Clock.GetUtcNow();
        FormSubmissionRow? row;
        FormEmailState? state;
        FormRecipientsRow? recipients;
        await using (var read = await context.Storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            row = await read.Forms.GetAsync(id, now, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                // A submission deleted or past its time before its email runs ends the job without an error.
                return Skipped("submissionMissing");
            }
            state = await read.Forms.GetEmailStateAsync(id, cancellationToken).ConfigureAwait(false);
            if (state is { Suppressed: true })
            {
                return Skipped("suppressed");
            }
            if (state is not { PassedOn: true })
            {
                // A submission that was never passed on, such as spam run by hand, sends nothing.
                return Skipped("notPassedOn");
            }
            if (state.Done)
            {
                return Skipped("done");
            }
            recipients = await read.Forms.GetRecipientsAsync(row.FormId, cancellationToken).ConfigureAwait(false);
        }
        if (recipients is null || recipients.Recipients.Count == 0)
        {
            // Recipients are read when the job runs. A form with none gets no email, and nobody is left who missed it.
            if (state.FailureReason is not null || state.SentHashes.Count > 0)
            {
                await using var write = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
                await write.Forms.FinishEmailAsync(id, cancellationToken).ConfigureAwait(false);
                await write.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            return Skipped("noRecipients");
        }
        if (environment is not null && !await environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            return Skipped("restored");
        }
        var linkOnly = options.EmailLinkOnly;
        var origin = configuration["Aronia:Admin:Origin"];
        var link = string.IsNullOrWhiteSpace(origin)
            ? null
            : origin.Trim().TrimEnd('/') + "/admin/forms/" + row.FormId.ToString("D");
        if (linkOnly && link is null)
        {
            throw new InvalidOperationException("Emails with only a link need Aronia:Admin:Origin to be set.");
        }
        var texts = messages.For(row.Locale);
        var replyTo = linkOnly ? null : ReplyTo(row, state.ReplyToKey);
        var deliveredHashes = new HashSet<string>(state.SentHashes, StringComparer.Ordinal);
        var pending = recipients.Recipients
            .Where(recipient => !deliveredHashes.Contains(HashAddress(id, recipient)))
            .ToList();
        var alreadySent = recipients.Recipients.Count - pending.Count;
        var deadline = context.Clock.GetUtcNow() + AttemptLimit;
        var sent = 0;
        var failed = 0;
        var timedOut = 0;
        var consecutiveTimeouts = 0;
        var stoppedAtDeadline = false;
        var stoppedForTimeouts = false;
        // Each attempt starts three recipients further along among those who are left.
        var start = pending.Count == 0 ? 0 : ((context.Run.Attempts - 1) * MaxConsecutiveTimeouts) % pending.Count;
        var ordered = pending.Skip(start).Concat(pending.Take(start)).ToList();
        foreach (var recipient in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sender is null)
            {
                failed++;
                continue;
            }
            if (context.Clock.GetUtcNow() >= deadline)
            {
                stoppedAtDeadline = true;
                break;
            }
            var hash = HashAddress(id, recipient);
            var message = BuildMessage(row, recipient, replyTo, linkOnly, link, texts);
            var (reason, errorType) = await TrySendAsync(sender, message, context.Clock, cancellationToken).ConfigureAwait(false);
            if (reason is not null)
            {
                failed++;
                if (reason == FormEmailFailureReasons.TimedOut)
                {
                    timedOut++;
                    consecutiveTimeouts++;
                }
                else
                {
                    consecutiveTimeouts = 0;
                }
                LogSendFailed(logger, id, reason, errorType!);
                if (consecutiveTimeouts >= MaxConsecutiveTimeouts)
                {
                    // One slow server must not use the whole job: stop trying after a few timeouts in a row, then
                    // retry or record below as the job's own outcome, well before the job's timeout.
                    stoppedForTimeouts = true;
                    break;
                }
                continue;
            }
            consecutiveTimeouts = 0;
            // Remembered after the message went out: a crash in between may send it twice, never lose it.
            await using (var write = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                await write.Forms.RecordEmailSentAsync(id, hash, cancellationToken).ConfigureAwait(false);
                await write.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            deliveredHashes.Add(hash);
            sent++;
        }
        var remaining = recipients.Recipients.Count(recipient => !deliveredHashes.Contains(HashAddress(id, recipient)));
        if (remaining == 0)
        {
            // Everybody got theirs: mark it done and clear the address hashes and any old failure.
            await using var write = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            await write.Forms.FinishEmailAsync(id, cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["sent"] = sent, ["alreadySent"] = alreadySent };
        }
        if (sender is null || failed > 0 || stoppedAtDeadline || stoppedForTimeouts)
        {
            var reason = sender is null
                ? FormEmailFailureReasons.NoSender
                : stoppedForTimeouts || stoppedAtDeadline || (failed > 0 && timedOut == failed)
                    ? FormEmailFailureReasons.TimedOut
                    : FormEmailFailureReasons.SendFailed;
            // Without a sender the inbox says so at once, not after the last attempt.
            if (sender is null || context.Run.Attempts >= Definition.MaxAttempts)
            {
                await using var write = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false);
                await write.Forms.RecordEmailFailureAsync(id, reason, remaining, cancellationToken).ConfigureAwait(false);
                await write.CommitAsync(cancellationToken).ConfigureAwait(false);
                LogFailed(logger, id, reason, remaining);
            }
            // Only our own code and count: the mail server's text may hold addresses.
            throw new InvalidOperationException($"Sending the form submission email failed for {remaining} recipient(s) ({reason}).");
        }
        return new JsonObject { ["sent"] = sent, ["alreadySent"] = alreadySent };
    }

    /// <summary>
    /// The answer to the form's first email input, as one plain address, or null. The key is the one kept with the
    /// submission when it arrived, also for spam. The answer was checked when it was stored, and is checked again
    /// here so a header break could never pass.
    /// </summary>
    private static string? ReplyTo(FormSubmissionRow row, string? storedKey)
    {
        if (string.IsNullOrEmpty(storedKey))
        {
            return null;
        }
        var answer = row.Answers.FirstOrDefault(a => string.Equals(a.Key, storedKey, StringComparison.Ordinal));
        if (answer is null || answer.Values.Count != 1)
        {
            return null;
        }
        var value = answer.Values[0]?.Trim();
        if (string.IsNullOrEmpty(value) || value.Any(char.IsControl) || !EmailMessage.IsValidReplyTo(value))
        {
            return null;
        }
        return value;
    }

    internal static EmailMessage BuildMessage(FormSubmissionRow row, string recipient, string? replyTo, bool linkOnly, string? link, FormMessages texts)
    {
        var title = CleanHeader(row.FormTitle);
        var parts = new List<string>
        {
            FormMessages.Format(texts.EmailIntro, title) + "\n" + FormMessages.Format(texts.EmailSent, FormatSent(row.ReceivedAt)),
        };
        if (!linkOnly)
        {
            foreach (var answer in row.Answers)
            {
                var value = CleanLines(ValueOf(answer, texts));
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }
                var label = CleanLabel(!string.IsNullOrWhiteSpace(answer.Label) ? answer.Label
                    : !string.IsNullOrWhiteSpace(answer.AgreedText) ? answer.AgreedText!
                    : !string.IsNullOrWhiteSpace(answer.Name) ? answer.Name!
                    : answer.Key);
                var lines = new StringBuilder(label);
                foreach (var line in value.Split('\n'))
                {
                    lines.Append('\n').Append("  ").Append(line);
                }
                parts.Add(lines.ToString());
            }
        }
        if (link is not null)
        {
            parts.Add(FormMessages.Format(texts.EmailLink, link));
        }
        var language = CleanHeader(row.Locale);
        return new EmailMessage(recipient, FormMessages.Format(texts.EmailSubject, title), string.Join("\n\n", parts))
        {
            ReplyTo = linkOnly ? null : replyTo,
            Language = language.Length > 0 ? language : null,
            Private = true,
        };
    }

    /// <summary>
    /// The time of the submission in UTC, with UTC named: this model has no time zone for a site.
    /// </summary>
    internal static string FormatSent(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    private static string ValueOf(FormSubmissionAnswer answer, FormMessages texts)
    {
        if (answer.AgreedText is not null)
        {
            return texts.EmailCheckboxYes;
        }
        if (answer.Options.Count > 0)
        {
            return string.Join(", ", answer.Options.Select(option => string.IsNullOrEmpty(option.Label) ? option.Key : option.Label));
        }
        return string.Join(", ", answer.Values);
    }

    /// <summary>
    /// Normalizes every kind of line break to <c>\n</c> and strips control characters except line breaks and tabs.
    /// </summary>
    private static string CleanLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\r':
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                    result.Append('\n');
                    break;
                case '\n' or '\f' or '\u0085' or '\u2028' or '\u2029' or '\u000B':
                    result.Append('\n');
                    break;
                case '\t':
                    result.Append('\t');
                    break;
                default:
                    if (!char.IsControl(c))
                    {
                        result.Append(c);
                    }
                    break;
            }
        }
        return result.ToString();
    }

    /// <summary>A label on one line: line breaks become spaces and control characters are removed.</summary>
    private static string CleanLabel(string? text) =>
        string.Concat(CleanLines(text).Select(c => c == '\n' ? ' ' : c)).Trim();

    /// <summary>
    /// Control characters and Unicode line or paragraph separators become spaces in a header; direction marks and
    /// other invisible formatting characters are dropped.
    /// </summary>
    private static string CleanHeader(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsControl(c) || c is '\u2028' or '\u2029')
            {
                result.Append(' ');
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format || c is '\u200C' or '\u200D')
            {
                result.Append(c);
            }
        }
        return result.ToString().Trim();
    }

    /// <summary>The address's hash, keyed by the submission's id so one address never has the same hash in two submissions.</summary>
    internal static string HashAddress(Guid submissionId, string address)
    {
        var normalized = Aronia.Operations.Users.UserEmails.Normalize(address) ?? address.Trim().ToLowerInvariant();
        var key = Encoding.UTF8.GetBytes(submissionId.ToString("D"));
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types",
        Justification = "Any failure of the sender is one reason code of ours; the sender's text may hold addresses.")]
    private async ValueTask<(string? Reason, string? ErrorType)> TrySendAsync(IEmailSender sender, EmailMessage message, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(SendTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await sender.SendAsync(message, linked.Token).AsTask().WaitAsync(linked.Token).ConfigureAwait(false);
            return (null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping or the run was cancelled: that run is taken up again and is not a failure.
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // A cancellation that isn't the caller's and a sender's own timeout are both timeouts.
            return (FormEmailFailureReasons.TimedOut, ex.GetType().Name);
        }
        catch (Exception ex)
        {
            // The sender's exception may name the address or the message. Only its type is logged.
            return (FormEmailFailureReasons.SendFailed, ex.GetType().Name);
        }
    }

    private static JsonObject Skipped(string reason) => new() { ["skipped"] = reason };

    [LoggerMessage(Level = LogLevel.Warning, Message = "The email for form submission {Submission} failed for a recipient ({Reason}, {ErrorType}).")]
    private static partial void LogSendFailed(ILogger logger, Guid submission, string reason, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The email for form submission {Submission} failed for good for {Recipients} recipient(s) ({Reason}).")]
    private static partial void LogFailed(ILogger logger, Guid submission, string reason, int recipients);
}

/// <summary>
/// Warns at startup when a form has recipients and this host has no email sender: the inbox says so too, but nobody
/// would see it until they opened the inbox.
/// </summary>
internal sealed partial class FormEmailStartup(IStorage storage, ILogger<FormEmailStartup> logger, IEmailSender? sender = null) : Webhooks.IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (sender is not null)
        {
            return;
        }
        await using var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var forms = await read.Forms.FormsWithRecipientsAsync(cancellationToken).ConfigureAwait(false);
        if (forms.Count > 0)
        {
            LogNoSender(logger);
        }
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Some forms have recipients, but this host has no email sender, so their submissions are not emailed. Configure Aronia:Email (for example Aronia:Email:From and Aronia:Email:Smtp).")]
    private static partial void LogNoSender(ILogger logger);
}
