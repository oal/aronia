using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Aronia.Razor;

/// <summary>
/// What a site's pages may load beyond the site itself, each a list of CSP sources: an origin (<c>https://plausible.io</c>), a
/// scheme (<c>https:</c>) or, for an inline script, its hash (<c>'sha256-…'</c>). Nothing has to be listed for what Aronia adds.
/// </summary>
public sealed class ContentSecurity
{
    /// <summary>Scripts. One that sends something home often needs its origin in <see cref="Connect"/> too.</summary>
    public IReadOnlyList<string> Scripts { get; init; } = [];

    /// <summary>Stylesheets.</summary>
    public IReadOnlyList<string> Styles { get; init; } = [];

    /// <summary>Images, beside the site's own, <c>data:</c> and anything over https.</summary>
    public IReadOnlyList<string> Images { get; init; } = [];

    /// <summary>Video and audio, beside the site's own and anything over https.</summary>
    public IReadOnlyList<string> Media { get; init; } = [];

    /// <summary>Fonts.</summary>
    public IReadOnlyList<string> Fonts { get; init; } = [];

    /// <summary>What scripts may fetch, or open a socket to.</summary>
    public IReadOnlyList<string> Connect { get; init; } = [];

    /// <summary>Pages shown in an <c>&lt;iframe&gt;</c>: a video player, a map.</summary>
    public IReadOnlyList<string> Frames { get; init; } = [];

    /// <summary>Where forms may be sent.</summary>
    public IReadOnlyList<string> Forms { get; init; } = [];
}

/// <summary>
/// The headers that say what a page may load and who may frame it (docs/spec/09-security.md#a-sites-pages). The rule is written in
/// TypeScript too (<c>packages/client/src/security.ts</c>); both run <c>tests/fixtures/security/cases.json</c>.
/// </summary>
internal static partial class SiteHeaders
{
    /// <summary>
    /// The page's policy, without <c>frame-ancestors</c> (<see cref="Write"/> adds it). <paramref name="development"/> also allows inline and
    /// evaluated scripts, sockets, and images over plain http, as hot reload needs.
    /// </summary>
    public static string Policy(ContentSecurity allow, bool development)
    {
        // A hash or a nonce turns 'unsafe-inline' off, so development has none. Inline styles stay allowed: a focal point is a style
        // attribute, and the preview's overlay brings a style element.
        var scripts = development ? Checked(allow.Scripts).Where(s => !s.StartsWith("'sha", StringComparison.Ordinal) && !s.StartsWith("'nonce-", StringComparison.Ordinal)) : Checked(allow.Scripts);
        (string Name, IEnumerable<string> Sources)[] directives =
        [
            ("default-src", ["'self'"]),
            ("script-src", ["'self'", .. development ? ["'unsafe-inline'", "'unsafe-eval'"] : Array.Empty<string>(), .. scripts]),
            ("style-src", ["'self'", "'unsafe-inline'", .. Checked(allow.Styles)]),
            ("img-src", ["'self'", "data:", "https:", .. development ? ["http:"] : Array.Empty<string>(), .. Checked(allow.Images)]),
            ("media-src", ["'self'", "https:", .. development ? ["http:"] : Array.Empty<string>(), .. Checked(allow.Media)]),
            ("font-src", ["'self'", "data:", .. Checked(allow.Fonts)]),
            ("connect-src", ["'self'", .. development ? ["ws:", "wss:"] : Array.Empty<string>(), .. Checked(allow.Connect)]),
            ("frame-src", ["'self'", .. Checked(allow.Frames)]),
            .. development ? [("worker-src", ["'self'", "blob:"])] : Array.Empty<(string, IEnumerable<string>)>(),
            ("object-src", ["'none'"]),
            ("base-uri", ["'self'"]),
            ("form-action", ["'self'", .. Checked(allow.Forms)]),
        ];
        return string.Join("; ", directives.Select(d => $"{d.Name} {string.Join(' ', d.Sources)}"));
    }

    /// <summary>
    /// A source with a space, a comma or a semicolon would be read as something else, <c>'none'</c> as nothing beside the site itself, and a
    /// header can't carry what isn't ASCII, so they are refused at startup.
    /// </summary>
    public static IReadOnlyList<string> Checked(IReadOnlyList<string> sources) =>
        sources.FirstOrDefault(s => !Source().IsMatch(s)) is { } wrong
            ? throw new InvalidOperationException($"\"{wrong}\" isn't one source of a Content-Security-Policy: list each on its own, such as \"https://example.com\", with a host name's other letters than a-z in its xn-- form.")
            : sources;

    /// <summary>
    /// Puts the protective headers on an answer. A header the app set stays: its own policy only gets <c>frame-ancestors</c>, when it has none.
    /// </summary>
    /// <param name="headers">The answer's.</param>
    /// <param name="html">Whether it is a page.</param>
    /// <param name="policy">The page's policy; without one only who may frame it is said.</param>
    /// <param name="frameAncestors">Who may frame the page beside the site itself (<see cref="RazorSiteOptions.FrameAncestors"/>).</param>
    /// <param name="admin">The admin's origin when the page is in its preview pane, and the host confirmed it.</param>
    public static void Write(IHeaderDictionary headers, bool html, string? policy, IReadOnlyList<string> frameAncestors, string? admin)
    {
        if (headers.XContentTypeOptions.Count == 0)
        {
            headers.XContentTypeOptions = "nosniff";
        }
        if (!headers.ContainsKey("Referrer-Policy"))
        {
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        }
        if (!html)
        {
            return;
        }
        var own = headers.ContentSecurityPolicy.Count > 0 ? headers.ContentSecurityPolicy.ToString() : policy ?? "";
        if (!FrameAncestors().IsMatch(own))
        {
            string[] others = admin is null ? [.. frameAncestors] : [.. frameAncestors, admin];
            var ancestors = string.Join(' ', ["frame-ancestors 'self'", .. others]);
            headers.ContentSecurityPolicy = string.IsNullOrWhiteSpace(own) ? ancestors : $"{own.TrimEnd(';', ' ')}; {ancestors}";
            if (others.Length > 0)
            {
                // A form's antiforgery token asks for it. It can't name another origin, and would keep them out in browsers that read it.
                headers.Remove("X-Frame-Options");
            }
        }
        if (admin is not null)
        {
            // Nor when the app's own frame-ancestors names the admin.
            headers.Remove("X-Frame-Options");
        }
    }

    [GeneratedRegex(@"^(?!'(?i:none)'\z)(?:(?![;,])[!-~])+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Source();

    [GeneratedRegex(@"(?:^|[;,])\s*frame-ancestors(?:\s|[;,]|\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FrameAncestors();
}
