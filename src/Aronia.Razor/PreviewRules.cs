using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Aronia.Content;

namespace Aronia.Razor;

/// <summary>
/// The rules of preview's server half (docs/spec/07-frontend.md#preview): which cookie holds which slot's token, how a
/// request names its slot and locale, and what a redirect may go to. Written twice, on purpose: here and in
/// <c>@aronia-cms/preview</c>'s <c>server.ts</c>, which both run <c>tests/fixtures/preview/cases.json</c>.
/// </summary>
internal static partial class PreviewRules
{
    public const string Path = "/__aronia/preview";
    public const string Cookie = "aronia_preview";
    public const string AdminCookie = "aronia_preview_admin";
    public const string SlotCookie = "aronia_preview_slot";
    public const string SlotHeader = "aronia-preview-slot";
    public const string SlotParameter = "aronia_slot";
    public const string LocaleHeader = "aronia-preview-locale";
    public const string LocaleParameter = "aronia_locale";

    /// <summary>
    /// How many slots' cookies a browser keeps on the site: entering one more expires the oldest. Sixteen is five admin
    /// tabs comparing at once (three slots each) in about 2.2 KB of the <c>Cookie</c> header (07, "Slots").
    /// </summary>
    public const int MaxSlots = 16;

    public static string SlotTokenCookie(string slot) => "aronia_preview_s_" + slot;

    public static string SlotAdminCookie(string slot) => "aronia_preview_admin_s_" + slot;

    [GeneratedRegex(@"\Aarp_[A-Za-z0-9_-]{8,200}\z")]
    private static partial Regex Token { get; }

    [GeneratedRegex(@"\A[A-Za-z0-9]{8,32}\z")]
    private static partial Regex Slot { get; }

    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,35}\z")]
    private static partial Regex Locale { get; }

    public static bool IsToken(string? value) => value is not null && Token.IsMatch(value);

    public static bool IsSlot(string? value) => value is not null && Slot.IsMatch(value);

    public static bool IsLocale(string? value) => value is not null && Locale.IsMatch(value);

    /// <summary>An origin as the browser writes it, or null for anything else (a path, user info, another scheme).</summary>
    public static string? NormalizeOrigin(string? value) =>
        value is { Length: > 0 and <= 512 } && RequestUrl.TryParse(value, out var uri) && OriginOf(uri) is { } origin &&
        (value.EndsWith('/') ? value[..^1] : value) == origin ? origin : null;

    /// <summary>An http(s) URL's origin as a browser serializes it, or null.</summary>
    public static string? OriginOf(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("https" or "http") || uri.IdnHost.Length == 0)
        {
            return null;
        }
        var host = uri.HostNameType == UriHostNameType.IPv6 && !uri.IdnHost.StartsWith('[') ? $"[{uri.IdnHost}]" : uri.IdnHost.ToLowerInvariant();
        return uri.IsDefaultPort ? $"{uri.Scheme}://{host}" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{uri.Scheme}://{host}:{uri.Port}");
    }

    /// <summary>
    /// A same-origin relative path to redirect to: one leading <c>/</c>, no scheme, host, backslash, control character or dot segment
    /// (<see cref="IsLocalPath"/>); else <c>/</c>.
    /// </summary>
    public static string SafeRedirectPath(string? value) => value is { Length: <= 2048 } && IsLocalPath(value) ? value : "/";

    /// <summary>
    /// Whether a text is a path on whatever origin it is read against, and stays one when a URL parser normalizes it: a dot segment
    /// (<c>.</c>, <c>..</c>, their <c>%2e</c> forms) is taken out there, which leaves <c>//host</c> of <c>/.//host</c>. No page has one.
    /// </summary>
    internal static bool IsLocalPath(string value) =>
        value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal) && !value.Any(c => c is '\\' or < ' ' or '\u007f') &&
        !value.Split('?', '#')[0].Split('/').Any(s => s.Replace("%2e", ".", StringComparison.OrdinalIgnoreCase) is "." or "..");

    /// <summary>A same-origin path (else <c>/</c>) with a query parameter set (and any it had by that name removed).</summary>
    public static string WithParameter(string path, string name, string value)
    {
        path = IsLocalPath(path) ? path : "/";
        var hash = path.IndexOf('#', StringComparison.Ordinal);
        var fragment = hash < 0 ? "" : path[hash..];
        var rest = hash < 0 ? path : path[..hash];
        var mark = rest.IndexOf('?', StringComparison.Ordinal);
        var kept = mark < 0 ? [] : rest[(mark + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p => p != name && !p.StartsWith(name + "=", StringComparison.Ordinal));
        return $"{(mark < 0 ? rest : rest[..mark])}?{string.Join('&', [.. kept, $"{name}={Uri.EscapeDataString(value)}"])}{fragment}";
    }

    /// <summary>The cookies of a <c>Cookie</c> header, in its order (a browser sends a path's oldest first).</summary>
    public static IEnumerable<(string Name, string Value)> Cookies(string? header)
    {
        foreach (var part in (header ?? "").Split(';'))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                yield return (part[..eq].Trim(), part[(eq + 1)..].Trim());
            }
        }
    }

    public static string? CookieValue(string? header, string name)
    {
        foreach (var (key, value) in Cookies(header))
        {
            if (key == name)
            {
                return Uri.UnescapeDataString(value);
            }
        }
        return null;
    }

    /// <summary>The slot a request reads: the one it named, else the selector cookie's (when it may be used), if that slot has a token.</summary>
    public static string? SlotFrom(string? cookies, string? named, bool selector)
    {
        var slot = named ?? (selector ? CookieValue(cookies, SlotCookie) : null);
        return IsSlot(slot) && IsToken(CookieValue(cookies, SlotTokenCookie(slot!))) ? slot : null;
    }

    /// <summary>The preview token of a request: its slot's, else the plain cookie's.</summary>
    public static string? TokenFrom(string? cookies, string? named, bool selector)
    {
        var value = CookieValue(cookies, SlotFrom(cookies, named, selector) is { } slot ? SlotTokenCookie(slot) : Cookie);
        return IsToken(value) ? value : null;
    }

    /// <summary>The admin origin the request's preview was entered with.</summary>
    public static string? AdminOriginFrom(string? cookies, string? named, bool selector) =>
        NormalizeOrigin(CookieValue(cookies, SlotFrom(cookies, named, selector) is { } slot ? SlotAdminCookie(slot) : AdminCookie));

    /// <summary>The slot a request names itself: its header, its query parameter, or that parameter on a same-origin <c>Referer</c>.</summary>
    public static string? RequestedSlot(Uri url, Func<string, string?> header) => Requested(url, header, SlotHeader, SlotParameter, IsSlot);

    /// <summary>The locale a preview request names, the same ways (a site with a host per locale).</summary>
    public static string? RequestedLocale(Uri url, Func<string, string?> header) => Requested(url, header, LocaleHeader, LocaleParameter, IsLocale);

    private static string? Requested(Uri url, Func<string, string?> header, string name, string parameter, Func<string?, bool> valid)
    {
        if (header(name) is { } own && valid(own))
        {
            return own;
        }
        if (Parameter(url, parameter) is { } asked && valid(asked))
        {
            return asked;
        }
        return header("Referer") is { } referer && RequestUrl.TryParse(referer, out var from) && OriginOf(from) == OriginOf(url) &&
            Parameter(from, parameter) is { } earlier && valid(earlier) ? earlier : null;
    }

    private static string? Parameter(Uri url, string name)
    {
        var query = url.Query.AsSpan();
        if (query.Length > 0 && query[0] == '?')
        {
            query = query[1..];
        }
        for (var start = 0; start <= query.Length;)
        {
            var rest = query[start..];
            var end = rest.IndexOf('&');
            var segment = end < 0 ? rest : rest[..end];
            if (segment.Length > 0)
            {
                var equals = segment.IndexOf('=');
                var key = equals < 0 ? segment : segment[..equals];
                if (KeyIs(key, name))
                {
                    return Decode(equals < 0 ? ReadOnlySpan<char>.Empty : segment[(equals + 1)..]);
                }
            }
            if (end < 0)
            {
                break;
            }
            start += end + 1;
        }
        return null;
    }

    private static bool KeyIs(ReadOnlySpan<char> key, string name) =>
        key.IndexOfAny('%', '+') < 0 ? key.Equals(name, StringComparison.OrdinalIgnoreCase) : string.Equals(Decode(key), name, StringComparison.OrdinalIgnoreCase);

    private static string Decode(ReadOnlySpan<char> value) =>
        value.IndexOfAny('%', '+') < 0 ? value.ToString() : Uri.UnescapeDataString(value.ToString().Replace('+', ' '));

    /// <summary>
    /// Whether a request may fall back to the selector cookie: a load into a frame, or a browser that doesn't say. Anything
    /// else is the site in a tab of its own, which the admin's frames on the same host name must not put in preview.
    /// </summary>
    public static bool ReadsSelector(Func<string, string?> header) => header("Sec-Fetch-Dest") is null or "iframe" or "frame";

    /// <summary>
    /// Whether a POST comes from this site: another site must not put a browser into a preview of its choosing.
    /// <c>Sec-Fetch-Site</c> decides when the browser sends it, else a sent <c>Origin</c> must name this origin (scheme,
    /// host and port). A proxy's <c>X-Forwarded-Host</c> reaches this only after the host's forwarded headers middleware
    /// has applied it from a trusted proxy, giving <paramref name="url"/> the public origin; the raw header is never
    /// read. A request with neither header isn't a browser's.
    /// </summary>
    public static bool IsSameOriginPost(Uri url, Func<string, string?> header)
    {
        if (header("Sec-Fetch-Site") is { } site)
        {
            return site == "same-origin";
        }
        if (header("Origin") is not { } origin)
        {
            return true;
        }
        if (!RequestUrl.TryParse(origin, out var from) || OriginOf(from) is not { } fromOrigin || OriginOf(url) is not { } urlOrigin)
        {
            return false;
        }
        return fromOrigin == urlOrigin;
    }

    /// <summary>What entering preview sends back: where to go, and the cookies.</summary>
    public static (string Location, IReadOnlyList<string> Cookies) Enter(string? cookies, string token, string? path, string? admin, string? slot, string? locale,
        string? hostAdmin, DateTimeOffset? expires, bool secure)
    {
        var named = NormalizeOrigin(admin);
        var trusted = named is not null && named == hostAdmin ? named : null;
        var slotted = IsSlot(slot) ? slot : null;
        var adminCookie = slotted is null ? AdminCookie : SlotAdminCookie(slotted);
        var target = SafeRedirectPath(path);
        if (IsLocale(locale))
        {
            target = WithParameter(target, LocaleParameter, locale!);
        }
        var set = new List<string>
        {
            Set(slotted is null ? Cookie : SlotTokenCookie(slotted), token, expires, secure),
            trusted is null ? Clear(adminCookie, secure) : Set(adminCookie, trusted, expires, secure),
            slotted is null ? Clear(SlotCookie, secure, httpOnly: false) : Set(SlotCookie, slotted, expires, secure, httpOnly: false),
        };
        if (slotted is not null)
        {
            target = WithParameter(target, SlotParameter, slotted);
            var prefix = SlotTokenCookie("");
            var others = Cookies(cookies).Where(c => c.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(c => c.Name[prefix.Length..])
                .Where(s => IsSlot(s) && s != slotted).Distinct(StringComparer.Ordinal).ToList();
            foreach (var old in others.Take(Math.Max(0, others.Count - (MaxSlots - 1))))
            {
                set.Add(Clear(SlotTokenCookie(old), secure));
                set.Add(Clear(SlotAdminCookie(old), secure));
            }
        }
        return (target, set);
    }

    /// <summary>
    /// Whether a request may leave preview: only the site's own pages link there, so one a browser says comes from another
    /// site (<c>Sec-Fetch-Site: cross-site</c>) doesn't. A browser that doesn't say, an address typed by hand and curl do.
    /// </summary>
    public static bool MayExit(string? fetchSite) => fetchSite != "cross-site";

    /// <summary>What leaving preview sends back: the slot's cookies cleared, or the plain ones.</summary>
    public static (string Location, IReadOnlyList<string> Cookies) Exit(string? path, string? slot, bool secure) => (SafeRedirectPath(path), IsSlot(slot)
        ? [Clear(SlotTokenCookie(slot!), secure), Clear(SlotAdminCookie(slot!), secure), Clear(SlotCookie, secure, httpOnly: false)]
        : [Clear(Cookie, secure), Clear(AdminCookie, secure)]);

    private static string Set(string name, string value, DateTimeOffset? expires, bool secure, bool httpOnly = true) =>
        $"{name}={Uri.EscapeDataString(value)}; Path=/{Flags(secure, httpOnly)}{(expires is { } at ? $"; Expires={at.UtcDateTime:R}" : "")}";

    private static string Clear(string name, bool secure, bool httpOnly = true) => $"{name}=; Path=/{Flags(secure, httpOnly)}; Max-Age=0";

    // A frame on another site gets a cookie only when it is SameSite=None and, in browsers that block third-party ones, Partitioned.
    private static string Flags(bool secure, bool httpOnly) => (httpOnly ? "; HttpOnly" : "") + (secure ? "; Secure; SameSite=None; Partitioned" : "; SameSite=Lax");

    /// <summary>
    /// The bootstrap page's script, the one <c>bootstrapScript</c> in <c>server.ts</c> writes: it posts the link's fragment
    /// (which no server and no log sees) to the route, and leaves the slot for the overlay (in the tab's sessionStorage and the
    /// frame's <c>window.name</c>).
    /// </summary>
    private static readonly (string Script, string Policy) SecureBootstrap = BuildBootstrap(secure: true);
    private static readonly (string Script, string Policy) PlainBootstrap = BuildBootstrap(secure: false);

    public static string BootstrapScript(bool secure) => (secure ? SecureBootstrap : PlainBootstrap).Script;

    /// <summary>The CSP of the bootstrap page, with the hash of its script.</summary>
    public static string BootstrapContentSecurityPolicy(bool secure) => (secure ? SecureBootstrap : PlainBootstrap).Policy;

    private static (string Script, string Policy) BuildBootstrap(bool secure)
    {
        var script = """
            (function(){var h=location.hash,m=/(?:^#|&)token=(arp_[A-Za-z0-9_-]+)/.exec(h),a=/(?:^#|&)admin=([^&]{1,600})/.exec(h),s=/(?:^#|&)slot=([A-Za-z0-9]{8,32})(?:&|$)/.exec(h),t=/(?:^#|&)static=1(?:&|$)/.test(h),r=/(?:^#|&)compare=1(?:&|$)/.test(h);history.replaceState(null,"",location.pathname+location.search);
            var id=s?s[1]:"";if(!id){var c="ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789",b=new Uint8Array(16);crypto.getRandomValues(b);for(var i=0;i<16;i++)id+=c.charAt(b[i]%62);}
            if(!m){document.body.textContent="This preview link has no token.";return;}
            var q=new URLSearchParams(location.search),l=q.get("locale")||"";if(!/^[A-Za-z0-9-]{1,35}$/.test(l))l="";
            var st=JSON.stringify(t?{slot:id,secure:%SECURE%,locale:l||null,static:true}:r?{slot:id,secure:%SECURE%,locale:l||null,compare:true}:{slot:id,secure:%SECURE%,locale:l||null});try{sessionStorage.setItem("aronia:preview",st);}catch(e){}
            try{var w=window.name;if(!w||w.indexOf("aronia:preview=")===0)window.name="aronia:preview="+st;}catch(e){}
            var f=document.createElement("form");f.method="post";f.action="/__aronia/preview";
            var o="";try{o=a?decodeURIComponent(a[1]):"";}catch(e){}
            [["token",m[1]],["admin",o],["slot",id],["path",q.get("path")||"/"],["locale",l]].forEach(function(p){var i=document.createElement("input");i.type="hidden";i.name=p[0];i.value=p[1];f.appendChild(i);});
            document.body.appendChild(f);f.submit();})();
            """.ReplaceLineEndings("").Replace("%SECURE%", secure ? "true" : "false", StringComparison.Ordinal);
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        return (script, $"default-src 'none'; script-src 'sha256-{hash}'; form-action 'self'");
    }

    /// <summary>The bootstrap page around the script.</summary>
    public static string BootstrapPage(string script) =>
        $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"robots\" content=\"noindex\"><title>Opening preview…</title></head><body><p>Opening preview…</p><script>{script}</script></body></html>";

    private const string Hex = "0123456789ABCDEF";

    /// <summary>A path or URL as a header carries it: characters outside ASCII percent-encoded.</summary>
    public static string Ascii(string location)
    {
        if (location.All(char.IsAscii))
        {
            return location;
        }
        var builder = new StringBuilder(location.Length);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var rune in location.EnumerateRunes())
        {
            if (rune.Value <= 0x7F)
            {
                builder.Append((char)rune.Value);
                continue;
            }
            var length = rune.EncodeToUtf8(utf8);
            for (var i = 0; i < length; i++)
            {
                builder.Append('%').Append(Hex[utf8[i] >> 4]).Append(Hex[utf8[i] & 0xF]);
            }
        }
        return builder.ToString();
    }
}
