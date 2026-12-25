using Aronia;

namespace AroniaStarter.Model;

// The pages in the site's tree. They have no route of their own: their URL is their place ("/" for the first, "/kitchen" under
// it), and the header's menu is the tree, so a new category is in the menu as soon as it is published.

/// <summary>The front page: the newest posts, and what the blog is called.</summary>
[Page("frontPage"), Localized, Display("Front page", Description = "The blog's name, and the newest posts.")]
public sealed partial record FrontPage : IPage<FrontPage>
{
    [Title, MaxLength(60), Display("Name", Description = "What the blog is called, in the header and in search results.")]
    public required string Name { get; init; }

    [MaxLength(120)]
    public string? Heading { get; init; }

    [MaxLength(300), MultiLine, Display("Introduction")]
    public string? Intro { get; init; }
}

/// <summary>A category: every post has one.</summary>
[Page("category"), Localized, LeafPage, Display("Category", Description = "A section of the blog. Every post is in one.")]
public sealed partial record Category : IPage<Category>
{
    [Title, MaxLength(60)]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Display("Introduction")]
    public string? Intro { get; init; }
}

/// <summary>Any other page, such as "About".</summary>
[Page("page"), Localized, Display("Page", Description = "A page of text, such as About.")]
public sealed partial record Page : IPage<Page>
{
    [Title, MaxLength(120), Display(Placeholder = "Give it a heading")]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Display(Placeholder = "Say what it's about in a sentence or two")]
    public string? Summary { get; init; }

    [Display("Text", Placeholder = "Start writing, or type / for headings, lists and quotes")]
    public RichText Body { get; init; } = RichText.Empty;
}
