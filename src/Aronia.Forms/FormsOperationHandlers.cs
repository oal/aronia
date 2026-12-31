using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Aronia.Content;
using Aronia.Email;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Forms;

internal static class FormsOperationSupport
{
    public static ProblemException FormNotFound(Guid form) =>
        Fail.NotFound(NotFoundReason.Entry, $"There is no form '{form}'.", "List the forms with forms.list.");

    public static ProblemException SubmissionNotFound(Guid submission) =>
        Fail.NotFound(NotFoundReason.Submission, $"There is no submission '{submission}'.", "Check the form and the submission's id.");

    public static bool IsLive(IReadOnlyDictionary<Guid, IReadOnlyList<LiveDocumentRow>> documents, Guid form, DateTimeOffset now) =>
        documents.TryGetValue(form, out var rows) && rows.Any(r =>
            (r.InvariantUntil is null || r.InvariantUntil > now) && (r.LocaleUntil is null || r.LocaleUntil > now));

    /// <summary>The actor who handled a submission as a view with its display name, from the one id the row keeps.</summary>
    public static ActorView? ActorOf(string? id, ActorNames names)
    {
        if (id is null)
        {
            return null;
        }
        var kind = id.StartsWith(Actor.CodePrefix, StringComparison.Ordinal) ? ActorKind.System
            : id.StartsWith("service:", StringComparison.Ordinal) ? ActorKind.Service
            : ActorKind.User;
        return names.View(new ActorRef(kind, id, null));
    }

    /// <summary>The reason always; how many recipients missed it only with whole-form access.</summary>
    public static FormEmailFailure? Failure(FormEmailFailure? failure, bool whole) =>
        failure is null ? null : whole ? failure : failure with { Recipients = null };

    public static FormSubmissionSummary Summary(FormSubmissionRow row, ActorNames names, FormEmailFailure? emailFailure) =>
        new(row.Id, row.FormId, row.Site, row.FormTitle, row.Locale, row.ReceivedAt, row.DeleteAt, row.Spam, row.Handled,
            ActorOf(row.HandledBy, names), row.HandledAt, row.Summary, emailFailure);

    public static FormSubmissionView View(FormSubmissionRow row, ActorNames names, FormEmailFailure? emailFailure) =>
        new(row.Id, row.FormId, row.Site, row.Locale, row.FormTitle, row.Answers, row.ReceivedAt, row.DeleteAt, row.Spam, row.Handled,
            ActorOf(row.HandledBy, names), row.HandledAt, row.SuccessMessage, row.SuccessPage, row.Summary, emailFailure);

    /// <summary>The active forms of the sites the actor reads, read in pages from the content store.</summary>
    public static async ValueTask<List<EntryFindRow>> ActiveFormsAsync(OperationContext ctx, CancellationToken ct)
    {
        var result = new List<EntryFindRow>();
        EntryFindPosition? after = null;
        const int Page = 1_000;
        while (true)
        {
            var rows = await ctx.Content.FindEntriesAsync(new EntryFindQuery(null, Page)
            {
                Types = [FormAccess.FormType],
                ReadableSites = ctx.Actor.ReadableSites,
                Deleted = false,
                Sort = EntrySorts.CreatedAt,
                Descending = true,
                After = after,
            }, ct).ConfigureAwait(false);
            result.AddRange(rows);
            if (rows.Count < Page)
            {
                return result;
            }
            var last = rows[^1];
            after = new EntryFindPosition(last.CreatedAt, null, last.Id);
        }
    }
}

/// <summary>Keyset cursors of forms.listSubmissions: base64url of the form, the filters, the received time and the submission id.</summary>
internal static class FormSubmissionCursor
{
    public static string Encode(Guid form, bool? spam, bool? handled, FormSubmissionPosition position)
    {
        var text = string.Create(CultureInfo.InvariantCulture,
            $"v1|{form:D}|{Flag(spam)}|{Flag(handled)}|{position.ReceivedAt.UtcTicks}|{position.Id:D}");
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
    }

    private static string Flag(bool? value) => value is null ? "n" : value.Value ? "1" : "0";

    private static bool? ReadFlag(string value, out bool ok)
    {
        ok = true;
        switch (value)
        {
            case "n": return null;
            case "1": return true;
            case "0": return false;
            default: ok = false; return null;
        }
    }

    public static FormSubmissionPosition? Decode(string? cursor, Guid form, bool? spam, bool? handled)
    {
        if (cursor is null)
        {
            return null;
        }
        if (!Base64Url.IsValid(cursor))
        {
            throw Bad();
        }
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
        }
        catch (FormatException)
        {
            throw Bad();
        }
        var parts = text.Split('|');
        if (parts.Length != 6 || parts[0] != "v1" || !Guid.TryParseExact(parts[1], "D", out var cursorForm) || cursorForm != form)
        {
            throw Bad();
        }
        var cursorSpam = ReadFlag(parts[2], out var spamOk);
        var cursorHandled = ReadFlag(parts[3], out var handledOk);
        if (!spamOk || !handledOk || cursorSpam != spam || cursorHandled != handled
            || !long.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || !Guid.TryParseExact(parts[5], "D", out var id))
        {
            throw Bad();
        }
        try
        {
            return new FormSubmissionPosition(new DateTimeOffset(ticks, TimeSpan.Zero), id);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw Bad();
        }
    }

    private static ProblemException Bad() =>
        Fail.Usage(UsageReason.BadCursor, "The cursor isn't one forms.listSubmissions gave out for this form and these filters.",
            "Pass the 'next' of the previous page, unchanged, with the same input.",
            [new ProblemError("/cursor", "badCursor", "not a cursor of this list")]);
}

internal sealed class ListFormsHandler(FormAccess access, IEmailSender? sender = null) : IOperationHandler<ListForms, FormList>
{
    public async ValueTask<FormList> Handle(ListForms op, OperationContext ctx, CancellationToken ct)
    {
        var active = await FormsOperationSupport.ActiveFormsAsync(ctx, ct).ConfigureAwait(false);
        var activeIds = active.Select(r => r.Id).ToList();
        var heads = activeIds.Count == 0
            ? new Dictionary<Guid, EntryHead>()
            : (await ctx.Content.GetEntryHeadsAsync(activeIds, ct).ConfigureAwait(false));
        var inputs = activeIds.Count == 0
            ? new Dictionary<Guid, EntryInputs>()
            : (await ctx.Content.GetEntryInputsAsync(activeIds, ct).ConfigureAwait(false));
        var liveDocuments = activeIds.Count == 0
            ? new Dictionary<Guid, IReadOnlyList<LiveDocumentRow>>()
            : (await ctx.Content.GetLiveDocumentsAsync(activeIds, ct).ConfigureAwait(false));
        var counts = await ctx.Session.Forms.CountByFormAsync(ctx.Actor.ReadableSites, null, ctx.Now, ct).ConfigureAwait(false);
        var withRecipients = (await ctx.Session.Forms.FormsWithRecipientsAsync(ct).ConfigureAwait(false)).ToHashSet();
        // The store groups by site and form, so each pair is already unique.
        var byForm = counts.ToDictionary(c => (c.Site, c.FormId));
        var activeSet = activeIds.ToHashSet();
        var items = new List<FormSummary>();
        foreach (var row in active)
        {
            var site = heads.GetValueOrDefault(row.Id)?.SiteId;
            // A form without a site is shown only to someone without a site limit.
            if (site is null && ctx.Actor.ReadableSites is not null)
            {
                continue;
            }
            var title = inputs.TryGetValue(row.Id, out var input) ? FormLookup.Title(ctx, input) : null;
            var found = site is null ? null : byForm.GetValueOrDefault((site, row.Id));
            if (string.IsNullOrWhiteSpace(title))
            {
                title = found?.FormTitle ?? "";
            }
            var open = AccessOf(ctx, access, site, row.Id);
            var show = site is not null && ShowCounts(ctx, access, site, row.Id);
            items.Add(new FormSummary(row.Id, site, title ?? "", FormsOperationSupport.IsLive(liveDocuments, row.Id, ctx.Now), false, open,
                site is null ? 0 : show ? found?.All ?? 0 : null,
                site is null ? 0 : show ? found?.Unhandled ?? 0 : null,
                site is null ? 0 : show ? found?.Spam ?? 0 : null,
                open == FormSummaryAccess.Whole && withRecipients.Contains(row.Id)));
        }
        foreach (var row in counts)
        {
            if (activeSet.Contains(row.FormId) || !ctx.Actor.ReadsSite(row.Site))
            {
                continue;
            }
            var open = AccessOf(ctx, access, row.Site, row.FormId);
            var show = ShowCounts(ctx, access, row.Site, row.FormId);
            items.Add(new FormSummary(row.FormId, row.Site, row.FormTitle ?? "", false, true, open,
                show ? row.All : null,
                show ? row.Unhandled : null,
                show ? row.Spam : null,
                open == FormSummaryAccess.Whole && withRecipients.Contains(row.FormId)));
        }
        return new FormList([.. items.OrderBy(i => i.Site ?? "", StringComparer.Ordinal).ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Id)], sender is not null);
    }

    /// <summary>What the caller may open: nothing, some languages, or the whole form (which export and recipients need).</summary>
    private static FormSummaryAccess AccessOf(OperationContext ctx, FormAccess access, string? site, Guid form)
    {
        if (site is null || ctx.Actor.Agent || ctx.Actor.IsAssistant || !ctx.Actor.HasPermission(Permissions.FormsReadSubmissions))
        {
            // An agent may list forms, but every operation that opens a submission refuses it.
            return FormSummaryAccess.None;
        }
        if (access.Covers(ctx, site, form, locale: null))
        {
            return FormSummaryAccess.Whole;
        }
        return access.ReachesForm(ctx, site, form) ? FormSummaryAccess.Locales : FormSummaryAccess.None;
    }

    /// <summary>
    /// Who may see a form's numbers: content.read alone when the actor has no forms.readSubmissions at all
    /// (docs/spec/10-platform.md#forms); with that permission, only for forms its grant covers whole.
    /// </summary>
    private static bool ShowCounts(OperationContext ctx, FormAccess access, string? site, Guid form) =>
        !ctx.Actor.HasPermission(Permissions.FormsReadSubmissions) || access.Covers(ctx, site, form, locale: null);
}

internal sealed class ListFormSubmissionsHandler(FormAccess access, IEmailSender? sender = null) : IOperationHandler<ListFormSubmissions, FormSubmissionList>
{
    private const int Batch = 200;

    public async ValueTask<FormSubmissionList> Handle(ListFormSubmissions op, OperationContext ctx, CancellationToken ct)
    {
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || form.Site is null || !access.ReachesForm(ctx, form.Site, form.Id))
        {
            throw FormsOperationSupport.FormNotFound(op.Form);
        }
        var site = form.Site;
        var limit = op.Limit ?? 20;
        var after = FormSubmissionCursor.Decode(op.Cursor, op.Form, op.Spam, op.Handled);
        var page = new List<FormSubmissionRow>();
        string? next = null;
        if (access.Covers(ctx, site, form.Id, locale: null))
        {
            // No language limit: one read of limit + 1 rows says whether there is another page.
            var rows = await ctx.Session.Forms.ListAsync(site, form.Id, op.Spam, op.Handled, ctx.Now, after, null, limit + 1,
                FormSubmissionOrder.NewestFirst, includeAnswers: false, ct).ConfigureAwait(false);
            page.AddRange(rows.Take(limit));
            if (rows.Count > limit && page.Count > 0)
            {
                next = FormSubmissionCursor.Encode(op.Form, op.Spam, op.Handled, new FormSubmissionPosition(page[^1].ReceivedAt, page[^1].Id));
            }
        }
        else
        {
            // A language limit: filter each row by the submission's language.
            var allowed = new List<FormSubmissionRow>(limit + 1);
            FormSubmissionPosition? scan = after;
            var exhausted = false;
            while (allowed.Count <= limit && !exhausted)
            {
                var rows = await ctx.Session.Forms.ListAsync(site, form.Id, op.Spam, op.Handled, ctx.Now, scan, null, Batch,
                    FormSubmissionOrder.NewestFirst, includeAnswers: false, ct).ConfigureAwait(false);
                if (rows.Count == 0)
                {
                    break;
                }
                if (rows.Count < Batch)
                {
                    exhausted = true;
                }
                foreach (var row in rows)
                {
                    scan = new FormSubmissionPosition(row.ReceivedAt, row.Id);
                    if (access.Covers(ctx, row.Site, row.FormId, row.Locale))
                    {
                        allowed.Add(row);
                        if (allowed.Count > limit)
                        {
                            break;
                        }
                    }
                }
            }
            page.AddRange(allowed.Take(limit));
            if (allowed.Count > limit && page.Count > 0)
            {
                next = FormSubmissionCursor.Encode(op.Form, op.Spam, op.Handled, new FormSubmissionPosition(page[^1].ReceivedAt, page[^1].Id));
            }
        }
        var names = await ActorNames.LoadAsync(ctx, page.Where(r => r.HandledBy is not null).Select(r => r.HandledBy!), ct).ConfigureAwait(false);
        var failures = await ctx.Session.Forms.GetEmailFailuresAsync([.. page.Select(r => r.Id)], ct).ConfigureAwait(false);
        var recipients = await ctx.Session.Forms.GetRecipientsAsync(op.Form, ct).ConfigureAwait(false);
        var whole = access.Covers(ctx, site, form.Id, locale: null);
        return new FormSubmissionList([.. page.Select(r => FormsOperationSupport.Summary(r, names,
                FormsOperationSupport.Failure(failures.GetValueOrDefault(r.Id), whole)))], next,
            sender is not null, whole && recipients is { Recipients.Count: > 0 });
    }
}

internal sealed class GetFormSubmissionHandler(FormAccess access) : IOperationHandler<GetFormSubmission, FormSubmissionView>
{
    public async ValueTask<FormSubmissionView> Handle(GetFormSubmission op, OperationContext ctx, CancellationToken ct)
    {
        var row = await ctx.Session.Forms.GetAsync(op.Submission, ctx.Now, ct).ConfigureAwait(false);
        if (row is null || row.FormId != op.Form)
        {
            throw FormsOperationSupport.SubmissionNotFound(op.Submission);
        }
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || form.Site is null || row.Site != form.Site)
        {
            // A form without a site is not placed by guessing, and a form belongs to one site.
            throw FormsOperationSupport.SubmissionNotFound(op.Submission);
        }
        if (!access.Covers(ctx, row.Site, row.FormId, row.Locale))
        {
            // A submission outside the actor's grant answers as one that doesn't exist.
            throw FormsOperationSupport.SubmissionNotFound(op.Submission);
        }
        var names = await ActorNames.LoadAsync(ctx, row.HandledBy is null ? [] : [row.HandledBy], ct).ConfigureAwait(false);
        var failures = await ctx.Session.Forms.GetEmailFailuresAsync([row.Id], ct).ConfigureAwait(false);
        var whole = access.Covers(ctx, row.Site, row.FormId, locale: null);
        return FormsOperationSupport.View(row, names, FormsOperationSupport.Failure(failures.GetValueOrDefault(row.Id), whole));
    }
}

internal sealed class ExportFormSubmissionsHandler(FormAccess access, IStorage storage) : IOperationHandler<ExportFormSubmissions, FormSubmissionExport>
{
    public async ValueTask<FormSubmissionExport> Handle(ExportFormSubmissions op, OperationContext ctx, CancellationToken ct)
    {
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || form.Site is null || !access.Covers(ctx, form.Site, form.Id, locale: null))
        {
            // A whole-form export needs the form's site and a grant that covers the whole form in every language.
            throw FormsOperationSupport.FormNotFound(op.Form);
        }
        var site = form.Site;
        var clock = ctx.Clock;
        return new FormSubmissionExport(form.Id)
        {
            Open = token => FormCsv.OpenAsync(storage, clock, site, form.Id, op.Spam, token),
        };
    }
}

/// <summary>What the handlers that change or delete submissions share: find the form, keep only submissions the actor may reach, then act.</summary>
internal static class SubmissionChanges
{
    public static async ValueTask<(ResolvedForm Form, List<FormSubmissionRow> Rows)> AllowedAsync(OperationContext ctx, FormAccess access, Guid formId,
        IReadOnlyList<Guid> requested, CancellationToken ct)
    {
        var ids = requested.Distinct().ToList();
        var form = await FormLookup.FindAsync(ctx, formId, ct).ConfigureAwait(false);
        if (form is null || form.Site is null)
        {
            // A submission outside the actor's grant answers as one that doesn't exist.
            throw FormsOperationSupport.SubmissionNotFound(ids.Count > 0 ? ids[0] : formId);
        }
        // The grant is checked before an empty list returns, so a form outside it and an unknown one answer alike.
        if (!access.ReachesForm(ctx, form.Site, form.Id))
        {
            throw FormsOperationSupport.SubmissionNotFound(ids.Count > 0 ? ids[0] : formId);
        }
        if (ids.Count == 0)
        {
            return (form, []);
        }
        var rows = await ctx.Session.Forms.GetManyAsync(ids, ctx.Now, ct).ConfigureAwait(false);
        var allowed = rows
            .Where(r => r.FormId == formId && r.Site == form.Site && access.Covers(ctx, r.Site, r.FormId, r.Locale))
            .OrderBy(r => r.Id.ToString("N"), StringComparer.Ordinal)
            .ToList();
        if (allowed.Count == 0)
        {
            throw FormsOperationSupport.SubmissionNotFound(ids[0]);
        }
        return (form, allowed);
    }

    public static IReadOnlyList<Guid> Sorted(IEnumerable<Guid> ids) => [.. ids.Distinct().OrderBy(id => id.ToString("N"), StringComparer.Ordinal)];
}

internal sealed class SetFormSubmissionsHandledHandler(FormAccess access) : IOperationHandler<SetFormSubmissionsHandled, FormSubmissionChanges>
{
    public async ValueTask<FormSubmissionChanges> Handle(SetFormSubmissionsHandled op, OperationContext ctx, CancellationToken ct)
    {
        var (form, rows) = await SubmissionChanges.AllowedAsync(ctx, access, op.Form, op.Submissions, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return new FormSubmissionChanges(op.Form, [], 0);
        }
        var handled = op.Handled ?? true;
        var changed = await ctx.Session.Forms.MarkHandledAsync(form.Site!, op.Form, [.. rows.Select(r => r.Id)], handled, ctx.Actor.Id, ctx.Now, ct)
            .ConfigureAwait(false);
        var sorted = SubmissionChanges.Sorted(changed);
        return new FormSubmissionChanges(op.Form, sorted, sorted.Count);
    }
}

internal sealed class SetFormSubmissionsSpamHandler(FormAccess access, EnvironmentState? environment = null)
    : IOperationHandler<SetFormSubmissionsSpam, FormSubmissionChanges>
{
    public async ValueTask<FormSubmissionChanges> Handle(SetFormSubmissionsSpam op, OperationContext ctx, CancellationToken ct)
    {
        var (form, rows) = await SubmissionChanges.AllowedAsync(ctx, access, op.Form, op.Submissions, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return new FormSubmissionChanges(op.Form, [], 0);
        }
        var spam = op.Spam ?? true;
        var changes = await ctx.Session.Forms.MarkSpamAsync(form.Site!, op.Form, [.. rows.Select(r => r.Id)], spam, ctx.Now, ct).ConfigureAwait(false);
        var changed = changes.Changed;
        if (!spam && changes.LeftSpam.Count > 0)
        {
            // Only the submissions this transaction moved out of spam are passed on, through the same place as the
            // submission endpoint, so two "Not spam" calls at once send one email and one event.
            var outbound = environment is null || await environment.AllowsOutboundAsync(ctx.Session, ct).ConfigureAwait(false);
            // Never the bare system actor: code acting through an operation is system:{name}.
            var actor = ctx.Actor.IsAronia ? Actor.ForCode(FormPassOn.ActorName, ctx.Access) : ctx.Actor;
            foreach (var id in changes.LeftSpam)
            {
                if (await ctx.Session.Forms.GetAsync(id, ctx.Now, ct).ConfigureAwait(false) is { } row)
                {
                    await FormPassOn.PassOnAsync(ctx.Session, ctx.EventCatalog, ctx.Jobs, actor, row, outbound, ctx.Now, ct).ConfigureAwait(false);
                }
            }
        }
        var sorted = SubmissionChanges.Sorted(changed);
        return new FormSubmissionChanges(op.Form, sorted, sorted.Count);
    }
}

internal sealed class DeleteFormSubmissionsHandler(FormAccess access) : IOperationHandler<DeleteFormSubmissions, FormSubmissionChanges>
{
    public async ValueTask<FormSubmissionChanges> Handle(DeleteFormSubmissions op, OperationContext ctx, CancellationToken ct)
    {
        var (form, rows) = await SubmissionChanges.AllowedAsync(ctx, access, op.Form, op.Submissions, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return new FormSubmissionChanges(op.Form, [], 0);
        }
        // A repeat of the id after the dry run (a new submission with the same id) has another received time,
        // so the old confirm token is stale. Handled and spam state are left out.
        foreach (var row in rows)
        {
            ctx.Observe($"submission:{row.Id}", row.ReceivedAt.UtcTicks.ToString(CultureInfo.InvariantCulture));
        }
        var removed = await ctx.Session.Forms.DeleteAsync(form.Site!, op.Form, [.. rows.Select(r => r.Id)], ctx.Now, ct).ConfigureAwait(false);
        var sorted = SubmissionChanges.Sorted(removed);
        return new FormSubmissionChanges(op.Form, sorted, sorted.Count);
    }
}

internal sealed class GetFormRecipientsHandler(FormAccess access) : IOperationHandler<GetFormRecipients, FormRecipients>
{
    public async ValueTask<FormRecipients> Handle(GetFormRecipients op, OperationContext ctx, CancellationToken ct)
    {
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || !form.Exists || form.Site is null || !access.Covers(ctx, form.Site, form.Id, locale: null))
        {
            throw FormsOperationSupport.FormNotFound(op.Form);
        }
        var row = await ctx.Session.Forms.GetRecipientsAsync(op.Form, ct).ConfigureAwait(false);
        return new FormRecipients(op.Form, form.Site, row?.Recipients ?? []);
    }
}

internal sealed class SetFormRecipientsHandler(FormAccess access) : IOperationHandler<SetFormRecipients, FormRecipientsChanged>
{
    public async ValueTask<FormRecipientsChanged> Handle(SetFormRecipients op, OperationContext ctx, CancellationToken ct)
    {
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || !form.Exists || form.Site is null || !access.Covers(ctx, form.Site, form.Id, locale: null))
        {
            throw FormsOperationSupport.FormNotFound(op.Form);
        }
        var recipients = FormsRecipients.Normalize(op.Recipients);
        var stored = await ctx.Session.Forms.ReplaceRecipientsAsync(form.Site, form.Id, recipients, op.Expected, ct).ConfigureAwait(false);
        if (!stored)
        {
            throw Fail.Conflict(ConflictReason.ConcurrentChange, "The recipients changed since they were read.",
                "Read the recipients again and save your changes.");
        }
        // Who changed them is the event's actor; the payload holds no address.
        ctx.Emit(FormsEvents.RecipientsChanged, form.Id, new FormRecipientsChangedPayload(form.Id, form.Site, recipients.Count),
            FormsJsonContext.Default.FormRecipientsChangedPayload);
        return new FormRecipientsChanged(form.Id, recipients.Count);
    }
}
