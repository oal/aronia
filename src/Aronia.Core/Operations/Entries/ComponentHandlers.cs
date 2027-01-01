using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// components.extract (docs/spec/03-content-model.md#components): an embedded component becomes a shared component
/// entry, and a reference to it takes its place under the same key. Both writes go to the same target, in one
/// transaction, through the create and update handlers, so every rule of a write holds. In a matched list it is done
/// in every language the layer has, each language keeping its own texts in the shared entry.
/// </summary>
internal sealed class ExtractComponentHandler : IOperationHandler<ExtractComponent, ComponentResult>
{
    public async ValueTask<ComponentResult> Handle(ExtractComponent op, OperationContext ctx, CancellationToken ct)
    {
        // The entry (and the write target) are locked before the first write (ADR 0022): the create comes first.
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale);
        var view = loaded.WriterFields(locale);
        if (FieldOps.FindComponentIn(loaded.Type, view, op.Key) is not { } found)
        {
            throw Fail.NotFound(NotFoundReason.Component, $"The entry has no component with the key '{op.Key}'.", "Read the entry and use a key it returns.");
        }
        var (path, component, matched) = found;
        if (component["ref"] is JsonValue)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"The component '{op.Key}' is already shared.", "Use components.inline to embed a copy instead.");
        }
        var typeKey = (string)component["type"]!;
        if (ctx.Schema.FindType(typeKey) is not { CanBeEntry: true } componentType)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"'{typeKey}' components can't be shared: the type isn't standalone.",
                "Mark the component type Standalone = true in the model to share its components.");
        }
        var visibility = await InheritedVisibilityAsync(ctx, loaded, path, ct).ConfigureAwait(false);
        if (matched && loaded.Type.HasVariants && locale is not null)
        {
            return await ExtractAcrossLanguagesAsync(ctx, op, target, loaded, locale, path, component, componentType, visibility, ct).ConfigureAwait(false);
        }
        var fields = (JsonObject)(component["fields"]?.DeepClone() ?? new JsonObject());
        var created = await CreateEntryHandler.CreateAsync(new CreateEntry
        {
            Type = componentType.Key,
            Fields = fields,
            Locale = componentType.HasVariants ? locale : null,
            Visibility = visibility.ToNames(),
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct).ConfigureAwait(false);
        var written = await new UpdateEntryHandler().Handle(new UpdateEntry
        {
            Entry = new EntryRef(loaded.Entry.Id),
            Locale = locale,
            Set = new JsonObject { [path] = new JsonObject { ["key"] = op.Key, ["type"] = componentType.Key, ["ref"] = created.Entry.Id.ToString() } },
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct).ConfigureAwait(false);
        WarnRestricted(ctx, created.Entry.Id, visibility);
        return new ComponentResult(written, created.Entry.Id, path);
    }

    /// <summary>
    /// Who may read the shared entry: those who may read the component where it is now, the page's effective visibility in the layer and
    /// the visibility of the field that holds it (only an entry type's own fields have one). A reader reaches the shared entry without
    /// either, so it takes them as its own. An own visibility is one requirement, so a component that two hold for can't be shared.
    /// </summary>
    private static async ValueTask<VisibilityRule> InheritedVisibilityAsync(OperationContext ctx, LoadedEntry loaded, string path, CancellationToken ct)
    {
        // Count what the page can still be read as from its last live state too: unpublishing, moving it under a public parent
        // and extracting must not make the component public.
        var rule = await LayerVisibility.EffectiveAsync(ctx, loaded, ct, includeLastLive: true).ConfigureAwait(false);
        var field = loaded.Type.FindField(EntryWrites.TopField(path));
        rule = rule.And(field?.Visibility ?? VisibilityRule.Public);
        if (rule.Names.Contains(FieldSchema.NobodyName))
        {
            throw Fail.Usage(UsageReason.NotSupported, $"The field '{field?.Key}' is for authoring only, and a shared entry can be read by itself, so its components can't be shared.",
                "Keep the component embedded.");
        }
        if (rule.Requirements.Count > 1)
        {
            throw Fail.Usage(UsageReason.NotSupported,
                $"Only {rule.Describe()} may read the component where it is. An entry's own visibility can't ask for both, so the shared entry would be more public.",
                "Keep the component embedded, or create the shared entry yourself with the visibility it should have.");
        }
        return rule;
    }

    private static void WarnRestricted(OperationContext ctx, Guid shared, VisibilityRule visibility)
    {
        if (!visibility.IsPublic)
        {
            ctx.Warn(new WriteWarning("sharedRestricted", null,
                $"Only {visibility.Describe()} may read the shared entry, as where the component was. A page that others read shows it to those readers only; entries.setVisibility changes it.")
            { Entry = shared });
        }
    }

    /// <summary>
    /// Extracting a component of a matched list: the shared entry gets each language's own fields (the type's invariant
    /// fields must be the same in every language, or texts can't be kept and the write is refused), and every language
    /// the layer has replaces its copy with the same shared reference.
    /// </summary>
    private static async ValueTask<ComponentResult> ExtractAcrossLanguagesAsync(OperationContext ctx, ExtractComponent op, ResolvedTarget target, LoadedEntry loaded,
        string writerLocale, string writerPath, JsonObject writerComponent, ContentTypeSchema componentType, VisibilityRule visibility, CancellationToken ct)
    {
        IReadOnlyList<ChangeRow>? changes = target.Changeset is { } targetChangeset
            ? (await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false))
                .Where(c => c.ChangesetId == targetChangeset.Id).ToList()
            : null;
        if (changes is not null && loaded.Variant(writerLocale) is { } writerPart)
        {
            Forking.EnsureNotTakenDown(writerPart, changes);
        }
        var locales = new MatchedWrites.Context(ctx.Schema, loaded, target, changes, ctx).AvailableLocales();
        if (!locales.Contains(writerLocale, StringComparer.Ordinal))
        {
            locales = [.. locales, writerLocale];
        }
        var components = new Dictionary<string, (string Path, JsonObject Component)>(StringComparer.Ordinal)
        {
            [writerLocale] = (writerPath, writerComponent),
        };
        foreach (var locale in locales.Where(l => l != writerLocale))
        {
            // Read through the locale's reading chain: a shared reference holds its language's text in the shared entry.
            var read = await InlineComponentHandler.ReadAsync(ctx, loaded, target, locale, ct).ConfigureAwait(false);
            if (FieldOps.FindComponentIn(loaded.Type, read.Fields, op.Key) is not { } other || !other.Matched)
            {
                continue;
            }
            var otherType = (string?)other.Component["type"] ?? "";
            if (otherType != componentType.Key)
            {
                throw Fail.Usage(UsageReason.NotSupported,
                    $"Extracting the component '{op.Key}' of a matched list would keep its texts per language, but its type is '{componentType.Key}' in '{writerLocale}' and '{otherType}' in '{locale}'.",
                    "Align the matched list's items in every language first (entries.alignList), or keep the component embedded.",
                    [new ProblemError("/key", "notSupported", $"the languages hold components of different types")]);
            }
            components[locale] = (other.Path, other.Component);
        }
        // Entering the changeset gives a language the item changes already there, so its component is read after that.
        var step = await UpdateEntryHandler.EnterLocalesAsync(ctx, target, loaded, writerLocale, components.Keys, changes, ct).ConfigureAwait(false);
        foreach (var locale in step.Entering)
        {
            var found = FieldOps.FindComponentIn(loaded.Type, step.Loaded.WriterFields(locale), op.Key);
            if (locale != writerLocale && components.TryGetValue(locale, out var before) && IsSharedComponent(before.Component) &&
                found is { Matched: true } kept && (string?)kept.Component["type"] == componentType.Key)
            {
                // Reconciliation can replace a shared reference with an embedded component without pairing
                // their texts; the shared entry's text for this language is what extraction keeps.
                components[locale] = (kept.Path, before.Component);
                continue;
            }
            if (found is { Matched: true } entered && !IsSharedComponent(entered.Component) &&
                (string?)entered.Component["type"] == componentType.Key)
            {
                components[locale] = (entered.Path, entered.Component);
            }
            else if (locale == writerLocale)
            {
                throw Fail.NotFound(NotFoundReason.Component, $"The changeset's other languages removed or replaced the component '{op.Key}', so '{locale}' has no embedded one there.",
                    "Extract it in a language the changeset already has, or in the shared drafts.");
            }
            else
            {
                components.Remove(locale);
            }
        }
        (writerPath, writerComponent) = components[writerLocale];
        // The type's invariant fields live once in the shared entry; they must already agree in every language, or
        // extracting would silently drop a language's value.
        var differences = new List<string>();
        var fieldLocales = new List<string>();
        foreach (var field in componentType.Invariant.Fields)
        {
            var first = ComponentField(components[writerLocale].Component, field.Key);
            foreach (var (locale, (_, component)) in components)
            {
                if (!EntryWrites.Same(field, first, ComponentField(component, field.Key)))
                {
                    if (!differences.Contains(field.Key, StringComparer.Ordinal))
                    {
                        differences.Add(field.Key);
                    }
                    if (!fieldLocales.Contains(locale, StringComparer.Ordinal))
                    {
                        fieldLocales.Add(locale);
                    }
                }
            }
        }
        foreach (var key in components.Values.SelectMany(c => c.Component["fields"] is JsonObject f ? f.Select(p => p.Key) : [])
                     .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (componentType.Fields.Any(f => f.Key == key || f.ReadKeys.Contains(key)))
            {
                continue;
            }
            var first = ComponentField(components[writerLocale].Component, key);
            if (components.Any(p => !JsonNode.DeepEquals(first, ComponentField(p.Value.Component, key))))
            {
                if (!differences.Contains(key, StringComparer.Ordinal))
                {
                    differences.Add(key);
                }
                foreach (var locale in components.Keys)
                {
                    if (!fieldLocales.Contains(locale, StringComparer.Ordinal)) fieldLocales.Add(locale);
                }
            }
        }
        if (differences.Count > 0)
        {
            var langs = string.Join(", ", fieldLocales.Order(StringComparer.Ordinal).Select(l => $"'{l}'"));
            var fields = string.Join("', '", differences);
            throw Fail.Usage(UsageReason.NotSupported,
                $"Extracting the component '{op.Key}' of a matched list can't keep its texts: the field{(differences.Count == 1 ? "" : "s")} '{fields}' of '{componentType.Key}' {(differences.Count == 1 ? "is" : "are")} the same in every language of the shared entry, but differs in {langs}.",
                $"Keep the component embedded, or make {(differences.Count == 1 ? "that field" : "those fields")} localized on '{componentType.Key}' in the model, then extract it.",
                [.. differences.Select(f => new ProblemError("/key", "notSupported", $"'{f}' differs between the languages"))]);
        }
        var writerFields = (JsonObject)(writerComponent["fields"]?.DeepClone() ?? new JsonObject());
        // The shared entry is new, and its languages are written after the create: lock it before the first write, as
        // every entry a transaction writes is locked before its first write (ADR 0022).
        var sharedId = ctx.NewId();
        await ctx.Content.LockEntriesAsync([sharedId], ct).ConfigureAwait(false);
        var created = await CreateEntryHandler.CreateAsync(new CreateEntry
        {
            Type = componentType.Key,
            Id = sharedId,
            Fields = writerFields,
            Locale = componentType.HasVariants ? writerLocale : null,
            Visibility = visibility.ToNames(),
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct).ConfigureAwait(false);
        if (componentType.HasVariants)
        {
            foreach (var locale in components.Keys.Where(l => l != writerLocale).Order(StringComparer.Ordinal))
            {
                // A language that read the old shared entry in another language has no text of its own there: the new entry
                // gets no variant for it either, so it reads the same language as before.
                if ((string?)components[locale].Component["sys"]?["locale"] is { } readIn && readIn != locale && components.ContainsKey(readIn))
                {
                    continue;
                }
                var fieldsAll = components[locale].Component["fields"] as JsonObject ?? new JsonObject();
                var localized = new JsonObject();
                foreach (var field in componentType.Variant.Fields)
                {
                    if (fieldsAll.TryGetPropertyValue(field.Key, out var value))
                    {
                        localized[field.Key] = value?.DeepClone();
                    }
                }
                await AddLocaleHandler.AddAsync(new AddLocale
                {
                    Entry = new EntryRef(created.Entry.Id),
                    Locale = locale,
                    Fields = localized,
                    Changeset = op.Changeset,
                    Target = op.Target,
                }, ctx, ct).ConfigureAwait(false);
            }
        }
        var sets = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (locale, (path, _)) in components)
        {
            sets[locale] = new JsonObject
            {
                [path] = new JsonObject { ["key"] = op.Key, ["type"] = componentType.Key, ["ref"] = created.Entry.Id.ToString() },
            };
        }
        var written = await UpdateEntryHandler.ApplyLocalesAsync(ctx, target, step, writerLocale, sets, null, ct).ConfigureAwait(false);
        WarnRestricted(ctx, created.Entry.Id, visibility);
        return new ComponentResult(written, created.Entry.Id, writerPath);
    }

    private static JsonNode? ComponentField(JsonObject component, string key) =>
        component["fields"] is JsonObject fields && fields.TryGetPropertyValue(key, out var value) ? value : null;

    private static bool IsSharedComponent(JsonObject component) =>
        component["ref"] is JsonValue || component["sys"]?["ref"] is JsonValue;
}

/// <summary>components.inline: a shared component reference becomes an embedded copy of the shared entry's fields.</summary>
internal sealed class InlineComponentHandler : IOperationHandler<InlineComponent, ComponentResult>
{
    public async ValueTask<ComponentResult> Handle(InlineComponent op, OperationContext ctx, CancellationToken ct)
    {
        var target = await WriteTargets.ResolveAsync(ctx, op.Changeset, op.Target, ct, entry: op.Entry.Id).ConfigureAwait(false);
        var loaded = await EntryLoader.LoadAsync(ctx, op.Entry, lockEntry: false, ct, layer: target.Layer).ConfigureAwait(false);
        var locale = EntryLoader.ResolveLocale(ctx, loaded.Entry, loaded.Type, op.Locale ?? op.Entry.Locale);
        // Outside a matched list the authoring read expands each shared component through the locale's reading chain
        // from its published version; those expanded fields are what gets embedded.
        var read = await new GetEntryHandler().Handle(new GetEntry { Entry = new EntryRef(loaded.Entry.Id), Locale = locale, Changeset = target.Layer }, ctx, ct)
            .ConfigureAwait(false);
        var found = FieldOps.FindComponentIn(loaded.Type, read.Fields, op.Key);
        if (found is not { Matched: true } && target.Layer is not null && locale is not null &&
            loaded.Variant(locale) is { Draft: null, Published: null, SharedDraft: not null })
        {
            // A matched-list operation in a changeset also sees a language that lives only in the shared drafts.
            var sharedRead = await ReadAsync(ctx, loaded, target, locale, ct).ConfigureAwait(false);
            if (FieldOps.FindComponentIn(loaded.Type, sharedRead.Fields, op.Key) is { Matched: true } sharedFound)
            {
                read = sharedRead;
                found = sharedFound;
            }
        }
        if (found is not { } located)
        {
            throw Fail.NotFound(NotFoundReason.Component, $"The entry has no component with the key '{op.Key}'.", "Read the entry and use a key it returns.");
        }
        var (path, component, matched) = located;
        if (matched && loaded.Type.HasVariants && locale is not null)
        {
            return await InlineAcrossLanguagesAsync(ctx, op, target, loaded, locale, path, component, ct).ConfigureAwait(false);
        }
        var (shared, typeKey, fields) = await EmbedFieldsAsync(ctx, loaded, component, op.Key, locale, ct).ConfigureAwait(false);
        await RequirePermissionToWidenAsync(ctx, loaded, path, shared, ct).ConfigureAwait(false);
        var written = await UpdateEntryHandler.ApplyAsync(new UpdateEntry
        {
            Entry = new EntryRef(loaded.Entry.Id),
            Locale = locale,
            Set = new JsonObject { [path] = new JsonObject { ["key"] = op.Key, ["type"] = typeKey, ["fields"] = fields } },
            Changeset = op.Changeset,
            Target = op.Target,
        }, ctx, ct, exactRevision: false, stored: read.Fields).ConfigureAwait(false);
        return new ComponentResult(written, shared, path);
    }

    /// <summary>
    /// Embedding a shared component in an entry that more readers can see than the shared entry lets read it makes its content
    /// more public, so it needs <c>content.visibility</c>, as any other widening does (docs/spec/09-security.md#visibility-m20).
    /// The readers are the page's effective visibility in the layer joined with the visibility of the field holding it. A page
    /// that was never live could be moved under a public parent before its first publish without asking for anything, so only
    /// its own, its type's and the field's visibility count for it.
    /// </summary>
    private static async ValueTask RequirePermissionToWidenAsync(OperationContext ctx, LoadedEntry loaded, string path, Guid shared, CancellationToken ct)
    {
        var page = loaded.WasEverLive
            ? await LayerVisibility.EffectiveAsync(ctx, loaded, ct, includeLastLive: true).ConfigureAwait(false)
            : Visibilities.Effective(loaded.Type, loaded.Visibility, null);
        page = page.And(loaded.Type.FindField(EntryWrites.TopField(path))?.Visibility ?? VisibilityRule.Public);
        var sharedValue = (await ctx.Content.GetEffectiveVisibilitiesAsync([shared], ct).ConfigureAwait(false)).GetValueOrDefault(shared);
        var component = VisibilityRule.Parse(sharedValue);
        if (!page.Widens(component))
        {
            return;
        }
        if (!ctx.Actor.HasPermission(Access.Permissions.ContentVisibility))
        {
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"The shared component is readable by {component.Describe()}, and embedding it here, where {page.Describe()} can read it, lets more readers read it, which needs the permission '{Access.Permissions.ContentVisibility}'; {ctx.Actor.Name ?? ctx.Actor.Id} doesn't have it{(ctx.Actor.TokenId is null ? "" : " with this token")}.",
                "Ask someone with content.visibility to inline it, or make the entry or field as restricted as the shared component.");
        }
        // Grant limits: content.visibility where the entry is (ADR 0033).
        await EntryLimits.RequireAsync(ctx, loaded, EntryLimits.All(loaded), ct, [Access.Permissions.ContentVisibility]).ConfigureAwait(false);
    }

    /// <summary>
    /// Inlining a shared component of a matched list: every language the layer has gets the shared entry's fields for
    /// that language embedded under the same key, so each keeps its own texts.
    /// </summary>
    private static async ValueTask<ComponentResult> InlineAcrossLanguagesAsync(OperationContext ctx, InlineComponent op, ResolvedTarget target, LoadedEntry loaded,
        string writerLocale, string writerPath, JsonObject writerComponent, CancellationToken ct)
    {
        IReadOnlyList<ChangeRow>? changes = target.Changeset is { } targetChangeset
            ? (await ctx.Content.GetEntryChangesAsync(loaded.Entry.Id, ct).ConfigureAwait(false))
                .Where(c => c.ChangesetId == targetChangeset.Id).ToList()
            : null;
        if (changes is not null && loaded.Variant(writerLocale) is { } writerPart)
        {
            Forking.EnsureNotTakenDown(writerPart, changes);
        }
        var locales = new MatchedWrites.Context(ctx.Schema, loaded, target, changes, ctx).AvailableLocales();
        if (!locales.Contains(writerLocale, StringComparer.Ordinal))
        {
            locales = [.. locales, writerLocale];
        }
        var components = new Dictionary<string, (string Path, JsonObject Component)>(StringComparer.Ordinal);
        var stored = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var locale in locales.Order(StringComparer.Ordinal))
        {
            var read = await ReadAsync(ctx, loaded, target, locale, ct).ConfigureAwait(false);
            if (FieldOps.FindComponentIn(loaded.Type, read.Fields, op.Key) is not { } found || !found.Matched)
            {
                continue;
            }
            if (found.Component["sys"]?["ref"] is not JsonValue && found.Component["ref"] is not JsonValue)
            {
                continue;
            }
            components[locale] = (found.Path, found.Component);
            stored[locale] = read.Fields;
        }
        // Entering the changeset gives a language the item changes already there, so its component is read after that.
        var step = await UpdateEntryHandler.EnterLocalesAsync(ctx, target, loaded, writerLocale, components.Keys, changes, ct).ConfigureAwait(false);
        foreach (var locale in step.Entering)
        {
            if (FieldOps.FindComponentIn(loaded.Type, step.Loaded.WriterFields(locale), op.Key) is not { Matched: true } entered ||
                entered.Component["ref"] is not JsonValue reference)
            {
                components.Remove(locale);
                continue;
            }
            var before = components[locale];
            var beforeRef = (string?)(before.Component["sys"]?["ref"] ?? before.Component["ref"]);
            components[locale] = (entered.Path, reference.ToString() == beforeRef ? before.Component : (JsonObject)entered.Component.DeepClone());
        }
        var sets = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        Guid? writerShared = null;
        foreach (var (locale, (path, component)) in components)
        {
            var (shared, typeKey, fields) = await EmbedFieldsAsync(ctx, loaded, component, op.Key, locale, ct).ConfigureAwait(false);
            await RequirePermissionToWidenAsync(ctx, loaded, path, shared, ct).ConfigureAwait(false);
            if (locale == writerLocale)
            {
                writerShared = shared;
                writerPath = path;
            }
            sets[locale] = new JsonObject
            {
                [path] = new JsonObject { ["key"] = op.Key, ["type"] = typeKey, ["fields"] = fields },
            };
        }
        if (writerShared is null)
        {
            throw Fail.Usage(UsageReason.NotSupported, $"The component '{op.Key}' is embedded already.", "Use components.extract to share it instead.");
        }
        var written = await UpdateEntryHandler.ApplyLocalesAsync(ctx, target, step, writerLocale, sets, stored, ct).ConfigureAwait(false);
        return new ComponentResult(written, writerShared.Value, writerPath);
    }

    /// <summary>The entry as the write in <paramref name="locale"/> starts from: a variant only in the shared drafts reads
    /// from the shared drafts, which writing it in the changeset forks.</summary>
    internal static async ValueTask<EntryView> ReadAsync(OperationContext ctx, LoadedEntry loaded, ResolvedTarget target, string? locale, CancellationToken ct)
    {
        var sharedOnly = target.Layer is not null && loaded.Variant(locale) is { Draft: null, Published: null, SharedDraft: not null };
        return await new GetEntryHandler().Handle(new GetEntry
        {
            Entry = new EntryRef(loaded.Entry.Id),
            Locale = locale,
            Changeset = sharedOnly ? null : target.Layer,
        }, ctx, ct).ConfigureAwait(false);
    }

    /// <summary>The shared component's entry id, type and embedded fields, from the component the authoring read already
    /// expanded through the locale's reading chain; a shared component too deep to expand is read on its own the same way.</summary>
    private static async ValueTask<(Guid Shared, string Type, JsonObject Fields)> EmbedFieldsAsync(OperationContext ctx, LoadedEntry loaded, JsonObject component,
        string key, string? locale, CancellationToken ct)
    {
        if (component["ref"] is JsonValue left && Guid.TryParse(left.ToString(), out var stored) && ctx.Schema.FindType((string?)component["type"] ?? "") is { } type)
        {
            var load = EntryLoader.StubLoader(ctx, loaded.Entry.SiteId, locale ?? EntryLoader.DefaultLocale(ctx.Schema, loaded.Entry.SiteId));
            var entry = (await load([stored], [stored], ct)).GetValueOrDefault(stored);
            component.Remove("ref");
            component["sys"] = new JsonObject { ["ref"] = stored.ToString() };
            component["fields"] = entry?.Fields is { } published ? type.Upgrade(published) : null;
        }
        if (component["sys"]?["ref"] is not JsonValue reference || !Guid.TryParse(reference.ToString(), out var shared))
        {
            throw Fail.Usage(UsageReason.NotSupported, $"The component '{key}' is embedded already.", "Use components.extract to share it instead.");
        }
        var fields = (JsonObject)(component["fields"]?.DeepClone() ?? new JsonObject());
        return (shared, (string?)component["type"] ?? "", fields);
    }
}
