using System.Text.Json.Nodes;

namespace Aronia.PropertyTests;

/// <summary>One item of the property suite's matched list: its key, per-language text and invariant name.</summary>
internal sealed record OpItem(string Key, string? Label, string? Name)
{
    public OpItem Copy() => this with { };
}

/// <summary>One layer's view of one language in the model: its items, whether it has a draft and whether inputs has a conflict marker.</summary>
internal sealed class OpView(List<OpItem> items, bool hasDraft, bool conflict)
{
    public List<OpItem> Items { get; set; } = items;

    public bool HasDraft { get; set; } = hasDraft;

    public bool Conflict { get; set; } = conflict;

    public OpView Clone() => new([.. Items.Select(i => i.Copy())], HasDraft, Conflict);
}

internal abstract record OpCommand(int Actor, bool Changeset, int Locale, int BaseAgo)
{
    public abstract string Kind { get; }
}

internal enum OpWriteKind
{
    Label,
    Name,
    Insert,
    Remove,
    Move,
    Whole,
}

internal sealed record OpWrite(int Actor, bool Changeset, int Locale, int BaseAgo, OpWriteKind Write, string? Key, string? Value, string? Before,
    IReadOnlyList<OpItem>? Items) : OpCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => Write switch
    {
        OpWriteKind.Label => "label",
        OpWriteKind.Name => "name",
        OpWriteKind.Insert => "insert",
        OpWriteKind.Remove => "remove",
        OpWriteKind.Move => "move",
        _ => "whole",
    };
}

internal sealed record OpDiscard(int Actor, bool Changeset, int? DiscardLocale) : OpCommand(Actor, Changeset, DiscardLocale ?? 0, 0)
{
    public override string Kind => DiscardLocale is null ? "discard-all" : "discard";
}

internal sealed record OpRestore(int Actor, bool Changeset, int Locale) : OpCommand(Actor, Changeset, Locale, 0)
{
    public override string Kind => "restore";
}

internal sealed record OpResolve(int Actor, bool Changeset, int Locale, string Take, IReadOnlyList<OpItem>? NewItems) : OpCommand(Actor, Changeset, Locale, 0)
{
    public override string Kind => "resolve-" + Take;
}

internal sealed class OpOutcome
{
    public string? Reason { get; set; }

    public bool Unchanged { get; set; }

    public List<string> OtherLocales { get; } = [];
}

/// <summary>
/// The in-memory model of the new matched-list write paths over two languages (en and nb) and a second writer: a shared
/// draft and an open changeset, each with its own view per language. It states the rules directly: which items and texts
/// every language has, which drafts and conflict markers remain, and which requests are refused and why. Both languages
/// always have the same item keys in the same order after every successful operation.
/// </summary>
internal sealed class MatchedListOperationModel
{
    public const int En = 0, Nb = 1;
    public static readonly string[] Locales = ["en", "nb"];
    public static readonly string[] Keys = ["a", "b", "c"];
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", null];

    private readonly OpView[,] _views = new OpView[2, 2];
    private readonly int[,] _stamps = new int[2, 2];
    private readonly List<int[,]> _history = [];
    private readonly OpItem[][] _base;
    private readonly OpItem[][] _version;
    private int _tick;

    public MatchedListOperationModel()
    {
        _base = [Base(En), Base(Nb)];
        _version = [Version(En), Version(Nb)];
        _views[0, En] = new OpView([new OpItem("a", "Shared en", "inv-a")], hasDraft: true, conflict: true);
        _views[0, Nb] = new OpView([new OpItem("a", "Shared nb", "inv-a")], hasDraft: true, conflict: true);
        _views[1, En] = new OpView([.. _base[En].Select(i => i.Copy())], hasDraft: false, conflict: false);
        _views[1, Nb] = new OpView([.. _base[Nb].Select(i => i.Copy())], hasDraft: false, conflict: false);
        _history.Add((int[,])_stamps.Clone());
    }

    private static OpItem[] Base(int locale) => [new OpItem("a", locale == En ? "Pub en" : "Pub nb", "inv-a")];

    private List<OpItem> BaseItems(int locale) => [.. _base[locale].Select(i => i.Copy())];

    private static OpItem[] Version(int locale) => [new OpItem("a", locale == En ? "A en" : "A nb", "inv-a")];

    public OpView View(bool changeset, int locale) => _views[changeset ? 1 : 0, locale];

    public OpOutcome Execute(OpCommand command, int step)
    {
        var outcome = new OpOutcome();
        var layer = command.Changeset ? 1 : 0;
        var locale = command.Locale;
        switch (command)
        {
            case OpWrite write:
                RunWrite(write, step, outcome);
                break;
            case OpDiscard discard:
                RunDiscard(discard, layer, outcome);
                break;
            case OpRestore restore:
                RunRestore(restore, layer, outcome);
                break;
            case OpResolve resolve:
                RunResolve(resolve, layer, outcome);
                break;
            default:
                throw new InvalidOperationException();
        }
        _history.Add((int[,])_stamps.Clone());
        return outcome;
    }

    private int Stamp(bool changeset, int locale) => _stamps[changeset ? 1 : 0, locale];

    private int BaseStamp(int step, OpCommand command)
    {
        var baseStep = Math.Max(0, step - command.BaseAgo);
        if (baseStep >= _history.Count)
        {
            baseStep = _history.Count - 1;
        }
        return _history[baseStep][command.Changeset ? 1 : 0, command.Locale];
    }

    private void RunWrite(OpWrite command, int step, OpOutcome outcome)
    {
        var layer = command.Changeset ? 1 : 0;
        var locale = command.Locale;
        var current = View(command.Changeset, locale);
        var before = current.Items.Select(i => i.Copy()).ToList();
        string? reason;
        var after = ApplyWrite(before.Select(i => i.Copy()).ToList(), command, out reason);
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
        if (command.BaseAgo > 0 && Stamp(command.Changeset, locale) > BaseStamp(step, command))
        {
            outcome.Reason = "fieldConflict";
            return;
        }
        var tick = ++_tick;
        Commit(layer, locale, after, tick, touched: true, clearConflict: false);
        if (StructureChanged(before, after))
        {
            var other = locale == En ? Nb : En;
            var otherBefore = View(command.Changeset, other).Items;
            var otherAfter = Carry(before, after, otherBefore);
            if (!SameItems(otherBefore, otherAfter))
            {
                Commit(layer, other, otherAfter, tick, touched: true, clearConflict: false);
                outcome.OtherLocales.Add(Locales[other]);
            }
        }
    }

    private List<OpItem>? ApplyWrite(List<OpItem> items, OpWrite command, out string? reason)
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
            case OpWriteKind.Move:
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
            case OpWriteKind.Whole:
                var given = command.Items ?? [];
                if (given.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != given.Count)
                {
                    reason = "fieldInvalid";
                    return null;
                }
                return [.. given.Select(i => i.Copy())];
            default:
                throw new InvalidOperationException();
        }
    }

    private void RunDiscard(OpDiscard command, int layer, OpOutcome outcome)
    {
        int[] targets = command.DiscardLocale is { } only ? [only] : [En, Nb];
        var parts = targets.Where(l => View(command.Changeset, l).HasDraft).ToList();
        if (parts.Count == 0)
        {
            outcome.Reason = "draft";
            return;
        }
        var tick = ++_tick;
        if (command.DiscardLocale is null)
        {
            foreach (var loc in parts)
            {
                var old = View(command.Changeset, loc);
                if (layer == 0 && !SameItems(old.Items, BaseItems(loc)))
                {
                    _stamps[layer, loc] = tick;
                }
                var baseView = _views[layer, loc];
                baseView.Items = BaseItems(loc);
                baseView.HasDraft = false;
                baseView.Conflict = false;
            }
            return;
        }
        var discarding = command.DiscardLocale!.Value;
        var source = discarding == En ? Nb : En;
        var oldView = View(command.Changeset, discarding);
        var oldItems = oldView.Items.Select(i => i.Copy()).ToList();
        var sourceItems = View(command.Changeset, source).Items;
        var baseItems = BaseItems(discarding);
        var result = new List<OpItem>();
        foreach (var item in sourceItems)
        {
            var published = baseItems.FirstOrDefault(b => b.Key == item.Key);
            result.Add(new OpItem(item.Key, published?.Label, item.Name));
        }
        var view = _views[layer, discarding];
        var oldChanged = !SameItems(oldItems, baseItems);
        var resultChanged = !SameItems(result, baseItems);
        if (layer == 0 ? oldChanged || resultChanged : resultChanged)
        {
            _stamps[layer, discarding] = tick;
        }
        view.Items = result;
        view.HasDraft = resultChanged;
        view.Conflict = false;
    }

    private void RunRestore(OpRestore command, int layer, OpOutcome outcome)
    {
        var locale = command.Locale;
        var current = View(command.Changeset, locale);
        var before = current.Items.Select(i => i.Copy()).ToList();
        var version = _version[locale];
        var result = new List<OpItem>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in version)
        {
            result.Add(item.Copy());
            used.Add(item.Key);
        }
        foreach (var item in before)
        {
            if (!used.Contains(item.Key))
            {
                result.Add(item.Copy());
            }
        }
        if (SameItems(before, result))
        {
            outcome.Unchanged = true;
            return;
        }
        var tick = ++_tick;
        Commit(layer, locale, result, tick, touched: true, clearConflict: false);
        if (StructureChanged(before, result))
        {
            var other = locale == En ? Nb : En;
            var otherBefore = View(command.Changeset, other).Items;
            var otherAfter = Carry(before, result, otherBefore);
            if (!SameItems(otherBefore, otherAfter))
            {
                Commit(layer, other, otherAfter, tick, touched: true, clearConflict: false);
                outcome.OtherLocales.Add(Locales[other]);
            }
        }
    }

    private void RunResolve(OpResolve command, int layer, OpOutcome outcome)
    {
        var locale = command.Locale;
        var view = View(command.Changeset, locale);
        if (!view.Conflict)
        {
            outcome.Reason = "badInput";
            return;
        }
        var before = view.Items.Select(i => i.Copy()).ToList();
        List<OpItem> after;
        switch (command.Take)
        {
            case "mine":
                after = [.. before.Select(i => i.Copy())];
                break;
            case "theirs":
                after = BaseItems(locale);
                break;
            default:
                var given = command.NewItems ?? [];
                if (given.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != given.Count)
                {
                    outcome.Reason = "fieldInvalid";
                    return;
                }
                after = [.. given.Select(i => i.Copy())];
                break;
        }
        var tick = ++_tick;
        var changed = !SameItems(before, after);
        Commit(layer, locale, after, tick, touched: true, clearConflict: true);
        if (changed && StructureChanged(before, after))
        {
            var other = locale == En ? Nb : En;
            var otherBefore = View(command.Changeset, other).Items;
            var otherAfter = Carry(before, after, otherBefore);
            if (!SameItems(otherBefore, otherAfter))
            {
                Commit(layer, other, otherAfter, tick, touched: true, clearConflict: false);
                outcome.OtherLocales.Add(Locales[other]);
            }
        }
    }

    private void Commit(int layer, int locale, List<OpItem> after, int tick, bool touched, bool clearConflict)
    {
        var view = _views[layer, locale];
        var before = view.Items;
        var changed = !SameItems(before, after);
        view.Items = after;
        if (layer == 0)
        {
            var differs = !SameItems(after, BaseItems(locale));
            view.HasDraft = differs;
            view.Conflict = clearConflict ? false : view.Conflict && differs;
        }
        else
        {
            view.HasDraft = touched || view.HasDraft;
            view.Conflict = clearConflict ? false : view.Conflict && !SameItems(after, BaseItems(locale));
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

    public static JsonObject FieldsJson(OpView view)
    {
        var inputs = new JsonArray();
        foreach (var item in view.Items)
        {
            inputs.Add((JsonNode?)new JsonObject
            {
                ["key"] = item.Key,
                ["type"] = "formInput",
                ["fields"] = new JsonObject { ["label"] = item.Label, ["name"] = item.Name },
            });
        }
        return new JsonObject { ["title"] = "Form", ["inputs"] = inputs };
    }
}
