using Aronia;
using Aronia.IntegrationTests.Reading;

// Types of the model in the global namespace (a file without a namespace).
public enum EssayKind
{
    Story,
    Guide,
    FAQ,

    [EnumKey("csharp")]
    CSharp,
}

public sealed record Credits
{
    public Ref<Company>? Publisher { get; init; }
}

/// <summary>A page type with a field the other doesn't have.</summary>
[Page("gallery"), Localized]
public sealed partial record Gallery : IPage<Gallery>, IHeaded
{
    [Title]
    public required string Heading { get; init; }

    [Invariant]
    public Ref<Person>? Curator { get; init; }

    /// <summary>Text here, a component on <c>label</c> (ShelfTypes): one key, two kinds.</summary>
    public string? Lead { get; init; }
}
