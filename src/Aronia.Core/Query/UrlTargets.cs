using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Problems;
using Aronia.Schema;

namespace Aronia.Query;

/// <summary>
/// Where <c>resolve.url</c> (<c>GET /resolve?url=</c>, and a batch's <c>resolveUrl</c>) reads: the served site the URL's
/// host names, the path and (with a host per locale) the locale to resolve, or on an alias the redirect to the origin.
/// </summary>
/// <param name="Site">The site the host names.</param>
/// <param name="Path">The URL's path, matched decoded as a URL path (a <c>+</c> stays a <c>+</c>).</param>
/// <param name="Locale">The locale the host names (a host per locale), or null.</param>
/// <param name="Redirect">On an alias, the answer: <c>{ kind: "redirect", location, status: 308 }</c> to the same path and query on the origin.</param>
public sealed record UrlTarget(SiteDefinition Site, RequestedPath Path, string? Locale, JsonObject? Redirect);

/// <summary>Finds a <see cref="UrlTarget"/>: the one rule <c>resolve.url</c> and a batch's <c>resolveUrl</c> share.</summary>
public static class UrlTargets
{
    /// <summary>
    /// The target of <paramref name="text"/>, an absolute http or https URL: <c>usage</c>/<c>badInput</c> for anything else,
    /// <c>not_found</c>/<c>host</c> for a host no served site has (or, with a host per locale, no locale's).
    /// </summary>
    public static UrlTarget Match(IUrlSites? sites, string? text)
    {
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.HostNameType == UriHostNameType.Unknown)
        {
            throw Fail.Usage(UsageReason.BadInput, "url must be an absolute http or https URL.", "Send ?url=https://www.example.com/en/hello (URL-encoded), or resolve by path with sites/{site}/resolve.",
                [new ProblemError("/url", "badInput", text is null ? "missing" : "not an absolute http(s) URL")]);
        }
        if (sites?.Match(url) is not { } match)
        {
            throw Fail.NotFound(NotFoundReason.Host,
                sites?.Configured == true ? $"No site served here has the host '{url.Authority}' as its origin or an alias." : "No site has an origin configured, and this host serves more than one site.",
                "Set the site's origin or aliases (Aronia:Sites:{site}:Origin, :Aliases), or resolve by path with sites/{site}/resolve.");
        }
        if (!match.Site.PathsNameLocale && match.Locale is null)
        {
            // A host per locale: only a locale's origin or alias says which locale the path is in.
            throw Fail.NotFound(NotFoundReason.Host, $"'{match.Site.Id}' serves each locale on its own host, and no locale's origin or alias here is '{url.Authority}'.",
                $"Set Aronia:Sites:{match.Site.Id}:Locales:{{locale}}:Origin, or resolve by path with sites/{match.Site.Id}/resolve?locale=.");
        }
        JsonObject? redirect = null;
        var address = sites!.AddressOf(match.Site.Id);
        if (match.Alias && (match.Locale is not null ? address.OriginOf(match.Locale) : address.Origin) is { } origin)
        {
            // An alias answers with the origin (its locale's, with a host per locale): the same path and query there,
            // permanently (the method kept).
            redirect = new JsonObject { ["kind"] = "redirect", ["location"] = origin + RequestedPath.PathAndQuery(url), ["status"] = 308 };
            if (match.Locale is not null)
            {
                redirect["locale"] = match.Locale;
            }
        }
        return new UrlTarget(match.Site, RequestedPath.OfUrl(url), match.Locale, redirect);
    }
}
