using System.Text.Json;
using Aronia;

// Visibility groups (M20): members-only content and a staff group.
[assembly: VisibilityGroup("members", Label = "Members", Description = "Signed-in members", RenamedFrom = ["subscribers"])]
[assembly: VisibilityGroup("staff", Label = "Staff")]

namespace Aronia.TestModel;

/// <summary>The test model, with two image presets.</summary>
[ImagePreset("card", Width = 640, Height = 360), ImagePreset("wide", Width = 1600, Fit = ImageFit.Inside, Formats = [ImageFormat.Webp, ImageFormat.Jpeg, ImageFormat.Avif])]
public sealed partial class TestModel : IContentModel;

/// <summary>One locale, no prefix: the root page is at "/".</summary>
[Site("main", "en")]
public sealed partial class MainSite : ISite;

/// <summary>Two locales with a prefix: the root page is at "/en" and "/nb".</summary>
[Site("docs", "en", "nb")]
public sealed partial class DocsSite : ISite;

/// <summary>Redirects pages in a locale where they aren't live to the fallback locale's URL.</summary>
[Site("redirecting", "en", "nb", FallbackRouting = FallbackRouting.Redirect)]
public sealed partial class RedirectingSite : ISite;

/// <summary>Serves the fallback locale's content at a locale's path, with a canonical link; field fallback is on.</summary>
[Site("canonical", "en", "nb", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault, FallbackRouting = FallbackRouting.Canonical, FieldFallback = true)]
public sealed partial class CanonicalSite : ISite;

/// <summary>
/// Each locale on its own host, no locale in its paths: the root page is at "/" in both, and a page live only in en is
/// served at its en path on nb's host, with a canonical link to en's.
/// </summary>
[Site("hosts", "en", "nb", UrlStrategy = UrlStrategy.HostPerLocale, FallbackRouting = FallbackRouting.Canonical)]
public sealed partial class HostsSite : ISite;

/// <summary>A site's settings: where stories are mounted.</summary>
[Entry("settings"), Singleton]
public sealed partial record Settings : IEntry
{
    public Ref<LandingPage>? NewsPage { get; init; }
}

/// <summary>A keyed singleton with another required field, to check the warnings a plan leaves on it.</summary>
[Entry("panel"), Singleton(Key = "key")]
public sealed partial record Panel : IEntry
{
    [Title, Pattern("^[a-z][a-z0-9-]*$")]
    public required string Key { get; init; }

    public required string Heading { get; init; }
}

/// <summary>A collection mounted under the page the site settings point to, by year.</summary>
[Page("story"), Localized]
public sealed partial record Story : IPage<Story>
{
    public static RoutePattern<Story> Route { get; } = RoutePattern.For<Story>()
        .MountedAt<Settings>(s => s.NewsPage)
        .Segment(s => s.PublishedOn, "yyyy")
        .Slug();

    [Title]
    public required string Heading { get; init; }

    [Invariant]
    public required DateOnly PublishedOn { get; init; }
}

/// <summary>A category whose slug prefixes product routes.</summary>
[Entry("category"), Localized]
public sealed partial record Category : IEntry
{
    [Title]
    public required string Name { get; init; }

    public required Slug Slug { get; init; }

    /// <summary>An unsortable text field with a system sort key's name: sorting by <c>title</c> uses the entry's title.</summary>
    public string? Title { get; init; }

    /// <summary>An unfilterable text field with a system filter key's name.</summary>
    public string? Parent { get; init; }
}

/// <summary>A collection with a segment taken from a referenced entry: /products/{category.slug}/{slug}.</summary>
[Page("product")]
public sealed partial record Product : IPage<Product>
{
    public static RoutePattern<Product> Route { get; } = RoutePattern.For<Product>()
        .Literal("products")
        .Segment(p => p.Category, c => c.Slug)
        .Slug();

    [Title]
    public required string Name { get; init; }

    public required Ref<Category> Category { get; init; }
}

/// <summary>A page with a field of every kind.</summary>
[Page("landingPage")]
public sealed partial record LandingPage : IPage<LandingPage>
{
    /// <summary>Renamed from <c>title</c>: stored values under it read as the heading, and it is served as a deprecated alias.</summary>
    [Title, MaxLength(80), RenamedFrom("title")]
    public required string Heading { get; init; }

    [MaxLength(200), Filterable, Sortable]
    public string? Summary { get; init; }

    public string Tagline { get; init; } = "Welcome";

    [Searchable(SearchWeight.C)]
    public RichText Body { get; init; } = RichText.Empty;

    [Range(0, 600), Filterable, Sortable]
    public int ReadingMinutes { get; init; }

    public long Views { get; init; }

    public double? Rating { get; init; }

    [Filterable]
    public bool Featured { get; init; }

    public required DateOnly PublishedOn { get; init; }

    public TimeOnly? OpensAt { get; init; }

    [Filterable, Sortable]
    public DateTimeOffset? EventStart { get; init; }

    [Range(0, 1000), Filterable]
    public decimal Price { get; init; }

    [Filterable, Sortable]
    public PageStatus Status { get; init; } = PageStatus.Draft;

    [MaxItems(5), MaxLength(20), Filterable]
    public IReadOnlyList<string> Keywords { get; init; } = [];

    [Range(0, 10), Filterable]
    public IReadOnlyList<int> Scores { get; init; } = [];

    public IReadOnlyList<PageStatus> History { get; init; } = [];

    [Filterable]
    public Slug? Alias { get; init; }

    public GeoPoint? Location { get; init; }

    /// <summary>An escape hatch on purpose (the project silences ARN0023): the test model covers every kind.</summary>
    public JsonElement? Extra { get; init; }

    /// <summary>Rich text that embeds section components.</summary>
    public RichText<ISection> Content { get; init; } = RichText<ISection>.Empty;

    [AllowComponents<Promo, BigPromo>]
    public Components<Promo> Promos { get; init; } = [];

    /// <summary>Rich text that allows paragraphs, bold, italic and links only.</summary>
    [RichText(Allow = RichTextFeatures.Basic)]
    public RichText Teaser { get; init; } = RichText.Empty;

    /// <summary>A list of plain objects: each item gets a key.</summary>
    [MaxItems(5)]
    public IReadOnlyList<LinkItem> Links { get; init; } = [];

    [Computed]
    public int Words => Body.WordCount() + Content.WordCount();

    [Computed]
    public string HeadingUpper => Heading.ToUpperInvariant();
}

/// <summary>A labelled link, in a list of plain objects.</summary>
public sealed record LinkItem
{
    [MaxLength(40), Searchable(SearchWeight.B)]
    public required string Label { get; init; }

    public Link? Target { get; init; }

    /// <summary>Retired inside a list of plain objects: still served, read-only, until it is pruned.</summary>
    [Retired]
    public string? Note { get; init; }
}

/// <summary>An enum field's members; keys are their camelCase names.</summary>
public enum PageStatus
{
    Draft,
    InReview,
    [RenamedFrom("live")]
    Published,
}

/// <summary>A component type another derives from: <c>Components&lt;Promo&gt;</c> allows both.</summary>
[Component("promo")]
public partial record Promo : IComponent
{
    [Searchable(SearchWeight.C)]
    public string? Text { get; init; }
}

[Component("bigPromo")]
public sealed partial record BigPromo : Promo
{
    public bool Wide { get; init; }
}

/// <summary>A page that takes only landing pages as tree children.</summary>
[Page("folderPage"), ChildTypes<LandingPage>]
public sealed partial record FolderPage : IPage<FolderPage>
{
    [Title]
    public required string Heading { get; init; }
}

/// <summary>A leaf page that lives under a landing page, in the main site only.</summary>
[Page("legalPage"), LeafPage, ParentTypes<LandingPage>, AllowedIn<MainSite>]
public sealed partial record LegalPage : IPage<LegalPage>
{
    [Title]
    public required string Heading { get; init; }
}

/// <summary>The components a Starter's blocks and rich text may hold.</summary>
public interface IStarterBlock : IComponent;

/// <summary>One component in Starter's starting list and rich text.</summary>
[Component("starterBanner")]
public sealed partial record StarterBanner : IStarterBlock
{
    [Title]
    public required string Headline { get; init; }

    public RichText<StarterNotice> Answer { get; init; } = RichText<StarterNotice>.Empty;
}

/// <summary>Allowed in Starter's fields but not used by its starting content, with a restricted field.</summary>
[Component("starterNotice")]
public sealed partial record StarterNotice : IStarterBlock
{
    public required string Text { get; init; }

    [RequiresPermission<SeoPermission>]
    public string? Secret { get; init; }
}

/// <summary>A type with starting content (issue 242): plain values, a rich text document, a component list and a field with a permission.</summary>
[Entry("starter"), Localized]
public sealed partial record Starter : IEntry
{
    public static StartingContent<Starter> StartingContent { get; } = StartingContent.For<Starter>()
        .Set(s => s.Summary, "Starting summary")
        .Markdown(s => s.Body, """
            ## Before you start
            Fill in the details.

            :::starterBanner{#shared headline="Inline markdown banner"}
            :::
            """)
        .Set(s => s.Tagline, "Starting tagline")
        .Set(s => s.Blocks, [new StarterBanner { Headline = "Starting banner", Answer = StartingMarkdown.From("## Starting answer\nIt works.") }])
        .Set(s => s.Restricted, "Starting restricted");

    [Title]
    public required string Heading { get; init; }

    public string? Summary { get; init; }

    public RichText<IStarterBlock> Body { get; init; } = RichText<IStarterBlock>.Empty;

    [Invariant]
    public string? Tagline { get; init; }

    [Invariant]
    public Components<IStarterBlock> Blocks { get; init; } = [];

    [RequiresPermission<SeoPermission>]
    public string? Restricted { get; init; }
}

/// <summary>A shared, localized entry with an invariant component list (for the property suite).</summary>
[Entry("note"), Localized]
public sealed partial record Note : IEntry
{
    [Title]
    public required string Heading { get; init; }

    /// <summary>A localized sortable text field with no filter index, for sorting fields and their keys (#497).</summary>
    [Sortable]
    public string? Summary { get; init; }

    [Invariant]
    public string Tagline { get; init; } = "Welcome";

    [Invariant]
    public Components<ISection> Sections { get; init; } = [];

    /// <summary>Per locale; component keys are unique within a part, so a variant may reuse a key the invariant part has.</summary>
    public Components<ISection> Blocks { get; init; } = [];
}

/// <summary>A note-shaped entry with a required reference to another, for the property suite's end-time rules.</summary>
[Entry("linkedNote"), Localized]
public sealed partial record LinkedNote : IEntry
{
    [Title]
    public required string Heading { get; init; }

    public string? Summary { get; init; }

    [Invariant]
    public string Tagline { get; init; } = "Welcome";

    [Invariant]
    public Components<ISection> Sections { get; init; } = [];

    [Invariant, RequiresTargetLanguage]
    public required Ref<LinkedNote> Target { get; init; }
}

/// <summary>A shared, localized form whose inputs are a matched list (for matched lists' writes and the property suite).</summary>
[Entry("form"), Localized]
public sealed partial record Form : IEntry
{
    [Title]
    public required string Title { get; init; }

    public string? Summary { get; init; }

    [Matched]
    public Components<IFormItem> Inputs { get; init; } = [];

    /// <summary>The same component type in an ordinary list: its items are matched nowhere, and its invariant item field does nothing there.</summary>
    public Components<FormInput> Ordinary { get; init; } = [];
}

/// <summary>The component types a form's matched inputs allow (a key can change its type).</summary>
public interface IFormItem : IComponent;

/// <summary>One input of a form's matched list: a label per language, an invariant name, nested matched lists, a single component and invariant values.</summary>
[Component("formInput")]
public sealed partial record FormInput : IFormItem
{
    [Searchable(SearchWeight.B)]
    public required string Label { get; init; }

    [Invariant]
    public string? Name { get; init; }

    public Components<FormOption> Options { get; init; } = [];

    public IReadOnlyList<FormChoice> Choices { get; init; } = [];

    /// <summary>A single plain object inside the item: set or cleared in every language, with invariant values and defaults.</summary>
    public FormChoice? Detail { get; init; }

    public Component<FormExtra>? Extra { get; init; }

    /// <summary>A field that asks for a permission; carried items keep its values per language.</summary>
    [RequiresPermission<SeoPermission>]
    public string? Secret { get; init; }

    /// <summary>Retired inside the item: still served, read-only, until it is pruned.</summary>
    [Retired]
    public string? Legacy { get; init; }

    public Ref<Tag>? Tag { get; init; }

    [Invariant]
    public Ref<Tag>? FixedTag { get; init; }

    [Invariant]
    public IReadOnlyList<FormChoice> Fixed { get; init; } = [];

    /// <summary>An invariant matched list of components inside an item: moving an option into it makes its whole value invariant.</summary>
    [Invariant]
    public Components<FormOption> FixedOptions { get; init; } = [];

    /// <summary>A shared component inside an item: which entry it refers to is the same in every language.</summary>
    public Component<Hero>? Shared { get; init; }
}

/// <summary>One option in a nested matched list inside a form input or another option: it holds options and a component too.</summary>
[Component("formOption")]
public sealed partial record FormOption : IComponent
{
    [Invariant]
    public string? Value { get; init; }

    public string? Text { get; init; }

    public Components<FormOption> Options { get; init; } = [];

    /// <summary>The same component type in a single field: it moves between the list and this field by key.</summary>
    public Component<FormOption>? Child { get; init; }

    public Component<FormExtra>? Extra { get; init; }
}

/// <summary>One choice in a nested list of plain objects inside a form input, or an invariant value holding a list.</summary>
public sealed record FormChoice
{
    [Invariant]
    public string? Value { get; init; }

    public string? Text { get; init; }
}

/// <summary>A single component inside a form input: paired by type, with invariant fields.</summary>
[Component("formExtra")]
public sealed partial record FormExtra : IComponent
{
    public string? Note { get; init; }

    [Invariant]
    public string? Code { get; init; }
}

/// <summary>A note component a matched input under the same key can become: per-language text and an invariant code.</summary>
[Component("formNote")]
public sealed partial record FormNote : IFormItem
{
    [Searchable(SearchWeight.B)]
    public string? Text { get; init; }

    [Invariant]
    public string? Code { get; init; }
}


/// <summary>Editing SEO fields needs this permission.</summary>
public sealed class SeoPermission : IPermission;

/// <summary>An entry that isn't a page.</summary>
[Entry("author")]
public sealed partial record Author : IEntry
{
    [Title, Unique]
    public required string Name { get; init; }

    [Localized]
    public string? Bio { get; init; }

    public Asset<IImage>? Portrait { get; init; }

    /// <summary>A file the author shares: a built-in file asset (M20-C's members-only PDF).</summary>
    public Asset<Aronia.Assets.File>? Attachment { get; init; }

    /// <summary>Personal data: sync with --scrub replaces it.</summary>
    [PersonalData]
    public string? Email { get; init; }

    /// <summary>A computed value with personal data.</summary>
    [Computed, PersonalData]
    public string? EmailLine => Email is null ? null : $"Email: {Email}";

    /// <summary>Retired: still served, read-only, until it is pruned.</summary>
    [Retired]
    public string? Nickname { get; init; }

    /// <summary>A retired list of objects: still served, read-only, until it is pruned.</summary>
    [Retired]
    public IReadOnlyList<LinkItem> Links { get; init; } = [];

    /// <summary>Not shown in the admin (the API still reads and writes it); never carries stega marks.</summary>
    [Hidden]
    public string? InternalNote { get; init; }

    /// <summary>Text a front end compares with: <c>[Stega(false)]</c> keeps marks off it.</summary>
    [Stega(false)]
    public string? Handle { get; init; }
}

/// <summary>The component types a section list allows.</summary>
public interface ISection : IComponent;

/// <summary>
/// A localized page: its fields are per locale unless marked invariant. It has a required reference, reference lists,
/// an asset, components, a plain object and a link.
/// </summary>
[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [Searchable(SearchWeight.B)]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.C)]
    public RichText Body { get; init; } = RichText.Empty;

    [Invariant, Filterable, Sortable]
    public required DateOnly PublishedOn { get; init; }

    [Invariant, Filterable]
    public required Ref<Author> Author { get; init; }

    [Invariant, MaxItems(3), Filterable]
    public Refs<Tag> Tags { get; init; } = [];

    [Invariant]
    public Ref<IPage>? Related { get; init; }

    public Asset<Aronia.Assets.Image>? Hero { get; init; }

    public Components<ISection> Sections { get; init; } = [];

    [RequiresPermission<SeoPermission>]
    public SeoMeta Seo { get; init; } = new();

    /// <summary>A nullable plain object: null until set whole.</summary>
    public SeoMeta? Social { get; init; }

    /// <summary>One component, or none.</summary>
    public Component<Hero>? Feature { get; init; }

    public Link? CallToAction { get; init; }

    /// <summary>Members only (M20-B): left out for other readers, never indexed for search.</summary>
    [Visibility("members"), Searchable(SearchWeight.C), Filterable, Sortable]
    public string? MemberNote { get; init; }

    /// <summary>Members only, of a kind entries are counted by: a count by it, or filtered on it, is refused for other readers.</summary>
    [Visibility("members"), Filterable]
    public bool? MemberPick { get; init; }

    /// <summary>For authoring only (M20-B): no Query API reader gets it.</summary>
    [Visibility(Visibility.Nobody)]
    public string? EditorNote { get; init; }

    /// <summary>A members-only file (M20-D's check of a restricted asset in a field with a visibility).</summary>
    [Visibility("members")]
    public Asset<Aronia.Assets.File>? MemberFile { get; init; }

    /// <summary>A computed value with the rule of the field it reads.</summary>
    [Computed, Visibility("members")]
    public partial string? MemberNoteLine { get; }

    private string? ComputeMemberNoteLine() => MemberNote is null ? null : $"Note: {MemberNote}";

    /// <summary>A computed value for authoring only.</summary>
    [Computed, Visibility(Visibility.Nobody)]
    public partial string? EditorNoteLine { get; }

    private string? ComputeEditorNoteLine() => EditorNote is null ? null : $"Note: {EditorNote}";

    /// <summary>A computed value a webhook's reader gets with the permission only.</summary>
    [Computed, RequiresPermission<SeoPermission>]
    public string? SeoLine => Seo.Title is null ? null : $"SEO: {Seo.Title}";
}

/// <summary>A taxonomy term whose label is per locale, with a built-in parent term.</summary>
[Entry("tag"), Localized, RenamedFrom("label")]
public sealed partial record Tag : ITerm<Tag>
{
    [Title, Pattern("^[A-Za-zÆØÅæøå ]+$")]
    public required string Label { get; init; }
}

/// <summary>A component that can also be shared as an entry of its own.</summary>
[Component("hero", Standalone = true)]
public sealed partial record Hero : ISection
{
    /// <summary>Localized as a shared entry (one value per variant); embedded, it belongs to the field that holds it.</summary>
    [Title, Localized, Searchable(SearchWeight.B)]
    public required string Headline { get; init; }

    public Link? CallToAction { get; init; }

    /// <summary>Retired on a component: still served, read-only, until it is pruned.</summary>
    [Retired]
    public string? Kicker { get; init; }

    public Asset<Aronia.Assets.Image>? Background { get; init; }

    /// <summary>A raw JSON value inside a component (on purpose, ARN0023): a stored document can nest past the default JSON reader.</summary>
    public JsonElement? Raw { get; init; }
}

/// <summary>A component with nested components.</summary>
[Component("faq")]
public sealed partial record Faq : ISection
{
    [MaxItems(10)]
    public Components<FaqItem> Items { get; init; } = [];
}

[Component("faqItem")]
public sealed partial record FaqItem : IComponent
{
    [Searchable(SearchWeight.B)]
    public required string Question { get; init; }

    [Searchable(SearchWeight.C)]
    public required RichText Answer { get; init; }
}

/// <summary>A plain object: embedded, not polymorphic, no type key.</summary>
public sealed record SeoMeta
{
    /// <summary>Renamed from <c>metaTitle</c>: served under it too, as a deprecated alias of a nested field.</summary>
    [MaxLength(60), RenamedFrom("metaTitle"), Searchable(SearchWeight.B)]
    public string? Title { get; init; }

    /// <summary>A field permission inside a plain object (on <c>social</c>, whose own field needs none).</summary>
    [RequiresPermission<SeoPermission>]
    public bool NoIndex { get; init; }

    /// <summary>Retired inside a plain object: still served, read-only, until it is pruned.</summary>
    [Retired]
    public string? Robots { get; init; }
}
