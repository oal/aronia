using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Content;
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

    public static FormSubmissionSummary Summary(FormSubmissionRow row) =>
        new(row.Id, row.FormId, row.Site, row.FormTitle, row.Locale, row.ReceivedAt, row.DeleteAt, row.Spam, row.Handled, row.HandledBy, row.HandledAt);

    public static FormSubmissionView View(FormSubmissionRow row) =>
        new(row.Id, row.FormId, row.Site, row.Locale, row.FormTitle, row.Answers, row.ReceivedAt, row.DeleteAt, row.Spam, row.Handled,
            row.HandledBy, row.HandledAt, row.SuccessMessage, row.SuccessPage);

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

internal sealed class ListFormsHandler(FormAccess access) : IOperationHandler<ListForms, FormList>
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
        var byForm = counts.GroupBy(c => (c.Site, c.FormId)).ToDictionary(g => g.Key, g => g.First());
        var activeSet = activeIds.ToHashSet();
        var items = new List<FormSummary>();
        foreach (var row in active)
        {
            var head = heads.GetValueOrDefault(row.Id);
            var site = head?.SiteId;
            var title = inputs.TryGetValue(row.Id, out var input) ? FormLookup.Title(ctx, input) : null;
            var found = byForm.GetValueOrDefault(((site ?? ""), row.Id));
            if (string.IsNullOrWhiteSpace(title))
            {
                title = found?.FormTitle ?? "";
            }
            var show = ShowCounts(ctx, access, site, row.Id);
            items.Add(new FormSummary(row.Id, site, title ?? "", FormsOperationSupport.IsLive(liveDocuments, row.Id, ctx.Now), false,
                show ? found?.All ?? 0 : null,
                show ? found?.Unhandled ?? 0 : null,
                show ? found?.Spam ?? 0 : null));
        }
        foreach (var group in counts.GroupBy(c => (c.Site, c.FormId)))
        {
            var (site, formId) = group.Key;
            if (activeSet.Contains(formId) || !ctx.Actor.ReadsSite(site))
            {
                continue;
            }
            var row = group.First();
            var title = row.FormTitle;
            var show = ShowCounts(ctx, access, site, formId);
            items.Add(new FormSummary(formId, site, title ?? "", false, true,
                show ? row.All : null,
                show ? row.Unhandled : null,
                show ? row.Spam : null));
        }
        return new FormList([.. items.OrderBy(i => i.Site ?? "", StringComparer.Ordinal).ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Id)]);
    }

    /// <summary>
    /// Who may see a form's numbers: content.read alone when the actor has no forms.readSubmissions at all
    /// (docs/spec/10-platform.md#forms); with that permission, only for forms its grant covers.
    /// </summary>
    private static bool ShowCounts(OperationContext ctx, FormAccess access, string? site, Guid form) =>
        !ctx.Actor.HasPermission(Permissions.FormsReadSubmissions) || access.Covers(ctx, site, form, locale: null);
}

internal sealed class ListFormSubmissionsHandler(FormAccess access) : IOperationHandler<ListFormSubmissions, FormSubmissionList>
{
    private const int Batch = 200;

    public async ValueTask<FormSubmissionList> Handle(ListFormSubmissions op, OperationContext ctx, CancellationToken ct)
    {
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || form.Site is null || !access.ReachesForm(ctx, form.Site, form.Id))
        {
            throw FormsOperationSupport.FormNotFound(op.Form);
        }
        var limit = op.Limit ?? 20;
        var scan = FormSubmissionCursor.Decode(op.Cursor, op.Form, op.Spam, op.Handled);
        var allowed = new List<FormSubmissionRow>(limit + 1);
        var exhausted = false;
        while (allowed.Count <= limit && !exhausted)
        {
            var rows = await ctx.Session.Forms.ListAsync(form.Site, form.Id, op.Spam, op.Handled, ctx.Now, scan, Batch, ct).ConfigureAwait(false);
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
        var page = allowed.Take(limit).ToList();
        string? next = null;
        if (allowed.Count > limit && page.Count > 0)
        {
            var last = page[^1];
            next = FormSubmissionCursor.Encode(op.Form, op.Spam, op.Handled, new FormSubmissionPosition(last.ReceivedAt, last.Id));
        }
        return new FormSubmissionList([.. page.Select(FormsOperationSupport.Summary)], next);
    }
}

internal sealed class GetFormSubmissionHandler(FormAccess access) : IOperationHandler<GetFormSubmission, FormSubmissionView>
{
    public async ValueTask<FormSubmissionView> Handle(GetFormSubmission op, OperationContext ctx, CancellationToken ct)
    {
        var row = await ctx.Session.Forms.GetAsync(op.Submission, ctx.Now, ct).ConfigureAwait(false);
        if (row is null || row.FormId != op.Form || !access.Covers(ctx, row.Site, row.FormId, row.Locale))
        {
            // A submission outside the actor's grant answers as one that doesn't exist.
            throw FormsOperationSupport.SubmissionNotFound(op.Submission);
        }
        return FormsOperationSupport.View(row);
    }
}

internal sealed class ExportFormSubmissionsHandler(FormAccess access, IStorage storage) : IOperationHandler<ExportFormSubmissions, FormSubmissionExport>
{
    public async ValueTask<FormSubmissionExport> Handle(ExportFormSubmissions op, OperationContext ctx, CancellationToken ct)
    {
        var form = await FormLookup.FindAsync(ctx, op.Form, ct).ConfigureAwait(false);
        if (form is null || form.Site is null || !access.Covers(ctx, form.Site, form.Id, locale: null))
        {
            // A whole-form export needs a grant that covers the whole form, in every language.
            throw FormsOperationSupport.FormNotFound(op.Form);
        }
        var site = form.Site;
        var now = ctx.Now;
        return new FormSubmissionExport(form.Id)
        {
            Open = token => FormCsv.OpenAsync(storage, site, form.Id, op.Spam, now, token),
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
        if (form is null || form.Site is null || !access.ReachesForm(ctx, form.Site, form.Id))
        {
            // A submission outside the actor's grant answers as one that doesn't exist.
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
            // A submission outside the actor's grant answers as one that doesn't exist.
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
        var changed = await ctx.Session.Forms.MarkHandledAsync(form.Site!, [op.Form], [.. rows.Select(r => r.Id)], handled, ctx.Actor.Id, ctx.Now, ct).ConfigureAwait(false);
        var sorted = SubmissionChanges.Sorted(changed);
        return new FormSubmissionChanges(op.Form, sorted, sorted.Count);
    }
}

internal sealed class SetFormSubmissionsSpamHandler(FormAccess access, FormsOptions options) : IOperationHandler<SetFormSubmissionsSpam, FormSubmissionChanges>
{
    public async ValueTask<FormSubmissionChanges> Handle(SetFormSubmissionsSpam op, OperationContext ctx, CancellationToken ct)
    {
        var (form, rows) = await SubmissionChanges.AllowedAsync(ctx, access, op.Form, op.Submissions, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return new FormSubmissionChanges(op.Form, [], 0);
        }
        var allowed = rows.Select(r => r.Id).ToList();
        int? formDays = null;
        if (form.Exists)
        {
            var inputs = await ctx.Content.GetEntryInputsAsync([form.Id], ct).ConfigureAwait(false);
            if (inputs.TryGetValue(form.Id, out var input))
            {
                formDays = FormLookup.RetentionDays(input);
            }
        }
        var spam = op.Spam ?? true;
        var days = options.RetentionDaysFor(formDays, spam);
        var changes = await ctx.Session.Forms.MarkSpamAsync(form.Site!, [op.Form], allowed, spam, days, ctx.Now, ct).ConfigureAwait(false);
        // The store returns the ids that actually left spam in this transaction, so a later feature can send
        // the email and the event once, in the same transaction.
        var sorted = SubmissionChanges.Sorted(changes.Changed);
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
        var removed = await ctx.Session.Forms.DeleteAsync(form.Site!, [op.Form], [.. rows.Select(r => r.Id)], ctx.Now, ct).ConfigureAwait(false);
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
        await ctx.Session.Forms.ReplaceRecipientsAsync(form.Site, form.Id, recipients, ct).ConfigureAwait(false);
        // Who changed them is the event's actor; the payload holds no address.
        ctx.Emit(FormsEvents.RecipientsChanged, form.Id, new FormRecipientsChangedPayload(form.Id, recipients.Count),
            FormsJsonContext.Default.FormRecipientsChangedPayload);
        return new FormRecipientsChanged(form.Id, recipients.Count);
    }
}
