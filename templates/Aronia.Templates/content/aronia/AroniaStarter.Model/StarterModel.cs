using Aronia;

namespace AroniaStarter.Model;

/// <summary>The content model of this assembly. The source generator implements it and writes aronia.schema.json.</summary>
public sealed partial class StarterModel : IContentModel;

/// <summary>The site. Add locales here (<c>[Site("main", "en", "nb")]</c>) and routes follow.</summary>
[Site("main", "en")]
public sealed partial class MainSite : ISite;

/// <summary>A page in the site's tree: the front page at "/", and pages under it.</summary>
[Page("page"), Localized]
public sealed partial record Page : IPage<Page>
{
    [Title, MaxLength(120), Display(Placeholder = "Give it a heading")]
    public required string Heading { get; init; }

    [MaxLength(300), Display(Placeholder = "Say what it's about in a sentence or two")]
    public string? Summary { get; init; }

    [Display(Placeholder = "Start writing, or type / for headings, lists and quotes")]
    public RichText Body { get; init; } = RichText.Empty;
}
