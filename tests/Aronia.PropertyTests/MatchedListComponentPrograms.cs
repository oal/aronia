using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>Random programs over the matched-list operations components.extract and components.inline, writes by two
/// writers, two languages and both layers.</summary>
internal static class MatchedListComponentPrograms
{
    private static readonly Gen<string> Key = Gen.Int[0, MatchedListComponentModel.Keys.Length - 1].Select(i => MatchedListComponentModel.Keys[i]);
    private static readonly Gen<string> InsertKey = Gen.Int[1, MatchedListComponentModel.Keys.Length - 1].Select(i => MatchedListComponentModel.Keys[i]);
    private static readonly Gen<string?> Text = Gen.Int[0, MatchedListComponentModel.Texts.Length - 1].Select(i => MatchedListComponentModel.Texts[i]);
    private static readonly Gen<int> Locale = Gen.Int[0, 2];
    private static readonly Gen<string> ExtraKey = Gen.Int[0, MatchedListComponentModel.ExtraKeys.Length - 1].Select(i => MatchedListComponentModel.ExtraKeys[i]);
    private static readonly Gen<string?> Code = Gen.Int[0, MatchedListComponentModel.Codes.Length - 1].Select(i => MatchedListComponentModel.Codes[i]);

    private static Gen<ComponentCommand> Command()
    {
        var actor = Gen.Frequency((6, Gen.Const(0)), (4, Gen.Const(1)));
        var changeset = Gen.Bool;
        return actor.SelectMany(a => changeset.SelectMany(cs => Locale.SelectMany(locale =>
            Gen.Frequency(
                (4, Write(a, cs, locale)),
                (3, Gen.Const<ComponentCommand>(new ComponentToggle(a, cs, locale, true))),
                (3, Gen.Const<ComponentCommand>(new ComponentToggle(a, cs, locale, false))),
                (2, Gen.Select(Key, Gen.Frequency((1, Gen.Const((string?)null)), (4, ExtraKey)), Text, Code,
                    (key, extraKey, note, code) => (ComponentCommand)new ComponentSetExtra(a, cs, locale, 0, key, extraKey, note, code))),
                (1, Gen.Select(Key, Key, ExtraKey, Text, Code,
                    (from, to, extraKey, note, code) => (ComponentCommand)new ComponentMoveExtra(a, cs, locale, 0, from, to, extraKey, note, code)))))));
    }

    private static Gen<ComponentCommand> Write(int actor, bool changeset, int locale)
    {
        var ago = actor == 1 && !changeset ? Gen.Int[0, 3] : Gen.Const(0);
        return ago.SelectMany(baseAgo => Gen.Frequency(
            (3, Gen.Select(Key, Text, (key, text) => (ComponentCommand)new ComponentWrite(actor, changeset, locale, baseAgo, OpWriteKind.Label, key, text, null))),
            (2, Gen.Select(Key, Text, (key, text) => (ComponentCommand)new ComponentWrite(actor, changeset, locale, baseAgo, OpWriteKind.Name, key, text, null))),
            (2, Gen.Select(InsertKey, Text, Text, (key, label, name) => (ComponentCommand)new ComponentWrite(actor, changeset, locale, baseAgo, OpWriteKind.Insert, key, label, name))),
            (2, Gen.Select(Key, key => (ComponentCommand)new ComponentWrite(actor, changeset, locale, baseAgo, OpWriteKind.Remove, key, null, null))),
            (2, Gen.Select(Key, Gen.Int[0, MatchedListComponentModel.Keys.Length].Select(i => i == 0 ? null : MatchedListComponentModel.Keys[i - 1]),
                (key, before) => (ComponentCommand)new ComponentWrite(actor, changeset, locale, baseAgo, OpWriteKind.Move, key, null, before)))));
    }

    public static Gen<ComponentCommand[]> Program() => Command().Array[1, 10];

    /// <summary>
    /// The regression programs the model missed: another changeset unpublishes a language, a language is
    /// unpublished between the changeset write and its publish, and a language was never published.
    /// </summary>
    public static (ComponentSetup Setup, ComponentCommand[] Program)[] Regressions() =>
    [
        (ComponentSetup.AllPublished,
        [
            new ComponentOtherUnpublish(0, MatchedListComponentModel.Nb),
            new ComponentToggle(0, true, MatchedListComponentModel.En, true),
        ]),
        (ComponentSetup.AllPublished,
        [
            new ComponentToggle(0, true, MatchedListComponentModel.Nb, true),
            new ComponentUnpublish(0, MatchedListComponentModel.En),
            new ComponentPublish(0),
        ]),
        (ComponentSetup.NbNeverPublished,
        [
            new ComponentToggle(0, false, MatchedListComponentModel.Nb, true),
            new ComponentToggle(0, true, MatchedListComponentModel.Nb, false),
        ]),
    ];

    public static ComponentCommand[] Coverage() =>
    [
        new ComponentToggle(0, false, 0, true),
        new ComponentToggle(0, true, 0, true),
        new ComponentWrite(0, false, 0, 0, OpWriteKind.Label, "a", "A en changed", null),
        new ComponentToggle(1, false, 1, false),
        new ComponentToggle(0, false, 1, false),
        new ComponentWrite(1, false, 1, 0, OpWriteKind.Remove, "a", null, null),
        new ComponentToggle(0, false, 0, true),
        new ComponentWrite(0, false, 0, 0, OpWriteKind.Insert, "b", "B en", "inv-b"),
        new ComponentWrite(1, false, 1, 1, OpWriteKind.Name, "b", "inv-b2", null),
        new ComponentWrite(0, false, 1, 0, OpWriteKind.Move, "b", null, null),
        new ComponentWrite(0, false, 0, 0, OpWriteKind.Label, "missing", "x", null),
        new ComponentWrite(0, true, 0, 0, OpWriteKind.Insert, "b", "B cs", "inv-b"),
        new ComponentToggle(0, true, 0, false),
        new ComponentWrite(0, true, 0, 0, OpWriteKind.Insert, "b", "B cs", "inv-b"),
        new ComponentWrite(0, true, 0, 0, OpWriteKind.Label, "a", "A cs", null),
        new ComponentSetExtra(0, false, 2, 0, "b", "x2", "Note b de", "CodeB"),
        new ComponentMoveExtra(0, false, 0, 0, "b", "a", "x2", "Moved", "CodeB"),
        new ComponentSetExtra(0, false, 1, 0, "a", null, null, null),
        new ComponentToggle(0, false, 2, true),
        new ComponentToggle(1, false, 2, false),
    ];
}
