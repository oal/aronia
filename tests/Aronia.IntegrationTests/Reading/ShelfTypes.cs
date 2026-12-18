using Aronia;
using Aronia.Assets;

namespace Aronia.IntegrationTests.Reading;

// The rest of the reading model, for the shelf site and its neighbours: a type only one site allows, field fallback, a
// host per locale, required fields of every kind that can lose its target, components in rich text, and containers that
// hold each other.

[Site("shelf", "en", "nb", FieldFallback = true), Fallback("nb", "en")]
public sealed partial class ShelfSite : ISite;

[Site("annex", "en")]
public sealed partial class AnnexSite : ISite;

[Site("towns", "en", "nb", UrlStrategy = UrlStrategy.HostPerLocale, FallbackRouting = FallbackRouting.Canonical), Fallback("nb", "en")]
public sealed partial class TownsSite : ISite;

[Entry("keeper")]
public sealed partial record Keeper : IEntry
{
    [Title]
    public required string Name { get; init; }
}

public enum Tone
{
    Plain,
    Calm,
    Loud,
}

public sealed record Place
{
    public string? Street { get; init; }

    public Ref<Keeper>? Keeper { get; init; }
}

[Page("note"), Localized]
public sealed partial record Note : IPage<Note>
{
    [Title]
    public required string Heading { get; init; }

    public string? Summary { get; init; }

    [Invariant, Filterable]
    public decimal? Price { get; init; }

    [Invariant, Filterable, Sortable]
    public int? Rank { get; init; }

    [Invariant]
    public Tone? Tone { get; init; }

    [Invariant]
    public required Tone Mood { get; init; }

    [Invariant]
    public IReadOnlyList<Tone> Tones { get; init; } = [];

    [Invariant]
    public Ref<Keeper>? Keeper { get; init; }

    public RichText<IBlock>? Body { get; init; }

    public Components<IBlock> Blocks { get; init; } = [];
}

/// <summary>A page type one site allows.</summary>
[Page("memo"), Localized, AllowedIn<AnnexSite>]
public sealed partial record Memo : IPage<Memo>
{
    [Title]
    public required string Heading { get; init; }

    [Invariant]
    public Ref<Keeper>? Keeper { get; init; }
}

/// <summary>Everything required that can lose its target.</summary>
[Page("label"), Localized]
public sealed partial record Label : IPage<Label>
{
    [Title]
    public required string Heading { get; init; }

    [Invariant]
    public required Asset<Image> Cover { get; init; }

    public required Link Source { get; init; }

    public required Component<IBlock> Lead { get; init; }

    [Invariant]
    public required Place Place { get; init; }
}

public interface IBlock : IComponent;

/// <summary>A component with a reference; it can be shared.</summary>
[Component("quote", Standalone = true)]
public sealed partial record Quote : IBlock
{
    [Title]
    public string? Text { get; init; }

    public Ref<Keeper>? By { get; init; }
}

/// <summary>A shared component with rich text, which reaches a page only when the component is expanded.</summary>
[Component("saying", Standalone = true)]
public sealed partial record Saying : IBlock
{
    [Title]
    public string? Text { get; init; }

    public RichText? Words { get; init; }
}

[Component("tray1")]
public sealed partial record Tray1 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray2")]
public sealed partial record Tray2 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray3")]
public sealed partial record Tray3 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray4")]
public sealed partial record Tray4 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray5")]
public sealed partial record Tray5 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray6")]
public sealed partial record Tray6 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray7")]
public sealed partial record Tray7 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray8")]
public sealed partial record Tray8 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray9")]
public sealed partial record Tray9 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray10")]
public sealed partial record Tray10 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}

[Component("tray11")]
public sealed partial record Tray11 : IBlock
{
    public Components<IBlock> Items { get; init; } = [];
}
