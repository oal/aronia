namespace Aronia;

/// <summary>Starts a typed route pattern for a page type.</summary>
public static class RoutePattern
{
    public static RoutePattern<T> For<T>() where T : IPage<T> => new([]);
}

/// <summary>
/// A typed route pattern: the rule that builds a page's path. The source generator reads the builder chain from the
/// type's static <c>Route</c> property and writes it into the manifest as tokens; the selectors are never run.
/// </summary>
/// <remarks>
/// <c>.Parent().Slug()</c> makes a tree page. Anything else is a collection: <c>.MountedAt&lt;TSettings&gt;(…)</c>
/// mounts it under a page a site singleton points to, <c>.Segment(p =&gt; p.Category, c =&gt; c.Slug)</c> takes a segment
/// from a referenced entry, <c>.Segment(a =&gt; a.PublishedOn, "yyyy")</c> from a field, and <c>.Literal("…")</c> adds a
/// fixed segment. Every pattern ends with <c>.Slug()</c>. See docs/spec/03-content-model.md#route-patterns.
/// </remarks>
public sealed class RoutePattern<T> where T : IPage<T>
{
    internal RoutePattern(IReadOnlyList<string> tokens) => Tokens = tokens;

    /// <summary>
    /// The pattern's steps in order (<c>parent</c>, <c>slug</c>, <c>literal:…</c>, <c>segment</c>, <c>mount</c>). The
    /// manifest's tokens, written by the generator, name the fields as well.
    /// </summary>
    public IReadOnlyList<string> Tokens { get; }

    /// <summary>The path of the page's tree parent. A pattern that uses it makes the type a tree page.</summary>
    public RoutePattern<T> Parent() => new([.. Tokens, "parent"]);

    /// <summary>The page's slug.</summary>
    public RoutePattern<T> Slug() => new([.. Tokens, "slug"]);

    /// <summary>A fixed segment (<c>"products"</c>). The site's locale prefix is added automatically.</summary>
    public RoutePattern<T> Literal(string segment) => new([.. Tokens, "literal:" + segment]);

    /// <summary>
    /// A segment from one of the page's own required fields (text, slug, number, enum or date). A date takes a format
    /// made of <c>yyyy</c>, <c>MM</c> and <c>dd</c> (<c>"yyyy"</c>, <c>"yyyy/MM"</c>).
    /// </summary>
    public RoutePattern<T> Segment<TValue>(Func<T, TValue> field, string? format = null)
    {
        _ = field;
        _ = format;
        return new([.. Tokens, "segment"]);
    }

    /// <summary>
    /// A segment from an entry a required reference points to (<c>p =&gt; p.Category, c =&gt; c.Slug</c>): the pattern up
    /// to here becomes the routes' anchor, so renaming the category changes one row.
    /// </summary>
    public RoutePattern<T> Segment<TRef>(Func<T, Ref<TRef>> reference, Func<TRef, object?> value) where TRef : IEntry
    {
        _ = reference;
        _ = value;
        return new([.. Tokens, "segment"]);
    }

    /// <summary>
    /// Mounts the collection under the page a site singleton points to (<c>s =&gt; s.NewsPage</c>), so editors decide
    /// where it lives. Moving that page, or pointing the setting elsewhere, changes one row.
    /// </summary>
    public RoutePattern<T> MountedAt<TSettings>(Func<TSettings, object?> page) where TSettings : IEntry
    {
        _ = page;
        return new([.. Tokens, "mount"]);
    }
}
