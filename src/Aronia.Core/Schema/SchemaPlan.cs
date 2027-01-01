using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aronia.Json;

namespace Aronia.Schema;

[JsonConverter(typeof(CamelCaseEnumConverter<SchemaStepKind>))]
public enum SchemaStepKind
{
    AddSite,
    AlterSite,

    /// <summary>
    /// A site disappears from the model: refused while it has anything live, else its content, routes, redirects, tokens and
    /// grants limited to it are removed (destructive, breaking; docs/spec/04-schema.md#removing-a-site).
    /// </summary>
    RemoveSite,
    AddType,
    AlterType,
    AddField,
    AlterField,

    /// <summary>An optional field becomes required: publishing validates it from then on (breaking for consumers).</summary>
    Require,

    /// <summary>A type, field or enum member has a new key (<c>[RenamedFrom]</c>); a field's old key is served as a deprecated alias.</summary>
    Rename,

    /// <summary>A field or type is retired (<c>[Retired]</c>): read-only and still served until it is pruned.</summary>
    Retire,

    /// <summary>A field or type disappears from the model: its drafts and documents lose it (destructive, breaking).</summary>
    Prune,

    /// <summary>An invariant field becomes localized: variants read the invariant value until they set their own.</summary>
    Localize,

    /// <summary>A field becomes (or stops being) <c>[Filterable]</c>/<c>[Sortable]</c>: its expression index is created or dropped.</summary>
    Index,

    /// <summary>A page type's route pattern changes: every route of the type is recomputed, the old paths kept as redirects.</summary>
    Route,

    /// <summary>A visibility group is declared (<c>[assembly: VisibilityGroup]</c>): content and read tokens may name it.</summary>
    AddGroup,

    /// <summary>A change no plan can apply (kind changes, unlocalizing, removing locales, plain object types that can't become one): it needs a content migration.</summary>
    Unsupported,
}

[JsonConverter(typeof(CamelCaseEnumConverter<SchemaActionKind>))]
public enum SchemaActionKind
{
    /// <summary>Creates a field's expression index on the read model.</summary>
    CreateIndex,

    /// <summary>Drops a field's expression index.</summary>
    DropIndex,

    /// <summary>Recomputes a type's stored document sort keys from its stored fields (a sortable text field changed).</summary>
    RefreshSortKeys,

    /// <summary>Moves stored entries (and their documents) from a type's earlier key to its current key.</summary>
    RenameTypeKey,

    /// <summary>Recomputes the routes of every live page of a type, keeping the old paths as redirects.</summary>
    RerouteType,

    /// <summary>Recomputes the routes of every live page of a site (its fallback-routing mode changed).</summary>
    RerouteSite,

    /// <summary>Projects the published and draft documents of every entry of a type again (computed values changed).</summary>
    RebuildDocuments,

    /// <summary>Removes a field's values from drafts and its rows from the reference index, then rebuilds the documents.</summary>
    PruneField,

    /// <summary>Removes what is left of a type with no active entries (documents, drafts and routes of deleted ones).</summary>
    PruneType,

    /// <summary>Records each entry's singleton key (a type became a singleton, or its key field changed).</summary>
    SetSingletonKeys,

    /// <summary>Clears the singleton keys of a type that is no longer a singleton.</summary>
    ClearSingletonKeys,

    /// <summary>
    /// Gives every entry of a type that gains its first localized field a variant per locale, holding the localized
    /// fields' values: a published variant version where the invariant part is published (or was), and variant drafts
    /// in the layers whose invariant drafts change them.
    /// </summary>
    CreateVariants,

    /// <summary>
    /// Renames a visibility group in stored content (entries' own and effective visibility, versions, the read model's
    /// documents, recorded visibility changes) and in read tokens' groups.
    /// </summary>
    RenameGroup,

    /// <summary>
    /// Recomputes the effective visibility of every entry of a type (its minimum changed) and of the placed pages under
    /// them, through the read model's documents.
    /// </summary>
    RecomputeVisibility,

    /// <summary>
    /// Removes the search documents (full text, drafts' and vector chunks) of a type's entries: a field's visibility
    /// changed, so the index must not keep its values (M20-B). The indexers build them again after <c>schema.applied</c>.
    /// </summary>
    DropSearchDocuments,

    /// <summary>
    /// Rewrites the drafts of every entry of a type in the current shape: values under earlier keys (of fields and of
    /// embedded component types) move to the current keys, and pruned values go. Versions are never rewritten; they are
    /// read through the key history.
    /// </summary>
    RewriteDrafts,

    /// <summary>
    /// Purges the cached responses that can show a type's entries, in every site (<c>s:{site}</c>, which stands for the
    /// whole site, and the type's listings): what a field shows changed for some readers (its visibility, M20), and
    /// responses embed the entries elsewhere too (references, field fallback). Writes nothing.
    /// </summary>
    PurgeType,

    /// <summary>
    /// Removes a site for good (no entry of it is live): its entries and everything kept of them, its routes and redirects,
    /// its shared documents in locales no other site has, its read and preview tokens (revoked), the grants limited to it,
    /// and itself from webhooks' site filters (a webhook filtered to it alone is disabled).
    /// </summary>
    RemoveSite,
}

/// <summary>
/// One data change a step makes when the plan is applied. Actions over entries (<see cref="PerEntry"/>) work through the
/// entries of a type or site in batches, so a resumable run (M3) can split them across transactions.
/// </summary>
public sealed record SchemaAction
{
    public required SchemaActionKind Kind { get; init; }

    public string? Site { get; init; }

    public string? Type { get; init; }

    public string? Field { get; init; }

    /// <summary><see cref="SchemaActionKind.RenameTypeKey"/> and <see cref="SchemaActionKind.RenameGroup"/>: the earlier key.</summary>
    public string? From { get; init; }

    /// <summary><see cref="SchemaActionKind.RenameGroup"/>: the visibility group's key.</summary>
    public string? Group { get; init; }

    /// <summary>Index actions: the index's name (<c>aronia_f_{type}_{field}</c>, or <c>aronia_s_{type}_{field}</c> for a sort key) and method (<c>btree</c> or <c>gin</c>).</summary>
    public string? Index { get; init; }

    public string? Method { get; init; }

    /// <summary>An index action on a sortable text field's stored sort key (<c>aronia_s_…</c>) rather than its value.</summary>
    public bool SortKeyIndex { get; init; }

    /// <summary>Whether the action works through entries one batch at a time (chunkable), rather than one statement.</summary>
    public bool PerEntry => Kind is SchemaActionKind.RerouteType or SchemaActionKind.RerouteSite or SchemaActionKind.RebuildDocuments or SchemaActionKind.PruneField
        or SchemaActionKind.SetSingletonKeys or SchemaActionKind.CreateVariants or SchemaActionKind.RewriteDrafts;
}

/// <summary>What the analysis of a step looks at in stored content before the plan is applied.</summary>
internal enum SchemaCheck
{
    None,

    /// <summary>Published values the field's new rules (constraints, allowed types, nodes, enum members) would refuse.</summary>
    Values,

    /// <summary>Published entries with no value for a field that becomes required, or with a reference that publishing will refuse (its target isn't live, or fewer readers may read it).</summary>
    Required,

    /// <summary>Entries a type that becomes a singleton would have more than one of, per site (and key).</summary>
    Singleton,

    /// <summary>Placed pages the type's new tree rules wouldn't allow.</summary>
    TreeRules,

    /// <summary>Entries in sites the type is no longer allowed in.</summary>
    AllowedSites,

    /// <summary>Live entries of a type being retired (retiring needs none).</summary>
    RetireType,

    /// <summary>Stored values of a field (or entries of a type) a prune would remove; with none, it isn't destructive.</summary>
    PruneData,

    /// <summary>Entries whose visibility (own, or a recorded change) names a visibility group the model stops declaring.</summary>
    GroupInUse,

    /// <summary>
    /// Values stored under a key that is no member's in the applied model and reads as another enum member from this plan on than until now (<see cref="SchemaStep.StoredMember"/>,
    /// #406): with none, the step isn't in the plan.
    /// </summary>
    FormerMember,

    /// <summary>Embedded components of a removed type that a type has from this plan on (#419), with a value under <see cref="SchemaStep.Field"/> when the step has one: with none, the step isn't in the plan.</summary>
    FormerType,

    /// <summary>What a site being removed holds: refused while anything of it is live; with nothing stored, it isn't destructive.</summary>
    RemoveSite,

    /// <summary>
    /// A matched list's languages must already have the same items, in the same order, with the same invariant values
    /// (published, shared drafts and every open changeset's drafts). Refused when one entry's languages differ.
    /// </summary>
    MatchedList,
}

/// <summary>One step of a schema plan, classified for storage, for consumers and for older replicas.</summary>
public sealed record SchemaStep
{
    public required SchemaStepKind Kind { get; init; }

    public string? Site { get; init; }

    public string? Type { get; init; }

    public string? Field { get; init; }

    /// <summary>A step about a visibility group (added, renamed or removed): its key.</summary>
    public string? Group { get; init; }

    /// <summary>A step about a plain object type's field (a rename, an earlier key no longer served, a kind change, a rule or enum members that change, a prune, object types that can't become one): the object type's name.</summary>
    public string? Object { get; init; }

    /// <summary>A rename's earlier key.</summary>
    public string? From { get; init; }

    public required string Description { get; init; }

    /// <summary>Whether a front end built against the previous manifest keeps working (expand/contract).</summary>
    public required bool ConsumerSafe { get; init; }

    /// <summary>Whether applying the step removes data, or lets more people get it. Destructive steps need an explicit approval.</summary>
    public bool Destructive { get; init; }

    /// <summary>Whether a plan can apply the step. A plan with an unsupported step can't be applied.</summary>
    public bool Supported { get; init; } = true;

    /// <summary>
    /// Whether a replica running the previous manifest can keep running after the step was applied (a rolling deploy):
    /// added types and fields, field renames, retirements, localizing, and added indexes.
    /// </summary>
    public bool ExpandCompatible { get; init; }

    /// <summary>The data changes applying the step makes. They run with the other steps' in an order of their own (<c>SchemaApplication.InOrder</c>).</summary>
    public IReadOnlyList<SchemaAction> Actions { get; init; } = [];

    /// <summary>Entries the step affects in stored content (the first few), found by the plan's analysis.</summary>
    public IReadOnlyList<Guid> Affected { get; init; } = [];

    /// <summary>How many entries the step affects; null when the step has no analysis.</summary>
    public int? AffectedCount { get; init; }

    /// <summary>A <see cref="SchemaStepKind.RemoveSite"/> step's analysis: everything applying it removes or changes.</summary>
    public SiteRemoval? Removal { get; init; }

    [JsonIgnore]
    internal SchemaCheck Check { get; init; }

    /// <summary>
    /// For a step refused because computed values can't be computed: what the first getter threw. It quotes what the model's code
    /// says, which may hold values, so it is never part of the plan as shown.
    /// </summary>
    [JsonIgnore]
    internal string? Thrown { get; init; }

    /// <summary>
    /// Whether a <see cref="SchemaCheck.Values"/> check covers the fields inside the step's field too: made writable again, it makes the rules
    /// of everything in it hold again, whichever plan changed them.
    /// </summary>
    [JsonIgnore]
    internal bool ChecksInside { get; init; }

    /// <summary>
    /// The applied object types whose stored values a step about a plain object type's field looks at (other names than
    /// <see cref="Object"/> when the class is renamed too): the one a pruned field is in, or those with a former enum member.
    /// </summary>
    [JsonIgnore]
    internal IReadOnlyList<string> StoredObjects { get; init; } = [];

    /// <summary>
    /// A step's own hint when it can't apply, instead of the general expand/contract advice in <c>schema.apply</c>.
    /// </summary>
    [JsonIgnore]
    internal string? UnsupportedHint { get; init; }

    /// <summary>The enum member key a <see cref="SchemaCheck.FormerMember"/> step is about.</summary>
    [JsonIgnore]
    internal string? StoredMember { get; init; }

    /// <summary>
    /// For a <see cref="SchemaCheck.MatchedList"/> step: each entry type and top-level matched list field whose
    /// languages must already be aligned.
    /// </summary>
    [JsonIgnore]
    internal IReadOnlyList<(string Type, string Field)> MatchedLists { get; init; } = Array.Empty<(string Type, string Field)>();

    /// <summary>
    /// What the plan's hash (and a confirm token) take of the step in place of <see cref="Description"/>, when that carries
    /// counts that change as people work (a site's removal); null for the description itself.
    /// </summary>
    [JsonIgnore]
    internal string? StableDescription { get; init; }

    /// <summary>
    /// Whether a <see cref="SchemaStepKind.Rename"/> step renames a type's field: <see cref="From"/> is then the field's earlier key.
    /// A step that renames an enum member names its field too, but its <see cref="From"/> is the member's; one that renames a plain
    /// object's field names the <see cref="Object"/> instead of a type (an older host can't run beside it).
    /// </summary>
    [JsonIgnore]
    internal bool RenamesField { get; init; }
}

/// <summary>What removing a site removes or changes (a <see cref="SchemaStepKind.RemoveSite"/> step's analysis), for the dry run to list.</summary>
public sealed record SiteRemoval
{
    /// <summary>Its entries, of any lifecycle; <see cref="SchemaStep.Affected"/> lists the first few.</summary>
    public int Entries { get; init; }

    /// <summary>Their drafts, in the shared draft and in changesets.</summary>
    public int Drafts { get; init; }

    /// <summary>Their versions: published ones and checkpoints.</summary>
    public int Versions { get; init; }

    /// <summary>The site's routes other than redirects (canonical, fallback, mounts and anchors).</summary>
    public int Routes { get; init; }

    /// <summary>The site's redirects, by hand and from history.</summary>
    public int Redirects { get; init; }

    /// <summary>Changesets not yet published or abandoned that lose the drafts and changes of its entries (an approval of one is dropped).</summary>
    public IReadOnlyList<Guid> Changesets { get; init; } = [];

    /// <summary>Read and preview tokens bound to the site, revoked.</summary>
    public int Tokens { get; init; }

    /// <summary>Stored grants limited to the site (or to a subtree of one of its pages), removed.</summary>
    public int Grants { get; init; }

    /// <summary>Webhooks whose site filter loses the site.</summary>
    public IReadOnlyList<string> Webhooks { get; init; } = [];

    /// <summary>Webhooks filtered to the site alone: disabled, their filter kept (so enabling one again never widens it to every site).</summary>
    public IReadOnlyList<string> DisabledWebhooks { get; init; } = [];

    /// <summary>The site's locales no other site has: shared entries' documents there go too.</summary>
    public IReadOnlyList<string> Locales { get; init; } = [];
}

/// <summary>The diff between the applied manifest and the code's manifest.</summary>
public sealed record SchemaPlan
{
    public string? FromHash { get; init; }

    public required string ToHash { get; init; }

    public required IReadOnlyList<SchemaStep> Steps { get; init; }

    [JsonIgnore]
    public bool IsEmpty => FromHash == ToHash && Steps.Count == 0;

    /// <summary>Whether every step can be applied without asking: supported and not destructive.</summary>
    public bool CanApply => Steps.All(s => s.Supported && !s.Destructive);

    /// <summary>Whether any step is destructive (it needs an explicit approval).</summary>
    public bool HasDestructive => Steps.Any(s => s.Destructive);

    /// <summary>Whether every step is consumer-safe (front ends built against the previous manifest keep working).</summary>
    public bool ConsumerSafe => Steps.All(s => s.ConsumerSafe);
}

/// <summary>
/// Diffs two manifests into a schema plan (docs/spec/04-schema.md#schema-migrations, ADR 0021): every step classified
/// as consumer-safe or breaking, destructive or not, and expand-compatible for older replicas or not, with the data
/// actions applying it takes. Pure: the analysis of stored content and the application happen elsewhere.
/// </summary>
public static class SchemaPlanner
{
    // The revision a plan is applied as, in the key history it is planned with. None is as late: what counts only from it on, no stored value has.
    private const int Next = int.MaxValue;

    public static SchemaPlan Plan(ContentSchema? applied, ContentSchema code)
    {
        var steps = new List<SchemaStep>();
        if (applied is not null && applied.Hash == code.Hash)
        {
            return new SchemaPlan { FromHash = applied.Hash, ToHash = code.Hash, Steps = steps };
        }

        PlanSites(applied, code, steps);
        PlanGroups(applied, code, steps);
        // The key history once the plan is applied.
        var history = applied is null ? SchemaHistory.Empty : new SchemaHistory(SchemaHistory.Fold(applied.History.Data, applied, code, Next), new Dictionary<string, int>());
        var matchedReach = MatchedReach.Of(applied, code);
        var renames = PlanTypes(applied, code, history, steps, matchedReach);
        PlanObjects(applied, code, history, renames, steps, matchedReach);
        return new SchemaPlan { FromHash = applied?.Hash, ToHash = code.Hash, Steps = steps };
    }

    /// <summary>The visibility groups a plan renames, from the earlier key to the new one.</summary>
    internal static IReadOnlyDictionary<string, string> GroupRenames(IEnumerable<SchemaStep> steps) =>
        steps.Where(s => s.Kind == SchemaStepKind.Rename && s.Group is not null).ToDictionary(s => s.From!, s => s.Group!, StringComparer.Ordinal);

    /// <summary>Whether an older replica can keep running after this step was applied by a newer one.</summary>
    public static bool IsExpandCompatible(SchemaStep step) => step.ExpandCompatible;

    /// <summary>
    /// What was applied since an older model (<paramref name="since"/>) that a host on it can't run beside: steps that aren't expand-compatible,
    /// and keys of its own that are another field's or type's now, which no single step from the one model to the other shows.
    /// </summary>
    internal static List<string> Incompatible(SchemaPlan since, ContentSchema applied, ContentSchema code) =>
        [.. since.Steps.Where(s => !IsExpandCompatible(s)).Select(s => s.Description),
            .. applied.History.ReusedSince(code).Select(k => $"Rename {k} and use its key again (values stored under it now aren't what it held)")];

    /// <summary>The name of a field's value index on the read model: after the manifest field, within Postgres' 63 characters.</summary>
    public static string IndexName(string type, string field) => IndexName("aronia_f_", type, field);

    /// <summary>The name of a sortable text field's sort key index, within Postgres' 63 characters.</summary>
    public static string SortKeyIndexName(string type, string field) => IndexName("aronia_s_", type, field);

    private static string IndexName(string prefix, string type, string field)
    {
        var name = $"{prefix}{type}_{field}";
        if (name.Length <= 63)
        {
            return name;
        }
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..8];
        return name[..54] + "_" + hash;
    }

    /// <summary>The index method a field's kind needs: btree for scalars (filter and sort), GIN for references and lists (containment).</summary>
    public static string IndexMethod(FieldSchema field) => field.Kind is FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.List ? "gin" : "btree";

    /// <summary>Whether the field's value has a value index: a <c>[Filterable]</c> field, or a sortable field not sorted by its key.</summary>
    private static bool ValueIndexed(FieldSchema field) => field.Manifest.Filterable || (field.Manifest.Sortable && !field.SortsByKey);

    /// <summary>Whether the field is sorted by its key and has a key index: a <c>[Sortable]</c> text field.</summary>
    private static bool KeyIndexed(FieldSchema field) => field.SortsByKey;

    private static SchemaAction CreateIndex(string type, FieldSchema field) =>
        new() { Kind = SchemaActionKind.CreateIndex, Type = type, Field = field.Key, Index = IndexName(type, field.Key), Method = IndexMethod(field) };

    private static SchemaAction CreateKeyIndex(string type, FieldSchema field) =>
        new() { Kind = SchemaActionKind.CreateIndex, Type = type, Field = field.Key, Index = SortKeyIndexName(type, field.Key), Method = "btree", SortKeyIndex = true };

    private static SchemaAction DropIndex(string type, string field) =>
        new() { Kind = SchemaActionKind.DropIndex, Type = type, Field = field, Index = IndexName(type, field) };

    private static SchemaAction DropKeyIndex(string type, string field) =>
        new() { Kind = SchemaActionKind.DropIndex, Type = type, Field = field, Index = SortKeyIndexName(type, field), SortKeyIndex = true };

    private static List<SchemaAction> CreateIndexes(string type, FieldSchema field)
    {
        var actions = new List<SchemaAction>();
        if (ValueIndexed(field))
        {
            actions.Add(CreateIndex(type, field));
        }
        if (KeyIndexed(field))
        {
            actions.Add(CreateKeyIndex(type, field));
        }
        return actions;
    }

    private static List<SchemaAction> DropIndexes(string type, string fieldKey, FieldSchema field)
    {
        var actions = new List<SchemaAction>();
        if (ValueIndexed(field))
        {
            actions.Add(DropIndex(type, fieldKey));
        }
        if (KeyIndexed(field))
        {
            actions.Add(DropKeyIndex(type, fieldKey));
        }
        return actions;
    }

    private static List<SchemaAction> IndexChanges(string type, FieldSchema old, FieldSchema field)
    {
        var actions = new List<SchemaAction>();
        if (ValueIndexed(old) && !ValueIndexed(field))
        {
            actions.Add(DropIndex(type, old.Key));
        }
        if (!ValueIndexed(old) && ValueIndexed(field))
        {
            actions.Add(CreateIndex(type, field));
        }
        if (KeyIndexed(old) && !KeyIndexed(field))
        {
            actions.Add(DropKeyIndex(type, old.Key));
        }
        if (!KeyIndexed(old) && KeyIndexed(field))
        {
            actions.Add(CreateKeyIndex(type, field));
        }
        return actions;
    }

    private static SchemaAction RefreshSortKeys(string type) => new() { Kind = SchemaActionKind.RefreshSortKeys, Type = type };

    private static void PlanSites(ContentSchema? applied, ContentSchema code, List<SchemaStep> steps)
    {
        foreach (var site in code.Sites)
        {
            var previous = applied?.FindSite(site.Id);
            if (previous is null)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AddSite, Site = site.Id, Description = $"Add site '{site.Id}' ({string.Join(", ", site.Locales)})", ConsumerSafe = true,
                    // A locale no site had: shared entries without variants are live in every locale of every site, so each
                    // gets a document there (as when a site gains a locale). Pages of a new site have no entries yet.
                    Actions = applied is not null && site.Locales.Except(applied.Sites.SelectMany(s => s.Locales)).Any() ? NewLocaleDocuments(code, site) : [],
                });
                continue;
            }

            var removed = previous.Locales.Except(site.Locales).ToList();
            if (removed.Count > 0)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Unsupported, Site = site.Id, ConsumerSafe = false, Supported = false,
                    Description = $"Remove locale(s) {string.Join(", ", removed)} from site '{site.Id}' (their variants and routes would have no locale; unpublish and delete them first, with a content migration)",
                });
                continue;
            }
            if (!previous.Locales.SequenceEqual(site.Locales) || previous.UrlStrategy != site.UrlStrategy)
            {
                // A page's routes follow the strategy, the default locale (its paths, and every other locale's fallback) and the
                // locales a page has a route in: a non-localized page has one in each, as does a page served by fallback.
                var moves = previous.UrlStrategy != site.UrlStrategy || previous.DefaultLocale != site.DefaultLocale;
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterSite, Site = site.Id, ConsumerSafe = !moves,
                    Description = $"Change site '{site.Id}' (locales {string.Join(", ", site.Locales)}, {site.UrlStrategy})" +
                        (moves ? " (pages move to their new URLs, and the old ones redirect)" : " (its routes are computed again)"),
                    // An entry without variants is live in every locale of its site (of every site, shared), so a locale added
                    // gives each of them a document there; its routes are computed from those documents (a mount's settings).
                    Actions = [.. site.Locales.Except(previous.Locales).Any() ? NewLocaleDocuments(code, site) : [],
                        new SchemaAction { Kind = SchemaActionKind.RerouteSite, Site = site.Id }],
                });
            }
            if (previous.FallbackRouting != site.FallbackRouting)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterSite, Site = site.Id, ConsumerSafe = true,
                    Description = $"Route site '{site.Id}' in locales where a page isn't live by fallback mode '{site.FallbackRouting.ToString().ToLowerInvariant()}' (its fallback routes are recomputed)",
                    Actions = [new SchemaAction { Kind = SchemaActionKind.RerouteSite, Site = site.Id }],
                });
            }
            if (previous.FieldFallback != site.FieldFallback)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterSite, Site = site.Id, ConsumerSafe = true,
                    Description = $"Turn field fallback {(site.FieldFallback ? "on" : "off")} in site '{site.Id}' (applied when reading)",
                });
            }
            if (previous.Locales.SequenceEqual(site.Locales) && previous.UrlStrategy == site.UrlStrategy &&
                site.Locales.Any(l => !previous.Fallbacks(l).SequenceEqual(site.Fallbacks(l))))
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterSite, Site = site.Id, ConsumerSafe = true,
                    Description = $"Change the fallback chains of site '{site.Id}'",
                    Actions = site.FallbackRouting == FallbackRouting.None ? [] : [new SchemaAction { Kind = SchemaActionKind.RerouteSite, Site = site.Id }],
                });
            }
        }

        foreach (var site in applied?.Sites ?? [])
        {
            if (code.FindSite(site.Id) is null)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.RemoveSite, Site = site.Id, ConsumerSafe = false, Destructive = true, Check = SchemaCheck.RemoveSite,
                    Description = $"Remove site '{site.Id}' (its entries, drafts, history, routes and redirects; its read and preview tokens are revoked and grants limited to it removed)",
                    Actions = [new SchemaAction { Kind = SchemaActionKind.RemoveSite, Site = site.Id }],
                });
            }
        }
    }

    /// <summary>
    /// A site gains a locale (a new site with one no site had, or an existing site's): an entry without variants is live in
    /// every locale of its site (of every site, shared), so the types such entries can be of get their documents rebuilt.
    /// </summary>
    private static List<SchemaAction> NewLocaleDocuments(ContentSchema code, SiteDefinition site) =>
        [.. code.Types.Where(t => t.CanBeEntry && !t.HasVariants && (t.AllowedSites is null || t.AllowedSites.Contains(site.Id)))
            .Select(t => new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = t.Key })];

    /// <summary>
    /// Visibility groups (docs/spec/04-schema.md#visibility-groups-m20): added ones; renamed ones (<c>RenamedFrom</c> on the
    /// group), whose stored names and read tokens move to the new key; and removed ones, which the analysis refuses while
    /// content names them, so a schema change never makes content more public.
    /// </summary>
    private static void PlanGroups(ContentSchema? applied, ContentSchema code, List<SchemaStep> steps)
    {
        var before = applied?.Manifest.VisibilityGroups ?? [];
        var now = code.Manifest.VisibilityGroups ?? [];
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in now)
        {
            if (before.Any(g => g.Key == group.Key))
            {
                matched.Add(group.Key);
                continue;
            }
            if (applied is not null && (group.RenamedFrom ?? []).FirstOrDefault(k => before.Any(g => g.Key == k) && now.All(g => g.Key != k)) is { } earlier)
            {
                matched.Add(earlier);
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Rename, Group = group.Key, From = earlier, ConsumerSafe = false,
                    Description = $"Rename visibility group '{earlier}' to '{group.Key}' (stored visibility and read tokens move to the new key; front ends that send '{earlier}' as a visitor's group must move)",
                    Actions = [new SchemaAction { Kind = SchemaActionKind.RenameGroup, Group = group.Key, From = earlier }],
                });
                continue;
            }
            steps.Add(new SchemaStep { Kind = SchemaStepKind.AddGroup, Group = group.Key, ConsumerSafe = true, ExpandCompatible = true, Description = $"Add visibility group '{group.Key}'" });
        }
        foreach (var group in before.Where(g => !matched.Contains(g.Key)))
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Prune, Group = group.Key, ConsumerSafe = false, Check = SchemaCheck.GroupInUse,
                Description = $"Remove visibility group '{group.Key}' (read tokens holding it read as if they didn't)",
            });
        }
    }

    /// <summary>
    /// A type's minimum visibility changed (<c>[Visibility]</c> on the type): the effective visibility of its entries and
    /// the pages under them is recomputed. Widening makes content more public, so it is destructive (it needs
    /// <c>allowDestructive</c> and, outside development, an approved plan).
    /// </summary>
    private static void PlanMinimum(ContentTypeSchema previous, ContentTypeSchema type, List<SchemaStep> steps, IReadOnlyDictionary<string, string> groupRenames)
    {
        var was = previous.MinimumVisibility.Rename(groupRenames);
        var now = type.MinimumVisibility;
        if (was == now || !type.CanBeEntry)
        {
            return;
        }
        var widens = now.Widens(was);
        steps.Add(new SchemaStep
        {
            Kind = SchemaStepKind.AlterType, Type = type.Key, ConsumerSafe = true, Destructive = widens,
            Description = $"Change the minimum visibility of '{type.Key}' from {was.Describe()} to {now.Describe()} " +
                (widens ? "(more readers may read its entries: confirm it with allowDestructive)" : "(fewer readers may read its entries)") +
                "; its entries' effective visibility and the pages' under them are recomputed",
            Actions = [new SchemaAction { Kind = SchemaActionKind.RecomputeVisibility, Type = type.Key }],
        });
    }

    /// <summary>Plans the types, and gives those renamed: the new key by the earlier one.</summary>
    private static Dictionary<string, string> PlanTypes(ContentSchema? applied, ContentSchema code, SchemaHistory history, List<SchemaStep> steps,
        MatchedReach matchedReach)
    {
        var matched = new HashSet<string>(StringComparer.Ordinal);
        // Type renames in this plan, by earlier key: references and component fields that name the earlier key still accept the type.
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var type in code.Types.Where(t => applied is not null && applied.FindType(t.Key) is null))
        {
            if (code.EarlierType(type, applied!) is { } earlier)
            {
                renames[earlier.Key] = type.Key;
            }
        }
        foreach (var type in code.Types)
        {
            var previous = applied?.FindType(type.Key);
            if (previous is null && applied is not null &&
                code.EarlierType(type, applied) is { } renamed)
            {
                previous = renamed;
                renames[renamed.Key] = type.Key;
                // Expression indexes are partial on the type key: the old ones go, the new type's are created.
                List<SchemaAction> actions = [new SchemaAction { Kind = SchemaActionKind.RenameTypeKey, Type = type.Key, From = renamed.Key },
                    .. renamed.Fields.SelectMany(f => DropIndexes(renamed.Key, f.Key, f)), .. type.Fields.SelectMany(f => CreateIndexes(type.Key, f))];
                if (type.IsComponent)
                {
                    // Embedded instances name the type: drafts are rewritten under the new key, versions read through the history.
                    actions.AddRange(RewriteEmbedding(code, type.Key, null));
                }
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Rename, Type = type.Key, From = renamed.Key, ConsumerSafe = false,
                    Description = $"Rename type '{renamed.Key}' to '{type.Key}' (stored entries{(type.IsComponent ? " and embedded components" : "")} move to the new key and are " +
                        "served under it, so front ends that compare type keys must move; input may still name the old key while [RenamedFrom] stays)",
                    Actions = actions,
                });
            }
            PlanFormerTypes(applied, previous, type, code, history, steps);
            if (previous is null)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AddType, Type = type.Key, ConsumerSafe = true, ExpandCompatible = true,
                    Description = $"Add {type.Manifest.Kind} type '{type.Key}' with {type.Fields.Count} field(s){RetiredNeeds.OfType(code, type)}",
                    // Components from when the model had the type before are its own again.
                    Actions = [.. (applied?.History.RemovedType(type.Key) is null ? new List<SchemaAction>() : RewriteEmbedding(code, type.Key, null)),
                        .. type.Fields.SelectMany(f => CreateIndexes(type.Key, f))],
                });
                continue;
            }
            matched.Add(previous.Key);
            PlanType(previous, type, code, history, renames, steps, matchedReach);
            PlanMinimum(previous, type, steps, GroupRenames(steps));
        }

        foreach (var type in applied?.Types ?? [])
        {
            if (!matched.Contains(type.Key) && code.FindType(type.Key) is null)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Prune, Type = type.Key, ConsumerSafe = false, Destructive = true, Check = SchemaCheck.PruneData,
                    Description = type.Retired
                        ? $"Prune the retired type '{type.Key}'"
                        : $"Remove type '{type.Key}' (mark it [Retired] first to keep serving its entries until consumers move off it)",
                    Actions = [new SchemaAction { Kind = SchemaActionKind.PruneType, Type = type.Key }, .. type.Fields.SelectMany(f => DropIndexes(type.Key, f.Key, f))],
                });
            }
        }
        return renames;
    }

    /// <summary>
    /// The components of removed component types that are a type's from this plan on (#419): those of one it names with <c>[RenamedFrom]</c> (by the key that one had last), of one whose key it is renamed
    /// to, and its own when it comes back. Another type's are refused where a stored value could read as something else: nothing stored says which type wrote it once both are one.
    /// </summary>
    private static void PlanFormerTypes(ContentSchema? applied, ContentTypeSchema? previous, ContentTypeSchema type, ContentSchema code, SchemaHistory history, List<SchemaStep> steps)
    {
        if (applied is null || !type.IsComponent)
        {
            return;
        }
        var named = type.RenamedFrom.Where(k => k != previous?.Key && history.Data.Types?.GetValueOrDefault(k) == type.Key &&
            (previous is null || applied.History.Data.Types?.GetValueOrDefault(k) != previous.Key) &&
            (history.Data.TypesTaken?.GetValueOrDefault(k) is not [.., var last] || last.Fields.Contains(type.Key)));
        var left = applied.History.RemovedType(type.Key);
        foreach (var former in left is null ? named : named.Prepend(type.Key))
        {
            var was = applied.FindType(former) ?? applied.History.RemovedType(former);
            if (!(former == type.Key && previous is null) && Differs(former, was) is { } why)
            {
                steps.Add(Unsupported(type.Key, null, $"Read the components of the removed type '{former}' as '{type.Key}': {why}, so stored values could be read as something else (" + (former == type.Key
                    ? $"rename '{previous!.Key}' to a key no removed type had)"
                    : $"have the component type '{former}' again with the fields it had last, leave it out of [RenamedFrom], and move its components to '{type.Key}' with a content migration)")) with { From = former, Check = SchemaCheck.FormerType });
                continue;
            }
            if (former == type.Key)
            {
                steps.AddRange(ReusedAtOnce(was!, type).Select(r => Unsupported(type.Key, r.Key, r.Description) with { From = former, Check = SchemaCheck.FormerType }));
            }
            else
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Rename, Type = type.Key, From = former, ConsumerSafe = previous is not null, ExpandCompatible = previous is not null, Check = SchemaCheck.FormerType,
                    Description = $"Rename the former component type '{former}' to '{type.Key}' (embedded components still stored as '{former}' are rewritten in drafts and documents and served under the new key)",
                    Actions = RewriteEmbedding(code, type.Key, null),
                });
            }
            steps.AddRange(type.Lacks(was!).Select(field => new SchemaStep
            {
                Kind = SchemaStepKind.Prune, Type = type.Key, Field = field, From = former, ConsumerSafe = false, Destructive = true, Check = SchemaCheck.FormerType,
                Description = $"Remove '{field}' from the components of the removed type '{former}' ('{type.Key}' has no such field; versions keep their history)",
            }));
        }

        string? Differs(string former, ContentTypeSchema? was)
        {
            if (was is null)
            {
                return "what fields it had isn't recorded";
            }
            // Until now, or in this plan.
            if (applied.History.HasFieldHistory(former) || applied.History.HasFieldHistory(previous?.Key ?? type.Key) || type.Fields.Any(f => f.RenamedFrom.Count > 0) ||
                ((previous ?? left) is { } own && type.Lacks(own).Any()))
            {
                return "one of them has had a field key renamed, removed or used again";
            }
            if (was.Fields.FirstOrDefault(f => type.FindField(f.Key) is { } its && !(f.SameKind(its) && f.Manifest.Object == its.Manifest.Object && EnumOf(f) == EnumOf(its))) is { } other)
            {
                return $"their fields '{other.Key}' hold values of different kinds, classes or enums";
            }
            return applied.History.Data.MembersTaken?.ContainsKey(former) == true || history.Data.MembersTaken?.ContainsKey(type.Key) == true
                ? "an enum member's key in one of them has gone to another member" : null;
        }

        static string? EnumOf(FieldSchema field) => (field.Item ?? field).Manifest.Enum;
    }

    private static void PlanType(ContentTypeSchema previous, ContentTypeSchema type, ContentSchema code, SchemaHistory history, Dictionary<string, string> renames, List<SchemaStep> steps,
        MatchedReach matchedReach)
    {
        var key = type.Key;
        if (previous.Kind != type.Kind)
        {
            steps.Add(Unsupported(key, null, $"Change '{key}' from {previous.Manifest.Kind} to {type.Manifest.Kind} (add a new type and migrate the content instead)"));
            return;
        }
        foreach (var alias in previous.RenamedFrom.Except(type.RenamedFrom))
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = key, ConsumerSafe = false,
                Description = $"Stop accepting the type's earlier key '{alias}' in input ([RenamedFrom] removed; stored values are still read through the key history)",
                Actions = type.IsComponent ? RewriteEmbedding(code, key, null) : [],
            });
        }
        if (!previous.Retired && type.Retired)
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Retire, Type = key, ConsumerSafe = true, ExpandCompatible = true, Check = SchemaCheck.RetireType,
                Description = $"Retire type '{key}' (no new entries; it can be pruned once nothing live uses it){RetiredNeeds.OfRetiredType(code, type)}",
            });
        }
        else if (previous.Retired && !type.Retired)
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = key, ConsumerSafe = true,
                Description = $"Bring the retired type '{key}' back{RetiredNeeds.OfType(code, type)}",
            });
        }
        if (previous.IsTreePage != type.IsTreePage)
        {
            steps.Add(Unsupported(key, null, $"Change '{key}' {(type.IsTreePage ? "from a collection to tree pages" : "from tree pages to a collection")} " +
                "(its pages' placements would have to be created or dropped: add a new type and migrate the content instead)"));
        }
        else if (!(previous.Manifest.Route?.Tokens ?? []).SequenceEqual(type.Manifest.Route?.Tokens ?? []))
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Route, Type = key, ConsumerSafe = true,
                Description = $"Change the route pattern of '{key}' from {Tokens(previous)} to {Tokens(type)} (every route of the type is recomputed; the old paths redirect){RetiredNeeds.OfRoute(code, type)}",
                Actions = [new SchemaAction { Kind = SchemaActionKind.RerouteType, Type = key }],
            });
        }
        if (previous.Standalone != type.Standalone)
        {
            steps.Add(new SchemaStep { Kind = SchemaStepKind.AlterType, Type = key, Description = $"Make component type '{key}' {(type.Standalone ? "standalone" : "embedded only")}", ConsumerSafe = type.Standalone });
        }
        var titleRenamed = previous.TitleField is { } oldTitle && type.TitleField is { } newTitle && type.FindField(newTitle)?.RenamedFrom.Contains(oldTitle) == true;
        if (previous.TitleField != type.TitleField && !titleRenamed)
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = key, ConsumerSafe = true,
                Description = $"Use '{type.TitleField ?? "(none)"}' as the title of '{key}'",
                Actions = type.CanBeEntry ? [new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = key }] : [],
            });
        }
        else if (type.TitleField is null && type.CanBeEntry && !previous.DeclaredTitleFields.SequenceEqual(type.DeclaredTitleFields, StringComparer.Ordinal)
            && !previous.DeclaredTitleFields.Select(f => type.Fields.FirstOrDefault(n => n.Key == f || n.RenamedFrom.Contains(f))?.Key).SequenceEqual(type.DeclaredTitleFields, StringComparer.Ordinal))
        {
            // Without [Title] the title is the first text field with a value: other text fields mean other titles. A title is
            // derived, so a replica on the older manifest that still names entries the older way is harmless.
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = key, ConsumerSafe = true, ExpandCompatible = true,
                Description = type.DeclaredTitleFields.Count == 0
                    ? $"'{key}' has no text field to take its title from"
                    : $"Take the title of '{key}' from the first of {string.Join(", ", type.DeclaredTitleFields.Select(f => $"'{f}'"))} with a value",
                Actions = [new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = key }],
            });
        }
        PlanTreeRules(previous, type, steps);
        PlanSingleton(previous, type, steps);
        // Their rules change nothing stored: those are steps of their own, below.
        if (!Same(ShapesOf(previous), ShapesOf(type)))
        {
            var removed = (previous.Manifest.Computed ?? []).Where(c => !(type.Manifest.Computed ?? []).Any(n => n.Key == c.Key && n.Kind == c.Kind && n.Nullable == c.Nullable)).ToList();
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = key, ConsumerSafe = removed.Count == 0,
                Description = $"Change the computed values of '{key}' (published documents are projected again)",
                Actions = [new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = key }],
            });
        }

        steps.AddRange(ReusedAtOnce(previous, type).Select(r => Unsupported(key, r.Field, r.Description)));

        // Fields: matched by key, or by an earlier key the code names with [RenamedFrom].
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var added = new List<FieldSchema>();
        // The first rename that needs the documents holding the type's values projected again does it for every rename in the plan.
        var rebuildForRename = true;
        foreach (var field in type.Fields)
        {
            var old = previous.FindField(field.Key);
            if (old is null && type.EarlierField(field, previous) is { } renamed)
            {
                old = renamed;
                // Documents are projected again (once per type), so they hold the value under the current key: filters,
                // sorts and the field's index read that key (DocumentSql), and would miss documents published before.
                List<SchemaAction> actions = DropIndexes(key, renamed.Key, renamed);
                if (rebuildForRename)
                {
                    actions.AddRange(RebuildForRename(code, type));
                    rebuildForRename = false;
                }
                if (renamed.SortsByKey || field.SortsByKey)
                {
                    actions.Add(RefreshSortKeys(key));
                }
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Rename, Type = key, Field = field.Key, From = renamed.Key, RenamesField = true, ConsumerSafe = true, ExpandCompatible = true,
                    Description = $"Rename '{key}.{renamed.Key}' to '{field.Key}' (stored values are read through the rename, and documents are projected again under " +
                        $"the new key; '{renamed.Key}' is served as a deprecated alias while [RenamedFrom] stays)" + Reused(previous, type, field.Key, renamed),
                    Actions = [.. actions, .. EarlierOwner(previous, field.Key) is { } taken && taken != renamed ? Rewrite(code, type) : []],
                });
                if (CreateIndexes(key, field) is { Count: > 0 } created)
                {
                    steps.Add(IndexStep(key, field, created));
                }
            }
            if (old is null)
            {
                var note = field.Required && field.Manifest.Default is null
                    ? " (required: entries published before this change need a value before they can be published again)"
                    : "";
                List<SchemaAction> indexActions = CreateIndexes(key, field);
                if (field.SortsByKey)
                {
                    indexActions.Add(RefreshSortKeys(key));
                }
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AddField, Type = key, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                    Description = $"Add {field.Manifest.Kind} field '{key}.{field.Key}'{note}" + Reused(previous, type, field.Key, null),
                    Actions = [.. indexActions, .. EarlierOwner(previous, field.Key) is not null ? Rewrite(code, type) : []],
                });
                added.Add(field);
                continue;
            }
            matched.Add(old.Key);
            PlanField(previous, type, old, field, code, history, renames, steps, ref rebuildForRename, matchedReach);
            PlanFieldVisibility(type, previous, null, null, old, field, steps, GroupRenames(steps));
        }

        // Documents serve computed values as they are stored, so a renamed member of a computed enum is computed again.
        foreach (var computed in type.Computed)
        {
            if (previous.Computed.FirstOrDefault(c => c.Key == computed.Key) is { } old)
            {
                PlanEnumRenames(previous, type, old, computed, code, history, steps, ref rebuildForRename);
                PlanFieldVisibility(type, previous, null, null, old, computed, steps, GroupRenames(steps));
                if (PermissionChange(old, computed) is { } permission)
                {
                    steps.Add(new SchemaStep
                    {
                        Kind = SchemaStepKind.AlterField, Type = key, Field = computed.Key, ConsumerSafe = true,
                        Description = Change($"{key}.{computed.Key}", [permission], check: false),
                    });
                }
            }
        }

        var removedFields = previous.Fields.Where(f => !matched.Contains(f.Key) && type.FindField(f.Key) is null).ToList();
        foreach (var field in previous.Fields)
        {
            if (!matched.Contains(field.Key) && type.FindField(field.Key) is null)
            {
                List<SchemaAction> actions = type.CanBeEntry ? [new SchemaAction { Kind = SchemaActionKind.PruneField, Type = key, Field = field.Key }] : [];
                actions.AddRange(DropIndexes(key, field.Key, field));
                if (field.SortsByKey)
                {
                    actions.Add(RefreshSortKeys(key));
                }
                if (type.IsComponent)
                {
                    // Embedded instances in other entries hold the field too.
                    actions.AddRange(RewriteEmbedding(code, key, null));
                }
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Prune, Type = key, Field = field.Key, ConsumerSafe = false, Destructive = true, Check = SchemaCheck.PruneData,
                    Description = field.Retired
                        ? $"Prune the retired field '{key}.{field.Key}' (its values leave drafts and documents; versions keep their history)"
                        : LikelyRename(field, added, removedFields) is { } to
                            ? $"Remove field '{key}.{field.Key}' (if '{key}.{to.Key}' is this field renamed, add [RenamedFrom(\"{field.Key}\")] to it to keep the values; " +
                                "otherwise mark it [Retired] first to keep serving it until consumers move off it)"
                            : $"Remove field '{key}.{field.Key}' (mark it [Retired] first to keep serving it until consumers move off it, or [RenamedFrom] on its replacement)",
                    Actions = actions,
                });
            }
        }

        if (!previous.HasVariants && type.HasVariants && type.CanBeEntry)
        {
            // Entries stored without variants would be live in no locale: each gets a variant per locale.
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Localize, Type = key, ConsumerSafe = true,
                Description = $"Give the entries of '{key}' variants (its first localized field): a variant per locale holding the localized fields' values, published where the entry is",
                Actions = [new SchemaAction { Kind = SchemaActionKind.CreateVariants, Type = key }],
            });
        }
    }

    /// <summary>The field of the previous model that had a key earlier: stored values under it are that one's until something takes the key.</summary>
    private static FieldSchema? EarlierOwner(IFieldSet previous, string key) =>
        previous.FindField(key) is null ? previous.Fields.FirstOrDefault(f => f.EarlierKeys.Contains(key)) : null;

    /// <summary>What a step says when its field takes a key that was another's (<paramref name="renamed"/>: the field that is renamed to it, which may only take its own back).</summary>
    private static string Reused(IFieldSet previous, IFieldSet current, string key, FieldSchema? renamed)
    {
        if (EarlierOwner(previous, key) is not { } owner || owner == renamed)
        {
            return "";
        }
        return current.Fields.FirstOrDefault(f => current.EarlierField(f, previous) == owner) is { } now
            ? $" ('{key}' was an earlier key of '{now.Key}': values stored under it before this stay that field's, and drafts move to '{now.Key}')"
            : $" ('{key}' was an earlier key of '{owner.Key}', which is removed: values stored under it before this are dropped)";
    }

    /// <summary>
    /// The added fields that name another one the model still has with <c>[RenamedFrom]</c>, and that one's key: refused, since a field renamed and its key given
    /// to another one in one deploy is no different from a new field beside the old one, and nothing stored says which of the two a value is of.
    /// </summary>
    private static IEnumerable<(string Field, string Key, string Description)> ReusedAtOnce(IFieldSet previous, IFieldSet current) =>
        from field in current.Fields
        where current.EarlierField(field, previous) is null
        from key in field.RenamedFrom
        where previous.FindField(key) is not null
        let path = current is ObjectSchema obj ? obj.Name : ((ContentTypeSchema)current).Key
        select (field.Key, key, $"Rename '{path}.{key}' to '{field.Key}' and use the key '{key}' for another field in the same deploy: nothing stored says which of the two a value is of " +
            $"(deploy the rename first, and add the new '{key}' in a later deploy; or, if '{key}' is still the same field, take [RenamedFrom(\"{key}\")] off '{field.Key}')");

    /// <summary>
    /// Plain object types. Nothing filters on what is inside one, but the documents that hold it are what a fresh database
    /// would have (#210): a renamed field or enum member has them projected again, an earlier key no longer served has drafts
    /// rewritten too, a kind change is refused, a rule that stored values or front ends can break is a change of the field, and a field
    /// removed (and not renamed) is pruned, wherever the object is stored. Each is compared with the applied types whose values it takes
    /// over (<see cref="ContentSchema.EarlierObjects"/>), whatever their classes are called.
    /// </summary>
    private static void PlanObjects(ContentSchema? applied, ContentSchema code, SchemaHistory history, Dictionary<string, string> renames, List<SchemaStep> steps,
        MatchedReach matchedReach)
    {
        if (applied is null)
        {
            return;
        }
        var earlier = code.EarlierObjects(applied);
        var carried = code.EarlierObjects(applied, byName: false);
        foreach (var obj in code.Objects)
        {
            // The first rename that needs the documents holding the object projected again does it for every rename of it.
            var rebuild = true;
            var planned = new List<SchemaStep>();
            foreach (var previous in earlier[obj])
            {
                PlanObject(previous, obj, carried[obj].Contains(previous), code, renames, planned, ref rebuild, matchedReach);
            }
            // Classes that became one can each have the same change.
            steps.AddRange(planned.DistinctBy(s => s.Description));
            PlanFormerMembers(carried[obj], obj, code, history, steps);
        }
        PlanTakenMembers(code, history, steps);
        PlanMergedObjects(applied, code, history, earlier, steps);
    }

    /// <summary>
    /// Object types that become one: refused when two that may have a key (of a field, or of an enum's member) stored read it differently, now or before it changed hands,
    /// since nothing stored says which of them wrote it.
    /// </summary>
    private static void PlanMergedObjects(ContentSchema applied, ContentSchema code, SchemaHistory history, IReadOnlyDictionary<ObjectSchema, IReadOnlyList<ObjectSchema>> earlier, List<SchemaStep> steps)
    {
        foreach (var (obj, previous) in earlier.Where(e => e.Value.Count > 1))
        {
            var differ = previous.SelectMany(p => p.StoredKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Where(key =>
            {
                var known = previous.Where(p => p.StoredKeys.Contains(key)).ToList();
                return known.Any(p => Reads(p, key) != Reads(known[0], key) || !applied.History.TakenAlike(p, known[0], key));
            }).Select(key => $"the stored key '{key}'").ToList();
            var members = previous.Select(p => (Of: p, Taken: SchemaHistory.FoldMembers(p, obj, applied.History.Data.ObjectMembersTaken?.GetValueOrDefault(p.Name),
                applied.History.Data.Enums, history.Data.Enums, Next))).ToList();
            foreach (var field in obj.Fields)
            {
                var its = members.Where(m => obj.EarlierField(field, m.Of) is not null).Select(m => m.Taken.GetValueOrDefault(field.Key) ?? []).ToList();
                differ.AddRange(its.SelectMany(t => t.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                    .Where(key => its.Any(t => !SchemaHistory.MembersAlike(t.GetValueOrDefault(key) ?? [], its[0].GetValueOrDefault(key) ?? []))).Select(key => $"the member key '{key}' in '{field.Key}'"));
            }
            if (differ.Count > 0)
            {
                var names = string.Join(" and ", previous.Select(p => $"'{p.Name}'"));
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Unsupported, Object = obj.Name, ConsumerSafe = false, Supported = false,
                    Description = $"Make the object types {names} one, '{obj.Name}': {string.Join(", ", differ)} isn't the same in each of them (renamed, removed or used again in one), and nothing stored says which of them a value is of " +
                        $"(keep them apart, add new fields of type '{obj.Name}', migrate the content with a content migration, then retire the old fields)",
                });
            }

            // The fields of the one type that take what one of these stored under a key; none when it is dropped.
            string Reads(ObjectSchema of, string key) =>
                (of.FindField(key) ?? of.Fields.FirstOrDefault(f => f.ReadKeys.Contains(key))) is { } old ? string.Join(' ', obj.Fields.Where(f => obj.EarlierField(f, of) == old).Select(f => f.Key)) : "";
        }
    }

    /// <summary>The former members an object's enum fields read as a member from this plan on (<see cref="FormerMembers"/>), with the classes that may have them stored.</summary>
    private static void PlanFormerMembers(IReadOnlyList<ObjectSchema> earlier, ObjectSchema obj, ContentSchema code, SchemaHistory history, List<SchemaStep> steps)
    {
        foreach (var field in obj.Fields)
        {
            var olds = earlier.Select(p => (Of: p, Old: obj.EarlierField(field, p))).Where(p => p.Old is not null).ToList();
            foreach (var former in olds.SelectMany(p => FormerMembers(history, p.Of, obj, p.Old!, field).Select(m => (Member: m, p.Of, Old: p.Old!))).GroupBy(m => m.Member))
            {
                var (member, now) = former.Key;
                var safe = former.All(m => (m.Old.Item ?? m.Old).EnumValues.Contains(now));
                steps.Add(FormerMember($"{obj.Name}.{field.Key}", member, now, safe, "the documents that hold the object") with
                {
                    Object = obj.Name, Field = field.Key, StoredObjects = [.. former.Select(m => m.Of.Name)],
                    Actions = RebuildEmbedding(code, null, obj.Name),
                });
            }
        }
    }

    private static void PlanObject(ObjectSchema previous, ObjectSchema obj, bool carriesValues, ContentSchema code, Dictionary<string, string> renames, List<SchemaStep> steps, ref bool rebuild,
        MatchedReach matchedReach)
    {
        if (carriesValues)
        {
            steps.AddRange(ReusedAtOnce(previous, obj)
                .Select(r => new SchemaStep { Kind = SchemaStepKind.Unsupported, Object = obj.Name, Field = r.Field, Description = r.Description, ConsumerSafe = false, Supported = false }));
        }
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in obj.Fields)
        {
            if (obj.EarlierField(field, previous) is not { } old)
            {
                // Nothing to do for a new field (the fields that hold the object say it changed), unless something is stored under its key.
                if (EarlierOwner(previous, field.Key) is not null)
                {
                    steps.Add(new SchemaStep
                    {
                        Kind = SchemaStepKind.AddField, Object = obj.Name, Field = field.Key, ConsumerSafe = true,
                        Description = $"Add {field.Manifest.Kind} field '{obj.Name}.{field.Key}' to the object type" + Reused(previous, obj, field.Key, null),
                        Actions = RewriteEmbedding(code, null, obj.Name),
                    });
                }
                continue;
            }
            matched.Add(old.Key);
            PlanFieldVisibility(null, null, obj, previous, old, field, steps, GroupRenames(steps));
            if (old.Key != field.Key)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Rename, Object = obj.Name, Field = field.Key, From = old.Key, ConsumerSafe = true,
                    Description = $"Rename '{obj.Name}.{old.Key}' to '{field.Key}' in the object type (stored values are read through the rename, and the documents that " +
                        $"hold the object are projected again under the new key; '{old.Key}' is served as a deprecated alias while [RenamedFrom] stays)" + Reused(previous, obj, field.Key, old),
                    Actions = [.. Rebuild(ref rebuild), .. EarlierOwner(previous, field.Key) is { } taken && taken != old ? RewriteEmbedding(code, null, obj.Name) : []],
                });
            }
            var path = $"{obj.Name}.{field.Key}";
            PlanMatched(code, path, old, field, null, obj.Name, steps,
                matchedReach.Contains(previous, old, obj, field), code.PackageObjectNames.Contains(obj.Name), localizedAndMatchedAtOnce: false);
            if (KindChange(path, old, field) is { } kindChange)
            {
                if (!carriesValues)
                {
                    // Only the class's name is the same: the fields that held it are gone and those that hold it now start empty.
                    continue;
                }
                steps.Add(new SchemaStep { Kind = SchemaStepKind.Unsupported, Object = obj.Name, Field = field.Key, Description = kindChange, ConsumerSafe = false, Supported = false });
                continue;
            }
            foreach (var alias in old.RenamedFrom.Except(field.RenamedFrom))
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterField, Object = obj.Name, Field = field.Key, ConsumerSafe = false,
                    Description = $"Stop serving '{obj.Name}.{field.Key}' under its earlier key '{alias}' ([RenamedFrom] removed; stored values are read through the key history, " +
                        $"and drafts and documents that hold the object move to '{field.Key}')",
                    Actions = RewriteEmbedding(code, null, obj.Name),
                });
            }
            foreach (var (member, now) in RenamedMembers(old, field))
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Rename, Object = obj.Name, Field = field.Key, From = member, ConsumerSafe = false,
                    Description = $"Rename the member '{member}' of '{obj.Name}.{field.Key}' to '{now}' (stored values read as the new key, and the documents that hold the object " +
                        $"are projected again under it; front ends that compare with '{member}' must move)",
                    Actions = Rebuild(ref rebuild),
                });
            }
            if (!old.Required && field.Required)
            {
                steps.Add(Require(path, field) with { Object = obj.Name });
            }
            var changes = new List<string>();
            var (safe, check) = PlanRules(old, field, renames, changes);
            var (removes, adds) = PlanMembers(old, field, changes);
            safe &= !removes && !adds;
            check |= removes;
            var writable = old.Retired && !field.Retired;
            if (writable)
            {
                changes.Add("make it writable again");
                check = true;
            }
            // A change nothing can break on is only part of what the fields that hold the object say (their object type's fields changed),
            // except the target-language mark, which is a change of the field's own that stores nothing.
            var matchedLists = NewlyAcceptedComponents(old, field, renames) ? MatchedRootsOf(code, null, obj.Name) : [];
            if (!safe || check || TargetLanguageChange(old, field) || matchedLists.Count > 0)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterField, Object = obj.Name, Field = field.Key, ConsumerSafe = safe,
                    Check = check ? SchemaCheck.Values : matchedLists.Count > 0 ? SchemaCheck.MatchedList : SchemaCheck.None,
                    ChecksInside = writable, MatchedLists = matchedLists.Count > 0 ? matchedLists : NoMatchedLists,
                    Description = Change(path, changes, check),
                });
            }
        }

        // As for a type's fields (and the key history): a field reads one earlier field's values, so any other it names with
        // [RenamedFrom] loses its own.
        foreach (var field in previous.Fields.Where(f => !matched.Contains(f.Key) && obj.FindField(f.Key) is null))
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Prune, Object = obj.Name, Field = field.Key, ConsumerSafe = false, Destructive = true, Check = SchemaCheck.PruneData, StoredObjects = [previous.Name],
                Description = $"Remove field '{previous.Name}.{field.Key}' from the object type{(previous.Name == obj.Name ? "" : $", which is '{obj.Name}' now")} " +
                    "(its values leave drafts and documents wherever the object is stored; versions keep their history)",
                Actions = RewriteEmbedding(code, null, obj.Name),
            });
        }

        List<SchemaAction> Rebuild(ref bool rebuild)
        {
            var actions = rebuild ? RebuildEmbedding(code, null, obj.Name) : [];
            rebuild = false;
            return actions;
        }
    }

    /// <summary>
    /// The documents a rename in a type's values (a field's key, an enum member) is projected again in, so they hold the new
    /// key as a fresh database would (#191): the type's own when it can be an entry, and, for a component type, those of every
    /// entry type that embeds it, at any depth.
    /// </summary>
    private static List<SchemaAction> RebuildForRename(ContentSchema code, ContentTypeSchema type) =>
        [.. (type.CanBeEntry ? [type.Key] : Array.Empty<string>())
            .Concat(type.IsComponent ? RebuildEmbedding(code, type.Key, null).Select(a => a.Type!) : [])
            .Distinct(StringComparer.Ordinal)
            .Select(t => new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = t })];

    /// <summary>Rewrites the drafts, and projects the documents again, of a type and, for a component type, of every type that embeds it.</summary>
    private static List<SchemaAction> Rewrite(ContentSchema code, ContentTypeSchema type)
    {
        List<SchemaAction> actions = type.CanBeEntry
            ? [new SchemaAction { Kind = SchemaActionKind.RewriteDrafts, Type = type.Key }, new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = type.Key }]
            : [];
        if (type.IsComponent)
        {
            actions.AddRange(RewriteEmbedding(code, type.Key, null).Where(a => a.Type != type.Key || !type.CanBeEntry));
        }
        return actions;
    }

    /// <summary>Rewrites the drafts, and projects the documents again, of every type that stores a component type's or object type's values.</summary>
    private static List<SchemaAction> RewriteEmbedding(ContentSchema schema, string? component, string? obj) =>
        [.. schema.Types.Where(t => t.CanBeEntry && Embedded(schema, t).Any(set => set is ContentTypeSchema c ? c.Key == component : ((ObjectSchema)set).Name == obj))
            .SelectMany(t => new[] { new SchemaAction { Kind = SchemaActionKind.RewriteDrafts, Type = t.Key }, new SchemaAction { Kind = SchemaActionKind.RebuildDocuments, Type = t.Key } })];

    /// <summary>Projects the documents again of every type that stores a component type's or object type's values. Drafts are read through the key history.</summary>
    private static List<SchemaAction> RebuildEmbedding(ContentSchema schema, string? component, string? obj) =>
        [.. RewriteEmbedding(schema, component, obj).Where(a => a.Kind == SchemaActionKind.RebuildDocuments)];

    /// <summary>Every component type and plain object type an entry of a type (or a field on its own) can hold values of, at any depth: in component fields, in rich text, in objects, and in each other.</summary>
    internal static HashSet<IFieldSet> Embedded(ContentSchema schema, IFieldSet type)
    {
        var found = new HashSet<IFieldSet>();
        var next = new Stack<IFieldSet>([type]);
        while (next.TryPop(out var set))
        {
            foreach (var inner in set.Fields.SelectMany(f => f.Object is { } obj ? [obj] : f.Components.Select(schema.FindType).OfType<IFieldSet>()).Where(found.Add))
            {
                next.Push(inner);
            }
        }
        return found;
    }

    /// <summary>
    /// The SQL/JSON paths, per entry type, to every stored instance of a component type (its <c>fields</c> object) or a
    /// plain object type (the object), in the parts' stored values. Components nest in each other and in rich text, so one is
    /// found by its type wherever it is: <c>$.** ? (@."type" == "hero" || @."componentType" == "hero")."fields"</c> (a rich-text
    /// node names it in <c>componentType</c>), under the type's earlier keys too. A plain object has no type of its own: it
    /// is found by the fields that hold it, from the entry or a component, under each key their values may be stored under
    /// (<see cref="FieldSchema.VersionKeys"/>: versions are never rewritten when a field is renamed). A value of a <c>JsonElement</c> field that looks like
    /// a component counts as one.
    /// </summary>
    internal static List<(string Type, string Path)> InstancePaths(ContentSchema schema, string? component, string? obj)
    {
        var result = new List<(string, string)>();
        foreach (var type in schema.Types.Where(t => t.CanBeEntry))
        {
            var embedded = Embedded(schema, type).OfType<ContentTypeSchema>().OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
            if (embedded.FirstOrDefault(t => t.Key == component) is { } found)
            {
                result.Add((type.Key, Instances(found)));
            }
            if (obj is not null)
            {
                Objects(type, "$");
                foreach (var holder in embedded)
                {
                    Objects(holder, Instances(holder));
                }
            }

            // Plain objects don't hold themselves, so this ends.
            void Objects(IFieldSet set, string prefix)
            {
                foreach (var field in set.Fields)
                {
                    if (field.Object is not { } held)
                    {
                        continue;
                    }
                    foreach (var key in field.VersionKeys)
                    {
                        var at = $"{prefix}.\"{key}\"" + (field.Kind == FieldKind.Objects ? "[*].\"fields\"" : "");
                        if (held.Name == obj)
                        {
                            result.Add((type.Key, at));
                        }
                        Objects(held, at);
                    }
                }
            }
        }
        return result;

        string Instances(ContentTypeSchema of)
        {
            var keys = new[] { of.Key }.Concat(of.RenamedFrom).Concat(schema.History.Data.Types?.Where(p => p.Value == of.Key).Select(p => p.Key) ?? [])
                .Concat(schema.History.MovedTypeKeys(of.Key)).Distinct(StringComparer.Ordinal);
            return $"$.** ? ({string.Join(" || ", keys.SelectMany(k => new[] { $"@.\"type\" == \"{k}\"", $"@.\"componentType\" == \"{k}\"" }))}).\"fields\"";
        }
    }

    private static void PlanTreeRules(ContentTypeSchema previous, ContentTypeSchema type, List<SchemaStep> steps)
    {
        var before = previous.Manifest;
        var after = type.Manifest;
        if (!Same(before.ChildTypes, after.ChildTypes) || !Same(before.ParentTypes, after.ParentTypes) || before.Leaf != after.Leaf)
        {
            var tightened = (!before.Leaf && after.Leaf) ||
                (after.ChildTypes is { } children && (before.ChildTypes is null || before.ChildTypes.Except(children).Any())) ||
                (after.ParentTypes is { } parents && (before.ParentTypes is null || before.ParentTypes.Except(parents).Any()));
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = type.Key, ConsumerSafe = true, Check = tightened ? SchemaCheck.TreeRules : SchemaCheck.None,
                Description = $"Change the tree rules of '{type.Key}'" + (tightened ? " (placed pages that break them stay until they are moved)" : ""),
            });
        }
        if (!Same(before.AllowedSites, after.AllowedSites))
        {
            var tighter = after.AllowedSites is { } allowed && (before.AllowedSites is null || before.AllowedSites.Except(allowed).Any());
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = type.Key, ConsumerSafe = true, Check = tighter ? SchemaCheck.AllowedSites : SchemaCheck.None,
                Description = $"Allow '{type.Key}' in {(after.AllowedSites is null ? "every site" : string.Join(", ", after.AllowedSites))}" +
                    (tighter ? " (entries in other sites stay, but no new ones are created there)" : ""),
            });
        }
    }

    private static void PlanSingleton(ContentTypeSchema previous, ContentTypeSchema type, List<SchemaStep> steps)
    {
        if (previous.IsSingleton == type.IsSingleton && previous.SingletonKey == type.SingletonKey)
        {
            return;
        }
        if (type.IsSingleton)
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterType, Type = type.Key, ConsumerSafe = true, Check = SchemaCheck.Singleton,
                Description = type.SingletonKey is { } keyField
                    ? $"Make '{type.Key}' a singleton per site and '{keyField}' (refused while a site has two with one key){RetiredNeeds.OfSingleton(type)}"
                    : $"Make '{type.Key}' a singleton (refused while a site has more than one)",
                Actions = [new SchemaAction { Kind = SchemaActionKind.SetSingletonKeys, Type = type.Key }],
            });
            return;
        }
        steps.Add(new SchemaStep
        {
            Kind = SchemaStepKind.AlterType, Type = type.Key, ConsumerSafe = false,
            Description = $"Stop making '{type.Key}' a singleton (entries.singleton no longer finds it)",
            Actions = [new SchemaAction { Kind = SchemaActionKind.ClearSingletonKeys, Type = type.Key }],
        });
    }

    private static SchemaStep IndexStep(string type, FieldSchema field, IReadOnlyList<SchemaAction> actions)
    {
        // A step that drops an index leaves older hosts without what they read: refreshing sort keys isn't a drop.
        var drops = actions.Any(a => a.Kind == SchemaActionKind.DropIndex);
        var safe = !drops;
        var changed = actions.Where(a => a.Kind == (drops ? SchemaActionKind.DropIndex : SchemaActionKind.CreateIndex)).ToList();
        var indexes = string.Join(", ", changed.Select(a => a.Index));
        // A text field is filtered by its value's index and sorted by its key's; any other kind has one index for both.
        var filters = field.Kind != FieldKind.Text || changed.Any(a => !a.SortKeyIndex);
        var sorts = field.Kind != FieldKind.Text || changed.Any(a => a.SortKeyIndex);
        return new()
        {
            Kind = SchemaStepKind.Index, Type = type, Field = field.Key, ConsumerSafe = safe, ExpandCompatible = safe,
            Description = safe
                ? $"Index '{type}.{field.Key}' for {(filters && sorts ? "filtering and sorting" : filters ? "filtering" : "sorting")} ({indexes})"
                : $"Drop the index of '{type}.{field.Key}' (queries that {(filters && sorts ? "filter or sort" : filters ? "filter" : "sort")} on it stop being supported)",
            Actions = actions,
        };
    }

    /// <summary>
    /// A field's visibility changed (<c>[Visibility]</c> on a field, M20-B): no storage changes, but what the search
    /// indexes hold does, and cached responses show a different shape. A field with a visibility and everything below it is
    /// never indexed, so when any searchable field at or below it — in the old or the new schema — is affected, every entry
    /// type that can hold it has its search documents (published and drafts) and vector chunks dropped and built again.
    /// A field that gains (or narrows) a visibility is left out for some readers, which a front end must handle (not
    /// consumer-safe); widening lets more readers read its values, so it is destructive like a type's minimum (it needs
    /// <c>allowDestructive</c>). Either way the affected types' cached responses are purged (<see cref="SchemaActionKind.PurgeType"/>).
    /// </summary>
    private static void PlanFieldVisibility(ContentTypeSchema? owner, ContentTypeSchema? previousOwner, ObjectSchema? obj, ObjectSchema? previousObj,
        FieldSchema old, FieldSchema field, List<SchemaStep> steps, IReadOnlyDictionary<string, string> groupRenames)
    {
        var was = old.DeclaredVisibility?.Rename(groupRenames);
        var now = field.DeclaredVisibility;
        if (was == now)
        {
            return;
        }
        var path = obj is not null ? $"{obj.Name}.{field.Key}" : $"{owner!.Key}.{field.Key}";
        var widens = Widens(was, now);
        var narrows = now is not null && (was is null || now.Names.Contains(FieldSchema.NobodyName) || was.Widens(now));
        var holders = FieldHolders(owner, previousOwner, obj, previousObj, old, field);
        var searchable = holders.Count > 0 && (HasSearchableAtOrBelow(old) || HasSearchableAtOrBelow(field));
        var actions = new List<SchemaAction>();
        if (searchable)
        {
            actions.AddRange(holders.Select(t => new SchemaAction { Kind = SchemaActionKind.DropSearchDocuments, Type = t }));
        }
        foreach (var holder in holders)
        {
            actions.Add(new SchemaAction { Kind = SchemaActionKind.PurgeType, Type = holder });
        }
        if (actions.Count == 0 && owner is { CanBeEntry: true })
        {
            actions.Add(new SchemaAction { Kind = SchemaActionKind.PurgeType, Type = owner.Key });
        }
        steps.Add(new SchemaStep
        {
            Kind = SchemaStepKind.AlterField, Type = owner?.Key, Object = obj?.Name, Field = field.Key, ConsumerSafe = !narrows, Destructive = widens,
            Description = $"Change who reads '{path}' on the Query API from {DescribeReaders(was)} to {DescribeReaders(now)}" +
                (widens ? " (more readers may read its values: confirm it with allowDestructive)" : narrows ? " (other readers get its entries without it)" : "") +
                (searchable ? $"; the search documents and vector chunks of {string.Join(", ", holders)} are dropped and built again (a field with a visibility is never indexed)" : ""),
            Actions = actions,
        });
    }

    /// <summary>The entry types whose values can hold a field of <paramref name="owner"/> (or <paramref name="obj"/>), in the old or the new schema.</summary>
    private static HashSet<string> FieldHolders(ContentTypeSchema? owner, ContentTypeSchema? previousOwner, ObjectSchema? obj, ObjectSchema? previousObj,
        FieldSchema old, FieldSchema field)
    {
        var holders = new HashSet<string>(StringComparer.Ordinal);
        if (owner is { CanBeEntry: true })
        {
            holders.Add(owner.Key);
        }
        if (previousOwner is { CanBeEntry: true })
        {
            holders.Add(previousOwner.Key);
        }
        foreach (var schema in new[] { owner?.Schema, previousOwner?.Schema, old.Schema, field.Schema }.OfType<ContentSchema>().Distinct())
        {
            foreach (var entry in schema.Types.Where(t => t.CanBeEntry))
            {
                if (Embedded(schema, entry).Any(set =>
                    (set is ContentTypeSchema component && (component == owner || component == previousOwner))
                    || (set is ObjectSchema objectSchema && (objectSchema == obj || objectSchema == previousObj))))
                {
                    holders.Add(entry.Key);
                }
            }
        }
        return holders;
    }

    /// <summary>Whether <paramref name="field"/> or any field inside the components or plain objects it holds is <c>[Searchable]</c>.</summary>
    private static bool HasSearchableAtOrBelow(FieldSchema field)
    {
        var seen = new HashSet<IFieldSet>();
        return Check(field);

        bool Check(FieldSchema current)
        {
            if (current.Manifest.Searchable is not null)
            {
                return true;
            }
            if (current.Kind is FieldKind.Object or FieldKind.Objects && current.Object is { } obj)
            {
                return seen.Add(obj) && obj.Fields.Any(Check);
            }
            if (current.Kind is FieldKind.Component or FieldKind.Components or FieldKind.RichText)
            {
                foreach (var key in current.Components)
                {
                    if (current.Schema?.FindType(key) is { IsComponent: true } component && seen.Add(component) && component.Fields.Any(Check))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }

    private static string DescribeReaders(Content.VisibilityRule? rule) =>
        rule is null ? "every reader" : rule.Names.Contains(FieldSchema.NobodyName) ? "no reader (authoring only)" : rule.Describe();

    /// <summary>Whether a reader one rule of a field left out gets it by another (nobody admits no one; no rule admits everyone).</summary>
    private static bool Widens(Content.VisibilityRule? was, Content.VisibilityRule? now) =>
        was is not null && (now is null || (!now.Names.Contains(FieldSchema.NobodyName) && (was.Names.Contains(FieldSchema.NobodyName) || now.Widens(was))));

    private static void PlanField(ContentTypeSchema previous, ContentTypeSchema owner, FieldSchema old, FieldSchema field, ContentSchema code, SchemaHistory history, Dictionary<string, string> renames, List<SchemaStep> steps, ref bool rebuild,
        MatchedReach matchedReach)
    {
        var type = owner.Key;
        var path = $"{type}.{field.Key}";
        var localizedAndMatchedAtOnce = !old.Manifest.Localized && field.Manifest.Localized && !old.Manifest.Matched && field.Manifest.Matched;
        PlanMatched(code, path, old, field, type, null, steps,
            matchedReach.Contains(previous, old, owner, field), code.PackageTypes.Contains(owner.Key), localizedAndMatchedAtOnce);
        if (KindChange(path, old, field) is { } kindChange)
        {
            steps.Add(Unsupported(type, field.Key, kindChange));
            return;
        }
        if (old.Manifest.Localized != field.Manifest.Localized)
        {
            if (field.Localized)
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.Localize, Type = type, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                    Description = $"Localize '{path}' (each variant reads the invariant value until it sets its own)",
                });
            }
            else
            {
                steps.Add(Unsupported(type, field.Key,
                    $"Make '{path}' invariant (choosing which locale's value wins needs a content migration: add an invariant field, migrate into it, then retire this one)"));
                return;
            }
        }
        foreach (var alias in old.RenamedFrom.Except(field.RenamedFrom))
        {
            // The contract step: stored values stay readable through the key history; drafts and documents are
            // rewritten under the current key, and the deprecated alias is no longer served.
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterField, Type = type, Field = field.Key, ConsumerSafe = false,
                Description = $"Stop serving '{path}' under its earlier key '{alias}' ([RenamedFrom] removed; stored values are read through the key history, and drafts and documents move to '{field.Key}')",
                Actions = Rewrite(code, owner),
            });
        }
        if (!old.Retired && field.Retired)
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Retire, Type = type, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                Description = $"Retire '{path}' (read-only and still served, marked deprecated, until it is pruned){RetiredNeeds.OfField(code, owner, field)}",
            });
        }
        else if (old.Retired && !field.Retired)
        {
            // What the field, and every field in it, allows counts again: rules that changed while it was retired listed nothing.
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterField, Type = type, Field = field.Key, ConsumerSafe = true, Check = SchemaCheck.Values, ChecksInside = true,
                Description = $"Make the retired '{path}' writable again",
            });
        }
        if (!old.Required && field.Required)
        {
            steps.Add(Require(path, field) with { Type = type });
        }
        if (old.Key == field.Key)
        {
            var indexActions = IndexChanges(type, old, field);
            if (old.SortsByKey != field.SortsByKey)
            {
                indexActions.Add(RefreshSortKeys(type));
            }
            if (indexActions.Count > 0)
            {
                steps.Add(IndexStep(type, field, indexActions));
            }
        }

        var changes = new List<string>();
        var (safe, check) = PlanRules(old, field, renames, changes);
        PlanEnum(previous, owner, old, field, code, history, steps, changes, ref safe, ref check, ref rebuild);
        if (old.Object?.Name != field.Object?.Name ||
            (old.Object is not null && field.Object is not null && !SameShape(old.Object, field.Object)))
        {
            changes.Add($"change the fields of its object type {field.Object?.Name}");
            safe &= old.Object is not null && field.Object is not null &&
                old.Object.Fields.All(f => field.Object.FindField(f.Key) is not null || field.Object.Fields.Any(n => n.RenamedFrom.Contains(f.Key)));
        }
        var matchedLists = NewlyAcceptedComponents(old, field, renames) ? MatchedRootsForField(code, owner, field) : [];
        if (changes.Count > 0)
        {
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.AlterField, Type = type, Field = field.Key, ConsumerSafe = safe,
                Check = check ? SchemaCheck.Values : matchedLists.Count > 0 ? SchemaCheck.MatchedList : SchemaCheck.None,
                MatchedLists = matchedLists.Count > 0 ? matchedLists : NoMatchedLists,
                Description = Change(path, changes, check),
            });
        }
    }

    /// <summary>
    /// The fields reached in a matched item in both models, through one paired walk from matched lists that exist in both
    /// models. It follows only fields paired through <see cref="IFieldSet.EarlierField"/> and component types paired
    /// through <see cref="ContentSchema.EarlierType"/>, and stops where either side's context leaves
    /// <see cref="MatchedContext.MatchedItem"/>. Recursive types end at a seen pair.
    /// </summary>
    private sealed class MatchedReach
    {
        private readonly HashSet<(string Old, string New)> _fields;

        private MatchedReach(HashSet<(string Old, string New)> fields) => _fields = fields;

        public bool Contains(ContentTypeSchema previous, FieldSchema old, ContentTypeSchema owner, FieldSchema field) =>
            _fields.Contains((FieldId(previous, old), FieldId(owner, field)));

        public bool Contains(ObjectSchema previous, FieldSchema old, ObjectSchema obj, FieldSchema field) =>
            _fields.Contains((FieldId(previous, old), FieldId(obj, field)));

        private static string FieldId(ContentTypeSchema type, FieldSchema field) => $"t:{type.Key}:{field.Key}";

        private static string FieldId(ObjectSchema obj, FieldSchema field) => $"o:{obj.Name}:{field.Key}";

        private static string FieldIdOf(IFieldSet set, FieldSchema field) => set switch
        {
            ContentTypeSchema type => FieldId(type, field),
            ObjectSchema obj => FieldId(obj, field),
            _ => throw new InvalidOperationException("A field set is a content type or a plain object."),
        };

        public static MatchedReach Of(ContentSchema? applied, ContentSchema code)
        {
            var fields = new HashSet<(string Old, string New)>();
            if (applied is null)
            {
                return new MatchedReach(fields);
            }
            var newTypes = code.Types.ToDictionary(t => t.Key, StringComparer.Ordinal);
            var seenTypes = new HashSet<(string Old, string New)>();
            var seenObjects = new HashSet<(string Old, string New)>();
            var typePairs = new Queue<(ContentTypeSchema Old, ContentTypeSchema New)>();
            var objectPairs = new Queue<(ObjectSchema Old, ObjectSchema New)>();

            void EnqueueType(ContentTypeSchema oldType, ContentTypeSchema newType)
            {
                if (seenTypes.Add((oldType.Key, newType.Key)))
                {
                    typePairs.Enqueue((oldType, newType));
                }
            }

            void EnqueueObject(ObjectSchema oldObj, ObjectSchema newObj)
            {
                if (seenObjects.Add((oldObj.Name, newObj.Name)))
                {
                    objectPairs.Enqueue((oldObj, newObj));
                }
            }

            void Descend(FieldSchema oldField, FieldSchema newField)
            {
                if (oldField.Kind is FieldKind.Component or FieldKind.Components &&
                    newField.Kind is FieldKind.Component or FieldKind.Components)
                {
                    foreach (var key in newField.Components)
                    {
                        if (!newTypes.TryGetValue(key, out var newType) || code.EarlierType(newType, applied) is not { } oldType ||
                            !oldField.Components.Contains(oldType.Key))
                        {
                            continue;
                        }
                        EnqueueType(oldType, newType);
                    }
                }
                else if (oldField.Kind is FieldKind.Object or FieldKind.Objects &&
                    newField.Kind is FieldKind.Object or FieldKind.Objects &&
                    oldField.Object is { } oldObj && newField.Object is { } newObj)
                {
                    EnqueueObject(oldObj, newObj);
                }
            }

            void WalkPair(IFieldSet oldSet, IFieldSet newSet)
            {
                foreach (var newField in newSet.Fields)
                {
                    if (newSet.EarlierField(newField, oldSet) is not { } oldField)
                    {
                        continue;
                    }
                    fields.Add((FieldIdOf(oldSet, oldField), FieldIdOf(newSet, newField)));
                    var oldChild = oldField.ChildContext(MatchedContext.MatchedItem);
                    var newChild = newField.ChildContext(MatchedContext.MatchedItem);
                    if (oldChild == MatchedContext.MatchedItem && newChild == MatchedContext.MatchedItem)
                    {
                        Descend(oldField, newField);
                    }
                }
            }

            // The roots: matched lists paired through EarlierField and EarlierType.
            foreach (var newType in code.Types)
            {
                if (code.EarlierType(newType, applied) is not { } oldType)
                {
                    continue;
                }
                foreach (var newField in newType.Fields)
                {
                    if (!newField.IsMatchedList(MatchedContext.Entry) ||
                        newType.EarlierField(newField, oldType) is not { } oldField ||
                        !oldField.IsMatchedList(MatchedContext.Entry))
                    {
                        continue;
                    }
                    if (oldField.ChildContext(MatchedContext.Entry) == MatchedContext.MatchedItem &&
                        newField.ChildContext(MatchedContext.Entry) == MatchedContext.MatchedItem)
                    {
                        Descend(oldField, newField);
                    }
                }
            }
            while (typePairs.Count > 0 || objectPairs.Count > 0)
            {
                while (typePairs.Count > 0)
                {
                    var (oldType, newType) = typePairs.Dequeue();
                    WalkPair(oldType, newType);
                }
                while (objectPairs.Count > 0)
                {
                    var (oldObj, newObj) = objectPairs.Dequeue();
                    WalkPair(oldObj, newObj);
                }
            }
            return new MatchedReach(fields);
        }
    }

    /// <summary>
    /// Whether an existing field newly accepts component types, which may carry <c>[Invariant]</c> fields that stored
    /// items already hold (a type that left the list and came back, or was removed and added again).
    /// </summary>
    private static readonly IReadOnlyList<(string Type, string Field)> NoMatchedLists = Array.Empty<(string Type, string Field)>();

    private static bool NewlyAcceptedComponents(FieldSchema old, FieldSchema field, Dictionary<string, string> renames)
    {
        if (field.Components.Count == 0)
        {
            return false;
        }
        var oldComponents = old.Components.Select(t => renames.GetValueOrDefault(t, t)).ToHashSet(StringComparer.Ordinal);
        return field.Components.Any(c => !oldComponents.Contains(c));
    }

    /// <summary>
    /// The top-level matched lists (entry type and field) a field is one of, or is reached from: the field itself when it
    /// is a matched list of a type that can be an entry, else every entry type's matched lists that embed its owner.
    /// </summary>
    private static List<(string Type, string Field)> MatchedRootsForField(ContentSchema code, ContentTypeSchema owner, FieldSchema field)
    {
        if (owner.CanBeEntry && field.IsMatchedList(MatchedContext.Entry))
        {
            return [(owner.Key, field.Key)];
        }
        return MatchedRootsOf(code, owner.Key, null);
    }

    /// <summary>
    /// Every entry type's top-level matched list that can hold the component type or plain object type (again, at any
    /// depth inside it).
    /// </summary>
    private static List<(string Type, string Field)> MatchedRootsOf(ContentSchema code, string? component, string? obj)
    {
        var roots = new List<(string Type, string Field)>();
        foreach (var type in code.Types.Where(t => t.CanBeEntry && t.HasMatchedList))
        {
            foreach (var field in type.Fields)
            {
                if (field.IsMatchedList(MatchedContext.Entry) && Reaches(code, field, component, obj))
                {
                    roots.Add((type.Key, field.Key));
                }
            }
        }
        return roots;
    }

    /// <summary>Whether a field's value can hold the component type or plain object type, at any depth.</summary>
    private static bool Reaches(ContentSchema code, FieldSchema root, string? component, string? obj)
    {
        var seenTypes = new HashSet<string>(StringComparer.Ordinal);
        var seenObjects = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<IFieldSet>();
        if (VisitField(root))
        {
            return true;
        }
        while (open.TryPop(out var set))
        {
            foreach (var field in set.Fields)
            {
                if (VisitField(field))
                {
                    return true;
                }
            }
        }
        return false;

        bool VisitField(FieldSchema field)
        {
            if (field.Object is { } objectSchema)
            {
                if (objectSchema.Name == obj)
                {
                    return true;
                }
                if (seenObjects.Add(objectSchema.Name))
                {
                    open.Push(objectSchema);
                }
            }
            foreach (var key in field.Components)
            {
                if (key == component)
                {
                    return true;
                }
                if (code.FindType(key) is { } type && seenTypes.Add(type.Key))
                {
                    open.Push(type);
                }
            }
            return false;
        }
    }

    /// <summary>
    /// The way out of a matched-list check: ask the plan with the new model before deploying, align each named entry
    /// with entries.alignList, publish, then apply the plan. A package's hint also offers its earlier version.
    /// </summary>
    private static string AlignHint(bool fromPackage) =>
        "Ask the plan with the new model before deploying (dotnet Site.dll schema check, or schema.plan on a host running it): it names the entries whose languages differ. " +
        "Align each entry's languages with entries.alignList (choosing the language whose items and order to keep) where the plan says they differ: first in the shared drafts, and once those are published in each changeset it names (with 'changeset'). " +
        "A language that can't publish because a new item lacks a required text needs the text, or the item removed from every language. Then apply the plan again" +
        (fromPackage ? ", or go back to the package's earlier version." : ".");

    /// <summary>
    /// Turning <c>[Matched]</c> or an item field's <c>[Invariant]</c> off is a safe contract change: stored lists and
    /// values stay as they are, and each language becomes independent. Turning <c>[Matched]</c> on is a checked step
    /// (<see cref="SchemaCheck.MatchedList"/>): refused while any entry's languages have different items, order or
    /// invariant values, until <c>entries.alignList</c> brings them in line. Turning an item field's <c>[Invariant]</c>
    /// on is checked the same way when an applied matched list also held the field (directly or through nested lists).
    /// Becoming localized and matched in one deploy stays unsupported.
    /// </summary>
    private static void PlanMatched(ContentSchema code, string path, FieldSchema old, FieldSchema field, string? type, string? obj, List<SchemaStep> steps,
        bool matchedInBoth, bool fromPackage, bool localizedAndMatchedAtOnce)
    {
        if (old.Manifest.Matched != field.Manifest.Matched)
        {
            if (field.Manifest.Matched)
            {
                if (localizedAndMatchedAtOnce)
                {
                    var description = $"Turn on [Matched] for '{path}': the field becomes localized and matched in one deploy, which isn't possible in one step yet (leave the field invariant, or put [Matched] on a new field and move the content there)";
                    var hint = fromPackage
                        ? "Go back to the package's earlier version (leaving the field invariant), or put [Matched] on a new site field and move the content there: the field can't become localized and matched in one step yet."
                        : "Leave the field invariant, or put [Matched] on a new field and move the content there: the field can't become localized and matched in one step yet.";
                    steps.Add(new SchemaStep
                    {
                        Kind = SchemaStepKind.Unsupported, Type = type, Object = obj, Field = field.Key, ConsumerSafe = false, Supported = false,
                        Description = description,
                        UnsupportedHint = hint,
                    });
                }
                else
                {
                    steps.Add(new SchemaStep
                    {
                        Kind = SchemaStepKind.AlterField, Type = type, Object = obj, Field = field.Key, ConsumerSafe = false,
                        Check = SchemaCheck.MatchedList,
                        MatchedLists = type is not null ? MatchedRootsForField(code, code.FindType(type)!, field) : MatchedRootsOf(code, null, obj),
                        Description = $"Turn on [Matched] for '{path}': existing entries must have the same items, in the same order, with the same invariant values in every language (entries.alignList brings them in line)",
                        UnsupportedHint = AlignHint(fromPackage),
                    });
                }
            }
            else
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterField, Type = type, Object = obj, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                    Description = $"Stop keeping the items of '{path}' matched across languages (each language's list is independent from now on; stored lists stay as they are)",
                });
            }
        }
        if (old.Manifest.MatchedInvariant != field.Manifest.MatchedInvariant)
        {
            if (field.Manifest.MatchedInvariant)
            {
                if (matchedInBoth)
                {
                    var roots = obj is not null ? MatchedRootsOf(code, null, obj)
                        : type is not null ? MatchedRootsOf(code, type, null) : [];
                    steps.Add(new SchemaStep
                    {
                        Kind = SchemaStepKind.AlterField, Type = type, Object = obj, Field = field.Key, ConsumerSafe = false,
                        Check = SchemaCheck.MatchedList,
                        MatchedLists = roots.Count > 0 ? roots : NoMatchedLists,
                        Description = $"Make '{path}' the same in every language of its matched list ([Invariant]): existing languages must hold the same value; entries.alignList brings them in line",
                        UnsupportedHint = AlignHint(fromPackage),
                    });
                }
                else
                {
                    steps.Add(new SchemaStep
                    {
                        Kind = SchemaStepKind.AlterField, Type = type, Object = obj, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                        Description = $"Make '{path}' the same in every language of its matched list ([Invariant]): no matched list in both models holds it, so stored values stay as they are",
                    });
                }
            }
            else
            {
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterField, Type = type, Object = obj, Field = field.Key, ConsumerSafe = true, ExpandCompatible = true,
                    Description = $"Stop keeping '{path}' the same in every language of its matched list ([Invariant] removed; each language's value is its own from now on, and stored values stay as they are)",
                });
            }
        }
    }

    /// <summary>A field's kind change (or its format's, or its list items'), which no plan applies: the same in a type and in a plain object. Null when it has none.</summary>
    private static string? KindChange(string path, FieldSchema old, FieldSchema field) =>
        old.SameKind(field)
            ? null
            : $"Change '{path}' from {Describe(old)} to {Describe(field)} (add a new field, migrate the content with a content migration, then retire this one)";

    /// <summary>The step of a field that becomes required, without what it is a field of.</summary>
    private static SchemaStep Require(string path, FieldSchema field) => new()
    {
        Kind = SchemaStepKind.Require, Field = field.Key, ConsumerSafe = false, Check = SchemaCheck.Required,
        Description = $"Make '{path}' required (publishing validates it from then on; published entries without a value" +
            (field is { Retired: false, Kind: FieldKind.Ref or FieldKind.Refs or FieldKind.Asset or FieldKind.Link }
                ? ", or whose reference points to an entry that isn't live or that fewer readers may read, keep it until they are published again; what published entries point to in it can't be unpublished or deleted from then on)"
                : " keep it until they are published again)"),
    };

    /// <summary>
    /// The changes of a field's own rules, apart from its enum's members, the same in a type and in a plain object: whether front ends built
    /// against the previous manifest are safe, and whether published values can break the new ones.
    /// </summary>
    private static (bool Safe, bool Check) PlanRules(FieldSchema old, FieldSchema field, Dictionary<string, string> renames, List<string> changes)
    {
        var safe = true;
        var check = false;
        if (old.Required && !field.Required)
        {
            changes.Add("make it optional");
        }
        if (old.Nullable != field.Nullable && old.Required == field.Required)
        {
            // A field that becomes required (or optional) changes its nullability with it; that is the require step.
            changes.Add(field.Nullable ? "allow null" : "disallow null");
            safe = false;
        }
        if (!JsonNode.DeepEquals(old.Manifest.Default, field.Manifest.Default))
        {
            changes.Add("change its default");
        }
        if (old.Constraints != field.Constraints)
        {
            changes.Add("change its constraints");
            check |= Tightens(old.Constraints, field.Constraints);
        }
        if ((old.TextFormat ?? old.Item?.TextFormat) != (field.TextFormat ?? field.Item?.TextFormat))
        {
            // [Format] is checked when a publish is validated: a new one can refuse values the old rules took.
            var format = field.TextFormat ?? field.Item?.TextFormat;
            changes.Add(format is null ? "drop its format" : $"check its format ({format})");
            check |= format is not null;
        }
        // Targets and component types renamed in this plan are the same types under their new keys.
        var oldTargets = old.Targets.Select(t => renames.GetValueOrDefault(t, t)).ToList();
        var oldComponents = old.Components.Select(t => renames.GetValueOrDefault(t, t)).ToList();
        if (!oldTargets.SequenceEqual(field.Targets) || !oldComponents.SequenceEqual(field.Components))
        {
            // Accepting more types is safe for storage, but a front end's types don't know the new ones yet.
            var removed = oldTargets.Except(field.Targets).Concat(oldComponents.Except(field.Components)).ToList();
            changes.Add(removed.Count > 0 ? $"stop accepting {string.Join(", ", removed)}" : "accept more types");
            safe = false;
            check |= removed.Count > 0;
        }
        if (!Same(old.Manifest.Allow?.Nodes, field.Manifest.Allow?.Nodes) || !Same(old.Manifest.Allow?.Marks, field.Manifest.Allow?.Marks))
        {
            var tighter = field.Manifest.Allow is { } allow && (old.Manifest.Allow is not { } was || was.Nodes.Except(allow.Nodes).Any() || was.Marks.Except(allow.Marks).Any());
            changes.Add(tighter ? "allow fewer rich-text nodes or marks" : "allow more rich-text nodes or marks");
            check |= tighter;
        }
        if (PermissionChange(old, field) is { } permission)
        {
            changes.Add(permission);
        }
        if (TargetLanguageChange(old, field))
        {
            changes.Add(field.Manifest.RequiresTargetLanguage ? "add [RequiresTargetLanguage]" : "remove [RequiresTargetLanguage]");
        }
        return (safe, check);
    }

    private static bool TargetLanguageChange(FieldSchema old, FieldSchema field) =>
        old.Manifest.RequiresTargetLanguage != field.Manifest.RequiresTargetLanguage;

    private static string? PermissionChange(FieldSchema old, FieldSchema field) =>
        old.Manifest.RequiresPermission == field.Manifest.RequiresPermission ? null
        : field.Manifest.RequiresPermission is { } permission ? $"require the permission {permission}" : "require no permission";

    /// <summary>A type's computed values without their rules or editor metadata: what its documents hold.</summary>
    private static List<ManifestComputed> ShapesOf(ContentTypeSchema type) =>
        [.. (type.Manifest.Computed ?? []).Select(c => c with
        {
            RequiresPermission = null, PersonalData = false, Visibility = null,
            Label = null, Description = null, Group = null, Order = null, Hidden = false,
        })];

    private static string Change(string path, List<string> changes, bool check) =>
        $"Change '{path}': {string.Join(", ", changes)}" + (check ? " (published values that break the new rules stay until they are published again)" : "");

    /// <summary>Enum members: a renamed member is a rename; a removed one is breaking and checked; an added one is breaking for exhaustive consumers.</summary>
    private static void PlanEnum(ContentTypeSchema previous, ContentTypeSchema type, FieldSchema old, FieldSchema field, ContentSchema code, SchemaHistory history, List<SchemaStep> steps, List<string> changes, ref bool safe, ref bool check,
        ref bool rebuild)
    {
        var before = old.Item ?? old;
        var after = field.Item ?? field;
        PlanEnumRenames(previous, type, old, field, code, history, steps, ref rebuild);
        if (before.Kind != FieldKind.Enum || after.Kind != FieldKind.Enum || before.EnumValues.SequenceEqual(after.EnumValues))
        {
            return;
        }
        var (removes, adds) = PlanMembers(old, field, changes);
        safe &= !removes && !adds;
        check |= removes;
        if (!removes && !adds)
        {
            changes.Add("reorder its members");
        }
    }

    /// <summary>The enum members removed and added (and not renamed) between two versions of a field, or of a list's items, as changes of the field: the same in a type and in a plain object.</summary>
    private static (bool Removes, bool Adds) PlanMembers(FieldSchema old, FieldSchema field, List<string> changes)
    {
        var before = old.Item ?? old;
        var after = field.Item ?? field;
        if (before.Kind != FieldKind.Enum || after.Kind != FieldKind.Enum)
        {
            return (false, false);
        }
        var renames = MemberRenames(before, after);
        var removed = before.EnumValues.Where(m => !after.EnumValues.Contains(m) && !renames.ContainsKey(m)).ToList();
        var added = after.EnumValues.Where(m => !before.EnumValues.Contains(m) && !renames.Any(r => r.Value == m && before.EnumValues.Contains(r.Key))).ToList();
        if (removed.Count > 0)
        {
            changes.Add($"remove the member(s) {string.Join(", ", removed)}");
        }
        if (added.Count > 0)
        {
            var kept = after.DeclaredEnum.RenamedFrom ?? new Dictionary<string, IReadOnlyList<string>>();
            changes.Add($"add the member(s) {string.Join(", ", added)}" + string.Concat(
                from member in added
                from named in kept.GetValueOrDefault(member) ?? []
                where before.EnumValues.Contains(named) && after.EnumValues.Contains(named)
                select $" ('{member}' names '{named}' with [RenamedFrom], which is still a member, so stored values stay '{named}'; if '{member}' is that member renamed and " +
                    $"'{named}' a new one, deploy the rename first and add '{named}' in a later deploy)"));
        }
        return (removed.Count > 0, added.Count > 0);
    }

    /// <summary>
    /// The fields where a stored member key means another member from this plan on (#352): versions say which model they are from, but drafts don't, so those are rewritten.
    /// Documents hold the renamed member already, since its rename.
    /// </summary>
    private static void PlanTakenMembers(ContentSchema code, SchemaHistory history, List<SchemaStep> steps)
    {
        foreach (var set in code.Types.Concat<IFieldSet>(code.Objects))
        {
            var (type, obj) = (set as ContentTypeSchema, set as ObjectSchema);
            foreach (var field in set.Fields)
            {
                var taken = (history.MembersTakenIn(set, field.Key) ?? new Dictionary<string, List<KeyReading>>())
                    .SelectMany(m => m.Value.Where(r => r.Until == Next && r.Fields.Count > 0).Select(r => (Key: m.Key, Owner: r.Fields[0]))).ToList();
                if (taken.Count == 0)
                {
                    continue;
                }
                var values = (field.Item ?? field).EnumValues;
                steps.Add(new SchemaStep
                {
                    Kind = SchemaStepKind.AlterField, Type = type?.Key, Object = obj?.Name, Field = field.Key, ConsumerSafe = !taken.Any(t => values.Contains(t.Key)),
                    Description = $"Change '{type?.Key ?? obj!.Name}.{field.Key}': " + string.Join(", ", taken.Select(t =>
                        (values.Contains(t.Key) ? $"use the key '{t.Key}' again, an earlier key of the member '{t.Owner}'" : $"keep reading the key '{t.Key}' as the member '{t.Owner}'") +
                        $" (values stored under it before this stay '{t.Owner}', and drafts are rewritten)")),
                    Actions = [.. (type is not null ? Rewrite(code, type) : RewriteEmbedding(code, null, obj!.Name)).Where(a => a.Kind == SchemaActionKind.RewriteDrafts)],
                });
            }
        }
    }

    /// <summary>
    /// A field's (or a computed value's) renamed enum members. The type's documents are projected again, once per type:
    /// filters, sorts and counts read the value as the document stores it. For a component's member, the documents of the
    /// types that embed it are, so they hold the new member as a fresh database would (#191). Front ends get the new member with no
    /// alias for the old one, and an older replica doesn't know it. The member is a segment of the URL when the type's
    /// route pattern uses the field, so the type's routes are recomputed (only this type's: a pattern takes members from
    /// its own fields, and a segment from a referenced entry is text or a slug).
    /// </summary>
    private static void PlanEnumRenames(ContentTypeSchema previous, ContentTypeSchema type, FieldSchema old, FieldSchema field, ContentSchema code, SchemaHistory history, List<SchemaStep> steps, ref bool rebuild)
    {
        var routed = type.Route?.Tokens.Any(t => t.Kind == RouteTokenKind.Field && t.Field == field.Key) == true;
        foreach (var (member, now) in RenamedMembers(old, field))
        {
            List<SchemaAction> actions = rebuild ? RebuildForRename(code, type) : [];
            if (routed)
            {
                actions.Add(new SchemaAction { Kind = SchemaActionKind.RerouteType, Type = type.Key });
            }
            steps.Add(new SchemaStep
            {
                Kind = SchemaStepKind.Rename, Type = type.Key, Field = field.Key, From = member, ConsumerSafe = false,
                Description = $"Rename the member '{member}' of '{type.Key}.{field.Key}' to '{now}' (stored values read as the new key, and published " +
                    $"documents are projected again under it; front ends that compare or filter on '{member}' must move)" +
                    (routed ? Rerouted(type, member) : ""),
                Actions = actions,
            });
            rebuild = false;
        }
        foreach (var (member, now) in FormerMembers(history, previous, type, old, field))
        {
            var step = FormerMember($"{type.Key}.{field.Key}", member, now, safe: (old.Item ?? old).EnumValues.Contains(now), "published documents");
            steps.Add(step with
            {
                Type = type.Key, Field = field.Key,
                Description = step.Description + (routed ? Rerouted(type, member) : ""),
                // All of its own: the analysis leaves out the steps nothing is stored for.
                Actions = [.. RebuildForRename(code, type), .. routed ? [new SchemaAction { Kind = SchemaActionKind.RerouteType, Type = type.Key }] : Array.Empty<SchemaAction>()],
            });
        }
    }

    private static string Rerouted(ContentTypeSchema type, string member) =>
        $"; the route pattern of '{type.Key}' uses the field, so the URLs of pages with '{member}' move when the plan is applied (the old paths redirect)";

    /// <summary>
    /// The keys that are no member's in the applied model and read as another member from this plan on than until now, or as one at all (#406): <c>[RenamedFrom]</c> names a
    /// member an earlier deploy removed, the member the key was renamed to has come back, or the key itself is a member again once that one is gone. Documents were projected under
    /// what the key read as until now. Not one whose stored values stay another member's (<see cref="PlanTakenMembers"/>).
    /// </summary>
    private static List<(string From, string To)> FormerMembers(SchemaHistory history, IFieldSet previous, IFieldSet set, FieldSchema old, FieldSchema field)
    {
        var before = old.Item ?? old;
        var after = field.Item ?? field;
        if (before.Kind != FieldKind.Enum || after.Kind != FieldKind.Enum)
        {
            return [];
        }
        var renames = MemberRenames(before, after);
        var taken = history.MembersTakenIn(set, field.Key);
        // Documents can hold the member a key was renamed to long after that one went.
        var again = old.Schema!.History.EarlierMembers(previous, old);
        return [.. after.DeclaredEnum.Reads(history.EarlierMembers(set, field)).Concat(after.EnumValues.Where(again.ContainsKey).Select(m => KeyValuePair.Create(m, m)))
            .Where(r => !before.EnumValues.Contains(r.Key) && taken?.GetValueOrDefault(r.Key)?.Any(t => t.Until == Next && t.Fields.Count > 0) != true &&
                !(before.EnumRenames.TryGetValue(r.Key, out var was) && renames.GetValueOrDefault(was, was) == r.Value))
            .OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => (r.Key, r.Value))];
    }

    /// <summary>The step of one of the <see cref="FormerMembers"/>, without what it is a field of and its actions.</summary>
    /// <param name="safe">Whether the applied model has the member already: then front ends and older hosts know it, and read the key through the history.</param>
    private static SchemaStep FormerMember(string path, string member, string now, bool safe, string documents) => new()
    {
        Kind = member == now ? SchemaStepKind.AlterField : SchemaStepKind.Rename, From = member == now ? null : member, StoredMember = member, ConsumerSafe = safe, ExpandCompatible = safe,
        Check = SchemaCheck.FormerMember,
        Description = member == now
            ? $"Change '{path}': read what is still stored as '{member}' as that member again (the member it was renamed to is gone, and {documents} are projected again)"
            : $"Rename the former member '{member}' of '{path}' to '{now}' (what is still stored as '{member}' reads as the new key, and {documents} are projected again under it)",
    };

    /// <summary>The enum members renamed between two versions of a field (or a computed value, or a list's items), from the earlier key to the new one.</summary>
    private static IEnumerable<(string From, string To)> RenamedMembers(FieldSchema old, FieldSchema field)
    {
        var before = old.Item ?? old;
        var after = field.Item ?? field;
        return before.Kind != FieldKind.Enum || after.Kind != FieldKind.Enum
            ? []
            : MemberRenames(before, after) is var renames ? before.EnumValues.Where(renames.ContainsKey).Select(m => (m, renames[m])) : [];
    }

    /// <summary>The renames an enum declares over the members it had: a key two members name is the new one's.</summary>
    private static Dictionary<string, string> MemberRenames(FieldSchema before, FieldSchema after) => after.DeclaredEnum.Renames((_, current) => !before.EnumValues.Contains(current));

    /// <summary>Whether new constraints can refuse a value the old ones accepted.</summary>
    private static bool Tightens(ManifestConstraints old, ManifestConstraints now) =>
        Lower(old.MaxLength, now.MaxLength) || Higher(old.MinLength, now.MinLength) || Lower(old.Max, now.Max) || Higher(old.Min, now.Min) ||
        Lower(old.MaxItems, now.MaxItems) || (now.Pattern is not null && now.Pattern != old.Pattern) || (now.Unique && !old.Unique);

    private static bool Lower<T>(T? old, T? now) where T : struct, IComparable<T> => now is { } n && (old is not { } o || n.CompareTo(o) < 0);

    private static bool Higher<T>(T? old, T? now) where T : struct, IComparable<T> => now is { } n && (old is not { } o || n.CompareTo(o) > 0);

    private static bool Same<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b) =>
        (a is null && b is null) || (a is not null && b is not null && a.Count == b.Count && a.Zip(b).All(p => EqualityComparer<T>.Default.Equals(p.First, p.Second)));

    /// <summary>
    /// The field a removed field was most likely renamed to without <c>[RenamedFrom]</c>: the one field added to the same
    /// type whose definition is the removed field's apart from its key, when no other removed field has that definition
    /// too. Null when there is no such field, or more than one could be meant. Only a hint for the prune step: the plan
    /// stays an add and a prune until the code says it is a rename.
    /// </summary>
    private static FieldSchema? LikelyRename(FieldSchema removed, IReadOnlyList<FieldSchema> added, IReadOnlyList<FieldSchema> removedFields)
    {
        var shape = Definition(removed);
        var candidates = added.Where(a => JsonNode.DeepEquals(Definition(a), shape)).Take(2).ToList();
        return candidates.Count == 1 && removedFields.Count(r => !r.Retired && JsonNode.DeepEquals(Definition(r), shape)) == 1 ? candidates[0] : null;
    }

    // A field's definition without what names it: its key, its own rename history and editor metadata.
    private static JsonNode? Definition(FieldSchema field) =>
        JsonSerializer.SerializeToNode(field.Manifest with { Key = "", RenamedFrom = null, Label = null, Placeholder = null, ReadOnly = false, Editor = null }, AroniaJson.Context.ManifestField);

    // What the read model's shape doesn't depend on (the admin's [Hidden], [Stega(false)], labels, placeholders, [ReadOnly] and [Editor], and the
    // target-language mark) is left out of the comparison.
    private static bool SameShape(ObjectSchema a, ObjectSchema b) =>
        a.Fields.Count == b.Fields.Count && a.Fields.All(f => b.FindField(f.Key) is { } other &&
            JsonNode.DeepEquals(JsonSerializer.SerializeToNode(f.Manifest with { Hidden = false, Stega = null, Label = null, Placeholder = null, ReadOnly = false, Editor = null, RequiresTargetLanguage = false }, AroniaJson.Context.ManifestField),
                JsonSerializer.SerializeToNode(other.Manifest with { Hidden = false, Stega = null, Label = null, Placeholder = null, ReadOnly = false, Editor = null, RequiresTargetLanguage = false }, AroniaJson.Context.ManifestField)));

    private static string Tokens(ContentTypeSchema type) => "[" + string.Join(", ", type.Manifest.Route?.Tokens ?? ["parent", "slug"]) + "]";

    private static string Describe(FieldSchema field) =>
        field.Item is { } item ? $"list of {item.Manifest.Kind}"
        : field.Format == NumberFormat.None ? field.Manifest.Kind : $"{field.Manifest.Kind} ({field.Manifest.Format})";

    private static SchemaStep Unsupported(string type, string? field, string description) =>
        new() { Kind = SchemaStepKind.Unsupported, Type = type, Field = field, Description = description, ConsumerSafe = false, Supported = false };
}

/// <summary>A field change recorded with a schema revision, for audit.</summary>
public sealed record SchemaRevisionInfo(Guid Id, int Number, string Hash, DateTimeOffset AppliedAt, JsonObject AppliedBy);
