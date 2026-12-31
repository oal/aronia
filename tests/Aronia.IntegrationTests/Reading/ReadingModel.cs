using Aronia;
using Aronia.Assets;

namespace Aronia.IntegrationTests.Reading;

// A model for the typed reads, with references everywhere one can be: on the entry, in a list, in a plain object, in
// components (nested and shared) and behind another reference.

[ImagePreset("card", Width = 640)]
public sealed partial class ReadingModel : IContentModel;

[Site("main", "en", "nb")]
public sealed partial class ReadingSite : ISite;

/// <summary>A site whose fallback chains don't include one another: nn -> nb -> en.</summary>
[Site("chains", "en", "nb", "nn", FallbackRouting = FallbackRouting.Canonical), Fallback("nn", "nb"), Fallback("nb", "en")]
public sealed partial class ChainSite : ISite;

/// <summary>The same chains, with each locale on its own host.</summary>
[Site("chainhosts", "en", "nb", "nn", UrlStrategy = UrlStrategy.HostPerLocale, FallbackRouting = FallbackRouting.Canonical),
 Fallback("nn", "nb"), Fallback("nb", "en")]
public sealed partial class ChainHostSite : ISite;

/// <summary>A three-locale chain where nn names nb and en, in canonical fallback mode.</summary>
[Site("chaincanonical", "en", "nb", "nn", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault, FallbackRouting = FallbackRouting.Canonical),
 Fallback("nn", "nb", "en"), Fallback("nb", "en")]
public sealed partial class ChainCanonicalSite : ISite;

/// <summary>The same chain in redirect fallback mode.</summary>
[Site("chainredirect", "en", "nb", "nn", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault, FallbackRouting = FallbackRouting.Redirect),
 Fallback("nn", "nb", "en"), Fallback("nb", "en")]
public sealed partial class ChainRedirectSite : ISite;

/// <summary>Two non-default locales naming each other before en, in canonical fallback mode.</summary>
[Site("mutualcanonical", "en", "nb", "nn", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault, FallbackRouting = FallbackRouting.Canonical),
 Fallback("nn", "nb", "en"), Fallback("nb", "nn", "en")]
public sealed partial class MutualCanonicalSite : ISite;

/// <summary>The same mutual chains in redirect fallback mode.</summary>
[Site("mutualredirect", "en", "nb", "nn", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault, FallbackRouting = FallbackRouting.Redirect),
 Fallback("nn", "nb", "en"), Fallback("nb", "nn", "en")]
public sealed partial class MutualRedirectSite : ISite;

[Entry("company")]
public sealed partial record Company : IEntry
{
    [Title]
    public required string Name { get; init; }

    public Ref<Person>? Founder { get; init; }
}

[Entry("person")]
public sealed partial record Person : IEntry
{
    [Title]
    public required string Name { get; init; }

    [Localized]
    public string? Bio { get; init; }

    /// <summary>A second localized field for field-fallback coverage of multiple selections of one type.</summary>
    [Localized]
    public string? Motto { get; init; }

    [Computed]
    public string NameUpper => Name.ToUpperInvariant();

    /// <summary>Personal data, for authoring only: sync with --scrub replaces it. Renamed from <c>oldEmail</c>.</summary>
    [PersonalData, Visibility(Visibility.Nobody), RenamedFrom("oldEmail")]
    public string? Email { get; init; }

    /// <summary>For signed-in readers only, read by a computed property too.</summary>
    [Visibility(Visibility.SignedIn), RenamedFrom("oldSecret")]
    public string? Secret { get; init; }

#pragma warning disable ARN0041 // Computed values that every reader gets, from fields they don't, on purpose.
    [Computed]
    public int SecretLength => Secret?.Length ?? 0;
#pragma warning restore ARN0041

    public Ref<Company>? Company { get; init; }

    public Components<IPart> Parts { get; init; } = [];
}

[Entry("topic")]
public sealed partial record Topic : IEntry
{
    [Title]
    public required string Label { get; init; }
}

/// <summary>A type with an unsortable field named like the system sort key <c>title</c>.</summary>
[Entry("bulletin")]
public sealed partial record Bulletin : IEntry
{
    [Title]
    public required string Heading { get; init; }

    public string? Title { get; init; }
}


/// <summary>A localized entry whose [Title] field can be cleared to null.</summary>
[Entry("clearable"), Localized]
public sealed partial record ClearableTitle : IEntry
{
    [Title]
    public string? Name { get; init; }
}

/// <summary>A localized entry without [Title]: its title is null when its first text field is empty.</summary>
[Entry("unmarked"), Localized]
public sealed partial record UnmarkedTitle : IEntry
{
    public string? Label { get; init; }
}

/// <summary>Computed values with the keys that renamed fields had before.</summary>
[Entry("captioned"), Localized]
public sealed partial record Captioned : IEntry
{
    [Title]
    public required string Heading { get; init; }

    [Invariant, RenamedFrom("caption")]
    public string? Label { get; init; }

    [Computed]
    public string Caption => $"Computed: {Heading}";

    [Invariant, RenamedFrom("meta")]
    public CaptionNotes Info { get; init; } = new();

    [Computed]
    public string Meta => $"Meta: {Heading}";

    [RenamedFrom("localMeta")]
    public CaptionNotes LocalInfo { get; init; } = new();

    [Computed]
    public string LocalMeta => $"Local meta: {Heading}";
}

public sealed record CaptionNotes
{
    public string? Line { get; init; }
}

public sealed class InternalPermission : IPermission;

[Page("essay"), Localized]
public sealed partial record Essay : IPage<Essay>, IHeaded
{
    [Title, Filterable]
    public required string Heading { get; init; }

    [Searchable(SearchWeight.B)]
    public string? Summary { get; init; }

    [Searchable(SearchWeight.C)]
    public RichText Body { get; init; } = RichText.Empty;

    /// <summary>A computed value from two selected-to-be fields: the projection keeps its inputs for the model, then trims its document.</summary>
    [Computed]
    public int SummaryLength => Heading.Length + (Summary?.Length ?? 0);

    /// <summary>A computed property whose C# name starts with an acronym.</summary>
    [Computed]
    public string SEOHeadline => Heading.ToUpperInvariant();

#pragma warning disable ARN0041 // Computed values that every reader gets, from a field they don't, on purpose.
    /// <summary>A computed value whose input is restricted to signed-in readers.</summary>
    [Computed]
    public int NoteLength => Note?.Length ?? 0;

    /// <summary>A computed value read from a reference's stub, for reference visibility accounting.</summary>
    [Computed]
    public string AuthorId => Author?.Id.ToString() ?? "";

    /// <summary>A computed value naming the referenced entry's title; the referenced entry's visibility still applies.</summary>
    [Computed]
    public string AuthorTitle => Author?.Title ?? "";

    /// <summary>A computed value from a hidden input; it is public because it declares no rule itself.</summary>
    [Computed]
    public int NoteEchoLength => (Note?.Length ?? 0) + 1;
#pragma warning restore ARN0041

    /// <summary>Computed values for signed-in readers, from a field everyone gets: the rule is the value's own.</summary>
    [Computed, Visibility(Visibility.SignedIn)]
    public partial string? InsideLine { get; }

    private string ComputeInsideLine() => $"Inside: {Heading}";

    [Computed, Visibility(Visibility.SignedIn)]
    public partial IReadOnlyList<string> InsideWords { get; }

    private string[] ComputeInsideWords() => Heading.Split(' ');

    /// <summary>Its method gives an int: hidden, it is null all the same, not 0.</summary>
    [Computed, Visibility(Visibility.SignedIn)]
    public partial int? InsideCount { get; }

    private int ComputeInsideCount() => Heading.Length;

    [Invariant, Filterable, Sortable]
    public EssayKind Kind { get; init; } = EssayKind.Story;

    [Invariant, Filterable, Sortable, RenamedFrom("date")]
    public DateOnly? PublishedOn { get; init; }

    [Invariant, Filterable, RenamedFrom("writer")]
    public required Ref<Person> Author { get; init; }

    [Invariant, Filterable]
    public Ref<Person>? Editor { get; init; }

    /// <summary>A name that starts with an acronym: its key is <c>seoAuthor</c>.</summary>
    [Invariant, Filterable]
    public Ref<Person>? SEOAuthor { get; init; }

    [Invariant, Filterable]
    public Refs<Topic> Topics { get; init; } = [];

    [Invariant]
    public Ref<IPage>? Related { get; init; }

    [Invariant]
    public Asset<Image>? Hero { get; init; }

    public Link? More { get; init; }

    [Invariant]
    public Credits Credits { get; init; } = new();

    public Components<IPart> Parts { get; init; } = [];

    /// <summary>For signed-in readers only (M20-B): an anonymous read has it null, as REST leaves it out.</summary>
    [Visibility(Visibility.SignedIn)]
    public string? Note { get; init; }

    /// <summary>For signed-in readers only, and one a list filters and counts on.</summary>
    [Invariant, Filterable, Visibility(Visibility.SignedIn)]
    public bool? Pinned { get; init; }

    /// <summary>Needs a write permission (only editing is narrowed); readers may still filter on it.</summary>
    [Invariant, Filterable, RequiresPermission<InternalPermission>]
    public string? Internal { get; init; }
}

public interface IPart : IComponent;

/// <summary>Pages with a heading, read through an interface query.</summary>
public interface IHeaded : IEntry
{
    string Heading { get; }
}

/// <summary>A shared component with a required reference of its own.</summary>
[Component("chainCard", Standalone = true)]
public sealed partial record ChainCard : IPart
{
    [Title, Localized]
    public string? Heading { get; init; }

    public required Ref<Person> Person { get; init; }
}

/// <summary>A component with a reference; it can be shared.</summary>
[Component("byline", Standalone = true)]
public sealed partial record Byline : IPart
{
    [Title, Searchable(SearchWeight.B)]
    public string? Text { get; init; }

    [RenamedFrom("who")]
    public Ref<Person>? Person { get; init; }
}

/// <summary>A component that holds components.</summary>
[Component("box")]
public sealed partial record Box : IPart
{
    public Components<IPart> Items { get; init; } = [];
}

[Entry("readingSettings"), Singleton]
public sealed partial record ReadingSettings : IEntry
{
    public Ref<IPage>? Start { get; init; }

    public Ref<Person>? Contact { get; init; }
}
