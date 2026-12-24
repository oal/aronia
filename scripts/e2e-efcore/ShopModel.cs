using Aronia;

namespace Shop.Model;

// The content model of scripts/e2e-efcore.sh's app (written over the starter's StarterModel.cs): a page tree with
// localized articles, a shared author type, and a product type allowed in one of two sites.

public sealed partial class ShopModel : IContentModel;

/// <summary>English and Norwegian (nb falls back to en).</summary>
[Site("main", "en", "nb")]
public sealed partial class MainSite : ISite;

/// <summary>A second site that products aren't allowed in.</summary>
[Site("outlet", "en")]
public sealed partial class OutletSite : ISite;

[Page("page"), Localized]
public sealed partial record Page : IPage<Page>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }
}

[Page("article"), Localized]
public sealed partial record Article : IPage<Article>
{
    [Title, MaxLength(120)]
    public required string Heading { get; init; }

    [MaxLength(300)]
    public string? Summary { get; init; }

    /// <summary>A [Sortable] text field, ordered by the language's key.</summary>
    [MaxLength(300), Sortable]
    public string? Lede { get; init; }

    [Invariant, Filterable, Sortable]
    public required DateOnly PublishedOn { get; init; }

    [Invariant]
    public Ref<Author>? Author { get; init; }
}

/// <summary>Shared by every site.</summary>
[Entry("author")]
public sealed partial record Author : IEntry
{
    [Title]
    public required string Name { get; init; }
}

[Page("product"), AllowedIn<MainSite>]
public sealed partial record Product : IPage<Product>
{
    [Title]
    public required string Name { get; init; }

    [Filterable]
    public decimal Price { get; init; }
}
