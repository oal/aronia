using System.Text.Json.Nodes;

namespace Aronia.PropertyTests;

/// <summary>One item of the property suite's matched list: its key, per-language text, invariant name and a single component.</summary>
internal sealed record OpExtra(string Key, string? Note, string? Code);

internal sealed record OpItem(string Key, string? Label, string? Name)
{
    public OpExtra? Extra { get; init; }

    public OpItem Copy() => this with { Extra = Extra is null ? null : Extra with { } };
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

/// <summary>Sets or clears an item's single component (its note per language and invariant code).</summary>
internal sealed record OpSetExtra(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, string? ExtraKey, string? Note, string? Code)
    : OpCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => ExtraKey is null ? "clear-extra" : "set-extra";
}

/// <summary>Moves a single component from one item to another in one write, keyed the same in every language.</summary>
internal sealed record OpMoveExtra(int Actor, bool Changeset, int Locale, int BaseAgo, string FromKey, string ToKey, string ExtraKey, string? Note, string? Code)
    : OpCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "move-extra";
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

internal sealed record OpLostText(int Locale, string Text);

internal sealed class OpOutcome
{
    public string? Reason { get; set; }

    public bool Unchanged { get; set; }

    public List<string> OtherLocales { get; } = [];

    public List<OpLostText> Lost { get; } = [];
}

/// <summary>
/// The in-memory model of the new matched-list write paths over three languages (en, nb and de) and a second writer: a
/// shared draft and an open changeset, each with its own view per language. It states the rules directly: which items,
/// single components and texts every language has, which drafts and conflict markers remain, and which requests are
/// refused and why. Every language always has the same item keys in the same order after every successful operation.
/// </summary>
internal sealed class MatchedListOperationModel
{
    public const int En = 0, Nb = 1, De = 2;
    public static readonly string[] Locales = ["en", "nb", "de"];
    public static readonly string[] Keys = ["a", "b", "c"];
    public static readonly string[] ExtraKeys = ["x1", "x2", "x3"];
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", null];
    public static readonly string?[] Codes = ["CodeA", "CodeB", "CodeC", null];

    private const int LanguageCount = 3;
    private readonly OpView[,] _views = new OpView[2, LanguageCount];
    private readonly int[,] _stamps = new int[2, LanguageCount];
    private readonly List<int[,]> _history = [];
    private readonly OpItem[][] _base;
    private readonly OpItem[][] _version;
    private int _tick;

    public MatchedListOperationModel()
    {
        _base = [Base(En), Base(Nb), Base(De)];
        _version = [Version(En), Version(Nb), Version(De)];
        for (var locale = 0; locale < LanguageCount; locale++)
        {
            var suffix = Locales[locale];
            _views[0, locale] = new OpView([new OpItem("a", $"Shared {suffix}", "inv-a") { Extra = new OpExtra("x1", $"Shared extra {suffix}", "xcode") }], hasDraft: true, conflict: true);
            _views[1, locale] = new OpView([.. _base[locale].Select(i => i.Copy())], hasDraft: false, conflict: false);
        }
        _history.Add((int[,])_stamps.Clone());
    }

    private static OpItem[] Base(int locale)
    {
        var suffix = Locales[locale];
        return [new OpItem("a", $"Pub {suffix}", "inv-a") { Extra = new OpExtra("x1", $"Pub extra {suffix}", "xcode") }];
    }

    private List<OpItem> BaseItems(int locale) => [.. _base[locale].Select(i => i.Copy())];

    private static OpItem[] Version(int locale)
    {
        var suffix = Locales[locale];
        return [new OpItem("a", $"A {suffix}", "inv-a") { Extra = new OpExtra("x1", $"A extra {suffix}", "xcode") }];
    }

    public OpView View(bool changeset, int locale) => _views[changeset ? 1 : 0, locale];

    private static IEnumerable<int> OtherLocales(int locale) =>
        Enumerable.Range(0, LanguageCount).Where(l => l != locale).OrderBy(l => Locales[l], StringComparer.Ordinal);

    public OpOutcome Execute(OpCommand command, int step)
    {
        var outcome = new OpOutcome();
        var layer = command.Changeset ? 1 : 0;
        switch (command)
        {
            case OpWrite write:
                RunWrite(write, step, outcome, before => ApplyWrite(before, write));
                break;
            case OpSetExtra set:
                RunWrite(set, step, outcome, before => ApplySetExtra(before, set));
                break;
            case OpMoveExtra move:
                RunWrite(move, step, outcome, before => ApplyMoveExtra(before, move));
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

    private void RunWrite(OpCommand command, int step, OpOutcome outcome,
        Func<List<OpItem>, (List<OpItem>? After, string? Reason)> apply)
    {
        var layer = command.Changeset ? 1 : 0;
        var locale = command.Locale;
        var current = View(command.Changeset, locale);
        var before = current.Items.Select(i => i.Copy()).ToList();
        var (after, reason) = apply(before.Select(i => i.Copy()).ToList());
        if (reason is not null)
        {
            outcome.Reason = reason;
            return;
        }
        if (after is null || SameItems(before, after))
        {
            if (command.Changeset && !current.HasDraft)
            {
                current.HasDraft = true;
                outcome.Unchanged = false;
            }
            else
            {
                outcome.Unchanged = true;
            }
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
            foreach (var other in OtherLocales(locale))
            {
                var otherBefore = View(command.Changeset, other).Items;
                var otherAfter = Carry(before, after, otherBefore, out var lost);
                if (!SameItems(otherBefore, otherAfter))
                {
                    Commit(layer, other, otherAfter, tick, touched: true, clearConflict: false);
                    outcome.OtherLocales.Add(Locales[other]);
                    foreach (var text in lost) outcome.Lost.Add(new OpLostText(other, text));
                }
            }
        }
    }

    private static (List<OpItem>? After, string? Reason) ApplyWrite(List<OpItem> items, OpWrite command)
    {
        var index = command.Key is null ? -1 : items.FindIndex(i => i.Key == command.Key);
        switch (command.Write)
        {
            case OpWriteKind.Label:
            case OpWriteKind.Name:
                if (index < 0)
                {
                    return (null, "badPath");
                }
                var item = items[index];
                items[index] = command.Write == OpWriteKind.Label ? item with { Label = command.Value } : item with { Name = command.Value };
                return (items, null);
            case OpWriteKind.Insert:
                if (command.Key is null || items.Any(i => i.Key == command.Key))
                {
                    return (null, "badInput");
                }
                items.Add(new OpItem(command.Key, command.Value, command.Before));
                return (items, null);
            case OpWriteKind.Remove:
                if (index < 0)
                {
                    return (null, "component");
                }
                items.RemoveAt(index);
                return (items, null);
            case OpWriteKind.Move:
                if (index < 0)
                {
                    return (null, "component");
                }
                var moved = items[index];
                items.RemoveAt(index);
                if (command.Before is { } beforeKey)
                {
                    var at = items.FindIndex(i => i.Key == beforeKey);
                    if (at < 0 || beforeKey == command.Key)
                    {
                        return (null, "component");
                    }
                    items.Insert(at, moved);
                }
                else
                {
                    items.Add(moved);
                }
                return (items, null);
            case OpWriteKind.Whole:
                var given = command.Items ?? [];
                if (given.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != given.Count ||
                    given.Select(i => i.Extra?.Key).OfType<string>().Distinct(StringComparer.Ordinal).Count() != given.Count(i => i.Extra is not null))
                {
                    return (null, "fieldInvalid");
                }
                return ([.. given.Select(i => i.Copy())], null);
            default:
                throw new InvalidOperationException();
        }
    }

    private static (List<OpItem>? After, string? Reason) ApplySetExtra(List<OpItem> items, OpSetExtra command)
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

    private static (List<OpItem>? After, string? Reason) ApplyMoveExtra(List<OpItem> items, OpMoveExtra command)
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

    private void RunDiscard(OpDiscard command, int layer, OpOutcome outcome)
    {
        int[] targets = command.DiscardLocale is { } only ? [only] : [En, Nb, De];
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
        var source = Enumerable.Range(0, LanguageCount).First(l => l != discarding);
        var oldView = View(command.Changeset, discarding);
        var oldItems = oldView.Items.Select(i => i.Copy()).ToList();
        var sourceItems = View(command.Changeset, source).Items;
        var baseItems = BaseItems(discarding);
        var result = new List<OpItem>();
        foreach (var item in sourceItems)
        {
            var published = baseItems.FirstOrDefault(b => b.Key == item.Key);
            OpExtra? extra = null;
            if (item.Extra is { } currentExtra)
            {
                var publishedExtra = baseItems.Select(b => b.Extra).FirstOrDefault(e => e?.Key == currentExtra.Key);
                extra = new OpExtra(currentExtra.Key, publishedExtra?.Note, currentExtra.Code);
            }
            result.Add(new OpItem(item.Key, published?.Label, item.Name) { Extra = extra });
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
        var versionKeys = version.SelectMany(i => i.Extra is null ? [] : new[] { i.Extra.Key }).ToHashSet(StringComparer.Ordinal);
        var result = new List<OpItem>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in version)
        {
            var restored = item.Copy();
            if (restored.Extra is null)
            {
                var currentExtra = before.FirstOrDefault(i => i.Key == item.Key)?.Extra;
                if (currentExtra is not null && !versionKeys.Contains(currentExtra.Key))
                {
                    restored = restored with { Extra = currentExtra with { } };
                }
            }
            result.Add(restored);
            used.Add(item.Key);
        }
        foreach (var item in before)
        {
            if (used.Contains(item.Key))
            {
                continue;
            }
            var added = item.Copy();
            if (added.Extra is not null && versionKeys.Contains(added.Extra.Key))
            {
                added = added with { Extra = null };
            }
            result.Add(added);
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
            foreach (var other in OtherLocales(locale))
            {
                var otherBefore = View(command.Changeset, other).Items;
                var otherAfter = Carry(before, result, otherBefore, out var lost);
                if (!SameItems(otherBefore, otherAfter))
                {
                    Commit(layer, other, otherAfter, tick, touched: true, clearConflict: false);
                    outcome.OtherLocales.Add(Locales[other]);
                    foreach (var text in lost) outcome.Lost.Add(new OpLostText(other, text));
                }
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
                if (given.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != given.Count ||
                    given.Select(i => i.Extra?.Key).OfType<string>().Distinct(StringComparer.Ordinal).Count() != given.Count(i => i.Extra is not null))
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
            foreach (var other in OtherLocales(locale))
            {
                var otherBefore = View(command.Changeset, other).Items;
                var otherAfter = Carry(before, after, otherBefore, out var lost);
                if (!SameItems(otherBefore, otherAfter))
                {
                    Commit(layer, other, otherAfter, tick, touched: true, clearConflict: false);
                    outcome.OtherLocales.Add(Locales[other]);
                    foreach (var text in lost) outcome.Lost.Add(new OpLostText(other, text));
                }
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

    private static List<OpItem> Carry(List<OpItem> writerBefore, List<OpItem> writerAfter, List<OpItem> otherBefore, out List<string> lostTexts)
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
        lostTexts = [];
        foreach (var old in otherBefore)
        {
            var kept = result.FirstOrDefault(i => i.Key == old.Key);
            if (!string.IsNullOrEmpty(old.Label) && kept?.Label != old.Label)
            {
                lostTexts.Add(old.Label);
            }
            if (old.Extra is { Note: { Length: > 0 } note } &&
                !result.Any(i => i.Extra?.Key == old.Extra.Key && i.Extra.Note == note))
            {
                lostTexts.Add(note);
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

    public static JsonObject ExtraJson(OpExtra extra) => new()
    {
        ["key"] = extra.Key,
        ["type"] = "formExtra",
        ["fields"] = new JsonObject { ["note"] = extra.Note, ["code"] = extra.Code },
    };

    public static JsonObject FieldsJson(OpView view)
    {
        var inputs = new JsonArray();
        foreach (var item in view.Items)
        {
            var fields = new JsonObject { ["label"] = item.Label, ["name"] = item.Name };
            if (item.Extra is { } extra)
            {
                fields["extra"] = ExtraJson(extra);
            }
            inputs.Add((JsonNode?)new JsonObject { ["key"] = item.Key, ["type"] = "formInput", ["fields"] = fields });
        }
        return new JsonObject { ["title"] = "Form", ["inputs"] = inputs };
    }
}
