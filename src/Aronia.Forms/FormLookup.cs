using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>
/// A form found by id: when its entry exists, its own site (null for a shared form); when the entry is gone for
/// good, the distinct sites its submissions kept.
/// </summary>
internal sealed record ResolvedForm(Guid Id, string? Site, bool Exists, IReadOnlyList<string> Sites);

/// <summary>What the forms operations read of forms: where a form is and what its entries say.</summary>
internal static class FormLookup
{
    /// <summary>
    /// Finds a form for its submissions and recipients. An existing form answers from its entry alone: a form
    /// without a site is never placed by guessing from submissions. Only an entry gone for good takes its sites
    /// from the submissions it kept. Null when neither has it.
    /// </summary>
    public static async ValueTask<ResolvedForm?> FindAsync(OperationContext ctx, Guid form, CancellationToken ct)
    {
        var head = (await ctx.Content.GetEntryHeadsAsync([form], ct).ConfigureAwait(false)).GetValueOrDefault(form);
        if (head is not null)
        {
            return head.Type != FormAccess.FormType ? null : new ResolvedForm(form, head.SiteId, Exists: true, Sites: []);
        }
        var rows = await ctx.Session.Forms.CountByFormAsync(null, [form], ctx.Now, ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }
        return new ResolvedForm(form, null, Exists: false,
            Sites: [.. rows.Select(r => r.Site).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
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
}
