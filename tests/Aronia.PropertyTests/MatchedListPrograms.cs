using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>
/// Generators for random programs of matched-list writes, leases and a second writer with a stale base, in shared drafts
/// and a changeset, across three locales, by the ordinary writer, a second writer and (when asked) an actor limited to
/// one language.
/// </summary>
internal static class MatchedListPrograms
{
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", null, "Ålesund"];
    public static readonly string[] Keys = ["a", "b", "c", "d", "u"];
    public static readonly string[] FixedKeys = ["fa", "fb", "fc"];
    public static readonly string[] NewKeys = ["n", "x", "y", "z", "w", "j", "k", "m"];

    private static readonly Gen<string> Key = Gen.Int[0, Keys.Length - 1].Select(i => Keys[i]);
    private static readonly Gen<string> NewKey = Gen.Int[0, NewKeys.Length - 1].Select(i => NewKeys[i]);
    private static readonly Gen<string> FixedKey = Gen.Int[0, FixedKeys.Length - 1].Select(i => FixedKeys[i]);
    private static readonly Gen<string?> Text = Gen.Int[0, Texts.Length - 1].Select(i => Texts[i]);
    private static readonly Gen<bool> Unset = Gen.Frequency((7, Gen.Const(false)), (1, Gen.Const(true)));

    private static readonly Gen<(int Actor, bool Changeset, int Locale)> TargetPlain =
        Gen.Select(
            Gen.Frequency((6, Gen.Const(0)), (5, Gen.Const(1))),
            Gen.Bool,
            Gen.Frequency((4, Gen.Const(0)), (3, Gen.Const(1)), (2, Gen.Const(2))),
            (actor, changeset, locale) => (actor, changeset, locale));

    private static readonly Gen<(int Actor, bool Changeset, int Locale)> TargetAll = Gen.Frequency(
        (14, TargetPlain),
        (2, Gen.Select(Gen.Const(2), Gen.Bool, (_, changeset) => (2, changeset, MatchedModel.En))));

    private static Gen<int> BaseAgo(int actor, bool changeset, int locale) => actor != 1
        ? Gen.Const(0)
        : !changeset || locale == MatchedModel.En
            ? Gen.Frequency((3, Gen.Const(0)), (1, Gen.Const(1)), (1, Gen.Const(2)), (1, Gen.Const(3)))
            : Gen.Const(0);

    private static Gen<MatchedCommand> Kind(int kind, (int Actor, bool Changeset, int Locale) target)
    {
        var (actor, changeset, locale) = target;
        var baseAgo = BaseAgo(actor, changeset, locale);
        return kind switch
        {
            0 => baseAgo.SelectMany(b => Gen.Select(Gen.Int[0, 6], Unset, (t, unset) => (t, unset)).SelectMany(t =>
                Gen.Select(Key, Key, Text, (item, sub, value) => (MatchedCommand)new PathWrite(
                    actor, changeset, locale, b, (PathTarget)t.t, item, sub, value, t.unset)))),
            1 => baseAgo.SelectMany(b => Gen.Select(Key, Text, Text, (key, label, name) =>
                (MatchedCommand)new InsertInput(actor, changeset, locale, b, key, label, name))),
            2 => baseAgo.SelectMany(b => Key.Select(key => (MatchedCommand)new RemoveInput(actor, changeset, locale, b, key))),
            3 => baseAgo.SelectMany(b => Gen.Select(Key, Gen.Int[-1, Keys.Length - 1], (key, before) =>
                (MatchedCommand)new MoveInput(actor, changeset, locale, b, key, before < 0 ? null : Keys[before]))),
            4 or 5 => baseAgo.SelectMany(b =>
                Gen.Select(Key, Gen.Frequency((3, Gen.Const("insert")), (1, Gen.Const("move")), (2, Gen.Const("remove"))), (item, op) => (item, op))
                    .SelectMany(t => Gen.Select(Key, Text, Text, Gen.Int[-1, Keys.Length - 1], (child, value, text, before) =>
                        (MatchedCommand)new NestedOp(actor, changeset, locale, b, t.item, kind == 5, t.op, child, t.op == "insert" ? value : null,
                            t.op == "insert" ? text : null, t.op == "move" && before >= 0 ? Keys[before] : null)))),
            6 => baseAgo.SelectMany(b =>
                Gen.Select(Key, Text, Text, (key, label, name) => new WholeItem(key, label, name)).Array[0, 3]
                    .Select(items => (MatchedCommand)new SetWhole(actor, changeset, locale, b, [.. items]))),
            7 => baseAgo.SelectMany(b => Gen.Select(Key, Text, Text, Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))), (key, note, code, clear) =>
                (MatchedCommand)new SetExtra(actor, changeset, locale, b, key, note, code, clear))),
            8 => baseAgo.SelectMany(b => Gen.Select(Key, Text, Text, Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))), (key, value, text, clear) =>
                (MatchedCommand)new SetDetail(actor, changeset, locale, b, key, value, text, clear))),
            9 => baseAgo.SelectMany(b => Gen.Select(Key,
                Gen.Select(FixedKey, Text, Text, (key, value, text) => new ChoiceModel(key, value, text)).Array[0, 2],
                (key, items) => (MatchedCommand)new SetFixed(actor, changeset, locale, b, key, [.. items]))),
            10 => baseAgo.SelectMany(b => Gen.Select(Key, Text, Text, (key, text, code) =>
                (MatchedCommand)new ChangeType(actor, changeset, locale, b, key, text, code))),
            11 => Gen.Const<MatchedCommand>(new AddLocaleCommand(0, false, MatchedModel.Fr, 0)),
            12 => Gen.Const<MatchedCommand>(new ReplacePartCommand(0, false, MatchedModel.Fr, 0)),
            13 => Gen.Select(
                Gen.Int[0, 3],
                Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))),
                Text,
                Text,
                Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))),
                (optionCase, clear, note, code, keyless) => (MatchedCommand)new MoveOptionCase(actor, changeset, locale, 0, optionCase, clear, false, note, code)
                {
                    KeylessChild = keyless && optionCase == 2 && !changeset,
                }),
            14 => Gen.Const<MatchedCommand>(new ResendKeys(actor, changeset, locale, 0, false)),
            15 => Gen.Const<MatchedCommand>(new ResendKeys(actor, changeset, locale, 0, true)),
            16 => baseAgo.SelectMany(b => Gen.Select(NewKey, Text, Text, (key, label, name) =>
                (MatchedCommand)new OuterOpKeylessNested(actor, changeset, locale, b, key, label, name))),
            17 => baseAgo.SelectMany(b => Gen.Select(Key, Text, (key, label) =>
                (MatchedCommand)new WholeListWithPath(actor, changeset, locale, b, key, label))),
            18 => baseAgo.SelectMany(b => Gen.Select(Gen.Int[0, 4].Select(i => (new[] { "o1", "t", "u", "c", "v" })[i]),
                Gen.Int[0, 7].Select(i => (new[] { "nc1", "nc2", "nc3", "nc4", "nc5", "nc6", "nc7", "nc8" })[i]), Text,
                (source, key, text) => (MatchedCommand)new MoveOptionToNewChild(actor, changeset, locale, b, source, key, text))),
            19 => baseAgo.SelectMany(b => Gen.Select(Key, Gen.Int[0, 5].Select(i => (new[] { "ne1", "ne2", "ne3", "ne4", "ne5", "ne6" })[i]),
                Text, Text, (key, newKey, label, name) =>
                (MatchedCommand)new MoveExtraToNewInput(actor, changeset, locale, b, key, newKey, label, name))),
            _ => throw new InvalidOperationException(),
        };
    }

    private static Gen<MatchedCommand> Lease(bool allowLimited)
    {
        var actor = allowLimited
            ? Gen.Frequency((3, Gen.Const(0)), (3, Gen.Const(1)), (2, Gen.Const(2)))
            : Gen.Frequency((1, Gen.Const(0)), (1, Gen.Const(1)));
        return Gen.Select(actor, Gen.Bool, Gen.Frequency((3, Gen.Const(0)), (3, Gen.Const(1)), (2, Gen.Const(2))), (a, changeset, locale) =>
            (Actor: a, Changeset: changeset, Locale: allowLimited && a == 2 ? MatchedModel.En : changeset ? MatchedModel.En : locale))
            .SelectMany(t => Gen.Frequency((4, Gen.Const(true)), (1, Gen.Const(false)))
                .Select(take => (MatchedCommand)new LeaseCommand(t.Actor, t.Changeset, t.Locale, 0, take)));
    }

    /// <summary>One program that reaches every command kind on purpose, so coverage does not depend on a random draw.</summary>
    public static MatchedCommand[] Coverage()
    {
        var commands = new List<MatchedCommand>();
        foreach (var target in Enum.GetValues<PathTarget>())
        {
            var sub = target is PathTarget.OptionValue or PathTarget.OptionText ? "o1"
                : target is PathTarget.ChoiceValue or PathTarget.ChoiceText ? "c1" : "b";
            commands.Add(new PathWrite(0, false, MatchedModel.En, 0, target, "a", sub, "Cover", false));
            commands.Add(new PathWrite(0, false, MatchedModel.En, 0, target, "a", sub, null, true));
        }
        commands.Add(new PathWrite(0, false, MatchedModel.En, 0, PathTarget.Summary, "a", null, "C1", false));
        commands.Add(new PathWrite(1, false, MatchedModel.En, 1, PathTarget.Summary, "a", null, "C2", false));
        commands.Add(new PathWrite(0, false, MatchedModel.En, 0, PathTarget.Label, "missing", null, "x", false));
        commands.Add(new InsertInput(0, false, MatchedModel.En, 0, "a", "dup", "dup"));
        commands.Add(new RemoveInput(0, false, MatchedModel.En, 0, "missing"));
        commands.Add(new InsertInput(0, false, MatchedModel.En, 0, "covnew", "Cov", "cov"));
        commands.Add(new RemoveInput(0, false, MatchedModel.En, 0, "covnew"));
        commands.Add(new MoveInput(0, false, MatchedModel.En, 0, "a", null));
        commands.Add(new NestedOp(0, false, MatchedModel.En, 0, "a", false, "insert", "o2", "v2", "T2", null));
        commands.Add(new NestedOp(0, false, MatchedModel.En, 0, "a", false, "move", "o2", null, null, "o1"));
        commands.Add(new NestedOp(0, false, MatchedModel.En, 0, "a", false, "remove", "o2", null, null, null));
        commands.Add(new NestedOp(0, false, MatchedModel.En, 0, "a", true, "insert", "c2", "v2", "T2", null));
        commands.Add(new NestedOp(0, false, MatchedModel.En, 0, "a", true, "move", "c2", null, null, "c1"));
        commands.Add(new NestedOp(0, false, MatchedModel.En, 0, "a", true, "remove", "c2", null, null, null));
        commands.Add(new SetWhole(0, false, MatchedModel.En, 0, [new WholeItem("a", "A", "n"), new WholeItem("a", "B", "n")]));
        commands.Add(new SetWhole(0, false, MatchedModel.En, 0, [new WholeItem("a", "A", "n")]));
        commands.Add(new InsertInput(0, false, MatchedModel.En, 0, "cov2", "Cov", "cov2"));
        commands.Add(new SetExtra(0, false, MatchedModel.En, 0, "cov2", "N", "C", false));
        commands.Add(new SetExtra(0, false, MatchedModel.En, 0, "cov2", null, null, true));
        commands.Add(new SetDetail(0, false, MatchedModel.En, 0, "cov2", "V", "T", false));
        commands.Add(new SetDetail(0, false, MatchedModel.En, 0, "cov2", null, null, true));
        commands.Add(new SetFixed(0, false, MatchedModel.En, 0, "cov2", [new ChoiceModel("fc", "fv", "ft")]));
        commands.Add(new ChangeType(0, false, MatchedModel.En, 0, "cov2", "T", "C"));
        commands.Add(new LeaseCommand(0, false, MatchedModel.En, 0, true));
        commands.Add(new PathWrite(1, false, MatchedModel.En, 0, PathTarget.Label, "a", null, "Leased", false));
        commands.Add(new LeaseCommand(0, false, MatchedModel.En, 0, false));
        commands.Add(new LeaseCommand(0, false, MatchedModel.De, 0, true));
        commands.Add(new PathWrite(1, false, MatchedModel.De, 0, PathTarget.Label, "a", null, "Leased de", false));
        commands.Add(new LeaseCommand(0, false, MatchedModel.De, 0, false));
        commands.Add(new InsertInput(2, false, MatchedModel.En, 0, "covlim", "L", "l"));
        commands.Add(new MoveOptionCase(0, false, MatchedModel.En, 0, 0, false, false, null, null));
        commands.Add(new MoveOptionCase(0, false, MatchedModel.En, 0, 1, false, false, null, null));
        commands.Add(new MoveOptionCase(0, false, MatchedModel.En, 0, 2, false, false, "Note", "code"));
        commands.Add(new MoveOptionCase(0, false, MatchedModel.En, 0, 2, true, false, null, null));
        commands.Add(new MoveOptionCase(0, false, MatchedModel.En, 0, 3, false, false, null, null));
        commands.Add(new ResendKeys(0, false, MatchedModel.En, 0, false));
        commands.Add(new ResendKeys(0, false, MatchedModel.En, 0, true));
        commands.Add(new OuterOpKeylessNested(0, false, MatchedModel.En, 0, "covop", "Cov op", "cov-op"));
        commands.Add(new WholeListWithPath(0, false, MatchedModel.En, 0, "a", "A path"));
        commands.Add(new MoveOptionToNewChild(0, false, MatchedModel.En, 0, "o1", "newchild", "New child"));
        commands.Add(new MoveExtraToNewInput(0, false, MatchedModel.En, 0, "a", "newextra", "B en", "n-b"));
        commands.Add(new AddLocaleCommand(0, false, MatchedModel.Fr, 0));
        commands.Add(new ReplacePartCommand(0, false, MatchedModel.Fr, 0));
        return [.. commands];
    }

    /// <summary>Deterministic programs for moves with changes inside, a swap, keyless nested lists and the autosave A, B, A, C draft.</summary>
    public static MatchedCommand[][] BlockerPrograms() =>
    [
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 0, false, false, null, null)],
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 1, false, false, null, null)],
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 2, true, false, null, null)],
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 2, true, false, null, null) { KeylessChild = true }],
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 2, false, false, "Changed note", "changed-code")],
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 2, false, true, "Set note", "set-code")],
        [new MoveOptionCase(0, false, MatchedModel.En, 0, 3, false, false, null, null)],
        [new NestedOp(0, true, MatchedModel.En, 0, "a", false, "remove", "u", null, null, null)],
        [new ResendKeys(0, false, MatchedModel.En, 0, false)],
        [new ResendKeys(0, false, MatchedModel.En, 0, true)],
        [new OuterOpKeylessNested(0, false, MatchedModel.En, 0, "n", "Nested op", "nested-op")],
        [
            new PathWrite(0, false, MatchedModel.En, 0, PathTarget.Summary, "a", null, "A", false),
            new PathWrite(0, false, MatchedModel.En, 0, PathTarget.Summary, "a", null, "B", false),
            new PathWrite(0, false, MatchedModel.En, 0, PathTarget.Summary, "a", null, "A", false),
            new PathWrite(0, false, MatchedModel.En, 0, PathTarget.Summary, "a", null, "C", false),
        ],
    ];

    public static Gen<MatchedCommand[]> ProgramFor(bool allowLimited)
    {
        var targets = allowLimited ? TargetAll : TargetPlain;
        var write = targets.SelectMany(t =>
            (t.Changeset
                ? Gen.Frequency(
                    (4, Gen.Const(0)),
                    (3, Gen.Const(1)),
                    (2, Gen.Const(2)),
                    (2, Gen.Const(3)),
                    (2, Gen.Const(4)),
                    (1, Gen.Const(5)),
                    (2, Gen.Const(6)),
                    (2, Gen.Const(7)),
                    (2, Gen.Const(8)),
                    (1, Gen.Const(9)),
                    (1, Gen.Const(10)),
                    (1, Gen.Const(11)),
                    (1, Gen.Const(12)),
                    (2, Gen.Const(13)),
                    (1, Gen.Const(18)),
                    (1, Gen.Const(19)))
                : Gen.Frequency(
                    (4, Gen.Const(0)),
                    (3, Gen.Const(1)),
                    (2, Gen.Const(2)),
                    (2, Gen.Const(3)),
                    (2, Gen.Const(4)),
                    (1, Gen.Const(5)),
                    (2, Gen.Const(6)),
                    (2, Gen.Const(7)),
                    (2, Gen.Const(8)),
                    (1, Gen.Const(9)),
                    (1, Gen.Const(10)),
                    (1, Gen.Const(11)),
                    (1, Gen.Const(12)),
                    (2, Gen.Const(13)),
                    (1, Gen.Const(14)),
                    (1, Gen.Const(15)),
                    (1, Gen.Const(16)),
                    (1, Gen.Const(17)),
                    (1, Gen.Const(18)),
                    (1, Gen.Const(19)))).SelectMany(kind => Kind(kind, t)));
        var command = Gen.Frequency((12, write), (2, Lease(allowLimited)));
        return command.Array[1, 12];
    }
}
