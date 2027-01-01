using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;

namespace Aronia.Reading;

/// <summary>The ids of the nodes every graph may hold, to refer to them: <c>["publisher"] = new JsonObject { ["@id"] = context.Ids.Organization }</c>.</summary>
/// <param name="Page">The page's: its canonical URL.</param>
/// <param name="Website">The site's.</param>
/// <param name="Organization">The one of who publishes the site: its own when the site gave it one.</param>
/// <param name="Breadcrumbs">The page's breadcrumbs'.</param>
public sealed record JsonLdIds(string Page, string Website, string Organization, string Breadcrumbs);

/// <summary>What a template's or component view's structured data is written with, beside its entry.</summary>
public sealed class JsonLdContext
{
    private readonly string _base;

    internal JsonLdContext(string url, JsonLdIds ids, string @base)
    {
        Url = url;
        Ids = ids;
        _base = @base;
    }

    /// <summary>The page's absolute canonical URL.</summary>
    public string Url { get; }

    /// <summary>The ids of the graph's other nodes.</summary>
    public JsonLdIds Ids { get; }

    /// <summary>A path made absolute on the page's origin (an image's URL); an absolute URL as it is, and null for none.</summary>
    public string? Absolute(string? path) => string.IsNullOrEmpty(path) ? null : SiteAddress.Absolute(Stega.Clean(path), _base);
}

/// <summary>What a page's structured data is made from, beside the page.</summary>
public sealed record JsonLdOptions
{
    /// <summary>The page's title; null for the entry's. The breadcrumb list always ends with the entry's title.</summary>
    public string? Title { get; init; }

    public string? Description { get; init; }

    /// <summary>The site's name, as search results may show it, and the root breadcrumb's when set.</summary>
    public string? SiteName { get; init; }

    /// <summary>Who publishes the site, as schema.org describes an <c>Organization</c> (or a <c>Person</c>). Relative string <c>url</c>, <c>logo</c> and <c>image</c> values are made absolute on the page's origin; the object given is not changed.</summary>
    public JsonObject? Organization { get; init; }

    /// <summary>The absolute canonical URL the page gives in place of its own, such as a paged list's with its query; null for its own.</summary>
    public string? CanonicalUrl { get; init; }

    /// <summary>What the page is about: the nodes its template adds to its graph, the main one first.</summary>
    public Func<JsonLdContext, IEnumerable<JsonObject?>>? Nodes { get; init; }

    /// <summary>What the page's component views add to its graph, in the order they rendered. None of them is what the page is about.</summary>
    public IEnumerable<Func<JsonLdContext, IEnumerable<JsonObject?>>>? ComponentNodes { get; init; }
}

/// <summary>
/// Structured data (docs/spec/07-frontend.md#structured-data): a schema.org graph of a page as JSON-LD. The parts every page
/// has come from the resolved page and the site; what it is about comes from its template. Written twice, on purpose: here
/// and in <c>@aronia-cms/client</c>'s <c>jsonld.ts</c>, which both run <c>tests/fixtures/jsonld/cases.json</c>.
/// </summary>
public static class JsonLdGraph
{
    /// <summary>
    /// A graph of the site, who publishes it, the page, its breadcrumbs, its template's own nodes and its component views',
    /// joined by <c>@id</c>. Empty values are left out at any depth, and so are stega marks. The first of the template's nodes
    /// is what the page is about (<c>mainEntityOfPage</c>); a node with the <c>@id</c> of another is merged into it, its
    /// properties winning. A component view's nodes come after the template's and never become the page's main entity.
    /// </summary>
    /// <param name="page">The page, as it was resolved.</param>
    /// <param name="canonicalUrl">The page's own canonical URL, which says where the site is. There is no graph unless it is absolute.</param>
    /// <param name="address">Where the site is public, for breadcrumbs in another locale.</param>
    /// <param name="options">What the front end knows.</param>
    /// <returns>The graph, or null for a page without an absolute URL (the site has no origin in this environment).</returns>
    public static JsonObject? Build(ResolvedPage page, string? canonicalUrl, SiteAddress address, JsonLdOptions options)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(options);
        if (canonicalUrl is null || !Uri.TryCreate(canonicalUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return null;
        }
        var entry = page.Page;
        var url = options.CanonicalUrl ?? canonicalUrl;
        var origin = uri.GetLeftPart(UriPartial.Authority);
        var ids = new JsonLdIds(url, origin + "/#website", origin + "/#organization", url + "#breadcrumbs");
        // A crumb on a site with a host per locale may be in another locale than the page, on that locale's origin.
        var crumbs = page.Breadcrumbs.Where(c => c.Url is { Length: > 0 } && c.Title is { Length: > 0 })
            .Select(c => (Name: c.Title, Item: SiteAddress.Absolute(c.Url!, address.OriginOf(c.UrlLocale ?? entry.Locale) ?? origin))).ToList();
        if (crumbs.Count > 0 && options.SiteName is { } siteName && !string.IsNullOrWhiteSpace(siteName))
        {
            crumbs[0] = crumbs[0] with { Name = siteName };
        }
        var title = options.Title ?? entry.Title;

        var graph = new Graph();
        JsonObject? organization = null;
        if (options.Organization is { } given)
        {
            var node = (JsonObject)given.DeepClone();
            AbsoluteUrl(node, "url", origin);
            AbsoluteUrl(node, "logo", origin);
            AbsoluteUrl(node, "image", origin);
            node.TryAdd("url", origin + "/");
            organization = graph.Add(node, _ => ids.Organization);
        }
        graph.Add(new JsonObject
        {
            ["@type"] = "WebSite",
            ["@id"] = ids.Website,
            ["url"] = origin + "/",
            ["name"] = options.SiteName,
            ["publisher"] = Reference((string?)organization?["@id"]),
        });
        graph.Add(new JsonObject
        {
            ["@type"] = "WebPage",
            ["@id"] = url,
            ["url"] = url,
            ["name"] = title,
            ["description"] = options.Description,
            ["inLanguage"] = entry.Locale,
            ["datePublished"] = Instant(entry.FirstPublishedAt),
            ["dateModified"] = Instant(entry.PublishedAt),
            ["isPartOf"] = Reference(ids.Website),
            ["breadcrumb"] = crumbs.Count > 0 ? Reference(ids.Breadcrumbs) : null,
        });
        if (crumbs.Count > 0)
        {
            graph.Add(new JsonObject
            {
                ["@type"] = "BreadcrumbList",
                ["@id"] = ids.Breadcrumbs,
                ["itemListElement"] = new JsonArray([.. crumbs.Append((Name: entry.Title, Item: url)).Where(c => !string.IsNullOrEmpty(c.Name))
                    .Select((c, i) => new JsonObject { ["@type"] = "ListItem", ["position"] = i + 1, ["name"] = c.Name, ["item"] = c.Item })]),
            });
        }

        // The organization's own id, when the site gave it one, is the one templates refer to.
        var context = new JsonLdContext(url, organization is null ? ids : ids with { Organization = (string)organization["@id"]! }, origin);
        var automatic = graph.Nodes.ToHashSet();
        JsonObject? main = null;
        foreach (var node in options.Nodes?.Invoke(context) ?? [])
        {
            var added = graph.Add(node, graph.UniqueId(url));
            // The first node that isn't a change to one of the page's own is what the page is about.
            if (main is null && added is not null && !automatic.Contains(added))
            {
                main = added;
                main.TryAdd("mainEntityOfPage", Reference(url));
            }
        }
        // Component views' nodes follow the template's in render order, and are never what the page is about.
        foreach (var component in options.ComponentNodes ?? [])
        {
            foreach (var node in component(context) ?? [])
            {
                graph.Add(node, graph.UniqueId(url));
            }
        }
        return new JsonObject { ["@context"] = "https://schema.org", ["@graph"] = new JsonArray([.. graph.Nodes]) };
    }

    /// <summary>
    /// A graph as the text of a <c>&lt;script type="application/ld+json"&gt;</c>: JSON in which nothing can end the script element or
    /// start a comment in it, whatever the content says. Write it unencoded.
    /// </summary>
    public static string Text(JsonObject graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var json = graph.ToJsonString(s_readable);
        if (json.IndexOfAny(EscapedInScript) < 0)
        {
            return json;
        }
        var text = new StringBuilder(json.Length);
        foreach (var c in json)
        {
            if (c is '<' or '>' or '&' or '\u2028' or '\u2029')
            {
                text.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                text.Append(c);
            }
        }
        return text.ToString();
    }

    private static readonly char[] EscapedInScript = ['<', '>', '&', '\u2028', '\u2029'];

    // Letters as they are, not as character references; Text escapes what could end the script.
    private static readonly JsonSerializerOptions s_readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonObject? Reference(string? id) => id is null ? null : new JsonObject { ["@id"] = id };

    /// <summary>
    /// A string URL made absolute on the origin. Empty and whitespace-only strings are left as they are, for
    /// <see cref="Compact"/> to drop; any other value stays as it is too.
    /// </summary>
    private static void AbsoluteUrl(JsonObject node, string property, string origin)
    {
        if (node[property] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            return;
        }
        var text = value.TryGetValue<string>(out var own) ? own : JsonNode.Parse(value.ToJsonString())!.GetValue<string>();
        var clean = Stega.Clean(text);
        if (!string.IsNullOrWhiteSpace(clean))
        {
            node[property] = SiteAddress.Absolute(clean, origin);
        }
    }

    private static string? Instant(DateTimeOffset? at) => at?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    /// <summary>A value without stega marks and without what is empty; null when nothing is left of it.</summary>
    private static JsonNode? Compact(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject node:
                var kept = new JsonObject();
                foreach (var (key, item) in node)
                {
                    if (Compact(item) is { } part)
                    {
                        kept[key] = part;
                    }
                }
                return kept.Any(p => p.Key != "@type") ? kept : null;
            case JsonArray list:
                var items = list.Select(Compact).Where(i => i is not null).ToArray();
                return items.Length > 0 ? new JsonArray(items) : null;
            case JsonValue scalar when scalar.TryGetValue<DateTimeOffset>(out var at) && !scalar.TryGetValue<string>(out _):
                // An entry's own time (Page.PublishedAt), written as the Query API writes one.
                return JsonValue.Create(Instant(at));
            case JsonValue scalar when scalar.GetValueKind() == JsonValueKind.String:
                var text = scalar.TryGetValue<string>(out var own) ? Stega.Clean(own) : JsonNode.Parse(scalar.ToJsonString())!.GetValue<string>();
                return string.IsNullOrWhiteSpace(text) ? null : JsonValue.Create(text);
            case JsonValue scalar when scalar.TryGetValue<double>(out var number) && !double.IsFinite(number):
                return null;
            default:
                return value?.DeepClone();
        }
    }

    /// <summary>The nodes so far, at most one per id.</summary>
    private sealed class Graph
    {
        public List<JsonObject> Nodes { get; } = [];

        /// <summary>Adds a node, or merges it into the one with its id; null for one that is empty or has no type.</summary>
        public JsonObject? Add(JsonObject? input, Func<JsonObject, string>? otherwise = null)
        {
            if (Compact(input) is not JsonObject node || node["@type"] is null)
            {
                return null;
            }
            var id = node["@id"]?.ToString() ?? otherwise?.Invoke(node);
            if (Find(id) is { } same)
            {
                foreach (var (key, value) in node)
                {
                    same[key] = value?.DeepClone();
                }
                return same;
            }
            if (id is not null)
            {
                node["@id"] = id;
            }
            Nodes.Add(node);
            return node;
        }

        /// <summary>An id for a node that has none, from its type: <c>{url}#article</c>, then <c>{url}#article-2</c>.</summary>
        public Func<JsonObject, string> UniqueId(string url) => node =>
        {
            var type = node["@type"] is JsonArray types ? types[0]?.ToString() : node["@type"]?.ToString();
            var id = $"{url}#{type?.ToLowerInvariant()}";
            var unique = id;
            for (var n = 2; Find(unique) is not null; n++)
            {
                unique = string.Create(CultureInfo.InvariantCulture, $"{id}-{n}");
            }
            return unique;
        };

        private JsonObject? Find(string? id) => id is null ? null : Nodes.Find(n => n["@id"]?.ToString() == id);
    }
}
