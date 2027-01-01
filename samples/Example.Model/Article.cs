using Aronia;
using Aronia.Forms;

namespace Example.Model;

/// <summary>
/// An article: a collection mounted under the journal the site settings point to, by year
/// ("/journal/2026/layering-for-autumn-hikes"), rather than a child in the tree. Moving or renaming the journal moves
/// every article with one row and one prefix redirect. Its text is per locale; its date, author and tags are shared by every locale.
/// </summary>
[Page("article"), Localized, AllowedIn<MainSite>, WriteMode, Display("Article", Description = "A journal story, listed under the journal by year.")]
public sealed partial record Article : IPage<Article>
{
    public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>()
        .MountedAt<SiteSettings>(s => s.NewsPage)
        .Segment(a => a.PublishedOn, "yyyy")
        .Slug();

    public static StartingContent<Article> StartingContent { get; } = StartingContent.For<Article>()
        .Markdown(a => a.Body, """
            ## Overview

            ## Details
            """);

    [Title, MaxLength(120), Display("Heading", Description = "Shown at the top of the article and in listings.", Placeholder = "Give it a heading")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Searchable(SearchWeight.C), Display("Summary", Description = "A sentence or two for listings and link previews.", Placeholder = "Say what it's about in a sentence or two")]
    public string? Summary { get; init; }

    /// <summary>The article's lead image (an image asset: its alt text and caption are per locale), under the summary.</summary>
    [Invariant, Display("Lead image")]
    public Asset<Aronia.Assets.Image>? Hero { get; init; }

    /// <summary>The article's video (a video asset), under the text.</summary>
    [Invariant, Display("Video")]
    public Asset<Aronia.Assets.Video>? Video { get; init; }

    /// <summary>The article's audio (an audio asset), under the text.</summary>
    [Invariant, Display("Audio")]
    public Asset<Aronia.Assets.Audio>? Audio { get; init; }

    /// <summary>The text, which may embed pull quotes between its paragraphs. Searched, so a hit's snippet shows where in it a word is.</summary>
    [Searchable(SearchWeight.D), Display("Text", Placeholder = "Start writing, or type / for headings, lists and quotes")]
    public RichText<Quote> Body { get; init; } = RichText<Quote>.Empty;

    [Invariant, Filterable, Sortable, Display("Published on", Group = "Details")]
    public required DateOnly PublishedOn { get; init; }

    [Invariant, Display("Kind", Group = "Details")]
    public ArticleKind Kind { get; init; } = ArticleKind.Story;

    [Invariant, Display("Author", Group = "Details")]
    public Ref<Author>? Author { get; init; }

    [Invariant, MaxItems(5), Filterable, Display("Tags", Group = "Details")]
    public Refs<Tag> Tags { get; init; } = [];

    [Display("Sections", Description = "Banners and quotes after the text.")]
    public Components<ISection> Sections { get; init; } = [];

    /// <summary>A box of key facts beside the text (one component, with a list and an object inside).</summary>
    [Display("Fact box", Description = "Key facts, shown beside the text.")]
    public Component<FactBox>? FactBox { get; init; }

    [Display("Search engines", Group = "SEO")]
    public SeoMeta Seo { get; init; } = new();

    /// <summary>A note for signed-in readers only (field visibility): left out of every other reader's answer and never indexed for search.</summary>
    [MaxLength(500), MultiLine, Visibility(Visibility.SignedIn), Display("Note for signed-in readers", Group = "Details")]
    public string? SignedInNote { get; init; }
}

/// <summary>A page in the site's tree: the front page at "/", and pages under it. Its text is per locale.</summary>
[Page("landingPage"), Localized, Display("Landing page", Description = "A page in the site's tree, such as the front page.")]
public sealed partial record LandingPage : IPage<LandingPage>
{
    [Title, MaxLength(120), Display("Heading")]
    public required string Heading { get; init; }

    [MaxLength(300), Searchable(SearchWeight.C)]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.D), Display("Text")]
    public RichText Body { get; init; } = RichText.Empty;

    /// <summary>The contact form, where the page shows one.</summary>
    [RequiresTargetLanguage, Display("Form")]
    public Ref<FormEntry>? Form { get; init; }

    /// <summary>When the place the page is about is open, where it is about one. The admin edits it with an extension's editor.</summary>
    [Invariant, Editor("opening-hours/week"), Display("Opening hours", Description = "Shown under the text.")]
    public OpeningHours? OpeningHours { get; init; }
}

/// <summary>
/// A guide in the help centre (the docs site only): how to wash, mend or pitch something. Its author and tags are the
/// shared entries the journal's articles use too.
/// </summary>
[Page("docPage"), Localized, AllowedIn<DocsSite>, WriteMode, Display("Guide", Description = "A page of the help center.")]
public sealed partial record DocPage : IPage<DocPage>
{
    [Title, MaxLength(120), Display("Heading", Placeholder = "What does this guide help with?")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Searchable(SearchWeight.C), Display("Summary", Description = "A sentence or two for the section's list and link previews.", Placeholder = "Say what it's about in a sentence or two")]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.D), Display("Text", Placeholder = "Start writing, or type / for headings, lists and more")]
    public RichText Body { get; init; } = RichText.Empty;

    [Invariant, Display("Author", Group = "Details")]
    public Ref<Author>? Author { get; init; }

    [Invariant, MaxItems(5), Filterable, Display("Tags", Group = "Details")]
    public Refs<Tag> Tags { get; init; } = [];
}

/// <summary>The page articles are mounted under (chosen in the site settings): the journal. In the tree, it takes landing pages as children.</summary>
[Page("newsPage"), Localized, ChildTypes<LandingPage>, AllowedIn<MainSite>, Display("Journal", Description = "Where articles are listed, by year.")]
public sealed partial record NewsPage : IPage<NewsPage>
{
    [Title, MaxLength(120), Display("Heading")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Searchable(SearchWeight.C), Display("Introduction")]
    public string? Intro { get; init; }
}

/// <summary>The main site's settings (the docs site has no journal, so none).</summary>
[Entry("siteSettings"), Singleton, AllowedIn<MainSite>, Display("Site settings")]
public sealed partial record SiteSettings : IEntry
{
    /// <summary>Where articles are mounted.</summary>
    [Display("Journal", Description = "Articles are listed under this page.")]
    public required Ref<NewsPage> NewsPage { get; init; }

    /// <summary>
    /// The site's first menu, retired: menus are the built-in <c>Menu</c> type now (the <c>main</c> and <c>footer</c>
    /// menus, with labels per locale, which these settings never had). Expand/contract (docs/spec/04-schema.md): retired,
    /// the field is read-only and still served, marked deprecated, so a front end built before the move keeps working;
    /// removing it from the code later is the contract step (a <c>prune</c>).
    /// </summary>
    [Retired, MaxItems(8), Display("Menu (retired)", Description = "Replaced by the main and footer menus.")]
    public IReadOnlyList<MenuLink> Menu { get; init; } = [];
}

/// <summary>An entry of the retired settings menu: a label and where it goes (a page in the site, or an address elsewhere).</summary>
public sealed record MenuLink
{
    [MaxLength(40), Display("Label")]
    public required string Label { get; init; }

    [Display("Link to")]
    public Link? Target { get; init; }
}

/// <summary>What kind of article it is; the front end shows it as a label.</summary>
public enum ArticleKind
{
    [Display("Story")]
    Story,

    [Display("Guide")]
    Guide,

    [Display("Opinion")]
    Opinion,
}

/// <summary>Who wrote an article. Shared by every site; the bio is per locale.</summary>
[Entry("author"), Display("Author")]
public sealed partial record Author : IEntry
{
    [Title, Display("Name")]
    public required string Name { get; init; }

    [Localized, MaxLength(500)]
    public string? Bio { get; init; }

    /// <summary>How to reach the author (personal data: <c>aronia sync pull --scrub</c> replaces it).</summary>
    [PersonalData, MaxLength(200), Format(TextFormats.Email), Display("Email", Description = "Not shown on the site.")]
    public string? Email { get; init; }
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

/// <summary>A banner with a headline and a call to action. It can also be shared between articles as its own entry.</summary>
[Component("hero", Standalone = true), Display("Banner")]
public sealed partial record Hero : ISection
{
    [Title, Display("Headline")]
    public required string Headline { get; init; }

    [MultiLine, Searchable(SearchWeight.C), Display("Text")]
    public string? Text { get; init; }

    [Display("Call to action")]
    public Link? CallToAction { get; init; }
}

/// <summary>A quotation.</summary>
[Component("quote"), Display("Quote")]
public sealed partial record Quote : ISection
{
    [MultiLine, Searchable(SearchWeight.C), Display("Quotation")]
    public required string Text { get; init; }

    [Display("Attribution", Description = "Who said it.")]
    public string? Attribution { get; init; }
}

/// <summary>Key facts with where they come from: an article's single fact box.</summary>
[Component("factBox"), Display("Fact box")]
public sealed partial record FactBox : IComponent
{
    [Title, MaxLength(80), Display("Title")]
    public required string Title { get; init; }

    [MaxItems(10), Display("Facts")]
    public IReadOnlyList<Fact> Facts { get; init; } = [];

    [Display("Source")]
    public FactSource Source { get; init; } = new();

    /// <summary>A short note under the facts: paragraphs, bold, italic and links only.</summary>
    [RichText(Allow = RichTextFeatures.Basic), Searchable(SearchWeight.C), Display("Note", Description = "A line under the facts.")]
    public RichText Note { get; init; } = RichText.Empty;
}

/// <summary>One fact in a fact box.</summary>
public sealed record Fact
{
    [MaxLength(200), Searchable(SearchWeight.C), Display("Fact")]
    public required string Text { get; init; }
}

/// <summary>Where a fact box's facts come from.</summary>
public sealed record FactSource
{
    [MaxLength(120), Display("Name")]
    public string? Name { get; init; }

    [Display("Link")]
    public Link? Link { get; init; }
}

/// <summary>A checklist whose items are the same in every language, each with its own text.</summary>
[Entry("checklist"), Localized, AllowedIn<MainSite>, Display("Checklist")]
public sealed partial record Checklist : IEntry
{
    [Title, MaxLength(120), Display("Title")]
    public required string Title { get; init; }

    /// <summary>The items the checklist asks for: the same in every language, each with its own text.</summary>
    [Matched, Display("Items", Description = "The items are the same in every language. Each language has its own text.")]
    public Components<IChecklistItem> Items { get; init; } = [];
}

/// <summary>The kinds of item a checklist may have.</summary>
public interface IChecklistItem : IComponent;

/// <summary>One item of a checklist: its text in each language, and a shared short name for your system.</summary>
[Component("checklistItem"), Display("Item")]
public sealed partial record ChecklistItem : IChecklistItem
{
    [MaxLength(200), Display("Text")]
    public required string Text { get; init; }

    [Invariant, MaxLength(60), Display("Short name", Description = "The same in every language, for your system.")]
    public string? ShortName { get; init; }
}

/// <summary>Search engine metadata: a plain object, embedded in the article.</summary>
public sealed record SeoMeta
{
    [MaxLength(60), Display("Title", Description = "Instead of the heading, in search results.")]
    public string? Title { get; init; }

    [MaxLength(160), MultiLine, Display("Description")]
    public string? Description { get; init; }

    [Display("Hide from search engines")]
    public bool NoIndex { get; init; }
}
