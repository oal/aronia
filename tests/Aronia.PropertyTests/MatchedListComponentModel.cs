namespace Aronia.PropertyTests;

internal abstract record ComponentCommand(int Actor, bool Changeset, int Locale, int BaseAgo)
{
    public abstract string Kind { get; }
}

internal sealed record ComponentWrite(int Actor, bool Changeset, int Locale, int BaseAgo, OpWriteKind Write, string? Key, string? Value, string? Before)
    : ComponentCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => Write switch
    {
        OpWriteKind.Label => "label",
        OpWriteKind.Name => "name",
        OpWriteKind.Insert => "insert",
        OpWriteKind.Remove => "remove",
        _ => "move",
    };
}

internal sealed record ComponentSetExtra(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, string? ExtraKey, string? Note, string? Code)
    : ComponentCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => ExtraKey is null ? "clear-extra" : "set-extra";
}

internal sealed record ComponentMoveExtra(int Actor, bool Changeset, int Locale, int BaseAgo, string FromKey, string ToKey, string ExtraKey, string? Note, string? Code)
    : ComponentCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "move-extra";
}

internal sealed record ComponentToggle(int Actor, bool Changeset, int Locale, bool Extract) : ComponentCommand(Actor, Changeset, Locale, 0)
{
    public override string Kind => Extract ? "extract" : "inline";
}

/// <summary>Unpublishes a language in another changeset, which must not affect the current changeset.</summary>
internal sealed record ComponentOtherUnpublish(int Actor, int Locale) : ComponentCommand(Actor, true, Locale, 0)
{
    public override string Kind => "other-unpublish";
}

/// <summary>Unpublishes a language in the shared layer.</summary>
internal sealed record ComponentUnpublish(int Actor, int Locale) : ComponentCommand(Actor, true, Locale, 0)
{
    public override string Kind => "unpublish";
}

/// <summary>Publishes the current changeset.</summary>
internal sealed record ComponentPublish(int Actor) : ComponentCommand(Actor, true, 0, 0)
{
    public override string Kind => "publish";
}

internal enum ComponentSetup
{
    AllPublished,
    NbNeverPublished,
}

internal sealed class ComponentOutcome
{
    public string? Reason { get; set; }

    public bool Unchanged { get; set; }

    public List<string> OtherLocales { get; } = [];
}

/// <summary>
/// The in-memory model of components.extract and components.inline on an item of a matched list over three languages
/// (en, nb and de) and item writes including single components and moves between items: every language of the layer
/// shares whether item a's shared component reference is shared or embedded, each keeps its own headline, extras and
/// texts, and writes keep the languages' keys and order alike. A second writer uses an older base in the shared draft.
/// </summary>
internal sealed class MatchedListComponentModel
{
    public const int En = 0, Nb = 1, De = 2;
    public static readonly string[] Locales = ["en", "nb", "de"];
    public static readonly string[] Keys = ["a", "b", "c"];
    public static readonly string[] ExtraKeys = ["x1", "x2", "x3"];
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", null];
    public static readonly string?[] Codes = ["CodeA", "CodeB", "CodeC", null];

    private const int LanguageCount = 3;
    private readonly OpView[,] _views = new OpView[2, LanguageCount];
    private readonly bool[,] _shared = new bool[2, LanguageCount];
    private readonly string?[,] _embedded = new string?[2, LanguageCount];
    private readonly string?[,] _draft = new string?[2, LanguageCount];
    private readonly int[,] _stamps = new int[2, LanguageCount];
    private readonly List<int[,]> _history = [];
    private readonly OpItem[][] _base;
    private readonly bool[] _live = [true, true, true];
    private readonly bool[] _changesetCarried = new bool[LanguageCount];
    private int _tick;

    public MatchedListComponentModel(ComponentSetup setup = ComponentSetup.AllPublished)
    {
        _base = [Base(En), Base(Nb), Base(De)];
        for (var layer = 0; layer < 2; layer++)
        {
            for (var locale = 0; locale < LanguageCount; locale++)
            {
                _views[layer, locale] = new OpView([.. _base[locale].Select(i => i.Copy())], hasDraft: false, conflict: false);
                _embedded[layer, locale] = $"Hero {Locales[locale]}";
            }
        }
        if (setup == ComponentSetup.NbNeverPublished)
        {
            _live[Nb] = false;
            _views[1, Nb] = new OpView([], hasDraft: false, conflict: false);
        }
        _history.Add((int[,])_stamps.Clone());
    }

    private static OpItem[] Base(int locale)
    {
        var suffix = Locales[locale];
        return [new OpItem("a", $"A {suffix}", "inv-a")];
    }

    private List<OpItem> BaseItems(int locale) => [.. _base[locale].Select(i => i.Copy())];

    public OpView View(bool changeset, int locale) => _views[changeset ? 1 : 0, locale];

    public bool IsShared(bool changeset, int locale) => _shared[changeset ? 1 : 0, locale];

    public bool Live(int locale) => _live[locale];

    public bool HasDraft(bool changeset, int locale) => View(changeset, locale).HasDraft;

    public string? EmbeddedHeadline(bool changeset, int locale) => _embedded[changeset ? 1 : 0, locale];

    public string? SharedHeadline(bool changeset, int locale) => _draft[changeset ? 1 : 0, locale];

    private static IEnumerable<int> OtherLocales(int locale) =>
        Enumerable.Range(0, LanguageCount).Where(l => l != locale).OrderBy(l => Locales[l], StringComparer.Ordinal);

    public ComponentOutcome Execute(ComponentCommand command, int step)
    {
        var outcome = new ComponentOutcome();
        var layer = command.Changeset ? 1 : 0;
        var locale = command.Locale;
        switch (command)
        {
            case ComponentWrite write:
                RunWrite(write, step, outcome);
                break;
            case ComponentSetExtra setExtra:
                RunMutation(setExtra, step, outcome, before => ApplySetExtra(before, setExtra));
                break;
            case ComponentMoveExtra moveExtra:
                RunMutation(moveExtra, step, outcome, before => ApplyMoveExtra(before, moveExtra));
                break;
            case ComponentToggle toggle:
                RunToggle(toggle, layer, locale, outcome);
                break;
            case ComponentOtherUnpublish:
                break;
            case ComponentUnpublish unpublish:
                RunUnpublish(unpublish.Locale, outcome);
                break;
            case ComponentPublish:
                RunPublishChangeset(outcome);
                break;
        }
        _history.Add((int[,])_stamps.Clone());
        return outcome;
    }

    private void RunWrite(ComponentWrite command, int step, ComponentOutcome outcome)
    {
        var before = View(command.Changeset, command.Locale).Items.Select(i => i.Copy()).ToList();
        var after = ApplyWrite(before.Select(i => i.Copy()).ToList(), command, out var reason);
        CommitWrite(command, step, outcome, before, after, reason);
    }

    private void RunMutation(ComponentCommand command, int step, ComponentOutcome outcome,
        Func<List<OpItem>, (List<OpItem>? After, string? Reason)> apply)
    {
        var before = View(command.Changeset, command.Locale).Items.Select(i => i.Copy()).ToList();
        var (after, reason) = apply(before.Select(i => i.Copy()).ToList());
        CommitWrite(command, step, outcome, before, after, reason);
    }

    private void CommitWrite(ComponentCommand command, int step, ComponentOutcome outcome, List<OpItem> before, List<OpItem>? after, string? reason)
    {
        var layer = command.Changeset ? 1 : 0;
        var locale = command.Locale;
        if (reason is not null)
        {
            outcome.Reason = reason;
            return;
        }
        if (after is null || SameItems(before, after))
        {
            // Every language here is published, so it stays out of a changeset when a write changes nothing.
            outcome.Unchanged = true;
            return;
        }
        if (command.BaseAgo > 0)
        {
            var baseStep = Math.Max(0, step - command.BaseAgo);
            if (baseStep >= _history.Count)
            {
                baseStep = _history.Count - 1;
            }
            if (_stamps[layer, locale] > _history[baseStep][layer, locale])
            {
                outcome.Reason = "fieldConflict";
                return;
            }
        }
        var tick = ++_tick;
        Commit(layer, locale, after, tick);
        if (StructureChanged(before, after))
        {
            foreach (var other in OtherLocales(locale))
            {
                var otherBefore = View(command.Changeset, other).Items;
                var otherAfter = Carry(before, after, otherBefore);
                if (!SameItems(otherBefore, otherAfter))
                {
                    Commit(layer, other, otherAfter, tick);
                    outcome.OtherLocales.Add(Locales[other]);
                }
            }
        }
    }

    private static List<OpItem>? ApplyWrite(List<OpItem> items, ComponentWrite command, out string? reason)
    {
        reason = null;
        var index = command.Key is null ? -1 : items.FindIndex(i => i.Key == command.Key);
        switch (command.Write)
        {
            case OpWriteKind.Label:
            case OpWriteKind.Name:
                if (index < 0)
                {
                    reason = "badPath";
                    return null;
                }
                var item = items[index];
                items[index] = command.Write == OpWriteKind.Label ? item with { Label = command.Value } : item with { Name = command.Value };
                return items;
            case OpWriteKind.Insert:
                if (command.Key is null || items.Any(i => i.Key == command.Key))
                {
                    reason = "badInput";
                    return null;
                }
                items.Add(new OpItem(command.Key, command.Value, command.Before));
                return items;
            case OpWriteKind.Remove:
                if (index < 0)
                {
                    reason = "component";
                    return null;
                }
                items.RemoveAt(index);
                return items;
            default:
                if (index < 0)
                {
                    reason = "component";
                    return null;
                }
                var moved = items[index];
                items.RemoveAt(index);
                if (command.Before is { } beforeKey)
                {
                    var at = items.FindIndex(i => i.Key == beforeKey);
                    if (at < 0 || beforeKey == command.Key)
                    {
                        reason = "component";
                        return null;
                    }
                    items.Insert(at, moved);
                }
                else
                {
                    items.Add(moved);
                }
                return items;
        }
    }

    private static (List<OpItem>? After, string? Reason) ApplySetExtra(List<OpItem> items, ComponentSetExtra command)
    {
        var index = items.FindIndex(i => i.Key == command.ItemKey);
        if (index < 0)
        {
            return (null, "badPath");
        }
        var item = items[index];
        if (command.ExtraKey is null)
        {
            if (item.Extra is null)
            {
                return (items, null);
            }
            items[index] = item with { Extra = null };
            return (items, null);
        }
        if (items.Any(i => i.Key != item.Key && i.Extra?.Key == command.ExtraKey))
        {
            return (null, "fieldInvalid");
        }
        items[index] = item with { Extra = new OpExtra(command.ExtraKey, command.Note, command.Code) };
        return (items, null);
    }

    private static (List<OpItem>? After, string? Reason) ApplyMoveExtra(List<OpItem> items, ComponentMoveExtra command)
    {
        var from = items.FindIndex(i => i.Key == command.FromKey);
        var to = items.FindIndex(i => i.Key == command.ToKey);
        if (from < 0 || to < 0)
        {
            return (null, "badPath");
        }
        if (from == to)
        {
            if (items.Any(i => i.Key != command.ToKey && i.Extra?.Key == command.ExtraKey))
            {
                return (null, "fieldInvalid");
            }
            items[to] = items[to] with { Extra = new OpExtra(command.ExtraKey, command.Note, command.Code) };
            return (items, null);
        }
        items[from] = items[from] with { Extra = null };
        if (items.Any(i => i.Key != command.ToKey && i.Extra?.Key == command.ExtraKey))
        {
            return (null, "fieldInvalid");
        }
        items[to] = items[to] with { Extra = new OpExtra(command.ExtraKey, command.Note, command.Code) };
        return (items, null);
    }

    private void RunToggle(ComponentToggle command, int layer, int locale, ComponentOutcome outcome)
    {
        var entersFromShared = layer == 1 && !View(true, locale).HasDraft && !_live[locale];
        var currentItems = entersFromShared ? View(false, locale).Items : View(command.Changeset, locale).Items;
        if (!currentItems.Any(i => i.Key == "a"))
        {
            outcome.Reason = "component";
            return;
        }
        var currentShared = entersFromShared ? _shared[0, locale] : _shared[layer, locale];
        if (currentShared == command.Extract)
        {
            outcome.Reason = "notSupported";
            return;
        }
        if (entersFromShared)
        {
            _views[1, locale].Items = View(false, locale).Items.Select(i => i.Copy()).ToList();
        }
        if (layer == 1)
        {
            // A language that enters the changeset from its published version receives the drafts' item differences.
            var existing = Enumerable.Range(0, LanguageCount).Where(l => View(true, l).HasDraft)
                .OrderBy(l => Locales[l], StringComparer.Ordinal).ToList();
            foreach (var target in Enumerable.Range(0, LanguageCount).Where(l => !View(true, l).HasDraft).ToList())
            {
                var targetItems = View(true, target).Items.Select(i => i.Copy()).ToList();
                foreach (var source in existing)
                {
                    var sourceBase = _base[source].Select(i => i.Copy()).ToList();
                    var sourceItems = View(true, source).Items;
                    if (!StructureChanged(sourceBase, sourceItems))
                    {
                        continue;
                    }
                    targetItems = Carry(sourceBase, sourceItems, targetItems);
                }
                _views[1, target].Items = targetItems;
            }
        }
        var toggled = new List<int>();
        for (var l = 0; l < LanguageCount; l++)
        {
            if (l == locale)
            {
                toggled.Add(l);
                continue;
            }
            var participates = !command.Changeset || _live[l] || View(true, l).HasDraft;
            if (!participates)
            {
                continue;
            }
            if (command.Extract)
            {
                toggled.Add(l);
            }
            else
            {
                var otherShared = command.Changeset && !View(true, l).HasDraft && !_live[l] ? _shared[0, l] : _shared[layer, l];
                if (otherShared)
                {
                    toggled.Add(l);
                }
            }
        }
        var tick = ++_tick;
        foreach (var l in toggled)
        {
            var hadDraft = View(command.Changeset, l).HasDraft;
            if (command.Extract)
            {
                // Extracting copies each language's embedded fields into the shared entry's draft; it is not published.
                _draft[layer, l] = _embedded[layer, l];
            }
            else
            {
                // Inlining embeds the shared entry's published fields; a shared entry never published here embeds null.
                _embedded[layer, l] = null;
            }
            _shared[layer, l] = command.Extract;
            _stamps[layer, l] = tick;
            if (layer == 1)
            {
                _views[layer, l].HasDraft = true;
                if (l == locale)
                {
                    _changesetCarried[l] = false;
                }
                else if (!hadDraft)
                {
                    _changesetCarried[l] = true;
                }
            }
        }
        foreach (var other in toggled.Where(l => l != locale).OrderBy(l => Locales[l], StringComparer.Ordinal))
        {
            outcome.OtherLocales.Add(Locales[other]);
        }
    }

    private void RunUnpublish(int locale, ComponentOutcome outcome)
    {
        if (!_live[locale])
        {
            outcome.Unchanged = true;
            return;
        }
        _live[locale] = false;
    }

    private void RunPublishChangeset(ComponentOutcome outcome)
    {
        for (var l = 0; l < LanguageCount; l++)
        {
            if (!View(true, l).HasDraft)
            {
                continue;
            }
            var items = View(true, l).Items.Select(i => i.Copy()).ToList();
            var skipped = _changesetCarried[l] && !_live[l];
            if (!skipped)
            {
                _live[l] = true;
            }
            var shared = _shared[1, l];
            var embedded = _embedded[1, l];
            var draft = _draft[1, l];
            if (skipped)
            {
                // The skipped carried-only draft stays in the shared drafts.
                _views[0, l] = new OpView(items, hasDraft: true, conflict: false);
                _shared[0, l] = shared;
                _embedded[0, l] = embedded;
                _draft[0, l] = draft;
                _views[1, l] = new OpView([.. _base[l].Select(i => i.Copy())], hasDraft: false, conflict: false);
                _shared[1, l] = false;
                _embedded[1, l] = $"Hero {Locales[l]}";
                _changesetCarried[l] = false;
                continue;
            }
            _views[0, l] = new OpView(items, hasDraft: false, conflict: false);
            _shared[0, l] = shared;
            _embedded[0, l] = embedded;
            _draft[0, l] = draft;
            _views[1, l] = new OpView([.. View(true, l).Items.Select(i => i.Copy())], hasDraft: false, conflict: false);
            _changesetCarried[l] = false;
        }
    }

    private void Commit(int layer, int locale, List<OpItem> after, int tick)
    {
        var view = _views[layer, locale];
        var changed = !SameItems(view.Items, after);
        view.Items = after;
        if (layer == 1)
        {
            view.HasDraft = true;
        }
        if (changed)
        {
            _stamps[layer, locale] = tick;
        }
    }

    private static List<OpItem> Carry(List<OpItem> writerBefore, List<OpItem> writerAfter, List<OpItem> otherBefore)
    {
        var prior = writerBefore.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var other = otherBefore.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var otherExtras = otherBefore.Where(i => i.Extra is not null).GroupBy(i => i.Extra!.Key).ToDictionary(g => g.Key, g => g.First().Extra!, StringComparer.Ordinal);
        var beforeExtras = writerBefore.Where(i => i.Extra is not null).Select(i => i.Extra!.Key).ToHashSet(StringComparer.Ordinal);
        var afterExtras = writerAfter.Where(i => i.Extra is not null).Select(i => i.Extra!.Key).ToHashSet(StringComparer.Ordinal);
        var usedExtras = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<OpItem>();
        foreach (var item in writerAfter)
        {
            var old = prior.GetValueOrDefault(item.Key);
            var theirs = other.GetValueOrDefault(item.Key);
            var name = old is null || old.Name != item.Name ? item.Name : theirs?.Name ?? item.Name;
            OpExtra? extra = null;
            if (item.Extra is { } writerExtra)
            {
                usedExtras.Add(writerExtra.Key);
                extra = otherExtras.TryGetValue(writerExtra.Key, out var otherExtra)
                    ? new OpExtra(writerExtra.Key, otherExtra.Note, writerExtra.Code)
                    : new OpExtra(writerExtra.Key, null, writerExtra.Code);
            }
            else if (old?.Extra is not null)
            {
                extra = null;
            }
            else if (theirs?.Extra is { } theirsExtra && !afterExtras.Contains(theirsExtra.Key) && !beforeExtras.Contains(theirsExtra.Key))
            {
                extra = theirsExtra with { };
            }
            result.Add(new OpItem(item.Key, theirs?.Label, name) { Extra = extra });
        }
        var afterKeys = writerAfter.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var beforeKeys = prior.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var item in otherBefore)
        {
            if (afterKeys.Contains(item.Key) || beforeKeys.Contains(item.Key))
            {
                continue;
            }
            var added = item.Copy();
            if (added.Extra is { } extra && (usedExtras.Contains(extra.Key) || afterExtras.Contains(extra.Key) || beforeExtras.Contains(extra.Key)))
            {
                added = added with { Extra = null };
            }
            result.Add(added);
        }
        return result;
    }

    private static bool StructureChanged(List<OpItem> before, List<OpItem> after)
    {
        if (before.Count != after.Count)
        {
            return true;
        }
        for (var i = 0; i < before.Count; i++)
        {
            if (before[i].Key != after[i].Key || before[i].Name != after[i].Name ||
                before[i].Extra?.Key != after[i].Extra?.Key || before[i].Extra?.Code != after[i].Extra?.Code)
            {
                return true;
            }
        }
        return false;
    }

    private static bool SameItems(List<OpItem> a, List<OpItem> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Key != b[i].Key || a[i].Label != b[i].Label || a[i].Name != b[i].Name ||
                a[i].Extra?.Key != b[i].Extra?.Key || a[i].Extra?.Note != b[i].Extra?.Note || a[i].Extra?.Code != b[i].Extra?.Code)
            {
                return false;
            }
        }
        return true;
    }
}
