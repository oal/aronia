using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Aronia.Plans;

/// <summary>
/// A plan: the portable format for intended changes (docs/spec/08-agents.md#plans). Seeding, import, content
/// migrations and test fixtures use it. Its steps write into one changeset, and publishing that changeset is the
/// atomic step (ADR 0020). Steps upsert by deterministic id (<see cref="Namespace"/> and each step's key), so applying
/// a plan again repairs whatever drifted.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlanDocument
{
    /// <summary>The plan format's version: <c>1</c>.</summary>
    public int Version { get; init; } = 1;

    /// <summary>Ids are UUIDv5(namespace, key): deterministic, so a plan applied twice updates rather than duplicates. Required when steps use keys.</summary>
    public Guid? Namespace { get; init; }

    /// <summary>The changeset the plan writes into (a new one each time unless <see cref="PlanChangeset.Id"/> names an open one).</summary>
    public PlanChangeset? Changeset { get; init; }

    /// <summary>
    /// The steps, in order. Left out, none: the source-generated JSON contract sets every init-only property, so an absent
    /// <c>steps</c> arrives as null and becomes an empty list here.
    /// </summary>
    public IReadOnlyList<PlanStep> Steps { get; init => field = value ?? []; } = [];

    /// <summary>Publish the changeset once every step is written and it validates.</summary>
    public bool Publish { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlanChangeset
{
    [MaxLength(Operations.Changesets.CreateChangeset.MaxTitle)]
    public required string Title { get; init; }

    [MaxLength(Operations.Changesets.CreateChangeset.MaxDescription)]
    public string? Description { get; init; }

    /// <summary>An open changeset to write into (to resume a plan); a new one when absent.</summary>
    public Guid? Id { get; init; }
}

/// <summary>
/// One step. Exactly one of <see cref="Create"/> (a type key), <see cref="Set"/>, <see cref="Move"/>,
/// <see cref="Delete"/> or <see cref="Unpublish"/> (a target: <c>{ "$key": "hello" }</c>, <c>{ "id": "…" }</c> or an id)
/// says what it does. Field values may refer to entries of the plan with <c>{ "$key": "kari" }</c> anywhere a reference
/// goes.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PlanStep
{
    /// <summary>The longest key a step names its entry by.</summary>
    public const int MaxKey = 200;

    /// <summary>Create (or, with <c>mode: upsert</c>, the default, update) an entry of this type.</summary>
    public string? Create { get; init; }

    /// <summary>Change fields of an entry.</summary>
    public JsonNode? Set { get; init; }

    /// <summary>Move a tree page under <see cref="Parent"/> (or to the root without one).</summary>
    public JsonNode? Move { get; init; }

    public JsonNode? Delete { get; init; }

    /// <summary>Unpublish an entry (with <see cref="Locale"/>, only that variant).</summary>
    public JsonNode? Unpublish { get; init; }

    /// <summary>The step's key within the plan: its entry's id is UUIDv5(namespace, key), or <see cref="Id"/> when the step gives both.</summary>
    [MaxLength(MaxKey)]
    public string? Key { get; init; }

    /// <summary>An explicit id for a created entry (instead of a key, or with one: <c>$key</c> then names this id).</summary>
    public Guid? Id { get; init; }

    public string? Site { get; init; }

    /// <summary>A tree page's parent: <c>{ "$key" }</c>, <c>{ "id" }</c>, <c>{ "path": "/en/news" }</c> (a published page) or an id.</summary>
    public JsonNode? Parent { get; init; }

    /// <summary>
    /// For a <c>create</c> or <c>move</c> step of a tree page: place it right after this sibling (a target). Without
    /// after or before, pages a plan creates are placed in the order of their steps.
    /// </summary>
    public JsonNode? After { get; init; }

    /// <summary>For a <c>create</c> or <c>move</c> step of a tree page: place it right before this sibling (a target).</summary>
    public JsonNode? Before { get; init; }

    public string? Locale { get; init; }

    public JsonObject? Fields { get; init; }

    /// <summary><c>upsert</c> (the default for create), <c>create</c> (refused when the entry exists) or <c>update</c> (refused when it doesn't).</summary>
    public string? Mode { get; init; }

    /// <summary>
    /// For a <c>create</c> or <c>set</c> step: the entry's own visibility (<c>["public"]</c>, <c>["signedIn"]</c> or groups),
    /// set in the plan's changeset after the step's fields, as <c>entries.setVisibility</c> sets it (widening needs the
    /// dry run's confirm token). Left out, the step doesn't change it.
    /// </summary>
    public IReadOnlyList<string>? Visibility { get; init; }

    /// <summary>
    /// For a <c>create</c> step: when the content was first published elsewhere (an import keeps its dates). The entry's
    /// first publish records it as <c>firstPublishedAt</c> and <c>publishedAt</c>; an entry published already must have
    /// been published at this time, or the step is refused. Not later than now; needs <c>content.backdate</c>.
    /// </summary>
    public DateTimeOffset? PublishedAt { get; init; }

    [JsonIgnore]
    internal string Action => Create is not null ? "create" : Set is not null ? "set" : Move is not null ? "move" : Delete is not null ? "delete" : Unpublish is not null ? "unpublish" : "none";
}

/// <summary>What applying a plan did. <see cref="Changeset"/> is null when nothing changed (no changeset is left behind).</summary>
public sealed record PlanApplyResult(Guid? Changeset, IReadOnlyList<PlanStepResult> Steps, bool Published, bool DryRun) : Operations.Runs.IAcceptedAsRun, Operations.Entries.IWarningResult
{
    object Operations.Entries.IWarningResult.WithWarnings(IReadOnlyList<Content.WriteWarning> warnings) => this with { Warnings = warnings };

    /// <summary>
    /// A plan over the dry-run step limit is applied in chunks by a run (ADR 0020): this is it (202 Accepted). Poll it
    /// with runs.get; its result is this record, with the changeset filled and published when the plan says so.
    /// </summary>
    public Operations.Runs.RunView? Run { get; init; }

    /// <summary>What the plan's author should look at, by step (<c>/steps/3</c>): a locale given to a step that sets only invariant fields; <c>leasedBy</c> for a part someone else holds an edit lease on; <c>notDryRun</c> (with the step <c>count</c>) on the dry run of a publishing plan over the dry-run limit, which applied nothing; and <c>unnamedEntries</c> (with <c>count</c> and the first <c>entries</c>) for entries created in an open changeset that no step of the plan names (a renamed key or removed step leaves what it created behind). A plan applied as a run reports <c>unnamedEntries</c> once, at its end.</summary>
    public IReadOnlyList<Content.WriteWarning> Warnings { get; init; } = [];

    /// <summary>A content migration's entries it couldn't read, with the reason (it changed nothing in them).</summary>
    public IReadOnlyList<PlanSkipped> Skipped { get; init; } = [];

    /// <summary>The content migration the plan came from, when it was one.</summary>
    public string? Migration { get; init; }

    /// <summary>A content migration that was applied before: nothing was written.</summary>
    public bool AlreadyApplied { get; init; }
}

/// <summary>An entry a content migration couldn't read, in a locale (null for the invariant part), and why.</summary>
public sealed record PlanSkipped(Guid Entry, string? Locale, string Reason);

/// <summary>One step's outcome: <c>created</c>, <c>updated</c>, <c>unchanged</c>, <c>moved</c>, <c>deleted</c> or <c>unpublished</c>.</summary>
public sealed record PlanStepResult(int Index, string Action, Guid Entry, string Outcome)
{
    /// <summary>The entry's type under the model's current key, or null when it is unknown (or the result was stored before this field existed).</summary>
    public string? Type { get; init; }

    /// <summary>The key the plan gives the entry, or null when the plan gives none.</summary>
    public string? Key { get; init; }

    /// <summary>
    /// The entry's title as a listing shows it, read after the steps (and before publishing), so every step on an entry
    /// shows its final title. On a live call it is null when the type is unknown, the actor doesn't read the entry's site
    /// or content, or the title is personal data withheld from the actor; a stored replay keeps its title when the actor
    /// later loses a site, and loses it with `content.read` or personal-data rights.
    /// </summary>
    public string? Title { get; init; }
}

/// <summary>Name-based UUIDs (RFC 9562 version 5, SHA-1): the same namespace and name always give the same id.</summary>
public static class DeterministicId
{
    public static Guid Create(Guid ns, string name)
    {
        Span<byte> nsBytes = stackalloc byte[16];
        ns.TryWriteBytes(nsBytes, bigEndian: true, out _);
        var nameBytes = Encoding.UTF8.GetBytes(name);
        var buffer = new byte[16 + nameBytes.Length];
        nsBytes.CopyTo(buffer);
        nameBytes.CopyTo(buffer, 16);
#pragma warning disable CA5350 // SHA-1 is what version 5 UUIDs are defined with; it isn't used for security here.
        var hash = SHA1.HashData(buffer);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
