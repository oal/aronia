using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>A form found by id: its site, whether its entry exists and is active, and if so its title.</summary>
internal sealed record ResolvedForm(Guid Id, string? Site, string Title, bool Exists, bool Active, bool Deleted);

/// <summary>What the forms operations read of forms: where a form is, its title and its retention days.</summary>
internal static class FormLookup
{
    /// <summary>
    /// Finds a form for its submissions and recipients: from its entry, deleted or not, or from what it kept when the
    /// entry is gone for good. Null when neither has it.
    /// </summary>
    public static async ValueTask<ResolvedForm?> FindAsync(OperationContext ctx, Guid form, CancellationToken ct)
    {
        var head = (await ctx.Content.GetEntryHeadsAsync([form], ct).ConfigureAwait(false)).GetValueOrDefault(form);
        if (head is not null && head.Type != FormAccess.FormType)
        {
            return null;
        }
        if (head?.SiteId is { Length: > 0 } site)
        {
            return new ResolvedForm(form, site, "", Exists: true, Active: head.Lifecycle == "active", Deleted: head.Lifecycle != "active");
        }
        var rows = await ctx.Session.Forms.CountByFormAsync(null, [form], ctx.Now, ct).ConfigureAwait(false);
        if (head is not null && rows.Count == 0)
        {
            return new ResolvedForm(form, head.SiteId, "", Exists: true, Active: head.Lifecycle == "active", Deleted: head.Lifecycle != "active");
        }
        if (rows.Count == 0)
        {
            return null;
        }
        var kept = rows[0];
        return new ResolvedForm(form, kept.Site, kept.FormTitle, head is not null, head?.Lifecycle == "active", true);
    }

    /// <summary>The current fields of one part of a form: the published version with the shared draft's changed fields over it.</summary>
    public static JsonObject CurrentFields(EntryInputs inputs, string locale)
    {
        var part = inputs.Parts.FirstOrDefault(p => p.Locale == locale);
        var published = part?.PublishedVersionId is { } id ? inputs.Versions.FirstOrDefault(v => v.Id == id) : null;
        var lastPublished = inputs.LastVersions.FirstOrDefault(v => v.Locale == locale);
        var data = (JsonObject?)(published ?? lastPublished)?.Data.DeepClone() ?? [];
        var draft = inputs.Drafts.FirstOrDefault(d => d.ChangesetId is null && d.Locale == locale);
        if (draft is not null)
        {
            Drafts.OverlayInPlace(data, draft.Data, draft.ChangedFields);
        }
        return data;
    }

    /// <summary>
    /// The form's title from its entries: the site's default language first, then its other languages, then the
    /// invariant part. Null when none has a title.
    /// </summary>
    public static string? Title(OperationContext ctx, EntryInputs inputs)
    {
        var defaultLocale = inputs.Entry.SiteId is { } site ? ctx.Schema.FindSite(site)?.DefaultLocale : null;
        var locales = new List<string>();
        if (!string.IsNullOrEmpty(defaultLocale))
        {
            locales.Add(defaultLocale);
        }
        locales.AddRange(inputs.Parts.Select(p => p.Locale).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        locales.Add(PartRow.Invariant);
        foreach (var locale in locales.Distinct(StringComparer.Ordinal))
        {
            if (CurrentFields(inputs, locale)["title"] is JsonValue value && value.TryGetValue<string>(out var title) && !string.IsNullOrWhiteSpace(title))
            {
                return title;
            }
        }
        return null;
    }

    /// <summary>The form's retention days from its invariant part, or null when it sets none.</summary>
    public static int? RetentionDays(EntryInputs inputs)
    {
        var fields = CurrentFields(inputs, PartRow.Invariant);
        if (fields["retentionDays"] is not JsonValue value)
        {
            return null;
        }
        if (value.TryGetValue<int>(out var days))
        {
            return days;
        }
        if (value.TryGetValue<long>(out var longDays))
        {
            return checked((int)longDays);
        }
        if (value.TryGetValue<double>(out var real) && real is >= int.MinValue and <= int.MaxValue)
        {
            return (int)real;
        }
        return null;
    }
}
