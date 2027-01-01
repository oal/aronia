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
internal sealed record OptionModel(string Key, string? Value, string? Text)
{
    public List<OptionModel> Options { get; set; } = [];

    public OptionModel? Child { get; set; }

    public ExtraModel? Extra { get; set; }

    public OptionModel Copy() => this with
    {
        Options = [.. Options.Select(o => o.Copy())],
        Child = Child?.Copy(),
        Extra = Extra is null ? null : Extra with { },
    };

    public IEnumerable<string> Keys()
    {
        yield return Key;
        foreach (var option in Options)
        {
            foreach (var key in option.Keys())
            {
                yield return key;
            }
        }
        if (Child is { } child)
        {
            foreach (var key in child.Keys())
            {
                yield return key;
            }
        }
        if (Extra is { } extra)
        {
            yield return extra.Key;
        }
    }

    public IEnumerable<string> Texts()
    {
        if (!string.IsNullOrEmpty(Text)) yield return Text;
        foreach (var option in Options)
        {
            foreach (var text in option.Texts())
            {
                yield return text;
            }
        }
        if (Child is { } single)
        {
            foreach (var text in single.Texts())
            {
                yield return text;
            }
        }
        if (!string.IsNullOrEmpty(Extra?.Note)) yield return Extra!.Note!;
    }
}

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
        copy.Options = [.. Options.Select(o => o.Copy())];
        copy.Choices = [.. Choices.Select(c => c with { })];
        copy.Fixed = [.. Fixed.Select(c => c with { })];
        return copy;
    }

    public IEnumerable<string> Keys()
    {
        yield return Key;
        foreach (var option in Options)
        {
            foreach (var key in option.Keys())
            {
                yield return key;
            }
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
            foreach (var text in option.Texts())
            {
                yield return text;
            }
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

/// <summary>
/// Moves the first option that holds another option into another parent, changing it in the same write: removes its
/// child (0), moves its child out into the new parent (1), sets or clears the option's single component (2), or swaps
/// the option with its child (3).
/// </summary>
internal sealed record MoveOptionCase(int Actor, bool Changeset, int Locale, int BaseAgo, int Case, bool ClearExtra, bool OnlyMissingExtra, string? Note, string? Code) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => $"move-option-{Case}";

    /// <summary>Send the moved option's nested options list without keys in the same patch.</summary>
    public bool KeylessChild { get; init; }
}

/// <summary>Sends the written language's inputs back with keys missing inside them, whole (PathOnly false) or as one nested options list set by path.</summary>
internal sealed record ResendKeys(int Actor, bool Changeset, int Locale, int BaseAgo, bool PathOnly) : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => PathOnly ? "set-nested-list-keyless" : "resend-list-keyless";
}

/// <summary>Moves an option from a list into the single child field of a newly added option.</summary>
internal sealed record MoveOptionToNewChild(int Actor, bool Changeset, int Locale, int BaseAgo, string SourceKey, string NewKey, string? Text)
    : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "move-option-to-new-child";
}

/// <summary>Moves an input's extra single component into a newly added input's extra field.</summary>
internal sealed record MoveExtraToNewInput(int Actor, bool Changeset, int Locale, int BaseAgo, string SourceKey, string NewKey, string? Label, string? Name)
    : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "move-extra-to-new-input";
}

/// <summary>Sends the whole inputs list without keys and sets one label by path in the same patch.</summary>
internal sealed record WholeListWithPath(int Actor, bool Changeset, int Locale, int BaseAgo, string ItemKey, string? Label)
    : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "whole-list-with-path";
}

/// <summary>Inserts an input with an op on the outer matched list and sets a nested options list without keys in the same patch.</summary>
internal sealed record OuterOpKeylessNested(int Actor, bool Changeset, int Locale, int BaseAgo, string Key, string? Label, string? Name)
    : MatchedCommand(Actor, Changeset, Locale, BaseAgo)
{
    public override string Kind => "insert-input-keyless-options";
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
    private readonly bool[] _sharedShell = new bool[4];
    // Whether the layer's draft records the matched list as changed, even when its items equal the empty default.
    private readonly bool[] _sharedEdited = [false, false, true, false];
    private readonly bool[] _changesetEdited = new bool[4];
    private readonly bool[] _published = [true, true, false, false];
    private readonly List<Dictionary<string, (FieldsModel Fields, Dictionary<string, int> Stamps)>> _history = [];
    private int _tick;
    private JsonArray? _lastWriterInputs;
    private string? _lastMovedOptionKey;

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
                    Options =
                    [
                        new OptionModel("o1", "value-a", $"Option {suffix}")
                        {
                            Options = [new OptionModel("c", "value-child", $"Child {suffix}")],
                            Extra = new ExtraModel("eo1", $"Option extra {suffix}", "option-code"),
                        },
                        new OptionModel("t", "value-t", $"Target {suffix}"),
                        new OptionModel("u", "value-u", null) { Options = [new OptionModel("v", "value-v", $"Grandchild {suffix}")] },
                    ],
                    Choices = [new ChoiceModel("c1", "choice-a", $"Choice {suffix}")],
                },
            ],
        };
    }

    public bool SharedExists(int locale) => Shared[locale] is not null || Published[locale].Inputs.Count > 0;

    private bool HasSharedChanges(int locale) => _drafts.Contains((false, locale)) && !_sharedShell[locale];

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
        return Changeset[locale]?.Clone();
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
        foreach (var locale in new[] { De, Fr })
        {
            if (model.Changeset[locale] is not null)
            {
                result["changeset:" + LocaleCodes[locale]] = (model.View(true, locale)!, new Dictionary<string, int>(stamps(true, locale), StringComparer.Ordinal));
            }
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
            if (!changeset)
            {
                _sharedShell[locale] = !_published[locale] && SameView(after, Published[locale]) && !_sharedEdited[locale];
            }
        }
        else
        {
            _drafts.Remove((changeset, locale));
            if (!changeset)
            {
                _sharedShell[locale] = false;
            }
        }
    }

    /// <summary>Runs a command. The model predicts its reason, whether it changed nothing, the other languages it changed, warnings and lost texts.</summary>
    public MatchedOutcome Execute(MatchedCommand command, bool blockingLeases, bool limitedActor)
    {
        _lastWriterInputs = null;
        _lastMovedOptionKey = null;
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
            _sharedEdited[Fr] = true;
            _sharedShell[Fr] = SameView(Shared[Fr]!, Published[Fr]);
            outcome.Unchanged = false;
            return outcome;
        }
        if (command is ReplacePartCommand && Shared[Fr] is null)
        {
            source = SharedView(En);
            Shared[Fr] = new FieldsModel { Title = "Formular", Summary = null, Inputs = [.. source.Inputs.Select(NewFrom)] };
            _drafts.Add((false, Fr));
            _sharedEdited[Fr] = true;
            _sharedShell[Fr] = SameView(Shared[Fr]!, Published[Fr]);
            outcome.Unchanged = false;
            return outcome;
        }

        if (command.Changeset)
        {
            return RunChangesetWrite(command, blockingLeases, limitedActor);
        }

        var replaceExisting = command is ReplacePartCommand;
        var writerHadDraft = Pending(command.Changeset, command.Locale);
        var writerBefore = replaceExisting ? SharedView(Fr) : WriterView(command.Changeset, command.Locale);
        var writerAfter = replaceExisting ? new FieldsModel { Title = "Formular", Summary = null, Inputs = [] } : writerBefore.Clone();
        var reason = replaceExisting ? null : Apply(writerAfter, command);
        if (command is MoveOptionCase or ResendKeys or MoveOptionToNewChild or MoveExtraToNewInput)
        {
            _lastWriterInputs = InputsJson(writerAfter.Inputs);
        }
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

        // Rule 1: a write to a language that starts from its shared draft brings every language with a shared draft
        // into the changeset together. Rule 3: first carry the changeset's other drafts' difference from their base
        // into every entering draft, then the entering drafts' difference (led by the written one) into the other
        // entering drafts, the existing drafts and live languages without a draft.
        var entering = new List<int>();
        var companions = new List<int>();
        if (command.Changeset && Changeset[command.Locale] is null && !_published[command.Locale] && _drafts.Contains((false, command.Locale)))
        {
            entering.Add(command.Locale);
            companions = [.. Enumerable.Range(0, LocaleCodes.Length)
                .Where(l => l != command.Locale && l != TakenDownChangesetLocale && Changeset[l] is null && HasSharedChanges(l))
                .Order()];
            entering.AddRange(companions);
        }
        var existing = Enumerable.Range(0, LocaleCodes.Length)
            .Where(l => Changeset[l] is not null && l != command.Locale && !entering.Contains(l))
            .Order().ToList();
        var carries = HasCarriage(writerBefore.Inputs, writerAfter.Inputs);
        var carried = new List<(int Locale, FieldsModel Before, FieldsModel After, List<string> Lost)>();
        var enteredViews = new Dictionary<int, FieldsModel>();
        if (entering.Count > 0)
        {
            if (existing.Count > 0)
            {
                var existingSource = existing[0];
                var existingBase = _published[existingSource] ? Published[existingSource] : new FieldsModel { Inputs = [] };
                var existingCurrent = Changeset[existingSource]!;
                if (HasCarriage(existingBase.Inputs, existingCurrent.Inputs))
                {
                    foreach (var l in entering)
                    {
                        if (l == command.Locale)
                        {
                            writerAfter.Inputs = CarryInputs(existingBase.Inputs, existingCurrent.Inputs, writerAfter.Inputs);
                        }
                        else
                        {
                            var view = SharedView(l);
                            view.Inputs = CarryInputs(existingBase.Inputs, existingCurrent.Inputs, view.Inputs);
                            enteredViews[l] = view;
                        }
                    }
                }
            }
            var sourceBase = _published[command.Locale] ? Published[command.Locale] : new FieldsModel { Inputs = [] };
            var sourceCurrent = writerAfter;
            var targets = new List<int>();
            targets.AddRange(companions);
            targets.AddRange(existing);
            targets.AddRange(Enumerable.Range(0, LocaleCodes.Length)
                .Where(l => l != TakenDownChangesetLocale && _published[l] && Changeset[l] is null && !entering.Contains(l)));
            foreach (var l in targets.Distinct().Order())
            {
                var before = entering.Contains(l)
                    ? (enteredViews.TryGetValue(l, out var entered) ? entered.Clone() : SharedView(l))
                    : Changeset[l]?.Clone() ?? SharedView(l);
                var after = before.Clone();
                after.Inputs = CarryInputs(sourceBase.Inputs, sourceCurrent.Inputs, before.Inputs);
                if (SameInputs(before.Inputs, after.Inputs))
                {
                    if (entering.Contains(l) && l != command.Locale)
                    {
                        enteredViews[l] = before;
                    }
                    continue;
                }
                carried.Add((l, before, after, LostTexts(before.Inputs, after.Inputs, isOther: true)));
                if (entering.Contains(l) && l != command.Locale)
                {
                    enteredViews[l] = after;
                }
            }
        }
        else if (carries)
        {
            var candidates = CarriageCandidates(command.Changeset, command.Locale, carries);
            if (command.Changeset)
            {
                // A live language outside the changeset that this write reaches enters from its published
                // version: it first receives the changeset's existing differences, then the write's difference.
                var liveTargets = Enumerable.Range(0, LocaleCodes.Length)
                    .Where(l => l != command.Locale && l != TakenDownChangesetLocale && _published[l] && Changeset[l] is null)
                    .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal).ToList();
                var existingSources = Enumerable.Range(0, LocaleCodes.Length)
                    .Where(l => Changeset[l] is not null)
                    .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal).ToList();
                foreach (var liveTarget in liveTargets)
                {
                    var view = Published[liveTarget].Clone();
                    foreach (var existingLocale in existingSources)
                    {
                        var sourceBase = BaseItemsFor(existingLocale);
                        var sourceCurrent = Changeset[existingLocale]!;
                        if (HasCarriage(sourceBase.Inputs, sourceCurrent.Inputs))
                        {
                            view.Inputs = CarryInputs(sourceBase.Inputs, sourceCurrent.Inputs, view.Inputs);
                        }
                    }
                    view.Inputs = CarryInputs(writerBefore.Inputs, writerAfter.Inputs, view.Inputs);
                    if (SameInputs(Published[liveTarget].Inputs, view.Inputs))
                    {
                        continue;
                    }
                    carried.Add((liveTarget, Published[liveTarget].Clone(), view, LostTexts(Published[liveTarget].Inputs, view.Inputs, isOther: true)));
                }
                candidates = [.. candidates.Where(l => !liveTargets.Contains(l))];
            }
            foreach (var locale in candidates)
            {
                var before = command.Changeset ? View(true, locale) ?? WriterView(true, locale) : SharedView(locale);
                var after = before.Clone();
                after.Inputs = CarryInputs(writerBefore.Inputs, writerAfter.Inputs, before.Inputs);
                if (SameInputs(before.Inputs, after.Inputs))
                {
                    continue;
                }
                carried.Add((locale, before, after, LostTexts(before.Inputs, after.Inputs, isOther: true)));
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
        if (command.Actor == 2 && limitedActor)
        {
            // In a changeset, changing items or an invariant value needs the right to change every language the
            // entry has, also ones rule 4 does not write to yet. A limited writer has only en.
            List<int> refused = command.Changeset && (carries || entering.Count > 0)
                ? [.. Enumerable.Range(0, LocaleCodes.Length)
                    .Where(l => l != command.Locale && (SharedExists(l) || _published[l] || Changeset[l] is not null))
                    .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal)]
                : [.. carried.Select(c => c.Locale)];
            if (refused.Count > 0)
            {
                outcome.Reason = "missingPermission";
                outcome.RefusedLocales = [.. refused.Select(l => LocaleCodes[l]).Order(StringComparer.Ordinal)];
                return outcome;
            }
        }
        var leaseChecked = carried.Select(c => c.Locale).ToHashSet();
        foreach (var l in entering.Where(l => l != command.Locale))
        {
            leaseChecked.Add(l);
        }
        var carriedLeased = leaseChecked.Count(l => _leases.TryGetValue((command.Changeset, l), out var owner) && owner != command.Actor);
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
        if (writerLost.Count > 0 && (!command.Changeset || writerHadDraft))
        {
            outcome.Lost.Add(new LostTexts(command.Changeset, command.Locale, writerLost));
        }
        if (!SameInputs(writerBefore.Inputs, writerAfter.Inputs))
        {
            _sharedEdited[command.Locale] = true;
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
            if (!SameInputs(before.Inputs, after.Inputs))
            {
                _sharedEdited[locale] = true;
            }
            Store(command.Changeset, locale, after);
            UpdateDraft(command.Changeset, locale, after);
            Stamps(command.Changeset, locale)["inputs"] = stamp;
            var allLost = hadDraft ? [.. lost.Union(ChangedTexts(before, after))] : lost;
            if (allLost.Count > 0 && (!command.Changeset || hadDraft))
            {
                outcome.Lost.Add(new LostTexts(command.Changeset, locale, allLost));
            }
            outcome.OtherLocales.Add(LocaleCodes[locale]);
        }
        foreach (var locale in companions.Where(l => carried.All(c => c.Locale != l)))
        {
            var view = enteredViews.TryGetValue(locale, out var entered) ? entered : SharedView(locale);
            var previous = Changeset[locale] ?? Published[locale];
            Store(true, locale, view);
            UpdateDraft(true, locale, view);
            foreach (var field in ChangedFieldsOf(previous, view))
            {
                Stamps(true, locale)[field] = stamp;
            }
            outcome.OtherLocales.Add(LocaleCodes[locale]);
        }
        outcome.OtherLocales.Sort(StringComparer.Ordinal);
        return outcome;
    }

    private FieldsModel BaseItemsFor(int locale)
    {
        if (_published[locale])
        {
            return Published[locale].Clone();
        }
        for (var l = 0; l < LocaleCodes.Length; l++)
        {
            if (_published[l])
            {
                return Published[l].Clone();
            }
        }
        return new FieldsModel { Inputs = [] };
    }

    private bool IsUntouched(int locale) =>
        !_published[locale] &&
        (Changeset[locale] is { } changeset
            ? changeset.Inputs.Count == 0 && !_changesetEdited[locale]
            : SharedView(locale).Inputs.Count == 0 && !_sharedEdited[locale]);

    private FieldsModel EffectiveBaseFor(int locale) => IsUntouched(locale) ? new FieldsModel { Inputs = [] } : BaseItemsFor(locale);

    private static List<string> ChangedFieldsOf(FieldsModel before, FieldsModel after)
    {
        var changed = new List<string>();
        if (before.Title != after.Title)
        {
            changed.Add("title");
        }
        if (before.Summary != after.Summary)
        {
            changed.Add("summary");
        }
        if (!SameInputs(before.Inputs, after.Inputs))
        {
            changed.Add("inputs");
        }
        return changed;
    }

    private MatchedOutcome RunChangesetWrite(MatchedCommand command, bool blockingLeases, bool limitedActor)
    {
        var outcome = new MatchedOutcome();
        var locale = command.Locale;
        if (locale == TakenDownChangesetLocale)
        {
            outcome.Reason = "badInput";
            return outcome;
        }
        var enters = Changeset[locale] is null;
        var writerHadDraft = Pending(true, locale);
        var viewBefore = (Changeset[locale] ?? Published[locale]).Clone();
        var entering = new List<int>();
        var companions = new List<int>();
        var existing = new List<int>();
        var views = new Dictionary<int, FieldsModel>();
        var originalViews = new Dictionary<int, FieldsModel>();
        var carried = new List<(int Locale, FieldsModel Before, FieldsModel After, List<string> Lost)>();
        var writerBefore = (Changeset[locale] ?? WriterView(true, locale)).Clone();
        FieldsModel writerAfter;
        List<string> changedFields;
        if (enters)
        {
            entering.Add(locale);
            if (!_published[locale] && HasSharedChanges(locale))
            {
                companions = [.. Enumerable.Range(0, LocaleCodes.Length)
                    .Where(l => l != locale && l != TakenDownChangesetLocale && Changeset[l] is null && HasSharedChanges(l))
                    .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal)];
                entering.AddRange(companions);
            }
            existing = [.. Enumerable.Range(0, LocaleCodes.Length)
                .Where(l => l != locale && Changeset[l] is not null)
                .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal)];
            var liveUndrafted = Enumerable.Range(0, LocaleCodes.Length)
                .Where(l => l != TakenDownChangesetLocale && _published[l] && Changeset[l] is null && !entering.Contains(l))
                .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal).ToList();
            foreach (var l in entering)
            {
                views[l] = l == locale ? writerBefore.Clone() : SharedView(l);
                _changesetEdited[l] = !_published[l] && HasSharedChanges(l) && _sharedEdited[l];
            }
            foreach (var l in existing)
            {
                views[l] = Changeset[l]!.Clone();
            }
            foreach (var l in liveUndrafted)
            {
                views[l] = Published[l].Clone();
            }
            foreach (var l in views.Keys)
            {
                originalViews[l] = views[l].Clone();
            }
            var written = new HashSet<int>();
            // Differences carry in the site's order: each existing draft's, then each entering draft's. An untouched
            // never-published draft carries nothing and only receives. A draft's difference is from its stored base
            // version, so an item published elsewhere since the edit is not a removal there.
            void CarryFrom(int source)
            {
                if (IsUntouched(source))
                {
                    return;
                }
                var sourceBase = EffectiveBaseFor(source);
                var sourceCurrent = views[source];
                if (!HasCarriage(sourceBase.Inputs, sourceCurrent.Inputs))
                {
                    return;
                }
                var targets = entering.Concat(existing).Concat(liveUndrafted)
                    .Where(l => l != source).Distinct().OrderBy(l => LocaleCodes[l], StringComparer.Ordinal).ToList();
                foreach (var target in targets)
                {
                    var before = views[target];
                    var after = before.Clone();
                    after.Inputs = CarryInputs(sourceBase.Inputs, sourceCurrent.Inputs, before.Inputs);
                    if (!SameInputs(before.Inputs, after.Inputs))
                    {
                        views[target] = after;
                        written.Add(target);
                    }
                }
            }
            foreach (var source in existing)
            {
                CarryFrom(source);
            }
            foreach (var source in entering)
            {
                CarryFrom(source);
            }
            // The write comes after: its entering rights are checked before the patch is applied. Leases wait until the
            // patch says which fields change.
            if (command.Actor == 2 && limitedActor)
            {
                var refusedEarly = entering.Where(l => l != En).OrderBy(l => LocaleCodes[l], StringComparer.Ordinal).ToList();
                if (refusedEarly.Count > 0)
                {
                    outcome.Reason = "missingPermission";
                    outcome.RefusedLocales = [.. refusedEarly.Select(l => LocaleCodes[l]).Order(StringComparer.Ordinal)];
                    return outcome;
                }
            }
            // Last, untouched never-published entering drafts take the language already there, or a live one,
            // while items that differ only because published versions differ stay different.
            int? alignSource = null;
            foreach (var l in existing.Concat(entering))
            {
                if (!IsUntouched(l))
                {
                    alignSource = l;
                    break;
                }
            }
            if (alignSource is null)
            {
                for (var l = 0; l < LocaleCodes.Length; l++)
                {
                    if (_published[l] && Changeset[l] is null && !entering.Contains(l))
                    {
                        alignSource = l;
                        break;
                    }
                }
            }
            if (alignSource is { } sourceSide)
            {
                foreach (var target in entering.Where(l => l != sourceSide && IsUntouched(l)).ToList())
                {
                    var before = views[target];
                    var after = before.Clone();
                    after.Inputs = CarryInputs(new List<InputModel>(), views[sourceSide].Inputs, before.Inputs);
                    if (!SameInputs(before.Inputs, after.Inputs))
                    {
                        views[target] = after;
                        written.Add(target);
                    }
                }
            }
            // The write comes after: apply it to the reconciled written draft, then carry it as any write in the changeset.
            var writerStart = views[locale];
            writerAfter = writerStart.Clone();
            var reason = Apply(writerAfter, command);
            if (command is MoveOptionCase or ResendKeys or MoveOptionToNewChild or MoveExtraToNewInput)
            {
                _lastWriterInputs = InputsJson(writerAfter.Inputs);
            }
            if (reason is not null)
            {
                outcome.Reason = reason;
                return outcome;
            }
            // A published language only receives when it enters. When nobody received and the write changes nothing, it stays out.
            if (_published[locale] && written.Count == 0 && ChangedFieldsOf(writerStart, writerAfter).Count == 0)
            {
                outcome.Unchanged = true;
                return outcome;
            }
            if (HasCarriage(writerStart.Inputs, writerAfter.Inputs))
            {
                var targets = entering.Where(l => l != locale).Concat(existing).Concat(liveUndrafted)
                    .Distinct().OrderBy(l => LocaleCodes[l], StringComparer.Ordinal).ToList();
                foreach (var target in targets)
                {
                    var before = views[target];
                    var after = before.Clone();
                    after.Inputs = CarryInputs(writerStart.Inputs, writerAfter.Inputs, before.Inputs);
                    if (!SameInputs(before.Inputs, after.Inputs))
                    {
                        views[target] = after;
                        written.Add(target);
                    }
                }
            }
            foreach (var target in views.Keys.Where(l => l != locale).OrderBy(l => LocaleCodes[l], StringComparer.Ordinal))
            {
                var original = originalViews[target];
                var final = views[target];
                if (!companions.Contains(target) && !written.Contains(target) && SameInputs(original.Inputs, final.Inputs))
                {
                    continue;
                }
                carried.Add((target, original, final, LostTexts(original.Inputs, final.Inputs, isOther: true)));
            }
            changedFields = ChangedFieldsOf(viewBefore, writerAfter);
        }
        else
        {
            writerAfter = writerBefore.Clone();
            var reason = Apply(writerAfter, command);
            if (command is MoveOptionCase or ResendKeys or MoveOptionToNewChild or MoveExtraToNewInput)
            {
                _lastWriterInputs = InputsJson(writerAfter.Inputs);
            }
            if (reason is not null)
            {
                outcome.Reason = reason;
                return outcome;
            }
            changedFields = ChangedFieldsOf(writerBefore, writerAfter);
            if (changedFields.Count == 0)
            {
                outcome.Unchanged = true;
                return outcome;
            }
            var carries = HasCarriage(writerBefore.Inputs, writerAfter.Inputs);
            if (carries)
            {
                var candidates = CarriageCandidates(true, locale, carries);
                foreach (var target in candidates)
                {
                    var before = Changeset[target] ?? Published[target];
                    var after = before.Clone();
                    after.Inputs = CarryInputs(writerBefore.Inputs, writerAfter.Inputs, before.Inputs);
                    if (SameInputs(before.Inputs, after.Inputs))
                    {
                        continue;
                    }
                    carried.Add((target, before, after, LostTexts(before.Inputs, after.Inputs, isOther: true)));
                }
            }
        }
        // A stale base conflicts when one of the fields this patch changes was written after the base snapshot.
        if (command.BaseAgo > 0 && locale == En)
        {
            var currentStep = _history.Count - 1;
            var baseStep = Math.Max(0, currentStep - command.BaseAgo);
            var key = "changeset:" + LocaleCodes[locale];
            if (_stamps.TryGetValue((true, locale), out var stamps)
                && _history[baseStep].TryGetValue(key, out var baseView)
                && changedFields.Any(f => stamps.GetValueOrDefault(f) > baseView.Stamps.GetValueOrDefault(f)))
            {
                outcome.Reason = "fieldConflict";
                return outcome;
            }
        }
        var writerLeased = _leases.TryGetValue((true, locale), out var writerOwner) && writerOwner != command.Actor;
        if (blockingLeases && writerLeased)
        {
            outcome.Reason = "draftLeased";
            return outcome;
        }
        if (command.Actor == 2 && limitedActor)
        {
            List<int> refused = HasCarriage(writerBefore.Inputs, writerAfter.Inputs)
                ? [.. Enumerable.Range(0, LocaleCodes.Length)
                    .Where(l => l != locale && (SharedExists(l) || _published[l] || Changeset[l] is not null))
                    .OrderBy(l => LocaleCodes[l], StringComparer.Ordinal)]
                : [.. carried.Select(c => c.Locale)];
            if (refused.Count > 0)
            {
                outcome.Reason = "missingPermission";
                outcome.RefusedLocales = [.. refused.Select(l => LocaleCodes[l]).Order(StringComparer.Ordinal)];
                return outcome;
            }
        }
        var leaseChecked = carried.Select(c => c.Locale).ToHashSet();
        foreach (var l in companions)
        {
            leaseChecked.Add(l);
        }
        var carriedLeased = leaseChecked.Count(l => _leases.TryGetValue((true, l), out var owner) && owner != command.Actor);
        if (blockingLeases && carriedLeased > 0)
        {
            outcome.Reason = "draftLeased";
            return outcome;
        }
        outcome.LeasedBy = (writerLeased ? 1 : 0) + carriedLeased;

        var writerLost = LostTexts(writerBefore, writerAfter);
        if (writerHadDraft)
        {
            writerLost = [.. writerLost.Union(ChangedTexts(writerBefore, writerAfter))];
        }
        if (writerLost.Count > 0 && writerHadDraft)
        {
            outcome.Lost.Add(new LostTexts(true, locale, writerLost));
        }
        if (!_published[locale] && changedFields.Contains("inputs"))
        {
            _changesetEdited[locale] = true;
        }
        Store(true, locale, writerAfter);
        UpdateDraft(true, locale, writerAfter);
        var stamp = _tick + 1;
        foreach (var field in changedFields)
        {
            Stamps(true, locale)[field] = stamp;
        }
        foreach (var (target, before, after, lost) in carried)
        {
            var hadDraft = Pending(true, target);
            // A language entering from its shared draft brings more than its inputs (its summary, say):
            // every field whose view changed takes this step's stamp.
            var previous = Changeset[target] ?? Published[target];
            if (!SameInputs(before.Inputs, after.Inputs))
            {
                _changesetEdited[target] = true;
            }
            Store(true, target, after);
            UpdateDraft(true, target, after);
            foreach (var field in ChangedFieldsOf(previous, after))
            {
                Stamps(true, target)[field] = stamp;
            }
            var allLost = hadDraft ? [.. lost.Union(ChangedTexts(before, after))] : lost;
            if (allLost.Count > 0 && hadDraft)
            {
                outcome.Lost.Add(new LostTexts(true, target, allLost));
            }
            outcome.OtherLocales.Add(LocaleCodes[target]);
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
        for (var l = 0; l < LocaleCodes.Length; l++)
        {
            if (l == writer || l == TakenDownChangesetLocale)
            {
                continue;
            }
            if (Changeset[l] is not null || _published[l])
            {
                list.Add(l);
            }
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

    private string? Apply(FieldsModel fields, MatchedCommand command)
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
            case MoveOptionCase move:
                return ApplyMoveOption(fields, move);
            case ResendKeys:
                return null;
            case OuterOpKeylessNested outer:
            {
                if (fields.Inputs.Any(i => i.Key == outer.Key))
                {
                    return "badInput";
                }
                if (AllKeys(fields).Contains(outer.Key))
                {
                    return "fieldInvalid";
                }
                fields.Inputs.Add(new InputModel { Key = outer.Key, Label = outer.Label, Name = outer.Name });
                return null;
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
                if (!extra.Clear)
                {
                    var newKey = "x" + extra.ItemKey;
                    var used = fields.Inputs.SelectMany(i => i.Keys()).Count(k => k == newKey);
                    if (used > (input.Extra?.Key == newKey ? 1 : 0)) return "fieldInvalid";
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
            case MoveOptionToNewChild move:
            {
                var lists = new List<(OptionModel Option, List<OptionModel> Parent)>();
                CollectOptionLists(fields.Inputs, lists);
                var found = lists.FirstOrDefault(f => f.Option.Key == move.SourceKey);
                if (found.Option is null) return null;
                if (AllKeys(fields).Contains(move.NewKey)) return null;
                var targetInput = fields.Inputs.FirstOrDefault(i => i.Type == "formInput");
                if (targetInput is null) return null;
                found.Parent.Remove(found.Option);
                targetInput.Options.Add(new OptionModel(move.NewKey, "nv", move.Text) { Child = found.Option });
                return ValidOptionDepths(fields) ? null : "fieldInvalid";
            }
            case MoveExtraToNewInput move:
            {
                var source = fields.Inputs.FirstOrDefault(i => i.Extra is not null);
                if (source?.Extra is not { } extra) return null;
                if (fields.Inputs.SelectMany(i => i.Keys()).Where(k => k != extra.Key).Contains(move.NewKey)) return null;
                source.Extra = null;
                fields.Inputs.Add(new InputModel { Key = move.NewKey, Label = move.Label, Name = move.Name, Extra = extra });
                return null;
            }
            case WholeListWithPath path:
            {
                var input = fields.Inputs.FirstOrDefault(i => i.Key == path.ItemKey);
                if (input is null) return "badPath";
                if (input.Type != "formInput") return "unknownField";
                input.Label = path.Label;
                return null;
            }
            default:
                return "badInput";
        }
    }

    private static void CollectOptionLists(List<InputModel> inputs, List<(OptionModel Option, List<OptionModel> Parent)> found)
    {
        foreach (var input in inputs) CollectOptionLists(input.Options, found);
    }

    private static void CollectOptionLists(List<OptionModel> options, List<(OptionModel Option, List<OptionModel> Parent)> found)
    {
        foreach (var option in options)
        {
            found.Add((option, options));
            CollectOptionLists(option.Options, found);
            if (option.Child is { } child) CollectChildLists(child, found);
        }
    }

    private static void CollectChildLists(OptionModel option, List<(OptionModel Option, List<OptionModel> Parent)> found)
    {
        CollectOptionLists(option.Options, found);
        if (option.Child is { } child) CollectChildLists(child, found);
    }

    private string? ApplyMoveOption(FieldsModel fields, MoveOptionCase move)
    {
        var options = new List<(OptionModel Option, List<OptionModel> Parent)>();
        CollectOptions(fields.Inputs, options);
        var moving = options.FirstOrDefault(o => o.Option.Options.Count > 0 && (!move.OnlyMissingExtra || o.Option.Extra is null));
        if (moving.Option is null)
        {
            return null;
        }
        var p = moving.Option;
        _lastMovedOptionKey = p.Key;
        var source = moving.Parent;
        if (move.Case == 3)
        {
            // p holds c: c takes p's place and holds p.
            var child = p.Options[0];
            p.Options.RemoveAt(0);
            var at = source.IndexOf(p);
            child.Options.Insert(0, p);
            source[at] = child;
            return ValidOptionDepths(fields) ? null : "fieldInvalid";
        }
        var target = options.FirstOrDefault(o =>
            !ReferenceEquals(o.Option, p) && !ReferenceEquals(o.Option.Options, source) && !HoldsOption(p, o.Option));
        if (target.Option is null)
        {
            return null;
        }
        source.Remove(p);
        target.Option.Options.Add(p);
        if (move.Case == 0)
        {
            p.Options.RemoveAt(0);
        }
        else if (move.Case == 1)
        {
            var child = p.Options[0];
            p.Options.RemoveAt(0);
            target.Option.Options.Add(child);
        }
        else
        {
            if (move.ClearExtra)
            {
                p.Extra = null;
            }
            else
            {
                p.Extra = p.Extra is null
                    ? new ExtraModel("x" + p.Key, move.Note, move.Code)
                    : p.Extra with { Note = move.Note, Code = move.Code };
            }
        }
        return ValidOptionDepths(fields) ? null : "fieldInvalid";
    }

    private static bool ValidOptionDepths(FieldsModel fields)
    {
        foreach (var input in fields.Inputs)
        {
            foreach (var option in input.Options)
            {
                if (!ValidOptionDepth(option, 1))
                {
                    return false;
                }
            }
        }
        return true;
    }

    private static bool ValidOptionDepth(OptionModel option, int depth) =>
        depth < 4 && (option.Extra is null || depth + 1 < 4) &&
        option.Options.All(child => ValidOptionDepth(child, depth + 1)) &&
        (option.Child is null || ValidOptionDepth(option.Child, depth + 1));

    private static void CollectOptions(List<InputModel> inputs, List<(OptionModel Option, List<OptionModel> Parent)> found)
    {
        foreach (var input in inputs)
        {
            CollectOptions(input.Options, found);
        }
    }

    private static void CollectOptions(List<OptionModel> list, List<(OptionModel Option, List<OptionModel> Parent)> found)
    {
        foreach (var option in list)
        {
            found.Add((option, list));
            CollectOptions(option.Options, found);
        }
    }

    private static bool HoldsOption(OptionModel parent, OptionModel candidate) =>
        parent.Options.Any(o => ReferenceEquals(o, candidate) || HoldsOption(o, candidate));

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
            if (b.Key != a.Key || b.Type != a.Type)
            {
                return true;
            }
            if (b.Type == "formNote")
            {
                if (b.NoteCode != a.NoteCode)
                {
                    return true;
                }
                continue;
            }
            if (b.Name != a.Name || HasOptionCarriage(b.Options, a.Options) || !SameInvariantChoices(b.Choices, a.Choices))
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
        }
        return false;
    }

    private static bool HasOptionCarriage(List<OptionModel> before, List<OptionModel> after)
    {
        if (before.Count != after.Count)
        {
            return true;
        }
        for (var i = 0; i < after.Count; i++)
        {
            var b = before[i];
            var a = after[i];
            if (b.Key != a.Key || b.Value != a.Value || (b.Extra is null) != (a.Extra is null) || b.Extra?.Key != a.Extra?.Key ||
                b.Extra?.Code != a.Extra?.Code || (b.Child is null) != (a.Child is null) ||
                (b.Child is not null && a.Child is not null && HasOptionCarriage([b.Child], [a.Child])) ||
                HasOptionCarriage(b.Options, a.Options))
            {
                return true;
            }
        }
        return false;
    }

    private static bool SameInvariantChoices(List<ChoiceModel> a, List<ChoiceModel> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Key == p.Second.Key && p.First.Value == p.Second.Value);

    private static bool SameFixed(List<ChoiceModel> a, List<ChoiceModel> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First == p.Second);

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
        copy.Options = [.. item.Options.Select(NewOptionFrom)];
        copy.Choices = [.. item.Choices.Select(c => new ChoiceModel(c.Key, c.Value, null))];
        copy.Fixed = [.. item.Fixed.Select(c => c with { })];
        return copy;
    }

    private static OptionModel NewOptionFrom(OptionModel option) => new(option.Key, option.Value, null)
    {
        Options = [.. option.Options.Select(NewOptionFrom)],
        Child = option.Child is null ? null : NewOptionFrom(option.Child),
        Extra = option.Extra is null ? null : new ExtraModel(option.Extra.Key, null, option.Extra.Code),
    };

    private sealed class CarryState
    {
        public Dictionary<string, InputModel> PriorInputs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, InputModel> AfterInputs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, InputModel> OtherInputs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OptionModel> PriorOptions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OptionModel> AfterOptions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OptionModel> OtherOptions { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ChoiceModel> PriorChoices { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ChoiceModel> AfterChoices { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ChoiceModel> OtherChoices { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ExtraModel> PriorExtras { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ExtraModel> AfterExtras { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ExtraModel> OtherExtras { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Consumed { get; } = new(StringComparer.Ordinal);

        public bool AfterHas(string key) => AfterInputs.ContainsKey(key) || AfterOptions.ContainsKey(key) || AfterChoices.ContainsKey(key) || AfterExtras.ContainsKey(key);

        public bool BeforeHas(string key) => PriorInputs.ContainsKey(key) || PriorOptions.ContainsKey(key) || PriorChoices.ContainsKey(key) || PriorExtras.ContainsKey(key);

        public CarryState(List<InputModel> before, List<InputModel> after, List<InputModel> other)
        {
            Index(before, PriorInputs, PriorOptions, PriorChoices, PriorExtras);
            Index(after, AfterInputs, AfterOptions, AfterChoices, AfterExtras);
            Index(other, OtherInputs, OtherOptions, OtherChoices, OtherExtras);
        }

        private static void Index(List<InputModel> inputs, Dictionary<string, InputModel> inputMap, Dictionary<string, OptionModel> optionMap,
            Dictionary<string, ChoiceModel> choiceMap, Dictionary<string, ExtraModel> extraMap)
        {
            foreach (var input in inputs)
            {
                inputMap[input.Key] = input;
                if (input.Extra is { } inputExtra) extraMap[inputExtra.Key] = inputExtra;
                IndexOptions(input.Options, optionMap, extraMap);
                foreach (var choice in input.Choices)
                {
                    choiceMap[choice.Key] = choice;
                }
            }
        }

        private static void IndexOptions(List<OptionModel> options, Dictionary<string, OptionModel> optionMap, Dictionary<string, ExtraModel> extraMap)
        {
            foreach (var option in options)
            {
                optionMap[option.Key] = option;
                if (option.Extra is { } extra) extraMap[extra.Key] = extra;
                IndexOptions(option.Options, optionMap, extraMap);
                if (option.Child is { } child) IndexOptions([child], optionMap, extraMap);
            }
        }
    }

    /// <summary>
    /// For each item of the other language's list, the index in the writer's list of the next of its neighbours that the
    /// writer has, or null after the last of them. An item only the other language has goes before that one, as
    /// <c>MatchedLists.PlacesAmong</c> does.
    /// </summary>
    private static int?[] PlacesAmong<T>(IReadOnlyList<T> writer, IReadOnlyList<T> other, Func<T, string> keyOf)
    {
        var writerIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < writer.Count; i++)
        {
            writerIndex.TryAdd(keyOf(writer[i]), i);
        }
        var places = new int?[other.Count];
        int? next = null;
        for (var i = other.Count - 1; i >= 0; i--)
        {
            places[i] = next;
            if (writerIndex.TryGetValue(keyOf(other[i]), out var at))
            {
                next = at;
            }
        }
        return places;
    }

    /// <summary>The other language's inputs after carrying the writer's change: keys, types and invariant values follow, while its own texts stay.</summary>
    public static List<InputModel> CarryInputs(List<InputModel> beforeW, List<InputModel> afterW, List<InputModel> other)
    {
        var state = new CarryState(beforeW, afterW, other);
        var carried = new List<InputModel>();
        foreach (var item in afterW)
        {
            state.Consumed.Add(item.Key);
            var old = state.PriorInputs.GetValueOrDefault(item.Key);
            if (old is not null && old.Type != item.Type)
            {
                old = null;
            }
            var theirs = state.OtherInputs.GetValueOrDefault(item.Key);
            if (theirs is not null && theirs.Type != item.Type)
            {
                theirs = null;
            }
            carried.Add(CarryInput(state, item, old, theirs));
        }
        var places = PlacesAmong(afterW, other, item => item.Key);
        var leading = new Dictionary<int, List<InputModel>>();
        var trailing = new List<InputModel>();
        for (var i = 0; i < other.Count; i++)
        {
            var theirsItem = other[i];
            if (state.Consumed.Contains(theirsItem.Key) || state.AfterHas(theirsItem.Key) || state.BeforeHas(theirsItem.Key))
            {
                continue;
            }
            var leftover = theirsItem.Clone();
            leftover.Options = KeepLeftoverOptions(theirsItem.Options, state);
            leftover.Choices = KeepLeftoverChoices(theirsItem.Choices, state);
            if (places[i] is { } place)
            {
                if (!leading.TryGetValue(place, out var items))
                {
                    leading[place] = items = [];
                }
                items.Add(leftover);
            }
            else
            {
                trailing.Add(leftover);
            }
            state.Consumed.Add(theirsItem.Key);
        }
        var result = new List<InputModel>();
        for (var i = 0; i < carried.Count; i++)
        {
            if (leading.TryGetValue(i, out var items))
            {
                result.AddRange(items);
            }
            result.Add(carried[i]);
        }
        result.AddRange(trailing);
        return result;
    }

    private static List<OptionModel> KeepLeftoverOptions(List<OptionModel> options, CarryState state)
    {
        var result = new List<OptionModel>();
        foreach (var option in options)
        {
            if (state.Consumed.Contains(option.Key) || state.AfterHas(option.Key) || state.BeforeHas(option.Key))
            {
                continue;
            }
            var copy = option.Copy();
            copy.Options = KeepLeftoverOptions(option.Options, state);
            copy.Child = option.Child is not null &&
                !(state.Consumed.Contains(option.Child.Key) || state.AfterHas(option.Child.Key) || state.BeforeHas(option.Child.Key))
                ? KeepLeftoverOption(option.Child, state)
                : null;
            copy.Extra = option.Extra is not null &&
                !(state.Consumed.Contains(option.Extra.Key) || state.AfterHas(option.Extra.Key) || state.BeforeHas(option.Extra.Key))
                ? option.Extra with { }
                : null;
            result.Add(copy);
            state.Consumed.Add(option.Key);
        }
        return result;
    }

    private static OptionModel KeepLeftoverOption(OptionModel option, CarryState state)
    {
        var copy = option.Copy();
        copy.Options = KeepLeftoverOptions(option.Options, state);
        copy.Child = option.Child is not null &&
            !(state.Consumed.Contains(option.Child.Key) || state.AfterHas(option.Child.Key) || state.BeforeHas(option.Child.Key))
            ? KeepLeftoverOption(option.Child, state)
            : null;
        copy.Extra = option.Extra is not null &&
            !(state.Consumed.Contains(option.Extra.Key) || state.AfterHas(option.Extra.Key) || state.BeforeHas(option.Extra.Key))
            ? option.Extra with { }
            : null;
        state.Consumed.Add(option.Key);
        return copy;
    }

    private static List<ChoiceModel> KeepLeftoverChoices(List<ChoiceModel> choices, CarryState state)
    {
        var result = new List<ChoiceModel>();
        foreach (var choice in choices)
        {
            if (state.Consumed.Contains(choice.Key) || state.AfterHas(choice.Key) || state.BeforeHas(choice.Key))
            {
                continue;
            }
            result.Add(choice with { });
            state.Consumed.Add(choice.Key);
        }
        return result;
    }

    private static InputModel CarryInput(CarryState state, InputModel item, InputModel? old, InputModel? theirs)
    {
        if (item.Type == "formNote")
        {
            return new InputModel
            {
                Key = item.Key,
                Type = "formNote",
                NoteText = theirs?.NoteText,
                NoteCode = theirs is null || old is null || old.NoteCode != item.NoteCode ? item.NoteCode : theirs.NoteCode,
            };
        }
        var carried = new InputModel
        {
            Key = item.Key,
            Type = item.Type,
            Label = theirs?.Label,
            Name = theirs is null || old is null || old.Name != item.Name ? item.Name : theirs.Name,
            Detail = CarryDetail(old?.Detail, item.Detail, theirs?.Detail, old is not null, theirs is not null),
            Extra = CarryExtra(old?.Extra, item.Extra, theirs?.Extra, old is not null, theirs is not null, state),
        };
        carried.Options = CarryOptions(item.Options, theirs?.Options ?? [], state);
        carried.Choices = CarryChoices(item.Choices, theirs?.Choices ?? [], state);
        carried.Fixed = theirs is null || old is null || !SameFixed(old.Fixed, item.Fixed)
            ? [.. item.Fixed.Select(c => c with { })]
            : [.. theirs.Fixed.Select(c => c with { })];
        return carried;
    }

    private static List<OptionModel> CarryOptions(List<OptionModel> writer, List<OptionModel> otherParent, CarryState state)
    {
        var carried = new List<OptionModel>();
        foreach (var item in writer)
        {
            state.Consumed.Add(item.Key);
            carried.Add(CarryOption(state, item));
        }
        var places = PlacesAmong(writer, otherParent, item => item.Key);
        var leading = new Dictionary<int, List<OptionModel>>();
        var trailing = new List<OptionModel>();
        for (var i = 0; i < otherParent.Count; i++)
        {
            var theirsItem = otherParent[i];
            if (state.Consumed.Contains(theirsItem.Key) || state.AfterHas(theirsItem.Key) || state.BeforeHas(theirsItem.Key))
            {
                continue;
            }
            var leftover = KeepLeftoverOption(theirsItem, state);
            if (places[i] is { } place)
            {
                if (!leading.TryGetValue(place, out var items))
                {
                    leading[place] = items = [];
                }
                items.Add(leftover);
            }
            else
            {
                trailing.Add(leftover);
            }
        }
        var result = new List<OptionModel>();
        for (var i = 0; i < carried.Count; i++)
        {
            if (leading.TryGetValue(i, out var items))
            {
                result.AddRange(items);
            }
            result.Add(carried[i]);
        }
        result.AddRange(trailing);
        return result;
    }

    private static OptionModel CarryOption(CarryState state, OptionModel item)
    {
        state.Consumed.Add(item.Key);
        var old = state.PriorOptions.GetValueOrDefault(item.Key);
        var theirs = state.OtherOptions.GetValueOrDefault(item.Key);
        return new OptionModel(item.Key,
            theirs is null || old is null || old.Value != item.Value ? item.Value : theirs.Value,
            theirs?.Text)
        {
            Options = CarryOptions(item.Options, theirs?.Options ?? [], state),
            Child = item.Child is null ? null : CarryOption(state, item.Child),
            Extra = CarryExtra(old?.Extra, item.Extra, theirs?.Extra, old is not null, theirs is not null, state),
        };
    }

    private static List<ChoiceModel> CarryChoices(List<ChoiceModel> writer, List<ChoiceModel> otherParent, CarryState state)
    {
        var carried = new List<ChoiceModel>();
        foreach (var item in writer)
        {
            state.Consumed.Add(item.Key);
            var old = state.PriorChoices.GetValueOrDefault(item.Key);
            var theirs = state.OtherChoices.GetValueOrDefault(item.Key);
            carried.Add(new ChoiceModel(item.Key,
                theirs is null || old is null || old.Value != item.Value ? item.Value : theirs.Value,
                theirs?.Text));
        }
        var places = PlacesAmong(writer, otherParent, item => item.Key);
        var leading = new Dictionary<int, List<ChoiceModel>>();
        var trailing = new List<ChoiceModel>();
        for (var i = 0; i < otherParent.Count; i++)
        {
            var theirsItem = otherParent[i];
            if (state.Consumed.Contains(theirsItem.Key) || state.AfterHas(theirsItem.Key) || state.BeforeHas(theirsItem.Key))
            {
                continue;
            }
            var leftover = theirsItem with { };
            if (places[i] is { } place)
            {
                if (!leading.TryGetValue(place, out var items))
                {
                    leading[place] = items = [];
                }
                items.Add(leftover);
            }
            else
            {
                trailing.Add(leftover);
            }
            state.Consumed.Add(theirsItem.Key);
        }
        var result = new List<ChoiceModel>();
        for (var i = 0; i < carried.Count; i++)
        {
            if (leading.TryGetValue(i, out var items))
            {
                result.AddRange(items);
            }
            result.Add(carried[i]);
        }
        result.AddRange(trailing);
        return result;
    }

    private static DetailModel? CarryDetail(DetailModel? beforeW, DetailModel? afterW, DetailModel? other, bool hadPrior, bool hasOther)
    {
        if (!hasOther)
        {
            return afterW is null ? null : new DetailModel(afterW.Value, null);
        }
        if (!hadPrior)
        {
            return afterW is null ? other : new DetailModel(afterW.Value, other?.Text);
        }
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
            return new DetailModel(afterW.Value, other?.Text);
        }
        if (other is null)
        {
            // As a single component: an object neither set nor cleared does not fill a missing counterpart.
            return null;
        }
        return new DetailModel(beforeW.Value != afterW.Value ? afterW.Value : other.Value, other.Text);
    }

    private static ExtraModel? CarryExtra(ExtraModel? beforeW, ExtraModel? afterW, ExtraModel? other, bool hadPrior, bool hasOther, CarryState state)
    {
        if (afterW is null)
        {
            if (beforeW is not null) return null;
            if (other is not null && !state.AfterHas(other.Key) && !state.BeforeHas(other.Key)) return other with { };
            return null;
        }
        var old = state.PriorExtras.GetValueOrDefault(afterW.Key) ?? beforeW;
        var theirs = state.OtherExtras.GetValueOrDefault(afterW.Key) ?? other;
        if (theirs is null) return new ExtraModel(afterW.Key, null, afterW.Code);
        var code = old is null || old.Code != afterW.Code ? afterW.Code : theirs.Code;
        return new ExtraModel(afterW.Key, theirs.Note, code);
    }

    private static List<string> LostTexts(FieldsModel before, FieldsModel after) => LostTexts(before.Inputs, after.Inputs, isOther: false);

    private static string ItemId(string kind, string key, string shape) => $"{kind}:{key}:{shape}";

    private static List<string> LostTexts(List<InputModel> before, List<InputModel> after, bool isOther)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        var lost = new List<string>();
        var resultExtras = new Dictionary<string, ExtraModel>(StringComparer.Ordinal);
        void AddResultOptions(List<OptionModel> options)
        {
            foreach (var option in options)
            {
                result[ItemId("O", option.Key, "formOption")] = option;
                if (option.Extra is { } extra) resultExtras[extra.Key] = extra;
                AddResultOptions(option.Options);
                if (option.Child is { } child) AddResultOptions([child]);
            }
        }
        foreach (var input in after)
        {
            result[ItemId("I", input.Key, input.Type)] = input;
            if (input.Type == "formInput")
            {
                if (input.Extra is { } inputExtra) resultExtras[inputExtra.Key] = inputExtra;
                AddResultOptions(input.Options);
                foreach (var choice in input.Choices)
                {
                    result[ItemId("C", choice.Key, "choice")] = choice;
                }
            }
        }
        void AddText(string? text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                lost.Add(text);
            }
        }
        void WalkChoices(List<ChoiceModel> choices)
        {
            foreach (var choice in choices)
            {
                if (!result.ContainsKey(ItemId("C", choice.Key, "choice")))
                {
                    AddText(choice.Text);
                }
            }
        }
        void WalkOptions(List<OptionModel> options)
        {
            foreach (var option in options)
            {
                if (result.TryGetValue(ItemId("O", option.Key, "formOption"), out var now) && now is OptionModel current)
                {
                    if (option.Extra is { Note: { Length: > 0 } note } &&
                        (!resultExtras.TryGetValue(option.Extra.Key, out var nowExtra) || (isOther && nowExtra.Note != note)))
                    {
                        lost.Add(note);
                    }
                }
                else
                {
                    AddText(option.Text);
                    AddText(option.Extra?.Note);
                }
                WalkOptions(option.Options);
                if (option.Child is { } child) WalkOptions([child]);
            }
        }
        foreach (var input in before)
        {
            if (result.TryGetValue(ItemId("I", input.Key, input.Type), out var now) && now is InputModel current)
            {
                if (input.Type == "formInput")
                {
                    if (input.Extra is { Note: { Length: > 0 } note } &&
                        (!resultExtras.TryGetValue(input.Extra.Key, out var nowExtra) || (isOther && nowExtra.Note != note)))
                    {
                        lost.Add(note);
                    }
                    if (input.Detail is { Text: { Length: > 0 } text } && (current.Detail is null || (isOther && current.Detail.Text != text)))
                    {
                        lost.Add(text);
                    }
                }
            }
            else if (input.Type == "formNote")
            {
                AddText(input.NoteText);
            }
            else
            {
                AddText(input.Label);
                AddText(input.Detail?.Text);
                AddText(input.Extra?.Note);
            }
            WalkOptions(input.Options);
            WalkChoices(input.Choices);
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

    /// <summary>The writer language's current view as a set patch body: whole inputs, or one nested list without nested keys.</summary>
    public JsonObject SetBodyFor(MatchedCommand command)
    {
        var fields = WriterView(command.Changeset, command.Locale);
        if (command is OuterOpKeylessNested)
        {
            return fields.Inputs.FirstOrDefault(i => i.Type == "formInput") is { } target
                ? new JsonObject { ["inputs[k:" + target.Key + "].options"] = StripOptionKeys(target.Options) }
                : new JsonObject();
        }
        if (command is WholeListWithPath path)
        {
            return new JsonObject
            {
                ["inputs"] = StripInputKeys(fields.Inputs),
                ["inputs[k:" + path.ItemKey + "].label"] = path.Label,
            };
        }
        if (command is ResendKeys resend && resend.PathOnly && fields.Inputs.FirstOrDefault(i => i.Type == "formInput") is { } first)
        {
            return new JsonObject { ["inputs[k:" + first.Key + "].options"] = StripOptionKeys(first.Options) };
        }
        if (command is ResendKeys)
        {
            return new JsonObject { ["inputs"] = StripInputKeys(fields.Inputs) };
        }
        if (command is MoveOptionCase { KeylessChild: true } && _lastWriterInputs is not null && _lastMovedOptionKey is { } movedKey)
        {
            var inputs = (JsonArray)_lastWriterInputs.DeepClone();
            if (FindOptionJson(inputs, movedKey) is { } moved && moved["fields"] is JsonObject movedFields &&
                movedFields["options"] is JsonArray children)
            {
                movedFields["options"] = StripOptionArrayKeys(children);
            }
            return new JsonObject { ["inputs"] = inputs };
        }
        return new JsonObject { ["inputs"] = _lastWriterInputs?.DeepClone() ?? InputsJson(fields.Inputs) };
    }

    private static JsonObject? FindOptionJson(JsonNode? node, string key)
    {
        var stack = new Stack<JsonNode?>();
        stack.Push(node);
        while (stack.TryPop(out var current))
        {
            if (current is JsonObject obj)
            {
                if ((string?)obj["key"] == key && (string?)obj["type"] == "formOption")
                {
                    return obj;
                }
                foreach (var (_, value) in obj)
                {
                    stack.Push(value);
                }
            }
            else if (current is JsonArray array)
            {
                foreach (var item in array)
                {
                    stack.Push(item);
                }
            }
        }
        return null;
    }

    private static JsonArray InputsJson(List<InputModel> items) => new([.. items.Select(i => (JsonNode?)InputJson(i))]);

    private static JsonArray OptionsJson(List<OptionModel> options) => new([.. options.Select(o => (JsonNode?)OptionJson(o))]);

    private static JsonArray ChoicesJson(List<ChoiceModel> choices) => new([.. choices.Select(c => (JsonNode?)ChoiceJson(c))]);

    private static JsonObject ChoiceJson(ChoiceModel choice) => new()
    {
        ["key"] = choice.Key,
        ["fields"] = new JsonObject { ["value"] = choice.Value, ["text"] = choice.Text },
    };

    private static JsonObject? ExtraJson(ExtraModel? extra) => extra is null ? null : new JsonObject
    {
        ["key"] = extra.Key,
        ["type"] = "formExtra",
        ["sys"] = new JsonObject { ["ref"] = null },
        ["fields"] = new JsonObject { ["note"] = extra.Note, ["code"] = extra.Code },
    };

    private static JsonObject OptionJson(OptionModel option) => new()
    {
        ["key"] = option.Key,
        ["type"] = "formOption",
        ["sys"] = new JsonObject { ["ref"] = null },
        ["fields"] = new JsonObject
        {
            ["value"] = option.Value,
            ["text"] = option.Text,
            ["options"] = OptionsJson(option.Options),
            ["child"] = option.Child is null ? null : OptionJson(option.Child),
            ["extra"] = ExtraJson(option.Extra),
        },
    };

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
                ["options"] = OptionsJson(item.Options),
                ["choices"] = ChoicesJson(item.Choices),
                ["detail"] = item.Detail is null ? null : new JsonObject { ["value"] = item.Detail.Value, ["text"] = item.Detail.Text },
                ["extra"] = ExtraJson(item.Extra),
                ["fixed"] = new JsonArray([.. item.Fixed.Select(c => (JsonNode?)ChoiceJson(c))]),
                ["fixedOptions"] = new JsonArray(),
                ["tag"] = null,
                ["fixedTag"] = null,
                ["shared"] = null,
                ["secret"] = null,
                ["legacy"] = null,
            },
        };
    }

    private static JsonObject StripOption(JsonObject option)
    {
        var copy = (JsonObject)option.DeepClone();
        copy.Remove("key");
        if (copy["fields"] is JsonObject fields)
        {
            if (fields["options"] is JsonArray nested) fields["options"] = StripOptionArrayKeys(nested);
            if (fields["child"] is JsonObject child) fields["child"] = StripOption(child);
            if (fields["extra"] is JsonObject extra) extra.Remove("key");
        }
        return copy;
    }

    private static JsonArray StripOptionKeys(List<OptionModel> options) =>
        new([.. options.Select(option => (JsonNode)StripOption(OptionJson(option)))]);

    private static JsonArray StripInputKeys(List<InputModel> inputs) =>
        new([.. inputs.Select(input =>
        {
            var item = InputJson(input);
            if (item["fields"] is JsonObject fields)
            {
                if (fields["options"] is JsonArray options)
                {
                    fields["options"] = StripOptionArrayKeys(options);
                }
                foreach (var list in new[] { "choices", "fixed" })
                {
                    if (fields[list] is JsonArray entries)
                    {
                        foreach (var entry in entries.OfType<JsonObject>())
                        {
                            entry.Remove("key");
                        }
                    }
                }
                if (fields["extra"] is JsonObject component)
                {
                    component.Remove("key");
                }
            }
            return (JsonNode)item;
        })]);

    private static JsonArray StripOptionArrayKeys(JsonArray options) =>
        new([.. options.OfType<JsonObject>().Select(option => (JsonNode)StripOption(option))]);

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
