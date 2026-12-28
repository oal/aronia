namespace Aronia.PropertyTests;

/// <summary>
/// The oracle: an in-memory model of the rules in docs/spec/03-content-model.md for the test model's shared, localized
/// <c>note</c> entries. Each entry has an invariant part (<c>tagline</c>, the component list <c>sections</c>) and
/// variants in <c>en</c> and <c>nb</c> (<c>heading</c>, required, and <c>summary</c>). The model covers the shared draft,
/// changesets (forking, field-level merge, conflict markers, abandoning), publishing order, required fields, unpublish
/// (drafts stay based on the last published version), delete and restore, and scheduled changesets as future published
/// state (<c>breaksScheduled</c>, failing when due). Every operation is "validate, then apply": it returns the problem
/// reason Aronia must refuse with, or null. It knows nothing about storage; the runner checks Aronia agrees with it.
/// </summary>
public sealed class NoteModel
{
    public static readonly string[] Locales = ["en", "nb"];

    /// <summary>The parts: 0 is the invariant part, 1 and 2 the en and nb variants.</summary>
    public static readonly string[] PartLocales = ["", "en", "nb"];

    public static readonly string[] InvariantFields = ["tagline", "sections"];
    public static readonly string[] VariantFields = ["heading", "summary"];

    public static string[] FieldsOf(int part) => part == 0 ? InvariantFields : VariantFields;

    public static int PartOf(string field) => InvariantFields.Contains(field) ? 0 : -1;

    private static Dictionary<string, string?> Defaults(int part) => part == 0
        ? new(StringComparer.Ordinal) { ["tagline"] = "Welcome", ["sections"] = "" }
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

        public Part Clone()
        {
            var copy = new Part
            {
                Exists = Exists,
                Published = Published is null ? null : new(Published, StringComparer.Ordinal),
                LastPublished = LastPublished is null ? null : new(LastPublished, StringComparer.Ordinal),
                Shared = Shared?.Clone(),
            };
            copy.History.AddRange(History.Select(h => new Dictionary<string, string?>(h, StringComparer.Ordinal)));
            foreach (var (c, d) in Changesets)
            {
                copy.Changesets[c] = d.Clone();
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

        public Entry Clone()
        {
            var copy = new Entry { Parts = [.. Parts.Select(p => p.Clone())], Deleted = Deleted };
            copy.RestoredIn.UnionWith(RestoredIn);
            copy.DeletedIn.UnionWith(DeletedIn);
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

    private NoteModel(Entry[] entries, Slot[] slots, IReadOnlyList<int> idOrder, int nextDue, bool blocking, Dictionary<LeaseKey, Lease> leases, IReadOnlySet<int> foreign)
    {
        Entries = entries;
        Slots = slots;
        IdOrder = idOrder;
        _nextDue = nextDue;
        Blocking = blocking;
        Leases = leases;
        Foreign = foreign;
    }

    // Grant limits (docs/spec/09-security.md#grant-limits-m21): with a writer whose grant covers only entries it created,
    // the entries someone else created are foreign. Every change to one is refused with missingPermission: a draft write
    // where it would save (after the target is resolved, before leases), a publish or take-down of it, and a changeset's
    // publish, schedule or abandon while the changeset holds it.

    /// <summary>The entries the writer's grant limits don't cover (none for an unlimited writer).</summary>
    public IReadOnlySet<int> Foreign { get; init; } = new HashSet<int>();

    private const string Limited = "missingPermission";

    /// <summary>Whether a changeset holds a foreign entry: a draft of one of its parts, or a recorded delete or restore.</summary>
    private bool HoldsForeign(int slot) =>
        Foreign.Any(e => Entries[e].Parts.Any(p => p.Changesets.ContainsKey(slot)) || Entries[e].DeletedIn.Contains(slot) || Entries[e].RestoredIn.Contains(slot));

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
        if (reason is null && trial._writes.Any(w => Foreign.Contains(w.Entry)))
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

    /// <summary>The clock moved past every lease's lifetime.</summary>
    public void LapseLeases() => Leases.Clear();

    private void DropLeases(int slot)
    {
        foreach (var key in Leases.Keys.Where(k => k.Slot == slot).ToList())
        {
            Leases.Remove(key);
        }
    }

    public Entry[] Entries { get; }

    public Slot[] Slots { get; }

    /// <summary>The entry indexes in id order: the order a changeset publish checks entries in.</summary>
    public IReadOnlyList<int> IdOrder { get; }

    private int _nextDue;

    public NoteModel Clone() =>
        new([.. Entries.Select(e => e.Clone())], [.. Slots.Select(s => new Slot { State = s.State, Due = s.Due, InReview = s.InReview })], IdOrder, _nextDue, Blocking,
            new Dictionary<LeaseKey, Lease>(Leases), Foreign) { AssistantWriter = AssistantWriter };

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
        if (slot is { } deleting && e.DeletedIn.Contains(deleting))
        {
            // A changeset can't both draft a part and take it down.
            return "badInput";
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
        if (parts.Count > 0 && e.DeletedIn.Contains(slot))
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
    /// is refused where the shared draft has a conflict on it already, or the changeset's draft has another changeset's value for it. A recorded
    /// delete or restore is dropped.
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

    private List<(int Part, Draft Draft)> ChangesetPending(int entry, int slot) =>
        [.. Enumerable.Range(0, 3).Select(i => (i, Entries[entry].Parts[i])).Where(x => Pending(x.Item2, x.Item2.Changesets.GetValueOrDefault(slot)))
            .Select(x => (x.i, x.Item2.Changesets[slot]))];

    /// <summary>Validates publishing a changeset now, over this model: the first problem in entry id order, or null.</summary>
    public string? ValidateChangeset(int slot)
    {
        foreach (var entry in IdOrder)
        {
            // A changeset that records the entry's restore publishes its drafts with the restore.
            var deleted = Entries[entry].Deleted && !Entries[entry].RestoredIn.Contains(slot);
            if (Validate(Entries[entry], deleted, ChangesetPending(entry, slot), p => View(entry, p, slot)) is { } problem)
            {
                return problem;
            }
        }
        return null;
    }

    private void ApplyChangeset(int slot)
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
                Apply(entry, ChangesetPending(entry, slot), slot);
            }
            foreach (var part in e.Parts)
            {
                part.Changesets.Remove(slot);
            }
            e.RestoredIn.Remove(slot);
            e.DeletedIn.Remove(slot);
        }
        DropLeases(slot);
        Slots[slot].State = SlotState.Open;
    }

    private IEnumerable<int> ScheduledInOrder() =>
        Enumerable.Range(0, Slots.Length).Where(s => Slots[s].State == SlotState.Scheduled).OrderBy(s => Slots[s].Due);

    /// <summary>
    /// Refuses a change that would break a scheduled changeset: each, in due order, validated with the change
    /// (<paramref name="with"/>) and without it. One failing only with the change is broken by it.
    /// </summary>
    private static string? Guard(IEnumerable<int> scheduled, NoteModel with, NoteModel without)
    {
        foreach (var slot in scheduled)
        {
            var problem = with.ValidateChangeset(slot);
            var before = without.ValidateChangeset(slot);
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
            return broken;
        }
        if (limits?.Invoke() is { } refused)
        {
            return refused;
        }
        apply(this);
        return null;
    }

    public string? PublishEntry(int entry) =>
        Entries[entry].Deleted ? "entry" : Foreign.Contains(entry) ? Limited : Change(m => Validate(m.Entries[entry], m.Entries[entry].Deleted, m.SharedPending(entry), p => m.View(entry, p, null)), m => m.Apply(entry, m.SharedPending(entry), null));

    /// <summary>
    /// <c>entries.publish</c> with others: each entry has the refusal it would have alone, the first of them in the order given is the
    /// answer's reason, and only without any do they all go live.
    /// </summary>
    public string? PublishTogether(int entry, params int[] with)
    {
        int[] all = [entry, .. with.Where(e => e != entry).Distinct()];
        return Change(
            m => all.Select(e => m.Entries[e].Deleted ? "entry" : Foreign.Contains(e) ? Limited : Validate(m.Entries[e], false, m.SharedPending(e), p => m.View(e, p, null)))
                .FirstOrDefault(p => p is not null),
            m =>
            {
                foreach (var e in all)
                {
                    m.Apply(e, m.SharedPending(e), null);
                }
            });
    }

    public string? PublishChangeset(int slot) =>
        Slots[slot].State != SlotState.Open ? "changesetNotOpen"
        : Change(m => m.ValidateChangeset(slot), m => m.ApplyChangeset(slot), [.. ScheduledInOrder().Where(s => s != slot)],
            () => _reviewing || !HoldsForeign(slot) ? null : Limited);

    /// <summary>Set on the copy a review request validates: it validates as publishing would, without the publisher's limits.</summary>
    private bool _reviewing;

    private void TakeDown(int entry, bool delete)
    {
        var e = Entries[entry];
        foreach (var part in e.Parts.Where(p => p.Published is not null))
        {
            part.LastPublished = part.Published;
            part.Published = null;
            part.Shared ??= new Draft();
        }
        if (delete)
        {
            e.Deleted = true;
        }
    }

    public string? Unpublish(int entry) => Entries[entry].Deleted ? "entry" : Foreign.Contains(entry) ? Limited : Change(_ => null, m => m.TakeDown(entry, delete: false));

    public string? Delete(int entry) => Entries[entry].Deleted ? "entry" : Foreign.Contains(entry) ? Limited : Change(_ => null, m => m.TakeDown(entry, delete: true));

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
        }
        foreach (var entry in Entries)
        {
            entry.RestoredIn.Remove(slot);
            entry.DeletedIn.Remove(slot);
        }
        DropLeases(slot);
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

    /// <summary>The future state before a new scheduled changeset (it comes due last): every valid one applied in order.</summary>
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
        var future = Clone();
        foreach (var earlier in ScheduledInOrder())
        {
            if (future.ValidateChangeset(earlier) is null)
            {
                future.ApplyChangeset(earlier);
            }
        }
        if (future.ValidateChangeset(slot) is { } problem)
        {
            return problem;
        }
        Slots[slot].State = SlotState.Scheduled;
        Slots[slot].Due = ++_nextDue;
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
                if (before.ValidateChangeset(e) is null)
                {
                    before.ApplyChangeset(e);
                }
            }
            var withIt = before.Clone();
            if (withIt.ValidateChangeset(slot) is null)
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

    /// <summary>The worker: every due changeset, in order, validated again and published, or failed.</summary>
    public void Tick()
    {
        while (TickOne())
        {
        }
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
        if (ValidateChangeset(slot) is null)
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
            sb.Append(entry.Deleted ? 'D' : 'A').Append('r').Append(string.Join(",", entry.RestoredIn.Order())).Append('d').Append(string.Join(",", entry.DeletedIn.Order()));
            foreach (var part in entry.Parts)
            {
                sb.Append('|').Append(part.Exists).Append(';').Append(string.Join("/", part.History.Select(Values))).Append(';').Append(Values(part.Published)).Append(';').Append(Values(part.LastPublished))
                    .Append(';').Append(DraftText(part.Shared));
                foreach (var (c, d) in part.Changesets.OrderBy(p => p.Key))
                {
                    sb.Append(';').Append(c).Append(':').Append(DraftText(d));
                }
            }
            sb.Append('\n');
        }
        foreach (var slot in Slots)
        {
            sb.Append(slot.State).Append('@').Append(slot.State == SlotState.Scheduled ? slot.Due : 0).Append(' ');
        }
        foreach (var (key, lease) in Leases.OrderBy(l => (l.Key.Entry, l.Key.Part, l.Key.Slot ?? -1)))
        {
            sb.Append(key).Append('=').Append(lease).Append(' ');
        }
        return sb.ToString();
    }
}
