using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Content;

/// <summary>
/// Which served site a URL belongs to, by its host: the site's origin or one of its aliases (the host's
/// <c>Aronia:Sites:{site}:Origin</c> and <c>:Aliases</c>, docs/adr/0029-site-host-names-in-configuration.md).
/// </summary>
public interface IUrlSites
{
    /// <summary>The served site whose origin or aliases match the URL, or null.</summary>
    SiteDefinition? Find(Uri url);

    /// <summary>A site's address as this environment configures it (<c>sites.list</c>): no origin and no aliases when none are configured.</summary>
    SiteAddress AddressOf(string siteId) => new(null, [], false);
}

/// <summary>
/// Where a site is public in this environment: its origin (<c>https://www.example.com</c>, or null), the other host names
/// it answers on (which redirect to the origin), and whether search engines may index it.
/// </summary>
public sealed record SiteAddress(string? Origin, IReadOnlyList<string> Aliases, bool Indexable);

/// <summary>
/// Paths and URLs where operation input names an entry (docs/spec/06-api.md): <c>/docs/routes</c>,
/// <c>docs:/en/routes</c> or <c>https://example.com/docs/routes</c> become the id of the page published there, before
/// the input is bound, so every surface (HTTP, MCP, the CLI) takes them. A bare path is looked up in each served site
/// (it must match in exactly one); a site's path in that site; a URL in the site whose origin or aliases name its host. Only published routes
/// count.
/// </summary>
public static class EntryAliases
{
    /// <summary>Whether a reference is written as a path or URL rather than an id.</summary>
    public static bool IsAlias(string text) =>
        text.StartsWith('/') || text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || SitePath(text) is not null;

    /// <summary><c>main:/en/news</c>: a site id, a colon and a path.</summary>
    private static (string Site, string Path)? SitePath(string text)
    {
        var colon = text.IndexOf(":/", StringComparison.Ordinal);
        return colon > 0 && text[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && char.IsAsciiLetter(text[0]) &&
               !text.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? (text[..colon], text[(colon + 1)..])
            : null;
    }

    public static async ValueTask ResolveAsync(IStorage storage, SchemaRegistry registry, IUrlSites? hosts, JsonElement schema, JsonObject input, CancellationToken ct)
    {
        var aliases = InputBinding.EntryRefs(schema, input).Where(r => IsAlias(r.Text)).ToList();
        if (aliases.Count == 0)
        {
            return;
        }
        await using var session = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        foreach (var (text, replace) in aliases)
        {
            replace((await ResolveAsync(session.Content, registry, hosts, text, ct).ConfigureAwait(false)).ToString());
        }
    }

    private static async ValueTask<Guid> ResolveAsync(IContentStore content, SchemaRegistry registry, IUrlSites? hosts, string text, CancellationToken ct)
    {
        IReadOnlyList<SiteDefinition> sites = registry.ServedSites;
        var path = text;
        if (SitePath(text) is var (siteId, sitePath))
        {
            sites = [registry.FindServedSite(siteId) ?? throw Fail.Usage(UsageReason.BadRef, $"This host serves no site '{siteId}', so '{text}' names no entry.",
                $"The sites are: {string.Join(", ", registry.ServedSites.Select(s => s.Id))}.")];
            path = sitePath;
        }
        else if (!text.StartsWith('/'))
        {
            if (!Uri.TryCreate(text, UriKind.Absolute, out var url))
            {
                throw Fail.Usage(UsageReason.BadRef, $"'{text}' isn't a URL.", "Name the entry by its id, its path (/docs/routes) or its full URL.");
            }
            var site = hosts?.Find(url) ?? (sites.Count == 1 ? sites[0] : null)
                ?? throw Fail.Usage(UsageReason.BadRef, $"No site of this host answers on '{url.Authority}', so '{text}' names no entry.",
                    "Use the entry's id or path, or configure the site's origin (Aronia:Sites:{site}:Origin) or aliases.");
            sites = [site];
            path = Uri.UnescapeDataString(url.AbsolutePath);
        }
        var normalized = RoutePaths.Normalize(path) ?? path;
        var found = new List<(string Site, Guid Entry)>();
        foreach (var site in sites)
        {
            var holder = (await content.FindRouteHoldersAsync(site.Id, site.LocaleOfPath(normalized), normalized, ct).ConfigureAwait(false)).FirstOrDefault();
            if (holder is not null)
            {
                found.Add((site.Id, holder.EntryId));
            }
        }
        return found.Count switch
        {
            1 => found[0].Entry,
            0 => throw Fail.NotFound(NotFoundReason.Route, $"No page is published at '{text}'.", "Use the entry's id, or the path of a published page."),
            _ => throw Fail.Usage(UsageReason.BadRef, $"'{text}' is a page in several sites ({string.Join(", ", found.Select(f => f.Site))}).",
                "Use the page's full URL, or its id."),
        };
    }
}
