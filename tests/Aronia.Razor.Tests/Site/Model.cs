using Aronia.Assets;
using Aronia.Razor;
using Aronia.Razor.Tests.Site;

// What the site leaves out on purpose: the other tests cover a page type without a template (Orphan), and Aside is
// rendered by no view.
[assembly: WithoutView(typeof(Orphan), typeof(Aside))]

namespace Aronia.Razor.Tests.Site;

[ImagePreset("card", Width = 640, Height = 360)]
public sealed partial class SiteModel : IContentModel;

/// <summary>Two locales with a prefix: "/en" and "/nb".</summary>
[Site("main", "en", "nb")]
public sealed partial class MainSite : ISite;

/// <summary>Each locale on a host of its own; nb serves en's content where it has none.</summary>
[Site("hosts", "en", "nb", UrlStrategy = UrlStrategy.HostPerLocale, FallbackRouting = FallbackRouting.Canonical)]
public sealed partial class HostsSite : ISite;

[Entry("person")]
public sealed partial record Person : IEntry
{
    [Title]
    public required string Name { get; init; }

    public Ref<Person>? Editor { get; init; }

    /// <summary>One of its members has the key of another field.</summary>
    [Filterable]
    public CoverKind? Cover { get; init; }

    public string? Image { get; init; }
}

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

[Page("home"), Localized]
public sealed partial record Home : IPage<Home>
{
    [Title]
    public required string Heading { get; init; }

    public Components<ISection> Sections { get; init; } = [];
}

[Page("story"), Localized]
public sealed partial record Story : IPage<Story>
{
    [Title]
    public required string Heading { get; init; }

    [Searchable, Filterable, Sortable, Display(Placeholder = "What the story is about")]
    public string? Intro { get; init; }

    [Invariant, Filterable, Sortable]
    public int Rank { get; init; }

    [Display(Placeholder = "Write the story")]
    public RichText<ISection> Body { get; init; } = RichText<ISection>.Empty;

    [Invariant]
    public Ref<Person>? Author { get; init; }

    [Invariant, Display(Placeholder = "Add a picture")]
    public Asset<Image>? Hero { get; init; }

    public Link? More { get; init; }

    public Component<Fact>? Fact { get; init; }

    /// <summary>A shared banner, or one of its own.</summary>
    public Component<Banner>? Feature { get; init; }

    public Seo Seo { get; init; } = new();

    /// <summary>For signed-in visitors, from a heading everyone gets.</summary>
    [Computed, Visibility(Visibility.SignedIn)]
    public partial string? InsideLine { get; }

    private string ComputeInsideLine() => $"Inside: {Heading}";
}

/// <summary>A page type that the site's template for every page renders.</summary>
[Page("plain"), Localized]
public sealed partial record Plain : IPage<Plain>, IPlain
{
    [Title]
    public required string Heading { get; init; }
}

[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title]
    public required string Heading { get; init; }

    public Components<ISection> Sections { get; init; } = [];
}

[Component("hero")]
public sealed partial record Hero : ISection
{
    [Title]
    public required string Headline { get; init; }
}

[Entry("siteSettings"), Singleton]
public sealed partial record SiteSettings : IEntry
{
    [Title]
    public required string Title { get; init; }
}

/// <summary>An interface with a template, for the types that have none of their own.</summary>
public interface IPlain : IPage
{
    string Heading { get; }
}

/// <summary>A page type nothing renders.</summary>
[Page("orphan"), Localized]
public sealed partial record Orphan : IPage<Orphan>
{
    [Title]
    public required string Heading { get; init; }
}

public interface ISection : IComponent;

[Component("banner", Standalone = true)]
public sealed partial record Banner : ISection
{
    /// <summary>Per locale as a shared entry, so a page in another locale can show its fallback.</summary>
    [Title, Localized, Display(Placeholder = "Say it in the banner")]
    public string? Text { get; init; }
}

[Component("quote")]
public sealed partial record Quote : ISection
{
    [Display(Placeholder = "A quotation")]
    public string? Text { get; init; }

    public Ref<Person>? By { get; init; }
}

/// <summary>A component that holds components.</summary>
[Component("columns")]
public sealed partial record Columns : ISection
{
    public Components<ISection> Items { get; init; } = [];
}

[Component("fact")]
public sealed partial record Fact : ISection
{
    public string? Text { get; init; }
}

[Component("aside")]
public sealed partial record Aside : ISection
{
    public string? Text { get; init; }
}
