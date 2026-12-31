using System.Text.Json.Nodes;
using Aronia.Problems;

namespace Aronia.Reading;

/// <summary>An entry as a read found it: the instance of its C# type, and what the system knows about it.</summary>
/// <typeparam name="T">The entry's C# type, or an interface it has (<see cref="IPage"/> for a resolved path).</typeparam>
public sealed class EntryRead<T> where T : class
{
    internal EntryRead(JsonObject document, T entry)
    {
        Document = document;
        Entry = entry;
        Id = Guid.Parse((string)document["id"]!);
        Type = (string)document["type"]!;
        Locale = (string?)document["locale"] ?? "";
        var sys = document["sys"] as JsonObject ?? [];
        RequestedLocale = (string?)sys["requestedLocale"] ?? Locale;
        Title = (string?)sys["title"];
        Url = (string?)sys["url"];
        UrlLocale = Url is null ? null : (string?)sys["locale"] ?? Locale;
        Alternates = ReadValues.Alternates(sys["alternates"]);
        PublishedAt = Instant(sys["publishedAt"]);
        FirstPublishedAt = Instant(sys["firstPublishedAt"]);
        UpdatedAt = Instant(sys["updatedAt"]);
    }

    /// <summary>The entry. Its references, assets and links carry what the read resolved.</summary>
    public T Entry { get; }

    public Guid Id { get; }

    /// <summary>The content type's key.</summary>
    public string Type { get; }

    /// <summary>The locale of the content: the one read in, or the first of its fallback chain the entry is live in.</summary>
    public string Locale { get; }

    /// <summary>The locale read in.</summary>
    public string RequestedLocale { get; }

    public string? Title { get; }

    /// <summary>A page's URL; null for an entry without one.</summary>
    public string? Url { get; }

    /// <summary>The locale <see cref="Url"/> is in: which host it is on, where each locale has its own.</summary>
    public string? UrlLocale { get; }

    /// <summary>A page's URLs in its other locales.</summary>
    public IReadOnlyDictionary<string, string> Alternates { get; }

    /// <summary>When it was last published; null for a draft in a preview.</summary>
    public DateTimeOffset? PublishedAt { get; }

    /// <summary>When it was published for the first time; null for a draft that never was.</summary>
    public DateTimeOffset? FirstPublishedAt { get; }

    public DateTimeOffset? UpdatedAt { get; }

    /// <summary>
    /// The entry as the Query API returns it for the same selection. The model's rich-text values render from it, so treat it
    /// as read-only: copy it (<c>DeepClone</c>) to change it.
    /// </summary>
    public JsonObject Document { get; }

    private static DateTimeOffset? Instant(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
}

/// <summary>
/// A typed read's projected value (<see cref="SiteQuery{T,TResult}.Select{TResult}"/>): the entry's metadata and shaped
/// document, as <see cref="EntryRead{T}"/> has them, and the value its selector made from the model entry. Only the
/// properties the selector named are read into the model; a required member it didn't touch is never observed half-filled.
/// </summary>
/// <typeparam name="TResult">The type the selector returns (an anonymous type, a tuple, a field value or a model value).</typeparam>
public sealed class EntryValue<TResult>
{
    internal EntryValue(JsonObject document, TResult value)
    {
        Document = document;
        Value = value;
        Id = Guid.Parse((string)document["id"]!);
        Type = (string)document["type"]!;
        Locale = (string?)document["locale"] ?? "";
        var sys = document["sys"] as JsonObject ?? [];
        RequestedLocale = (string?)sys["requestedLocale"] ?? Locale;
        Title = (string?)sys["title"];
        Url = (string?)sys["url"];
        UrlLocale = Url is null ? null : (string?)sys["locale"] ?? Locale;
        Alternates = ReadValues.Alternates(sys["alternates"]);
        PublishedAt = Instant(sys["publishedAt"]);
        FirstPublishedAt = Instant(sys["firstPublishedAt"]);
        UpdatedAt = Instant(sys["updatedAt"]);
    }

    /// <summary>What the selector made of the model entry.</summary>
    public TResult Value { get; }

    public Guid Id { get; }

    /// <summary>The content type's key.</summary>
    public string Type { get; }

    /// <summary>The locale of the content: the one read in, or the first of its fallback chain the entry is live in.</summary>
    public string Locale { get; }

    /// <summary>The locale read in.</summary>
    public string RequestedLocale { get; }

    public string? Title { get; }

    /// <summary>A page's URL; null for an entry without one.</summary>
    public string? Url { get; }

    /// <summary>The locale <see cref="Url"/> is in: which host it is on, where each locale has its own.</summary>
    public string? UrlLocale { get; }

    /// <summary>A page's URLs in its other locales.</summary>
    public IReadOnlyDictionary<string, string> Alternates { get; }

    /// <summary>When it was last published; null for a draft in a preview.</summary>
    public DateTimeOffset? PublishedAt { get; }

    /// <summary>When it was published for the first time; null for a draft that never was.</summary>
    public DateTimeOffset? FirstPublishedAt { get; }

    public DateTimeOffset? UpdatedAt { get; }

    /// <summary>The entry as the Query API returns it for the same selection, cut to the selected fields. Read-only: copy it to change it.</summary>
    public JsonObject Document { get; }

    private static DateTimeOffset? Instant(JsonNode? value) =>
        value is JsonValue v && v.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at) ? at : null;
}

/// <summary>What a path is: a page, a redirect, gone for good, or nothing.</summary>
public abstract record ResolvedPath;

/// <summary>A path that shows a page.</summary>
/// <param name="Page">The page; <see cref="EntryRead{T}.Entry"/> is an instance of its own C# type.</param>
/// <param name="Path">The path as the site writes it.</param>
/// <param name="Locale">The locale of the path.</param>
/// <param name="Breadcrumbs">The pages above it, the site's root first.</param>
public sealed record ResolvedPage(EntryRead<IPage> Page, string Path, string Locale, IReadOnlyList<Breadcrumb> Breadcrumbs) : ResolvedPath
{
    /// <summary>The page's canonical path, when this one shows a fallback locale's content.</summary>
    public string? Canonical { get; init; }

    /// <summary>The locale <see cref="Canonical"/> is in.</summary>
    public string? CanonicalLocale { get; init; }
}

/// <summary>A path that sends its visitors elsewhere.</summary>
/// <param name="Location">A path of the site, or another site's URL.</param>
/// <param name="Status">301, 302, 307 or 308.</param>
/// <param name="Locale">The locale a path is in (which host it is on, where each locale has its own); null for a URL.</param>
public sealed record ResolvedRedirect(string Location, int Status, string? Locale) : ResolvedPath;

/// <summary>A path a manual redirect declares gone for good (410), with no target.</summary>
/// <param name="Locale">The locale of the path.</param>
public sealed record ResolvedGone(string Locale) : ResolvedPath;

/// <summary>A path with nothing the reader can see.</summary>
/// <param name="Problem">The Query API's answer: <c>not_found</c>, with the reason <c>route</c>, or <c>gone</c> for a page that was there once.</param>
public sealed record ResolvedNothing(Problem Problem) : ResolvedPath
{
    /// <summary>Whether something was published here once and isn't live any more.</summary>
    public bool Gone => Problem.Reason == "gone";
}

/// <summary>
/// A path with a live page the reader isn't admitted to (docs/spec/09-security.md#visibility-m20): a front end asks the visitor
/// to sign in (<see cref="SignedIn"/> false: 401) or says they may not read it (403).
/// </summary>
/// <param name="Problem">The Query API's answer: <c>unauthenticated</c> or <c>refused</c>, with the reason <c>restricted</c>.</param>
public sealed record ResolvedRestricted(Problem Problem) : ResolvedPath
{
    /// <summary>Whether the reader was signed in (a visitor with groups): then the page is forbidden, not a sign-in away.</summary>
    public bool SignedIn => Problem.Code == ProblemCode.Refused;

    /// <summary>The effective visibility the page needs: requirements that must all hold, each a list of names any of which admits a reader.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Visibility =>
        Problem.Extensions?["visibility"] is System.Text.Json.Nodes.JsonArray requirements
            ? [.. requirements.OfType<System.Text.Json.Nodes.JsonArray>().Select(r => (IReadOnlyList<string>)[.. r.Select(n => (string?)n).OfType<string>()])]
            : [];
}

/// <summary>A piece of a site's tree.</summary>
/// <param name="Items">The pages, depth first: each one before those below it, siblings in the editors' order.</param>
/// <param name="Next">What <see cref="SiteReader.TreeAsync"/> takes as <c>after</c> to read on, or null at the end.</param>
public sealed record TreePage(IReadOnlyList<TreeItem> Items, string? Next);

/// <summary>A page in a site's tree.</summary>
public sealed record TreeItem
{
    internal TreeItem(JsonObject item)
    {
        var sys = item["sys"] as JsonObject ?? [];
        Id = Guid.Parse((string)item["id"]!);
        Type = (string)item["type"]!;
        Title = (string?)sys["title"];
        Url = (string?)sys["url"];
        UrlLocale = Url is null ? null : (string?)sys["locale"] ?? (string?)item["locale"];
        ParentId = Guid.TryParse((string?)sys["parent"], out var parent) ? parent : null;
        Depth = (int)item["depth"]!;
        HasChildren = (bool)item["hasChildren"]!;
    }

    public Guid Id { get; }

    /// <summary>The content type's key.</summary>
    public string Type { get; }

    public string? Title { get; }

    public string? Url { get; }

    /// <summary>The locale <see cref="Url"/> is in: which host it is on, where each locale has its own.</summary>
    public string? UrlLocale { get; }

    /// <summary>The page above it.</summary>
    public Guid? ParentId { get; }

    /// <summary>How many levels below the first page of the read it is.</summary>
    public int Depth { get; }

    /// <summary>Whether it has pages below it, also those that weren't read.</summary>
    public bool HasChildren { get; }
}

/// <summary>A page above a resolved page.</summary>
/// <param name="UrlLocale">The locale <paramref name="Url"/> is in.</param>
public sealed record Breadcrumb(Guid Id, string Type, string? Title, string? Url, string? UrlLocale);

internal static class ReadValues
{
    private static readonly IReadOnlyDictionary<string, string> NoAlternates =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>The sys alternates as a dictionary, sharing one empty answer for entries without any.</summary>
    public static IReadOnlyDictionary<string, string> Alternates(JsonNode? node) =>
        node is JsonObject alternates && alternates.Count > 0
            ? alternates.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => (string)p.Value!, StringComparer.Ordinal)
            : NoAlternates;
}
