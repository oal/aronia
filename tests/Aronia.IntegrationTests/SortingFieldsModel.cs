using Aronia;

namespace Aronia.IntegrationTests.Reading;

/// <summary>A site with the three locales the EF Core bridge's sorting tests and listings read.</summary>
[Site("sorting", "en", "nb", "sv")]
public sealed partial class SortingSite : ISite;

/// <summary>
/// A type for sorting on <c>[Sortable]</c> text fields (#497, docs/spec/05-storage.md#sort-keys-497): every kind of field, for the
/// tests and schema plans. It lives in the reading model so the assembly still declares one content model.
/// </summary>
[Entry("sorted"), Localized]
public sealed partial record SortedText : IEntry
{
    [Title]
    public required string Heading { get; init; }

    /// <summary>Only <c>[Sortable]</c>: its index is on its key, never on its value.</summary>
    [Sortable]
    public string? Lede { get; init; }

    /// <summary>Filterable and sortable: it keeps its value index beside the key index.</summary>
    [Filterable, Sortable]
    public string? Subtitle { get; init; }

    /// <summary>Renamed from <c>blurb</c>: stored values under the earlier key read as this field and sort by its key.</summary>
    [Sortable, RenamedFrom("blurb")]
    public string? Deck { get; init; }

    /// <summary>An invariant sortable text field.</summary>
    [Invariant, Sortable]
    public string? Tag { get; init; }

    /// <summary>A filterable field that isn't sortable.</summary>
    [Invariant, Filterable]
    public string? Code { get; init; }

    /// <summary>A retired sortable text field still has a key until it is pruned.</summary>
    [Retired, Sortable]
    public string? Legacy { get; init; }

    /// <summary>Text that isn't sortable.</summary>
    public string? Note { get; init; }

    /// <summary>A number sorted by its value, not by a key.</summary>
    [Sortable]
    public int? Rank { get; init; }
}

/// <summary>A page with a sortable-only text field and a filterable+sortable one, for listing plans.</summary>
[Page("sortedPage"), Localized]
public sealed partial record SortedPage : IPage<SortedPage>
{
    [Title]
    public required string Heading { get; init; }

    [Sortable]
    public string? Lede { get; init; }

    [Filterable, Sortable]
    public string? Subtitle { get; init; }
}
