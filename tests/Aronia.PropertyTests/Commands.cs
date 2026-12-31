using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>A step of a generated program over a few note entries and changeset slots.</summary>
public abstract record Command;

/// <summary>A patch of one field of a part (0: invariant, 1: en, 2: nb), in the shared draft (Slot null) or a changeset.</summary>
public sealed record Set(int? Slot, int Entry, int Part, string Field, string? Value) : Command;

/// <summary>Sets a linked note's required target reference to another note of the run, in the shared draft or a changeset.</summary>
public sealed record SetTarget(int? Slot, int Entry, int Target) : Command;

/// <summary>A patch of the tagline and a variant's (Part 1: en, 2: nb) heading and summary at once, as a form sent whole does.</summary>
public sealed record SetMany(int? Slot, int Entry, int Part, string? Tagline, string? Heading, string? Summary) : Command
{
    public IReadOnlyList<(int Part, string Field, string? Value)> Values => [(0, "tagline", Tagline), (Part, "heading", Heading), (Part, "summary", Summary)];
}

/// <summary>
/// A write of one field with a <c>baseRevision</c>: one of the revisions read of the entry so far (Read, newest first), in whatever view,
/// closed changesets' included.
/// </summary>
public sealed record BasedSet(Set Write, int Read) : Command;

/// <summary>
/// A list operation (<c>ops</c>) on an entry's sections: Key inserted, moved or removed (Op), after or before the item At
/// (null: at the end). Neither needs to be there: the model predicts the refusal.
/// </summary>
public sealed record SectionOp(int? Slot, int Entry, string Op, string Key, string? At, bool Before) : Command;

/// <summary>entries.publish of an entry's shared drafts.</summary>
public sealed record PublishEntry(int Entry) : Command;

/// <summary>entries.publish of an entry <c>with</c> two others, in one transaction (any of the three may be the same), optionally setting the first one's end time (seconds from the clock).</summary>
public sealed record PublishTogether(int Entry, int Second, int Third, int? Offset) : Command;

/// <summary>changesets.publish; the slot then gets a fresh changeset.</summary>
public sealed record PublishChangeset(int Slot) : Command;

/// <summary>Resolves every conflict on a part's draft by keeping mine or taking theirs.</summary>
public sealed record ResolveAll(int? Slot, int Entry, int Part, bool Mine) : Command;

/// <summary>changesets.abandon; the slot then gets a fresh changeset.</summary>
public sealed record AbandonChangeset(int Slot) : Command;

/// <summary>entries.unpublish of the whole entry, applied now.</summary>
public sealed record Unpublish(int Entry) : Command;

/// <summary>entries.unpublish of the whole entry recorded in a changeset (a structural change, applied when it publishes).</summary>
public sealed record UnpublishIn(int Slot, int Entry) : Command;

/// <summary>entries.unpublish of one language variant (Part 1: en, 2: nb), applied now.</summary>
public sealed record UnpublishPart(int Entry, int Part) : Command;

/// <summary>entries.unpublish of one language variant (Part 1: en, 2: nb) recorded in a changeset (applied when it publishes).</summary>
public sealed record UnpublishPartIn(int Slot, int Entry, int Part) : Command;

/// <summary>entries.delete, applied now.</summary>
public sealed record Delete(int Entry) : Command;

/// <summary>entries.restore, applied now.</summary>
public sealed record Restore(int Entry) : Command;

/// <summary>entries.delete recorded in a changeset (a structural change, applied when it publishes).</summary>
public sealed record DeleteIn(int Slot, int Entry) : Command;

/// <summary>entries.restore recorded in a changeset: it may then draft the deleted entry, and publishing it restores the entry.</summary>
public sealed record RestoreIn(int Slot, int Entry) : Command;

/// <summary>changesets.schedule, after every changeset scheduled before.</summary>
public sealed record Schedule(int Slot) : Command;

/// <summary>changesets.unschedule (reopens a scheduled or failed changeset).</summary>
public sealed record Unschedule(int Slot) : Command;

/// <summary>changesets.updateScheduled: the shared drafts of the named entry (-1: every entry of the changeset) taken in and the same time kept, optionally for named locales.</summary>
public sealed record UpdateScheduled(int Slot, int Entry, IReadOnlyList<string>? Locales = null) : Command;

/// <summary>Asks for a review of a changeset (M8-B2): validated as publishing would, then in review; content doesn't change.</summary>
public sealed record RequestReview(int Slot) : Command;

/// <summary>
/// entries.restoreVersion of one of the part's published versions (by its index, oldest first, modulo how many there are)
/// into the shared draft (Slot null) or a changeset. Programs only: the version is picked from what Aronia lists.
/// </summary>
public sealed record RestoreVersion(int? Slot, int Entry, int Part, int Index) : Command;

/// <summary>
/// drafts.discard of an entry's draft in a layer (Slot null: the shared draft), one part (Part) or every part with
/// changes (null): kept as a checkpoint, then gone (an unpublished part keeps an empty shared draft).
/// </summary>
public sealed record Discard(int? Slot, int Entry, int? Part) : Command;

/// <summary>
/// drafts.checkpoint: a version of each draft a layer has of the invariant part and a variant (Part 1: en, 2: nb). It changes
/// no content.
/// </summary>
public sealed record Checkpoint(int? Slot, int Entry, int Part) : Command;

/// <summary>changesets.update: another title, which only a changeset whose content can still change takes.</summary>
public sealed record RenameChangeset(int Slot) : Command;

/// <summary>changesets.addEntry with move: the shared draft's parts fork into the changeset and the shared draft is discarded.</summary>
public sealed record MoveIn(int Slot, int Entry) : Command;

/// <summary>changesets.removeEntry with move: what the changeset has of the entry goes into the shared draft, merged with it.</summary>
public sealed record MoveOut(int Slot, int Entry) : Command;

/// <summary>
/// entries.create of a throwaway note in a changeset (outside the model's entries: it only rides along), so abandoning
/// the changeset or publishing it removes or publishes an entry the changeset made.
/// </summary>
public sealed record CreateIn(int Slot) : Command;

/// <summary>
/// A throwaway note created in the shared draft and never published (outside the model's entries, like
/// <see cref="CreateIn"/>), titled from <see cref="Programs.Texts"/> with the run's tag; then (Kind 1) its deletion
/// recorded in a changeset, or (Kind 2) its shared draft copied into one (changesets.addEntry), or (Kind 0) nothing. A
/// changeset's view summarises such an entry from its shared draft only while it holds no draft of it and records no
/// deletion of it (<c>layer: "shared"</c>, M15-A/M15-B): the runner checks every changeset's summaries after each step.
/// </summary>
public sealed record SharedOnly(int Slot, int Kind, int Text) : Command;

/// <summary>
/// entries.setPublishUntil: a time offset from the clock in seconds (null clears it), for part 0 (the whole entry) or a
/// variant (1: en, 2: nb), in the shared draft (Slot null) or a changeset.
/// </summary>
public sealed record SetPublishUntil(int? Slot, int Entry, int Part, int? Offset) : Command;

/// <summary>entries.publish with a publishUntil offset in seconds from the clock (for the whole entry).</summary>
public sealed record PublishEntryUntil(int Entry, int Offset) : Command;

/// <summary>
/// Stores an end time directly in the parts table, bypassing every rule (a later deploy can cause a reference to become
/// required or a mount to change): an offset from the clock in seconds for part 0 (the whole entry) or a variant.
/// </summary>
public sealed record DirectUntil(int Entry, int Part, int Offset) : Command;

/// <summary>changesets.schedule at an exact offset from the clock, so it shares a moment with a takedown.</summary>
public sealed record ScheduleMoment(int Slot, int Offset) : Command;

/// <summary>Advances the clock past every scheduled changeset and runs the worker.</summary>
public sealed record Tick : Command;

/// <summary>In a concurrent round: the worker publishes every due changeset (the clock was advanced before the round).</summary>
public sealed record RunDue : Command;

/// <summary>
/// drafts.lease by an actor (0: the writer, who runs every other command; 1: another editor; 2: the writer's user through
/// an agent of theirs) on a variant (Part 1: en,
/// 2: nb) in the shared draft (Slot null) or a changeset: taken, renewed, or (TakeOver) taken from its holder.
/// </summary>
public sealed record TakeLease(int Actor, int? Slot, int Entry, int Part, bool TakeOver) : Command;

/// <summary>drafts.releaseLease by an actor: only the holder's lease goes.</summary>
public sealed record ReleaseLease(int Actor, int? Slot, int Entry, int Part) : Command;

/// <summary>Advances the clock past a lease's lifetime: every lease lapses.</summary>
public sealed record LapseLeases : Command;

/// <summary>Generators for programs, and for rounds of commands that run at the same time.</summary>
public static class Programs
{
    public const int Entries = 2;
    public const int Changesets = 2;

    /// <summary>Small pools, so the same values meet often: identical values, conflicts and merges all happen.</summary>
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", "\u200B", "Ålesund", "Aasen", "Äpple"];

    /// <summary>Component lists by their keys: none, one faq, two faqs.</summary>
    public static readonly string?[] Sections = ["", "f1", "f1,f2"];

    private static readonly Gen<int> Entry = Gen.Int[0, Entries - 1];
    private static readonly Gen<int> Slot = Gen.Int[0, Changesets - 1];
    private static readonly Gen<int?> Layer = Gen.Int[-1, Changesets - 1].Select(c => c < 0 ? (int?)null : c);
    private static readonly Gen<int> Part = Gen.Frequency((2, Gen.Const(0)), (3, Gen.Const(1)), (2, Gen.Const(2)));

    private static Gen<(string Field, string? Value)> FieldValue(int part) => part == 0
        ? Gen.OneOf(
            Gen.Int[0, Texts.Length - 1].Select(i => ("tagline", Texts[i])),
            Gen.Int[0, Sections.Length - 1].Select(i => ("sections", Sections[i])))
        : Gen.OneOf(
            // Heading is required: null is allowed in a draft and refused when publishing.
            Gen.Frequency((6, Gen.Int[0, Texts.Length - 1].Select(i => ("heading", Texts[i]))), (1, Gen.Const(("heading", (string?)null)))),
            Gen.Frequency((4, Gen.Int[0, Texts.Length - 1].Select(i => ("summary", Texts[i]))), (1, Gen.Const(("summary", (string?)null)))));

    private static readonly Gen<Command> DiscardCommand =
        Gen.Select(Layer, Entry, Gen.Int[-1, 2], (c, e, p) => (Command)new Discard(c, e, p < 0 ? null : p));

    private static readonly Gen<Command> MoveCommand = Gen.Select(Slot, Entry, (c, e) => (Command)new MoveIn(c, e));

    private static readonly Gen<Command> MoveOutCommand = Gen.Select(Slot, Entry, (c, e) => (Command)new MoveOut(c, e));

    private static readonly Gen<Command> RenameCommand = Slot.Select(c => (Command)new RenameChangeset(c));

    /// <summary>Mostly the other editor, so the writer's writes meet their leases; sometimes the writer's user through another client.</summary>
    private static readonly Gen<int> Actor = Gen.Frequency((1, Gen.Const(0)), (3, Gen.Const(1)), (1, Gen.Const(2)));

    private static readonly Gen<int> Variant = Gen.Int[1, 2];

    private static readonly Gen<Command> CheckpointCommand = Gen.Select(Layer, Entry, Variant, (c, e, p) => (Command)new Checkpoint(c, e, p));

    private static readonly Gen<Command> LeaseCommand = Gen.Select(Actor, Layer, Entry, Variant, Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))))
        .Select(t => (Command)new TakeLease(t.Item1, t.Item2, t.Item3, t.Item4, t.Item5));

    private static readonly Gen<Command> ReleaseCommand = Gen.Select(Actor, Layer, Entry, Variant, (a, c, e, p) => (Command)new ReleaseLease(a, c, e, p));

    private static readonly Gen<Command> SetCommand =
        Gen.Select(Layer, Entry, Part).SelectMany(t => FieldValue(t.Item3).Select(fv => (Command)new Set(t.Item1, t.Item2, t.Item3, fv.Field, fv.Value)));

    private static readonly Gen<int?> UntilOffset = Gen.Frequency(
        (1, Gen.Const((int?)-60)), (2, Gen.Const((int?)600)), (2, Gen.Const((int?)1800)), (2, Gen.Const((int?)3000)), (1, Gen.Const((int?)null)));

    private static readonly Gen<Command> SetPublishUntilCommand = Gen.Select(Layer, Entry, Part, UntilOffset, (c, e, p, o) => (Command)new SetPublishUntil(c, e, p, o));

    private static readonly Gen<Command> PublishEntryUntilCommand = Gen.Select(Entry, Gen.Frequency((2, Gen.Const(600)), (2, Gen.Const(1800)), (2, Gen.Const(3000)), (1, Gen.Const(-60))),
        (e, o) => (Command)new PublishEntryUntil(e, o));

    private static readonly Gen<Command> SetTargetCommand = Gen.Select(Layer, Entry, Entry, (c, e, t) => (Command)new SetTarget(c, e, t));

    private static readonly Gen<Command> BasedSetCommand = Gen.Select(SetCommand, Gen.Int[0, 15], (s, read) => (Command)new BasedSet((Set)s, read));

    /// <summary>The defaults are among the values: a changeset shows them for a part never published that it doesn't draft.</summary>
    private static readonly Gen<Command> SetManyCommand =
        Gen.Select(Layer, Entry, Variant, Gen.Int[0, Texts.Length], Gen.Int[0, Texts.Length], Gen.Int[0, Texts.Length], (c, e, p, tagline, heading, summary) =>
            (Command)new SetMany(c, e, p, tagline < Texts.Length ? Texts[tagline] : "Welcome", heading < Texts.Length ? Texts[heading] : null, summary < Texts.Length ? Texts[summary] : null));

    private static readonly Gen<Command> TogetherCommand =
        Gen.Select(Entry, Entry, Entry, Gen.Frequency((3, Gen.Const((int?)null)), (1, Gen.Const((int?)600)), (1, Gen.Const((int?)3000)), (1, Gen.Const((int?)-60))),
            (a, b, c, o) => (Command)new PublishTogether(a, b, c, o));

    private static readonly string[] SectionKeys = ["f1", "f2", "f3"];

    /// <summary>Mostly an insert, half of the time at the end; the others name an item by its key.</summary>
    private static Gen<Command> SectionOps(Gen<int?> layer, Gen<int> entry) =>
        Gen.Select(layer, entry, Gen.Frequency((3, Gen.Const("insert")), (1, Gen.Const("move")), (2, Gen.Const("remove"))), Gen.Int[0, 2], Gen.Int[-3, 2], Gen.Bool, (c, e, op, key, at, before) =>
            (Command)new SectionOp(c, e, op, SectionKeys[key], op == "remove" || at < 0 ? null : SectionKeys[at], before));

    public static readonly Gen<Command> Command = Gen.Frequency(
        (9, SetCommand),
        (6, BasedSetCommand),
        (3, SectionOps(Layer, Entry)),
        (3, SetManyCommand),
        (3, Entry.Select(e => (Command)new PublishEntry(e))),
        (2, TogetherCommand),
        (3, SetPublishUntilCommand),
        (2, PublishEntryUntilCommand),
        (3, SetTargetCommand),
        (2, Slot.Select(c => (Command)new PublishChangeset(c))),
        (2, Gen.Select(Layer, Entry, Part, Gen.Bool, (c, e, p, mine) => (Command)new ResolveAll(c, e, p, mine))),
        (2, Slot.Select(c => (Command)new AbandonChangeset(c))),
        (1, Entry.Select(e => (Command)new Unpublish(e))),
        (1, Gen.Select(Slot, Entry, (c, e) => (Command)new UnpublishIn(c, e))),
        (1, Gen.Select(Entry, Variant, (e, p) => (Command)new UnpublishPart(e, p))),
        (1, Gen.Select(Slot, Entry, Variant, (c, e, p) => (Command)new UnpublishPartIn(c, e, p))),
        (1, Entry.Select(e => (Command)new Delete(e))),
        (1, Entry.Select(e => (Command)new Restore(e))),
        (1, Gen.Select(Slot, Entry, (c, e) => (Command)new DeleteIn(c, e))),
        (2, Gen.Select(Slot, Entry, (c, e) => (Command)new RestoreIn(c, e))),
        (2, Slot.Select(c => (Command)new Schedule(c))),
        (1, Slot.Select(c => (Command)new Unschedule(c))),
        (2, Gen.Select(Slot, Gen.Int[-1, Entries - 1], Gen.Frequency(
            (6, Gen.Const((IReadOnlyList<string>?)null)),
            (2, Gen.Const((IReadOnlyList<string>?)["en"])),
            (2, Gen.Const((IReadOnlyList<string>?)["nb"])),
            (1, Gen.Const((IReadOnlyList<string>?)["invariant"])),
            (1, Gen.Const((IReadOnlyList<string>?)["en", "nb"]))), (c, e, l) => (Command)new UpdateScheduled(c, e, l))),
        (1, Slot.Select(c => (Command)new RequestReview(c))),
        (1, Gen.Const((Command)new Tick())),
        (2, Gen.Select(Layer, Entry, Part, Gen.Int[0, 7], (c, e, p, i) => (Command)new RestoreVersion(c, e, p, i))),
        (2, DiscardCommand),
        (2, MoveCommand),
        (2, MoveOutCommand),
        (2, CheckpointCommand),
        (1, RenameCommand),
        (2, Slot.Select(c => (Command)new CreateIn(c))),
        (2, Gen.Select(Slot, Gen.Int[0, 2], Gen.Int[0, Texts.Length - 1], (c, k, t) => (Command)new SharedOnly(c, k, t))),
        (4, LeaseCommand),
        (1, ReleaseCommand),
        (1, Gen.Const((Command)new LapseLeases())));

    /// <summary>
    /// How a changeset comes to show the defaults of a part the shared draft has values for: a variant never published in the
    /// shared draft, another part written in the changeset, then writes to the variant there. Random programs seldom get there.
    /// </summary>
    private static readonly Gen<Command[]> UnwrittenPart = Gen.Select(Slot, Entry, Gen.Int[0, Texts.Length - 1]).SelectMany(t =>
        FieldValue(2).Array[1, 3].Select(FieldValue(2).Array[1, 2], (shared, writes) => (Command[])
        [
            .. shared.Select(f => new Set(null, t.Item2, 2, f.Field, f.Value)),
            new Set(t.Item1, t.Item2, 0, "tagline", Texts[t.Item3]),
            .. writes.Select(f => new Set(t.Item1, t.Item2, 2, f.Field, f.Value)),
        ]));

    /// <summary>
    /// List operations in a changeset on a list the shared draft has and the changeset doesn't show: the entry taken down,
    /// sections in the shared draft, perhaps a variant written in the changeset, then the operations there.
    /// </summary>
    private static readonly Gen<Command[]> UnshownList = Gen.Select(Slot, Entry, Gen.Int[1, Sections.Length - 1], Gen.Bool).SelectMany(t =>
        SectionOps(Gen.Const((int?)t.Item1), Gen.Const(t.Item2)).Array[1, 3].Select(ops => (Command[])
        [
            new Unpublish(t.Item2),
            new Set(null, t.Item2, 0, "sections", Sections[t.Item3]),
            .. t.Item4 ? [new Set(t.Item1, t.Item2, 2, "summary", Texts[0])] : Array.Empty<Command>(),
            .. ops,
        ]));

    /// <summary>
    /// An entry written in every layer, moved out of the changesets one after another, with publishes, edits and decisions in between: where
    /// several values of a field meet.
    /// </summary>
    private static readonly Gen<Command[]> SeveralChangesets = Gen.Select(Entry, Part).SelectMany(t =>
    {
        var write = Gen.Select(Layer, FieldValue(t.Item2)).Select((layer, f) => (Command)new Set(layer, t.Item1, t.Item2, f.Field, f.Value));
        return Gen.Frequency(
            (6, write),
            (4, Slot.Select(c => (Command)new MoveOut(c, t.Item1))),
            (1, Slot.Select(c => (Command)new MoveIn(c, t.Item1))),
            (2, Slot.Select(c => (Command)new PublishChangeset(c))),
            (1, Gen.Const((Command)new PublishEntry(t.Item1))),
            (1, Gen.Select(Layer, Gen.Bool, (c, mine) => (Command)new ResolveAll(c, t.Item1, t.Item2, mine)))).Array[6, 20];
    });

    /// <summary>
    /// Short sequences that reach the end-time rules and the worker: a real end on the target of the other note, a
    /// conflicting later end, refused and retried takedowns (the target first at the same moment), and a change that
    /// breaks a scheduled changeset's reference.
    /// </summary>
    private static readonly Gen<Command[]> UntilScenario = Gen.Frequency(
        (3, Gen.Const((Command[])
        [
            new SetPublishUntil(null, 1, 0, 600),
            new SetPublishUntil(null, 0, 0, 600),
            new Tick(),
            new Tick(),
        ])),
        // Ending both entries' English at the same time, then unpublishing one language of the required entry, directly
        // or in a changeset: the other's fallback would outlive it.
        (3, Gen.Const((Command[])
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new Set(null, 1, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new PublishEntry(1),
            new SetPublishUntil(null, 1, 1, 600),
            new SetPublishUntil(null, 0, 1, 600),
            new UnpublishPart(0, 2),
            new UnpublishPartIn(1, 0, 2),
            new PublishChangeset(1),
        ])),
        (3, Gen.Const((Command[])
        [
            new SetPublishUntil(null, 0, 0, 600),
            new SetPublishUntil(null, 1, 0, 600),
            new SetPublishUntil(null, 0, 0, 1800),
            new SetPublishUntil(null, 1, 0, 3000),
            new PublishEntryUntil(1, 2400),
            new Tick(),
        ])),
        (2, Gen.Const((Command[])
        [
            new Unpublish(1),
            new Set(0, 1, 0, "tagline", "Until"),
            new Set(0, 1, 1, "heading", "Until"),
            new Schedule(0),
            new Unpublish(0),
        ])),
        (2, Gen.Const((Command[])
        [
            new SetPublishUntil(null, 1, 0, 1800),
            new SetPublishUntil(null, 0, 0, 1800),
            new PublishEntryUntil(1, 600),
            new PublishEntryUntil(1, 3000),
            new Tick(),
        ])),
        // Two entries that require each other end at the same moment: both come down, neither refuses the other.
        (3, Gen.Const((Command[])
        [
            new SetTarget(0, 0, 1),
            new SetPublishUntil(0, 0, 0, 600),
            new SetPublishUntil(0, 1, 0, 600),
            new PublishChangeset(0),
            new Tick(),
        ])),
        // Both languages of an entry end at the same moment, beside another entry.
        (3, Gen.Const((Command[])
        [
            new Set(null, 0, 2, "heading", "Norsk"),
            new PublishEntry(0),
            new SetTarget(0, 1, 1),
            new SetPublishUntil(0, 0, 1, 600),
            new SetPublishUntil(0, 0, 2, 600),
            new SetPublishUntil(0, 1, 0, 600),
            new PublishChangeset(0),
            new Tick(),
        ])),
        // Downtime over several moments: an entry ends earlier, another ends at a changeset's moment.
        (3, Gen.Const((Command[])
        [
            new SetPublishUntil(null, 1, 0, 600),
            new SetPublishUntil(null, 0, 0, 3601),
            new Set(0, 0, 0, "tagline", "At end"),
            new Set(0, 0, 1, "heading", "At end"),
            new Schedule(0),
            new Tick(),
        ])),
        // A changeset that both unpublishes an entry and sets an end time on it: at the end time the unpublish
        // leaves it not live, whether or not something else still requires it.
        (2, Gen.Const((Command[])
        [
            new UnpublishIn(0, 1),
            new SetPublishUntil(0, 1, 0, 1800),
            new PublishChangeset(0),
        ])),
        (2, Gen.Const((Command[])
        [
            new UnpublishIn(0, 0),
            new SetPublishUntil(0, 0, 0, 1800),
            new PublishChangeset(0),
        ])),
        (2, Gen.Const((Command[])
        [
            new SetPublishUntil(0, 1, 0, 1800),
            new UnpublishIn(0, 1),
            new PublishChangeset(0),
        ])),
        // Updating what is scheduled: a shared draft merges into a scheduled changeset and the same time stays; then a shared
        // draft that changes the same field differently is refused as a conflict.
        (3, Gen.Const((Command[])
        [
            new Set(0, 0, 1, "heading", "Scheduled"),
            new Set(0, 0, 0, "tagline", "Scheduled"),
            new Schedule(0),
            new Set(null, 0, 0, "sections", "f1"),
            new UpdateScheduled(0, -1),
            new Set(null, 0, 1, "heading", "Shared"),
            new UpdateScheduled(0, 0),
        ])),
        (1, Gen.Const((Command[])
        [
            new Set(0, 0, 1, "heading", "Scheduled"),
            new Schedule(0),
            new Set(null, 0, 2, "heading", "Shared nb"),
            new UpdateScheduled(0, -1),
            new UpdateScheduled(0, -1, ["nb"]),
        ])),
        (1, Gen.Const((Command[])
        [
            new Set(0, 0, 1, "heading", "Scheduled"),
            new Schedule(0),
            new Set(null, 0, 0, "tagline", "Shared tagline"),
            new UpdateScheduled(0, -1),
            new UpdateScheduled(0, -1, ["invariant"]),
        ])),
        // A later scheduled changeset that depends on this one: updating this one stays scheduled, so it isn't refused.
        (3, Gen.Const((Command[])
        [
            new Unpublish(1),
            new Set(0, 1, 0, "tagline", "Back"),
            new Set(0, 1, 1, "heading", "Back"),
            new Schedule(0),
            new SetTarget(1, 0, 1),
            new Schedule(1),
            new Set(null, 1, 1, "summary", "Shared"),
            new UpdateScheduled(0, -1),
        ])),
        // New content that conflicts with a later changeset's draft breaks it: breaksScheduled.
        (3, Gen.Const((Command[])
        [
            new Set(0, 0, 0, "sections", "f1"),
            new Schedule(0),
            new Set(1, 0, 0, "tagline", "Later"),
            new Schedule(1),
            new Set(null, 0, 0, "tagline", "Shared"),
            new UpdateScheduled(0, -1),
        ])));

    /// <summary>
    /// Stored end times and changesets at the same moment: every generated program starts with one of these, so
    /// refusals, partial languages, failures, and a changeset joining a takedown are reached often.
    /// </summary>
    private static readonly Gen<Command[]> DirectScenario = Gen.Frequency(
        (1, Gen.Const((Command[])
            [
                new Set(null, 0, 2, "heading", "Norsk"),
                new PublishEntry(0),
                new DirectUntil(0, 1, 600),
                new DirectUntil(0, 2, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new Set(null, 1, 2, "heading", "Norsk"),
                new PublishEntry(1),
                new DirectUntil(0, 1, 600),
                new DirectUntil(1, 2, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new DirectUntil(0, 1, 600),
                new UnpublishIn(0, 1),
                new ScheduleMoment(0, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new DirectUntil(0, 0, 600),
                new SetTarget(0, 1, 1),
                new ScheduleMoment(0, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new DirectUntil(1, 1, 600),
                new SetPublishUntil(0, 1, 1, 30000),
                new ScheduleMoment(0, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new DirectUntil(1, 1, 600),
                new SetPublishUntil(0, 1, 1, null),
                new ScheduleMoment(0, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new DirectUntil(1, 1, 600),
                new Set(0, 0, 0, "tagline", "Other at the moment"),
                new SetPublishUntil(1, 1, 1, 30000),
                new ScheduleMoment(0, 600),
                new ScheduleMoment(1, 600),
                new Tick(),
            ])),
        (1, Gen.Const((Command[])
            [
                new DirectUntil(1, 1, 600),
                new Set(0, 0, 0, "tagline", "Other at the moment"),
                new SetPublishUntil(1, 1, 1, null),
                new ScheduleMoment(0, 600),
                new ScheduleMoment(1, 600),
                new Tick(),
            ])));

    public static readonly Gen<Command[]> Program = Gen.Select(DirectScenario,
        Gen.Frequency(
            (6, Command.Array[0, 16]),
            (4, SeveralChangesets),
            (1, Gen.Select(UnshownList, Command.Array[1, 18], (start, rest) => (Command[])[.. start, .. rest])),
            (2, Gen.Select(UnwrittenPart, Command.Array[1, 18], (start, rest) => (Command[])[.. start, .. rest])),
            (8, Gen.Select(UntilScenario, Command.Array[0, 14], (start, rest) => (Command[])[.. start, .. rest]))),
        (direct, rest) => (Command[])[.. direct, .. rest]);

    /// <summary>
    /// A command a round runs on its own: anything but a restore, whose version is read before it runs, a write with a base
    /// revision (rounds don't follow what each view has shown), the lease
    /// commands (the sequential programs cover leases; rounds run as the writer only) and the shared-draft-only notes
    /// (the sequential programs check their summaries).
    /// </summary>
    private static readonly Gen<Command> SingleCommand = Command.Where(c => c is not (RestoreVersion or BasedSet or TakeLease or ReleaseLease or LapseLeases or SharedOnly or DirectUntil or ScheduleMoment));

    /// <summary>Commands that may run at the same time as others (resolving conflicts reads the model's markers, so it runs alone).</summary>
    private static readonly Gen<Command> ConcurrentCommand = Gen.Frequency(
        (9, SetCommand),
        (2, SetManyCommand),
        (2, SectionOps(Layer, Entry)),
        (2, SetPublishUntilCommand),
        (1, PublishEntryUntilCommand),
        (1, SetTargetCommand),
        (3, Entry.Select(e => (Command)new PublishEntry(e))),
        (2, TogetherCommand),
        (2, Slot.Select(c => (Command)new PublishChangeset(c))),
        (1, Slot.Select(c => (Command)new AbandonChangeset(c))),
        (1, Entry.Select(e => (Command)new Unpublish(e))),
        (1, Gen.Select(Slot, Entry, (c, e) => (Command)new UnpublishIn(c, e))),
        (1, Gen.Select(Entry, Variant, (e, p) => (Command)new UnpublishPart(e, p))),
        (1, Gen.Select(Slot, Entry, Variant, (c, e, p) => (Command)new UnpublishPartIn(c, e, p))),
        (1, Entry.Select(e => (Command)new Delete(e))),
        (1, Entry.Select(e => (Command)new Restore(e))),
        (1, Gen.Select(Slot, Entry, (c, e) => (Command)new DeleteIn(c, e))),
        (1, Gen.Select(Slot, Entry, (c, e) => (Command)new RestoreIn(c, e))),
        (2, Slot.Select(c => (Command)new Schedule(c))),
        (1, Slot.Select(c => (Command)new Unschedule(c))),
        (1, DiscardCommand),
        (1, MoveCommand),
        (1, MoveOutCommand),
        (1, CheckpointCommand),
        (1, RenameCommand),
        (1, Slot.Select(c => (Command)new CreateIn(c))));

    private static bool TouchesSlots(Command c) => c is Schedule or Unschedule or UpdateScheduled or PublishChangeset or AbandonChangeset or RequestReview or RenameChangeset;

    /// <summary>
    /// A round: two to four commands at once (at most one schedule, so the due order is the order they were sent), a few
    /// entry writes beside the scheduled-publishing worker, or one command of any kind on its own.
    /// </summary>
    public static readonly Gen<Command[]> Round = Gen.Frequency(
        (5, ConcurrentCommand.Array[2, 4].Where(r => r.Count(c => c is Schedule) <= 1)),
        (2, ConcurrentCommand.Array[1, 3].Where(r => !r.Any(TouchesSlots)).Select(r => (Command[])[.. r, new RunDue()])),
        (2, SingleCommand.Select(c => (Command[])[c])));

    public static readonly Gen<Command[][]> Rounds = Round.Array[1, 10];
}
