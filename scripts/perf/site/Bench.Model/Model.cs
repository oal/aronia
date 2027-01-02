using Aronia;

namespace Bench.Model;

/// <summary>The benchmark site's content model. The source generator implements it.</summary>
[ImagePreset("card", Width = 640, Height = 360)]
public sealed partial class BenchModel : IContentModel;

/// <summary>The site: English, the default locale without a prefix, and Norwegian under "/nb".</summary>
[Site("main", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault)]
public sealed partial class MainSite : ISite;

/// <summary>An article, mounted under the listing page the settings point to.</summary>
[Page("article"), Localized, Display("Article")]
public sealed partial record Article : IPage<Article>
{
    public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>()
        .MountedAt<SiteSettings>(s => s.Listing)
        .Slug();

    [Title, MaxLength(120), Display("Heading")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Searchable(SearchWeight.C), Display("Summary")]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.D), Display("Body")]
    public RichText<Quote> Body { get; init; } = RichText<Quote>.Empty;

    [Invariant, Filterable, Sortable, Display("Published on")]
    public required DateOnly PublishedOn { get; init; }

    [Invariant, Filterable, MaxItems(5), Display("Tags")]
    public Refs<Tag> Tags { get; init; } = [];

    [Invariant, Display("Author")]
    public Ref<Author>? Author { get; init; }

    [Invariant, MaxItems(3), Display("Related")]
    public Refs<Article> Related { get; init; } = [];

    [Invariant, Display("Hero image")]
    public Asset<Aronia.Assets.Image>? Hero { get; init; }

    [Display("Sections")]
    public Components<ISection> Sections { get; init; } = [];
}

/// <summary>A page in the site's tree: the front page at "/", and pages under it.</summary>
[Page("landing"), Localized, Display("Landing page")]
public sealed partial record Landing : IPage<Landing>
{
    [Title, MaxLength(120), Display("Heading")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Searchable(SearchWeight.C), Display("Summary")]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.D), Display("Body")]
    public RichText Body { get; init; } = RichText.Empty;
}

/// <summary>The page articles are mounted under: its template pages through them.</summary>
[Page("listing"), Localized, Display("Listing")]
public sealed partial record Listing : IPage<Listing>
{
    [Title, MaxLength(120), Display("Heading")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Display("Intro")]
    public string? Intro { get; init; }
}

/// <summary>The site's settings: one per site.</summary>
[Entry("settings"), Singleton, Display("Settings")]
public sealed partial record SiteSettings : IEntry
{
    [Display("Listing")]
    public required Ref<Listing> Listing { get; init; }
}

/// <summary>Who wrote an article.</summary>
[Entry("author"), Display("Author")]
public sealed partial record Author : IEntry
{
    [Title, Display("Name")]
    public required string Name { get; init; }

    [Localized, MaxLength(500), Display("Bio")]
    public string? Bio { get; init; }
}

/// <summary>A tag, with a label per locale.</summary>
[Entry("tag"), Localized, Display("Tag")]
public sealed partial record Tag : IEntry
{
    [Title, Display("Label")]
    public required string Label { get; init; }
}

/// <summary>The components an article's sections may hold.</summary>
public interface ISection : IComponent;

/// <summary>A banner with a headline, text and a link.</summary>
[Component("banner"), Display("Banner")]
public sealed partial record Banner : ISection
{
    [Title, Display("Headline")]
    public required string Headline { get; init; }

    [MultiLine, Display("Text")]
    public string? Text { get; init; }

    [Display("Link")]
    public Link? Link { get; init; }
}

/// <summary>A quotation, in an article's sections or its text.</summary>
[Component("quote"), Display("Quote")]
public sealed partial record Quote : ISection
{
    [MultiLine, Display("Quotation")]
    public required string Text { get; init; }

    [Display("Attribution")]
    public string? Attribution { get; init; }
}
