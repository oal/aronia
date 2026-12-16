using Aronia;

namespace AroniaStarter.Model;

/// <summary>
/// A post, at "/posts/{slug}" rather than under its category, so that changing the category breaks no links. Changing the slug
/// breaks none either: the old address redirects.
/// </summary>
[Page("post"), Localized, Display("Post")]
public sealed partial record Post : IPage<Post>
{
    public static RoutePattern<Post> Route { get; } = RoutePattern.For<Post>().Literal("posts").Slug();

    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [MaxLength(300), MultiLine, Searchable, Display("Summary", Description = "A sentence or two, for lists, search results and the feed.")]
    public required string Summary { get; init; }

    [Display("Photo", Description = "Optional. A post without one shows its summary in lists instead.")]
    public Asset<Aronia.Assets.Image>? Hero { get; init; }

    /// <summary>The text. Between its paragraphs it can hold the components named here.</summary>
    [Searchable, Display("Text")]
    public RichText<Box> Body { get; init; } = RichText<Box>.Empty;

    // [Invariant] fields are the same in every locale. [Filterable] and [Sortable] are what the lists ask for, and give the
    // database its indexes.

    [Invariant, Filterable, Sortable, Display("Published on", Group = "Details")]
    public required DateOnly PublishedOn { get; init; }

    [Invariant, Filterable, Display("Category", Group = "Details")]
    public required Ref<Category> Category { get; init; }

    [Invariant, Filterable, MaxItems(8), Display("Tags", Group = "Details")]
    public Refs<Tag> Tags { get; init; } = [];

    [Invariant, Display("Author", Group = "Details")]
    public Ref<Author>? Author { get; init; }
}

/// <summary>A tag, with a page of its own at "/tags/{slug}".</summary>
[Page("tag"), Localized, Display("Tag")]
public sealed partial record Tag : IPage<Tag>
{
    public static RoutePattern<Tag> Route { get; } = RoutePattern.For<Tag>().Literal("tags").Slug();

    [Title, MaxLength(40)]
    public required string Label { get; init; }
}

/// <summary>Who wrote a post. An entry without a page: it is only shown on posts.</summary>
[Entry("author"), Display("Author")]
public sealed partial record Author : IEntry
{
    [Title, MaxLength(80)]
    public required string Name { get; init; }

    [Localized, MaxLength(300), MultiLine]
    public string? Bio { get; init; }
}

/// <summary>A box in a post's text, for a list of ingredients, materials or tools. Its view is Components/BoxView.razor.</summary>
[Component("box"), Display("Box", Description = "A list or a note, set apart from the text.")]
public sealed partial record Box : IComponent
{
    [Title, MaxLength(80)]
    public required string Title { get; init; }

    [Display("Text")]
    public RichText Text { get; init; } = RichText.Empty;
}
