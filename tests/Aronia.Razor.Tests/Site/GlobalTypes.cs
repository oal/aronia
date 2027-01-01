using Aronia;
using Aronia.Assets;
using Aronia.Razor.Tests.Site;

// Types of the site in the global namespace (a file without a namespace).
public enum CoverKind
{
    Image,
    Video,
}

public sealed record Seo
{
    public string? Description { get; init; }

    public bool Hidden { get; init; }
}

/// <summary>A page type that the site's template for every page renders.</summary>
[Page("plain"), Localized]
public sealed partial record Plain : IPage<Plain>, IPlain
{
    [Title]
    public required string Heading { get; init; }

    public Asset<Video>? Clip { get; init; }

    public Components<ISection> Sections { get; init; } = [];

    public Component<Badge>? Feature { get; init; }
}

[Component("quote")]
public sealed partial record Quote : ISection
{
    [Display(Placeholder = "A quotation")]
    public string? Text { get; init; }

    public Ref<Person>? By { get; init; }
}
