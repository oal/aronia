using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Operations.Entries;

/// <summary>
/// Where a site and the CMS share an address in this environment (docs/spec/03-content-model.md#reserved-addresses-m19). The
/// host answers it from its configuration; without one nothing is shared.
/// </summary>
public interface ISharedAddresses
{
    /// <summary>What the site's pages in a locale share with the CMS, or null when the CMS has an address of its own.</summary>
    SharedAddress? Of(string siteId, string locale);
}

/// <summary>
/// An address the site and the CMS share: its host name, or null where the host serves both and no host name is configured.
/// </summary>
/// <param name="Rendered">Whether the host renders the site itself, so its health checks are there too; a proxy in front of another front end leaves them out.</param>
public sealed record SharedAddress(string? HostName, bool Rendered);

/// <summary>
/// The addresses a page or a manual redirect can't have: the CMS's, where the site and the CMS share a host name, and the
/// front end's on every site. Compared as served, so <c>/nb/admin</c> is free.
/// </summary>
public static class ReservedAddresses
{
    /// <summary>The front end's own, on every site: preview's routes, and a Razor site's images and health checks.</summary>
    public const string FrontEnd = "__aronia";

    /// <summary>The CMS's first path segments.</summary>
    public static IReadOnlyList<string> Cms { get; } = ["admin", "api", "auth", "oauth", "mcp", ".well-known"];

    /// <summary>The health checks', where the host renders the site itself.</summary>
    public const string Health = "health";

    private static readonly IReadOnlyList<string> Host = [.. Cms, Health];

    private static IReadOnlyList<string> Of(SharedAddress? shared) => shared is null ? [] : shared.Rendered ? Host : Cms;

    /// <summary>The reserved address a path is at or below (<c>/admin</c>), or null when a page may have the path.</summary>
    public static string? Find(string path, SharedAddress? shared)
    {
        ArgumentNullException.ThrowIfNull(path);
        var rest = path.AsSpan().TrimStart('/');
        var end = rest.IndexOf('/');
        var first = end < 0 ? rest : rest[..end];
        if (first.Equals(FrontEnd, StringComparison.OrdinalIgnoreCase))
        {
            return "/" + FrontEnd;
        }
        foreach (var segment in Of(shared))
        {
            if (first.Equals(segment, StringComparison.OrdinalIgnoreCase))
            {
                return "/" + segment;
            }
        }
        return null;
    }

    /// <summary>The reserved first segments in a site's locale.</summary>
    internal static IReadOnlyList<string> Segments(OperationContext ctx, string siteId, string locale) =>
        [.. Of(ctx.SharedAddresses?.Of(siteId, locale)), FrontEnd];

    /// <summary>Which sites share an address with the CMS, and the pages published at one that is reserved now.</summary>
    internal static async ValueTask<AddressStatus> StatusAsync(OperationContext ctx, CancellationToken ct)
    {
        var shared = new List<SharedSite>();
        var pages = new List<ReservedPage>();
        foreach (var site in ctx.Registry.ServedSites.Where(s => ctx.Actor.ReadsSite(s.Id)))
        {
            shared.AddRange(site.Locales.Select(l => (Locale: l, Shared: ctx.SharedAddresses?.Of(site.Id, l))).Where(l => l.Shared is not null)
                .GroupBy(l => l.Shared!.HostName, l => l.Locale).Select(g => new SharedSite(site.Id, g.Key, [.. g])));
            foreach (var locale in site.Locales)
            {
                if (pages.Count == AddressStatus.Limit)
                {
                    break;
                }
                var found = await ctx.Content.FindPagesUnderAsync(site.Id, locale, Segments(ctx, site.Id, locale), AddressStatus.Limit - pages.Count, ct).ConfigureAwait(false);
                pages.AddRange(found.Select(p => new ReservedPage(p.Entry, site.Id, locale, p.Path, Find(p.Path, ctx.SharedAddresses?.Of(site.Id, locale))!)));
            }
        }
        return new AddressStatus(shared, pages);
    }

    /// <summary>The refusal of a path in a site's locale (<c>validation</c>/<c>addressReserved</c>), or null when it is free.</summary>
    internal static ProblemException? Check(OperationContext ctx, RouteRow route, Guid entry, string pointer, string? cause = null)
    {
        var shared = ctx.SharedAddresses?.Of(route.SiteId, route.Locale);
        if (Find(route.Path, shared) is not { } reserved)
        {
            return null;
        }
        var frontEnd = reserved == "/" + FrontEnd;
        var why = frontEnd ? "which belongs to the site's front end"
            : shared!.HostName is { } host ? $"which belongs to the CMS: it shares the host name {host} with the site"
            : "which belongs to the CMS: it shares its address with the site here";
        var extensions = new JsonObject
        {
            ["path"] = route.Path,
            ["reserved"] = reserved,
            ["site"] = route.SiteId,
            ["locale"] = route.Locale,
            ["entry"] = entry.ToString(),
        };
        if (!frontEnd && shared!.HostName is { } name)
        {
            extensions["sharedHostName"] = name;
        }
        return Routing.InSite(route.SiteId, Fail.Validation(ValidationReason.AddressReserved, "The address is reserved",
            $"{cause ?? $"'{entry}' would be at"} '{route.Path}' in '{route.SiteId}' ({route.Locale}), {why}.",
            frontEnd ? "Choose another address." : "Choose another address, or give the CMS a host name of its own (Aronia:Admin:Origin and Aronia:Identity:Issuer).",
            [new ProblemError(pointer, "addressReserved", $"'{route.Path}' is reserved") { Entry = entry, Locale = pointer == "/fields/slug" ? route.Locale : null }],
            extensions: extensions));
    }
}
