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

internal sealed record ComponentToggle(int Actor, bool Changeset, int Locale, bool Extract) : ComponentCommand(Actor, Changeset, Locale, 0)
{
    public override string Kind => Extract ? "extract" : "inline";
}

internal sealed class ComponentOutcome
{
    public string? Reason { get; set; }

    public bool Unchanged { get; set; }

    public List<string> OtherLocales { get; } = [];
}

/// <summary>
/// The in-memory model of components.extract and components.inline on an item of a matched list: both languages of the
/// layer share whether item a's shared component reference is shared or embedded, each keeps its own headline, and
/// writes keep the languages' keys and order alike. A second writer uses an older base in the shared draft.
/// </summary>
internal sealed class MatchedListComponentModel
{
    public const int En = 0, Nb = 1;
    public static readonly string[] Locales = ["en", "nb"];
    public static readonly string[] Keys = ["a", "b", "c"];
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", null];

    private readonly OpView[,] _views = new OpView[2, 2];
    private readonly bool[,] _shared = new bool[2, 2];
    private readonly string?[,] _embedded =
    {
        { "Hero en", "Hero nb" },
        { "Hero en", "Hero nb" },
    };
    private readonly string?[,] _draft = new string?[2, 2];
    private readonly int[,] _stamps = new int[2, 2];
    private readonly List<int[,]> _history = [];
    private readonly OpItem[][] _base;
    private int _tick;

    public MatchedListComponentModel()
    {
        _base = [[new OpItem("a", "A en", "inv-a")], [new OpItem("a", "A nb", "inv-a")]];
        for (var layer = 0; layer < 2; layer++)
        {
            for (var locale = 0; locale < 2; locale++)
            {
                _views[layer, locale] = new OpView([.. _base[locale].Select(i => i.Copy())], hasDraft: false, conflict: false);
            }
        }
        _history.Add((int[,])_stamps.Clone());
    }

    private List<OpItem> BaseItems(int locale) => [.. _base[locale].Select(i => i.Copy())];

    public OpView View(bool changeset, int locale) => _views[changeset ? 1 : 0, locale];

    public bool IsShared(bool changeset, int locale) => _shared[changeset ? 1 : 0, locale];

    public string? EmbeddedHeadline(bool changeset, int locale) => _embedded[changeset ? 1 : 0, locale];

    public string? SharedHeadline(bool changeset, int locale) => _draft[changeset ? 1 : 0, locale];

    public ComponentOutcome Execute(ComponentCommand command, int step)
    {
        var outcome = new ComponentOutcome();
        var layer = command.Changeset ? 1 : 0;
        var locale = command.Locale;
        if (command is ComponentWrite write)
        {
            RunWrite(write, layer, locale, step, outcome);
        }
        else if (command is ComponentToggle toggle)
        {
            RunToggle(toggle, layer, locale, outcome);
        }
        _history.Add((int[,])_stamps.Clone());
        return outcome;
    }

    private void RunWrite(ComponentWrite command, int layer, int locale, int step, ComponentOutcome outcome)
    {
        var before = View(command.Changeset, locale).Items.Select(i => i.Copy()).ToList();
        var after = ApplyWrite(before.Select(i => i.Copy()).ToList(), command, out var reason);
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
            var other = locale == En ? Nb : En;
            var otherBefore = View(command.Changeset, other).Items;
            var otherAfter = Carry(before, after, otherBefore);
            if (!SameItems(otherBefore, otherAfter))
            {
                Commit(layer, other, otherAfter, tick);
                outcome.OtherLocales.Add(Locales[other]);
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

    private void RunToggle(ComponentToggle command, int layer, int locale, ComponentOutcome outcome)
    {
        var items = View(command.Changeset, locale).Items;
        if (!items.Any(i => i.Key == "a"))
        {
            outcome.Reason = "component";
            return;
        }
        if (_shared[layer, locale] == command.Extract)
        {
            outcome.Reason = "notSupported";
            return;
        }
        var tick = ++_tick;
        var other = locale == En ? Nb : En;
        foreach (var l in new[] { En, Nb })
        {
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
        }
        outcome.OtherLocales.Add(Locales[other]);
    }

    private void Commit(int layer, int locale, List<OpItem> after, int tick)
    {
        var view = _views[layer, locale];
        var changed = !SameItems(view.Items, after);
        view.Items = after;
        if (changed)
        {
            _stamps[layer, locale] = tick;
        }
    }

    private static List<OpItem> Carry(List<OpItem> writerBefore, List<OpItem> writerAfter, List<OpItem> otherBefore)
    {
        var prior = writerBefore.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var other = otherBefore.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var result = new List<OpItem>();
        foreach (var item in writerAfter)
        {
            var old = prior.GetValueOrDefault(item.Key);
            var theirs = other.GetValueOrDefault(item.Key);
            var name = old is null || old.Name != item.Name ? item.Name : theirs?.Name ?? item.Name;
            result.Add(new OpItem(item.Key, theirs?.Label, name));
        }
        var afterKeys = writerAfter.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var beforeKeys = prior.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var item in otherBefore)
        {
            if (!afterKeys.Contains(item.Key) && !beforeKeys.Contains(item.Key))
            {
                result.Add(item.Copy());
            }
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
            if (before[i].Key != after[i].Key || before[i].Name != after[i].Name)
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
            if (a[i].Key != b[i].Key || a[i].Label != b[i].Label || a[i].Name != b[i].Name)
            {
                return false;
            }
        }
        return true;
    }
}
