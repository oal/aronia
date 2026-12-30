using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>
/// Random programs of the matched-list operations added in part 3: field writes (by the first writer or a second one
/// with an older base), discarding one or every language, restoring the published version, and resolving conflict
/// markers, in the shared drafts and a changeset, over two languages.
/// </summary>
internal static class MatchedListOperationPrograms
{
    private static readonly Gen<string> Key = Gen.Int[0, MatchedListOperationModel.Keys.Length - 1].Select(i => MatchedListOperationModel.Keys[i]);
    private static readonly Gen<string?> Text = Gen.Int[0, MatchedListOperationModel.Texts.Length - 1].Select(i => MatchedListOperationModel.Texts[i]);
    private static readonly Gen<int> Locale = Gen.Int[0, 2];
    private static readonly Gen<OpItem> Item = Gen.Select(Key, Text, Text, (key, label, name) => new OpItem(key, label, name));
    private static readonly Gen<string> ExtraKey = Gen.Int[0, MatchedListOperationModel.ExtraKeys.Length - 1].Select(i => MatchedListOperationModel.ExtraKeys[i]);
    private static readonly Gen<string?> Code = Gen.Int[0, MatchedListOperationModel.Codes.Length - 1].Select(i => MatchedListOperationModel.Codes[i]);

    private static Gen<OpCommand> Command()
    {
        var actor = Gen.Frequency((6, Gen.Const(0)), (4, Gen.Const(1)));
        var changeset = Gen.Bool;
        return actor.SelectMany(a => changeset.SelectMany(cs => Locale.SelectMany(locale =>
            Gen.Frequency(
                (4, Write(a, cs, locale)),
                (2, Gen.Const<OpCommand>((OpCommand)new OpDiscard(a, cs, null))),
                (2, Gen.Select(Locale, l => (OpCommand)new OpDiscard(a, cs, l))),
                (2, Gen.Const<OpCommand>(new OpRestore(a, cs, locale))),
                (1, Gen.Const<OpCommand>(new OpResolve(a, cs, locale, "mine", null))),
                (1, Gen.Const<OpCommand>(new OpResolve(a, cs, locale, "theirs", null))),
                (2, Gen.Select(Item.Array[0, 2], items => (OpCommand)new OpResolve(a, cs, locale, "value", items))),
                (2, Gen.Select(Key, Gen.Frequency((1, Gen.Const((string?)null)), (4, ExtraKey)), Text, Code,
                    (key, extraKey, note, code) => (OpCommand)new OpSetExtra(a, cs, locale, 0, key, extraKey, note, code))),
                (1, Gen.Select(Key, Key, ExtraKey, Text, Code,
                    (from, to, extraKey, note, code) => (OpCommand)new OpMoveExtra(a, cs, locale, 0, from, to, extraKey, note, code))),
                (2, Gen.Select(Locale, l => (OpCommand)new OpPublish(0, l))),
                (2, Gen.Select(Locale, l => (OpCommand)new OpUnpublish(0, l))),
                (1, Gen.Select(Locale, l => (OpCommand)new OpEndLanguage(0, l))),
                (2, Gen.Select(Locale, l => (OpCommand)new OpForkIntoChangeset(0, l)))))));
    }

    private static Gen<OpCommand> Write(int actor, bool changeset, int locale)
    {
        var ago = actor == 1 && !changeset ? Gen.Int[0, 3] : Gen.Const(0);
        return ago.SelectMany(baseAgo => Gen.Frequency(
            (3, Gen.Select(Key, Text, (key, text) => (OpCommand)new OpWrite(actor, changeset, locale, baseAgo, OpWriteKind.Label, key, text, null, null))),
            (2, Gen.Select(Key, Text, (key, text) => (OpCommand)new OpWrite(actor, changeset, locale, baseAgo, OpWriteKind.Name, key, text, null, null))),
            (2, Gen.Select(Key, Text, Text, (key, label, name) => (OpCommand)new OpWrite(actor, changeset, locale, baseAgo, OpWriteKind.Insert, key, label, name, null))),
            (2, Gen.Select(Key, key => (OpCommand)new OpWrite(actor, changeset, locale, baseAgo, OpWriteKind.Remove, key, null, null, null))),
            (2, Gen.Select(Key, Gen.Int[0, MatchedListOperationModel.Keys.Length].Select(i => i == 0 ? null : MatchedListOperationModel.Keys[i - 1]), (key, before) =>
                (OpCommand)new OpWrite(actor, changeset, locale, baseAgo, OpWriteKind.Move, key, null, before, null))),
            (2, Gen.Select(Item.Array[0, 2], items => (OpCommand)new OpWrite(actor, changeset, locale, baseAgo, OpWriteKind.Whole, null, null, null, items)))));
    }

    public static Gen<OpCommand[]> Program() => Command().Array[1, 10];

    /// <summary>One program that reaches every operation kind and refusal on purpose.</summary>
    public static OpCommand[] Coverage() =>
    [
        new OpWrite(0, false, 0, 0, OpWriteKind.Insert, "b", "B en", "inv-b", null),
        new OpResolve(0, false, 0, "value", [new OpItem("a", "R en", "inv-a"), new OpItem("b", "B en", "inv-b")]),
        new OpDiscard(0, false, 1),
        new OpRestore(0, true, 0),
        new OpRestore(0, false, 1),
        new OpWrite(0, false, 1, 0, OpWriteKind.Remove, "a", null, null, null),
        new OpDiscard(0, true, null),
        new OpResolve(0, false, 0, "mine", null),
        new OpWrite(0, false, 0, 0, OpWriteKind.Whole, null, null, null, [new OpItem("a", "X", "n"), new OpItem("a", "Y", "n")]),
        new OpWrite(0, false, 0, 0, OpWriteKind.Remove, "a", null, null, null),
        new OpWrite(0, false, 0, 0, OpWriteKind.Name, "b", "inv-b2", null, null),
        new OpResolve(0, false, 1, "theirs", null),
        new OpWrite(0, false, 1, 0, OpWriteKind.Move, "b", null, "b", null),
        new OpWrite(0, true, 0, 0, OpWriteKind.Label, "a", "Changeset en", null, null),
        new OpSetExtra(0, false, 0, 0, "b", "x2", "Note b", "CodeB"),
        new OpMoveExtra(0, false, 1, 0, "b", "a", "x2", "Moved", "CodeB"),
        new OpSetExtra(0, false, 2, 0, "a", null, null, null),
        new OpWrite(0, false, 1, 0, OpWriteKind.Insert, "c", "C nb", "inv-c", null),
        new OpMoveExtra(0, true, 2, 0, "a", "c", "x2", "Changeset move", "CodeB"),
        new OpDiscard(0, true, 0),
        new OpDiscard(0, true, null),
        new OpUnpublish(0, MatchedListOperationModel.Nb),
        new OpWrite(0, true, MatchedListOperationModel.En, 0, OpWriteKind.Insert, "c", "C en", "inv-c", null),
        new OpForkIntoChangeset(0, MatchedListOperationModel.Nb),
        new OpPublish(0, MatchedListOperationModel.En),
        new OpEndLanguage(0, MatchedListOperationModel.De),
        new OpPublish(0, MatchedListOperationModel.De),
    ];
}
