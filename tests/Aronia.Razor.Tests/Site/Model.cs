using Aronia.Assets;
using Aronia.Forms;
using Aronia.Razor;
using Aronia.Razor.Tests.Site;

// What the site leaves out on purpose: the other tests cover a page type without a template (Orphan), and the analyzer
// doesn't warn about Aside because its missing view is tested in PackageViewTests.
[assembly: WithoutView(typeof(Orphan))]

namespace Aronia.Razor.Tests.Site;

[ContentModel(Include = typeof(IFormInput))]
[ImagePreset("card", Width = 640, Height = 360)]
public sealed partial class SiteModel : IContentModel;

/// <summary>A site's own form input, with a view of its own in the test site.</summary>
[Component("siteCodeInput")]
public sealed record SiteCodeInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) =>
        Required && answer.IsEmpty ? context.Messages.Required : null;
}

/// <summary>A site's own input whose view throws when it has an answer, to test secret answers not reaching logs.</summary>
[Component("throwingInput")]
public sealed record ThrowingInput : IFormInput
{
    public required string Label { get; init; }
}

/// <summary>A page that shows an editor's form.</summary>
[Page("formPage"), Localized]
public sealed partial record FormPage : IPage<FormPage>
{
    [Title]
    public required string Heading { get; init; }

    [RequiresTargetLanguage]
    public Ref<FormEntry>? Form { get; init; }

    public bool TwoForms { get; init; }

    public bool CustomForm { get; init; }

    public bool WrapperForm { get; init; }
}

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

    Asset<Video>? Clip { get; }
}

/// <summary>A page type nothing renders.</summary>
[Page("orphan"), Localized]
public sealed partial record Orphan : IPage<Orphan>
{
    [Title]
    public required string Heading { get; init; }
}

public interface ISection : IComponent;

/// <summary>A component that adds a node to the page's structured data from its view.</summary>
[Component("badge")]
public sealed partial record Badge : ISection
{
    public string? Label { get; init; }

    public string? Anchor { get; init; }
}

/// <summary>A component that holds components, renders them when expanded, and adds its own node before theirs.</summary>
[Component("stack")]
public sealed partial record Stack : ISection
{
    public Components<ISection> Items { get; init; } = [];

    public bool Expanded { get; init; } = true;
}

/// <summary>A component whose view renders another component view directly, without ComponentList or ComponentItem.</summary>
[Component("direct")]
public sealed partial record Direct : ISection
{
    public string? Label { get; init; }
}

[Component("banner", Standalone = true)]
public sealed partial record Banner : ISection
{
    /// <summary>Per locale as a shared entry, so a page in another locale can show its fallback.</summary>
    [Title, Localized, Display(Placeholder = "Say it in the banner")]
    public string? Text { get; init; }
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

#pragma warning disable ARN0034
[Component("aside")]
public sealed partial record Aside : ISection
{
    public string? Text { get; init; }
}
#pragma warning restore ARN0034
