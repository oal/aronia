using System.Text.Json.Nodes;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>
/// Who sees a changeset and who may rename it (docs/spec/09-security.md#changesets-and-sites). An actor who reads only
/// some sites sees a changeset that has no entries, one with an entry of a site they read (a shared entry is one everybody
/// reads), and one they own or wrote to. Any other is, for them, not there. Everything that hands a changeset to an actor
/// asks here: <see cref="ChangesetRules.GetAsync"/> and <see cref="ChangesetRules.LockAsync"/> for one, a store's list by
/// the same condition. An actor who reads every site is never asked about, and nothing is read for them.
/// </summary>
internal static class ChangesetAccess
{
    /// <summary>What a store filters by for this actor; null when they see every changeset.</summary>
    public static ChangesetAudience? AudienceOf(Actor actor) =>
        actor.ReadableSites is { } sites ? new ChangesetAudience([.. sites, ChangesetAudience.Shared], actor.Kind, actor.Id) : null;

    /// <summary>The answer for an id that names no changeset, and for one the actor doesn't see.</summary>
    public static ProblemException Unknown(Guid id) =>
        Fail.NotFound(NotFoundReason.Changeset, $"There is no changeset '{id}'.", "List changesets with changesets.list.");

    /// <summary>Whether the actor sees an existing changeset. One seen stays so for the rest of the operation.</summary>
    public static async ValueTask<bool> SeesAsync(OperationContext ctx, Guid id, CancellationToken ct)
    {
        if (AudienceOf(ctx.Actor) is not { } audience || ctx.SeenChangesets.Contains(id))
        {
            return true;
        }
        if (!(await ctx.Content.GetSeenChangesetsAsync([id], audience, ct).ConfigureAwait(false)).Contains(id))
        {
            return false;
        }
        ctx.SeenChangesets.Add(id);
        return true;
    }

    /// <summary><see cref="SeesAsync(OperationContext, Guid, CancellationToken)"/> before the operation's transaction is open.</summary>
    public static async ValueTask<bool> SeesAsync(IContentStore content, Actor actor, Guid id, CancellationToken ct)
    {
        if (AudienceOf(actor) is not { } audience)
        {
            return true;
        }
        return (await content.GetSeenChangesetsAsync([id], audience, ct).ConfigureAwait(false)).Contains(id);
    }

    /// <summary>Refuses an existing changeset the actor doesn't see, as one that doesn't exist.</summary>
    public static async ValueTask RequireSeenAsync(OperationContext ctx, Guid id, CancellationToken ct)
    {
        if (!await SeesAsync(ctx, id, ct).ConfigureAwait(false))
        {
            throw Unknown(id);
        }
    }

    /// <summary>Those of these changesets the actor doesn't see, in one read.</summary>
    public static async ValueTask<IReadOnlySet<Guid>> UnseenAsync(OperationContext ctx, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var asked = ids.Where(id => !ctx.SeenChangesets.Contains(id)).Distinct().ToList();
        if (asked.Count == 0 || AudienceOf(ctx.Actor) is not { } audience)
        {
            return new HashSet<Guid>();
        }
        var seen = await ctx.Content.GetSeenChangesetsAsync(asked, audience, ct).ConfigureAwait(false);
        return asked.Where(id => !seen.Contains(id)).ToHashSet();
    }

    /// <summary>
    /// The changesets a stored result or problem can name: a result's <c>changeset</c> (and a run it embeds), and a
    /// problem's changeset extension, fix input or scheduled error pointer. A stored problem may be about another changeset
    /// than the row it is kept on.
    /// </summary>
    public static IReadOnlyCollection<Guid> StoredChangesets(JsonNode? result, JsonObject? problem)
    {
        var ids = new HashSet<Guid>();
        CollectResult(result, ids);
        CollectProblem(problem, ids);
        return ids;
    }

    /// <summary>The changeset a run works in: the one its input names, else the one its result names (a plan that made it).</summary>
    public static Guid? RunChangeset(RunRow row)
    {
        if (row.Input["changeset"] is JsonValue input && input.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id))
        {
            return id;
        }
        return ResultChangeset(row.Result);
    }

    private static Guid? ResultChangeset(JsonNode? result) =>
        result is JsonObject stored && stored["changeset"] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id)
            ? id
            : null;

    /// <summary>The changesets a stored run can name: its own changeset and what its stored result and problem name.</summary>
    public static IReadOnlyCollection<Guid> StoredChangesets(RunRow row)
    {
        var ids = new HashSet<Guid>(StoredChangesets(row.Result, row.Problem));
        if (RunChangeset(row) is { } own)
        {
            ids.Add(own);
        }
        return ids;
    }

    private static void CollectResult(JsonNode? result, HashSet<Guid> ids)
    {
        if (result is not JsonObject stored)
        {
            return;
        }
        if (stored["changeset"] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id))
        {
            ids.Add(id);
        }
        if (stored["run"] is JsonObject run)
        {
            CollectResult(run["result"], ids);
            CollectProblem(run["problem"] as JsonObject, ids);
        }
    }

    private static void CollectProblem(JsonObject? problem, HashSet<Guid> ids)
    {
        if (problem is null)
        {
            return;
        }
        if (problem["extensions"] is JsonObject extensions)
        {
            if (extensions["changeset"] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id))
            {
                ids.Add(id);
            }
            else if (extensions["changeset"] is JsonObject stub && stub["id"] is JsonValue stubValue && stubValue.TryGetValue<string>(out var stubText)
                && Guid.TryParse(stubText, out var stubId))
            {
                ids.Add(stubId);
            }
            if (extensions["approvalPath"] is JsonValue pathValue && pathValue.TryGetValue<string>(out var path)
                && path.Split('/').LastOrDefault() is { } last && Guid.TryParse(last, out var pathId))
            {
                ids.Add(pathId);
            }
        }
        if (problem["fix"] is JsonObject fix && fix["input"] is JsonObject input && input["changeset"] is JsonValue fixValue
            && fixValue.TryGetValue<string>(out var fixText) && Guid.TryParse(fixText, out var fixId))
        {
            ids.Add(fixId);
        }
        foreach (var error in (problem["errors"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (error["pointer"] is not JsonValue pointerValue || !pointerValue.TryGetValue<string>(out var pointer))
            {
                continue;
            }
            var segments = pointer.Split('/');
            for (var i = 0; i < segments.Length - 1; i++)
            {
                if (segments[i] is "scheduled" or "changeset" && Guid.TryParse(segments[i + 1], out var named))
                {
                    ids.Add(named);
                }
            }
        }
    }

    private const string HiddenRunText = "Withheld: it may name entries or a changeset of sites you don't read.";

    /// <summary>
    /// A stored result as the actor gets it: its <c>changeset</c> is null when it names one they don't see; and when the run's
    /// own changeset is one they don't see, it keeps its counts and drops the changeset and its entries' ids, keys, types and titles.
    /// </summary>
    public static JsonNode? ShownResult(Actor actor, JsonNode? stored, IReadOnlySet<Guid> unseen, bool ownUnseen = false)
    {
        if (stored is not JsonObject result)
        {
            return stored;
        }
        if (ownUnseen)
        {
            return RedactOwnRunResult(actor, result, unseen);
        }
        if (unseen.Count == 0 || !NamesUnseen(result, null, unseen))
        {
            return stored;
        }
        var shown = (JsonObject)result.DeepClone();
        if (shown["changeset"] is JsonValue value && value.TryGetValue<string>(out var text) && Guid.TryParse(text, out var id) && unseen.Contains(id))
        {
            shown["changeset"] = null;
        }
        if (shown["run"] is JsonObject run)
        {
            if (run["result"] is not null)
            {
                run["result"] = ShownResult(actor, run["result"], unseen);
            }
            if (run["problem"] is JsonObject problem)
            {
                run["problem"] = ShownProblem(actor, problem, unseen);
            }
        }
        return shown;
    }

    /// <summary>
    /// A stored result of a run whose own changeset the actor doesn't see: booleans, counts, codes and step outcomes stay;
    /// the changeset, warnings' messages, entry ids, keys, types and titles, skipped reasons, asset identifiers and a nested
    /// run's result and problem leave out anything that names entries or the changeset.
    /// </summary>
    private static JsonObject RedactOwnRunResult(Actor actor, JsonObject stored, IReadOnlySet<Guid> unseen)
    {
        var result = (JsonObject)stored.DeepClone();
        if (result.ContainsKey("changeset"))
        {
            result["changeset"] = null;
        }
        HideEntryId(result);
        if (result["steps"] is JsonArray steps)
        {
            foreach (var step in steps.OfType<JsonObject>())
            {
                HideEntryId(step);
                HideIdAndSlug(step);
                foreach (var key in new[] { "type", "title" })
                {
                    if (step.ContainsKey(key))
                    {
                        step[key] = null;
                    }
                }
                if (step["assets"] is JsonArray stepAssets)
                {
                    RedactAssets(stepAssets);
                }
            }
        }
        if (result["warnings"] is JsonArray warnings)
        {
            foreach (var warning in warnings.OfType<JsonObject>())
            {
                if (warning.ContainsKey("message"))
                {
                    warning["message"] = HiddenRunText;
                }
                if (warning.ContainsKey("entries"))
                {
                    warning["entries"] = null;
                }
                HideEntryId(warning);
            }
        }
        if (result["skipped"] is JsonArray skipped)
        {
            foreach (var item in skipped.OfType<JsonObject>())
            {
                HideEntryId(item);
                if (item.ContainsKey("reason"))
                {
                    item["reason"] = HiddenRunText;
                }
            }
        }
        if (result["assets"] is JsonArray assets)
        {
            RedactAssets(assets);
        }
        else if (result["assets"] is JsonObject asset)
        {
            HideAssetIds(asset);
        }
        if (result["entries"] is JsonArray entries)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i] is JsonObject entry)
                {
                    HideEntryId(entry);
                    HideIdAndSlug(entry);
                }
                else if (entries[i] is JsonValue value && value.TryGetValue<string>(out _))
                {
                    entries[i] = null;
                }
            }
        }
        if (result["run"] is JsonObject run)
        {
            if (run["result"] is not null)
            {
                run["result"] = ShownResult(actor, run["result"], unseen, ownUnseen: true);
            }
            if (run["problem"] is JsonObject problem)
            {
                run["problem"] = ShownProblem(actor, problem, unseen, ownUnseen: true);
            }
        }
        return result;
    }

    private static void RedactAssets(JsonArray assets)
    {
        for (var i = 0; i < assets.Count; i++)
        {
            if (assets[i] is JsonObject asset)
            {
                HideAssetIds(asset);
            }
            else if (assets[i] is JsonValue value && value.TryGetValue<string>(out _))
            {
                assets[i] = null;
            }
        }
    }

    private static void HideAssetIds(JsonObject asset)
    {
        HideEntryId(asset);
        HideIdAndSlug(asset);
        foreach (var key in new[] { "name", "sha256", "sha", "checksum", "asset" })
        {
            if (asset.ContainsKey(key))
            {
                asset[key] = null;
            }
        }
    }

    private static void HideEntryId(JsonObject item)
    {
        if (item.ContainsKey("entry"))
        {
            item["entry"] = null;
        }
        if (item.ContainsKey("key"))
        {
            item["key"] = null;
        }
    }

    private static void HideIdAndSlug(JsonObject item)
    {
        foreach (var key in new[] { "id", "slug" })
        {
            if (item.ContainsKey(key))
            {
                item[key] = null;
            }
        }
    }

    private static bool NamesUnseen(JsonObject result, JsonObject? problem, IReadOnlySet<Guid> unseen) =>
        StoredChangesets(result, problem).Any(unseen.Contains);

    /// <summary>
    /// A stored problem as the actor gets it (docs/spec/09-security.md#changesets-and-sites): an entry-site problem loses
    /// what it says of the entry, a problem about a changeset the actor doesn't see keeps only its code, reason, title and
    /// cause, without that changeset's id, title, owner, time, site or entry; and when the run's own changeset is unseen,
    /// its problem is reduced that way whatever it names.
    /// </summary>
    public static JsonObject? ShownProblem(Actor actor, JsonObject? stored, IReadOnlySet<Guid> unseen, bool ownUnseen = false)
    {
        var shown = TreeCycles.Shown(actor, stored);
        if (shown is null || (!ownUnseen && (unseen.Count == 0 || !StoredChangesets(null, shown).Any(unseen.Contains))))
        {
            return shown;
        }
        var cause = shown["extensions"]?["cause"] is JsonObject storedCause
            ? new JsonObject { ["code"] = storedCause["code"]?.DeepClone(), ["reason"] = storedCause["reason"]?.DeepClone() }
            : null;
        var reason = shown["reason"] is JsonValue reasonValue && reasonValue.TryGetValue<string>(out var reasonText) ? reasonText : null;
        var redacted = new JsonObject
        {
            ["code"] = shown["code"]?.DeepClone(),
            ["reason"] = shown["reason"]?.DeepClone(),
            ["title"] = shown["title"]?.DeepClone(),
            ["detail"] = reason switch
            {
                "breaksScheduled" => "A changeset of sites you don't read would fail.",
                "entryInAnotherChangeset" => "The entry exists only in another changeset of sites you don't read.",
                _ => "It is about a changeset of sites you don't read.",
            },
            ["hint"] = "Ask someone who reads those sites to publish, abandon or change it.",
            ["fix"] = null,
            ["errors"] = new JsonArray(),
        };
        if (cause is not null)
        {
            redacted["extensions"] = new JsonObject { ["cause"] = cause };
        }
        return redacted;
    }

    /// <summary><see cref="ShownProblem"/>, asking once which changesets in it the actor doesn't see; no read for an actor who reads every site.</summary>
    public static async ValueTask<JsonObject?> ShownProblemAsync(OperationContext ctx, JsonObject? stored, CancellationToken ct)
    {
        if (stored is null || AudienceOf(ctx.Actor) is null)
        {
            return TreeCycles.Shown(ctx.Actor, stored);
        }
        var unseen = await UnseenAsync(ctx, StoredChangesets(null, stored), ct).ConfigureAwait(false);
        return ShownProblem(ctx.Actor, stored, unseen);
    }

    /// <summary>
    /// Whether the actor may change what a changeset they see is called (<c>changesets.update</c>): its owner may, and so
    /// may anyone who may change content in one of its sites. A changeset of shared entries alone takes a grant without a
    /// site limit, as those entries do. One without entries takes no more than the operation itself.
    /// </summary>
    public static ValueTask<bool> MayRenameAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct) =>
        MayWorkAsync(ctx, changeset, typeof(UpdateChangeset), ct);

    /// <summary>Whether the actor may work with a changeset they see (<see cref="MayRenameAsync"/>'s rule), and may call <paramref name="input"/>'s operation.</summary>
    public static async ValueTask<bool> MayWorkAsync(OperationContext ctx, ChangesetRow changeset, Type input, CancellationToken ct)
    {
        var actor = ctx.Actor;
        // Asking the executor's policy for the operation itself covers its scope and permission, and anything a host
        // policy adds: a person who can't call changesets.update isn't shown as able to rename.
        var operation = OperationContext.DescriptorOf(input);
        if (OperationExecutor.AgentRefusal(actor, operation) is not null ||
            await ctx.Policy.AuthorizeAsync(actor, operation, IOperationPolicy.NoInput, ct).ConfigureAwait(false) is not null)
        {
            return false;
        }
        if (actor.Grants is not { } grants || (changeset.Owner.Kind == actor.Kind && changeset.Owner.Id == actor.Id))
        {
            return true;
        }
        var sites = await ctx.Content.GetChangesetSitesAsync([changeset.Id], ct).ConfigureAwait(false);
        if (sites.Count > 0)
        {
            return sites.Any(s => actor.MayIn(Permissions.ContentWrite, s.Site));
        }
        var (_, entries) = await ctx.Content.ListChangesetEntriesAsync(changeset.Id, null, 1, ct).ConfigureAwait(false);
        return entries == 0 || grants.Any(g => g.Limits.Site is null && g.Allows(Permissions.ContentWrite));
    }

    /// <summary>
    /// Whether the reader reads every site these entries' changesets touch (shared entries need no site). The same rule decides
    /// whether an approval counts and whether <c>changesets.approve</c> is refused before the approval is recorded.
    /// </summary>
    public static bool ReadsAllSites(Actor reader, IEnumerable<string> sites) =>
        reader.ReadableSites is null || sites.All(reader.ReadsSite);

    /// <summary><see cref="ReadsAllSites"/> from the sites of a changeset's entries; no read for an actor without limited grants.</summary>
    public static async ValueTask<bool> ReadsAllSitesAsync(OperationContext ctx, Guid changesetId, Actor reader, CancellationToken ct)
    {
        if (reader.ReadableSites is null)
        {
            return true;
        }
        var sites = await ctx.Content.GetChangesetSitesAsync([changesetId], ct).ConfigureAwait(false);
        return ReadsAllSites(reader, sites.Select(s => s.Site));
    }

    /// <summary>Refuses a rename <see cref="MayRenameAsync"/> doesn't allow.</summary>
    public static async ValueTask RequireRenameAsync(OperationContext ctx, ChangesetRow changeset, CancellationToken ct)
    {
        if (!await MayRenameAsync(ctx, changeset, ct).ConfigureAwait(false))
        {
            var who = ctx.Actor.Name ?? ctx.Actor.Id;
            throw Fail.Refused(RefusedReason.MissingPermission,
                $"'{ctx.Operation.Name}' needs the changeset's owner, or a grant that may change its entries; {who} is neither.",
                "Its owner, or someone whose grants cover its entries where they are, can rename it. Don't try to reach the same result through another operation.",
                [new ProblemError("/changeset", "missingPermission", "needs the changeset's owner, or a grant that may change its entries")]);
        }
    }
}
