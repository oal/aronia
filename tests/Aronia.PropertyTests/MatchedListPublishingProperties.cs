using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Testing;
using Aronia.TestStorage;
using CsCheck;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>One item of the publishing property model.</summary>
internal sealed record PubItem(string Key, string? Label, string? Name)
{
    public PubItem Copy() => this with { };
}

internal enum PubWriteKind
{
    Label,
    Name,
    Insert,
    Remove,
    Move,
}

internal abstract record PubCommand
{
    public abstract string Kind { get; }
}

internal sealed record PubWrite(int Locale, bool Changeset, PubWriteKind Write, string Key, string? Value) : PubCommand
{
    public override string Kind => (Changeset ? "changeset-" : "shared-") + Write.ToString().ToLowerInvariant();
}

internal sealed record PubUnpublish(int Locale) : PubCommand
{
    public override string Kind => "unpublish";
}

/// <summary>Gives a language an end time that has just passed, then runs the worker.</summary>
internal sealed record PubEnd(int Locale) : PubCommand
{
    public override string Kind => "end";
}

internal sealed record PubPublish(int Locale) : PubCommand
{
    public override string Kind => "publish";
}

internal sealed record PubFork(int Locale, bool Move = false) : PubCommand
{
    public override string Kind => Move ? "fork-move" : "fork";
}

/// <summary>Publishes another entry with this one in <c>with</c>.</summary>
internal sealed record PubPublishWith : PubCommand
{
    public override string Kind => "publish-with";
}

internal sealed record PubUnpublishInChangeset(int Locale) : PubCommand
{
    public override string Kind => "changeset-unpublish";
}

internal sealed record PubPublishChangeset : PubCommand
{
    public override string Kind => "publish-changeset";
}

internal sealed record PubUpdateScheduled : PubCommand
{
    public override string Kind => "update-scheduled";
}

internal sealed class PubOutcome
{
    public string? Reason { get; set; }

    public bool Unchanged { get; set; }

    public bool SkipCall { get; set; }

    public List<(int Locale, bool Changeset, string Text)> Lost { get; } = [];
}

/// <summary>
/// A small model for publishing with matched lists: three languages, en and nb published at the start,
/// de only in the shared drafts. Every structural write carries by key to the other languages the layer has;
/// publishing a language applies its item difference to the shared drafts of the languages left out; a
/// carried-only draft of a language that has ended is kept and left out; a language that enters a changeset
/// is aligned with the others.
/// </summary>
internal sealed class MatchedListPublishingModel
{
    public const int En = 0, Nb = 1, De = 2;
    public static readonly string[] Locales = ["en", "nb", "de"];

    private readonly List<PubItem>?[] _published = [[new("a", "A en", "inv-a")], [new("a", "A nb", "inv-a")], null];
    private readonly bool[] _live = [true, true, false];
    private readonly bool[] _everPublished = [true, true, false];
    private readonly List<PubItem>[] _shared =
    [
        [new("a", "A en", "inv-a")],
        [new("a", "A nb", "inv-a")],
        [new("a", "A de", "inv-a")],
    ];
    private readonly bool[] _sharedDraft = [false, false, true];
    private readonly bool[] _sharedCarried = [false, false, false];
    private readonly bool[] _sharedShell = [false, false, false];
    private readonly List<PubItem>?[] _changeset = [null, null, null];
    private readonly bool[] _changesetCarried = [false, false, false];
    private readonly List<PubItem>?[] _lastPublished = [null, null, null];
    private readonly HashSet<int> _unpublishedInChangeset = [];

    public PubOutcome Execute(PubCommand command)
    {
        var outcome = new PubOutcome();
        switch (command)
        {
            case PubWrite write:
                RunWrite(write, outcome);
                break;
            case PubUnpublish unpublish:
                RunUnpublish(unpublish.Locale, outcome);
                break;
            case PubEnd end:
                if (!_live[end.Locale])
                {
                    outcome.SkipCall = true;
                    outcome.Unchanged = true;
                    break;
                }
                RunUnpublish(end.Locale, outcome);
                break;
            case PubPublish publish:
                RunPublish(publish.Locale, outcome);
                break;
            case PubFork fork:
                RunFork(fork.Locale, outcome, fork.Move);
                break;
            case PubPublishWith:
                RunPublishWith(outcome);
                break;
            case PubUnpublishInChangeset unpublishInChangeset:
                if (_unpublishedInChangeset.Contains(unpublishInChangeset.Locale))
                {
                    outcome.SkipCall = true;
                    outcome.Unchanged = true;
                    break;
                }
                if (_changeset[unpublishInChangeset.Locale] is not null)
                {
                    outcome.Reason = "badInput";
                    break;
                }
                _unpublishedInChangeset.Add(unpublishInChangeset.Locale);
                break;
            case PubPublishChangeset:
                RunPublishChangeset(outcome);
                break;
            case PubUpdateScheduled:
                RunUpdateScheduled(outcome);
                break;
            default:
                throw new InvalidOperationException();
        }
        return outcome;
    }

    public IReadOnlyList<PubItem> SharedView(int locale) => _shared[locale];

    public bool Live(int locale) => _live[locale];

    public bool HasChangesetDraft(int locale) => _changeset[locale] is not null;

    public bool HasSharedDraft(int locale) => _sharedDraft[locale];

    public bool PublishesInChangeset(int locale) =>
        _changeset[locale] is not null && !_unpublishedInChangeset.Contains(locale) && !(_changesetCarried[locale] && !LiveForPublish(locale));

    /// <summary>Whether every drafted language starts from the same published item keys, so their drafts must be alike in keys.</summary>
    public bool DraftedBasesAlike()
    {
        var drafted = Enumerable.Range(0, 3).Where(l => _changeset[l] is not null).ToList();
        if (drafted.Count <= 1)
        {
            return true;
        }
        List<string> BaseKeys(int locale) => [.. (_published[locale] ?? _lastPublished[locale] ?? []).Select(i => i.Key)];
        var first = BaseKeys(drafted[0]);
        return drafted.All(l => BaseKeys(l).SequenceEqual(first, StringComparer.Ordinal));
    }

    public HashSet<string> AllTexts()
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        void Add(IEnumerable<PubItem>? items)
        {
            foreach (var item in items ?? [])
            {
                if (!string.IsNullOrEmpty(item.Label)) texts.Add(item.Label!);
            }
        }
        for (var l = 0; l < 3; l++)
        {
            Add(_shared[l]);
            Add(_published[l]);
            Add(_changeset[l]);
        }
        return texts;
    }

    public IReadOnlyList<PubItem> ChangesetView(int locale) => _changeset[locale] ?? _published[locale] ?? [];

    private bool InChangeset(int locale) => _live[locale] || _changeset[locale] is not null;

    private bool LiveForPublish(int locale) => _everPublished[locale] ? _live[locale] : true;

    private static List<PubItem> Copy(IEnumerable<PubItem> items) => [.. items.Select(i => i.Copy())];

    private static List<PubItem> Carry(List<PubItem> before, List<PubItem> after, List<PubItem> other, out List<string> lost)
    {
        var prior = before.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var theirs = other.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var afterKeys = after.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var beforeKeys = prior.Keys.ToHashSet(StringComparer.Ordinal);
        var result = new List<PubItem>();
        foreach (var item in after)
        {
            var old = prior.GetValueOrDefault(item.Key);
            var theirItem = theirs.GetValueOrDefault(item.Key);
            var name = old is not null && old.Name == item.Name ? theirItem?.Name ?? item.Name : item.Name;
            result.Add(new PubItem(item.Key, theirItem?.Label, name));
        }
        foreach (var item in other)
        {
            if (!afterKeys.Contains(item.Key) && !beforeKeys.Contains(item.Key))
            {
                result.Add(item.Copy());
            }
        }
        lost = LostTexts(other, result);
        return result;
    }

    private static List<string> LostTexts(List<PubItem> before, List<PubItem> after)
    {
        var lost = new List<string>();
        foreach (var old in before)
        {
            var kept = after.FirstOrDefault(i => i.Key == old.Key);
            if (!string.IsNullOrEmpty(old.Label) && kept?.Label != old.Label)
            {
                lost.Add(old.Label!);
            }
        }
        return lost;
    }

    private static bool StructureChanged(List<PubItem> before, List<PubItem> after)
    {
        if (before.Count != after.Count)
        {
            return true;
        }
        for (var i = 0; i < before.Count; i++)
        {
            if (before[i].Key != after[i].Key || before[i].Name != after[i].Name)
            {
                return true;
            }
        }
        return false;
    }

    private static bool SameItems(List<PubItem> a, List<PubItem> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Key != b[i].Key || a[i].Label != b[i].Label || a[i].Name != b[i].Name)
            {
                return false;
            }
        }
        return true;
    }

    private static (List<PubItem>? After, string? Reason) Apply(List<PubItem> items, PubWrite write)
    {
        var index = items.FindIndex(i => i.Key == write.Key);
        switch (write.Write)
        {
            case PubWriteKind.Label:
                if (index < 0) return (null, "badPath");
                items[index] = items[index] with { Label = write.Value };
                return (items, null);
            case PubWriteKind.Name:
                if (index < 0) return (null, "badPath");
                items[index] = items[index] with { Name = write.Value };
                return (items, null);
            case PubWriteKind.Insert:
                if (index >= 0) return (null, "badInput");
                items.Add(new PubItem(write.Key, write.Value, "inv-" + write.Key));
                return (items, null);
            case PubWriteKind.Remove:
                if (index < 0) return (null, "component");
                items.RemoveAt(index);
                return (items, null);
            case PubWriteKind.Move:
                if (index < 0) return (null, "component");
                var moved = items[index];
                items.RemoveAt(index);
                items.Add(moved);
                return (items, null);
            default:
                throw new InvalidOperationException();
        }
    }

    private void RunWrite(PubWrite write, PubOutcome outcome)
    {
        var locale = write.Locale;
        if (!write.Changeset)
        {
            var before = Copy(_shared[locale]);
            var (after, reason) = Apply(Copy(before), write);
            if (reason is not null)
            {
                outcome.Reason = reason;
                return;
            }
            if (after is null || SameItems(before, after))
            {
                outcome.Unchanged = true;
                return;
            }
            _shared[locale] = after;
            _sharedDraft[locale] = true;
            _sharedCarried[locale] = false;
            _sharedShell[locale] = false;
            if (StructureChanged(before, after))
            {
                CarryToOthers(before, after, layer: 0, writer: locale, outcome);
            }
            return;
        }

        if (_unpublishedInChangeset.Contains(locale))
        {
            outcome.Reason = "badInput";
            return;
        }
        var existed = _changeset[locale] is not null;
        var enteringFromShared = false;
        if (!existed)
        {
            enteringFromShared = !_live[locale];
            var start = _live[locale] ? Copy(_published[locale]!) : Copy(_shared[locale]);
            _changeset[locale] = start;
            _changesetCarried[locale] = _live[locale] ? false : _sharedCarried[locale];
        }
        var backup = existed ? Copy(_changeset[locale]!) : null;
        var wasCarried = _changesetCarried[locale];
        var layerBefore = Copy(_changeset[locale]!);
        var (layerAfter, layerReason) = Apply(Copy(layerBefore), write);
        if (layerReason is not null)
        {
            if (!existed)
            {
                _changeset[locale] = null;
                _changesetCarried[locale] = false;
            }
            outcome.Reason = layerReason;
            return;
        }
        if (layerAfter is null || SameItems(layerBefore, layerAfter))
        {
            if (!existed)
            {
                _changeset[locale] = null;
                _changesetCarried[locale] = false;
            }
            outcome.Unchanged = true;
            return;
        }
        _changeset[locale] = layerAfter;
        _changesetCarried[locale] = false;
        if (StructureChanged(layerBefore, layerAfter))
        {
            CarryToOthers(layerBefore, layerAfter, layer: 1, writer: locale, outcome);
        }
        if (enteringFromShared)
        {
            ReconcileChangeset(outcome, [locale], includePublished: true);
        }
    }

    private void CarryToOthers(List<PubItem> before, List<PubItem> after, int layer, int writer, PubOutcome outcome)
    {
        for (var other = 0; other < 3; other++)
        {
            if (other == writer)
            {
                continue;
            }
            if (layer == 0 ? false : _unpublishedInChangeset.Contains(other) || !InChangeset(other))
            {
                continue;
            }
            List<PubItem> otherBefore;
            bool hadOwnDraft;
            if (layer == 0)
            {
                otherBefore = Copy(_shared[other]);
                hadOwnDraft = _sharedDraft[other] && !_sharedCarried[other] && !_sharedShell[other];
            }
            else
            {
                otherBefore = _changeset[other] is not null ? Copy(_changeset[other]!) : Copy(_published[other] ?? _shared[other]);
                hadOwnDraft = _changeset[other] is not null && !_changesetCarried[other];
            }
            var otherAfter = Carry(before, after, otherBefore, out var lost);
            if (SameItems(otherBefore, otherAfter))
            {
                continue;
            }
            if (layer == 0)
            {
                _shared[other] = otherAfter;
                _sharedDraft[other] = true;
                _sharedCarried[other] = !hadOwnDraft;
                _sharedShell[other] = false;
            }
            else
            {
                _changeset[other] = otherAfter;
                _changesetCarried[other] = !hadOwnDraft;
            }
            foreach (var text in lost)
            {
                outcome.Lost.Add((other, layer == 1, text));
            }
        }
    }

    private void RunUnpublish(int locale, PubOutcome outcome)
    {
        if (!_live[locale])
        {
            outcome.Unchanged = true;
            return;
        }
        _live[locale] = false;
        if (_published[locale] is { } old)
        {
            _lastPublished[locale] = Copy(old);
        }
        _published[locale] = null;
        // A shell draft in the shared drafts exists only while the published data holds it: a later carry into it
        // makes it carried-only. An existing draft stays as it is.
        if (!_sharedDraft[locale])
        {
            // The unpublish shell has no work of its own: a later carry into it stays carried-only,
            // while a plain publish still brings it back as before.
            _sharedDraft[locale] = true;
            _sharedCarried[locale] = false;
            _sharedShell[locale] = true;
        }
    }

    private void RunPublish(int locale, PubOutcome outcome)
    {
        // Keep shared publishes apart from an open changeset's drafts, which have their own bases.
        if (Enumerable.Range(0, 3).Any(l => _changeset[l] is not null))
        {
            outcome.SkipCall = true;
            outcome.Unchanged = true;
            return;
        }
        if (_sharedCarried[locale] && !LiveForPublish(locale))
        {
            outcome.Unchanged = true;
            return;
        }
        var before = _published[locale];
        var after = Copy(_shared[locale]);
        if (after.Any(i => string.IsNullOrEmpty(i.Label)))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        if (before is not null && SameItems(before, after) && _live[locale])
        {
            outcome.Unchanged = true;
            return;
        }
        _published[locale] = Copy(after);
        _live[locale] = true;
        _everPublished[locale] = true;
        _sharedDraft[locale] = false;
        _sharedCarried[locale] = false;
        _sharedShell[locale] = false;
        if (_changeset[locale] is null)
        {
            _changeset[locale] = null; // live and undrafted changeset view reads the new published version
        }
        if (before is not null && StructureChanged(before, after))
        {
            CarryToOthers(before, after, layer: 0, writer: locale, outcome);
        }
    }

    private void RunFork(int locale, PubOutcome outcome, bool move = false)
    {
        if (_unpublishedInChangeset.Contains(locale))
        {
            outcome.Reason = "badInput";
            return;
        }
        if (_changeset[locale] is not null)
        {
            outcome.Unchanged = true;
            return;
        }
        _changeset[locale] = Copy(_shared[locale]);
        _changesetCarried[locale] = _sharedCarried[locale];
        if (move)
        {
            AlignMovedShared(locale);
        }
        ReconcileChangeset(outcome, [locale], includePublished: true);
    }

    /// <summary>
    /// The shared draft a move discards is kept aligned with the layer's other shared languages, with its own
    /// published texts (or defaults when never published), as drafts.discard does.
    /// </summary>
    private void AlignMovedShared(int locale)
    {
        var sourceLocale = Enumerable.Range(0, 3)
            .Where(l => l != locale && (_published[l] is not null || _sharedDraft[l]))
            .OrderBy(l => l == En ? 0 : 1)
            .ThenBy(l => l)
            .FirstOrDefault(-1);
        if (sourceLocale < 0)
        {
            _sharedDraft[locale] = false;
            _sharedCarried[locale] = false;
            return;
        }
        var baseItems = _published[locale] ?? _lastPublished[locale] ?? [];
        var sourceItems = _shared[sourceLocale];
        if (!StructureChanged(baseItems, sourceItems))
        {
            _sharedDraft[locale] = false;
            _sharedCarried[locale] = false;
            return;
        }
        _shared[locale] = Carry(baseItems, sourceItems, baseItems, out _);
        _sharedDraft[locale] = true;
        // The discard keeps whatever the shared draft already was.
    }

    /// <summary>
    /// Carries each changeset draft's difference from its published base into the other drafted languages, and aligns
    /// it only with what those drafts changed. A draft entering is an edit and its own difference is carried too.
    /// </summary>
    private void ReconcileChangeset(PubOutcome outcome, IReadOnlyList<int>? entered = null, bool includePublished = false)
    {
        var drafted = Enumerable.Range(0, 3).Where(l => _changeset[l] is not null).OrderBy(l => l).ToList();
        if (drafted.Count == 0)
        {
            return;
        }
        var targets = drafted;
        if (includePublished)
        {
            targets = [.. drafted, .. Enumerable.Range(0, 3).Where(l => _changeset[l] is null && _live[l] && !_unpublishedInChangeset.Contains(l)).OrderBy(l => l)];
        }
        var states = targets.ToDictionary(l => l,
            l => (Base: (_published[l] ?? _lastPublished[l]) is { } pub ? Copy(pub) : [],
                Current: _changeset[l] is { } draft ? Copy(draft) : (_published[l] ?? _lastPublished[l]) is { } now ? Copy(now) : []));
        var canonical = entered?.FirstOrDefault(drafted.Contains) ?? drafted[0];
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var state in drafted.Select(l => states[l]))
        {
            var current = state.Current.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var item in state.Base.Where(i => !current.Contains(i.Key)))
            {
                removed.Add(item.Key);
            }
        }
        var union = Copy(states[canonical].Current);
        foreach (var source in drafted.Where(l => l != canonical).Append(canonical))
        {
            var old = states[source].Base;
            var next = states[source].Current;
            if (_published[source] is null && _lastPublished[source] is null)
            {
                // A never-published language has no previous base: its items are new.
                old = [];
            }
            if (!SameItems(old, next) || old.Count != next.Count)
            {
                union = Carry(old, next, union, out _);
            }
        }
        foreach (var source in drafted)
        {
            foreach (var item in states[source].Current)
            {
                if (union.All(i => i.Key != item.Key))
                {
                    union.Add(item.Copy());
                }
            }
        }
        if (removed.Count > 0)
        {
            union = [.. union.Where(i => !removed.Contains(i.Key))];
        }
        foreach (var target in targets)
        {
            var aligned = AlignItems(states[target].Current, union);
            if (!SameItems(states[target].Current, aligned))
            {
                _changeset[target] = aligned;
            }
        }
    }

    /// <summary>entries.publish with another entry: publishes every pending shared part, skipping ended carried-only ones.</summary>
    private void RunPublishWith(PubOutcome outcome)
    {
        var pending = Enumerable.Range(0, 3)
            .Where(l => _sharedDraft[l] || (_published[l] is not null && !SameItems(_published[l]!, _shared[l])))
            .OrderBy(l => l)
            .ToList();
        if (pending.Count == 0)
        {
            outcome.Unchanged = true;
            return;
        }
        var toPublish = pending.Where(l => !(_sharedCarried[l] && !LiveForPublish(l))).ToList();
        if (toPublish.Any(l => _shared[l].Any(i => string.IsNullOrEmpty(i.Label))))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        var oldPublished = new Dictionary<int, List<PubItem>?>();
        foreach (var l in toPublish)
        {
            oldPublished[l] = _published[l] is { } old ? Copy(old) : null;
            _published[l] = Copy(_shared[l]);
            _live[l] = true;
            _everPublished[l] = true;
            _sharedDraft[l] = false;
            _sharedCarried[l] = false;
            _sharedShell[l] = false;
        }
        var publishedSet = toPublish.ToHashSet();
        foreach (var l in toPublish)
        {
            var old = oldPublished[l] ?? [];
            var next = Copy(_published[l]!);
            if (!StructureChanged(old, next))
            {
                continue;
            }
            foreach (var other in Enumerable.Range(0, 3).Where(x => !publishedSet.Contains(x)))
            {
                var before = Copy(_shared[other]);
                var after = Carry(old, next, before, out var lost);
                if (SameItems(before, after))
                {
                    continue;
                }
                _shared[other] = after;
                _sharedDraft[other] = true;
                foreach (var text in lost)
                {
                    outcome.Lost.Add((other, false, text));
                }
            }
        }
        outcome.Unchanged = toPublish.Count == 0;
    }

    private bool Completes(int locale, List<PubItem>? draft) =>
        draft is null || draft.All(i => !string.IsNullOrEmpty(i.Label)) || (_changesetCarried[locale] && !LiveForPublish(locale));

    private void RunPublishChangeset(PubOutcome outcome)
    {
        var included = Enumerable.Range(0, 3)
            .Where(l => _changeset[l] is not null && !_unpublishedInChangeset.Contains(l))
            .ToList();
        var toPublish = included.Where(l => !(_changesetCarried[l] && !LiveForPublish(l))).ToList();
        var skipped = included.Where(l => !toPublish.Contains(l)).ToList();
        if (toPublish.Any(l => !Completes(l, _changeset[l])))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        var oldPublished = new Dictionary<int, List<PubItem>?>();
        foreach (var l in toPublish)
        {
            var old = _published[l] is { } previous ? Copy(previous) : null;
            oldPublished[l] = old;
            var next = Copy(_changeset[l]!);
            _published[l] = next;
            _live[l] = true;
            _everPublished[l] = true;
            if (!_sharedDraft[l] || old is null || !SameItems(old, next))
            {
                _shared[l] = Copy(next);
                _sharedDraft[l] = false;
                _sharedCarried[l] = false;
            }
        }
        foreach (var l in _unpublishedInChangeset)
        {
            if (_published[l] is { } old)
            {
                _lastPublished[l] = Copy(old);
                _published[l] = null;
            }
            _live[l] = false;
        }
        foreach (var l in skipped)
        {
            var baseItems = _lastPublished[l] ?? [];
            var newItems = Copy(_changeset[l]!);
            if (!StructureChanged(baseItems, newItems))
            {
                continue;
            }
            var before = Copy(_shared[l]);
            var after = Carry(baseItems, newItems, before, out var lost);
            if (SameItems(before, after))
            {
                continue;
            }
            var hadOwn = _sharedDraft[l] && !_sharedCarried[l];
            _shared[l] = after;
            _sharedDraft[l] = true;
            _sharedCarried[l] = !hadOwn;
            foreach (var text in lost)
            {
                outcome.Lost.Add((l, false, text));
            }
        }
        var publishedSet = toPublish.ToHashSet();
        foreach (var publishedLocale in toPublish)
        {
            var old = oldPublished[publishedLocale] ?? [];
            var next = Copy(_published[publishedLocale]!);
            if (!StructureChanged(old, next))
            {
                continue;
            }
            foreach (var other in Enumerable.Range(0, 3).Where(l => !publishedSet.Contains(l)))
            {
                var before = Copy(_shared[other]);
                var after = Carry(old, next, before, out var lost);
                if (SameItems(before, after))
                {
                    continue;
                }
                var hadOwn = _sharedDraft[other] && !_sharedCarried[other];
                _shared[other] = after;
                _sharedDraft[other] = true;
                _sharedCarried[other] = !hadOwn;
                foreach (var text in lost)
                {
                    outcome.Lost.Add((other, false, text));
                }
            }
        }
        for (var l = 0; l < 3; l++)
        {
            _changeset[l] = null;
            _changesetCarried[l] = false;
        }
        _unpublishedInChangeset.Clear();
    }

    private void RunUpdateScheduled(PubOutcome outcome)
    {
        if (!Enumerable.Range(0, 3).Any(l => _changeset[l] is not null))
        {
            outcome.SkipCall = true;
            outcome.Unchanged = true;
            return;
        }
        // The scheduled changeset's drafts after taking in each drafted language's shared draft.
        var candidate = new List<PubItem>?[3];
        var carried = new bool[3];
        for (var l = 0; l < 3; l++)
        {
            if (_changeset[l] is null)
            {
                continue;
            }
            if (_sharedDraft[l])
            {
                candidate[l] = Copy(_shared[l]);
                carried[l] = _changesetCarried[l] && _sharedCarried[l];
            }
            else
            {
                candidate[l] = Copy(_changeset[l]!);
                carried[l] = _changesetCarried[l];
            }
        }
        var wouldPublish = Enumerable.Range(0, 3)
            .Where(l => candidate[l] is not null && !_unpublishedInChangeset.Contains(l) && !(carried[l] && !LiveForPublish(l)))
            .ToList();
        if (wouldPublish.Any(l => candidate[l]!.Any(i => string.IsNullOrEmpty(i.Label))))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        var taken = new List<int>();
        for (var l = 0; l < 3; l++)
        {
            if (_changeset[l] is null || !_sharedDraft[l])
            {
                continue;
            }
            taken.Add(l);
            _changeset[l] = candidate[l];
            _changesetCarried[l] = carried[l];
            _sharedDraft[l] = false;
            _sharedCarried[l] = false;
            _shared[l] = (_published[l] ?? _lastPublished[l]) is { } kept ? Copy(kept) : [];
        }
        ReconcileChangeset(outcome, taken);
        RunPublishChangeset(outcome);
    }

    private static List<PubItem> AlignItems(IReadOnlyList<PubItem> target, IReadOnlyList<PubItem> source)
    {
        var targetByKey = target.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var result = new List<PubItem>();
        foreach (var s in source)
        {
            result.Add(targetByKey.TryGetValue(s.Key, out var t)
                ? new PubItem(s.Key, t.Label, s.Name)
                : new PubItem(s.Key, null, s.Name));
        }
        return result;
    }
}

internal static class MatchedListPublishingPrograms
{
    private static readonly Gen<string> Key = Gen.Int[0, 2].Select(i => new[] { "a", "b", "c" }[i]);
    private static readonly Gen<string?> Text = Gen.Int[0, 5].Select(i => new string?[] { "Alpha", "Beta", "Gamma", "", null, "Delta" }[i]);
    private static readonly Gen<int> Locale = Gen.Int[0, 2];
    private static readonly Gen<PubWriteKind> WriteKind = Gen.Int[0, 4].Select(i => (PubWriteKind)i);

    private static Gen<PubCommand> Command() => Gen.Frequency(
        (8, Gen.Select(Locale, WriteKind, Key, Text, (locale, kind, key, text) => (PubCommand)new PubWrite(locale, false, kind, key, text))),
        (6, Gen.Select(WriteKind, Key, Text, (kind, key, text) => (PubCommand)new PubWrite(MatchedListPublishingModel.En, true, kind, key, text))),
        (2, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubUnpublish(l))),
        (2, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubEnd(l))),
        (3, Gen.Select(Locale, l => (PubCommand)new PubPublish(l))),
        (3, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubFork(l))),
        (1, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubFork(l, Move: true))),
        (1, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubUnpublishInChangeset(l))),
        (1, Gen.Const<PubCommand>(new PubPublishWith())));

    public static Gen<PubCommand[]> Program() => Command().Array[1, 8];

    /// <summary>One program that reaches every kind of command on purpose.</summary>
    public static PubCommand[] Coverage() =>
    [
        new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "A en edited"),
        new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Insert, "b", "B nb"),
        new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "b", "B en"),
        new PubEnd(MatchedListPublishingModel.En),
        new PubPublish(MatchedListPublishingModel.En),
        new PubUnpublishInChangeset(MatchedListPublishingModel.Nb),
        new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Insert, "c", "C en"),
        new PubPublishChangeset(),
        new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "c", "C nb"),
        new PubPublish(MatchedListPublishingModel.Nb),
        new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Name, "a", "inv-cs"),
        new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Name, "a", "inv-shared"),
        new PubEnd(MatchedListPublishingModel.Nb),
        new PubUpdateScheduled(),
        new PubFork(MatchedListPublishingModel.De, Move: true),
        new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "A en before with"),
        new PubPublishWith(),
    ];
}

internal sealed class MatchedListPublishingRunner(AroniaTestHost host)
{
    private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _versionContents = new(StringComparer.Ordinal);
    private string? _entry;
    private string _changeset = "";

    public IReadOnlyDictionary<string, int> Reasons => _reasons;

    public static Task<AroniaTestHost> StartHostAsync() => MatchedListRunner.StartHostAsync(blocking: false);

    private static string Locale(int locale) => MatchedListPublishingModel.Locales[locale];

    private static JsonObject ItemJson(PubItem item) => new()
    {
        ["key"] = item.Key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject { ["label"] = item.Label, ["name"] = item.Name },
    };

    private static JsonObject FieldsJson(IReadOnlyList<PubItem> items) => new()
    {
        ["title"] = "Form",
        ["inputs"] = new JsonArray([.. items.Select(i => (JsonNode?)ItemJson(i))]),
    };

    public async Task RunAsync(IReadOnlyList<PubCommand> program)
    {
        var model = new MatchedListPublishingModel();
        await SetupAsync();
        await CheckViewsAsync(model, "setup");
        for (var index = 0; index < program.Count; index++)
        {
            var command = program[index];
            var outcome = model.Execute(command);
            try
            {
                if (!outcome.SkipCall)
                {
                    await SendAsync(command, outcome);
                }
                var key = outcome.Reason ?? (outcome.Unchanged ? "unchanged" : "ok");
                _reasons[key] = _reasons.GetValueOrDefault(key) + 1;
                foreach (var (locale, changeset, text) in outcome.Lost)
                {
                    if (!await PreservedAsync(locale, changeset, text))
                    {
                        throw new PropertyFailure($"Step {index} ({command}): text '{text}' taken from {Locale(locale)} is in no checkpoint or published version.");
                    }
                }
                await CheckViewsAsync(model, $"step {index} ({command})");
            }
            catch (Exception ex) when (ex is not PropertyFailure)
            {
                throw new PropertyFailure($"Step {index} ({command}) failed: {ex.Message}", ex);
            }
        }
    }

    private async Task SetupAsync()
    {
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = FieldsJson([new PubItem("a", "A en", "inv-a")]),
        }, HttpStatusCode.Created);
        _entry = (string)created.Json!["entry"]!["id"]!;
        foreach (var (locale, text) in new[] { ("nb", "A nb"), ("de", "A de") })
        {
            await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{_entry}/locales", new JsonObject
            {
                ["locale"] = locale,
                ["from"] = "en",
                ["target"] = "shared",
                ["fields"] = FieldsJson([new PubItem("a", text, "inv-a")]),
            }, HttpStatusCode.Created);
        }
        await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{_entry}/publish",
            new JsonObject { ["locales"] = new JsonArray("en", "nb") }, HttpStatusCode.OK);
        var changeset = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Publishing properties" }, HttpStatusCode.Created);
        _changeset = (string)changeset.Json!["id"]!;
    }

    private async Task SendAsync(PubCommand command, PubOutcome outcome)
    {
        if (command is PubUpdateScheduled)
        {
            await SendUpdateScheduledAsync(outcome);
            return;
        }
        if (command is PubPublishWith)
        {
            await SendPublishWithAsync(outcome);
            return;
        }
        HttpMethod method;
        string path;
        JsonObject? body;
        switch (command)
        {
            case PubWrite write:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                body = new JsonObject { ["locale"] = Locale(write.Locale) };
                if (write.Changeset)
                {
                    body["changeset"] = _changeset;
                }
                else
                {
                    body["target"] = "shared";
                }
                switch (write.Write)
                {
                    case PubWriteKind.Label:
                        body["set"] = new JsonObject { [$"inputs[k:{write.Key}].label"] = write.Value };
                        break;
                    case PubWriteKind.Name:
                        body["set"] = new JsonObject { [$"inputs[k:{write.Key}].name"] = write.Value };
                        break;
                    case PubWriteKind.Insert:
                        body["ops"] = new JsonArray(new JsonObject
                        {
                            ["op"] = "insert",
                            ["path"] = "inputs",
                            ["value"] = ItemJson(new PubItem(write.Key, write.Value, "inv-" + write.Key)),
                        });
                        break;
                    case PubWriteKind.Remove:
                        body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = write.Key });
                        break;
                    case PubWriteKind.Move:
                        body["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = write.Key });
                        break;
                }
                break;
            case PubUnpublish unpublish:
                path = $"entries/{_entry}/unpublish";
                method = HttpMethod.Post;
                body = new JsonObject { ["target"] = "shared", ["locales"] = new JsonArray(Locale(unpublish.Locale)) };
                break;
            case PubEnd end:
                path = $"entries/{_entry}/publish-until";
                method = HttpMethod.Post;
                body = new JsonObject
                {
                    ["target"] = "shared",
                    ["locales"] = new JsonArray(Locale(end.Locale)),
                    ["publishUntil"] = host.Clock.GetUtcNow().AddMinutes(1).ToString("O"),
                };
                break;
            case PubPublish publish:
                path = $"entries/{_entry}/publish";
                method = HttpMethod.Post;
                body = new JsonObject { ["locales"] = new JsonArray(Locale(publish.Locale)) };
                break;
            case PubFork fork:
                path = $"changesets/{_changeset}/entries";
                method = HttpMethod.Post;
                body = new JsonObject { ["entry"] = _entry, ["from"] = "shared", ["parts"] = new JsonArray(Locale(fork.Locale)) };
                if (fork.Move)
                {
                    body["move"] = true;
                }
                break;
            case PubUnpublishInChangeset unpublishInChangeset:
                path = $"entries/{_entry}/unpublish";
                method = HttpMethod.Post;
                body = new JsonObject { ["changeset"] = _changeset, ["locales"] = new JsonArray(Locale(unpublishInChangeset.Locale)) };
                break;
            case PubPublishChangeset:
                path = $"changesets/{_changeset}/publish";
                method = HttpMethod.Post;
                body = new JsonObject();
                break;
            default:
                throw new InvalidOperationException();
        }
        var (status, json, text) = await SendAsync(host.Authoring, method, path, body);
        if (outcome.Reason is not null)
        {
            var expected = outcome.Reason switch
            {
                "badPath" or "badInput" => HttpStatusCode.BadRequest,
                "component" => HttpStatusCode.NotFound,
                "fieldInvalid" or "requiredMissing" => HttpStatusCode.UnprocessableEntity,
                _ => throw new InvalidOperationException(outcome.Reason),
            };
            if (status != expected || (string?)json?["reason"] != outcome.Reason)
            {
                throw new PropertyFailure($"Step ({command}): answered {(int)status} {(string?)json?["reason"]}; the model says {outcome.Reason}: {text}");
            }
            return;
        }
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Step ({command}): answered {(int)status}; the model says it succeeds: {text}");
        }
        if (command is PubWrite && (bool?)json?["unchanged"] != outcome.Unchanged)
        {
            throw new PropertyFailure($"Step ({command}): answered unchanged {(bool?)json?["unchanged"]}; the model says {outcome.Unchanged}: {text}");
        }
        if (command is PubPublishChangeset)
        {
            await NewChangesetAsync();
        }
        if (command is PubEnd)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(2));
            await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(CancellationToken.None);
        }
    }

    private async Task NewChangesetAsync()
    {
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Publishing properties" }, HttpStatusCode.Created);
        _changeset = (string)created.Json!["id"]!;
    }

    private async Task SendUpdateScheduledAsync(PubOutcome outcome)
    {
        var scheduleBody = new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") };
        if (outcome.Reason is not null)
        {
            var refused = await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{_changeset}/schedule", scheduleBody);
            if (refused.Status != HttpStatusCode.UnprocessableEntity || (string?)refused.Json?["reason"] != outcome.Reason)
            {
                throw new PropertyFailure($"Schedule answered {(int)refused.Status} {(string?)refused.Json?["reason"]}; the model says {outcome.Reason}: {refused.Text}");
            }
            return;
        }
        var scheduled = await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{_changeset}/schedule", scheduleBody);
        if (scheduled.Status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Schedule answered {(int)scheduled.Status}; expected 200: {scheduled.Text}");
        }
        var updated = await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{_changeset}/update-scheduled", new JsonObject());
        if (updated.Status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"updateScheduled answered {(int)updated.Status}; expected 200: {updated.Text}");
        }
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(CancellationToken.None);
        await NewChangesetAsync();
    }

    private async Task SendPublishWithAsync(PubOutcome outcome)
    {
        var other = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = FieldsJson([new PubItem("a", "Other en", "inv-a")]),
        }, HttpStatusCode.Created);
        var otherId = (string)other.Json!["entry"]!["id"]!;
        var reply = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{otherId}/publish",
            new JsonObject { ["with"] = new JsonArray(_entry!) });
        if (outcome.Reason is not null)
        {
            if (reply.Status != HttpStatusCode.UnprocessableEntity || (string?)reply.Json?["reason"] != outcome.Reason)
            {
                throw new PropertyFailure($"Publish with answered {(int)reply.Status} {(string?)reply.Json?["reason"]}; the model says {outcome.Reason}: {reply.Text}");
            }
            return;
        }
        if (reply.Status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Publish with answered {(int)reply.Status}; the model says it succeeds: {reply.Text}");
        }
    }

    private async Task CheckViewsAsync(MatchedListPublishingModel model, string where)
    {
        var sharedKeys = new List<(string Locale, List<string?> Keys)>();
        for (var locale = 0; locale < 3; locale++)
        {
            var read = await ReadAsync(locale, changeset: false);
            CheckItems(read, model.SharedView(locale), $"{where} shared {Locale(locale)}");
            if (model.HasSharedDraft(locale))
            {
                sharedKeys.Add((Locale(locale), [.. read["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])]));
            }
        }
        await using (var db = await TestDb.OpenAsync(host))
        {
            for (var locale = 0; locale < 3; locale++)
            {
                var live = await db.NumberAsync("SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = $2",
                    Guid.Parse(_entry!), Locale(locale)) > 0;
                if (live != model.Live(locale))
                {
                    throw new PropertyFailure($"{where}: {Locale(locale)} live is {live}; the model says {model.Live(locale)}.");
                }
            }
        }
        if (sharedKeys.Any(k => !k.Keys.SequenceEqual(sharedKeys[0].Keys)))
        {
            throw new PropertyFailure($"{where}: shared languages differ in item keys: {string.Join(", ", sharedKeys.Select(k => $"{k.Locale} [{string.Join(", ", k.Keys)}]"))}.");
        }
        var changesetKeys = new List<(string Locale, List<string?> Keys)>();
        for (var locale = 0; locale < 3; locale++)
        {
            if (!model.HasChangesetDraft(locale))
            {
                continue;
            }
            var read = await ReadAsync(locale, changeset: true);
            CheckItems(read, model.ChangesetView(locale), $"{where} changeset {Locale(locale)}");
            if (model.PublishesInChangeset(locale) && model.DraftedBasesAlike())
            {
                changesetKeys.Add((Locale(locale), [.. read["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])]));
            }
        }
        if (changesetKeys.Any(k => !k.Keys.SequenceEqual(changesetKeys[0].Keys)))
        {
            throw new PropertyFailure($"{where}: changeset languages differ in item keys: {string.Join(", ", changesetKeys.Select(k => $"{k.Locale} [{string.Join(", ", k.Keys)}]"))}.");
        }
    }

    private async Task<JsonObject> ReadAsync(int locale, bool changeset)
    {
        var url = $"entries/{_entry}?locale={Locale(locale)}" + (changeset ? $"&changeset={_changeset}" : "");
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading {url} answered {(int)status}: {text}");
        }
        return json!.AsObject();
    }

    private static void CheckItems(JsonNode entry, IReadOnlyList<PubItem> expected, string where)
    {
        var actual = entry["fields"]!["inputs"]!.AsArray();
        if (actual.Count != expected.Count)
        {
            throw new PropertyFailure($"{where}: {actual.Count} items; the model says {expected.Count}.\nactual: {actual.ToJsonString()}");
        }
        for (var i = 0; i < actual.Count; i++)
        {
            var fields = actual[i]!["fields"]!;
            var want = expected[i];
            if ((string?)actual[i]!["key"] != want.Key || (string?)fields["label"] != want.Label || (string?)fields["name"] != want.Name)
            {
                throw new PropertyFailure($"{where}: item {i} differs from the model.\nactual: {actual.ToJsonString()}\nexpected: [{string.Join(", ", expected.Select(x => $"({x.Key},{x.Label ?? "null"},{x.Name ?? "null"})"))}]");
            }
        }
    }

    private async Task<bool> PreservedAsync(int locale, bool changeset, string text)
    {
        var code = Locale(locale);
        if (changeset && await VersionsHoldAsync($"entries/{_entry}/versions?locale={code}&kind=checkpoint&limit=100&changeset={_changeset}", text))
        {
            return true;
        }
        if (await VersionsHoldAsync($"entries/{_entry}/versions?locale={code}&kind=checkpoint&limit=100", text))
        {
            return true;
        }
        return await VersionsHoldAsync($"entries/{_entry}/versions?locale={code}&kind=published&limit=100", text);
    }

    private async Task<bool> VersionsHoldAsync(string url, string text)
    {
        var (status, json, body) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading {url} answered {(int)status}: {body}");
        }
        foreach (var item in json?["items"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var id = (string)item["id"]!;
            if (!_versionContents.TryGetValue(id, out var content))
            {
                var (versionStatus, _, versionText) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions/{id}", null);
                if (versionStatus != HttpStatusCode.OK)
                {
                    throw new PropertyFailure($"Reading version {id} answered {(int)versionStatus}: {versionText}");
                }
                _versionContents[id] = content = versionText;
            }
            if (content.Contains($"\"{text}\"", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body, HttpStatusCode expected)
    {
        var result = await SendAsync(client, method, path, body);
        if (result.Status != expected)
        {
            throw new PropertyFailure($"{method} {path} answered {(int)result.Status}; expected {(int)expected}: {result.Text}");
        }
        return result;
    }
}

public sealed class MatchedListPublishingProperties(ITestOutputHelper output)
{
    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 300;

    [Fact]
    public async Task Publishing_some_languages_and_changesets_entering_late_keep_the_languages_alike()
    {
        await using var host = await MatchedListPublishingRunner.StartHostAsync();
        var runner = new MatchedListPublishingRunner(host);
        await runner.RunAsync(MatchedListPublishingPrograms.Coverage());
        await MatchedListPublishingPrograms.Program().SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        output.WriteLine($"Matched-list publishing outcomes: {string.Join(", ", runner.Reasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"))}");
    }
}
