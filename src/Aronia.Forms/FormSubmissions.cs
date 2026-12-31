using Microsoft.Extensions.Logging;
using Aronia.Content;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>
/// The one service that receives a form submission, in process: the HTTP endpoint and a Razor site in the same host
/// both call <see cref="SubmitAsync"/>. It reads the form as published now (or in a preview), checks the answers,
/// runs the spam checks, computes the time the submission is kept, and stores it once per id.
/// </summary>
public sealed partial class FormSubmissions(
    SiteReaders readers,
    SchemaRegistry registry,
    IStorage storage,
    TimeProvider clock,
    FormInputChecker checker,
    FormsOptions options,
    IEnumerable<IFormSpamCheck> spamChecks,
    ILogger<FormSubmissions> logger,
    EventCatalog catalog,
    JobQueue jobQueue,
    JobScheduler scheduler,
    AccessOptions access,
    EnvironmentState? environment = null)
{
    /// <summary>The most a spam check may take; after that it counts as not spam. Internal so tests can make it short.</summary>
    internal static TimeSpan SpamCheckTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The most bytes a submission's body may have.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    private readonly IReadOnlyList<IFormSpamCheck> _spamChecks = [.. spamChecks];

    private sealed record FoundForm(SiteReader Reader, EntryRead<FormEntry> Read);

    /// <summary>
    /// Receives one submission. Never puts an answer or the visitor's address in a problem, exception, metric or log.
    /// Unlike the HTTP endpoint, an in-process caller is outside the rate limit, the 256 KiB body limit and the
    /// request text lengths: it applies what it needs itself.
    /// </summary>
    public async ValueTask<FormSubmissionResult> SubmitAsync(FormSubmissionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        // A model without the package's form type, or a site its [AllowedIn] leaves out, has no form before any read.
        if (!CanHaveForm(request.Site))
        {
            return FormSubmissionResult.Unavailable;
        }
        var now = clock.GetUtcNow();
        // Only a missing or null preview token is not a preview: an empty string is an invalid token.
        var preview = request.PreviewToken is not null;
        if (!preview)
        {
            // A repeat of an id still within its time gets the first result before anything is checked again, also when
            // the form changed or went away since.
            FormSubmissionRow? existing = null;
            await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
            {
                existing = await read.Forms.GetAsync(request.Id, now, cancellationToken).ConfigureAwait(false);
            }
            if (existing is not null)
            {
                if (!string.Equals(existing.Site, request.Site, StringComparison.Ordinal) || existing.FormId != request.Form)
                {
                    return FormSubmissionResult.Unavailable;
                }
                return FormSubmissionResult.Sent(existing.SuccessMessage, existing.SuccessPage, stored: true);
            }
        }

        var foundForm = await ReadFormAsync(request, cancellationToken).ConfigureAwait(false);
        if (foundForm is null)
        {
            return FormSubmissionResult.Unavailable;
        }
        var form = foundForm.Read.Entry;
        var (answers, problems) = BuildAnswers(form, request.Answers, request.Locale, cancellationToken);
        if (problems.Count > 0)
        {
            return FormSubmissionResult.WithProblems(problems);
        }
        // The page after sending is used only when it is live in the visitor's language and the visitor may see it.
        // Otherwise the form's own message is shown, and without one the built-in sent message.
        var successMessage = string.IsNullOrWhiteSpace(form.SuccessMessage) ? checker.Messages.For(request.Locale).Sent : form.SuccessMessage!;
        var successPage = await SuccessPageAsync(foundForm.Reader, form, request.Locale, cancellationToken).ConfigureAwait(false);
        if (preview)
        {
            // Everything is checked and nothing is stored or sent on: no spam check is asked, as it may call outside.
            return FormSubmissionResult.Sent(successMessage, successPage, stored: false);
        }

        var spam = await IsSpamAsync(request, form, cancellationToken).ConfigureAwait(false);
        var normalDeleteAt = now.AddDays(options.RetentionDaysFor(form.RetentionDays, spam: false));
        var deleteAt = now.AddDays(options.RetentionDaysFor(form.RetentionDays, spam));
        var row = new FormSubmissionRow(
            request.Id, request.Site, request.Locale, request.Form, form.Title, answers,
            now, deleteAt, normalDeleteAt, spam, null, null, successMessage, successPage)
        {
            Summary = FormSummaryBuilder.Of(answers),
        };
        FormSubmissionRow stored;
        try
        {
            await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
            var result = await session.Forms.StoreOnceAsync(row, cancellationToken).ConfigureAwait(false);
            stored = result.Submission;
            if (result.IsNew)
            {
                // The event and the email job are written in the transaction that stores the submission, and only when
                // this call stored it: a repeat of the id passes it on no more.
                var outbound = environment is null || await environment.AllowsOutboundAsync(session, cancellationToken).ConfigureAwait(false);
                var actor = Actor.ForCode(FormPassOn.ActorName, access);
                var jobs = jobQueue.In(session, null, actor.ToRef());
                await FormPassOn.PassOnAsync(session, catalog, jobs, actor, stored, outbound, now, cancellationToken).ConfigureAwait(false);
                if (FirstEmailKey(form) is { } replyToKey)
                {
                    // Keep what reply-to reads, also for spam, so removing the input later doesn't change the address.
                    await session.Forms.SetReplyToKeyAsync(stored.Id, replyToKey, cancellationToken).ConfigureAwait(false);
                }
            }
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            scheduler.Wake();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The exception's message could quote a value written; only its type is safe to log.
            LogStoreFailed(logger, ex.GetType().Name);
            throw Fail.Unavailable(UnavailableReason.DatabaseUnavailable,
                "The submission could not be stored.",
                "Send it again in a moment. Nothing of the answers is kept unless it was stored.");
        }
        // A concurrent post of the same id for another site or form returns that row: it is not this submission's repeat.
        if (!string.Equals(stored.Site, request.Site, StringComparison.Ordinal) || stored.FormId != request.Form)
        {
            return FormSubmissionResult.Unavailable;
        }
        return FormSubmissionResult.Sent(stored.SuccessMessage, stored.SuccessPage, stored: true);
    }

    /// <summary>Whether this host's model has the package's form type and the site allows it.</summary>
    private bool CanHaveForm(string siteId)
    {
        if (registry.FindServedSite(siteId) is not { } site)
        {
            return false;
        }
        var formInfo = registry.Model.Types.FirstOrDefault(type => type.Key == "form");
        var codeType = registry.View.Schema.FindType("form");
        var readType = registry.View.ReadSchema.FindType("form");
        return formInfo is not null && typeof(FormEntry).IsAssignableFrom(formInfo.ClrType)
            && codeType is not null && readType is not null && codeType.AllowedIn(site.Id) && readType.AllowedIn(site.Id);
    }

    /// <summary>The form as published now (or in the preview), in exactly the language asked, or null when it isn't available.</summary>
    private async ValueTask<FoundForm?> ReadFormAsync(FormSubmissionRequest request, CancellationToken cancellationToken)
    {
        // A site or locale the host doesn't serve is unavailable, with no message naming the site's locales.
        if (registry.FindServedSite(request.Site) is not { } site || !site.Locales.Contains(request.Locale, StringComparer.Ordinal))
        {
            return null;
        }
        // A form belongs to one site: a shared form or another site's form isn't available here.
        await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var head = (await read.Content.GetEntryHeadsAsync([request.Form], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(request.Form);
            if (head is null || !string.Equals(head.Type, "form", StringComparison.Ordinal) || !string.Equals(head.SiteId, request.Site, StringComparison.Ordinal))
            {
                return null;
            }
        }
        // An empty preview token is present but invalid, so it is unavailable and stores nothing.
        if (request.PreviewToken is { Length: 0 })
        {
            return null;
        }
        var visitorGroups = request.PreviewToken is not null ? null : request.VisitorGroups;
        try
        {
            var reader = await readers.OpenAsync(new ReadRequest
            {
                Site = request.Site,
                Locale = request.Locale,
                VisitorGroups = visitorGroups,
                PreviewToken = request.PreviewToken,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var read = await reader.EntryAsync<FormEntry>(request.Form, cancellationToken: cancellationToken).ConfigureAwait(false);
            // A fallback language is not the language posted: a form missing in it isn't available.
            return read is not null && string.Equals(read.Locale, request.Locale, StringComparison.Ordinal) ? new FoundForm(reader, read) : null;
        }
        catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.NotFound or ProblemCode.Refused or ProblemCode.Unauthenticated)
        {
            // Another site's form, unpublished, not in the language, or not admitted to the visitor: the same answer, with no reason.
            return null;
        }
    }

    /// <summary>
    /// The URL of the form's page after sending, when it is live on the site in the visitor's language and the visitor
    /// may see it; null otherwise.
    /// </summary>
    private async ValueTask<string?> SuccessPageAsync(SiteReader reader, FormEntry form, string locale, CancellationToken cancellationToken)
    {
        if (form.SuccessPage is not { } reference || reference.Id == Guid.Empty)
        {
            return null;
        }
        // A site with no page type, or none allowed in this site, has no page the form could send the visitor to.
        var schema = reader.Scope.View?.ReadSchema ?? registry.ReadSchema;
        var site = reader.Scope.Site;
        if (!registry.Model.Types.Any(t => typeof(IPage).IsAssignableFrom(t.ClrType)
            && schema.FindType(t.Key) is { CanBeEntry: true } type && type.AllowedIn(site.Id)))
        {
            return null;
        }
        try
        {
            var read = await reader.EntryAsync<IPage>(reference.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
            return read is not null && string.Equals(read.Locale, locale, StringComparison.Ordinal) && !string.IsNullOrEmpty(read.Url)
                ? read.Url : null;
        }
        catch (ProblemException ex) when (ex.Problem.Code is ProblemCode.NotFound or ProblemCode.Refused or ProblemCode.Unauthenticated)
        {
            // Not live or not admitted to the visitor: the form's message is used instead.
            return null;
        }
    }

    /// <summary>
    /// Checks the form's inputs against the posted answers, dropping answers to inputs that no longer exist and removing
    /// preview marks first. Returns the answers to store and the problems by input key (an empty map when all pass).
    /// </summary>
    private (IReadOnlyList<FormSubmissionAnswer> Answers, Dictionary<string, string> Problems) BuildAnswers(FormEntry form,
        IReadOnlyDictionary<string, FormAnswer> posted, string locale, CancellationToken cancellationToken)
    {
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        var answers = new List<FormSubmissionAnswer>();
        foreach (var component in form.Inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = component.Value;
            if (input is null or RichTextInput)
            {
                continue;
            }
            var key = component.Key ?? "";
            var answer = posted.TryGetValue(key, out var raw) ? Clean(raw) : new FormAnswer([]);
            string? problem;
            try
            {
                problem = checker.Check(input, answer, locale);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A site's own input check threw. Its message could hold the answer, so only the input and exception types are logged.
                LogInputCheckFailed(logger, input.GetType().Name, ex.GetType().Name);
                throw new ProblemException(new Problem
                {
                    Code = ProblemCode.Internal,
                    Title = "Something went wrong",
                    Detail = "An unexpected error occurred. It has been logged with the trace id below.",
                });
            }
            if (problem is not null)
            {
                problems[key] = problem;
                continue;
            }
            if (input is CheckboxInput)
            {
                if (answer.IsChecked == true)
                {
                    answers.Add(new FormSubmissionAnswer(key, input.Label, NameOf(input), answer.Values, [], input.Label));
                }
                continue;
            }
            if (answer.IsEmpty)
            {
                continue;
            }
            // Stored as the visitor wrote it, with preview marks already removed: no trimming, phone formatting or
            // line-ending changes.
            answers.Add(new FormSubmissionAnswer(key, input.Label, NameOf(input), answer.Values, OptionsOf(input, answer), null));
        }
        return (answers, problems);
    }

    private static void ValidateRequest(FormSubmissionRequest request)
    {
        if (request.Id == Guid.Empty || request.Form == Guid.Empty)
        {
            throw Fail.Usage(UsageReason.BadInput, "'id' and 'form' are non-empty UUIDs.",
                "Send a new UUID for the submission's id and the form's id.");
        }
        if (request.Answers is null)
        {
            throw Fail.Usage(UsageReason.BadInput, "'answers' is an object of answers by input key.");
        }
        if (!FormText.IsUsable(request.Site) || !FormText.IsUsable(request.Locale) || !FormText.IsUsable(request.Page)
            || !FormText.IsUsable(request.Hidden) || !FormText.IsUsable(request.PreviewToken))
        {
            throw Fail.Usage(UsageReason.BadInput, "The submission has characters that can't be used.",
                "Send text without NUL or an unpaired surrogate.");
        }
        foreach (var key in request.Answers.Keys)
        {
            if (key.Length is 0 or > 200 || !FormText.IsUsable(key))
            {
                throw Fail.Usage(UsageReason.BadInput, "An answer's input key has characters that can't be used.",
                    "Send each answer under the key of an input of the form.");
            }
        }
    }

    private static FormAnswer Clean(FormAnswer answer) => new([.. answer.Values.Select(Stega.Unmark)]);

    private static string? FirstEmailKey(FormEntry form)
    {
        foreach (var component in form.Inputs)
        {
            if (component.Value is EmailInput)
            {
                return component.Key is { Length: > 0 } key ? key : null;
            }
        }
        return null;
    }

    private static string? NameOf(IFormInput input) => string.IsNullOrWhiteSpace(input.Name) ? null : input.Name.Trim();

    private static IReadOnlyList<FormSubmissionOption> OptionsOf(IFormInput input, FormAnswer answer)
    {
        var choices = input switch
        {
            ChoiceInput choice => choice.Options,
            MultipleChoiceInput multiple => multiple.Options,
            _ => null,
        };
        if (choices is null)
        {
            return [];
        }
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in choices)
        {
            if (option.Value is not null && !string.IsNullOrEmpty(option.Key))
            {
                labels[option.Key] = option.Value.Label;
            }
        }
        var chosen = new List<FormSubmissionOption>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in answer.Values)
        {
            var key = value.Trim();
            if (key.Length > 0 && seen.Add(key) && labels.TryGetValue(key, out var label))
            {
                chosen.Add(new FormSubmissionOption(key, label));
            }
        }
        return chosen;
    }

    /// <summary>
    /// The hidden input, then every registered spam check. A check that throws or takes more than five seconds counts as
    /// not spam. The exception's message is never logged: it could hold an answer.
    /// </summary>
    private async ValueTask<bool> IsSpamAsync(FormSubmissionRequest request, FormEntry form, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.Hidden))
        {
            return true;
        }
        // Only the form's current inputs reach the check, with preview marks removed, as for storage.
        var answers = new Dictionary<string, FormAnswer>(StringComparer.Ordinal);
        foreach (var component in form.Inputs)
        {
            if (component.Value is null or RichTextInput)
            {
                continue;
            }
            var key = component.Key ?? "";
            answers[key] = request.Answers.TryGetValue(key, out var raw) ? Clean(raw) : new FormAnswer([]);
        }
        var context = new FormSpamCheckContext
        {
            SubmissionId = request.Id,
            Form = request.Form,
            FormTitle = form.Title,
            Site = request.Site,
            Locale = request.Locale,
            Page = FormText.Page(request.Page),
            Hidden = request.Hidden,
            Answers = answers,
            VisitorAddress = request.VisitorAddress,
        };
        if (_spamChecks.Count == 0)
        {
            return false;
        }
        var limit = SpamCheckTimeout > TimeSpan.Zero ? SpamCheckTimeout : TimeSpan.FromSeconds(5);
        // One limit for all checks, started together: one that says spam decides at once, and one that fails or
        // isn't done in time counts as not spam without hiding another's spam.
        using var timeout = new CancellationTokenSource(limit, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        // Read before the checks start: one that starts after another decided would find the source disposed.
        var stopping = linked.Token;
        var pending = new List<(string Name, Task<bool> Task)>(_spamChecks.Count);
        foreach (var check in _spamChecks)
        {
            var name = check.GetType().Name;
            Task<bool> task;
            try
            {
                // Started on the thread pool: even a check that blocks synchronously before its first await can't hold
                // the request past the limit.
                task = Task.Run(() => check.IsSpamAsync(context, stopping).AsTask(), CancellationToken.None);
            }
            catch (Exception ex)
            {
                LogSpamCheckFailed(logger, name, ex.GetType().Name);
                continue;
            }
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            pending.Add((name, task));
        }
        if (pending.Count == 0)
        {
            return false;
        }
        var stop = Task.Delay(Timeout.InfiniteTimeSpan, stopping);
        while (pending.Count > 0)
        {
            await Task.WhenAny(pending.Select(check => (Task)check.Task).Append(stop)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var completed = pending.Where(check => check.Task.IsCompleted).ToList();
            if (completed.Count == 0)
            {
                // The shared limit ran out: every check still running counts as not spam.
                foreach (var check in pending)
                {
                    LogSpamCheckFailed(logger, check.Name, "timed out");
                }
                await linked.CancelAsync().ConfigureAwait(false);
                return false;
            }
            foreach (var check in completed)
            {
                pending.Remove(check);
                try
                {
                    if (await check.Task.ConfigureAwait(false))
                    {
                        await linked.CancelAsync().ConfigureAwait(false);
                        return true;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    LogSpamCheckFailed(logger, check.Name, "timed out");
                }
                catch (Exception ex)
                {
                    LogSpamCheckFailed(logger, check.Name, ex.GetType().Name);
                }
            }
        }
        await linked.CancelAsync().ConfigureAwait(false);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The form spam check {Check} failed ({Error}) and counts as not spam.")]
    private static partial void LogSpamCheckFailed(ILogger logger, string check, string error);

    [LoggerMessage(Level = LogLevel.Error, Message = "A form input check of {Input} failed ({ErrorType}); nothing of the answer is logged.")]
    private static partial void LogInputCheckFailed(ILogger logger, string input, string errorType);

    [LoggerMessage(Level = LogLevel.Error, Message = "Storing a form submission failed ({ErrorType}); nothing of the answers is logged.")]
    private static partial void LogStoreFailed(ILogger logger, string errorType);
}
