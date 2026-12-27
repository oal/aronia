using System.Text.Json.Nodes;

namespace Aronia.PropertyTests;

/// <summary>
/// The in-memory model of matched-list writes for the property suite. It states the rules of
/// docs/spec/03-content-model.md#components and ADR 0043 itself: which items and keys every language of every layer has,
/// which texts must survive in history, which requests are refused and why (bad paths and keys, stale bases, taken
/// down or shared-only languages, limited grants and edit leases). It does not call the core's carrying function.
/// Locales are en (published and drafted), nb (published, taken down in the changeset) and de (only in the shared
/// drafts, so its changeset view has no matched list until a write forks it from the shared draft).
/// </summary>
internal sealed record OptionModel(string Key, string? Value, string? Text);

internal sealed record ChoiceModel(string Key, string? Value, string? Text);

internal sealed record DetailModel(string? Value, string? Text);

internal sealed record ExtraModel(string Key, string? Note, string? Code);

internal sealed class InputModel
{
    public required string Key { get; init; }

    public string Type { get; set; } = "formInput";

    public string? Label { get; set; }

    public string? Name { get; set; }

    public List<OptionModel> Options { get; set; } = [];

    public List<ChoiceModel> Choices { get; set; } = [];

    public List<ChoiceModel> Fixed { get; set; } = [];

    public DetailModel? Detail { get; set; }

    public ExtraModel? Extra { get; set; }

    public string? NoteText { get; set; }

    public string? NoteCode { get; set; }

    public InputModel Clone()
    {
        var copy = new InputModel { Key = Key, Type = Type, Label = Label, Name = Name, Detail = Detail is null ? null : Detail with { }, Extra = Extra is null ? null : Extra with { }, NoteText = NoteText, NoteCode = NoteCode };
        copy.Options = [.. Options.Select(o => o with { })];
        copy.Choices = [.. Choices.Select(c => c with { })];
        copy.Fixed = [.. Fixed.Select(c => c with { })];
        return copy;
    }

    public IEnumerable<string> Keys()
    {
        yield return Key;
        foreach (var option in Options)
        {
            yield return option.Key;
        }
        foreach (var choice in Choices)
        {
            yield return choice.Key;
        }
        foreach (var choice in Fixed)
        {
            yield return choice.Key;
        }
        if (Extra is { } extra)
        {
            yield return extra.Key;
        }
    }

    public IEnumerable<string> Texts()
    {
        if (!string.IsNullOrEmpty(Label)) yield return Label;
        foreach (var option in Options)
        {
            if (!string.IsNullOrEmpty(option.Text)) yield return option.Text;
        }
        foreach (var choice in Choices)
        {
            if (!string.IsNullOrEmpty(choice.Text)) yield return choice.Text;
        }
        if (!string.IsNullOrEmpty(Detail?.Text)) yield return Detail!.Text!;
        if (!string.IsNullOrEmpty(Extra?.Note)) yield return Extra!.Note!;
        if (!string.IsNullOrEmpty(NoteText)) yield return NoteText;
    }
}

internal sealed class FieldsModel
{
    public string? Title { get; set; }

    public string? Summary { get; set; }

    public List<InputModel> Inputs { get; set; } = [];

    public FieldsModel Clone()
    {
        var copy = new FieldsModel { Title = Title, Summary = Summary };
        copy.Inputs = [.. Inputs.Select(i => i.Clone())];
        return copy;
    }
}

internal abstract record MatchedCommand(int Actor, bool Changeset, int Locale, int BaseAgo)
{
    public abstract string Kind { get; }
}

internal enum PathTarget
{
    Summary,
    Label,
    Name,
    OptionValue,
    OptionText,
    ChoiceValue,
    ChoiceText,
}

/// <summary>A field patch at a path: set (or unset) a summary, an item's label or invariant name, or a nested option's or choice's value (invariant) or text.</summary>
internal sealed record PathWrite(int Actor, bool Changeset, int Locale, int BaseAgo, PathTarget Target, string ItemKey, string? SubKey, string? Value, bool Unset)
    : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => $"set-{Target}{(Unset ? "-unset" : "")}";
}

internal sealed record InsertInput(int Actor, bool Changeset, int Locale, int BaseAgo, string Key, string? Label, string? Name) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "insert-input";
}

internal sealed record RemoveInput(int Actor, bool Changeset, int Locale, int BaseAgo, string Key) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "remove-input";
}

internal sealed record MoveInput(int Actor, bool Changeset, int Locale, int BaseAgo, string Key, string? Before) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "move-input";
}

/// <summary>An insert, move or remove in an item's nested options or choices list (Choices picks the plain-object list).</summary>
internal sealed record NestedOp(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, bool Choices, string Op, string ChildKey, string? InvariantValue, string? Text,
    string? Before) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => $"{Op}-{(Choices ? "choice" : "option")}";
}

internal sealed record WholeItem(string Key, string? Label, string? Name);

/// <summary>A whole-list set of the matched inputs, with labels in the writing language and invariant names.</summary>
internal sealed record SetWhole(int Actor, bool Changeset, int Locale, int BaseAgo, IReadOnlyList<WholeItem> Items) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "set-whole";
}

internal sealed record SetExtra(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, string? Note, string? Code, bool Clear) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => Clear ? "clear-extra" : "set-extra";
}

internal sealed record SetDetail(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, string? Value, string? Text, bool Clear) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => Clear ? "clear-detail" : "set-detail";
}

internal sealed record SetFixed(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, IReadOnlyList<ChoiceModel> Items) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "set-fixed";
}

internal sealed record ChangeType(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, string? Text, string? Code) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "change-type";
}

internal sealed record LeaseCommand(int Actor, bool Changeset, int Locale, int BaseAgo, bool Take) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => Take ? "lease" : "release-lease";
}

internal sealed record AddLocaleCommand(int Actor, bool Changeset, int Locale, int BaseAgo) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "add-locale";
}

internal sealed record ReplacePartCommand(int Actor, bool Changeset, int Locale, int BaseAgo) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "replace-part";
}

internal sealed record LostTexts(bool Changeset, int Locale, List<string> Texts);

internal sealed class MatchedOutcome
{
    public string? Reason { get; set; }

    public bool Unchanged { get; set; }

    public List<string> OtherLocales { get; set; } = [];

    public int LeasedBy { get; set; }

    public List<string> RefusedLocales { get; set; } = [];

    public List<LostTexts> Lost { get; set; } = [];

    public bool LeaseChanged { get; set; }
}

internal sealed class MatchedModel
{
    public static readonly string[] LocaleCodes = ["en", "nb", "de", "fr"];
    public const int En = 0, Nb = 1, De = 2, Fr = 3;
    public const int TakenDownChangesetLocale = Nb;

    public FieldsModel[] Published { get; }

    public FieldsModel?[] Shared { get; } = new FieldsModel?[4];

    public FieldsModel?[] Changeset { get; } = new FieldsModel?[4];

    private readonly Dictionary<(bool Changeset, int Locale), Dictionary<string, int>> _stamps = [];
    private readonly Dictionary<(bool Changeset, int Locale), int> _leases = [];
    private readonly HashSet<(bool Changeset, int Locale)> _drafts = [(false, De)];
    private readonly bool[] _published = [true, true, false, false];
    private readonly List<Dictionary<string, (FieldsModel Fields, Dictionary<string, int> Stamps)>> _history = [];
    private int _tick;

    public MatchedModel()
    {
        Published = [Initial(En), Initial(Nb), new FieldsModel(), new FieldsModel()];
        Shared[De] = Initial(De);
        foreach (var locale in new[] { En, Nb, De, Fr })
        {
            _stamps[(false, locale)] = [];
        }
        _stamps[(true, En)] = [];
        _stamps[(true, De)] = [];
        _history.Add(Snapshot());
    }

    private static FieldsModel Initial(int locale)
    {
        var suffix = LocaleCodes[locale];
        return new FieldsModel
        {
            Title = locale == En ? "Form" : locale == Nb ? "Skjema" : locale == De ? "Formular" : null,
            Summary = $"Start {suffix}",
            Inputs =
            [
                new InputModel
                {
                    Key = "a",
                    Label = $"A {suffix}",
                    Name = "name-a",
                    Options = [new OptionModel("o1", "value-a", $"Option {suffix}")],
                    Choices = [new ChoiceModel("c1", "choice-a", $"Choice {suffix}")],
                },
            ],
        };
    }

    public bool SharedExists(int locale) => Shared[locale] is not null || Published[locale].Inputs.Count > 0;

    public FieldsModel SharedView(int locale) => (Shared[locale] ?? Published[locale]).Clone();

    /// <summary>The view API reads in a layer and locale; null for a taken-down variant or a changeset-only-drafted language not yet forked.</summary>
    public FieldsModel? View(bool changeset, int locale)
    {
        if (!changeset)
        {
            return SharedView(locale);
        }
        if (locale == TakenDownChangesetLocale)
        {
            return null;
        }
        if (locale == En)
        {
            return (Changeset[En] ?? Published[En]).Clone();
        }
        return Changeset[De]?.Clone();
    }

    /// <summary>The state a write to this layer/locale starts from. A changeset write to de forks its shared draft.</summary>
    private FieldsModel WriterView(bool changeset, int locale)
    {
        if (!changeset)
        {
            return SharedView(locale);
        }
        if (locale == En)
        {
            return (Changeset[En] ?? Published[En]).Clone();
        }
        if (locale == De)
        {
            return (Changeset[De] ?? Shared[De]!).Clone();
        }
        return SharedView(locale);
    }

    private bool ChangesetDeAbsent => Changeset[De] is null;

    private static Dictionary<string, (FieldsModel Fields, Dictionary<string, int> Stamps)> SnapshotOf(MatchedModel model, Func<bool, int, FieldsModel?> view, Func<bool, int, Dictionary<string, int>> stamps)
    {
        var result = new Dictionary<string, (FieldsModel, Dictionary<string, int>)>(StringComparer.Ordinal);
        for (var locale = 0; locale < 4; locale++)
        {
            if (model.SharedExists(locale))
            {
                result["shared:" + LocaleCodes[locale]] = (model.SharedView(locale), new Dictionary<string, int>(stamps(false, locale), StringComparer.Ordinal));
            }
        }
        result["changeset:en"] = (model.View(true, En)!, new Dictionary<string, int>(stamps(true, En), StringComparer.Ordinal));
        if (model.Changeset[De] is not null)
        {
            result["changeset:de"] = (model.View(true, De)!, new Dictionary<string, int>(stamps(true, De), StringComparer.Ordinal));
        }
        return result;
    }

    private Dictionary<string, (FieldsModel Fields, Dictionary<string, int> Stamps)> Snapshot() => SnapshotOf(this, View, (changeset, locale) => _stamps.TryGetValue((changeset, locale), out var s) ? s : []);

    public IReadOnlyDictionary<string, FieldsModel> BeforeViews { get; private set; } = new Dictionary<string, FieldsModel>();

    public HashSet<string> PendingBefore { get; private set; } = [];

    private bool Pending(bool changeset, int locale)
    {
        if (!_drafts.Contains((changeset, locale)))
        {
            return false;
        }
        if (!_published[locale])
        {
            return true;
        }
        var view = changeset ? Changeset[locale] ?? Published[locale] : SharedView(locale);
        return !SameView(view, Published[locale]);
    }

    private static bool SameView(FieldsModel a, FieldsModel b) => a.Title == b.Title && a.Summary == b.Summary && SameInputs(a.Inputs, b.Inputs);

    private void UpdateDraft(bool changeset, int locale, FieldsModel after)
    {
        if (changeset || !_published[locale] || !SameView(after, Published[locale]))
        {
            _drafts.Add((changeset, locale));
        }
        else
        {
            _drafts.Remove((changeset, locale));
        }
    }

    /// <summary>Runs a command. The model predicts its reason, whether it changed nothing, the other languages it changed, warnings and lost texts.</summary>
    public MatchedOutcome Execute(MatchedCommand command, bool blockingLeases, bool limitedActor)
    {
        BeforeViews = Snapshot().ToDictionary(p => p.Key, p => p.Value.Fields, StringComparer.Ordinal);
        PendingBefore = [.. _drafts.Where(d => Pending(d.Changeset, d.Locale)).Select(d => (d.Changeset ? "changeset:" : "shared:") + LocaleCodes[d.Locale])];
        var outcome = Run(command, blockingLeases, limitedActor);
        _tick++;
        _history.Add(Snapshot());
        return outcome;
    }

    private MatchedOutcome Run(MatchedCommand command, bool blockingLeases, bool limitedActor)
    {
        var outcome = new MatchedOutcome();
        if (command is LeaseCommand lease)
        {
            RunLease(lease, outcome);
            return outcome;
        }

        if (command.Changeset && command.Locale == TakenDownChangesetLocale)
        {
            outcome.Reason = "badInput";
            return outcome;
        }

        FieldsModel? source;
        if (command is AddLocaleCommand)
        {
            if (Shared[Fr] is not null)
            {
                outcome.Reason = "variantExists";
                return outcome;
            }
            source = SharedView(En);
            Shared[Fr] = new FieldsModel { Title = null, Summary = null, Inputs = [.. source.Inputs.Select(NewFrom)] };
            _drafts.Add((false, Fr));
            outcome.Unchanged = false;
            return outcome;
        }
        if (command is ReplacePartCommand && Shared[Fr] is null)
        {
            source = SharedView(En);
            Shared[Fr] = new FieldsModel { Title = "Formular", Summary = null, Inputs = [.. source.Inputs.Select(NewFrom)] };
            _drafts.Add((false, Fr));
            outcome.Unchanged = false;
            return outcome;
        }

        var replaceExisting = command is ReplacePartCommand;
        var writerHadDraft = Pending(command.Changeset, command.Locale);
        var writerBefore = replaceExisting ? SharedView(Fr) : WriterView(command.Changeset, command.Locale);
        var writerAfter = replaceExisting ? new FieldsModel { Title = "Formular", Summary = null, Inputs = [] } : writerBefore.Clone();
        var reason = replaceExisting ? null : Apply(writerAfter, command);
        if (reason is not null)
        {
            outcome.Reason = reason;
            return outcome;
        }

        // A changeset write to de, whose view lacks the list, compares with that view's defaults: bringing the shared
        // draft's list into the changeset is itself a change.
        var forkFromSharedDe = command.Changeset && command.Locale == De && ChangesetDeAbsent;
        var changedFields = new List<string>();
        if (forkFromSharedDe)
        {
            if (command is PathWrite { Target: PathTarget.Summary })
            {
                if (writerAfter.Summary is not null)
                {
                    changedFields.Add("summary");
                }
            }
            else if (writerAfter.Inputs.Count > 0)
            {
                changedFields.Add("inputs");
            }
        }
        else
        {
            if (writerBefore.Title != writerAfter.Title)
            {
                changedFields.Add("title");
            }
            if (writerBefore.Summary != writerAfter.Summary)
            {
                changedFields.Add("summary");
            }
            if (!SameInputs(writerBefore.Inputs, writerAfter.Inputs))
            {
                changedFields.Add("inputs");
            }
        }
        if (changedFields.Count == 0)
        {
            outcome.Unchanged = true;
            return outcome;
        }

        // A stale base conflicts when one of the fields this patch changes was written after the base snapshot.
        if (command.BaseAgo > 0 && !command.Changeset || command.BaseAgo > 0 && command.Locale == En)
        {
            var currentStep = _history.Count - 1;
            var baseStep = Math.Max(0, currentStep - command.BaseAgo);
            var key = (command.Changeset ? "changeset:" : "shared:") + LocaleCodes[command.Locale];
            if (_stamps.TryGetValue((command.Changeset, command.Locale), out var stamps)
                && _history[baseStep].TryGetValue(key, out var baseView)
                && changedFields.Any(f => stamps.GetValueOrDefault(f) > baseView.Stamps.GetValueOrDefault(f)))
            {
                outcome.Reason = "fieldConflict";
                return outcome;
            }
        }

        var carries = HasCarriage(writerBefore.Inputs, writerAfter.Inputs);
        var candidates = CarriageCandidates(command.Changeset, command.Locale, carries);

        // What carrying would change in each candidate language, before checking leases or grants.
        var carried = new List<(int Locale, FieldsModel Before, FieldsModel After, List<string> Lost)>();
        if (carries)
        {
            foreach (var locale in candidates)
            {
                var before = command.Changeset ? View(true, locale) ?? WriterView(true, locale) : SharedView(locale);
                var after = before.Clone();
                after.Inputs = CarryInputs(writerBefore.Inputs, writerAfter.Inputs, before.Inputs);
                if (SameInputs(before.Inputs, after.Inputs))
                {
                    continue;
                }
                carried.Add((locale, before, after, LostTexts(before.Inputs, after.Inputs)));
            }
        }

        // Leases and grants, in the order the write takes its checks: the writer part's lease first, then the grant for
        // every carried language, then the carried parts' leases.
        var writerLeased = _leases.TryGetValue((command.Changeset, command.Locale), out var writerOwner) && writerOwner != command.Actor;
        if (blockingLeases && writerLeased)
        {
            outcome.Reason = "draftLeased";
            return outcome;
        }
        if (command.Actor == 2 && limitedActor && carried.Count > 0)
        {
            outcome.Reason = "missingPermission";
            outcome.RefusedLocales = [.. carried.Select(c => LocaleCodes[c.Locale]).Order(StringComparer.Ordinal)];
            return outcome;
        }
        var carriedLeased = carried.Count(c => _leases.TryGetValue((command.Changeset, c.Locale), out var owner) && owner != command.Actor);
        if (blockingLeases && carriedLeased > 0)
        {
            outcome.Reason = "draftLeased";
            return outcome;
        }
        outcome.LeasedBy = (writerLeased ? 1 : 0) + carriedLeased;

        // Writer's lost texts, then stamp and store its view.
        var writerLost = LostTexts(writerBefore, writerAfter);
        if (writerHadDraft)
        {
            writerLost = [.. writerLost.Union(ChangedTexts(writerBefore, writerAfter))];
        }
        if (writerLost.Count > 0)
        {
            outcome.Lost.Add(new LostTexts(command.Changeset, command.Locale, writerLost));
        }
        Store(command.Changeset, command.Locale, writerAfter);
        UpdateDraft(command.Changeset, command.Locale, writerAfter);
        var stamp = _tick + 1;
        foreach (var field in changedFields)
        {
            Stamps(command.Changeset, command.Locale)[field] = stamp;
        }

        foreach (var (locale, before, after, lost) in carried)
        {
            var hadDraft = Pending(command.Changeset, locale);
            Store(command.Changeset, locale, after);
            UpdateDraft(command.Changeset, locale, after);
            Stamps(command.Changeset, locale)["inputs"] = stamp;
            var allLost = hadDraft ? [.. lost.Union(ChangedTexts(before, after))] : lost;
            if (allLost.Count > 0)
            {
                outcome.Lost.Add(new LostTexts(command.Changeset, locale, allLost));
            }
            outcome.OtherLocales.Add(LocaleCodes[locale]);
        }
        outcome.OtherLocales.Sort(StringComparer.Ordinal);
        return outcome;
    }

    private void RunLease(LeaseCommand command, MatchedOutcome outcome)
    {
        var key = (command.Changeset, command.Locale);
        if (command.Take)
        {
            _leases[key] = command.Actor;
        }
        else if (_leases.TryGetValue(key, out var owner) && owner == command.Actor)
        {
            _leases.Remove(key);
        }
        outcome.Unchanged = true;
        outcome.LeaseChanged = true;
    }

    private List<int> CarriageCandidates(bool changeset, int writer, bool carries)
    {
        if (!carries)
        {
            return [];
        }
        if (!changeset)
        {
            return [.. Enumerable.Range(0, LocaleCodes.Length).Where(l => l != writer && SharedExists(l)).OrderBy(l => LocaleCodes[l], StringComparer.Ordinal)];
        }
        var list = new List<int>();
        if (writer != En)
        {
            list.Add(En);
        }
        if (writer != De && Changeset[De] is not null)
        {
            list.Add(De);
        }
        return [.. list.OrderBy(l => LocaleCodes[l], StringComparer.Ordinal)];
    }

    private Dictionary<string, int> Stamps(bool changeset, int locale)
    {
        if (!_stamps.TryGetValue((changeset, locale), out var stamps))
        {
            _stamps[(changeset, locale)] = stamps = [];
        }
        return stamps;
    }

    private void Store(bool changeset, int locale, FieldsModel after)
    {
        if (!changeset)
        {
            Shared[locale] = after.Clone();
        }
        else
        {
            Changeset[locale] = after.Clone();
        }
    }

    private static string? Apply(FieldsModel fields, MatchedCommand command)
    {
        switch (command)
        {
            case PathWrite p:
                return ApplyPath(fields, p);
            case InsertInput insert:
            {
                if (fields.Inputs.Any(i => i.Key == insert.Key))
                {
                    return "badInput";
                }
                if (AllKeys(fields).Contains(insert.Key))
                {
                    return "fieldInvalid";
                }
                fields.Inputs.Add(new InputModel { Key = insert.Key, Label = insert.Label, Name = insert.Name });
                return null;
            }
            case RemoveInput remove:
            {
                var index = fields.Inputs.FindIndex(i => i.Key == remove.Key);
                if (index < 0)
                {
                    return "component";
                }
                fields.Inputs.RemoveAt(index);
                return null;
            }
            case MoveInput move:
            {
                var index = fields.Inputs.FindIndex(i => i.Key == move.Key);
                if (index < 0 || (move.Before is not null && (move.Before == move.Key || !fields.Inputs.Any(i => i.Key == move.Before))))
                {
                    return "component";
                }
                var item = fields.Inputs[index];
                fields.Inputs.RemoveAt(index);
                if (move.Before is { } before)
                {
                    fields.Inputs.Insert(fields.Inputs.FindIndex(i => i.Key == before), item);
                }
                else
                {
                    fields.Inputs.Add(item);
                }
                return null;
            }
            case NestedOp op:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == op.ItemKey);
                if (input is null)
                {
                    return "component";
                }
                if (input.Type != "formInput")
                {
                    return op.Op == "insert" ? "unknownField" : "component";
                }
                if (op.Choices)
                {
                    var choices = input.Choices;
                    if (op.Op == "insert")
                    {
                        if (choices.Any(c => c.Key == op.ChildKey))
                        {
                            return "badInput";
                        }
                        if (AllKeys(fields).Contains(op.ChildKey))
                        {
                            return "fieldInvalid";
                        }
                        choices.Add(new ChoiceModel(op.ChildKey, op.InvariantValue, op.Text));
                        return null;
                    }
                    var index = choices.FindIndex(c => c.Key == op.ChildKey);
                    if (index < 0 || (op.Op == "move" && op.Before is not null && (op.Before == op.ChildKey || choices.All(c => c.Key != op.Before))))
                    {
                        return "component";
                    }
                    if (op.Op == "remove")
                    {
                        choices.RemoveAt(index);
                    }
                    else
                    {
                        var moved = choices[index];
                        choices.RemoveAt(index);
                        if (op.Before is { } before)
                        {
                            choices.Insert(choices.FindIndex(c => c.Key == before), moved);
                        }
                        else
                        {
                            choices.Add(moved);
                        }
                    }
                    return null;
                }
                else
                {
                    var options = input.Options;
                    if (op.Op == "insert")
                    {
                        if (options.Any(o => o.Key == op.ChildKey))
                        {
                            return "badInput";
                        }
                        if (AllKeys(fields).Contains(op.ChildKey))
                        {
                            return "fieldInvalid";
                        }
                        options.Add(new OptionModel(op.ChildKey, op.InvariantValue, op.Text));
                        return null;
                    }
                    var index = options.FindIndex(o => o.Key == op.ChildKey);
                    if (index < 0 || (op.Op == "move" && op.Before is not null && (op.Before == op.ChildKey || options.All(o => o.Key != op.Before))))
                    {
                        return "component";
                    }
                    if (op.Op == "remove")
                    {
                        options.RemoveAt(index);
                    }
                    else
                    {
                        var moved = options[index];
                        options.RemoveAt(index);
                        if (op.Before is { } before)
                        {
                            options.Insert(options.FindIndex(o => o.Key == before), moved);
                        }
                        else
                        {
                            options.Add(moved);
                        }
                    }
                    return null;
                }
            }
            case SetWhole whole:
            {
                if (whole.Items.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != whole.Items.Count)
                {
                    return "fieldInvalid";
                }
                fields.Inputs = [.. whole.Items.Select(i => new InputModel { Key = i.Key, Label = i.Label, Name = i.Name })];
                return null;
            }
            case SetExtra extra:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == extra.ItemKey);
                if (input is null)
                {
                    return "badPath";
                }
                if (input.Type != "formInput")
                {
                    return "unknownField";
                }
                input.Extra = extra.Clear ? null : new ExtraModel("x" + extra.ItemKey, extra.Note, extra.Code);
                return null;
            }
            case SetDetail detail:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == detail.ItemKey);
                if (input is null)
                {
                    return "badPath";
                }
                if (input.Type != "formInput")
                {
                    return "unknownField";
                }
                input.Detail = detail.Clear ? null : new DetailModel(detail.Value, detail.Text);
                return null;
            }
            case SetFixed fixedList:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == fixedList.ItemKey);
                if (input is null)
                {
                    return "badPath";
                }
                if (input.Type != "formInput")
                {
                    return "unknownField";
                }
                var newKeys = fixedList.Items.Select(i => i.Key).ToList();
                var own = input.Fixed.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
                var others = AllKeys(fields).Where(k => !own.Contains(k)).ToHashSet(StringComparer.Ordinal);
                if (newKeys.Count != newKeys.Distinct(StringComparer.Ordinal).Count() || newKeys.Any(others.Contains))
                {
                    return "fieldInvalid";
                }
                input.Fixed = [.. fixedList.Items.Select(i => i with { })];
                return null;
            }
            case ChangeType change:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == change.ItemKey);
                if (input is null)
                {
                    return "badPath";
                }
                if (input.Type == "formNote")
                {
                    input.NoteText = change.Text;
                    input.NoteCode = change.Code;
                    return null;
                }
                var index = fields.Inputs.IndexOf(input);
                fields.Inputs[index] = new InputModel { Key = input.Key, Type = "formNote", NoteText = change.Text, NoteCode = change.Code };
                return null;
            }
            default:
                return "badInput";
        }
    }

    private static string? ApplyPath(FieldsModel fields, PathWrite p)
    {
        if (p.Target == PathTarget.Summary)
        {
            fields.Summary = p.Unset ? null : p.Value;
            return null;
        }
        var input = fields.Inputs.FirstOrDefault(i => i.Key == p.ItemKey);
        if (input is null)
        {
            return "badPath";
        }
        if (input.Type != "formInput")
        {
            return "unknownField";
        }
        switch (p.Target)
        {
            case PathTarget.Label:
                input.Label = p.Unset ? null : p.Value;
                return null;
            case PathTarget.Name:
                input.Name = p.Unset ? null : p.Value;
                return null;
            case PathTarget.OptionValue or PathTarget.OptionText:
            {
                var index = input.Options.FindIndex(o => o.Key == p.SubKey);
                if (index < 0)
                {
                    return "badPath";
                }
                var option = input.Options[index];
                input.Options[index] = p.Target == PathTarget.OptionValue
                    ? option with { Value = p.Unset ? null : p.Value }
                    : option with { Text = p.Unset ? null : p.Value };
                return null;
            }
            case PathTarget.ChoiceValue or PathTarget.ChoiceText:
            {
                var index = input.Choices.FindIndex(c => c.Key == p.SubKey);
                if (index < 0)
                {
                    return "badPath";
                }
                var choice = input.Choices[index];
                input.Choices[index] = p.Target == PathTarget.ChoiceValue
                    ? choice with { Value = p.Unset ? null : p.Value }
                    : choice with { Text = p.Unset ? null : p.Value };
                return null;
            }
            default:
                return "badPath";
        }
    }

    private static IEnumerable<string> AllKeys(FieldsModel fields) => fields.Inputs.SelectMany(i => i.Keys());

    public static string LocaleCode(int locale) => LocaleCodes[locale];

    /// <summary>Whether the writer's change touches items, types or invariant values, so it may carry to another language.</summary>
    public static bool HasCarriage(List<InputModel> before, List<InputModel> after)
    {
        if (before.Count != after.Count)
        {
            return true;
        }
        for (var i = 0; i < after.Count; i++)
        {
            var b = before[i];
            var a = after[i];
            if (b.Key != a.Key || b.Type != a.Type || b.IndexedKeys() != a.IndexedKeys())
            {
                return true;
            }
            if (b.Name != a.Name || !SameInvariantOptions(b.Options, a.Options) || !SameInvariantChoices(b.Choices, a.Choices))
            {
                return true;
            }
            if (!SameFixed(b.Fixed, a.Fixed))
            {
                return true;
            }
            if ((b.Detail is null) != (a.Detail is null) || b.Detail?.Value != a.Detail?.Value)
            {
                return true;
            }
            if ((b.Extra is null) != (a.Extra is null) || b.Extra?.Key != a.Extra?.Key || b.Extra?.Code != a.Extra?.Code)
            {
                return true;
            }
            if (b.Type == "formNote" && b.NoteCode != a.NoteCode)
            {
                return true;
            }
        }
        return false;
    }

    private static bool SameInvariantOptions(List<OptionModel> a, List<OptionModel> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Key == p.Second.Key && p.First.Value == p.Second.Value);

    private static bool SameInvariantChoices(List<ChoiceModel> a, List<ChoiceModel> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Key == p.Second.Key && p.First.Value == p.Second.Value);

    private static bool SameFixed(List<ChoiceModel> a, List<ChoiceModel> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First == p.Second);

    /// <summary>The other language's inputs after carrying the writer's change: keys, types and invariant values follow, while its own texts stay.</summary>
    public static List<InputModel> CarryInputs(List<InputModel> beforeW, List<InputModel> afterW, List<InputModel> other)
    {
        var prior = beforeW.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var theirs = other.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var otherInputs = other.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var otherOptions = other.SelectMany(i => i.Options).GroupBy(o => o.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var otherChoices = other.SelectMany(i => i.Choices).GroupBy(c => c.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var afterKeys = afterW.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var removedItems = beforeW.Where(i => !afterKeys.Contains(i.Key)).Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var result = new List<InputModel>();
        foreach (var item in afterW)
        {
            var old = prior.GetValueOrDefault(item.Key);
            var their = theirs.GetValueOrDefault(item.Key);
            if (old is null || old.Type != item.Type)
            {
                if (otherInputs.TryGetValue(item.Key, out var found) && found.Type == item.Type)
                {
                    result.Add(ReuseInput(found, item, otherOptions, otherChoices));
                }
                else
                {
                    result.Add(NewFrom(item));
                }
                continue;
            }
            if (their is null || their.Type != item.Type)
            {
                if (otherInputs.TryGetValue(item.Key, out var elsewhere) && elsewhere.Type == item.Type)
                {
                    result.Add(ReuseInput(elsewhere, item, otherOptions, otherChoices));
                }
                else
                {
                    result.Add(NewFrom(item));
                }
                continue;
            }
            var carried = their.Clone();
            if (old.Name != item.Name)
            {
                carried.Name = item.Name;
            }
            carried.Options = CarryOptions(old.Options, item.Options, their.Options, otherOptions);
            carried.Choices = CarryChoices(old.Choices, item.Choices, their.Choices, otherChoices);
            if (item.Type == "formInput")
            {
                if (!SameFixed(old.Fixed, item.Fixed))
                {
                    carried.Fixed = [.. item.Fixed.Select(c => c with { })];
                }
                carried.Detail = CarryDetail(old.Detail, item.Detail, their.Detail);
                carried.Extra = CarryExtra(old.Extra, item.Extra, their.Extra);
            }
            else
            {
                carried.NoteText = their.NoteText;
                if (old.NoteCode != item.NoteCode)
                {
                    carried.NoteCode = item.NoteCode;
                }
            }
            result.Add(carried);
        }
        var resultKeys = result.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var theirsItem in other)
        {
            if (!removedItems.Contains(theirsItem.Key) && !resultKeys.Contains(theirsItem.Key))
            {
                result.Add(theirsItem.Clone());
            }
        }
        return result;
    }

    private static InputModel ReuseInput(InputModel other, InputModel writer, Dictionary<string, OptionModel> otherOptions, Dictionary<string, ChoiceModel> otherChoices)
    {
        var copy = other.Clone();
        copy.Type = writer.Type;
        copy.Name = writer.Name;
        copy.NoteCode = writer.NoteCode;
        copy.Fixed = [.. writer.Fixed.Select(c => c with { })];
        copy.Options = ReuseOptions(other.Options, writer.Options, otherOptions);
        copy.Choices = ReuseChoices(other.Choices, writer.Choices, otherChoices);
        return copy;
    }

    private static List<OptionModel> ReuseOptions(List<OptionModel> existing, List<OptionModel> writer, Dictionary<string, OptionModel> all)
    {
        var mine = existing.ToDictionary(o => o.Key, o => o, StringComparer.Ordinal);
        var result = new List<OptionModel>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in writer)
        {
            keys.Add(option.Key);
            if (mine.TryGetValue(option.Key, out var old))
            {
                result.Add(new OptionModel(option.Key, option.Value, old.Text));
            }
            else
            {
                result.Add(new OptionModel(option.Key, option.Value, all.TryGetValue(option.Key, out var found) ? found.Text : null));
            }
        }
        result.AddRange(existing.Where(o => !keys.Contains(o.Key)).Select(o => o with { }));
        return result;
    }

    private static List<ChoiceModel> ReuseChoices(List<ChoiceModel> existing, List<ChoiceModel> writer, Dictionary<string, ChoiceModel> all)
    {
        var mine = existing.ToDictionary(c => c.Key, c => c, StringComparer.Ordinal);
        var result = new List<ChoiceModel>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var choice in writer)
        {
            keys.Add(choice.Key);
            if (mine.TryGetValue(choice.Key, out var old))
            {
                result.Add(new ChoiceModel(choice.Key, choice.Value, old.Text));
            }
            else
            {
                result.Add(new ChoiceModel(choice.Key, choice.Value, all.TryGetValue(choice.Key, out var found) ? found.Text : null));
            }
        }
        result.AddRange(existing.Where(c => !keys.Contains(c.Key)).Select(c => c with { }));
        return result;
    }

    private static InputModel NewFrom(InputModel item)
    {
        var copy = new InputModel
        {
            Key = item.Key,
            Type = item.Type,
            Label = null,
            Name = item.Name,
            NoteText = null,
            NoteCode = item.NoteCode,
            Detail = item.Detail is null ? null : new DetailModel(item.Detail.Value, null),
            Extra = item.Extra is null ? null : new ExtraModel(item.Extra.Key, null, item.Extra.Code),
        };
        copy.Options = [.. item.Options.Select(o => new OptionModel(o.Key, o.Value, null))];
        copy.Choices = [.. item.Choices.Select(c => new ChoiceModel(c.Key, c.Value, null))];
        copy.Fixed = [.. item.Fixed.Select(c => c with { })];
        return copy;
    }

    private static List<OptionModel> CarryOptions(List<OptionModel> before, List<OptionModel> writer, List<OptionModel> theirs, Dictionary<string, OptionModel> otherOptions)
    {
        var mineByKey = theirs.ToDictionary(o => o.Key, o => o, StringComparer.Ordinal);
        var beforeByKey = before.ToDictionary(o => o.Key, o => o, StringComparer.Ordinal);
        var afterKeys = writer.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var removed = before.Where(o => !afterKeys.Contains(o.Key)).Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        var result = new List<OptionModel>();
        foreach (var option in writer)
        {
            if (mineByKey.TryGetValue(option.Key, out var mine))
            {
                var value = beforeByKey.TryGetValue(option.Key, out var old) && old.Value != option.Value ? option.Value : mine.Value;
                result.Add(new OptionModel(option.Key, value, mine.Text));
            }
            else if (otherOptions.TryGetValue(option.Key, out var found))
            {
                result.Add(new OptionModel(option.Key, option.Value, found.Text));
            }
            else
            {
                result.Add(new OptionModel(option.Key, option.Value, null));
            }
        }
        var keptKeys = result.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        result.AddRange(theirs.Where(o => !removed.Contains(o.Key) && !keptKeys.Contains(o.Key)));
        return result;
    }

    private static List<ChoiceModel> CarryChoices(List<ChoiceModel> before, List<ChoiceModel> writer, List<ChoiceModel> theirs, Dictionary<string, ChoiceModel> otherChoices)
    {
        var mineByKey = theirs.ToDictionary(c => c.Key, c => c, StringComparer.Ordinal);
        var beforeByKey = before.ToDictionary(c => c.Key, c => c, StringComparer.Ordinal);
        var afterKeys = writer.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var removed = before.Where(c => !afterKeys.Contains(c.Key)).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        var result = new List<ChoiceModel>();
        foreach (var choice in writer)
        {
            if (mineByKey.TryGetValue(choice.Key, out var mine))
            {
                var value = beforeByKey.TryGetValue(choice.Key, out var old) && old.Value != choice.Value ? choice.Value : mine.Value;
                result.Add(new ChoiceModel(choice.Key, value, mine.Text));
            }
            else if (otherChoices.TryGetValue(choice.Key, out var found))
            {
                result.Add(new ChoiceModel(choice.Key, choice.Value, found.Text));
            }
            else
            {
                result.Add(new ChoiceModel(choice.Key, choice.Value, null));
            }
        }
        var keptKeys = result.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        result.AddRange(theirs.Where(c => !removed.Contains(c.Key) && !keptKeys.Contains(c.Key)));
        return result;
    }

    private static DetailModel? CarryDetail(DetailModel? beforeW, DetailModel? afterW, DetailModel? other)
    {
        if (beforeW is null && afterW is null)
        {
            return other;
        }
        if (afterW is null)
        {
            return null;
        }
        if (beforeW is null)
        {
            return new DetailModel(afterW.Value, null);
        }
        if (other is null)
        {
            // As a single component: an object neither set nor cleared does not fill a missing counterpart.
            return null;
        }
        return new DetailModel(beforeW.Value != afterW.Value ? afterW.Value : other.Value, other.Text);
    }

    private static ExtraModel? CarryExtra(ExtraModel? beforeW, ExtraModel? afterW, ExtraModel? other)
    {
        if (beforeW is null && afterW is null)
        {
            return other;
        }
        if (afterW is null)
        {
            return null;
        }
        if (beforeW is null)
        {
            return new ExtraModel(afterW.Key, null, afterW.Code);
        }
        if (other is null)
        {
            return null;
        }
        return new ExtraModel(afterW.Key, other.Note, beforeW.Code != afterW.Code ? afterW.Code : other.Code);
    }

    private static List<string> LostTexts(FieldsModel before, FieldsModel after) => LostTexts(before.Inputs, after.Inputs);

    private static List<string> LostTexts(List<InputModel> before, List<InputModel> after)
    {
        var lost = new List<string>();
        var newByKey = after.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var old in before)
        {
            if (!newByKey.TryGetValue(old.Key, out var now) || now.Type != old.Type)
            {
                lost.AddRange(old.Texts());
                continue;
            }
            foreach (var option in old.Options.Where(o => now.Options.All(n => n.Key != o.Key)))
            {
                if (!string.IsNullOrEmpty(option.Text)) lost.Add(option.Text!);
            }
            foreach (var choice in old.Choices.Where(c => now.Choices.All(n => n.Key != c.Key)))
            {
                if (!string.IsNullOrEmpty(choice.Text)) lost.Add(choice.Text!);
            }
            if (old.Extra is { Note: { Length: > 0 } note } && now.Extra is null)
            {
                lost.Add(note);
            }
            if (old.Detail is { Text: { Length: > 0 } text } && now.Detail is null)
            {
                lost.Add(text);
            }
        }
        var remaining = after.SelectMany(i => i.Texts()).ToHashSet(StringComparer.Ordinal);
        return [.. lost.Distinct().Where(t => !remaining.Contains(t))];
    }

    private static List<string> ChangedTexts(FieldsModel before, FieldsModel after)
    {
        var remaining = after.Inputs.SelectMany(i => i.Texts()).ToHashSet(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(after.Summary))
        {
            remaining.Add(after.Summary);
        }
        var lost = before.Inputs.SelectMany(i => i.Texts()).ToList();
        if (!string.IsNullOrEmpty(before.Summary))
        {
            lost.Add(before.Summary!);
        }
        return [.. lost.Where(t => !remaining.Contains(t)).Distinct(StringComparer.Ordinal)];
    }

    private static bool SameInputs(List<InputModel> a, List<InputModel> b) =>
        Canon(InputsJson(a)) == Canon(InputsJson(b));

    public static JsonObject FieldsJson(FieldsModel fields) => new()
    {
        ["summary"] = fields.Summary,
        ["inputs"] = InputsJson(fields.Inputs),
    };

    private static JsonArray InputsJson(List<InputModel> items) => new([.. items.Select(i => (JsonNode?)InputJson(i))]);

    public static JsonObject InputJson(InputModel item)
    {
        if (item.Type == "formNote")
        {
            return new JsonObject
            {
                ["key"] = item.Key,
                ["type"] = "formNote",
                ["sys"] = new JsonObject { ["ref"] = null },
                ["fields"] = new JsonObject { ["text"] = item.NoteText, ["code"] = item.NoteCode },
            };
        }
        return new JsonObject
        {
            ["key"] = item.Key,
            ["type"] = "formInput",
            ["sys"] = new JsonObject { ["ref"] = null },
            ["fields"] = new JsonObject
            {
                ["label"] = item.Label,
                ["name"] = item.Name,
                ["options"] = new JsonArray([.. item.Options.Select(o => (JsonNode?)new JsonObject
                {
                    ["key"] = o.Key,
                    ["type"] = "formOption",
                    ["sys"] = new JsonObject { ["ref"] = null },
                    ["fields"] = new JsonObject { ["value"] = o.Value, ["text"] = o.Text },
                })]),
                ["choices"] = new JsonArray([.. item.Choices.Select(c => (JsonNode?)new JsonObject
                {
                    ["key"] = c.Key,
                    ["fields"] = new JsonObject { ["value"] = c.Value, ["text"] = c.Text },
                })]),
                ["detail"] = item.Detail is null ? null : new JsonObject { ["value"] = item.Detail.Value, ["text"] = item.Detail.Text },
                ["extra"] = item.Extra is null ? null : new JsonObject
                {
                    ["key"] = item.Extra.Key,
                    ["type"] = "formExtra",
                    ["sys"] = new JsonObject { ["ref"] = null },
                    ["fields"] = new JsonObject { ["note"] = item.Extra.Note, ["code"] = item.Extra.Code },
                },
                ["fixed"] = new JsonArray([.. item.Fixed.Select(c => (JsonNode?)new JsonObject
                {
                    ["key"] = c.Key,
                    ["fields"] = new JsonObject { ["value"] = c.Value, ["text"] = c.Text },
                })]),
                ["tag"] = null,
                ["fixedTag"] = null,
                ["shared"] = null,
                ["secret"] = null,
                ["legacy"] = null,
            },
        };
    }

    public static string Canon(JsonNode? node) => node switch
    {
        JsonObject obj => "{" + string.Join(",", obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{JsonValue.Create(p.Key)!.ToJsonString()}:{Canon(p.Value)}")) + "}",
        JsonArray array => "[" + string.Join(",", array.Select(Canon)) + "]",
        _ => node?.ToJsonString() ?? "null",
    };
}

internal static class InputModelExtensions
{
    public static string IndexedKeys(this InputModel item) =>
        string.Join(",", item.Options.Select(o => o.Key).Concat(item.Choices.Select(c => c.Key)).Concat(item.Fixed.Select(c => c.Key)));
}
