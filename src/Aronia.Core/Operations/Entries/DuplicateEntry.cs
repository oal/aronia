using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Operations.Entries;

[Operation("entries.duplicate", Effect = Effect.Write, Scope = Scopes.ContentWrite,
    Summary = "Copy an entry, every part as the layer has it (the shared draft, or a changeset's), into a new entry written as a draft, never published. A page gets a slug no page uses ({slug}-copy, then -copy-2, …) and goes right after the original. Other unique fields ([Unique]) are left empty in the copy (a uniqueCleared warning names each), to be filled in before it publishes.")]
[HttpEndpoint("POST", "entries/{entry}/duplicate", SuccessStatus = 201)]
[OperationExample("Duplicate a page in the shared drafts", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90" }""")]
[OperationExample("Duplicate it in a changeset", """{ "entry": "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", "changeset": "0195f3b0-1a2b-7c3d-8e4f-5a6b7c8d9e01" }""")]
[OperationReasons(NotFoundReason.Entry, NotFoundReason.Changeset, ConflictReason.ChangesetNotOpen, ConflictReason.EntryExists, UsageReason.NotSupported, UsageReason.BadInput,
    ValidationReason.FieldInvalid)]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record DuplicateEntry : IOperation<EntryWriteResult>, IValidatableOperation
{
    public required EntryRef Entry { get; init; }

    /// <summary>The new entry's id (a UUID); one is made when left out.</summary>
    public Guid? Id { get; init; }

    /// <summary>The changeset to copy in (and from); without it, the shared drafts (or an agent's per-client changeset).</summary>
    public Guid? Changeset { get; init; }

    public string? Target { get; init; }

    public IEnumerable<ProblemError> Validate()
    {
        foreach (var error in WriteTargets.Validate(Target))
        {
            yield return error;
        }
        if (Entry.Version is not null)
        {
            yield return new ProblemError("/entry", "badRef", "an entry is duplicated by its plain id");
        }
    }
}

/// <summary>
/// entries.duplicate: entries.create with the source's values (in its first locale) and entries.addLocale for each of
/// its other variants, in one transaction, so the copy is validated and written like any new entry. The slug rule: the
/// first of <c>{slug}-copy</c>, <c>{slug}-copy-2</c>, … whose path (the source's path in each locale with the last
/// segment replaced, both where drafts put it and where it would publish now) no page holds, published or drafted in the
/// shared drafts or the layer. In a changeset the copy is placed right after the source (when the source is placed there);
/// in the shared drafts it is a page without a placement, which goes last among its siblings when
/// published. The title is copied as it is: surfaces may suggest a new one.
/// </summary>
internal sealed class DuplicateEntryHandler : IOperationHandler<DuplicateEntry, EntryWriteResult>
{
    private const int MaxSlugTries = 50;

    public async ValueTask<EntryWriteResult> Handle(DuplicateEntry op, OperationContext ctx, CancellationToken ct)
    {
        // Duplicating a tree page into the shared draft takes the publish lock before locking entries: the create can
        // re-key unplaced siblings (draft_places), shared state a changeset publish reads (ADR 0022).
        if (!ChangeRecording.Recorded(ctx, op.Changeset, op.Target) &&
            await ctx.Content.GetEntryAsync(op.Entry.Id, ct).ConfigureAwait(false) is { } sourceRow &&
            ctx.Schema.FindType(sourceRow.Type) is { IsTreePage: true })
        {
            await ctx.Content.AcquirePublishLockAsync(ct).ConfigureAwait(false);
        }
        // The source is locked (it is read, and the copy names it as its neighbour); the copy's own writes resolve the same target.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id, writes: false).ConfigureAwait(false);
        // The copy's id is known now, so its lock comes before the first write too (nobody else knows the id: no lock order to keep).
        var copyId = op.Id ?? ctx.NewId();
        await ctx.Content.LockEntryAsync(copyId, ct).ConfigureAwait(false);
        var source = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var type = source.Type;
        if (type.IsSingleton)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{type.Key}' is a singleton: there is one per site.", "Change the one there is.");
        }
        var defaultLocale = EntryLoader.ResolveLocale(ctx, source.Entry, type, null);
        var locales = type.HasVariants
            ? source.Variants.Values.Where(v => v.Exists).Select(v => v.Locale).OrderBy(l => l == defaultLocale ? 0 : 1).ThenBy(l => l, StringComparer.Ordinal).ToList()
            : [];
        var first = locales.FirstOrDefault() ?? defaultLocale;
        var fields = source.CurrentFields(first);
        var slugField = type.IsPage ? type.FindField("slug") : null;
        if (slugField is not null && source.Entry.SiteId is { } siteId)
        {
            fields["slug"] = await FreshSlugAsync(ctx, source, siteId, slugField.Localized ? first : null, (string?)fields["slug"], target.Layer, ct).ConfigureAwait(false);
        }
        var unique = type.Fields.Where(f => f.Constraints.Unique && !(slugField is not null && f.Key == "slug")).ToList();
        var cleared = new List<WriteWarning>();
        ClearUnique(fields, unique, type.HasVariants ? first : null, cleared);
        // A retired field (at any depth) is read-only: served from the entries that have it, never written to a new one.
        RetiredFields.Strip(ctx.Schema, type, fields);
        UnknownFields.StripRetired(ctx.Schema, type, fields);
        // The copy goes right after the original wherever it has a place: placed, or at a key its create or drafts recorded.
        var placed = type.IsTreePage && (source.Placement is { SortKey.Length: > 0 } || source.Created is { SortKey.Length: > 0 });
        var changeset = target.Changeset?.Id;
        var writeTarget = changeset is null ? op.Target : null;
        // The readers its source has in the layer, also its last live ones while unpublished. Keeping them widens
        // nothing, so it asks for no permission.
        var visibility = await LayerVisibility.EffectiveAsync(ctx, source, ct, includeLastLive: true).ConfigureAwait(false);
        if (visibility.Requirements.Count > 1)
        {
            throw Fail.Usage(UsageReason.NotSupported,
                $"Only {visibility.Describe()} may read the source, and an entry's own visibility can't ask for both, so its copy would be more public.",
                "Set the copy's visibility yourself after creating it, or duplicate a page whose readers one visibility can name.");
        }
        var result = await CreateEntryHandler.CreateAsync(new CreateEntry
        {
            Type = type.Key,
            Id = copyId,
            Site = source.Entry.SiteId,
            Parent = type.IsTreePage && source.CurrentParent is { } parent ? new EntryRef(parent) : null,
            After = placed ? new EntryRef(source.Entry.Id) : null,
            Fields = fields,
            Locale = type.HasVariants ? first : null,
            Visibility = visibility.ToNames(),
            Changeset = changeset,
            Target = writeTarget,
        }, ctx, ct, stored: fields).ConfigureAwait(false);
        var copy = result.Entry.Id;
        foreach (var locale in locales.Skip(1))
        {
            var localized = source.Variant(locale)!.CurrentFields;
            if (slugField is { Localized: true } && source.Entry.SiteId is { } site)
            {
                localized["slug"] = await FreshSlugAsync(ctx, source, site, locale, (string?)localized["slug"], target.Layer, ct).ConfigureAwait(false);
            }
            ClearUnique(localized, unique, locale, cleared);
            RetiredFields.Strip(ctx.Schema, type, localized);
            UnknownFields.StripRetired(ctx.Schema, type, localized);
            await AddLocaleHandler.AddAsync(new AddLocale { Entry = new EntryRef(copy), Locale = locale, Fields = localized, Changeset = changeset, Target = writeTarget }, ctx, ct, stored: localized)
                .ConfigureAwait(false);
        }
        result = result with { Warnings = [.. result.Warnings, .. cleared] };
        if (locales.Count <= 1)
        {
            return result;
        }
        var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(copy), lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        return result with { Entry = await EntryLoader.BuildViewAsync(ctx, loaded, first, ct).ConfigureAwait(false) };
    }

    /// <summary>
    /// Leaves the copy's <c>[Unique]</c> values empty (the slug has its own rule): a unique value identifies one entry, so
    /// the copy's would be refused when it publishes, and a made-up variant of it (a suffixed code, email or ISBN) could
    /// publish unnoticed as wrong data, or break the field's pattern. Empty is valid in a draft and never a duplicate;
    /// each one is named in a warning, so a surface can ask for the new value.
    /// </summary>
    private static void ClearUnique(JsonObject fields, IReadOnlyList<FieldSchema> unique, string? locale, List<WriteWarning> cleared)
    {
        foreach (var field in unique)
        {
            if (fields[field.Key] is null)
            {
                continue;
            }
            fields.Remove(field.Key);
            cleared.Add(new WriteWarning("uniqueCleared", "/fields/" + field.Key,
                $"'{field.Key}' is unique, so the copy leaves it empty{(field.Localized && locale is not null ? $" in '{locale}'" : "")}: give it a value of its own before publishing."));
        }
    }

    /// <summary>
    /// The first <c>{slug}-copy[-n]</c> whose path no page holds in the locale (every locale of the site for a slug that
    /// isn't localized; see the handler); the plain candidate when the source has no path.
    /// </summary>
    private static async ValueTask<string?> FreshSlugAsync(OperationContext ctx, LoadedEntry source, string siteId, string? locale, string? slug, Guid? layer, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(slug))
        {
            return slug;
        }
        string Candidate(int n) => n == 1 ? $"{slug}-copy" : $"{slug}-copy-{n.ToString(CultureInfo.InvariantCulture)}";
        var locales = locale is not null ? [locale] : ctx.Schema.FindSite(siteId)?.Locales ?? [];
        var parents = new HashSet<(string Locale, string Prefix)>();
        if (ctx.Schema.FindSite(siteId) is { } site)
        {
            var state = new FutureState(ctx);
            var published = Publisher.Prepare(ctx, [new EntryPlan(source) { Publish = [.. source.AllParts.Where(p => p.Exists)] }], null)[0].After;
            foreach (var l in locales.Where(l => !source.Type.HasVariants || source.VisibleVariant(l) is not null))
            {
                // Where the layer puts the copy, where the shared drafts would, and where it goes if it is published before
                // the drafts that move its parent, mount or reference prefix.
                string?[] paths =
                [
                    layer is { } own ? await DraftProjection.PathAsync(ctx, own, source, site, l, ct).ConfigureAwait(false) : null,
                    await DraftProjection.PathAsync(ctx, ChangesetRules.SharedLayer, source, site, l, ct).ConfigureAwait(false),
                    (await Routing.PathAsync(ctx, state, published, site, l, l, fallback: true, ct).ConfigureAwait(false))?.Path,
                ];
                if (paths.All(path => path is null))
                {
                    // A draft cleared a value the path needs: the address the source has published, where a completed copy goes.
                    paths = [(await ctx.Content.GetCanonicalRouteAsync(siteId, l, source.Entry.Id, ct).ConfigureAwait(false))?.Path];
                }
                foreach (var path in paths.OfType<string>())
                {
                    var cut = path.LastIndexOf('/');
                    if (cut >= 0 && path[(cut + 1)..] == slug)
                    {
                        parents.Add((l, path[..(cut + 1)]));
                    }
                }
            }
        }
        for (var n = 1; n <= MaxSlugTries; n++)
        {
            var taken = false;
            foreach (var (l, prefix) in parents)
            {
                // Published routes below an anchor are stored relative to it, so only the second finds those by full path.
                var path = prefix + Candidate(n);
                taken = taken || await ctx.Content.IsRouteTakenAsync(siteId, l, path, layer, ct).ConfigureAwait(false)
                    || (await ctx.Content.FindRouteHoldersAsync(siteId, l, path, ct).ConfigureAwait(false)).Count > 0;
            }
            if (!taken)
            {
                return Candidate(n);
            }
        }
        return $"{slug}-copy-{ctx.NewId().ToString("N")[^6..]}";
    }
}
