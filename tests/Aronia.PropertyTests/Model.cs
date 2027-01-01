namespace Aronia.PropertyTests;

/// <summary>
/// The oracle: an in-memory model of the rules in docs/spec/03-content-model.md for the test model's shared, localized
/// <c>linkedNote</c> entries, each with an invariant <c>target</c> required reference. A part has its invariant fields
/// (<c>tagline</c>, the component list <c>sections</c>, <c>target</c>) and variants in <c>en</c> and <c>nb</c>
/// (<c>heading</c>, required, and <c>summary</c>). The model covers the shared draft, changesets (forking, field-level
/// merge, conflict markers, abandoning), publishing order, required fields and required references, the target-language
/// mark on the target reference (each target needs a variant in every language the entry is live in, judged in the layer's
/// published state and drafts), unpublish (drafts stay based on the last published version), delete and restore, end times
/// (rules 7 and 8, refused worker takedowns and their retry), and scheduled changesets as future published state
/// (<c>breaksScheduled</c>, failing when due). Every
/// operation is "validate, then apply": it returns the problem reason Aronia must refuse with, or null. It knows nothing
/// about storage; the runner checks Aronia agrees with it.
/// </summary>
public sealed class NoteModel
{
    public static readonly string[] Locales = ["en", "nb"];

    /// <summary>The parts: 0 is the invariant part, 1 and 2 the en and nb variants.</summary>
    public static readonly string[] PartLocales = ["", "en", "nb"];

    public static readonly string[] InvariantFields = ["tagline", "sections", "target"];
    public static readonly string[] VariantFields = ["heading", "summary"];

    public static string[] FieldsOf(int part) => part == 0 ? InvariantFields : VariantFields;

    public static int PartOf(string field) => InvariantFields.Contains(field) ? 0 : -1;

    private static Dictionary<string, string?> Defaults(int part) => part == 0
        ? new(StringComparer.Ordinal) { ["tagline"] = "Welcome", ["sections"] = "", ["target"] = "0" }
        : new(StringComparer.Ordinal) { ["heading"] = null, ["summary"] = null };

    public sealed class Draft
    {
        public Dictionary<string, string?> Changed { get; } = new(StringComparer.Ordinal);

        public IReadOnlySet<string> Conflicts => FromPublish.Union(Theirs.Keys).ToHashSet(StringComparer.Ordinal);

        /// <summary>The fields a publish changed under the draft.</summary>
        public HashSet<string> FromPublish { get; } = new(StringComparer.Ordinal);

        /// <summary>For a conflict that a move out of a changeset made: the value the changeset had, which taking theirs brings.</summary>
        public Dictionary<string, string?> Theirs { get; } = new(StringComparer.Ordinal);

        public void Settle(string field)
        {
            FromPublish.Remove(field);
            Theirs.Remove(field);
        }

        public Draft Clone()
        {
            var copy = new Draft();
            foreach (var (k, v) in Theirs)
            {
                copy.Theirs[k] = v;
            }
            foreach (var (k, v) in Changed)
            {
                copy.Changed[k] = v;
            }
            copy.FromPublish.UnionWith(FromPublish);
            return copy;
        }
    }

    public sealed class Part
    {
        public bool Exists { get; set; }

        public Dictionary<string, string?>? Published { get; set; }

        /// <summary>For an unpublished part, the version it was last published as: what its drafts are based on.</summary>
        public Dictionary<string, string?>? LastPublished { get; set; }

        public Draft? Shared { get; set; }

        public Dictionary<int, Draft> Changesets { get; } = [];

        /// <summary>The values of every version the part was published as, oldest first (what a restore may bring back).</summary>
        public List<Dictionary<string, string?>> History { get; } = [];

        /// <summary>When the part stops being published, in the model's seconds; null when it doesn't.</summary>
        public int? PublishUntil { get; set; }

        /// <summary>Recorded publishUntil changes of changesets, by slot: a time, or null to clear it. No key means no change.</summary>
        public Dictionary<int, int?> PublishUntilIn { get; } = [];

        /// <summary>The worker's last refusal at the end time, and its wait before trying again, in the model's seconds.</summary>
        public string? PublishUntilFailure { get; set; }

        public int PublishUntilAttempts { get; set; }

        public int? PublishUntilRetryAt { get; set; }

        public Part Clone()
        {
            var copy = new Part
            {
                Exists = Exists,
                Published = Published is null ? null : new(Published, StringComparer.Ordinal),
                LastPublished = LastPublished is null ? null : new(LastPublished, StringComparer.Ordinal),
                Shared = Shared?.Clone(),
                PublishUntil = PublishUntil,
                PublishUntilFailure = PublishUntilFailure,
                PublishUntilAttempts = PublishUntilAttempts,
                PublishUntilRetryAt = PublishUntilRetryAt,
            };
            copy.History.AddRange(History.Select(h => new Dictionary<string, string?>(h, StringComparer.Ordinal)));
            foreach (var (c, d) in Changesets)
            {
                copy.Changesets[c] = d.Clone();
            }
            foreach (var (c, t) in PublishUntilIn)
            {
                copy.PublishUntilIn[c] = t;
            }
            return copy;
        }
    }

    public sealed class Entry
    {
        public Part[] Parts { get; init; } = [new(), new(), new()];

        public bool Deleted { get; set; }

        /// <summary>The changesets that record the entry's restore: they may draft it while it is deleted, and publishing one restores it.</summary>
        public HashSet<int> RestoredIn { get; } = [];

        /// <summary>The changesets that record the entry's delete: they can't draft it, and publishing one deletes it.</summary>
        public HashSet<int> DeletedIn { get; } = [];

        /// <summary>The changesets that record the entry's unpublish: they can't draft it, and publishing one takes it down.</summary>
        public HashSet<int> UnpublishedIn { get; } = [];

        /// <summary>The changesets that record an unpublish of one variant, as (slot, part): they can't draft that part, and publishing one takes it down.</summary>
        public HashSet<(int Slot, int Part)> UnpublishedPartsIn { get; } = [];

        public Entry Clone()
        {
            var copy = new Entry { Parts = [.. Parts.Select(p => p.Clone())], Deleted = Deleted };
            copy.RestoredIn.UnionWith(RestoredIn);
            copy.DeletedIn.UnionWith(DeletedIn);
            copy.UnpublishedIn.UnionWith(UnpublishedIn);
            copy.UnpublishedPartsIn.UnionWith(UnpublishedPartsIn);
            return copy;
        }
    }

    public enum SlotState
    {
        Open,
        Scheduled,
        Failed,
    }

    public sealed class Slot
    {
        private SlotState _state;

        /// <summary>Any change of state (published, abandoned, scheduled, failed) ends a review: an open changeset again isn't in review.</summary>
        public SlotState State
        {
            get => _state;
            set
            {
                _state = value;
                InReview = false;
            }
        }

        /// <summary>In review (<c>in_review</c> on the server): asking again changes nothing and validates nothing.</summary>
        public bool InReview { get; set; }

        /// <summary>The order scheduled changesets come due in.</summary>
        public int Due { get; set; }

        /// <summary>When it comes due, in the model's seconds.</summary>
        public int DueTime { get; set; }

        /// <summary>
        /// Parts of shared-draft-only throwaway notes whose deletion this changeset records (parts of entries outside
        /// the model): updateScheduled refuses when it asks for one of them.
        /// </summary>
        public HashSet<int> SharedOnlyTakenDownParts { get; } = [];
    }

    public NoteModel(int entries, int changesets, IReadOnlyList<int> idOrder)
    {
        Entries = [.. Enumerable.Range(0, entries).Select(_ => new Entry())];
        Slots = [.. Enumerable.Range(0, changesets).Select(_ => new Slot())];
        IdOrder = idOrder;
        foreach (var entry in Entries)
        {
            // Created in en with heading "Start", then published: the invariant part and the en variant.
            entry.Parts[0].Exists = true;
            entry.Parts[0].Published = Defaults(0);
            entry.Parts[1].Exists = true;
            entry.Parts[1].Published = new(StringComparer.Ordinal) { ["heading"] = "Start", ["summary"] = null };
            entry.Parts[0].History.Add(new(entry.Parts[0].Published!, StringComparer.Ordinal));
            entry.Parts[1].History.Add(new(entry.Parts[1].Published!, StringComparer.Ordinal));
        }
    }

    private NoteModel(Entry[] entries, Slot[] slots, IReadOnlyList<int> idOrder, int nextDue, bool blocking, Dictionary<LeaseKey, Lease> leases, IReadOnlySet<int> foreign, int now)
    {
        Entries = entries;
        Slots = slots;
        IdOrder = idOrder;
        _nextDue = nextDue;
        Blocking = blocking;
        Leases = leases;
        Foreign = foreign;
        Now = now;
    }

    /// <summary>The model's clock, in seconds: matches the host's fake clock's advances.</summary>
    public int Now { get; private set; }

    /// <summary>How many of the new refusals and takedowns this model predicted, by label.</summary>
    public Dictionary<string, long> Counts { get; } = [];

    public void AdvanceClock(int seconds) => Now += seconds;

    // Grant limits (docs/spec/09-security.md#grant-limits-m21): with a writer whose grant covers only entries it created,
    // the entries someone else created are foreign. Every change to one is refused with missingPermission: a draft write
    // where it would save (after the target is resolved, before leases), a publish or take-down of it, and a changeset's
    // publish, schedule or abandon while the changeset holds it.

    /// <summary>The entries the writer's grant limits don't cover (none for an unlimited writer).</summary>
    public IReadOnlySet<int> Foreign { get; init; } = new HashSet<int>();

    private const string Limited = "missingPermission";

    /// <summary>Whether a changeset holds a foreign entry: a draft or end-time change of one of its parts, or a recorded delete or restore.</summary>
    private bool HoldsForeign(int slot) =>
        Foreign.Any(e => Entries[e].Parts.Any(p => p.Changesets.ContainsKey(slot) || p.PublishUntilIn.ContainsKey(slot))
            || Entries[e].DeletedIn.Contains(slot) || Entries[e].RestoredIn.Contains(slot) || Entries[e].UnpublishedIn.Contains(slot)
            || Entries[e].UnpublishedPartsIn.Any(p => p.Slot == slot));

    // Edit leases (docs/spec/13-admin.md#edit-leases). Actor 0 is the writer (every write command is its); actor 1 is
    // another editor, who only takes, renews, takes over and releases leases on a variant (part 1 or 2) in a layer; actor 2
    // is the writer's own user through an agent of theirs (another client), a holder of its own.

    /// <summary>The actor every write command runs as.</summary>
    public const int Writer = 0;

    /// <summary>The writer's user through another client, an agent: a lease holder apart from the writer.</summary>
    public const int WriterElsewhere = 2;

    /// <summary>
    /// The writer is the admin assistant acting for its user (docs/spec/08-agents.md#where-its-writes-go): a lease of the
    /// same user, through any client (<see cref="WriterElsewhere"/>), is the person's own and neither warns nor refuses its
    /// writes. Otherwise that lease is another holder's, as an agent acting for the person is.
    /// </summary>
    public bool AssistantWriter { get; init; }

    /// <summary>Whether a lease holder's leases count against the writer's writes.</summary>
    private bool CountsAgainstWriter(int holder) => holder != Writer && !(AssistantWriter && holder == WriterElsewhere);

    /// <summary>A lease's part and layer: a variant (1: en, 2: nb) in the shared draft (Slot null) or a changeset.</summary>
    public readonly record struct LeaseKey(int Entry, int Part, int? Slot);

    /// <summary>A lease: who holds it, and whom they took it from (kept while they renew it).</summary>
    public sealed record Lease(int Holder, int? From);

    public const int LeaseLapseSeconds = 121;

    /// <summary>
    /// The leases taken and not released (or lapsed: the clock moves in jumps longer than a lease lasts, which clear
    /// them all). One on a changeset counts only while the changeset is writable (open, or in review): scheduled, it
    /// is back when unscheduled; published or abandoned, the slot's next changeset has none.
    /// </summary>
    public Dictionary<LeaseKey, Lease> Leases { get; } = [];

    /// <summary>Whether leases block (<c>Aronia:Leases:Blocking</c>): a write to a part another holds is refused with <c>draftLeased</c>.</summary>
    public bool Blocking { get; init; }

    /// <summary>The parts a write saved or discarded, by layer, while <see cref="Write"/> traces one.</summary>
    private List<LeaseKey>? _writes;

    /// <summary>Whether the last <see cref="Write"/> saved anything: a write equal to what it is compared with answers <c>unchanged</c>.</summary>
    public bool Saved { get; private set; }

    private void Wrote(int entry, int part, int? slot) => _writes?.Add(new LeaseKey(entry, part, slot));

    private bool Live(LeaseKey key) => key.Slot is not { } c || Slots[c].State == SlotState.Open;

    /// <summary>Whether a write to a part in a layer meets a lease another holds: on that variant, or any on the entry in the layer for the invariant part.</summary>
    private bool LeasedByOther(LeaseKey write) => Leases.Any(l =>
        CountsAgainstWriter(l.Value.Holder) && Live(l.Key) && l.Key.Entry == write.Entry && l.Key.Slot == write.Slot && (write.Part == 0 || l.Key.Part == write.Part));

    /// <summary>
    /// A write command by the writer: what it is refused with (<c>draftLeased</c> when leases block and it would write
    /// to a part another holds), and whether its result carries a <c>leasedBy</c> warning.
    /// </summary>
    public string? Write(Func<NoteModel, string?> write, out bool leasedBy)
    {
        var trial = Clone();
        trial._writes = [];
        var reason = write(trial);
        Saved = trial._writes.Count > 0;
        if (reason is not null)
        {
            leasedBy = false;
            return reason;
        }
        if (trial._writes.Any(w => Foreign.Contains(w.Entry)))
        {
            leasedBy = false;
            return Limited;
        }
        leasedBy = reason is null && trial._writes.Any(LeasedByOther);
        if (leasedBy && Blocking)
        {
            leasedBy = false;
            return "draftLeased";
        }
        return write(this);
    }

    /// <summary>drafts.lease: what it is refused with, or whether the actor holds it now, who does, and whether it was taken from the actor.</summary>
    public string? TakeLease(int actor, int? slot, int entry, int part, bool takeOver, out (bool Held, int Holder, bool TakenOver) result)
    {
        result = default;
        if (slot is { } c && Slots[c].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        // A lease needs content.write where the entry is (M21-B's verification): the own-entries writer leases only theirs.
        if ((actor is Writer or WriterElsewhere) && Foreign.Contains(entry))
        {
            return Limited;
        }
        var key = new LeaseKey(entry, part, slot);
        if (!Leases.TryGetValue(key, out var lease) || lease.Holder == actor)
        {
            // Renewing keeps a takeover's note.
            Leases[key] = new Lease(actor, lease?.From);
            result = (true, actor, false);
        }
        else if (takeOver)
        {
            Leases[key] = new Lease(actor, lease.Holder);
            result = (true, actor, false);
        }
        else
        {
            result = (false, lease.Holder, lease.From == actor);
        }
        return null;
    }

    /// <summary>drafts.releaseLease: only the holder's lease goes (in any state of its changeset).</summary>
    public string? ReleaseLease(int actor, int? slot, int entry, int part, out bool released)
    {
        released = false;
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        var key = new LeaseKey(entry, part, slot);
        if (Leases.TryGetValue(key, out var lease) && lease.Holder == actor)
        {
            Leases.Remove(key);
            released = true;
        }
        return null;
    }

    /// <summary>The clock moved past every lease's lifetime (the host advances its 2-minute lifetime plus a second).</summary>
    public void LapseLeases()
    {
        Leases.Clear();
        Now += LeaseLapseSeconds;
    }

    private void DropLeases(int slot)
    {
        foreach (var key in Leases.Keys.Where(k => k.Slot == slot).ToList())
        {
            Leases.Remove(key);
        }
    }

    public Entry[] Entries { get; private set; }

    public Slot[] Slots { get; private set; }

    /// <summary>The entry indexes in id order: the order a changeset publish checks entries in.</summary>
    public IReadOnlyList<int> IdOrder { get; }

    private int _nextDue;

    public NoteModel Clone()
    {
        var copy = new NoteModel([.. Entries.Select(e => e.Clone())], [.. Slots.Select(s =>
        {
            var slot = new Slot { State = s.State, Due = s.Due, DueTime = s.DueTime, InReview = s.InReview };
            slot.SharedOnlyTakenDownParts.UnionWith(s.SharedOnlyTakenDownParts);
            return slot;
        })], IdOrder, _nextDue, Blocking, new Dictionary<LeaseKey, Lease>(Leases), Foreign, Now) { AssistantWriter = AssistantWriter };
        return copy;
    }

    /// <summary>Whether a layer finds the entry: it isn't deleted, or the layer is a changeset that records its restore.</summary>
    private bool Visible(int entry, int? slot) => !Entries[entry].Deleted || (slot is { } c && Entries[entry].RestoredIn.Contains(c));

    /// <summary>Whether a layer's view of the entry can be read (the runner's comparison).</summary>
    public bool VisibleIn(int entry, int? slot) => Visible(entry, slot);

    private static Dictionary<string, string?> BaseOf(Part part, int index) => part.Published ?? part.LastPublished ?? Defaults(index);

    /// <summary>A part's view in a layer (null for the shared drafts): the layer's draft over its base.</summary>
    public Dictionary<string, string?> View(int entry, int part, int? slot)
    {
        var p = Entries[entry].Parts[part];
        var view = new Dictionary<string, string?>(BaseOf(p, part), StringComparer.Ordinal);
        var draft = slot is { } c ? p.Changesets.GetValueOrDefault(c) : p.Shared;
        foreach (var (f, v) in draft?.Changed ?? [])
        {
            view[f] = v;
        }
        return view;
    }

    /// <summary>The published values of an entry in a locale, or null when it isn't live there.</summary>
    public Dictionary<string, string?>? PublishedIn(int entry, int part)
    {
        var e = Entries[entry];
        if (e.Deleted || e.Parts[0].Published is null || e.Parts[part].Published is null)
        {
            return null;
        }
        var values = new Dictionary<string, string?>(e.Parts[0].Published!, StringComparer.Ordinal);
        foreach (var (k, v) in e.Parts[part].Published!)
        {
            values[k] = v;
        }
        return values;
    }

    /// <summary>The invariant part's required reference target of an entry, when published: a note index.</summary>
    private int? TargetOf(int entry) => TargetOf(this, entry);

    private static int? TargetOf(NoteModel state, int entry) =>
        state.Entries[entry].Parts[0].Published?.GetValueOrDefault("target") is { } value ? int.Parse(value) : null;

    /// <summary>Whether an entry is live in a language part (1: en, 2: nb) here.</summary>
    private bool LiveIn(int entry, int part) => !Entries[entry].Deleted && PublishedIn(entry, part) is not null;

    /// <summary>Whether an entry is available to a reader in a language part, through the site's fallback chain.</summary>
    private bool Available(int target, int part) => LiveIn(target, part) || (part == 2 && LiveIn(target, 1));

    /// <summary>The effective end of an entry in a language part: earlier of the invariant part's and the variant's; null is no end.</summary>
    private int? EffectiveEnd(int entry, int part)
    {
        var parts = Entries[entry].Parts;
        if (part == 0)
        {
            return parts[0].PublishUntil;
        }
        var invariant = parts[0].PublishUntil;
        var variant = parts[part].PublishUntil;
        return invariant is { } a && variant is { } b ? Math.Min(a, b) : invariant ?? variant;
    }

    private static bool Earlier(int? a, int? b) => a is { } first && (b is not { } second || first < second);

    /// <summary>The last end among a target's live documents in a reader's chain: null when any never ends, or none is live; false when unavailable.</summary>
    private (bool Any, int? End) TargetEndInChain(int target, int part)
    {
        var any = false;
        int? latest = null;
        foreach (var candidate in part == 2 ? new[] { 2, 1 } : new[] { part })
        {
            if (!LiveIn(target, candidate))
            {
                continue;
            }
            any = true;
            if (EffectiveEnd(target, candidate) is not { } end)
            {
                return (true, null);
            }
            if (latest is null || end > latest)
            {
                latest = end;
            }
        }
        return (any, latest);
    }

    /// <summary>Difference of RequiredReferencesAsync: a live entry's required target is not live in the locale's fallback chain.</summary>
    private string? RequiredReferenceProblem(int entry)
    {
        if (TargetOf(entry) is not { } target || target == entry)
        {
            return null;
        }
        foreach (var part in new[] { 1, 2 })
        {
            if (LiveIn(entry, part) && !Available(target, part))
            {
                return "requiredRefNotLive";
            }
        }
        return null;
    }

    /// <summary>
    /// [RequiresTargetLanguage] on the target reference: in each language the entry is live in, the target must have a
    /// variant in the published state or a shared draft (or, for a changeset, a variant the changeset adds, which its trial
    /// state has applied as published). A deleted target passes.
    /// </summary>
    private static string? TargetLanguageProblem(NoteModel state, int entry)
    {
        var live = Enumerable.Range(1, 2).Where(part => state.LiveIn(entry, part)).ToList();
        if (live.Count == 0 || TargetOf(state, entry) is not { } target || target == entry || state.Entries[target].Deleted)
        {
            return null;
        }
        foreach (var part in live)
        {
            var variant = state.Entries[target].Parts[part];
            if (variant.Published is null && variant.Shared is null)
            {
                return "targetLanguageMissing";
            }
        }
        return null;
    }

    /// <summary>Rule 8 for a changed entry: a required reference to an entry that ends sooner, either way round.</summary>
    private string? PublishUntilConflictProblem(int entry)
    {
        // The entry's own required reference.
        if (!Entries[entry].Deleted && TargetOf(entry) is { } target && target != entry)
        {
            foreach (var part in new[] { 1, 2 })
            {
                if (!LiveIn(entry, part) || !Available(target, part))
                {
                    continue;
                }
                var (_, targetEnd) = TargetEndInChain(target, part);
                if (Earlier(targetEnd, EffectiveEnd(entry, part)))
                {
                    return "publishUntilConflict";
                }
            }
        }
        // Other live entries requiring this one.
        foreach (var other in IdOrder)
        {
            if (other == entry || Entries[other].Deleted || TargetOf(other) != entry)
            {
                continue;
            }
            foreach (var part in new[] { 1, 2 })
            {
                if (!LiveIn(other, part) || !Available(entry, part))
                {
                    continue;
                }
                var (_, targetEnd) = TargetEndInChain(entry, part);
                if (Earlier(targetEnd, EffectiveEnd(other, part)))
                {
                    return "publishUntilConflict";
                }
            }
        }
        return null;
    }

    /// <summary>Rule 7 for setting part 0/1/2's end time to <paramref name="at"/>, over the state after that change.</summary>
    private string? EndSetProblem(int target, int part, int at)
    {
        // A time on a part that isn't live after the publish takes nothing down at its time, so rule 7 has nothing
        // to check (mirrors PublishUntilRules.CheckSetAsync). Judge liveness before the time takes effect, as core does.
        if (part == 0 ? !LiveIn(target, 1) && !LiveIn(target, 2) : !LiveIn(target, part))
        {
            return null;
        }
        var after = Clone();
        after.EndTimesAt(at);
        return ReferrerProblem(after, target);
    }

    /// <summary>Whether any still-required target is unavailable in a live referrer's chain in this state.</summary>
    private string? ReferrerProblem(NoteModel state, int target)
    {
        foreach (var other in IdOrder)
        {
            if (other == target || state.Entries[other].Deleted || state.TargetOf(other) != target)
            {
                continue;
            }
            foreach (var part in new[] { 1, 2 })
            {
                if (state.LiveIn(other, part) && !state.Available(target, part))
                {
                    return "referenced";
                }
            }
        }
        return null;
    }

    // Draft writes.

    public string? Set(int? slot, int entry, int part, string field, string? value) => Patch(slot, entry, [(part, field, value)]);

    /// <summary>
    /// entries.update with values for one or more fields, of one part or of the invariant part and a variant. A write to the
    /// shared draft is compared with it, one to a changeset with what the changeset's view shows; a part the write changes
    /// nothing in stays as it is. A field given whole is as given; a list operation starts from the shared draft's list.
    /// </summary>
    public string? Patch(int? slot, int entry, IReadOnlyList<(int Part, string Field, string? Value)> given) => Patch(slot, entry, given, null);

    /// <summary>entries.update with one list operation on the sections.</summary>
    public string? Edit(SectionOp op) => Patch(op.Slot, op.Entry, [(0, "sections", null)], op);

    private string? Patch(int? slot, int entry, IReadOnlyList<(int Part, string Field, string? Value)> given, SectionOp? op)
    {
        if (slot is { } c && Slots[c].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        var e = Entries[entry];
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        if (slot is { } deleting && (e.DeletedIn.Contains(deleting) || e.UnpublishedIn.Contains(deleting)))
        {
            // A changeset can't both draft a part and take it down.
            return "badInput";
        }
        if (slot is { } partial && given.Any(g => e.UnpublishedPartsIn.Contains((partial, g.Part))))
        {
            // A changeset can't both draft a part and take it down.
            return "badInput";
        }
        foreach (var (_, field, value) in given.Where(g => g.Field == "target"))
        {
            if (value is null || !int.TryParse(value, out var target) || Entries[target].Deleted)
            {
                return "fieldInvalid";
            }
        }
        var parts = new List<(int Index, Draft? Fork, List<(string Field, string? Value)> Changes)>();
        foreach (var fields in given.GroupBy(g => g.Part))
        {
            var p = e.Parts[fields.Key];
            Draft? fork = null;
            if (slot is { } forking && !p.Changesets.ContainsKey(forking))
            {
                // A part not published now forks from the shared draft; a published one from the published version.
                fork = p.Published is null && p.Shared is not null ? p.Shared.Clone() : new Draft();
                foreach (var field in op is null ? fields.Select(f => f.Field) : [])
                {
                    fork.Changed.Remove(field);
                    fork.Settle(field);
                }
            }
            var view = View(entry, fields.Key, slot);
            var values = fields.Select(f => (f.Field, f.Value)).ToList();
            if (op is not null)
            {
                var list = fork?.Changed.TryGetValue("sections", out var shared) == true ? shared : view["sections"];
                if (Apply(op, list!, out var result) is { } refused)
                {
                    return refused;
                }
                values = [("sections", result)];
            }
            parts.Add((fields.Key, fork, [.. values.Where(f => view[f.Field] != f.Value)]));
        }
        if (parts.All(p => p.Changes.Count == 0))
        {
            // An unchanged write saves nothing, not even the fork.
            return null;
        }
        foreach (var (index, fork, changes) in parts.Where(p => p.Changes.Count > 0))
        {
            var p = e.Parts[index];
            var baseValues = BaseOf(p, index);
            Wrote(entry, index, slot);
            p.Exists = true;
            var draft = slot is { } s ? p.Changesets[s] = fork ?? p.Changesets[s] : p.Shared ??= new Draft();
            foreach (var (field, value) in changes)
            {
                // A changeset's value kept in conflict holds its field in the draft until it is decided.
                if (baseValues[field] == value && !draft.Theirs.ContainsKey(field))
                {
                    draft.Changed.Remove(field);
                    draft.Settle(field);
                }
                else
                {
                    draft.Changed[field] = value;
                }
            }
            if (slot is null && draft.Changed.Count == 0 && p.Published is not null)
            {
                p.Shared = null;
            }
        }
        return null;
    }

    /// <summary>The list after an operation, or the reason it is refused.</summary>
    private static string? Apply(SectionOp op, string sections, out string result)
    {
        result = sections;
        var list = sections.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (op.Op == "insert" == list.Contains(op.Key))
        {
            return op.Op == "insert" ? "badInput" : "component";
        }
        list.Remove(op.Key);
        if (op.Op != "remove")
        {
            if (op.At is { } at && !list.Contains(at))
            {
                return "component";
            }
            list.Insert(op.At is null ? list.Count : list.IndexOf(op.At) + (op.Before ? 0 : 1), op.Key);
        }
        result = string.Join(",", list);
        return null;
    }

    /// <summary>entries.restoreVersion: an earlier version's values written into a layer as one patch of the part's fields.</summary>
    public string? RestoreVersion(int? slot, int entry, int part, IReadOnlyDictionary<string, string?> values) =>
        Patch(slot, entry, [.. FieldsOf(part).Select(f => (part, f, values[f]))]);

    public string? Resolve(int? slot, int entry, int part, bool mine)
    {
        if (slot is { } c && Slots[c].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        var p = Entries[entry].Parts[part];
        var draft = slot is { } s ? p.Changesets[s] : p.Shared!;
        Wrote(entry, part, slot);
        foreach (var field in draft.Conflicts.ToList())
        {
            // One conflict at a time: the changeset's value first, then what was published meanwhile.
            var published = BaseOf(p, part)[field];
            var moved = draft.Theirs.Remove(field, out var theirs);
            if (!moved)
            {
                draft.FromPublish.Remove(field);
            }
            var value = mine ? draft.Changed[field] : moved ? theirs : published;
            draft.Changed[field] = value;
            if (value == published)
            {
                draft.Changed.Remove(field);
                draft.Settle(field);
            }
        }
        if (slot is null && draft.Changed.Count == 0 && p.Published is not null)
        {
            p.Shared = null;
        }
        return null;
    }

    /// <summary>
    /// drafts.discard: the layer's draft of one part (<paramref name="part"/>) or of every part with something to lose
    /// (changed fields or conflicts; in a changeset, any draft of a published part). A part the entry doesn't have is
    /// <c>badInput</c>; nothing to discard is <c>draft</c>. A changeset's draft goes; the shared draft of a published part
    /// goes, an unpublished part's is emptied (it stays an unpublished part without changes). Published state doesn't change.
    /// </summary>
    public string? Discard(int? slot, int entry, int? part)
    {
        if (slot is { } c && Slots[c].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        var e = Entries[entry];
        if (part is { } named && !e.Parts[named].Exists)
        {
            return "badInput";
        }
        var parts = (part is { } one ? [one] : Enumerable.Range(0, 3)).Where(i =>
        {
            var p = e.Parts[i];
            var draft = slot is { } s ? p.Changesets.GetValueOrDefault(s) : p.Shared;
            return draft is not null && (draft.Changed.Count > 0 || draft.Conflicts.Count > 0 || (slot is not null && p.Published is not null));
        }).ToList();
        if (parts.Count == 0)
        {
            return "draft";
        }
        foreach (var i in parts)
        {
            Wrote(entry, i, slot);
            var p = e.Parts[i];
            if (slot is { } s)
            {
                p.Changesets.Remove(s);
            }
            else
            {
                p.Shared = p.Published is null ? new Draft() : null;
            }
        }
        return null;
    }

    /// <summary>
    /// drafts.checkpoint: refused where the layer drafts neither the invariant part nor the variant, and for a foreign entry.
    /// It saves versions of the drafts and leaves them as they are, so nothing else in the model changes.
    /// </summary>
    public string? Checkpoint(int? slot, int entry, int part)
    {
        if (slot is { } c && Slots[c].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        if (new[] { 0, part }.All(i => (slot is { } s ? Entries[entry].Parts[i].Changesets.GetValueOrDefault(s) : Entries[entry].Parts[i].Shared) is null))
        {
            return "draft";
        }
        return Foreign.Contains(entry) ? Limited : null;
    }

    /// <summary>changesets.update: a scheduled, failed or closed changeset keeps its title.</summary>
    public string? Rename(int slot) => Slots[slot].State == SlotState.Open ? null : "changesetNotOpen";

    /// <summary>
    /// changesets.addEntry with move: every part that is published or drafted (shared, or in the changeset) and that the
    /// changeset doesn't draft yet forks from the shared draft (its changes and conflicts) into the changeset, and the
    /// shared draft is discarded as <see cref="Discard"/> does. A changeset that records the entry's delete can't draft it.
    /// </summary>
    /// <summary>A throwaway entry made in a changeset: only an open one takes it, and nothing the model tracks changes.</summary>
    public string? CreateIn(int slot) => Slots[slot].State != SlotState.Open ? "changesetNotOpen" : null;

    /// <summary>
    /// A shared-draft-only throwaway note (outside the model) whose deletion is recorded in the changeset, with its
    /// changed shared draft part: en (1) for the property programs' note.
    /// </summary>
    public void SharedOnlyDeletedIn(int slot, int part)
    {
        if (Slots[slot].State == SlotState.Open)
        {
            Slots[slot].SharedOnlyTakenDownParts.Add(part);
        }
    }

    public string? MoveIn(int slot, int entry)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        var e = Entries[entry];
        var parts = Enumerable.Range(0, 3).Where(i => e.Parts[i].Published is not null || e.Parts[i].Shared is not null || e.Parts[i].Changesets.ContainsKey(slot)).ToList();
        if (parts.Count > 0 && (e.DeletedIn.Contains(slot) || e.UnpublishedIn.Contains(slot) || parts.Any(i => e.UnpublishedPartsIn.Contains((slot, i)))))
        {
            return "badInput";
        }
        foreach (var i in parts)
        {
            var p = e.Parts[i];
            if (p.Changesets.ContainsKey(slot))
            {
                continue;
            }
            p.Changesets[slot] = p.Shared?.Clone() ?? new Draft();
            Wrote(entry, i, slot);
            if (p.Shared is not null)
            {
                Wrote(entry, i, null);
                p.Shared = p.Published is null ? new Draft() : null;
            }
        }
        return null;
    }

    /// <summary>
    /// changesets.removeEntry with move: each part's draft in the changeset goes into the shared draft. A field only one of them changed is
    /// that one's (with its conflict); one both changed to different values keeps the shared draft's, in conflict with the changeset's, which
    /// is refused where the shared draft has a conflict on it already, or the changeset's draft has another changeset's value for it. What the changeset
    /// records of the entry (a delete, restore, unpublish or end time) is dropped.
    /// </summary>
    public string? MoveOut(int slot, int entry)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        var e = Entries[entry];
        if (e.Deleted)
        {
            return "entryDeleted";
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        var parts = Enumerable.Range(0, 3).Where(i => e.Parts[i].Changesets.ContainsKey(slot)).ToList();
        if (parts.Any(i => e.Parts[i].Changesets[slot].Changed.Any(f =>
            e.Parts[i].Shared is { } shared && shared.Changed.TryGetValue(f.Key, out var held) && ThreeValues(shared, e.Parts[i].Changesets[slot], f.Key, held == f.Value))))
        {
            return "fieldConflict";
        }
        foreach (var i in parts)
        {
            var p = e.Parts[i];
            var moved = p.Changesets[slot];
            p.Changesets.Remove(slot);
            Wrote(entry, i, slot);
            var saves = p.Published is null && p.Shared is null;
            var into = p.Shared ?? new Draft();
            foreach (var (field, value) in moved.Changed)
            {
                if (!into.Changed.TryGetValue(field, out var held))
                {
                    into.Changed[field] = value;
                    CarryPublished(moved, into, field);
                    if (moved.Theirs.TryGetValue(field, out var theirs))
                    {
                        into.Theirs[field] = theirs;
                    }
                    saves = true;
                }
                else if (held != value)
                {
                    into.Theirs[field] = value;
                    CarryPublished(moved, into, field);
                    saves = true;
                }
                else if (moved.Theirs.TryGetValue(field, out var kept) && !into.Theirs.ContainsKey(field))
                {
                    into.Theirs[field] = kept;
                    CarryPublished(moved, into, field);
                    saves = true;
                }
            }
            if (saves)
            {
                p.Shared = into;
                Wrote(entry, i, null);
            }
        }
        e.DeletedIn.Remove(slot);
        e.RestoredIn.Remove(slot);
        e.UnpublishedIn.Remove(slot);
        e.UnpublishedPartsIn.RemoveWhere(p => p.Slot == slot);
        foreach (var p in e.Parts)
        {
            p.PublishUntilIn.Remove(slot);
        }
        return null;
    }

    /// <summary>Whether a merge of a field both drafts change would have a value too many: the shared draft has room for one beside its own.</summary>
    private static bool ThreeValues(Draft shared, Draft moved, string field, bool same) =>
        same
            ? moved.Theirs.TryGetValue(field, out var kept) && shared.Conflicts.Contains(field) && !(shared.Theirs.TryGetValue(field, out var other) && other == kept)
            : shared.Conflicts.Contains(field) || moved.Theirs.ContainsKey(field);

    private static void CarryPublished(Draft from, Draft into, string field)
    {
        if (from.FromPublish.Contains(field))
        {
            into.FromPublish.Add(field);
        }
    }

    /// <summary>The values kept in conflict from changesets, wherever a draft of the part has them.</summary>
    public IReadOnlySet<(int Entry, int Part, string Field, string? Value)> KeptValues() =>
        Entries.SelectMany((e, entry) => e.Parts.SelectMany((p, part) => p.Changesets.Values.Append(p.Shared).OfType<Draft>()
            .SelectMany(d => d.Theirs.Select(t => (entry, part, t.Key, t.Value))))).ToHashSet();

    /// <summary>What a changeset has written of an entry: its drafts' values, and those kept in conflict there.</summary>
    public IReadOnlySet<(int Part, string Field, string? Value)> Written(int entry, int? slot) =>
        Entries[entry].Parts.SelectMany((p, part) => (slot is { } c ? p.Changesets.GetValueOrDefault(c) : p.Shared) is { } draft
            ? draft.Changed.Concat(draft.Theirs).Select(v => (part, v.Key, v.Value)) : []).ToHashSet();

    // Changes to published state.

    private static bool Pending(Part part, Draft? draft) => draft is not null && (draft.Changed.Count > 0 || part.Published is null);

    /// <summary>Validates publishing these drafts of one entry: the problem's reason, or null.</summary>
    private static string? Validate(Entry entry, bool deleted, IReadOnlyList<(int Part, Draft Draft)> publish, Func<int, Dictionary<string, string?>> view)
    {
        if (publish.Count == 0)
        {
            return null;
        }
        if (deleted)
        {
            return "entryDeleted";
        }
        if (publish.Any(p => p.Draft.Conflicts.Count > 0))
        {
            return "fieldConflict";
        }
        if (publish.Any(p => p.Part > 0) && entry.Parts[0].Published is null && publish.All(p => p.Part != 0))
        {
            return "invariantNotPublished";
        }
        if (publish.Any(p => p.Part > 0 && string.IsNullOrEmpty(view(p.Part)["heading"])))
        {
            return "requiredMissing";
        }
        return null;
    }

    /// <summary>Publishes drafts of an entry and rebases the part's other drafts onto the new version.</summary>
    private void Apply(int entry, IReadOnlyList<(int Part, Draft Draft)> publish, int? slot)
    {
        var e = Entries[entry];
        foreach (var (index, draft) in publish)
        {
            var p = e.Parts[index];
            var oldBase = BaseOf(p, index);
            var newBase = new Dictionary<string, string?>(oldBase, StringComparer.Ordinal);
            foreach (var (f, v) in draft.Changed)
            {
                newBase[f] = v;
            }
            p.Published = newBase;
            p.LastPublished = null;
            p.History.Add(new(newBase, StringComparer.Ordinal));
            if (slot is null)
            {
                p.Shared = null;
            }
            else
            {
                p.Changesets.Remove(slot.Value);
            }
            var others = new List<(int? Slot, Draft Draft)>();
            if (slot is not null && p.Shared is not null)
            {
                others.Add((null, p.Shared));
            }
            others.AddRange(p.Changesets.Select(d => ((int?)d.Key, d.Value)));
            foreach (var (other, d) in others)
            {
                foreach (var field in d.Changed.Keys.ToList())
                {
                    if (d.Changed[field] == newBase[field])
                    {
                        d.FromPublish.Remove(field);
                        if (!d.Theirs.ContainsKey(field))
                        {
                            d.Changed.Remove(field);
                        }
                    }
                    else if (oldBase[field] != newBase[field])
                    {
                        d.FromPublish.Add(field); // beside a changeset's value kept there
                    }
                }
                if (other is null && d.Changed.Count == 0)
                {
                    p.Shared = null;
                }
            }
        }
    }

    private List<(int Part, Draft Draft)> SharedPending(int entry) =>
        [.. Enumerable.Range(0, 3).Select(i => (i, Entries[entry].Parts[i])).Where(x => Pending(x.Item2, x.Item2.Shared)).Select(x => (x.i, x.Item2.Shared!))];

    private List<(int Part, Draft Draft)> ChangesetPending(int entry, int slot, NoteModel? beforeDue = null) =>
        [.. Enumerable.Range(0, 3).Select(i => (i, Entries[entry].Parts[i])).Where(x => Pending((beforeDue ?? this).Entries[entry].Parts[x.i], x.Item2.Changesets.GetValueOrDefault(slot)))
            .Select(x => (x.i, x.Item2.Changesets[slot]))];

    private bool ChangesetTouches(int entry, int slot) =>
        Entries[entry].DeletedIn.Contains(slot) || Entries[entry].RestoredIn.Contains(slot) || Entries[entry].UnpublishedIn.Contains(slot)
        || Entries[entry].UnpublishedPartsIn.Any(p => p.Slot == slot)
        || Entries[entry].Parts.Any(p => p.Changesets.ContainsKey(slot) || p.PublishUntilIn.ContainsKey(slot));

    /// <summary>
    /// Validates publishing a changeset at <paramref name="at"/> (now when omitted), over this model: the first problem in
    /// entry id order, or null. With <paramref name="timeline"/> the validation is the scheduled simulation at its
    /// <paramref name="at"/>: end times at or before it have ended their content there, so they aren't live for the checks.
    /// <paramref name="beforeDue"/> is the state before the moment's takedowns. What the changeset publishes is decided
    /// from it, before those takedowns.
    /// </summary>
    public string? ValidateChangeset(int slot, int? at = null, bool timeline = false, NoteModel? beforeDue = null)
    {
        var publishAt = at ?? Now;
        var trial = Clone();
        trial.ApplyChangeset(slot, beforeDue);
        if (timeline)
        {
            trial.EndTimesAt(publishAt);
        }
        if (Enumerable.Range(0, Entries.Length).Any(e => (Entries[e].UnpublishedIn.Contains(slot) || Entries[e].UnpublishedPartsIn.Any(p => p.Slot == slot))
            && Entries[e].Parts.Any(p => p.PublishUntilIn.ContainsKey(slot))))
        {
            Counts["changesetUnpublishAndUntil"] = Counts.GetValueOrDefault("changesetUnpublishAndUntil") + 1;
        }
        foreach (var entry in IdOrder)
        {
            if (!ChangesetTouches(entry, slot))
            {
                continue;
            }
            // A changeset that records the entry's restore publishes its drafts with the restore.
            var deleted = Entries[entry].Deleted && !Entries[entry].RestoredIn.Contains(slot);
            if (Validate(Entries[entry], deleted, ChangesetPending(entry, slot, beforeDue), p => View(entry, p, slot)) is { } problem)
            {
                return problem;
            }
            if (trial.RequiredReferenceProblem(entry) is { } required)
            {
                return required;
            }
            if (ChangesetPending(entry, slot, beforeDue).Count > 0 && TargetLanguageProblem(trial, entry) is { } targetLanguage)
            {
                AddCount(targetLanguage);
                return targetLanguage;
            }
            // A passed time can't go live again: publishing now is refused with publishUntilPassed, as the publisher
            // refuses it, before the refusals of the unpublish it would cause (a referrer, live children, a mount).
            for (var part = 1; part < 3; part++)
            {
                if (trial.LiveIn(entry, part) && trial.EffectiveEnd(entry, part) is { } end && end <= publishAt)
                {
                    AddCount("publishUntilPassed");
                    return "publishUntilPassed";
                }
            }
            // At a due moment the state may already have lost the entry's last variant to an end time that a live
            // referrer refuses; a changeset that takes the entry down on the stored state still can't.
            var wasLive = Enumerable.Range(1, 2).Any(part => LiveIn(entry, part))
                || (beforeDue is not null && Enumerable.Range(1, 2).Any(part => beforeDue.LiveIn(entry, part)));
            var takesDown = Entries[entry].UnpublishedIn.Contains(slot) || Entries[entry].DeletedIn.Contains(slot)
                || Enumerable.Range(1, 2).Any(part => Entries[entry].UnpublishedPartsIn.Contains((slot, part)));
            if (takesDown && wasLive && trial.ReferrerProblem(trial, entry) is { } lost)
            {
                return lost;
            }
            foreach (var part in Enumerable.Range(0, 3))
            {
                if (trial.Entries[entry].Parts[part].Published is not null
                    && Entries[entry].Parts[part].PublishUntilIn.TryGetValue(slot, out var until) && until is { } untilAt
                    && trial.EndSetProblem(entry, part, untilAt) is { } timed)
                {
                    AddCount(timed);
                    return timed;
                }
            }
            // Rule 8 guards publishing and setting an end time (and moves, which a note doesn't have), and an unpublish
            // that leaves the entry live in another language; an entry the changeset only holds without changing its
            // published fields doesn't gain a conflict.
            var changesetPublish = ChangesetPending(entry, slot, beforeDue);
            // A time the changeset sets or clears is kept on a part that isn't live too, while any part of the entry is
            // live, so it counts as setting an end time whatever part it names.
            var changesetTime = Enumerable.Range(0, 3).Any(p => Entries[entry].Parts[p].PublishUntilIn.ContainsKey(slot))
                && Enumerable.Range(0, 3).Any(p => trial.Entries[entry].Parts[p].Published is not null);
            var leavesLive = Enumerable.Range(1, 2).Any(part => trial.LiveIn(entry, part));
            // An unpublish of a language that isn't live takes nothing down.
            var changesetUnpublishes = leavesLive && Enumerable.Range(1, 2).Any(part => Entries[entry].Parts[part].Published is not null
                && (Entries[entry].UnpublishedIn.Contains(slot) || Entries[entry].UnpublishedPartsIn.Contains((slot, part))));
            if ((changesetPublish.Count > 0 || changesetTime || changesetUnpublishes) && trial.PublishUntilConflictProblem(entry) is { } conflict)
            {
                AddCount(conflict);
                return conflict;
            }
        }
        return null;
    }

    private void ApplyChangeset(int slot, NoteModel? beforeDue = null)
    {
        foreach (var entry in IdOrder)
        {
            var e = Entries[entry];
            var restore = e.RestoredIn.Contains(slot);
            if (e.DeletedIn.Contains(slot))
            {
                // A delete takes every published part down (the changeset has no drafts of the entry); a restore
                // recorded beside it, of an entry deleted meanwhile, wins: restored, with nothing published.
                if (!e.Deleted)
                {
                    TakeDown(entry, delete: true);
                }
                else if (restore)
                {
                    e.Deleted = false;
                }
            }
            else
            {
                if (restore)
                {
                    e.Deleted = false;
                }
                Apply(entry, ChangesetPending(entry, slot, beforeDue), slot);
            }
            var deletedHere = e.DeletedIn.Contains(slot);
            var takenDown = new HashSet<int>();
            if (!deletedHere && e.UnpublishedIn.Contains(slot))
            {
                // An unpublish takes every published part down (its drafts are forbidden in the changeset). A part
                // already unpublished wasn't taken down, and a time on it still applies as for any other change.
                for (var i = 0; i < 3; i++)
                {
                    if (e.Parts[i].Published is null)
                    {
                        continue;
                    }
                    takenDown.Add(i);
                    TakeDownOne(e.Parts[i]);
                }
            }
            if (!deletedHere)
            {
                // An unpublish of one language takes only that variant down.
                for (var i = 1; i < 3; i++)
                {
                    if (e.UnpublishedPartsIn.Contains((slot, i)) && e.Parts[i].Published is not null)
                    {
                        takenDown.Add(i);
                        TakeDownOne(e.Parts[i]);
                    }
                }
            }
            // A part that isn't live keeps the time for its next publish, while any part of the entry is live.
            var anyLive = e.Parts.Any(p => p.Published is not null);
            for (var i = 0; i < 3; i++)
            {
                var part = e.Parts[i];
                if (!deletedHere && !takenDown.Contains(i))
                {
                    if (anyLive && part.PublishUntilIn.TryGetValue(slot, out var until))
                    {
                        part.PublishUntil = until;
                        part.PublishUntilFailure = null;
                        part.PublishUntilAttempts = 0;
                        part.PublishUntilRetryAt = null;
                    }
                }
                part.PublishUntilIn.Remove(slot);
                part.Changesets.Remove(slot);
            }
            e.RestoredIn.Remove(slot);
            e.DeletedIn.Remove(slot);
            e.UnpublishedIn.Remove(slot);
            e.UnpublishedPartsIn.RemoveWhere(p => p.Slot == slot);
        }
        DropLeases(slot);
        Slots[slot].SharedOnlyTakenDownParts.Clear();
        Slots[slot].State = SlotState.Open;
    }

    private IEnumerable<int> ScheduledInOrder() =>
        Enumerable.Range(0, Slots.Length).Where(s => Slots[s].State == SlotState.Scheduled).OrderBy(s => Slots[s].DueTime).ThenBy(s => s);

    /// <summary>
    /// Takes down the parts whose end time has passed at <paramref name="at"/>, clearing their times. With
    /// <paramref name="changingSlot"/>, a part whose end is exactly at <paramref name="at"/> and whose end time that
    /// changeset sets or clears is the later will and stays up.
    /// </summary>
    public void EndTimesAt(int at, int? changingSlot = null)
    {
        foreach (var e in Entries)
        {
            if (e.Deleted)
            {
                continue;
            }
            var whole = e.Parts[0].Published is not null && e.Parts[0].PublishUntil is { } w && w <= at
                && !(changingSlot is { } wholeSlot && e.Parts[0].PublishUntilIn.ContainsKey(wholeSlot) && w == at);
            for (var i = 0; i < e.Parts.Length; i++)
            {
                var part = e.Parts[i];
                if (part.Published is null)
                {
                    continue;
                }
                var own = i > 0 && part.PublishUntil is { } ownEnd && ownEnd <= at
                    && !(changingSlot is { } ownSlot && e.Parts[i].PublishUntilIn.ContainsKey(ownSlot) && ownEnd == at);
                if (whole || own)
                {
                    part.LastPublished = part.Published;
                    part.Published = null;
                    part.PublishUntil = null;
                    part.PublishUntilFailure = null;
                    part.PublishUntilAttempts = 0;
                    part.PublishUntilRetryAt = null;
                    part.Shared ??= new Draft();
                }
            }
            if (whole)
            {
                foreach (var part in e.Parts)
                {
                    part.PublishUntil = null;
                    part.PublishUntilFailure = null;
                    part.PublishUntilAttempts = 0;
                    part.PublishUntilRetryAt = null;
                }
            }
        }
    }

    /// <summary>The moment a part is due for a worker run at <paramref name="now"/>, or null when not due by then.</summary>
    private static int? DueMoment(Part part, int now)
    {
        if (part.Published is null || part.PublishUntil is not { } at)
        {
            return null;
        }
        if (part.PublishUntilFailure is not null && part.PublishUntilRetryAt is { } retry)
        {
            return retry <= now ? retry : null;
        }
        return at <= now ? at : null;
    }

    /// <summary>The due rows at or before <paramref name="moment"/>, one per part whose own time is due (empty locale is the invariant part).</summary>
    private List<(int Entry, string Locale)> DueRowsAt(int moment, int now)
    {
        var due = new List<(int, string)>();
        for (var e = 0; e < Entries.Length; e++)
        {
            if (Entries[e].Deleted)
            {
                continue;
            }
            var parts = Entries[e].Parts;
            for (var i = 0; i < 3; i++)
            {
                if (parts[i].Published is not null && DueMoment(parts[i], now) is { } at && at <= moment)
                {
                    due.Add((e, PartLocales[i]));
                }
            }
        }
        return due;
    }

    /// <summary>Expands due rows to the parts that come down: an invariant row ends every live part, a variant row only itself.</summary>
    private HashSet<(int Entry, int Part)> ExpandDueRows(IEnumerable<(int Entry, string Locale)> rows)
    {
        var due = new HashSet<(int, int)>();
        foreach (var group in rows.GroupBy(r => r.Entry))
        {
            var parts = Entries[group.Key].Parts;
            if (group.Any(r => r.Locale == ""))
            {
                for (var i = 0; i < 3; i++)
                {
                    if (parts[i].Published is not null)
                    {
                        due.Add((group.Key, i));
                    }
                }
            }
            else
            {
                foreach (var row in group)
                {
                    var index = Array.IndexOf(PartLocales, row.Locale);
                    if (index > 0 && parts[index].Published is not null)
                    {
                        due.Add((group.Key, index));
                    }
                }
            }
        }
        return due;
    }

    /// <summary>
    /// Whether the changeset still holds this part's end time in <paramref name="state"/>: it is scheduled, sets or clears
    /// the part's end time and comes due at or before that old end time. Backoff leaves it scheduled, so it still holds.
    /// </summary>
    private bool ChangesetHoldsLocale(NoteModel state, int entry, string locale, int slot)
    {
        if (Array.IndexOf(PartLocales, locale) is not (var index and >= 0) || state.Slots[slot].State != SlotState.Scheduled)
        {
            return false;
        }
        var part = state.Entries[entry].Parts[index];
        return part.PublishUntil is { } until && state.Slots[slot].DueTime <= until && part.PublishUntilIn.ContainsKey(slot);
    }

    /// <summary>Takes down exactly the due parts at a moment, clearing their times: the worker's candidate, before keeping what live content needs.</summary>
    private void EndDueAt(IReadOnlySet<(int Entry, int Part)> due)
    {
        foreach (var (e, i) in due)
        {
            var part = Entries[e].Parts[i];
            if (part.Published is null)
            {
                continue;
            }
            part.LastPublished = part.Published;
            part.Published = null;
            part.PublishUntil = null;
            part.PublishUntilFailure = null;
            part.PublishUntilAttempts = 0;
            part.PublishUntilRetryAt = null;
            part.Shared ??= new Draft();
        }
    }

    /// <summary>
    /// The rule for what comes down when end times are due: everything due comes down unless something that stays
    /// live needs it. Only the parts live content actually needs in its fallback chain stay up, restored from
    /// <paramref name="before"/>; the model states the rule, it doesn't try subsets.
    /// </summary>
    private void KeepWhatLiveNeeds(NoteModel before, IReadOnlySet<(int Entry, int Part)> due, Dictionary<(int Entry, int Part), string> refused)
    {
        bool changed;
        do
        {
            changed = false;
            foreach (var entry in IdOrder)
            {
                if (Entries[entry].Deleted)
                {
                    continue;
                }
                for (var part = 1; part < 3; part++)
                {
                    if (!LiveIn(entry, part) || TargetOf(entry) is not { } target || target == entry || Available(target, part))
                    {
                        continue;
                    }
                    var chain = part == 2 ? new[] { 2, 1 } : new[] { part };
                    changed |= Restore(before, target, chain, due, refused);
                }
            }
        }
        while (changed);
    }

    private bool Restore(NoteModel before, int target, IReadOnlyList<int> chain, IReadOnlySet<(int Entry, int Part)> due,
        Dictionary<(int Entry, int Part), string> refused)
    {
        var original = before.Entries[target];
        if (original.Parts[0].Published is null)
        {
            return false;
        }
        var restored = false;
        if (due.Contains((target, 0)) && original.Parts[0].Published is not null)
        {
            if (Entries[target].Parts[0].Published is null)
            {
                Entries[target].Parts[0] = original.Parts[0].Clone();
                refused[(target, 0)] = "referenced";
                restored = true;
            }
            else
            {
                // A changeset published the part at the same moment while content still needs the entry: the old end
                // time still stands, so the changeset fails publishUntilPassed as the publisher does.
                KeepEnd(Entries[target].Parts[0], original.Parts[0]);
            }
        }
        if (!chain.Any(i => Entries[target].Parts[i].Published is not null))
        {
            foreach (var i in chain)
            {
                if (due.Contains((target, i)) && original.Parts[i].Published is not null)
                {
                    Entries[target].Parts[i] = original.Parts[i].Clone();
                    refused[(target, i)] = "referenced";
                    restored = true;
                    break;
                }
            }
        }
        else
        {
            foreach (var i in chain.Where(i => due.Contains((target, i))))
            {
                KeepEnd(Entries[target].Parts[i], original.Parts[i]);
            }
        }
        return restored;

        static void KeepEnd(Part current, Part original)
        {
            if (current.Published is not null && current.PublishUntil is null && original.PublishUntil is { } until)
            {
                current.PublishUntil = until;
                current.PublishUntilFailure = original.PublishUntilFailure;
                current.PublishUntilAttempts = original.PublishUntilAttempts;
                current.PublishUntilRetryAt = original.PublishUntilRetryAt;
            }
        }
    }

    private static int BackoffSeconds(int attempts) => Math.Min(3600, 30 * (1 << Math.Min(10, Math.Max(0, attempts - 1))));

    /// <summary>
    /// Processes all due work at or before <paramref name="now"/> by the rule, going through its moments in time order:
    /// at each moment due end times come down unless something that stays live needs them, then changesets due there run.
    /// A failure is recorded at the end of the run only for what is still refused.
    /// </summary>
    public void RunDue(int now)
    {
        var last = int.MinValue;
        var moments = 0;
        var refusedAt = new Dictionary<(int Entry, int Part), string>();
        while (true)
        {
            var candidates = new SortedSet<int>();
            for (var slot = 0; slot < Slots.Length; slot++)
            {
                if (Slots[slot].State == SlotState.Scheduled && Slots[slot].DueTime <= now && Slots[slot].DueTime > last)
                {
                    candidates.Add(Slots[slot].DueTime);
                }
            }
            for (var e = 0; e < Entries.Length; e++)
            {
                if (Entries[e].Deleted)
                {
                    continue;
                }
                for (var i = 0; i < Entries[e].Parts.Length; i++)
                {
                    if (!refusedAt.ContainsKey((e, i)) && DueMoment(Entries[e].Parts[i], now) is { } moment && moment <= now && moment > last)
                    {
                        candidates.Add(moment);
                    }
                }
            }
            if (candidates.Count == 0)
            {
                break;
            }
            var next = candidates.Min;
            moments++;
            ProcessMoment(next, now, refusedAt);
            last = next;
        }
        if (moments > 1)
        {
            Counts["downtimeMoments"] = Counts.GetValueOrDefault("downtimeMoments") + moments;
        }

        // What is still due after every moment has run is refused: record its problem and backoff once.
        var refusedEntries = new HashSet<int>();
        foreach (var ((entry, part), reason) in refusedAt)
        {
            var p = Entries[entry].Parts[part];
            if (p.Published is null || p.PublishUntil is not { } own || own > now)
            {
                continue;
            }
            p.PublishUntilFailure = reason;
            p.PublishUntilAttempts++;
            p.PublishUntilRetryAt = now + BackoffSeconds(p.PublishUntilAttempts);
            refusedEntries.Add(entry);
        }
        Counts["takedownRefused"] = Counts.GetValueOrDefault("takedownRefused") + refusedEntries.Count;
    }

    private void ProcessMoment(int moment, int now, Dictionary<(int Entry, int Part), string> refusedAt)
    {
        var slots = Enumerable.Range(0, Slots.Length).Where(s => Slots[s].State == SlotState.Scheduled && Slots[s].DueTime == moment).OrderBy(s => s).ToList();
        // A part refused earlier in this run stays up at later moments with no changeset due, so its past end time is
        // still seen. A changeset due at the moment considers all due parts again, as the worker's joint moment does.
        var rawRows = DueRowsAt(moment, now)
            .Where(row => slots.Count > 0 || !refusedAt.ContainsKey((row.Entry, Array.IndexOf(PartLocales, row.Locale))))
            .ToList();
        var allDue = ExpandDueRows(rawRows);
        var dueEntries = allDue.Select(k => k.Entry).Distinct().ToList();
        if (dueEntries.Count > 1)
        {
            Counts["sameMomentEntries"] = Counts.GetValueOrDefault("sameMomentEntries") + 1;
            var mutual = dueEntries.Any(a => dueEntries.Any(b => b != a && TargetOf(a) == b && TargetOf(b) == a));
            if (mutual)
            {
                Counts["sameMomentMutualRequirements"] = Counts.GetValueOrDefault("sameMomentMutualRequirements") + 1;
            }
        }
        if (allDue.GroupBy(k => k.Entry).Any(g => g.Count() > 1 && g.Any(x => x.Part > 0 && g.Any(y => y.Part > 0 && x.Part != y.Part))))
        {
            Counts["sameMomentLanguages"] = Counts.GetValueOrDefault("sameMomentLanguages") + 1;
        }
        if (slots.Count > 0 && allDue.Count > 0)
        {
            Counts["sameMomentChangeset"] = Counts.GetValueOrDefault("sameMomentChangeset") + 1;
        }
        if (allDue.Count == 0 && slots.Count == 0)
        {
            return;
        }
        var original = Clone();
        var failed = new HashSet<int>();
        while (true)
        {
            var work = original.Clone();
            var savers = rawRows.Select(row => Enumerable.Range(0, Slots.Length)
                .Where(s => !failed.Contains(s) && ChangesetHoldsLocale(original, row.Entry, row.Locale, s)).ToList()).ToList();
            var due = ExpandDueRows(rawRows.Where((row, i) => savers[i].Count == 0));
            var before = work.Clone();
            work.EndDueAt(due);
            var succeeded = new List<int>();
            var touchedBySlot = new Dictionary<int, List<int>>();
            foreach (var slot in slots)
            {
                if (failed.Contains(slot))
                {
                    work.Slots[slot].State = SlotState.Failed;
                    continue;
                }
                var touched = Enumerable.Range(0, Entries.Length).Where(e => work.ChangesetTouches(e, slot)).ToList();
                if (work.ValidateChangeset(slot, moment, beforeDue: original) is null)
                {
                    work.ApplyChangeset(slot, original);
                    succeeded.Add(slot);
                    touchedBySlot[slot] = touched;
                }
                else
                {
                    work.Slots[slot].State = SlotState.Failed;
                }
            }
            // A changeset that failed didn't set or clear the end time, so what it would have saved still comes down.
            var failedSaved = ExpandDueRows(rawRows.Where((row, i) => savers[i].Count > 0 && !savers[i].Any(succeeded.Contains)));
            if (failedSaved.Count > 0)
            {
                work.EndDueAt(failedSaved);
                due.UnionWith(failedSaved);
            }
            var refused = new Dictionary<(int Entry, int Part), string>();
            work.KeepWhatLiveNeeds(before, due, refused);
            // The changeset is judged on the state after the takedowns that stay and what still-live content needs kept up.
            var violating = succeeded.FirstOrDefault(slot =>
                touchedBySlot[slot].Any(entry => !work.Entries[entry].Deleted &&
                    Enumerable.Range(1, 2).Any(part => work.LiveIn(entry, part) && work.EffectiveEnd(entry, part) is { } end && end <= moment)), -1);
            if (violating >= 0)
            {
                failed.Add(violating);
                AddCount("publishUntilPassed");
                continue;
            }
            foreach (var (key, value) in work.Counts)
            {
                Counts[key] = Counts.GetValueOrDefault(key) + value;
            }
            Entries = work.Entries;
            Slots = work.Slots;
            foreach (var (key, reason) in refused)
            {
                refusedAt[key] = reason;
            }
            var after = due.Where(k => !refused.ContainsKey(k)).Select(k => k.Entry).Distinct().Count();
            Counts["takedown"] = Counts.GetValueOrDefault("takedown") + after;
            if (refused.Count > 0)
            {
                Counts["partialLanguages"] = Counts.GetValueOrDefault("partialLanguages") + (refused.Keys.Select(k => k.Entry).Distinct().Count(e => due.Any(d => d.Entry == e && d.Part > 0)));
            }
            return;
        }
    }

    private static bool RetryDue(Part part, int now) => part.PublishUntilFailure is null || part.PublishUntilRetryAt is not { } retry || retry <= now;

    /// <summary>
    /// Refuses a change that would break a scheduled changeset: each, in due order, validated with the change
    /// (<paramref name="with"/>) and without it. One failing only with the change is broken by it.
    /// </summary>
    private string? Guard(IEnumerable<int> scheduled, NoteModel with, NoteModel without)
    {
        foreach (var slot in scheduled)
        {
            with.EndTimesAt(Slots[slot].DueTime, slot);
            without.EndTimesAt(Slots[slot].DueTime, slot);
            var problem = with.ValidateChangeset(slot, Slots[slot].DueTime, timeline: true);
            var before = without.ValidateChangeset(slot, Slots[slot].DueTime, timeline: true);
            if (problem is not null && before is null)
            {
                return "breaksScheduled";
            }
            if (problem is null)
            {
                with.ApplyChangeset(slot);
            }
            if (before is null)
            {
                without.ApplyChangeset(slot);
            }
        }
        return null;
    }

    /// <summary>Runs a change to published state: validates it, checks the scheduled changesets, then applies it here.</summary>
    private string? Change(Func<NoteModel, string?> validate, Action<NoteModel> apply, IEnumerable<int>? scheduled = null, Func<string?>? limits = null)
    {
        if (validate(this) is { } problem)
        {
            return problem;
        }
        var with = Clone();
        apply(with);
        if (Guard(scheduled ?? [.. ScheduledInOrder()], with, Clone()) is { } broken)
        {
            AddCount(broken);
            return broken;
        }
        if (limits?.Invoke() is { } refused)
        {
            return refused;
        }
        apply(this);
        return null;
    }

    public string? PublishEntry(int entry) => PublishTogether(entry, null);

    /// <summary>
    /// <c>entries.publish</c>, optionally setting the whole entry's end time with it (an offset from the clock; one that isn't later is
    /// refused), and with others, whose times it leaves: each entry has the refusal it would have alone beside the rest, the first of
    /// them in the order given is the answer's reason, and only without any do they all go live.
    /// </summary>
    public string? PublishTogether(int entry, int? offset, params int[] with)
    {
        if (offset is <= 0)
        {
            return "badInput";
        }
        int[] all = [entry, .. with.Where(e => e != entry).Distinct()];
        var until = offset is { } o ? Now + o : (int?)null;
        var ends = until is not null && !Entries[entry].Deleted && Entries[entry].Parts[0].PublishUntil != until;
        // An entry with nothing to publish and no time to set isn't validated again.
        var changed = all.Where(e => !Entries[e].Deleted && (SharedPending(e).Count > 0 || (e == entry && ends))).ToList();
        var after = Clone();
        Write(after);
        string? Problem(int e)
        {
            if (Entries[e].Deleted)
            {
                return "entry";
            }
            if (Foreign.Contains(e))
            {
                return Limited;
            }
            return !changed.Contains(e) ? null
                : Validate(Entries[e], false, SharedPending(e), p => View(e, p, null))
                    ?? CheckPublishedChange(after, e, e == entry && ends ? 0 : null, e == entry && ends ? until : null, publishing: SharedPending(e).Count > 0);
        }
        if (all.Select(Problem).FirstOrDefault(p => p is not null) is { } problem)
        {
            AddCount(problem);
            return problem;
        }
        if (changed.Count == 0)
        {
            return null;
        }
        if (Guard(ScheduledInOrder(), after, Clone()) is { } broken)
        {
            AddCount(broken);
            return broken;
        }
        Write(this);
        return null;

        void Write(NoteModel model)
        {
            foreach (var e in changed)
            {
                model.Apply(e, model.SharedPending(e), null);
            }
            if (ends)
            {
                var part = model.Entries[entry].Parts[0];
                part.PublishUntil = until;
                part.PublishUntilFailure = null;
                part.PublishUntilAttempts = 0;
                part.PublishUntilRetryAt = null;
            }
        }
    }

    /// <summary>Rules 7 and 8 for a change applied now: required references, the target-language mark when parts publish, the time set at its moment, then end relations.</summary>
    private string? CheckPublishedChange(NoteModel after, int entry, int? timePart, int? time, bool publishing = false)
    {
        if (after.RequiredReferenceProblem(entry) is { } required)
        {
            return required;
        }
        if (publishing && TargetLanguageProblem(after, entry) is { } targetLanguage)
        {
            return targetLanguage;
        }
        // A passed end time can't go live again by a publish at now, even when only another part's time is being set,
        // and is reported before the refusals of the unpublish it would cause.
        for (var livePart = 1; livePart < 3; livePart++)
        {
            if (after.LiveIn(entry, livePart) && after.EffectiveEnd(entry, livePart) is { } end && end <= Now)
            {
                AddCount("publishUntilPassed");
                return "publishUntilPassed";
            }
        }
        if (timePart is { } part && time is { } at && after.EndSetProblem(entry, part, at) is { } endSet)
        {
            return endSet;
        }
        if (after.PublishUntilConflictProblem(entry) is { } conflict)
        {
            return conflict;
        }
        return null;
    }

    /// <summary>
    /// entries.setPublishUntil: in the shared drafts (Slot null) it applies now through a change to published state, guarded
    /// against scheduled changesets; in a changeset it is recorded as a change applied when it publishes. Part 0 is the
    /// whole entry, 1 and 2 its en and nb variants. Offset is seconds from the clock, null clears the time.
    /// </summary>
    public string? SetPublishUntil(int? slot, int entry, int part, int? offset)
    {
        if (offset is <= 0)
        {
            return "badInput";
        }
        var until = offset is { } o ? Now + o : (int?)null;
        var e = Entries[entry];
        if (slot is { } open && Slots[open].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        if (part > 0 && !e.Parts[part].Exists)
        {
            return "badInput";
        }
        var stored = e.Parts[part].PublishUntil;
        if (slot is { } c)
        {
            var has = e.Parts[part].PublishUntilIn.TryGetValue(c, out var existing);
            var nextHas = stored != until;
            if (has == nextHas && (!nextHas || existing == until))
            {
                return null;
            }
            if (Foreign.Contains(entry))
            {
                return Limited;
            }
            if (nextHas)
            {
                e.Parts[part].PublishUntilIn[c] = until;
            }
            else
            {
                e.Parts[part].PublishUntilIn.Remove(c);
            }
            return null;
        }
        if (stored == until)
        {
            return null;
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        var after = Clone();
        var changed = after.Entries[entry].Parts[part];
        changed.PublishUntil = until;
        changed.PublishUntilFailure = null;
        changed.PublishUntilAttempts = 0;
        changed.PublishUntilRetryAt = null;
        if (CheckPublishedChange(after, entry, until is not null ? part : null, until) is { } problem)
        {
            AddCount(problem);
            return problem;
        }
        if (Guard(ScheduledInOrder(), after, Clone()) is { } broken)
        {
            AddCount(broken);
            return broken;
        }
        e = Entries[entry];
        e.Parts[part].PublishUntil = until;
        e.Parts[part].PublishUntilFailure = null;
        e.Parts[part].PublishUntilAttempts = 0;
        e.Parts[part].PublishUntilRetryAt = null;
        return null;
    }

    /// <summary>Stores an end time directly in the parts, bypassing the rules, as a later deploy can leave the database.</summary>
    public void DirectUntil(int entry, int part, int offset)
    {
        var p = Entries[entry].Parts[part];
        if (!p.Exists)
        {
            return;
        }
        p.PublishUntil = Now + offset;
        p.PublishUntilFailure = null;
        p.PublishUntilAttempts = 0;
        p.PublishUntilRetryAt = null;
    }

    /// <summary>changesets.schedule at an exact offset from the clock, to share a moment with a takedown.</summary>
    public string? ScheduleMoment(int slot, int offset)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (offset <= 0)
        {
            return "badInput";
        }
        if (HoldsForeign(slot))
        {
            return Limited;
        }
        var dueTime = Now + offset;
        var future = Clone();
        foreach (var earlier in ScheduledInOrder())
        {
            future.EndTimesAt(future.Slots[earlier].DueTime, earlier);
            if (future.ValidateChangeset(earlier, future.Slots[earlier].DueTime, timeline: true) is null)
            {
                future.ApplyChangeset(earlier);
            }
        }
        future.EndTimesAt(dueTime, slot);
        foreach (var e in future.Entries)
        {
            foreach (var part in e.Parts)
            {
                if (part.PublishUntilIn.TryGetValue(slot, out var until) && until is { } at && at <= dueTime)
                {
                    return "badInput";
                }
            }
        }
        if (future.ValidateChangeset(slot, dueTime, timeline: true) is { } problem)
        {
            return problem;
        }
        Slots[slot].State = SlotState.Scheduled;
        Slots[slot].Due = ++_nextDue;
        Slots[slot].DueTime = dueTime;
        return null;
    }

    public string? PublishChangeset(int slot)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        return Change(m => m.ValidateChangeset(slot), m => m.ApplyChangeset(slot), [.. ScheduledInOrder().Where(s => s != slot)],
            () => _reviewing || !HoldsForeign(slot) ? null : Limited);
    }

    private void AddCount(string reason)
    {
        var label = reason switch
        {
            "referenced" => "rule7Referenced",
            "publishUntilConflict" => "rule8PublishUntilConflict",
            "breaksScheduled" => "breaksScheduled",
            "requiredRefNotLive" => "requiredRefNotLive",
            "targetLanguageMissing" => "targetLanguageMissing",
            "publishUntilPassed" => "publishUntilPassed",
            _ => null,
        };
        if (label is not null)
        {
            Counts[label] = Counts.GetValueOrDefault(label) + 1;
        }
    }

    /// <summary>Set on the copy a review request validates: it validates as publishing would, without the publisher's limits.</summary>
    private bool _reviewing;

    private static void TakeDownOne(Part part)
    {
        if (part.Published is null)
        {
            return;
        }
        part.LastPublished = part.Published;
        part.Published = null;
        part.PublishUntil = null;
        part.PublishUntilFailure = null;
        part.PublishUntilAttempts = 0;
        part.PublishUntilRetryAt = null;
        part.Shared ??= new Draft();
    }

    private void TakeDown(int entry, bool delete)
    {
        var e = Entries[entry];
        foreach (var part in e.Parts)
        {
            TakeDownOne(part);
        }
        if (delete)
        {
            e.Deleted = true;
        }
    }

    public string? Unpublish(int entry)
    {
        if (Entries[entry].Deleted)
        {
            return "entry";
        }
        if (Entries[entry].Parts.All(p => p.Published is null))
        {
            return null;
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        var after = Clone();
        after.TakeDown(entry, delete: false);
        if (after.ReferrerProblem(after, entry) is { } referenced)
        {
            return referenced;
        }
        return Change(_ => null, m => m.TakeDown(entry, delete: false));
    }

    /// <summary>
    /// entries.unpublish of one language variant (Part 1: en, 2: nb): takes that part down, checking that what still
    /// requires the entry is live and that what stays live doesn't outlive a referrer's end.
    /// </summary>
    public string? UnpublishPart(int entry, int part)
    {
        if (Entries[entry].Deleted)
        {
            return "entry";
        }
        // With nothing to take down, the answer is a warning and nothing is written, whoever asks.
        if (Entries[entry].Parts[part].Published is null)
        {
            return null;
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        var after = Clone();
        TakeDownOne(after.Entries[entry].Parts[part]);
        if (after.ReferrerProblem(after, entry) is { } referenced)
        {
            return referenced;
        }
        if (Enumerable.Range(1, 2).Any(p => after.LiveIn(entry, p)) && after.PublishUntilConflictProblem(entry) is { } conflict)
        {
            return conflict;
        }
        return Change(_ => null, m => TakeDownOne(m.Entries[entry].Parts[part]));
    }

    public string? Delete(int entry)
    {
        if (Entries[entry].Deleted)
        {
            return "entry";
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        var after = Clone();
        after.TakeDown(entry, delete: true);
        if (after.ReferrerProblem(after, entry) is { } referenced)
        {
            return referenced;
        }
        return Change(_ => null, m => m.TakeDown(entry, delete: true));
    }

    public string? Restore(int entry)
    {
        if (Entries[entry].Deleted && Foreign.Contains(entry))
        {
            return Limited;
        }
        Entries[entry].Deleted = false;
        return null;
    }

    /// <summary>
    /// entries.delete into a changeset: recorded, and applied when the changeset publishes. Refused (<c>badInput</c>)
    /// while the changeset drafts the entry; a deleted entry isn't found unless the changeset records its restore.
    /// </summary>
    public string? DeleteIn(int slot, int entry)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        var e = Entries[entry];
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        if (e.Parts.Any(p => p.Changesets.ContainsKey(slot)))
        {
            return "badInput";
        }
        e.DeletedIn.Add(slot);
        e.UnpublishedIn.Remove(slot);
        e.UnpublishedPartsIn.RemoveWhere(p => p.Slot == slot);
        return null;
    }

    /// <summary>
    /// entries.unpublish of a whole entry recorded in a changeset: refused (<c>badInput</c>) while the changeset drafts
    /// the entry; applied when the changeset publishes (a delete replaces an unpublish of the same entry).
    /// </summary>
    public string? UnpublishIn(int slot, int entry)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        var e = Entries[entry];
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        if (e.Parts.Any(p => p.Changesets.ContainsKey(slot)))
        {
            return "badInput";
        }
        e.UnpublishedIn.Add(slot);
        return null;
    }

    /// <summary>
    /// entries.unpublish of one language variant recorded in a changeset: refused (<c>badInput</c>) while the
    /// changeset drafts that part; applied when the changeset publishes.
    /// </summary>
    public string? UnpublishPartIn(int slot, int entry, int part)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        var e = Entries[entry];
        if (!Visible(entry, slot))
        {
            return "entry";
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        if (e.Parts[part].Changesets.ContainsKey(slot))
        {
            return "badInput";
        }
        e.UnpublishedPartsIn.Add((slot, part));
        return null;
    }

    /// <summary>
    /// entries.restore into a changeset: only of a deleted entry (<c>badInput</c> otherwise). The changeset may then draft
    /// it (its first draft of a part copies the part's leftover shared draft, as forking an unpublished part does);
    /// publishing it restores the entry and publishes those drafts; abandoning it leaves the entry deleted.
    /// </summary>
    public string? RestoreIn(int slot, int entry)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (Foreign.Contains(entry))
        {
            return Limited;
        }
        if (!Entries[entry].Deleted)
        {
            return "badInput";
        }
        Entries[entry].RestoredIn.Add(slot);
        return null;
    }

    public string? Abandon(int slot)
    {
        if (Slots[slot].State == SlotState.Scheduled)
        {
            return "changesetNotOpen";
        }
        if (HoldsForeign(slot))
        {
            return Limited;
        }
        foreach (var part in Entries.SelectMany(e => e.Parts))
        {
            part.Changesets.Remove(slot);
            part.PublishUntilIn.Remove(slot);
        }
        foreach (var entry in Entries)
        {
            entry.RestoredIn.Remove(slot);
            entry.DeletedIn.Remove(slot);
            entry.UnpublishedIn.Remove(slot);
            entry.UnpublishedPartsIn.RemoveWhere(p => p.Slot == slot);
        }
        DropLeases(slot);
        Slots[slot].SharedOnlyTakenDownParts.Clear();
        Slots[slot].State = SlotState.Open;
        return null;
    }

    /// <summary>
    /// A review request: only for an open changeset; validated as publishing it now would be (on a copy: nothing changes),
    /// then in review. Asking again while it is in review changes nothing.
    /// </summary>
    public string? RequestReview(int slot)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (Slots[slot].InReview)
        {
            return null;
        }
        var trial = Clone();
        trial._reviewing = true;
        if (trial.PublishChangeset(slot) is { } problem)
        {
            return problem;
        }
        Slots[slot].InReview = true;
        return null;
    }

    /// <summary>The future state before a new scheduled changeset (it comes due last): every valid one applied in order, with end times before them.</summary>
    public string? Schedule(int slot)
    {
        if (Slots[slot].State != SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (HoldsForeign(slot))
        {
            return Limited;
        }
        var dueTime = Now + 3600 + _nextDue + 1;
        var future = Clone();
        foreach (var earlier in ScheduledInOrder())
        {
            future.EndTimesAt(future.Slots[earlier].DueTime, earlier);
            if (future.ValidateChangeset(earlier, future.Slots[earlier].DueTime, timeline: true) is null)
            {
                future.ApplyChangeset(earlier);
            }
        }
        future.EndTimesAt(dueTime, slot);
        // Rule 5: an end time the changeset sets must be after publishAt.
        foreach (var e in future.Entries)
        {
            foreach (var part in e.Parts)
            {
                if (part.PublishUntilIn.TryGetValue(slot, out var until) && until is { } at && at <= dueTime)
                {
                    return "badInput";
                }
            }
        }
        if (future.ValidateChangeset(slot, dueTime, timeline: true) is { } problem)
        {
            return problem;
        }
        Slots[slot].State = SlotState.Scheduled;
        Slots[slot].Due = ++_nextDue;
        Slots[slot].DueTime = dueTime;
        return null;
    }

    public string? Unschedule(int slot)
    {
        var state = Slots[slot].State;
        if (state == SlotState.Open)
        {
            return "changesetNotOpen";
        }
        if (state == SlotState.Scheduled)
        {
            // Taking it out of the future mustn't break a later one that relies on it.
            var before = Clone();
            var earlier = ScheduledInOrder().TakeWhile(s => s != slot).ToList();
            foreach (var e in earlier)
            {
                before.EndTimesAt(Slots[e].DueTime, e);
                if (before.ValidateChangeset(e, Slots[e].DueTime, timeline: true) is null)
                {
                    before.ApplyChangeset(e);
                }
            }
            var withIt = before.Clone();
            withIt.EndTimesAt(Slots[slot].DueTime, slot);
            if (withIt.ValidateChangeset(slot, Slots[slot].DueTime, timeline: true) is null)
            {
                withIt.ApplyChangeset(slot);
            }
            if (Guard([.. ScheduledInOrder().SkipWhile(s => s != slot).Skip(1)], before, withIt) is { } broken)
            {
                return broken;
            }
        }
        Slots[slot].State = SlotState.Open;
        return null;
    }

    /// <summary>One entry part taken in by changesets.updateScheduled.</summary>
    public sealed record UpdateScheduledTaken(int Entry, int Part, IReadOnlyList<string> Fields, IReadOnlyList<string> Replaced);

    /// <summary>The refusal (or null) and the entry parts taken in.</summary>
    public sealed record UpdateScheduledOutcome(string? Reason, IReadOnlyList<UpdateScheduledTaken> Taken);

    /// <summary>
    /// changesets.updateScheduled: the shared drafts of the selected entries that differ enter the changeset (shared
    /// changed fields winning) for the languages the changeset already has, or the named locales, and leave the shared
    /// drafts; the changeset is validated as scheduling at the same time validates it, and its time stays. Returns what
    /// was taken and which fields replaced a changed value of the changeset's.
    /// </summary>
    public UpdateScheduledOutcome UpdateScheduled(int slot, int? entry, IReadOnlyList<string>? locales = null)
    {
        UpdateScheduledOutcome Fail(string reason) => new(reason, []);
        if (Slots[slot].State != SlotState.Scheduled)
        {
            return Fail("changesetNotOpen");
        }
        if (Slots[slot].DueTime <= Now)
        {
            return Fail("badInput");
        }
        if (locales is { Count: 0 })
        {
            return Fail("badInput");
        }
        var inChangeset = Enumerable.Range(0, Entries.Length).Where(e => ChangesetTouches(e, slot)).ToList();
        List<int> selected;
        if (entry is { } one)
        {
            if (!inChangeset.Contains(one))
            {
                return Fail("badInput");
            }
            selected = [one];
        }
        else
        {
            selected = inChangeset;
        }
        if (HoldsForeign(slot))
        {
            return Fail(Limited);
        }
        HashSet<int>? requested = null;
        if (locales is not null)
        {
            requested = [];
            foreach (var locale in locales)
            {
                if (locale == "invariant")
                {
                    requested.Add(0);
                }
                else if (Array.IndexOf(Locales, locale) is var index and >= 0)
                {
                    requested.Add(index + 1);
                }
                else
                {
                    return Fail("badInput");
                }
            }
        }
        var takes = new List<(int Entry, int Part, Draft Merged, List<string> Taken, List<string> Replaced)>();
        var conflicts = false;
        foreach (var e in selected)
        {
            foreach (var part in new[] { 0, 1, 2 })
            {
                var p = Entries[e].Parts[part];
                var shared = p.Shared;
                if (shared is null || (shared.Changed.Count == 0 && shared.Conflicts.Count == 0))
                {
                    continue;
                }
                var cs = p.Changesets.GetValueOrDefault(slot);
                var allowed = requested is not null ? requested.Contains(part) : cs is not null;
                var merged = cs is null ? shared.Clone() : cs.Clone();
                if (cs is not null)
                {
                    foreach (var (field, value) in shared.Changed)
                    {
                        merged.Changed[field] = value;
                    }
                }
                var before = View(e, part, slot);
                var differs = merged.Changed.Any(pair => before.GetValueOrDefault(pair.Key) != pair.Value);
                var hasMarkers = shared.Conflicts.Count > 0 || (cs is not null && cs.Conflicts.Count > 0);
                if (!differs && !hasMarkers)
                {
                    continue;
                }
                var down = Entries[e].DeletedIn.Contains(slot) || Entries[e].UnpublishedIn.Contains(slot)
                    || Entries[e].UnpublishedPartsIn.Contains((slot, part));
                if (down)
                {
                    var wholeDown = Entries[e].DeletedIn.Contains(slot) || Entries[e].UnpublishedIn.Contains(slot);
                    var askedForPart = requested is not null && requested.Contains(part);
                    if (askedForPart || (locales is null && entry is not null && wholeDown))
                    {
                        return Fail("badInput");
                    }
                    continue;
                }
                if (!allowed)
                {
                    continue;
                }
                if (hasMarkers)
                {
                    // Core collects conflicts while it walks every entry, and reports a requested taken-down part first.
                    conflicts = true;
                    continue;
                }
                if (!differs)
                {
                    continue;
                }
                var taken = FieldsOf(part).Where(f => shared.Changed.ContainsKey(f) && before.GetValueOrDefault(f) != merged.Changed.GetValueOrDefault(f)).ToList();
                var replaced = cs is null ? [] : taken.Where(f => cs.Changed.ContainsKey(f)).ToList();
                takes.Add((e, part, merged, taken, replaced));
            }
        }
        if (entry is null && requested is not null && Slots[slot].SharedOnlyTakenDownParts.Any(requested.Contains))
        {
            return Fail("badInput");
        }
        if (conflicts)
        {
            return Fail("fieldConflict");
        }
        if (takes.Count == 0)
        {
            return new UpdateScheduledOutcome(null, []);
        }
        foreach (var (e, part, _, _, _) in takes)
        {
            Wrote(e, part, null);
            Wrote(e, part, slot);
        }
        if (Blocking && _writes is not null && _writes.Any(LeasedByOther))
        {
            return Fail("draftLeased");
        }
        var after = Clone();
        foreach (var (e, part, merged, _, _) in takes)
        {
            var p = after.Entries[e].Parts[part];
            p.Changesets[slot] = merged.Clone();
            p.Shared = p.Published is null ? new Draft() : null;
        }
        var dueTime = after.Slots[slot].DueTime;
        NoteModel Timeline(NoteModel source)
        {
            var future = source.Clone();
            foreach (var earlier in source.ScheduledInOrder().TakeWhile(s => s != slot))
            {
                future.EndTimesAt(future.Slots[earlier].DueTime, earlier);
                if (future.ValidateChangeset(earlier, future.Slots[earlier].DueTime, timeline: true) is null)
                {
                    future.ApplyChangeset(earlier);
                }
            }
            future.EndTimesAt(dueTime, slot);
            return future;
        }
        var oldFuture = Timeline(this);
        var future = Timeline(after);
        foreach (var e in future.Entries)
        {
            foreach (var part in e.Parts)
            {
                if (part.PublishUntilIn.TryGetValue(slot, out var until) && until is { } at && at <= dueTime)
                {
                    return Fail("badInput");
                }
            }
        }
        if (future.ValidateChangeset(slot, dueTime, timeline: true) is { } problem)
        {
            return Fail(problem);
        }
        var with = future.Clone();
        with.ApplyChangeset(slot);
        var without = oldFuture.Clone();
        if (oldFuture.ValidateChangeset(slot, dueTime, timeline: true) is null)
        {
            without.ApplyChangeset(slot);
        }
        var later = after.ScheduledInOrder().SkipWhile(s => s != slot).Skip(1).ToList();
        if (later.Count > 0 && Guard(later, with, without) is { } broken)
        {
            return Fail(broken);
        }
        foreach (var (e, part, merged, _, _) in takes)
        {
            var p = Entries[e].Parts[part];
            p.Changesets[slot] = merged;
            p.Shared = p.Published is null ? new Draft() : null;
        }
        return new UpdateScheduledOutcome(null, [.. takes.Select(t => new UpdateScheduledTaken(t.Entry, t.Part, t.Taken, t.Replaced))]);
    }

    /// <summary>The worker: all due work at or before the advanced clock, moments in time order.</summary>
    public void Tick()
    {
        AdvanceClock(7200);
        RunDue(Now);
    }

    /// <summary>
    /// The worker's step for one due changeset (it publishes each in a transaction of its own, so other writes can
    /// come between two): publishes the first scheduled changeset, or marks it failed. False when none is scheduled.
    /// </summary>
    public bool TickOne()
    {
        if (ScheduledInOrder().FirstOrDefault(-1) is not (>= 0 and var slot))
        {
            return false;
        }
        if (ValidateChangeset(slot, Slots[slot].DueTime, timeline: false) is null)
        {
            ApplyChangeset(slot);
        }
        else
        {
            Slots[slot].State = SlotState.Failed;
        }
        return true;
    }

    /// <summary>The whole state as text: two models with equal fingerprints predict the same from here on.</summary>
    public string Fingerprint()
    {
        var sb = new System.Text.StringBuilder();
        static string Values(Dictionary<string, string?>? values) =>
            values is null ? "-" : string.Join(",", values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value ?? "~"}"));
        static string DraftText(Draft? d) => d is null ? "-" : Values(d.Changed) + "!" + string.Join(",", d.FromPublish.Order(StringComparer.Ordinal)) + "~" + Values(d.Theirs);
        foreach (var entry in Entries)
        {
            sb.Append(entry.Deleted ? 'D' : 'A').Append('r').Append(string.Join(",", entry.RestoredIn.Order())).Append('d').Append(string.Join(",", entry.DeletedIn.Order()))
                .Append('n').Append(string.Join(",", entry.UnpublishedIn.Order()))
                .Append('p').Append(string.Join(",", entry.UnpublishedPartsIn.Order().Select(p => $"{p.Slot}:{p.Part}")));
            foreach (var part in entry.Parts)
            {
                sb.Append('|').Append(part.Exists).Append(';').Append(string.Join("/", part.History.Select(Values))).Append(';').Append(Values(part.Published)).Append(';').Append(Values(part.LastPublished))
                    .Append(';').Append(DraftText(part.Shared)).Append(';').Append(part.PublishUntil ?? -1)
                    .Append(';').Append(part.PublishUntilFailure ?? "-").Append(':').Append(part.PublishUntilAttempts).Append(':').Append(part.PublishUntilRetryAt ?? -1);
                foreach (var (c, d) in part.Changesets.OrderBy(p => p.Key))
                {
                    sb.Append(';').Append(c).Append(':').Append(DraftText(d));
                }
                foreach (var (c, t) in part.PublishUntilIn.OrderBy(p => p.Key))
                {
                    sb.Append(";u").Append(c).Append(':').Append(t ?? -1);
                }
            }
            sb.Append('\n');
        }
        foreach (var slot in Slots)
        {
            sb.Append(slot.State).Append('@').Append(slot.State == SlotState.Scheduled ? slot.Due : 0).Append('/').Append(slot.State == SlotState.Scheduled ? slot.DueTime : 0)
                .Append('[').Append(string.Join(",", slot.SharedOnlyTakenDownParts.Order())).Append("] ");
        }
        foreach (var (key, lease) in Leases.OrderBy(l => (l.Key.Entry, l.Key.Part, l.Key.Slot ?? -1)))
        {
            sb.Append(key).Append('=').Append(lease).Append(' ');
        }
        return sb.ToString();
    }
}
