using Aronia;

namespace Aronia.IntegrationTests.Reading;

/// <summary>Base fields for an entry type that overrides and redeclares them (issue #859).</summary>
public abstract record InheritedFieldsBase
{
    public virtual bool On { get; init; } = false;
    public virtual bool Auto { get; init; } = true;
    public virtual string Note { get; init; } = "base";
    public virtual string NewNote { get; init; } = "base";
    [Visibility(Visibility.SignedIn), PersonalData]
    public virtual string? Contact { get; init; }

    [Computed]
    public virtual int NoteLength => Note.Length;
}

[Entry("inheritedFields")]
public sealed partial record InheritedFields : InheritedFieldsBase, IEntry
{
    [Title]
    public required string Name { get; init; }

    public override bool On { get; init; } = true;

    // An auto-property override has its own backing field, so a new instance holds false, not the base's initializer.
    public override bool Auto { get; init; }

    public override string Note { get; init; } = "overridden";
    public new string NewNote { get; init; } = "own";
    public override string? Contact { get; init; }
    public override int NoteLength => Note.Length + 1;
}
