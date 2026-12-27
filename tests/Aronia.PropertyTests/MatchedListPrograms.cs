using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>Generators for random programs of writes to a form's matched inputs and a second writer.</summary>
internal static class MatchedListPrograms
{
    public static readonly string?[] Texts = ["Alpha", "Beta", "Gamma", "", null, "Ålesund"];
    public static readonly string[] Keys = ["a", "b", "c", "d"];

    private static readonly Gen<int> Locale = Gen.Int[0, 1];
    private static readonly Gen<int> Actor = Gen.Int[0, 1];
    private static readonly Gen<bool> Layer = Gen.Bool;
    private static readonly Gen<string> Key = Gen.Int[0, Keys.Length - 1].Select(i => Keys[i]);
    private static readonly Gen<string?> Text = Gen.Int[0, Texts.Length - 1].Select(i => Texts[i]);
    private static readonly Gen<bool> Unset = Gen.Frequency((7, Gen.Const(false)), (1, Gen.Const(true)));

    private static readonly Gen<MatchedCommand> PathCommand =
        Gen.Select(Actor, Layer, Locale, Gen.Int[0, 6], Unset, (actor, changeset, locale, target, unset) => (actor, changeset, locale, (PathTarget)target, unset))
            .SelectMany(t => Gen.Select(Key, Key, Text, (item, sub, value) => (MatchedCommand)new PathWrite(t.Item1, t.Item2, t.locale, t.Item4, item, sub, value, t.unset)));

    private static readonly Gen<MatchedCommand> InsertCommand =
        Gen.Select(Actor, Layer, Locale, Key, Text, Text, (actor, changeset, locale, key, label, name) => (MatchedCommand)new InsertInput(actor, changeset, locale, key, label, name));

    private static readonly Gen<MatchedCommand> RemoveCommand =
        Gen.Select(Actor, Layer, Locale, Key, (actor, changeset, locale, key) => (MatchedCommand)new RemoveInput(actor, changeset, locale, key));

    private static readonly Gen<MatchedCommand> MoveCommand =
        Gen.Select(Actor, Layer, Locale, Key, Gen.Int[-1, Keys.Length - 1],
            (actor, changeset, locale, key, before) => (MatchedCommand)new MoveInput(actor, changeset, locale, key, before < 0 ? null : Keys[before]));

    private static Gen<MatchedCommand> Nested(bool choices) =>
        Gen.Select(Actor, Layer, Locale, Key, Gen.Frequency((3, Gen.Const("insert")), (1, Gen.Const("move")), (2, Gen.Const("remove"))),
                (actor, changeset, locale, item, op) => (actor, changeset, locale, item, op))
            .SelectMany(t => Gen.Select(Key, Text, Text, Gen.Int[-1, Keys.Length - 1], (child, value, text, before) => (MatchedCommand)new NestedOp(
                t.Item1, t.Item2, t.Item3, t.Item4, choices, t.op, child, t.op == "insert" ? value : null, t.op == "insert" ? text : null,
                t.op == "move" && before >= 0 ? Keys[before] : null)));

    private static readonly Gen<WholeItem> WholeItem = Gen.Select(Key, Text, Text, (key, label, name) => new WholeItem(key, label, name));

    private static readonly Gen<MatchedCommand> WholeCommand =
        Gen.Select(Actor, Layer, Locale, WholeItem.Array[0, 3], (actor, changeset, locale, items) => (MatchedCommand)new SetWhole(actor, changeset, locale, [.. items]));

    public static readonly Gen<MatchedCommand> Command = Gen.Frequency(
        (4, PathCommand),
        (3, InsertCommand),
        (2, RemoveCommand),
        (2, MoveCommand),
        (2, Nested(choices: false)),
        (1, Nested(choices: true)),
        (2, WholeCommand));

    public static readonly Gen<MatchedCommand[]> Program = Command.Array[1, 10];
}
