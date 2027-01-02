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
    InsertFirst,
    MoveFirst,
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

internal sealed record PubPublish(int Locale, bool OverChangeset = false) : PubCommand
{
    public override string Kind => OverChangeset ? "publish-over-changeset" : "publish";
}

internal sealed record PubFork(int Locale, bool Move = false, bool All = false, int[]? Others = null, bool Published = false) : PubCommand
{
    public override string Kind => (Published ? "fork-published" : Move ? "fork-move" : "fork") + (All ? "-all" : Others is { Length: > 0 } ? "-several" : "");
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

internal sealed record PubRemove(int Locale) : PubCommand
{
    public override string Kind => "remove";
}

/// <summary>Discards one language's changeset draft of a matched list; it takes the list and stored base of the source language.</summary>
internal sealed record PubDiscard(int Locale) : PubCommand
{
    public override string Kind => "discard";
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

    public string? UpdateReason { get; set; }

    /// <summary>The item that a write to the front of the list names as the one after it, or null in an empty list.</summary>
    public string? Before { get; set; }

    public bool Unchanged { get; set; }

    public bool SkipCall { get; set; }

    public List<int> Entered { get; } = [];

    public List<int> PublishedTogether { get; } = [];

    public List<(int Locale, bool Changeset, string Text)> Lost { get; } = [];

    public List<(int Locale, string Text)> ResponseLost { get; } = [];

    public List<(int Locale, List<string> Fields, List<string> Replaced)> UpdateTaken { get; } = [];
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
    /// <summary>The site's language order: the never-published language de is first and is the default.</summary>
    public static readonly int[] SiteOrder = [De, En, Nb];
    public static int Rank(int locale) => Array.IndexOf(SiteOrder, locale);
    public static List<int> InSiteOrder(IEnumerable<int> locales) =>
        [.. locales.Distinct().OrderBy(Rank).ThenBy(l => l)];

    private readonly List<PubItem>?[] _published = [[new("a", "A en", "inv-a")], [new("a", "A nb", "inv-a")], null];
    private readonly bool[] _live = [true, true, false];
    private readonly bool[] _everPublished = [true, true, false];
    // When each language last published: a later publish carried its difference to the shared drafts of the others.
    private readonly int[] _publishedAt = [0, 0, -1];
    private int _publishes;
    private readonly List<PubItem>[] _shared =
    [
        [new("a", "A en", "inv-a")],
        [new("a", "A nb", "inv-a")],
        [new("a", "A de", "inv-a")],
    ];
    // The published list a shared draft's items were edited from (null when the draft has no stored base).
    // de's shared draft was written before any language was live, so its stored base is empty, not en's list.
    private readonly List<PubItem>?[] _sharedBase = [null, null, []];
    private readonly bool[] _sharedDraft = [false, false, true];
    private readonly bool[] _sharedCarried = [false, false, false];
    private readonly bool[] _sharedShell = [false, false, false];
    // Whether the layer's draft records the matched list as changed, even when its items equal the empty default.
    private readonly bool[] _sharedEdited = [false, false, true];
    private readonly bool[] _changesetEdited = [false, false, false];
    private readonly bool[] _sharedConflict = [false, false, false];
    private readonly bool[] _sharedDefault = [false, false, false];
    private readonly List<PubItem>?[] _changeset = [null, null, null];
    // The published list each changeset draft's items are edited from (its stored base version).
    private readonly List<PubItem>?[] _changesetBase = [null, null, null];
    // Whether the layer holds a title, which publishing requires. No command here writes one, so a never-published
    // language loses it with the only draft that has it: moved into a changeset and taken out again.
    private readonly bool[] _sharedTitle = [true, true, true];
    private readonly bool[] _changesetTitle = [true, true, true];
    private readonly bool[] _changesetCarried = [false, false, false];
    private readonly bool[] _changesetConflict = [false, false, false];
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
                RunPublish(publish.Locale, outcome, publish.OverChangeset);
                break;
            case PubFork fork:
                RunFork(fork, outcome);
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
            case PubRemove remove:
                RunRemove(remove.Locale, outcome);
                break;
            case PubDiscard discard:
                RunDiscard(discard, outcome);
                break;
            case PubPublishChangeset:
                RunPublishChangeset(outcome, inResponse: true);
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

    public IReadOnlyList<PubItem> ChangesetView(int locale) => ChangesetViewOf(locale);

    private List<PubItem> ChangesetViewOf(int locale) =>
        _changeset[locale] ?? (_published[locale] ?? (_live[locale] ? _lastPublished[locale] : _lastPublished[locale]) ?? []);

    public bool HasSharedChanges(int locale) => _sharedDraft[locale] && !_sharedShell[locale];

    public bool HasSharedConflict(int locale) => _sharedConflict[locale];

    public bool HasChangesetConflict(int locale) => _changesetConflict[locale];

    private bool ChangesetHasOwnChanges(int locale)
    {
        if (_changeset[locale] is not { } items)
        {
            return false;
        }
        var baseItems = ChangesetBaseFor(locale);
        var baseHasTitle = _published[locale] is not null || _lastPublished[locale] is not null;
        return !SameItems(items, baseItems) || _changesetTitle[locale] != baseHasTitle;
    }

    private bool LiveForPublish(int locale) => _everPublished[locale] ? _live[locale] : true;

    /// <summary>The published list a draft of <paramref name="locale"/> starts from: its own, last, or the first live one.</summary>
    private List<PubItem> LiveBaseFor(int locale)
    {
        if (_published[locale] is { } live)
        {
            return Copy(live);
        }
        if (_lastPublished[locale] is { } last)
        {
            return Copy(last);
        }
        for (var other = 0; other < 3; other++)
        {
            if (_published[other] is { } published)
            {
                return Copy(published);
            }
        }
        return [];
    }

    /// <summary>
    /// Every publish is carried into a never-published language's shared draft, so its list is a change of what is live
    /// now. Another language's is a change of the version it was first edited from.
    /// </summary>
    private List<PubItem> SharedBaseFor(int locale) =>
        (_published[locale] ?? _lastPublished[locale]) is not null && _sharedBase[locale] is { } own ? Copy(own) : LiveBaseFor(locale);

    /// <summary>
    /// What a changeset's list is edited from when it changes first: a never-published language starts from the first live
    /// language as the changeset has it, which may be older than what is live.
    /// </summary>
    private List<PubItem> FirstBaseFor(int locale)
    {
        var live = Array.FindIndex(_published, l => l is not null);
        return _published[locale] is null && _lastPublished[locale] is null && live >= 0 && _changeset[live] is { } draft && !SameItems(draft, _published[live]!)
            ? ChangesetBaseFor(live)
            : LiveBaseFor(locale);
    }

    /// <summary>The live list each language starts from now, captured before a publish changes it.</summary>
    private Dictionary<int, List<PubItem>> SnapshotLiveBases() =>
        Enumerable.Range(0, 3).ToDictionary(l => l, LiveBaseFor);

    private List<PubItem> ChangesetBaseFor(int locale) =>
        _changesetBase[locale] is { } own ? Copy(own) : LiveBaseFor(locale);

    /// <summary>
    /// A never-published language is untouched only while its list in this layer has no items and no edit made it empty.
    /// A matched list that an editor emptied is an edit, as if it still held its items.
    /// </summary>
    private bool IsUntouched(int locale) =>
        _published[locale] is null && _lastPublished[locale] is null &&
        (_changeset[locale] is { } changeset
            ? changeset.Count == 0 && !_changesetEdited[locale]
            : _shared[locale].Count == 0 && !_sharedEdited[locale]);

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
            var name = old is not null && old.Name == item.Name
                ? (theirs.ContainsKey(item.Key) ? theirItem!.Name : item.Name)
                : item.Name;
            result.Add(new PubItem(item.Key, theirItem?.Label, name));
        }
        for (var i = 0; i < other.Count; i++)
        {
            var item = other[i];
            if (!afterKeys.Contains(item.Key) && !beforeKeys.Contains(item.Key))
            {
                var at = LeftoverPosition(result, other, i);
                if (at < 0)
                {
                    result.Add(item.Copy());
                }
                else
                {
                    result.Insert(at, item.Copy());
                }
            }
        }
        lost = LostTexts(other, result);
        return result;
    }

    /// <summary>
    /// Where an item of the other language that the writer neither has nor had belongs: before the next of its
    /// neighbours in that language that is already in <paramref name="result"/>, else last.
    /// </summary>
    private static int LeftoverPosition(List<PubItem> result, List<PubItem> other, int index)
    {
        static int IndexOf(List<PubItem> list, string key) => list.FindIndex(item => item.Key == key);
        for (var i = index + 1; i < other.Count; i++)
        {
            var at = IndexOf(result, other[i].Key);
            if (at >= 0)
            {
                return at;
            }
        }
        return -1;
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

    private static string? FirstOther(List<PubItem> items, PubWrite write) => items.FirstOrDefault(i => i.Key != write.Key)?.Key;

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
            case PubWriteKind.Insert or PubWriteKind.InsertFirst:
                if (index >= 0) return (null, "badInput");
                items.Insert(write.Write == PubWriteKind.InsertFirst ? 0 : items.Count, new PubItem(write.Key, write.Value, "inv-" + write.Key));
                return (items, null);
            case PubWriteKind.Remove:
                if (index < 0) return (null, "component");
                items.RemoveAt(index);
                return (items, null);
            case PubWriteKind.Move or PubWriteKind.MoveFirst:
                if (index < 0) return (null, "component");
                var moved = items[index];
                items.RemoveAt(index);
                items.Insert(write.Write == PubWriteKind.MoveFirst ? 0 : items.Count, moved);
                return (items, null);
            default:
                throw new InvalidOperationException();
        }
    }

    private List<PubItem>?[] SavedChangeset() => [.. _changeset.Select(l => l is null ? null : Copy(l))];

    private List<PubItem>?[] SavedBases() => [.. _changesetBase.Select(l => l is null ? null : Copy(l))];

    private void RestoreChangeset(List<PubItem>?[] saved, List<PubItem>?[] savedBase, bool[] savedCarried, bool[] savedConflict, bool[] savedEdited)
    {
        for (var l = 0; l < 3; l++)
        {
            _changeset[l] = saved[l];
            _changesetBase[l] = savedBase[l];
            _changesetCarried[l] = savedCarried[l];
            _changesetConflict[l] = savedConflict[l];
            _changesetEdited[l] = savedEdited[l];
        }
    }

    private void RunSharedWrite(PubWrite write, PubOutcome outcome)
    {
        var locale = write.Locale;
        var before = Copy(_shared[locale]);
        if (_published[locale] is null && _lastPublished[locale] is null && (!_sharedDraft[locale] || _sharedShell[locale]))
        {
            // A never-published language with no draft changes starts its list from another language's items,
            // with empty texts and the same invariant values.
            var source = Enumerable.Range(0, 3).Where(l => l != locale && (_published[l] is not null || _sharedDraft[l]))
                .Order().Select(l => _shared[l]).FirstOrDefault();
            if (source is not null)
            {
                before = [.. source.Select(i => new PubItem(i.Key, null, i.Name))];
            }
        }
        outcome.Before = FirstOther(before, write);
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
        if (_sharedBase[locale] is null)
        {
            _sharedBase[locale] = LiveBaseFor(locale);
        }
        _shared[locale] = after;
        _sharedDraft[locale] = true;
        _sharedCarried[locale] = false;
        _sharedShell[locale] = false;
        _sharedEdited[locale] = true;
        if (_sharedConflict[locale] && (_published[locale] ?? _lastPublished[locale]) is { } baseItems && SameItems(after, baseItems))
        {
            _sharedConflict[locale] = false;
        }
        NormalizeSharedDraft(locale);
        if (StructureChanged(before, after))
        {
            CarryToOthers(before, after, layer: 0, writer: locale, outcome, inResponse: true);
        }
    }

    private void NormalizeSharedDraft(int locale)
    {
        if (!_sharedDraft[locale])
        {
            return;
        }
        if (_live[locale] && _published[locale] is { } published && SameItems(published, _shared[locale]))
        {
            // A shared draft that changes nothing against the published version is deleted.
            _shared[locale] = Copy(published);
            _sharedDraft[locale] = false;
            _sharedCarried[locale] = false;
            _sharedShell[locale] = false;
            _sharedBase[locale] = null;
            _sharedEdited[locale] = false;
        }
        else if (!_live[locale] && SameItems(_lastPublished[locale] ?? [], _shared[locale])
            && (_lastPublished[locale] is not null || (_sharedDefault[locale] && !_sharedEdited[locale])))
        {
            // An unpublished language keeps an empty shell, which has no shared changes of its own. A list an
            // edit emptied stays an edit, even when it was a default shell before.
            _sharedDraft[locale] = true;
            _sharedCarried[locale] = false;
            _sharedShell[locale] = true;
            _sharedBase[locale] = null;
            _sharedEdited[locale] = false;
        }
    }

    private void RunWrite(PubWrite write, PubOutcome outcome)
    {
        if (!write.Changeset)
        {
            RunSharedWrite(write, outcome);
            return;
        }
        var locale = write.Locale;
        if (_unpublishedInChangeset.Contains(locale))
        {
            outcome.Reason = "badInput";
            return;
        }
        var saved = SavedChangeset();
        var savedBase = SavedBases();
        var savedCarried = (bool[])_changesetCarried.Clone();
        var savedConflict = (bool[])_changesetConflict.Clone();
        var savedEdited = (bool[])_changesetEdited.Clone();
        var lostBefore = outcome.Lost.Count;
        var responseLostBefore = outcome.ResponseLost.Count;
        var enteredBefore = outcome.Entered.Count;
        void UndoChanges()
        {
            RestoreChangeset(saved, savedBase, savedCarried, savedConflict, savedEdited);
            outcome.Lost.RemoveRange(lostBefore, outcome.Lost.Count - lostBefore);
            outcome.ResponseLost.RemoveRange(responseLostBefore, outcome.ResponseLost.Count - responseLostBefore);
            outcome.Entered.RemoveRange(enteredBefore, outcome.Entered.Count - enteredBefore);
        }
        var existed = _changeset[locale] is not null;
        var viewBefore = ChangesetViewOf(locale);
        var existing = Enumerable.Range(0, 3).Where(l => l != locale && _changeset[l] is not null).OrderBy(l => l).ToList();
        var entering = new List<int>();
        if (!existed)
        {
            if (_live[locale])
            {
                // From the published version: its own difference is empty, it only receives.
                _changeset[locale] = Copy(_published[locale]!);
                _changesetBase[locale] = Copy(_published[locale]!);
                _changesetTitle[locale] = true;
                _changesetCarried[locale] = false;
                _changesetConflict[locale] = false;
                _changesetEdited[locale] = false;
                entering.Add(locale);
            }
            else if (_sharedDraft[locale])
            {
                // From the shared draft: it brings every shared draft with it.
                _changeset[locale] = Copy(_shared[locale]);
                _changesetBase[locale] = SharedBaseFor(locale);
                _changesetTitle[locale] = _sharedTitle[locale];
                _changesetCarried[locale] = false;
                _changesetConflict[locale] = _sharedConflict[locale];
                _changesetEdited[locale] = _sharedEdited[locale];
                entering.Add(locale);
                foreach (var other in Enumerable.Range(0, 3).Where(l => l != locale && _changeset[l] is null &&
                    !_unpublishedInChangeset.Contains(l) && HasSharedChanges(l)))
                {
                    _changeset[other] = Copy(_shared[other]);
                    _changesetBase[other] = SharedBaseFor(other);
                    _changesetTitle[other] = _sharedTitle[other];
                    _changesetCarried[other] = _sharedCarried[other];
                    _changesetConflict[other] = _sharedConflict[other];
                    _changesetEdited[other] = _sharedEdited[other];
                    entering.Add(other);
                    outcome.Entered.Add(other);
                }
            }
            else
            {
                _changeset[locale] = [];
                _changesetBase[locale] = [];
                _changesetTitle[locale] = false;
                _changesetCarried[locale] = false;
                _changesetConflict[locale] = false;
                _changesetEdited[locale] = false;
            }
            if (entering.Count > 0)
            {
                ReconcileChangeset(outcome, entering, existing, inResponse: true);
            }
        }
        var layerBefore = Copy(_changeset[locale]!);
        outcome.Before = FirstOther(layerBefore, write);
        var (layerAfter, layerReason) = Apply(Copy(layerBefore), write);
        if (layerReason is not null)
        {
            UndoChanges();
            outcome.Reason = layerReason;
            return;
        }
        // A published language only receives when it enters, and so does one taken down without changes since, when it brings
        // nobody. When nobody received and the write changes nothing, it stays out.
        var onlyReceives = _live[locale] || (_sharedShell[locale] && _lastPublished[locale] is not null && entering.Count == 1);
        var staysOut = entering.Count == 0 || (onlyReceives && Enumerable.Range(0, 3).All(l => l == locale
            ? SameItems(viewBefore, layerBefore)
            : _changeset[l] is null == saved[l] is null && (saved[l] is null || SameItems(saved[l]!, _changeset[l]!))));
        if (layerAfter is null || (staysOut && SameItems(layerBefore, layerAfter)))
        {
            UndoChanges();
            outcome.Unchanged = true;
            return;
        }
        if (!SameItems(layerBefore, layerAfter))
        {
            _changesetEdited[locale] = true;
        }
        // The live languages that got the changeset's items when the writer entered.
        var reached = Enumerable.Range(0, 3).Where(l => l != locale && saved[l] is null && _changeset[l] is not null && !entering.Contains(l)).ToList();
        List<int> liveTargets = [];
        if (StructureChanged(layerBefore, layerAfter))
        {
            liveTargets = Enumerable.Range(0, 3)
                .Where(l => _changeset[l] is null && _live[l] && !_unpublishedInChangeset.Contains(l))
                .OrderBy(l => l).ToList();
            if (liveTargets.Count > 0)
            {
                foreach (var l in liveTargets)
                {
                    _changeset[l] = Copy(_published[l]!);
                    _changesetBase[l] = Copy(_published[l]!);
                    _changesetTitle[l] = true;
                    _changesetCarried[l] = true;
                    _changesetConflict[l] = false;
                    _changesetEdited[l] = false;
                }
                var existedBefore = Enumerable.Range(0, 3).Where(l => !liveTargets.Contains(l) && _changeset[l] is not null).ToList();
                ReconcileChangeset(outcome, liveTargets, existedBefore, inResponse: true);
            }
        }
        _changeset[locale] = layerAfter;
        _changesetCarried[locale] = false;
        if (_changesetConflict[locale] && !ChangesetHasOwnChanges(locale))
        {
            _changesetConflict[locale] = false;
        }
        if (StructureChanged(layerBefore, layerAfter))
        {
            CarryToOthers(layerBefore, layerAfter, layer: 1, writer: locale, outcome, inResponse: true);
        }
        // A live language that nothing reached stays out of the changeset.
        foreach (var l in reached.Concat(liveTargets).Where(l => SameItems(_changeset[l]!, _published[l]!)))
        {
            _changeset[l] = null;
            _changesetBase[l] = null;
            _changesetCarried[l] = false;
            _changesetEdited[l] = false;
        }
    }

    private void CarryToOthers(List<PubItem> before, List<PubItem> after, int layer, int writer, PubOutcome outcome, bool inResponse,
        Dictionary<int, List<PubItem>>? liveBasesBefore = null)
    {
        for (var other = 0; other < 3; other++)
        {
            if (other == writer)
            {
                continue;
            }
            List<PubItem> otherBefore;
            bool hadOwnDraft;
            if (layer == 0)
            {
                if (_published[other] is null && !_sharedDraft[other])
                {
                    continue;
                }
                otherBefore = Copy(_shared[other]);
                hadOwnDraft = _sharedDraft[other] && !_sharedShell[other] && !_sharedCarried[other];
            }
            else
            {
                if (_unpublishedInChangeset.Contains(other))
                {
                    continue;
                }
                if (_changeset[other] is null && !_live[other])
                {
                    continue;
                }
                otherBefore = _changeset[other] is not null ? Copy(_changeset[other]!) : Copy(_published[other]!);
                hadOwnDraft = _changeset[other] is not null && !_changesetCarried[other] && ChangesetHasOwnChanges(other);
            }
            var otherAfter = Carry(before, after, otherBefore, out var lost);
            if (SameItems(otherBefore, otherAfter))
            {
                continue;
            }
            if (layer == 0)
            {
                if (_sharedBase[other] is null)
                {
                    _sharedBase[other] = liveBasesBefore is not null ? Copy(liveBasesBefore[other]) : LiveBaseFor(other);
                }
                _shared[other] = otherAfter;
                _sharedDraft[other] = true;
                _sharedCarried[other] = !hadOwnDraft;
                _sharedShell[other] = false;
                _sharedEdited[other] = true;
                NormalizeSharedDraft(other);
            }
            else
            {
                if (_changesetBase[other] is null)
                {
                    _changesetBase[other] = FirstBaseFor(other);
                }
                _changeset[other] = otherAfter;
                _changesetEdited[other] = true;
                _changesetCarried[other] = !hadOwnDraft;
                if (_changesetConflict[other] && !ChangesetHasOwnChanges(other))
                {
                    _changesetConflict[other] = false;
                }
            }
            foreach (var text in lost)
            {
                outcome.Lost.Add((other, layer == 1, text));
                if (inResponse)
                {
                    outcome.ResponseLost.Add((other, text));
                }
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
            if (!_sharedDraft[locale])
            {
                _shared[locale] = Copy(old);
            }
        }
        _published[locale] = null;
        // A part without a shared draft gets an empty shell: publishing again brings it back.
        if (!_sharedDraft[locale])
        {
            _sharedDraft[locale] = true;
            _sharedCarried[locale] = false;
            _sharedShell[locale] = true;
            _sharedBase[locale] = null;
            _sharedEdited[locale] = false;
        }
    }

    private void RunPublish(int locale, PubOutcome outcome, bool overChangeset = false)
    {
        // Keep shared publishes apart from an open changeset's drafts, except in the fixed programs that edit
        // before publishing; there the draft bases keep the differences apart.
        if (!overChangeset && Enumerable.Range(0, 3).Any(l => _changeset[l] is not null))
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
        if (_sharedConflict[locale])
        {
            outcome.Reason = "fieldConflict";
            return;
        }
        var before = _published[locale] ?? _lastPublished[locale];
        var after = Copy(_shared[locale]);
        if (!_sharedTitle[locale] || after.Any(i => string.IsNullOrEmpty(i.Label)))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        if (before is not null && SameItems(before, after) && _live[locale])
        {
            outcome.Unchanged = true;
            return;
        }
        var liveBasesBefore = SnapshotLiveBases();
        _published[locale] = Copy(after);
        _publishedAt[locale] = ++_publishes;
        _live[locale] = true;
        _everPublished[locale] = true;
        _sharedDraft[locale] = false;
        _sharedCarried[locale] = false;
        _sharedShell[locale] = false;
        _sharedBase[locale] = null;
        _sharedEdited[locale] = false;
        RebaseChangesetDrafts([locale], new Dictionary<int, List<PubItem>?> { [locale] = before is null ? null : Copy(before) });
        outcome.PublishedTogether.Add(locale);
        // A first publish changes the list from the empty default, so its whole list is carried.
        if (StructureChanged(before ?? [], after))
        {
            CarryToOthers(before ?? [], after, layer: 0, writer: locale, outcome, inResponse: true, liveBasesBefore);
        }
    }

    /// <summary>
    /// Rebases the changeset drafts of published languages onto their new published versions: what equals the new
    /// version leaves the draft, what differs from it keeps its stored base and gets a conflict marker when the publish
    /// changed the list.
    /// </summary>
    private void RebaseChangesetDrafts(IEnumerable<int> locales, Dictionary<int, List<PubItem>?> oldPublished)
    {
        foreach (var locale in locales)
        {
            if (_changeset[locale] is not { } draft)
            {
                continue;
            }
            var oldBase = oldPublished.GetValueOrDefault(locale) ?? [];
            var newBase = Copy(_published[locale] ?? []);
            var wasNeverPublished = oldPublished.GetValueOrDefault(locale) is null && _lastPublished[locale] is null;
            var draftBase = wasNeverPublished && draft.Count == 0 && !_changesetEdited[locale] ? [] : ChangesetBaseFor(locale);
            if (SameItems(draft, newBase) || SameItems(draft, draftBase))
            {
                // The field is unchanged in the draft (or equals the new version): its view follows the publish.
                _changeset[locale] = Copy(newBase);
                _changesetBase[locale] = Copy(newBase);
                _changesetConflict[locale] = false;
                _changesetEdited[locale] = false;
            }
            else if (!SameItems(oldBase, newBase))
            {
                _changesetConflict[locale] = true;
            }
        }
    }

    private void DiscardShared(int locale)
    {
        if (_published[locale] is not null)
        {
            _sharedDraft[locale] = false;
            _sharedShell[locale] = false;
            _shared[locale] = Copy(_published[locale]!);
        }
        else
        {
            _sharedDraft[locale] = true;
            _sharedShell[locale] = true;
            _sharedDefault[locale] = true;
            _shared[locale] = Copy(_lastPublished[locale] ?? []);
        }
        _sharedCarried[locale] = false;
        _sharedConflict[locale] = false;
        _sharedTitle[locale] = _everPublished[locale];
        _sharedBase[locale] = null;
        _sharedEdited[locale] = false;
    }

    private void RunRemove(int locale, PubOutcome outcome)
    {
        if (_changeset[locale] is null)
        {
            outcome.Unchanged = true;
            return;
        }
        _changeset[locale] = null;
        _changesetBase[locale] = null;
        _changesetCarried[locale] = false;
        _changesetConflict[locale] = false;
        _changesetEdited[locale] = false;
    }

    /// <summary>
    /// Discards one language's changeset draft of a matched list. Its items become the source language's list, with
    /// this language's published texts, and its base becomes the version that list was edited from, with its own texts.
    /// </summary>
    private void RunDiscard(PubDiscard discard, PubOutcome outcome)
    {
        var locale = discard.Locale;
        var published = _published[locale] ?? _lastPublished[locale];
        if (_changeset[locale] is not { } draft ||
            (_published[locale] is null && !_changesetConflict[locale] && SameItems(draft, published ?? []) && _changesetTitle[locale] == published is not null))
        {
            outcome.Reason = "draft";
            return;
        }
        // The source is the site's default language when the changeset shows it, else the first in site order. The changeset
        // shows a language it has a draft of or that is published, unless it takes it down. Those it has a draft of come first.
        var available = InSiteOrder(Enumerable.Range(0, 3).Where(l => l != locale && !_unpublishedInChangeset.Contains(l) &&
            (_changeset[l] is not null || _published[l] is not null)))
            .OrderBy(l => _changeset[l] is null).ToList();
        var result = available.Count == 0 ? [] : ChangesetViewOf(available[0])
            .Select(item => published?.FirstOrDefault(i => i.Key == item.Key) is { } own ? item with { Label = own.Label } : item with { Label = null }).ToList();
        _changesetCarried[locale] = false;
        _changesetConflict[locale] = false;
        _changesetEdited[locale] = false;
        // A language that was never published has no title to go back to.
        _changesetTitle[locale] = published is not null;
        if (available.Count == 0 || SameItems(result, published ?? []))
        {
            _changeset[locale] = null;
            _changesetBase[locale] = null;
            return;
        }
        _changeset[locale] = result;
        // The base has the source's items, and this language's own texts where it has any published.
        _changesetBase[locale] = [.. ChangesetBaseFor(available[0]).Select(item => published is null
            ? item : item with { Label = published.FirstOrDefault(i => i.Key == item.Key)?.Label })];
    }

    private void RunFork(PubFork fork, PubOutcome outcome)
    {
        var parts = fork.All
            ? InSiteOrder(Enumerable.Range(0, 3).Where(l => _published[l] is not null || _sharedDraft[l] || _changeset[l] is not null))
            : InSiteOrder(new[] { fork.Locale }.Concat(fork.Others ?? []));
        if (parts.Any(l => _unpublishedInChangeset.Contains(l)))
        {
            outcome.Reason = "badInput";
            return;
        }
        var saved = SavedChangeset();
        var savedBase = SavedBases();
        var savedCarried = (bool[])_changesetCarried.Clone();
        var savedConflict = (bool[])_changesetConflict.Clone();
        var savedEdited = (bool[])_changesetEdited.Clone();
        var existing = InSiteOrder(Enumerable.Range(0, 3).Where(l => _changeset[l] is not null));
        var entering = new List<int>();
        var forked = new List<int>();
        var triggerCompanions = false;
        foreach (var l in parts)
        {
            if (_changeset[l] is not null)
            {
                continue;
            }
            var fromShared = !fork.Published && _sharedDraft[l];
            _changeset[l] = fromShared ? Copy(_shared[l]) : Copy(_published[l] ?? _lastPublished[l] ?? []);
            _changesetBase[l] = fromShared ? SharedBaseFor(l) : Copy(_published[l] ?? _lastPublished[l] ?? []);
            _changesetTitle[l] = fromShared ? _sharedTitle[l] : _everPublished[l];
            _changesetCarried[l] = fromShared ? _sharedCarried[l] : false;
            _changesetConflict[l] = fromShared && _sharedConflict[l];
            _changesetEdited[l] = fromShared && _sharedEdited[l];
            forked.Add(l);
            entering.Add(l);
            if (fromShared && HasSharedChanges(l))
            {
                triggerCompanions = true;
            }
        }
        if (triggerCompanions)
        {
            foreach (var l in Enumerable.Range(0, 3).Where(l => _changeset[l] is null && !_unpublishedInChangeset.Contains(l) && HasSharedChanges(l)))
            {
                _changeset[l] = Copy(_shared[l]);
                _changesetBase[l] = SharedBaseFor(l);
                _changesetTitle[l] = _sharedTitle[l];
                _changesetCarried[l] = _sharedCarried[l];
                _changesetConflict[l] = _sharedConflict[l];
                _changesetEdited[l] = _sharedEdited[l];
                entering.Add(l);
                forked.Add(l);
                outcome.Entered.Add(l);
            }
        }
        if (fork.Move)
        {
            foreach (var l in forked.Where(l => _sharedDraft[l]))
            {
                DiscardShared(l);
            }
        }
        entering = InSiteOrder(entering);
        if (entering.Count > 0)
        {
            ReconcileChangeset(outcome, entering, existing.Where(l => !entering.Contains(l)).ToList(), inResponse: true);
        }
        if (forked.Count == 0)
        {
            RestoreChangeset(saved, savedBase, savedCarried, savedConflict, savedEdited);
            outcome.Unchanged = true;
        }
    }

    private void ReconcileChangeset(PubOutcome outcome, IReadOnlyList<int> enteringIn, IReadOnlyList<int> existingIn, bool inResponse)
    {
        var entering = InSiteOrder(enteringIn.Where(l => _changeset[l] is not null));
        if (entering.Count == 0)
        {
            return;
        }
        var existing = InSiteOrder(existingIn.Where(l => _changeset[l] is not null));
        // Decided before anything is carried, as production does: a list that receives items here stays untouched.
        var untouched = Enumerable.Range(0, 3).Where(IsUntouched).ToHashSet();
        List<PubItem> Base(int locale) => untouched.Contains(locale) ? [] : ChangesetBaseFor(locale);
        void CarryInto(int source, IEnumerable<int> targetList)
        {
            if (untouched.Contains(source))
            {
                return;
            }
            var sourceBase = Base(source);
            var sourceCurrent = Copy(_changeset[source]!);
            if (!StructureChanged(sourceBase, sourceCurrent))
            {
                return;
            }
            foreach (var l in targetList)
            {
                var undrafted = _changeset[l] is null;
                var hadOwnChanges = !undrafted && !_changesetCarried[l] && ChangesetHasOwnChanges(l);
                var before = undrafted ? Copy(_published[l]!) : Copy(_changeset[l]!);
                var after = Carry(sourceBase, sourceCurrent, before, out var lost);
                if (SameItems(before, after))
                {
                    continue;
                }
                if (untouched.Contains(l))
                {
                    _changesetBase[l] = FirstBaseFor(l);
                }
                _changeset[l] = after;
                _changesetEdited[l] = true;
                if (undrafted || (!hadOwnChanges && !_changesetCarried[l]))
                {
                    _changesetCarried[l] = true;
                }
                if (_changesetConflict[l] && !ChangesetHasOwnChanges(l))
                {
                    _changesetConflict[l] = false;
                }
                foreach (var text in lost)
                {
                    outcome.Lost.Add((l, true, text));
                    if (inResponse)
                    {
                        outcome.ResponseLost.Add((l, text));
                    }
                }
            }
        }
        // Differences carry in site order: each existing draft's, then each entering draft's. An untouched
        // never-published draft carries nothing and only receives. Every difference is from the draft's stored
        // base version, so a publish since its edit is not a removal there.
        var targets = InSiteOrder(entering.Concat(existing)
            .Concat(Enumerable.Range(0, 3).Where(l => _changeset[l] is null && _live[l] && !_unpublishedInChangeset.Contains(l))));
        foreach (var source in existing.Concat(entering).Distinct())
        {
            CarryInto(source, targets.Where(l => l != source).ToList());
        }
        // Last, untouched never-published entering drafts take the language already there, or a live one,
        // while items that differ only because published versions differ stay different.
        int? alignSource = null;
        foreach (var l in existing.Concat(entering))
        {
            if (!untouched.Contains(l))
            {
                alignSource = l;
                break;
            }
        }
        if (alignSource is null)
        {
            for (var l = 0; l < 3; l++)
            {
                if (_changeset[l] is null && _live[l] && !_unpublishedInChangeset.Contains(l))
                {
                    alignSource = l;
                    break;
                }
            }
        }
        foreach (var locale in entering.Where(l => alignSource is not null && l != alignSource && untouched.Contains(l)))
        {
            AlignInto(locale, alignSource!.Value);
        }
        void AlignInto(int locale, int source)
        {
            var before = Copy(_changeset[locale]!);
            var sourceItems = _changeset[source] ?? _published[source] ?? _lastPublished[source] ?? [];
            var after = Carry(Base(locale), sourceItems, before, out var lost);
            if (SameItems(before, after))
            {
                return;
            }
            _changesetCarried[locale] |= !ChangesetHasOwnChanges(locale);
            _changeset[locale] = after;
            _changesetEdited[locale] = true;
            _changesetBase[locale] = FirstBaseFor(locale);
            foreach (var text in lost)
            {
                outcome.Lost.Add((locale, true, text));
                if (inResponse)
                {
                    outcome.ResponseLost.Add((locale, text));
                }
            }
        }
    }

    private void RunPublishWith(PubOutcome outcome)
    {
        // Keep publishing with another entry apart from an open changeset's drafts.
        if (Enumerable.Range(0, 3).Any(l => _changeset[l] is not null))
        {
            outcome.SkipCall = true;
            outcome.Unchanged = true;
            return;
        }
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
        if (toPublish.Any(l => _sharedConflict[l]))
        {
            outcome.Reason = "fieldConflict";
            return;
        }
        if (toPublish.Any(l => !_sharedTitle[l] || _shared[l].Any(i => string.IsNullOrEmpty(i.Label))))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        var oldPublished = new Dictionary<int, List<PubItem>?>();
        var liveBasesBefore = SnapshotLiveBases();
        _publishes++;
        foreach (var l in toPublish)
        {
            _publishedAt[l] = _publishes;
            oldPublished[l] = _published[l] is { } old ? Copy(old) : _lastPublished[l] is { } last ? Copy(last) : null;
            _published[l] = Copy(_shared[l]);
            _live[l] = true;
            _everPublished[l] = true;
            _sharedDraft[l] = false;
            _sharedCarried[l] = false;
            _sharedShell[l] = false;
            _sharedConflict[l] = false;
            _sharedBase[l] = null;
            _sharedEdited[l] = false;
        }
        RebaseChangesetDrafts(toPublish, oldPublished);
        foreach (var l in toPublish)
        {
            outcome.PublishedTogether.Add(l);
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
                var hadOwn = _sharedDraft[other] && !_sharedShell[other] && !_sharedCarried[other];
                var after = Carry(old, next, before, out var lost);
                if (SameItems(before, after))
                {
                    continue;
                }
                if (_sharedBase[other] is null)
                {
                    _sharedBase[other] = Copy(liveBasesBefore[other]);
                }
                _shared[other] = after;
                _sharedDraft[other] = true;
                _sharedCarried[other] = !hadOwn;
                _sharedShell[other] = false;
                _sharedEdited[other] = true;
                NormalizeSharedDraft(other);
                foreach (var text in lost)
                {
                    outcome.Lost.Add((other, false, text));
                    outcome.ResponseLost.Add((other, text));
                }
            }
        }
        outcome.Unchanged = toPublish.Count == 0;
    }

    private bool Completes(List<PubItem>? draft) => draft is null || draft.All(i => !string.IsNullOrEmpty(i.Label));

    private void RunPublishChangeset(PubOutcome outcome, bool inResponse)
    {
        var included = Enumerable.Range(0, 3)
            .Where(l => _changeset[l] is not null && !_unpublishedInChangeset.Contains(l))
            .ToList();
        var toPublish = included.Where(l => !(_changesetCarried[l] && !LiveForPublish(l))).ToList();
        if (toPublish.Any(l => _changesetConflict[l]))
        {
            outcome.Reason = "fieldConflict";
            return;
        }
        if (toPublish.Any(l => !_changesetTitle[l] || !Completes(_changeset[l])))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        var oldPublished = new Dictionary<int, List<PubItem>?>();
        var liveBasesBefore = SnapshotLiveBases();
        _publishes++;
        // A part with no pending change against its base isn't written by the publish, so the carry
        // after it treats that language as left out (it applies a published difference to its shared draft).
        var publishedSet = toPublish.Where(l => _published[l] is null || ChangesetHasOwnChanges(l)).ToHashSet();
        foreach (var l in toPublish)
        {
            _publishedAt[l] = _publishes;
            var old = _published[l] is { } previous ? Copy(previous) : _lastPublished[l] is { } last ? Copy(last) : null;
            oldPublished[l] = old;
            var next = Copy(_changeset[l]!);
            _published[l] = next;
            _live[l] = true;
            _everPublished[l] = true;
            _sharedTitle[l] = true;
            // As production rebases it: a shared draft with items of its own stays, with a conflict marker.
            if (!_sharedDraft[l] || _sharedShell[l] || SameItems(_shared[l], next) || (old is null && _shared[l].Count == 0 && !_sharedEdited[l]))
            {
                _shared[l] = Copy(next);
                _sharedDraft[l] = false;
                _sharedCarried[l] = false;
                _sharedShell[l] = false;
                _sharedConflict[l] = false;
                _sharedBase[l] = null;
                _sharedEdited[l] = false;
            }
            else
            {
                // A conflict needs both sides to have changed the list: a publish that left it as it was
                // (old equals next) resolves nothing, so an earlier marker stays.
                // A first publish changes it from the empty default.
                _sharedConflict[l] = SameItems(old ?? [], next)
                    ? _sharedConflict[l]
                    : !SameItems(_shared[l], next);
            }
        }
        foreach (var l in _unpublishedInChangeset)
        {
            var hadSharedDraft = _sharedDraft[l];
            if (_published[l] is { } old)
            {
                _lastPublished[l] = Copy(old);
                _published[l] = null;
                if (!hadSharedDraft)
                {
                    _shared[l] = Copy(old);
                }
            }
            _live[l] = false;
            if (!hadSharedDraft)
            {
                _sharedDraft[l] = true;
                _sharedCarried[l] = false;
                _sharedShell[l] = true;
                _sharedEdited[l] = false;
            }
        }
        foreach (var l in toPublish)
        {
            outcome.PublishedTogether.Add(l);
        }
        var listChanged = publishedSet.Where(l => StructureChanged(oldPublished[l] ?? [], _published[l]!)).ToHashSet();
        foreach (var publishedLocale in publishedSet)
        {
            var old = oldPublished[publishedLocale] ?? [];
            var next = Copy(_published[publishedLocale]!);
            if (!StructureChanged(old, next))
            {
                continue;
            }
            foreach (var other in Enumerable.Range(0, 3).Where(l => l != publishedLocale && !listChanged.Contains(l)))
            {
                var before = Copy(_shared[other]);
                var hadOwn = _sharedDraft[other] && !_sharedShell[other] && !_sharedCarried[other];
                var after = Carry(old, next, before, out var lost);
                if (SameItems(before, after))
                {
                    continue;
                }
                if (_sharedBase[other] is null)
                {
                    _sharedBase[other] = Copy(liveBasesBefore[other]);
                }
                _shared[other] = after;
                _sharedDraft[other] = true;
                _sharedShell[other] = false;
                _sharedCarried[other] = !hadOwn;
                _sharedEdited[other] = true;
                NormalizeSharedDraft(other);
                foreach (var text in lost)
                {
                    outcome.Lost.Add((other, false, text));
                    if (inResponse)
                    {
                        outcome.ResponseLost.Add((other, text));
                    }
                }
            }
        }
        for (var l = 0; l < 3; l++)
        {
            _changeset[l] = null;
            _changesetBase[l] = null;
            _changesetCarried[l] = false;
            _changesetConflict[l] = false;
            _changesetEdited[l] = false;
        }
        _unpublishedInChangeset.Clear();
    }

    /// <summary>A shared draft nobody edited: the language's base with what each later publish carried to it.</summary>
    private List<PubItem> UneditedShared(int locale)
    {
        var own = _publishedAt[locale] >= 0 ? locale : Array.FindIndex(_published, p => p is not null);
        var list = Copy(LiveBaseFor(locale));
        foreach (var l in Enumerable.Range(0, 3).Where(l => own >= 0 && l != locale && _publishedAt[l] > _publishedAt[own]).OrderBy(l => _publishedAt[l]))
        {
            list = Carry(LiveBaseFor(locale), (_published[l] ?? _lastPublished[l])!, list, out _);
        }
        return list;
    }

    /// <summary>
    /// Takes each shared item the changeset removed back into <paramref name="list"/>, at its place, from this
    /// language's shared draft if it has it, else its published version, else empty. Returns whether anything came back.
    /// </summary>
    private bool ApplyBringBack(List<PubItem> list, int locale, IReadOnlyDictionary<string, (PubItem Item, List<PubItem> TemplateOrder)> brought, bool taken)
    {
        var changed = false;
        var sharedItems = _shared[locale];
        var publishedItems = _published[locale] ?? _lastPublished[locale];
        foreach (var (key, template) in brought.OrderBy(p => p.Value.Item.Key, StringComparer.Ordinal))
        {
            if (list.Any(i => i.Key == key))
            {
                continue;
            }
            var fromShared = taken || (!_live[locale] && _sharedDraft[locale]) ? sharedItems.FirstOrDefault(i => i.Key == key) : null;
            var fromPublished = publishedItems?.FirstOrDefault(i => i.Key == key);
            PubItem item;
            List<PubItem> order;
            if (fromShared is not null)
            {
                item = fromShared.Copy();
                order = sharedItems;
            }
            else if (fromPublished is not null)
            {
                item = fromPublished.Copy();
                order = publishedItems!;
            }
            else
            {
                item = new PubItem(key, null, template.Item.Name);
                order = template.TemplateOrder;
            }
            var at = -1;
            var index = order.FindIndex(i => i.Key == key);
            if (index >= 0)
            {
                for (var i = index + 1; i < order.Count && at < 0; i++)
                {
                    var position = list.FindIndex(item => item.Key == order[i].Key);
                    if (position >= 0)
                    {
                        at = position;
                    }
                }
                if (at < 0)
                {
                    for (var i = index - 1; i >= 0 && at < 0; i--)
                    {
                        var position = list.FindIndex(item => item.Key == order[i].Key);
                        if (position >= 0)
                        {
                            at = position + 1;
                        }
                    }
                }
            }
            if (at < 0)
            {
                list.Add(item);
            }
            else
            {
                list.Insert(at, item);
            }
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Merges a shared draft's matched list into a changeset draft's list by item key, as
    /// <c>changesets.updateScheduled</c> does: a change only in the shared draft or only in the changeset draft is
    /// kept, and where both changed the same value the shared draft wins.
    /// </summary>
    private static (List<PubItem> Items, bool Replaced) MergeShared(
        List<PubItem> before, List<PubItem> shared, List<PubItem> changeset, bool neverLive)
    {
        var baseIndex = before.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var sharedIndex = shared.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var changesetIndex = changeset.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        static bool Same(PubItem a, PubItem b) => a.Label == b.Label && a.Name == b.Name;
        var replaced = false;
        var merged = new Dictionary<string, PubItem>(StringComparer.Ordinal);
        foreach (var key in sharedIndex.Keys.Concat(changesetIndex.Keys).Distinct(StringComparer.Ordinal))
        {
            var hasBase = baseIndex.TryGetValue(key, out var baseItem);
            var hasShared = sharedIndex.TryGetValue(key, out var sharedItem);
            var hasChangeset = changesetIndex.TryGetValue(key, out var changesetItem);
            if (hasShared && hasChangeset)
            {
                string? MergeText(string? baseText, string? sharedText, string? changesetText)
                {
                    var sharedChanged = sharedText != baseText;
                    if (!sharedChanged)
                    {
                        return changesetText;
                    }
                    if (changesetText != baseText && sharedText != changesetText)
                    {
                        replaced = true;
                    }
                    return sharedText;
                }
                merged[key] = new PubItem(key,
                    MergeText(baseItem?.Label, sharedItem!.Label, changesetItem!.Label),
                    MergeText(baseItem?.Name, sharedItem.Name, changesetItem.Name));
            }
            else if (hasShared)
            {
                // A never-published language's text brings back no item the changeset removed.
                if (!hasBase || (neverLive ? sharedItem!.Name != baseItem!.Name : !Same(sharedItem!, baseItem!)))
                {
                    merged[key] = sharedItem!.Copy();
                    replaced |= hasBase;
                }
            }
            else if (hasChangeset)
            {
                if (!hasBase)
                {
                    merged[key] = changesetItem!.Copy();
                }
                else
                {
                    replaced |= !Same(changesetItem!, baseItem!);
                }
            }
        }
        var baseOrder = before.Select(i => i.Key).ToList();
        var sharedOrder = shared.Select(i => i.Key).ToList();
        var changesetOrder = changeset.Select(i => i.Key).ToList();
        var baseSet = baseOrder.ToHashSet(StringComparer.Ordinal);
        var sharedSet = sharedOrder.ToHashSet(StringComparer.Ordinal);
        var changesetSet = changesetOrder.ToHashSet(StringComparer.Ordinal);
        var sharedCommon = sharedOrder.Where(baseSet.Contains).ToList();
        var changesetCommon = changesetOrder.Where(baseSet.Contains).ToList();
        var sharedReordered = !sharedCommon.SequenceEqual(baseOrder.Where(sharedSet.Contains), StringComparer.Ordinal);
        var changesetReordered = !changesetCommon.SequenceEqual(baseOrder.Where(changesetSet.Contains), StringComparer.Ordinal);
        if (sharedReordered && changesetReordered && !sharedCommon.SequenceEqual(changesetCommon, StringComparer.Ordinal))
        {
            replaced = true;
        }
        var kept = merged.Keys.ToHashSet(StringComparer.Ordinal);
        var preferred = sharedReordered ? sharedOrder : changesetOrder;
        var other = sharedReordered ? changesetOrder : sharedOrder;
        var order = new List<string>();
        foreach (var key in preferred)
        {
            if (kept.Contains(key) && !order.Contains(key, StringComparer.Ordinal))
            {
                order.Add(key);
            }
        }
        for (var i = 0; i < other.Count; i++)
        {
            var key = other[i];
            if (!kept.Contains(key) || order.Contains(key, StringComparer.Ordinal))
            {
                continue;
            }
            var at = -1;
            for (var j = i + 1; j < other.Count; j++)
            {
                if (order.IndexOf(other[j]) is var index and >= 0)
                {
                    at = index;
                    break;
                }
            }
            if (at >= 0)
            {
                order.Insert(at, key);
            }
            else
            {
                order.Add(key);
            }
        }
        foreach (var key in kept.Order(StringComparer.Ordinal))
        {
            if (!order.Contains(key, StringComparer.Ordinal))
            {
                order.Add(key);
            }
        }
        return ([.. order.Select(key => merged[key].Copy())], replaced);
    }

    private void RunUpdateScheduled(PubOutcome outcome)
    {
        if (!Enumerable.Range(0, 3).Any(l => _changeset[l] is not null))
        {
            outcome.SkipCall = true;
            outcome.Unchanged = true;
            return;
        }
        // Schedule validates the changeset as it stands.
        var drafted = InSiteOrder(Enumerable.Range(0, 3).Where(l => _changeset[l] is not null));
        var scheduled = drafted.Where(l => !_unpublishedInChangeset.Contains(l))
            .Where(l => !(_changesetCarried[l] && !LiveForPublish(l))).ToList();
        if (scheduled.Any(l => _changesetConflict[l]))
        {
            outcome.Reason = "fieldConflict";
            return;
        }
        if (scheduled.Any(l => !_changesetTitle[l] || !Completes(_changeset[l])))
        {
            outcome.Reason = "requiredMissing";
            return;
        }
        if (drafted.Any(HasSharedChanges) && Enumerable.Range(0, 3).Any(l => _sharedConflict[l]))
        {
            outcome.UpdateReason = "fieldConflict";
            return;
        }
        var merges = new (List<PubItem> Items, bool Replaced)?[3];
        foreach (var l in drafted.Where(HasSharedChanges))
        {
            // An untouched empty list is no change in a never-published language's shared draft; an edited
            // empty list is a removal and merges like any other.
            if (_shared[l].Count == 0 && _published[l] is null && _lastPublished[l] is null && !_sharedEdited[l])
            {
                merges[l] = (Copy(_changeset[l]!), false);
                continue;
            }
            // A never-published language has no text to compare with: its base is a live language's items without texts.
            var neverLive = _published[l] is null && _lastPublished[l] is null;
            merges[l] = MergeShared([.. ChangesetBaseFor(l).Select(i => neverLive ? i with { Label = null } : i)], Copy(_shared[l]), _changeset[l]!, neverLive);
        }
        // Rule 1: a language in the changeset with a shared draft brings every shared draft in. One whose merge changes
        // nothing in the changeset isn't taken, and keeps its shared draft.
        var taken = !drafted.Any(l => HasSharedChanges(l) && !_unpublishedInChangeset.Contains(l)) ? [] : Enumerable.Range(0, 3)
            .Where(l => !_unpublishedInChangeset.Contains(l) && HasSharedChanges(l) &&
                (merges[l] is not { } merge || !SameItems(_changeset[l]!, merge.Items) || (_sharedTitle[l] && !_changesetTitle[l])))
            .ToList();
        // The rule: a taken shared draft that changed an item the changeset removed brings it back in every language,
        // at its place, each language from its own shared draft, else its published version, else empty.
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in drafted)
        {
            foreach (var item in ChangesetBaseFor(l))
            {
                if (!_changeset[l]!.Any(i => i.Key == item.Key))
                {
                    removed.Add(item.Key);
                }
            }
        }
        var brought = new Dictionary<string, (PubItem Item, List<PubItem> TemplateOrder)>(StringComparer.Ordinal);
        foreach (var l in InSiteOrder(taken))
        {
            var baseList = ChangesetBaseFor(l);
            var unedited = UneditedShared(l);
            var neverPublished = _published[l] is null && _lastPublished[l] is null;
            foreach (var sharedItem in _shared[l])
            {
                if (!removed.Contains(sharedItem.Key))
                {
                    continue;
                }
                bool Differs(List<PubItem> from) => from.FirstOrDefault(i => i.Key == sharedItem.Key) is not { } item ||
                    item.Name != sharedItem.Name || (!neverPublished && (item.Label ?? "") != (sharedItem.Label ?? ""));
                if (Differs(baseList) && Differs(unedited))
                {
                    brought.TryAdd(sharedItem.Key, (sharedItem.Copy(), Copy(_shared[l])));
                }
            }
        }
        // A shared draft whose own merge changes nothing is taken as well when an item comes back in its language.
        // An untouched empty list is no change in a never-published language, so its shared draft stays.
        foreach (var l in drafted.Where(l => merges[l] is not null && !taken.Contains(l) && !_unpublishedInChangeset.Contains(l) &&
            (_shared[l].Count > 0 || _published[l] is not null || _lastPublished[l] is not null || _sharedEdited[l])).ToList())
        {
            if (ApplyBringBack(Copy(merges[l]!.Value.Items), l, brought, taken: true))
            {
                taken.Add(l);
            }
        }
        taken = InSiteOrder(taken);
        // Candidate drafts after taking shared in (not written yet).
        var candidate = new List<PubItem>?[3];
        var candidateCarried = new bool[3];
        var candidateReplaced = new bool[3];
        var candidateTitle = Enumerable.Range(0, 3)
            .Select(l => (_changeset[l] is not null && _changesetTitle[l]) || (taken.Contains(l) && _sharedTitle[l])).ToArray();
        for (var l = 0; l < 3; l++)
        {
            if (taken.Contains(l))
            {
                candidate[l] = merges[l] is { } merge ? merge.Items : Copy(_shared[l]);
                var added = ApplyBringBack(candidate[l]!, l, brought, taken: true);
                candidateReplaced[l] = (merges[l]?.Replaced ?? false) || added;
                candidateCarried[l] = _changeset[l] is not null ? _changesetCarried[l] && _sharedCarried[l] : _sharedCarried[l];
            }
            else if (_changeset[l] is not null)
            {
                candidate[l] = Copy(_changeset[l]!);
                ApplyBringBack(candidate[l]!, l, brought, taken: false);
                candidateCarried[l] = _changesetCarried[l];
            }
        }
        if (taken.Count == 0)
        {
            var wouldPublish = Enumerable.Range(0, 3)
                .Where(l => candidate[l] is not null && !_unpublishedInChangeset.Contains(l) && !(candidateCarried[l] && !LiveForPublish(l)))
                .ToList();
            if (wouldPublish.Any(l => !candidateTitle[l] || !Completes(candidate[l])))
            {
                outcome.UpdateReason = "requiredMissing";
                return;
            }
            outcome.Unchanged = true;
            RunPublishChangeset(outcome, inResponse: false);
            return;
        }
        var oldViews = Enumerable.Range(0, 3).Select(l => Copy(ChangesetViewOf(l))).ToArray();
        var savedChangeset = _changeset.Select(l => l is null ? null : Copy(l)).ToArray();
        var savedChangesetCarried = (bool[])_changesetCarried.Clone();
        var savedChangesetTitle = (bool[])_changesetTitle.Clone();
        var savedChangesetEdited = (bool[])_changesetEdited.Clone();
        var savedShared = _shared.Select(Copy).ToArray();
        var savedSharedDraft = (bool[])_sharedDraft.Clone();
        var savedSharedShell = (bool[])_sharedShell.Clone();
        var savedSharedCarried = (bool[])_sharedCarried.Clone();
        var savedSharedDefault = (bool[])_sharedDefault.Clone();
        var savedSharedTitle = (bool[])_sharedTitle.Clone();
        var savedSharedConflict = (bool[])_sharedConflict.Clone();
        var savedSharedEdited = (bool[])_sharedEdited.Clone();
        var savedLost = outcome.Lost.Count;
        var savedResponseLost = outcome.ResponseLost.Count;
        var savedEntered = outcome.Entered.Count;
        var savedTaken = outcome.UpdateTaken.Count;
        var existing = InSiteOrder(drafted.Where(l => !taken.Contains(l)));
        // An item the shared drafts removed goes in every language, also where the changeset changed a value in it.
        var sharedTakes = taken.Where(l => _shared[l].Count > 0 || _published[l] is not null || _lastPublished[l] is not null).ToList();
        var gone = sharedTakes.SelectMany(l => ChangesetBaseFor(l).Where(i => _shared[l].All(s => s.Key != i.Key))).Select(i => i.Key)
            .Except(taken.SelectMany(l => candidate[l]!.Concat(_shared[l])).Select(i => i.Key)).ToHashSet(StringComparer.Ordinal);
        foreach (var l in existing.Where(l => candidate[l]!.Any(i => gone.Contains(i.Key))))
        {
            var left = candidate[l]!.Where(i => !gone.Contains(i.Key)).ToList();
            foreach (var text in LostTexts(candidate[l]!, left))
            {
                outcome.Lost.Add((l, true, text));
                outcome.ResponseLost.Add((l, text));
            }
            if (!_changesetCarried[l] && !ChangesetHasOwnChanges(l))
            {
                _changesetCarried[l] = true;
            }
            candidate[l] = left;
        }
        for (var l = 0; l < 3; l++)
        {
            if (candidate[l] is not null)
            {
                _changesetEdited[l] = _changesetEdited[l] || !SameItems(_changeset[l] ?? [], candidate[l]!);
                _changeset[l] = candidate[l];
            }
            if (taken.Contains(l))
            {
                _changesetEdited[l] |= _sharedEdited[l];
                _changesetCarried[l] = candidateCarried[l];
                _changesetTitle[l] = candidateTitle[l];
                DiscardShared(l);
            }
        }
        ReconcileChangeset(outcome, taken, drafted, inResponse: true);
        // The scheduled changeset is validated after the taken shared drafts and their reconciliation.
        var afterTaken = Enumerable.Range(0, 3)
            .Where(l => _changeset[l] is not null && !_unpublishedInChangeset.Contains(l) && !(_changesetCarried[l] && !LiveForPublish(l)))
            .ToList();
        if (afterTaken.Any(l => !_changesetTitle[l] || !Completes(_changeset[l])))
        {
            for (var l = 0; l < 3; l++)
            {
                _changeset[l] = savedChangeset[l];
                _changesetCarried[l] = savedChangesetCarried[l];
                _changesetTitle[l] = savedChangesetTitle[l];
                _changesetEdited[l] = savedChangesetEdited[l];
                _shared[l] = savedShared[l];
                _sharedDraft[l] = savedSharedDraft[l];
                _sharedShell[l] = savedSharedShell[l];
                _sharedCarried[l] = savedSharedCarried[l];
                _sharedDefault[l] = savedSharedDefault[l];
                _sharedTitle[l] = savedSharedTitle[l];
                _sharedConflict[l] = savedSharedConflict[l];
                _sharedEdited[l] = savedSharedEdited[l];
            }
            outcome.Lost.RemoveRange(savedLost, outcome.Lost.Count - savedLost);
            outcome.ResponseLost.RemoveRange(savedResponseLost, outcome.ResponseLost.Count - savedResponseLost);
            outcome.Entered.RemoveRange(savedEntered, outcome.Entered.Count - savedEntered);
            outcome.UpdateTaken.RemoveRange(savedTaken, outcome.UpdateTaken.Count - savedTaken);
            outcome.UpdateReason = "requiredMissing";
            return;
        }
        foreach (var l in InSiteOrder(taken))
        {
            var oldView = oldViews[l];
            var newItems = candidate[l] ?? [];
            // The title is only ever missing or the same, so it is taken in where the changeset shows none.
            List<string> fields = [];
            if (savedSharedTitle[l] && (savedChangeset[l] is null || !savedChangesetTitle[l]) && _published[l] is null && _lastPublished[l] is null)
            {
                fields.Add("title");
            }
            if (!SameItems(oldView, newItems))
            {
                fields.Add("inputs");
            }
            if (fields.Count == 0)
            {
                continue;
            }
            var replacedFields = savedChangeset[l] is not null && candidateReplaced[l]
                ? new List<string> { "inputs" }
                : [];
            outcome.UpdateTaken.Add((l, fields, replacedFields));
        }
        foreach (var l in taken.Where(l => !drafted.Contains(l)))
        {
            outcome.Entered.Add(l);
        }
        RunPublishChangeset(outcome, inResponse: false);
    }
}

internal static class MatchedListPublishingPrograms
{
    private static readonly Gen<string> Key = Gen.Int[0, 2].Select(i => new[] { "a", "b", "c" }[i]);
    private static readonly Gen<string?> Text = Gen.Int[0, 5].Select(i => new string?[] { "Alpha", "Beta", "Gamma", "", null, "Delta" }[i]);
    private static readonly Gen<int> Locale = Gen.Int[0, 2];
    private static readonly Gen<PubWriteKind> WriteKind = Gen.Int[0, 6].Select(i => (PubWriteKind)i);

    private static Gen<PubCommand> Command() => Gen.Frequency(
        (8, Gen.Select(Locale, WriteKind, Key, Text, (locale, kind, key, text) => (PubCommand)new PubWrite(locale, false, kind, key, text))),
        (6, Gen.Select(Locale, WriteKind, Key, Text, (locale, kind, key, text) => (PubCommand)new PubWrite(locale, true, kind, key, text))),
        (2, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubUnpublish(l))),
        (2, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubEnd(l))),
        (3, Gen.Select(Locale, Gen.Bool, (l, over) => (PubCommand)new PubPublish(l, over))),
        (3, Gen.Select(Locale, l => (PubCommand)new PubFork(l))),
        (2, Gen.Select(Locale, l => (PubCommand)new PubFork(l, Published: true))),
        (2, Gen.Select(Locale, l => (PubCommand)new PubRemove(l))),
        (2, Gen.Select(Locale, l => (PubCommand)new PubDiscard(l))),
        (1, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubFork(l, Move: true))),
        (1, Gen.Select(Locale, l => (PubCommand)new PubFork(l, Move: true, All: true))),
        (1, Gen.Select(Gen.Int[0, 2], i => new[] { (0, 1), (0, 2), (1, 2) }[i])
            .Select(p => (PubCommand)new PubFork(p.Item1, Move: true, Others: [p.Item2]))),
        (1, Gen.Select(Gen.Int[1, 2], l => (PubCommand)new PubUnpublishInChangeset(l))),
        (1, Gen.Const<PubCommand>(new PubPublishWith())),
        (4, Gen.Const<PubCommand>(new PubUpdateScheduled())),
        (3, Gen.Const<PubCommand>(new PubPublishChangeset())));

    /// <summary>Half the programs end with changesets.updateScheduled, after the edits they made.</summary>
    public static Gen<PubCommand[]> Program() => Gen.Select(Command().Array[1, 8], Gen.Bool,
        (program, end) => end ? [.. program, new PubUpdateScheduled()] : program);

    /// <summary>Programs whose changeset publish took a live item away that nobody had removed.</summary>
    public static PubCommand[][] LiveItems() =>
    [
        // Seed 3f2aFnj9c5Ha: updateScheduled publishes two live languages from equal versions with different items.
        [
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Remove, "c", "Alpha"),
            new PubPublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "Beta"),
            new PubUnpublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Insert, "c", "Alpha"),
            new PubPublishWith(),
            new PubUpdateScheduled(),
        ],
        // Seed 7xx0D2uML50c: updateScheduled brings back a shared item the changeset removed.
        [
            new PubFork(MatchedListPublishingModel.Nb, Move: true, Others: [MatchedListPublishingModel.De]),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "b", "Alpha"),
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "a", "Gamma"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "Gamma"),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubUpdateScheduled(),
        ],
        // The writer enters with the live language it carries to, and the write takes the carried item away again.
        [
            new PubFork(MatchedListPublishingModel.De, Move: true),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Insert, "b", "B de"),
            new PubRemove(MatchedListPublishingModel.En),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "b", null),
        ],
        // Seed 04MekvAVeya4: a live language enters by carry and ends where it was.
        [
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Insert, "b", null),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "b", "Alpha"),
            new PubFork(MatchedListPublishingModel.En, Move: true, Others: [MatchedListPublishingModel.Nb]),
            new PubFork(MatchedListPublishingModel.De, Move: true),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Move, "a", "Beta"),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "b", "Delta"),
        ],
        // An item published in one language only, then both languages enter the changeset by a write.
        [
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Insert, "b", "B nb"),
            new PubPublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Label, "a", "A en changed"),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "a", "A nb changed"),
            new PubPublishChangeset(),
        ],
        // A never-published language nobody changed enters from the published version and is taken out again.
        [
            new PubFork(MatchedListPublishingModel.De, Published: true),
            new PubRemove(MatchedListPublishingModel.De),
            new PubPublishChangeset(),
        ],
    ];

    /// <summary>A scheduled changeset takes in a shared list edit beside its own item edit, merging them by item key.</summary>
    public static PubCommand[][] Merges() =>
    [
        // The shared drafts remove an item the changeset typed in: it goes, is reported replaced and gets a checkpoint.
        [
            new PubUnpublishInChangeset(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "b", "B nb"),
            new PubPublish(MatchedListPublishingModel.En),
            new PubPublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "b", "B nb typed"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Remove, "b", null),
            new PubUpdateScheduled(),
        ],
        [
            new PubUnpublishInChangeset(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Insert, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "b", "B nb"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "a", "A nb shared"),
            new PubUpdateScheduled(),
        ],
        [
            new PubUnpublishInChangeset(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Label, "a", "A en changeset"),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "a", "A nb changeset"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "a", "A nb shared"),
            new PubUpdateScheduled(),
        ],
        // Both sides reorder the list differently: the shared order wins and the field is reported replaced.
        [
            new PubUnpublishInChangeset(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "c", "C en"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "b", "B nb"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "c", "C nb"),
            new PubPublish(MatchedListPublishingModel.En),
            new PubPublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Move, "a", null),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Move, "b", null),
            new PubUpdateScheduled(),
        ],
        // en's shared text brings the item back in every language: nb gets its own live text, not an empty one.
        [
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "a", null),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "A en edited"),
            new PubUpdateScheduled(),
        ],
        // Publishing en only carried its invariant value to nb's shared draft: the item the changeset removes stays away.
        [
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Name, "a", "inv-new"),
            new PubPublish(MatchedListPublishingModel.En),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "a", null),
            new PubUpdateScheduled(),
        ],
        // Seed ba6HfGZZ_PY1: the shared drafts removed an item the changeset gave another value in a never-published language.
        [
            new PubFork(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Name, "a", "inv-cs"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Remove, "a", null),
            new PubUpdateScheduled(),
        ],
        // A never-published language starts again in the shared drafts: its empty texts don't replace the changeset's.
        [
            new PubFork(MatchedListPublishingModel.De, Move: true),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Name, "a", "inv-shared"),
            new PubUpdateScheduled(),
        ],
        // A never-published language: the shared item text wins, is reported replaced and gets a checkpoint.
        [
            new PubUnpublishInChangeset(MatchedListPublishingModel.De),
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Label, "a", "A de changeset"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "a", "A de shared"),
            new PubUpdateScheduled(),
        ],
        // Seed byFBm83mNIH2: the texts of de, never published, don't bring back an item the changeset removed.
        [
            new PubFork(MatchedListPublishingModel.En),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Remove, "a", null),
            new PubRemove(MatchedListPublishingModel.En),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Label, "c", "Beta"),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubUpdateScheduled(),
            new PubUpdateScheduled(),
            new PubFork(MatchedListPublishingModel.De),
            new PubUpdateScheduled(),
        ],
        // Seed 1Y8ZsImwIqA6: publishing a changeset that leaves a language's list as it was does not conflict
        // with that language's shared draft removal; updateScheduled takes the removal and the changeset's label.
        [
            new PubFork(MatchedListPublishingModel.Nb, Move: true),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Remove, "a", "Beta"),
            new PubPublishChangeset(),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "a", "Gamma"),
            new PubUpdateScheduled(),
        ],
        // Seed bnLPJFZXKh84: an explicit empty shared text in a never-published language is a change that wins
        // over the changeset's text, so updateScheduled refuses with requiredMissing.
        [
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "a", ""),
            new PubUpdateScheduled(),
        ],
        // Issue 1161: nb's shared draft holds nothing the changeset lacks, but the item that en's shared draft brings back
        // comes back in nb too. So nb's shared draft is taken and discarded, and nb has the changeset's text afterwards.
        [
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "Beta"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "b", "Beta"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "b", "Beta"),
            new PubPublish(MatchedListPublishingModel.En),
            new PubPublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Name, "b", "Alpha"),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Name, "b", "Alpha"),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "b", "Delta"),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "a", null),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "Gamma"),
            new PubUpdateScheduled(),
        ],
        // Issue 1161, seed 2k67QtLo_TY1: the changeset removes an item in every language and en's shared draft brings it
        // back. updateScheduled takes every language whose list changes by that.
        [
            new PubPublishChangeset(),
            new PubUpdateScheduled(),
            new PubPublish(MatchedListPublishingModel.En),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Remove, "a", null),
            new PubFork(MatchedListPublishingModel.De, Move: true),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "Alpha"),
            new PubFork(MatchedListPublishingModel.Nb, Published: true),
            new PubFork(MatchedListPublishingModel.Nb, Published: true),
            new PubUpdateScheduled(),
        ],
        // Seed 95svMMY9RIQ1: de's discarded shell receives a carried item and de removes it again. The emptied list is
        // de's edit, so updateScheduled takes de as well as the shared removals of en and nb, warning textsLost for de.
        [
            new PubFork(MatchedListPublishingModel.De, Move: true, All: true),
            new PubFork(MatchedListPublishingModel.En, Published: true),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Name, "a", "Gamma"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Remove, "a", "Gamma"),
            new PubDiscard(MatchedListPublishingModel.En),
            new PubUpdateScheduled(),
        ],
        // de's shared draft is edited to empty, then de's changeset adds b and publishes it. The edited-empty shared
        // draft stays with a conflict marker over [b] instead of being overwritten as an untouched shell.
        [
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Remove, "a", null),
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Insert, "b", "B de"),
            new PubRemove(MatchedListPublishingModel.En),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubPublishChangeset(),
        ],
        // Seed 0WFZ7sLGZcK7: de's shared draft was written before any language was live, so its stored base is empty.
        // Publishing de keeps that edited-empty shared draft, and forking nb from shared must not treat de's empty
        // draft as a removal of en's item before updateScheduled merges the shared insert.
        [
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Remove, "a", null),
            new PubPublishChangeset(),
            new PubFork(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Insert, "c", "Gamma"),
            new PubUpdateScheduled(),
        ],
        // Seed aiBowMLFbcI3: forking every part with move leaves de's shared draft an empty shell. Removing its item
        // in the shared draft is an edit, so updateScheduled takes de in instead of treating it as untouched.
        [
            new PubDiscard(MatchedListPublishingModel.En),
            new PubFork(MatchedListPublishingModel.En, Move: true, All: true),
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Remove, "a", "Beta"),
            new PubUpdateScheduled(),
        ],
    ];

    /// <summary>Programs where publishing a changeset leaves a shared draft with or without a conflict marker.</summary>
    public static PubCommand[][] Conflicts() =>
    [
        // A changeset draft that leaves the published list as it was doesn't conflict with a shared draft:
        // neither side changed the list against the published version, so publishing the shared draft succeeds.
        [
            new PubFork(MatchedListPublishingModel.En, Published: true),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "A en shared"),
            new PubPublishChangeset(),
            new PubPublish(MatchedListPublishingModel.En),
        ],
        // A first publish changes the empty default, so a changeset publish with a different shared draft conflicts.
        [
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "a", "A de shared"),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Label, "a", "A de changeset"),
            new PubPublishChangeset(),
            new PubPublish(MatchedListPublishingModel.De),
        ],
        // A changeset publish that leaves en's list as it was keeps the conflict marker of en's shared draft,
        // so publishing en from the shared draft still conflicts.
        [
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "a", "Shared en"),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Label, "a", "Published en"),
            new PubPublishChangeset(),
            new PubFork(MatchedListPublishingModel.En, Published: true),
            new PubPublishChangeset(),
            new PubPublish(MatchedListPublishingModel.En),
        ],
    ];

    /// <summary>Programs where a first publish carries its new items to languages in the changeset with no changes.</summary>
    public static PubCommand[][] FirstPublishes() =>
    [
        // Seed e3oFzQ3FMka2: en and nb have changeset drafts equal to their published versions, so the carry
        // after de's first publish treats them as left out and adds de's item to their shared drafts.
        [
            new PubFork(MatchedListPublishingModel.De, Move: true, All: true),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Remove, "a", ""),
            new PubPublishChangeset(),
        ],
        // Seed 7g0Hv4R_Xyk4: de's first publish has an empty list, so it doesn't change its list from the empty
        // default. en's publish removes a, which carries into nb's shared draft and de's shared draft too, since
        // de's published list didn't change.
        [
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Remove, "a", ""),
            new PubFork(MatchedListPublishingModel.En, Move: true, Others: [MatchedListPublishingModel.Nb]),
            new PubUnpublish(MatchedListPublishingModel.Nb),
            new PubFork(MatchedListPublishingModel.En),
            new PubFork(MatchedListPublishingModel.En, Published: true),
            new PubUnpublishInChangeset(MatchedListPublishingModel.De),
            new PubPublishChangeset(),
        ],
        // Issue 1157: de's first publish removes a in its changeset while en and nb, left out with shared
        // drafts holding a, b, are carried only additions. Their item order stays a, b.
        [
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "b", "B de"),
            new PubFork(MatchedListPublishingModel.De),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Remove, "a", null),
            new PubRemove(MatchedListPublishingModel.En),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubPublishChangeset(),
        ],
        // Issue 1187, seed 89cBJE1urMG1: de's single-language first publish while a changeset is open carries its
        // new item c to en's and nb's shared drafts.
        [
            new PubFork(MatchedListPublishingModel.De, Published: true),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Insert, "c", "Gamma"),
            new PubFork(MatchedListPublishingModel.De, Move: true),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.MoveFirst, "c", "Beta"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.InsertFirst, "c", ""),
            new PubFork(MatchedListPublishingModel.Nb, Move: true),
            new PubPublish(MatchedListPublishingModel.De, OverChangeset: true),
            new PubDiscard(MatchedListPublishingModel.En),
            new PubUpdateScheduled(),
        ],
    ];

    /// <summary>Programs where languages enter or re-enter a changeset after another language changed its list.</summary>
    public static PubCommand[][] Enterings() =>
    [
        // Issue 1160: all languages move in, en inserts c and removes a, nb and de leave, de enters again.
        // The removal reaches nb too, so every language in the changeset has c.
        [
            new PubFork(MatchedListPublishingModel.En, Move: true, All: true),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Insert, "c", "C en"),
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Remove, "a", null),
            new PubRemove(MatchedListPublishingModel.Nb),
            new PubRemove(MatchedListPublishingModel.De),
            new PubFork(MatchedListPublishingModel.De),
        ],
        // Issue 1164: en's changeset draft is edited before an item is inserted and published in every live
        // language, then de enters from published. Each draft is compared with the version it was edited from,
        // so de keeps the published item and the changeset's languages agree.
        [
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Insert, "x", "X en"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "c", "C en"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Insert, "c", "C nb"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Insert, "c", "C de"),
            new PubPublish(MatchedListPublishingModel.En, OverChangeset: true),
            new PubPublish(MatchedListPublishingModel.Nb, OverChangeset: true),
            new PubPublish(MatchedListPublishingModel.De, OverChangeset: true),
            new PubFork(MatchedListPublishingModel.De, Published: true),
        ],
        // de is published for the first time by the changeset, so its shared draft has a published version under it. The
        // item the publish took out of that draft goes from en and nb too, with a warning.
        [
            new PubFork(MatchedListPublishingModel.De, Move: true),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Remove, "a", null),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.InsertFirst, "c", "Alpha"),
            new PubPublishChangeset(),
            new PubFork(MatchedListPublishingModel.Nb, Move: true),
        ],
    ];

    /// <summary>Fixed programs for issues 1166 and 1167, and for other discards.</summary>
    public static PubCommand[][] Issues() =>
    [
        // Issue 1163, seed aFzng0cUE0y4: de, never published, empties its list in the changeset. That is an edit, so
        // en loses the item too when it enters again from the published version.
        [
            new PubUnpublish(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Remove, "a", null),
            new PubRemove(MatchedListPublishingModel.En),
            new PubFork(MatchedListPublishingModel.En, Published: true),
        ],
        // Issue 1166: de's changeset draft is edited before b is published in the live languages,
        // then de's shared draft has b. updateScheduled merges from the stored base and keeps b.
        [
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Label, "a", "Older de"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "b", "B nb"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "b", "B de"),
            new PubPublish(MatchedListPublishingModel.En, OverChangeset: true),
            new PubPublish(MatchedListPublishingModel.Nb, OverChangeset: true),
            new PubUpdateScheduled(),
        ],
        // Issue 1167: en's changeset draft was edited before b was published in every language.
        // Discarding de takes en's list and en's stored base, so nb keeps b when it enters.
        [
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Label, "a", "Older en"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Label, "b", "B nb"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "b", "B de"),
            new PubPublish(MatchedListPublishingModel.En, OverChangeset: true),
            new PubPublish(MatchedListPublishingModel.Nb, OverChangeset: true),
            new PubPublish(MatchedListPublishingModel.De, OverChangeset: true),
            new PubWrite(MatchedListPublishingModel.De, true, PubWriteKind.Label, "a", "De edit"),
            new PubDiscard(MatchedListPublishingModel.De),
            new PubFork(MatchedListPublishingModel.Nb, Published: true),
        ],
        // Discarding nb takes en's item values with nb's texts. The text written in nb afterwards is a change of nb's text,
        // so updateScheduled keeps it.
        [
            new PubWrite(MatchedListPublishingModel.En, true, PubWriteKind.Name, "a", "inv-2"),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "a", "Mistake"),
            new PubDiscard(MatchedListPublishingModel.Nb),
            new PubWrite(MatchedListPublishingModel.Nb, true, PubWriteKind.Label, "a", "Written"),
            new PubWrite(MatchedListPublishingModel.Nb, false, PubWriteKind.Insert, "b", "B nb"),
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Label, "b", "B en"),
            new PubWrite(MatchedListPublishingModel.De, false, PubWriteKind.Label, "b", "B de"),
            new PubUpdateScheduled(),
        ],
        // en is taken out of the changeset, so a discard of de takes the items of nb, which is still there.
        [
            new PubWrite(MatchedListPublishingModel.En, false, PubWriteKind.Insert, "b", "Alpha"),
            new PubFork(MatchedListPublishingModel.De),
            new PubRemove(MatchedListPublishingModel.En),
            new PubDiscard(MatchedListPublishingModel.De),
        ],
    ];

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
    private readonly Dictionary<int, JsonObject?> _publishedViews = [];
    private readonly HashSet<string> _removedKeys = new(StringComparer.Ordinal);
    // The items a command wrote in a language's shared draft since that language last published.
    private readonly HashSet<(int Locale, string Key)> _sharedEdits = [];
    private readonly HashSet<int> _everPublished = [];

    public IReadOnlyDictionary<string, int> Reasons => _reasons;

    public static Task<AroniaTestHost> StartHostAsync() => MatchedListRunner.StartHostAsync(blocking: false, deFirst: true);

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
        _publishedViews.Clear();
        _removedKeys.Clear();
        _sharedEdits.Clear();
        _everPublished.Clear();
        await SetupAsync();
        await RefreshPublishedAsync();
        await CheckViewsAsync(model, "setup");
        for (var index = 0; index < program.Count; index++)
        {
            var command = program[index];
            var mayPublish = command is PubPublish or PubUnpublish or PubEnd or PubPublishChangeset or PubUpdateScheduled or PubPublishWith;
            var beforePublished = mayPublish ? new Dictionary<int, JsonObject?>(_publishedViews) : null;
            var outcome = model.Execute(command);
            try
            {
                if (!outcome.SkipCall)
                {
                    await SendAsync(command, outcome);
                }
                var key = outcome.Reason ?? outcome.UpdateReason ?? (outcome.Unchanged ? "unchanged" : "ok");
                _reasons[key] = _reasons.GetValueOrDefault(key) + 1;
                foreach (var (locale, changeset, text) in outcome.Lost)
                {
                    if (!await PreservedAsync(locale, changeset, text))
                    {
                        throw new PropertyFailure($"Step {index} ({command}): text '{text}' taken from {Locale(locale)} is in no checkpoint or published version.");
                    }
                }
                if (command is PubWrite { Write: PubWriteKind.Remove } remove && outcome.Reason is null)
                {
                    _removedKeys.Add(remove.Key);
                }
                if (command is PubWrite { Changeset: false } edit && outcome.Reason is null)
                {
                    _sharedEdits.Add((edit.Locale, edit.Key));
                }
                if (command is PubPublish publish && outcome is { Reason: null, SkipCall: false })
                {
                    _sharedEdits.RemoveWhere(e => e.Locale == publish.Locale);
                }
                // Each publish gets a time of its own.
                host.Clock.Advance(TimeSpan.FromSeconds(1));
                if (mayPublish)
                {
                    await RefreshPublishedAsync();
                    for (var locale = 0; locale < 3; locale++)
                    {
                        if (beforePublished![locale] is null || _publishedViews[locale] is null)
                        {
                            continue;
                        }
                        var oldKeys = ItemKeys(beforePublished[locale]);
                        var newKeys = ItemKeys(_publishedViews[locale]);
                        foreach (var gone in oldKeys.Where(k => !newKeys.Contains(k) && !_removedKeys.Contains(k)))
                        {
                            throw new PropertyFailure($"Step {index} ({command}): live item '{gone}' disappeared from '{Locale(locale)}' without a command removing it.");
                        }
                    }
                    if (beforePublished is not null)
                    {
                        await CheckPublishedTogetherAsync(outcome, beforePublished, index, command);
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
            ["site"] = "docs",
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
                    case PubWriteKind.Insert or PubWriteKind.InsertFirst:
                        body["ops"] = new JsonArray(new JsonObject
                        {
                            ["op"] = "insert",
                            ["path"] = "inputs",
                            ["before"] = write.Write == PubWriteKind.InsertFirst ? outcome.Before : null,
                            ["value"] = ItemJson(new PubItem(write.Key, write.Value, "inv-" + write.Key)),
                        });
                        break;
                    case PubWriteKind.Remove:
                        body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = write.Key });
                        break;
                    case PubWriteKind.Move or PubWriteKind.MoveFirst:
                        body["ops"] = new JsonArray(new JsonObject
                        {
                            ["op"] = "move",
                            ["path"] = "inputs",
                            ["key"] = write.Key,
                            ["before"] = write.Write == PubWriteKind.MoveFirst ? outcome.Before : null,
                        });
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
                body = new JsonObject { ["entry"] = _entry, ["from"] = fork.Published ? "published" : "shared" };
                if (!fork.All)
                {
                    body["parts"] = new JsonArray([.. new[] { fork.Locale }.Concat(fork.Others ?? []).Distinct().Order().Select(l => (JsonNode)Locale(l))]);
                }
                if (fork.Move)
                {
                    body["move"] = true;
                }
                break;
            case PubRemove remove:
                path = $"changesets/{_changeset}/entries/{_entry}/remove";
                method = HttpMethod.Post;
                body = new JsonObject { ["parts"] = new JsonArray(Locale(remove.Locale)) };
                break;
            case PubDiscard discard:
                path = $"entries/{_entry}/drafts/discard";
                method = HttpMethod.Post;
                body = new JsonObject { ["changeset"] = _changeset, ["locale"] = Locale(discard.Locale) };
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
                "component" or "draft" => HttpStatusCode.NotFound,
                "fieldInvalid" or "requiredMissing" => HttpStatusCode.UnprocessableEntity,
                "fieldConflict" => HttpStatusCode.Conflict,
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
        CheckWarnings(command, outcome, json);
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
            var expected = outcome.Reason == "fieldConflict" ? HttpStatusCode.Conflict : HttpStatusCode.UnprocessableEntity;
            if (refused.Status != expected || (string?)refused.Json?["reason"] != outcome.Reason)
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
        var beforeShared = new Dictionary<int, JsonObject>();
        var beforeChangeset = new Dictionary<int, JsonObject>();
        for (var l = 0; l < 3; l++)
        {
            beforeShared[l] = await ReadAsync(l, changeset: false);
            beforeChangeset[l] = await ReadAsync(l, changeset: true);
        }
        var draftedBefore = await ChangesetDraftedLocalesAsync();
        var updated = await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{_changeset}/update-scheduled", new JsonObject());
        if (outcome.UpdateReason is not null)
        {
            var expected = outcome.UpdateReason == "fieldConflict" ? HttpStatusCode.Conflict : HttpStatusCode.UnprocessableEntity;
            if (updated.Status != expected || (string?)updated.Json?["reason"] != outcome.UpdateReason)
            {
                throw new PropertyFailure($"updateScheduled answered {(int)updated.Status} {(string?)updated.Json?["reason"]}; the model says {outcome.UpdateReason}: {updated.Text}");
            }
            if (outcome.UpdateReason == "requiredMissing" && HasEveryText(beforeShared, beforeChangeset.Where(v => draftedBefore.Contains(Locale(v.Key)))))
            {
                throw new PropertyFailure($"updateScheduled says a required text is missing, though every language has a text for every item: {updated.Text}");
            }
            var unscheduled = await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{_changeset}/unschedule", new JsonObject());
            if (unscheduled.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"unschedule answered {(int)unscheduled.Status}; expected 200: {unscheduled.Text}");
            }
            return;
        }
        if (updated.Status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"updateScheduled answered {(int)updated.Status}; expected 200: {updated.Text}");
        }
        CheckWarnings(new PubUpdateScheduled(), outcome, updated.Json);
        var afterChangeset = new Dictionary<int, JsonObject>();
        for (var l = 0; l < 3; l++)
        {
            afterChangeset[l] = await ReadAsync(l, changeset: true);
        }
        await CheckUpdatePreservedAsync(beforeShared, beforeChangeset, afterChangeset, draftedBefore, updated.Json);
        await CheckUpdateReportsAsync(outcome, updated.Json);
        host.Clock.Advance(TimeSpan.FromHours(2));
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(CancellationToken.None);
        await NewChangesetAsync();
    }

    private static List<PubItem> ReadItems(JsonObject view)
    {
        var list = new List<PubItem>();
        foreach (var node in view["fields"]?["inputs"] as JsonArray ?? [])
        {
            if (node is not JsonObject item)
            {
                continue;
            }
            var fields = item["fields"] as JsonObject;
            list.Add(new PubItem((string?)item["key"] ?? "", (string?)fields?["label"], (string?)fields?["name"]));
        }
        return list;
    }

    /// <summary>
    /// Whether no draft has an empty text, and each language has a title and a text for every item any of them has. A language
    /// that was never published starts again with empty texts, which are no missing text where another draft has one.
    /// </summary>
    private bool HasEveryText(Dictionary<int, JsonObject> shared, IEnumerable<KeyValuePair<int, JsonObject>> changeset)
    {
        var sharedViews = shared.Select(v => (Locale: v.Key, View: v.Value, Items: ReadItems(v.Value))).ToList();
        var changesetViews = changeset.Select(v => (Locale: v.Key, View: v.Value, Items: ReadItems(v.Value))).ToList();
        var views = sharedViews.Concat(changesetViews).ToList();
        var keys = views.SelectMany(v => v.Items).Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        // A never-published shared draft may have default (null) texts, but an explicit empty string is a text that wins.
        return sharedViews.All(v => !_everPublished.Contains(v.Locale)
                ? v.Items.All(i => i.Label != "")
                : !string.IsNullOrEmpty((string?)v.View["fields"]?["title"]) && v.Items.All(i => !string.IsNullOrEmpty(i.Label))) &&
            changesetViews.All(v => !_everPublished.Contains(v.Locale) ||
                (!string.IsNullOrEmpty((string?)v.View["fields"]?["title"]) && v.Items.All(i => !string.IsNullOrEmpty(i.Label)))) &&
            Enumerable.Range(0, 3).All(l => views.Any(v => v.Locale == l && !string.IsNullOrEmpty((string?)v.View["fields"]?["title"])) &&
                keys.IsSubsetOf(views.Where(v => v.Locale == l).SelectMany(v => v.Items).Where(i => !string.IsNullOrEmpty(i.Label)).Select(i => i.Key)));
    }

    private static Dictionary<string, PubItem> Index(List<PubItem> items)
    {
        var result = new Dictionary<string, PubItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            result.TryAdd(item.Key, item);
        }
        return result;
    }

    private JsonObject BaseView(int locale) =>
        _publishedViews.TryGetValue(locale, out var own) && own is not null
            ? own
            : _publishedViews.Values.OfType<JsonObject>().FirstOrDefault() ?? new JsonObject();

    /// <summary>
    /// Independent checks after updateScheduled, read from the views rather than from the model: no language loses
    /// a text that no command removed without a textsLost warning naming it, and an item, move or invariant value the
    /// changeset changed, which the shared drafts did not touch, is still changed.
    /// </summary>
    private async Task CheckUpdatePreservedAsync(Dictionary<int, JsonObject> beforeShared, Dictionary<int, JsonObject> beforeChangeset,
        Dictionary<int, JsonObject> afterChangeset, HashSet<string> draftedBefore, JsonNode? updateJson)
    {
        var warnings = updateJson?["warnings"] as JsonArray ?? [];
        var draftedAfter = await ChangesetDraftedLocalesAsync();
        bool Warned(int locale) => warnings.OfType<JsonObject>().Any(w =>
            (string?)w["code"] == "textsLost" && ((string?)w["message"] ?? "").Contains($"'{Locale(locale)}'", StringComparison.Ordinal));
        JsonObject? Taken(int locale) => (updateJson?["taken"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(t => (string?)t["locale"] == Locale(locale));
        var sharedItems = Enumerable.Range(0, 3).ToDictionary(l => l, l => ReadItems(beforeShared[l]));
        var baseItems = Enumerable.Range(0, 3).ToDictionary(l => l, l => ReadItems(BaseView(l)));
        var csBeforeItems = Enumerable.Range(0, 3).ToDictionary(l => l, l => ReadItems(beforeChangeset[l]));
        var csAfterItems = Enumerable.Range(0, 3).ToDictionary(l => l, l => ReadItems(afterChangeset[l]));

        // No language loses a text that no command removed, without a textsLost warning naming it.
        foreach (var code in draftedAfter)
        {
            var locale = Array.IndexOf(MatchedListPublishingModel.Locales, code);
            var shared = Index(sharedItems[locale]);
            var before = Index(csBeforeItems[locale]);
            var after = Index(csAfterItems[locale]);
            foreach (var (key, item) in shared)
            {
                if (string.IsNullOrEmpty(item.Label))
                {
                    continue;
                }
                var expected = new List<string?> { item.Label };
                if (before.TryGetValue(key, out var changed))
                {
                    expected.Add(changed.Label);
                }
                var lost = after.TryGetValue(key, out var now)
                    ? !expected.Contains(now.Label, StringComparer.Ordinal)
                    : !_removedKeys.Contains(key);
                if (lost && !Warned(locale))
                {
                    throw new PropertyFailure($"Step (updateScheduled): '{Locale(locale)}' lost the text '{item.Label}' of item '{key}' without a textsLost warning: {updateJson?.ToJsonString()}");
                }
            }
        }

        // Nor a text the changeset had typed.
        foreach (var locale in Enumerable.Range(0, 3).Where(l => draftedBefore.Contains(Locale(l)) && !Warned(l)))
        {
            var after = Index(csAfterItems[locale]);
            var own = Index(baseItems[locale]);
            foreach (var item in csBeforeItems[locale].Where(i => !string.IsNullOrEmpty(i.Label) && i.Label != own.GetValueOrDefault(i.Key)?.Label))
            {
                // Another text in its place is reported in 'replaced', with a checkpoint; no text at all needs the warning.
                var now = after.GetValueOrDefault(item.Key)?.Label;
                if (string.IsNullOrEmpty(now) || (now != item.Label && Taken(locale)?["replaced"]!.AsArray().Any(f => (string?)f == "inputs") != true))
                {
                    throw new PropertyFailure($"Step (updateScheduled): '{Locale(locale)}' lost the changeset's text '{item.Label}' of item '{item.Key}' without a warning: {updateJson?.ToJsonString()}");
                }
            }
        }

        // An item a taken shared draft removed is gone in every language, whatever the changeset changed in it.
        var takenLists = Enumerable.Range(0, 3).Where(l => Taken(l) is { } t && t["fields"]!.AsArray().Any(f => (string?)f == "inputs")).ToList();
        foreach (var key in takenLists.SelectMany(l => baseItems[l].Where(i => sharedItems[l].All(s => s.Key != i.Key))).Select(i => i.Key)
            .Except(takenLists.SelectMany(l => sharedItems[l]).Select(i => i.Key)).Distinct(StringComparer.Ordinal))
        {
            foreach (var code in draftedAfter.Where(c => csAfterItems[Array.IndexOf(MatchedListPublishingModel.Locales, c)].Any(i => i.Key == key)))
            {
                throw new PropertyFailure($"Step (updateScheduled): the item '{key}' the shared drafts removed is still in '{code}': {updateJson?.ToJsonString()}");
            }
        }

        // An item, move or invariant value the changeset changed, and the shared drafts did not touch, stays changed.
        var sharedMoved = Enumerable.Range(0, 3).Any(l =>
        {
            var sharedKeys = sharedItems[l].Select(i => i.Key).ToList();
            var baseKeys = baseItems[l].Select(i => i.Key).ToList();
            return !sharedKeys.Where(baseKeys.Contains).SequenceEqual(baseKeys.Where(sharedKeys.Contains));
        });
        foreach (var locale in Enumerable.Range(0, 3))
        {
            if (!draftedBefore.Contains(Locale(locale)))
            {
                continue;
            }
            var baseIndex = Index(baseItems[locale]);
            var beforeIndex = Index(csBeforeItems[locale]);
            var afterIndex = Index(csAfterItems[locale]);
            foreach (var (key, item) in beforeIndex)
            {
                if (!baseIndex.ContainsKey(key))
                {
                    var sharedTouched = Enumerable.Range(0, 3).Any(l => sharedItems[l].Any(i => i.Key == key));
                    if (!sharedTouched && !_removedKeys.Contains(key) && !afterIndex.ContainsKey(key))
                    {
                        throw new PropertyFailure($"Step (updateScheduled): the item '{key}' added by the changeset in '{Locale(locale)}' is gone, though no shared draft touched it: {updateJson?.ToJsonString()}");
                    }
                }
                else if (baseIndex[key].Name != item.Name)
                {
                    var sharedTouched = Enumerable.Range(0, 3).Any(l =>
                    {
                        var sharedIndex = Index(sharedItems[l]);
                        var baseL = Index(baseItems[l]);
                        if (baseL.TryGetValue(key, out var b))
                        {
                            return !sharedIndex.TryGetValue(key, out var s) || s.Name != b.Name;
                        }
                        return sharedIndex.ContainsKey(key);
                    });
                    if (!sharedTouched && (!afterIndex.TryGetValue(key, out var now) || now.Name != item.Name))
                    {
                        throw new PropertyFailure($"Step (updateScheduled): the invariant value of item '{key}' changed by the changeset in '{Locale(locale)}' is gone: {updateJson?.ToJsonString()}");
                    }
                }
            }
            foreach (var key in baseIndex.Keys.Where(k => !beforeIndex.ContainsKey(k)))
            {
                // Read from the commands: what a publish only carried into a shared draft is nobody's edit.
                var sharedTouched = _sharedEdits.Any(e => e.Key == key);
                if (!sharedTouched && afterIndex.ContainsKey(key))
                {
                    throw new PropertyFailure($"Step (updateScheduled): the item '{key}' the changeset removed in '{Locale(locale)}' came back, though no shared draft changed it: {updateJson?.ToJsonString()}");
                }
            }
            if (!sharedMoved)
            {
                var beforeKeys = csBeforeItems[locale].Select(i => i.Key).ToList();
                var baseKeys = baseItems[locale].Select(i => i.Key).ToList();
                var changesetMoved = !beforeKeys.Where(baseKeys.Contains).SequenceEqual(baseKeys.Where(beforeKeys.Contains));
                if (changesetMoved)
                {
                    var afterKeys = csAfterItems[locale].Select(i => i.Key).ToList();
                    var expected = beforeKeys.Where(afterKeys.Contains).ToList();
                    var actual = afterKeys.Where(beforeKeys.Contains).ToList();
                    if (!expected.SequenceEqual(actual))
                    {
                        throw new PropertyFailure($"Step (updateScheduled): the move the changeset made in '{Locale(locale)}' is gone: {updateJson?.ToJsonString()}");
                    }
                }
            }
        }
    }

    private async Task CheckUpdateReportsAsync(PubOutcome outcome, JsonNode? json)
    {
        var actual = (json?["taken"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (actual.Count != outcome.UpdateTaken.Count)
        {
            throw new PropertyFailure($"updateScheduled reported {actual.Count} taken parts; the model says {outcome.UpdateTaken.Count}: {json?.ToJsonString()}");
        }
        foreach (var (locale, fields, replaced) in outcome.UpdateTaken)
        {
            var code = Locale(locale);
            var entry = actual.FirstOrDefault(t => (string?)t["locale"] == code)
                ?? throw new PropertyFailure($"updateScheduled reported no taken part for '{code}': {json?.ToJsonString()}");
            var actualFields = entry["fields"]!.AsArray().Select(f => (string?)f).ToList();
            var actualReplaced = entry["replaced"]!.AsArray().Select(f => (string?)f).ToList();
            if (!actualFields.SequenceEqual(fields, StringComparer.Ordinal) || !actualReplaced.SequenceEqual(replaced, StringComparer.Ordinal))
            {
                throw new PropertyFailure($"updateScheduled reported fields [{string.Join(", ", actualFields)}] and replaced [{string.Join(", ", actualReplaced)}] for '{code}'; the model says fields [{string.Join(", ", fields)}] and replaced [{string.Join(", ", replaced)}]: {json?.ToJsonString()}");
            }
            if (replaced.Count > 0)
            {
                var (status, versions, body) = await SendAsync(host.Authoring, HttpMethod.Get,
                    $"entries/{_entry}/versions?locale={code}&kind=checkpoint&limit=100&changeset={_changeset}", null);
                if (status != HttpStatusCode.OK || (versions?["items"]?.AsArray().Count ?? 0) == 0)
                {
                    throw new PropertyFailure($"updateScheduled reported replaced fields for '{code}' but wrote no checkpoint: {body}");
                }
            }
        }
    }

    private static void CheckWarnings(PubCommand command, PubOutcome outcome, JsonNode? json)
    {
        if (outcome.Reason is not null || outcome.UpdateReason is not null || json is null)
        {
            return;
        }
        var warnings = json["warnings"] as JsonArray ?? [];
        foreach (var locale in outcome.Entered)
        {
            var code = Locale(locale);
            if (!warnings.OfType<JsonObject>().Any(w => (string?)w["code"] == "languagesEntered" &&
                ((string?)w["message"] ?? "").Contains($"'{code}'", StringComparison.Ordinal)))
            {
                throw new PropertyFailure($"Step ({command}): no languagesEntered warning naming '{code}': {json.ToJsonString()}");
            }
        }
        foreach (var (locale, text) in outcome.ResponseLost)
        {
            var code = Locale(locale);
            if (!warnings.OfType<JsonObject>().Any(w => (string?)w["code"] == "textsLost" &&
                ((string?)w["message"] ?? "").Contains($"'{code}'", StringComparison.Ordinal)))
            {
                throw new PropertyFailure($"Step ({command}): no textsLost warning naming '{code}' for '{text}': {json.ToJsonString()}");
            }
        }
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
            var expected = outcome.Reason == "fieldConflict" ? HttpStatusCode.Conflict : HttpStatusCode.UnprocessableEntity;
            if (reply.Status != expected || (string?)reply.Json?["reason"] != outcome.Reason)
            {
                throw new PropertyFailure($"Publish with answered {(int)reply.Status} {(string?)reply.Json?["reason"]}; the model says {outcome.Reason}: {reply.Text}");
            }
            return;
        }
        if (reply.Status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Publish with answered {(int)reply.Status}; the model says it succeeds: {reply.Text}");
        }
        CheckWarnings(new PubPublishWith(), outcome, reply.Json);
    }

    private async Task CheckViewsAsync(MatchedListPublishingModel model, string where)
    {
        var sharedKeys = new List<(string Locale, List<string?> Keys)>();
        for (var locale = 0; locale < 3; locale++)
        {
            var read = await ReadAsync(locale, changeset: false);
            CheckItems(read, model.SharedView(locale), $"{where} shared {Locale(locale)}");
            if (model.HasSharedDraft(locale) && model.HasSharedChanges(locale) && !model.HasChangesetDraft(locale) &&
                !model.HasSharedConflict(locale))
            {
                // A draft with an unresolved conflict keeps its own value by design: it is checked against the model above.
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
        var drafted = await ChangesetDraftedLocalesAsync();
        for (var locale = 0; locale < 3; locale++)
        {
            if (model.HasChangesetDraft(locale) != drafted.Contains(Locale(locale)))
            {
                throw new PropertyFailure($"{where}: {Locale(locale)} drafted in the changeset is {drafted.Contains(Locale(locale))}; the model says {model.HasChangesetDraft(locale)}.");
            }
        }
        var shapes = new List<(string Locale, string Shape)>();
        for (var locale = 0; locale < 3; locale++)
        {
            if (!drafted.Contains(Locale(locale)))
            {
                continue;
            }
            var read = await ReadAsync(locale, changeset: true);
            CheckItems(read, model.ChangesetView(locale), $"{where} changeset {Locale(locale)}");
            if (!model.HasChangesetConflict(locale))
            {
                shapes.Add((Locale(locale), MatchedListInvariant.Shape(read)));
            }
        }
        var baseShapes = await ChangesetBaseShapesAsync(drafted);
        for (var i = 0; i < shapes.Count; i++)
        {
            for (var j = i + 1; j < shapes.Count; j++)
            {
                if (shapes[i].Shape != shapes[j].Shape && baseShapes[shapes[i].Locale] == baseShapes[shapes[j].Locale])
                {
                    throw new PropertyFailure($"{where}: changeset languages differ in items or invariant values while their draft bases agree: {shapes[i].Locale}: {shapes[i].Shape} | {shapes[j].Locale}: {shapes[j].Shape}");
                }
            }
        }
    }

    /// <summary>
    /// The shape of each changeset draft's stored base version for the list field, read from the draft row and the
    /// version it names, or of what it starts from when the list field isn't changed.
    /// </summary>
    private async Task<Dictionary<string, string>> ChangesetBaseShapesAsync(HashSet<string> drafted)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var liveShapes = _publishedViews.Values.OfType<JsonObject>().Select(MatchedListInvariant.Shape).Distinct(StringComparer.Ordinal).ToList();
        await using var db = await TestDb.OpenAsync(host);
        foreach (var code in drafted)
        {
            var baseId = (string?)await db.ScalarAsync(
                db.Of("SELECT bases ->> 'inputs' FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = $3",
                    "SELECT bases ->> 'inputs' FROM drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = $3"),
                Guid.Parse(_entry!), Guid.Parse(_changeset), code).ConfigureAwait(false);
            if (baseId is not null)
            {
                if (!_versionContents.TryGetValue(baseId, out var content))
                {
                    var (status, _, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions/{baseId}", null);
                    if (status != HttpStatusCode.OK)
                    {
                        throw new PropertyFailure($"Reading base version {baseId} of {code} answered {(int)status}: {text}");
                    }
                    _versionContents[baseId] = content = text;
                }
                result[code] = MatchedListInvariant.Shape(JsonNode.Parse(content)!);
            }
            else
            {
                var locale = Array.IndexOf(MatchedListPublishingModel.Locales, code);
                result[code] = _publishedViews.TryGetValue(locale, out var own) && own is not null
                    ? MatchedListInvariant.Shape(own)
                    : liveShapes.Count > 1 ? "differ " + code : liveShapes.FirstOrDefault() ?? "";
            }
        }
        return result;
    }

    private static List<string> ItemKeys(JsonObject? view) =>
        view?["fields"]?["inputs"] is JsonArray inputs
            ? [.. inputs.OfType<JsonObject>().Select(i => (string?)i["key"]).Where(k => k is not null).Select(k => k!)]
            : [];

    private async Task RefreshPublishedAsync()
    {
        for (var locale = 0; locale < 3; locale++)
        {
            _publishedViews[locale] = await TryReadPublishedAsync(locale);
            if (_publishedViews[locale] is not null)
            {
                _everPublished.Add(locale);
            }
        }
    }

    private async Task<JsonObject?> TryReadPublishedAsync(int locale)
    {
        var code = Locale(locale);
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions?locale={code}&kind=published&limit=1", null);
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading published versions of {code} answered {(int)status}: {text}");
        }
        if (json?["items"] is not JsonArray items || items.Count == 0)
        {
            return null;
        }
        var id = (string)items[0]!["id"]!;
        var (versionStatus, versionJson, versionText) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions/{id}", null);
        if (versionStatus != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading published version {id} answered {(int)versionStatus}: {versionText}");
        }
        return versionJson!.AsObject();
    }

    private async Task CheckPublishedTogetherAsync(PubOutcome outcome, Dictionary<int, JsonObject?> before, int step, PubCommand command)
    {
        if (outcome.PublishedTogether.Count <= 1)
        {
            return;
        }
        var afterShapes = outcome.PublishedTogether.ToDictionary(l => l,
            l => _publishedViews[l] is { } view ? MatchedListInvariant.Shape(view) : null);
        string BeforeBaseShape(int locale)
        {
            if (before[locale] is { } own)
            {
                return MatchedListInvariant.Shape(own);
            }
            var live = before.Values.OfType<JsonObject>().Select(v => MatchedListInvariant.Shape(v)).Distinct(StringComparer.Ordinal).ToList();
            return live.Count > 1 ? "differ " + locale : live.FirstOrDefault() ?? "";
        }
        foreach (var a in outcome.PublishedTogether)
        {
            foreach (var b in outcome.PublishedTogether)
            {
                if (a >= b || before[a] is null && before[b] is null)
                {
                    continue;
                }
                if (BeforeBaseShape(a) == BeforeBaseShape(b) && afterShapes[a] != afterShapes[b])
                {
                    throw new PropertyFailure($"Step {step} ({command}): live languages published together from equal published versions differ: {Locale(a)}: {afterShapes[a]} | {Locale(b)}: {afterShapes[b]}");
                }
            }
        }
    }

    private async Task<JsonObject> ReadPublishedAsync(int locale)
    {
        var code = Locale(locale);
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions?locale={code}&kind=published&limit=1", null);
        if (status != HttpStatusCode.OK || json?["items"] is not JsonArray items || items.Count == 0)
        {
            throw new PropertyFailure($"Reading the published version of {code} answered {(int)status}: {text}");
        }
        var id = (string)items[0]!["id"]!;
        var (versionStatus, versionJson, versionText) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions/{id}", null);
        if (versionStatus != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading published version {id} answered {(int)versionStatus}: {versionText}");
        }
        return versionJson!.AsObject();
    }

    private async Task<HashSet<string>> ChangesetDraftedLocalesAsync()
    {
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/drafts", null);
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading drafts answered {(int)status}: {text}");
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in json?["items"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            if ((string?)item["changeset"]?["id"] == _changeset && (string?)item["locale"] is { } locale)
            {
                result.Add(locale);
            }
        }
        return result;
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
        foreach (var program in MatchedListPublishingPrograms.LiveItems())
        {
            await runner.RunAsync(program);
        }
        foreach (var program in MatchedListPublishingPrograms.Merges())
        {
            await runner.RunAsync(program);
        }
        foreach (var program in MatchedListPublishingPrograms.Conflicts())
        {
            await runner.RunAsync(program);
        }
        foreach (var program in MatchedListPublishingPrograms.FirstPublishes())
        {
            await runner.RunAsync(program);
        }
        foreach (var program in MatchedListPublishingPrograms.Enterings())
        {
            await runner.RunAsync(program);
        }
        foreach (var program in MatchedListPublishingPrograms.Issues())
        {
            await runner.RunAsync(program);
        }
        await MatchedListPublishingPrograms.Program().SampleAsync(
            async program => await runner.RunAsync(program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        output.WriteLine($"Matched-list publishing outcomes: {string.Join(", ", runner.Reasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"))}");
    }
}
