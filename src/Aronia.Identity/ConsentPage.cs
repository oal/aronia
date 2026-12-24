using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Aronia.Localization;
using Aronia.Operations;

namespace Aronia.Identity;

/// <summary>
/// The bare consent page (v0; the full consent and connections pages are v1): server-rendered with no script, a strict
/// Content-Security-Policy (the host's stylesheet, no inline style, images from the host (the product mark) and over https for the client's logo, forms only
/// to itself and the redirect URI's origin, no framing), the client's name and host (punycode, invisible characters
/// stripped), the redirect URI's host with a warning when it is a loopback address, a checkbox per scope the user's
/// grants allow (<c>content:read</c> required), and approve or deny.
/// </summary>
internal static class ConsentPage
{
    public static async Task RenderAsync(HttpContext context, PendingConsent pending)
    {
        var t = PageText.Of(context, pending.User);
        var hasAccess = pending.HasAccess;
        var request = pending.Request;
        var client = request.Client;
        var device = request.Device is not null;
        var redirect = device ? null : new Uri(request.RedirectUri);
        var loopback = redirect is not null && redirect.Scheme == Uri.UriSchemeHttp && ClientMetadataResolver.IsLoopbackHost(redirect.Host);
        var html = new StringBuilder();
        html.Append("<h1>");
        if (client.LogoUri is { } logo)
        {
            html.Append($"<img src=\"{E(logo)}\" alt=\"\">");
        }
        html.Append(t.Html("Consent.Title", E(client.Name))).Append("</h1>");
        // Where the name comes from: a metadata document at the client's own address vouches for it; a client that
        // registered itself here is only what it says it is (its host is where it redirects).
        var user = $"<strong>{E(pending.User.Name ?? pending.User.Id)}</strong>" +
            (pending.User.Email is { } email && email != pending.User.Name ? $" ({E(email)})" : "");
        var key = (client.Registered ? "Consent.Registered" : "Consent.From") + (request.FirstParty ? "Terminal" : "Agent");
        html.Append("<p>").Append(t.Html(key, $"<strong>{E(client.Name)}</strong>", $"<span class=\"host\">{E(client.Host)}</span>", user)).Append("</p>");
        if (device)
        {
            html.Append("<p>").Append(t.Html("Consent.DeviceCode", $"<strong class=\"host\">{E(request.UserCode)}</strong>", "<span class=\"host\">aronia login</span>")).Append("</p>");
        }
        else
        {
            html.Append("<p>").Append(t.Html("Consent.After", $"<span class=\"host\">{E(redirect!.Authority)}</span>")).Append("</p>");
        }
        if (loopback)
        {
            html.Append("<p class=\"warn\">").Append(t.Html("Consent.Loopback", E(client.Name))).Append("</p>");
        }
        if (!hasAccess)
        {
            html.Append("<p class=\"warn\">").Append(t.Html("Consent.NoRole", $"<span class=\"host\">{E(pending.User.Id)}</span>")).Append("</p>");
        }
        if (hasAccess && pending.SignInAgain.Count > 0)
        {
            html.Append("<p class=\"warn\" data-sign-in-again>").Append(t.Html("Consent.SignInAgain", E(string.Join(", ", pending.SignInAgain)))).Append("</p>");
        }
        if (hasAccess && pending.RemovedProviders.Count > 0)
        {
            html.Append("<p class=\"warn\" data-provider-removed>").Append(t.Html("Consent.ProviderRemoved", E(string.Join(", ", pending.RemovedProviders)))).Append("</p>");
        }
        html.Append("<form method=\"post\" action=\"").Append(E($"{context.Request.PathBase}/oauth/consent")).Append("\">");
        html.Append($"<input type=\"hidden\" name=\"request\" value=\"{pending.Id}\"><input type=\"hidden\" name=\"csrf\" value=\"{E(pending.Csrf)}\">");
        if (hasAccess)
        {
            html.Append($"<p>{E(t["Consent.MayDo"])}</p>");
            foreach (var scope in pending.Offered)
            {
                var required = scope == Scopes.ContentRead;
                html.Append($"<label><input type=\"checkbox\" name=\"scope\" value=\"{E(scope)}\" checked{(required ? " disabled" : "")}> {E(ScopeText(t, scope))} <small>{E(scope)}</small></label>");
            }
            html.Append($"<p><small>{E(t["Consent.Changeset"])}</small></p>");
            html.Append($"<button class=\"primary\" type=\"submit\" name=\"decision\" value=\"approve\">{E(t["Consent.Approve"])}</button>");
        }
        html.Append($"<button type=\"submit\" name=\"decision\" value=\"deny\">{E(t["Consent.Deny"])}</button></form>");
        await AuthPage.WriteAsync(context, t, t.Format("Consent.PageTitle", client.Name), html.ToString(), 200, redirect is null ? null : $"{redirect.Scheme}://{redirect.Authority}")
            .ConfigureAwait(false);
    }

    /// <summary>What a scope lets the app do, in the page's language (the scope itself when the host's text doesn't know it).</summary>
    private static string ScopeText(PageText t, string scope) => HostText.Find("Scope." + scope, t.Language) ?? scope;

    /// <summary>The device page: a field for the code the terminal shows (filled in from the link's <c>user_code</c>), and an error when the last one wasn't good.</summary>
    public static async Task DeviceAsync(HttpContext context, string csrf, string? userCode, string? error, int status)
    {
        var t = PageText.Of(context);
        var html = new StringBuilder($"<h1>{E(t["Device.Title"])}</h1>");
        html.Append("<p>").Append(t.Html("Device.Lede", "<span class=\"host\">aronia login --device</span>")).Append("</p>");
        if (error is not null)
        {
            html.Append($"<p class=\"warn\">{E(error)}</p>");
        }
        html.Append("<form method=\"post\" action=\"").Append(E($"{context.Request.PathBase}/oauth/device")).Append("\">");
        html.Append($"<input type=\"hidden\" name=\"csrf\" value=\"{E(csrf)}\">");
        html.Append($"<label>{E(t["Device.Code"])} <input type=\"text\" name=\"user_code\" value=\"{E(userCode)}\" autocomplete=\"off\" autocapitalize=\"characters\" spellcheck=\"false\" required></label>");
        html.Append($"<button class=\"primary\" type=\"submit\">{E(t["Device.Continue"])}</button></form>");
        await AuthPage.WriteAsync(context, t, t["Device.Title"], html.ToString(), status, null).ConfigureAwait(false);
    }

    /// <summary>An error page in the language of the browser (titles and messages are keys of the host's text).</summary>
    public static Task ErrorAsync(HttpContext context, string titleKey, string messageKey, int status)
    {
        var t = PageText.Of(context);
        return AuthPage.ErrorAsync(context, t, t[titleKey], t[messageKey], status);
    }

    private static string E(string? value) => IdentityEndpoints.Encode(value);
}

/// <summary>
/// The layout and hardening every server-rendered auth page shares (the sign-in, consent, invitation and recovery pages):
/// no-store, no framing (<c>frame-ancestors 'none'</c> and <c>X-Frame-Options</c>), <c>nosniff</c>, no referrer, and
/// a strict CSP: its stylesheet and fonts from the host (style-src and font-src 'self', no inline styles) and, on pages that use passkeys, its one script by hash; fetches only to itself;
/// forms only to itself (and, for consent, the redirect URI's origin).
/// </summary>
internal static class AuthPage
{
    /// <summary>The stylesheet's path below the path base; the query is its hash, so a new build is a new URL and the file is cached for good.</summary>
    public const string StylePath = "/auth/assets/pages.css";

    /// <summary>The stylesheet (Assets/pages.css, embedded): the admin's tokens, light and dark, and Figtree.</summary>
    public static readonly byte[] Stylesheet = ReadStylesheet();

    public static readonly string StyleVersion = Convert.ToHexStringLower(SHA256.HashData(Stylesheet))[..16];

    private static byte[] ReadStylesheet()
    {
        using var stream = typeof(AuthPage).Assembly.GetManifestResourceStream("Aronia.Identity.pages.css")
            ?? throw new InvalidOperationException("Aronia.Identity's stylesheet isn't embedded.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The path of the product mark below the path base (the Aronia berry, as the admin shows it).</summary>
    public const string MarkPath = "/auth/assets/aronia-berry.webp";

    /// <summary>The files served beside the stylesheet, by file name: the fonts it names (Figtree, as the admin bundles it) and the product mark.</summary>
    public static readonly IReadOnlyDictionary<string, (byte[] Bytes, string ContentType)> Files = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal)
    {
        ["figtree-latin.woff2"] = (ReadResource("Aronia.Identity.figtree-latin.woff2"), "font/woff2"),
        ["figtree-latin-ext.woff2"] = (ReadResource("Aronia.Identity.figtree-latin-ext.woff2"), "font/woff2"),
        ["aronia-berry.webp"] = (ReadResource("Aronia.Identity.aronia-berry.webp"), "image/webp"),
    };

    private static byte[] ReadResource(string name)
    {
        using var stream = typeof(AuthPage).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Aronia.Identity's {name} isn't embedded.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>Serves a file beside the stylesheet (a font, the mark): like the stylesheet, outside the rate limits; cached for a week (its name carries no version).</summary>
    public static async Task FileAsync(HttpContext context)
    {
        var response = context.Response;
        if (!Files.TryGetValue(context.Request.RouteValues["file"] as string ?? "", out var file))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var (bytes, contentType) = file;
        response.ContentType = contentType;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers.CacheControl = "public, max-age=604800";
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Serves the stylesheet: outside the identity rate limits and the issuer guard (an error page needs it too), cached for good per version.</summary>
    public static async Task StylesheetAsync(HttpContext context)
    {
        var response = context.Response;
        response.ContentType = "text/css; charset=utf-8";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers.CacheControl = context.Request.Query["v"] == StyleVersion ? "public, max-age=31536000, immutable" : "no-cache";
        response.ContentLength = Stylesheet.Length;
        await response.Body.WriteAsync(Stylesheet, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>The product mark and the name, as the admin's sidebar shows them (the stylesheet sets the name in lowercase).</summary>
    private static string Brand(HttpContext context) =>
        $"<header class=\"brand\"><img class=\"mark\" src=\"{E($"{context.Request.PathBase}{MarkPath}")}\" alt=\"\" width=\"28\" height=\"28\"><span>Aronia</span></header>";

    /// <summary>
    /// The passkey script: the form <c>#passkey</c> names its options and answer endpoints and mode (<c>get</c> to sign in,
    /// <c>create</c> to register) and carries the messages it shows, in the page's language (<see cref="PageText.PasskeyMessages"/>);
    /// its fields (the request or flow, the CSRF value, choices) go with both posts as JSON.
    /// </summary>
    public const string PasskeyScript =
        "(()=>{const f=document.getElementById('passkey');if(!f)return;const out=document.getElementById('passkey-status');const say=m=>{out.textContent=m};" +
        "if(!window.PublicKeyCredential||!PublicKeyCredential.parseCreationOptionsFromJSON){say(f.dataset.unsupported);" +
        "f.querySelector('button').disabled=true;return}" +
        "f.addEventListener('submit',async e=>{e.preventDefault();say(f.dataset.waiting);const fields=Object.fromEntries(new FormData(f));" +
        "const post=(u,b)=>fetch(u,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(b),credentials:'same-origin'});" +
        "try{const r=await post(f.dataset.options,fields);const o=await r.json();if(!r.ok)throw new Error(o.message||f.dataset.serverRefused);" +
        "const c=f.dataset.mode==='create'?await navigator.credentials.create({publicKey:PublicKeyCredential.parseCreationOptionsFromJSON(o.options)})" +
        ":await navigator.credentials.get({publicKey:PublicKeyCredential.parseRequestOptionsFromJSON(o.options)});" +
        "const v=await post(f.dataset.verify,{...fields,credential:JSON.stringify(c)});const a=await v.json();if(!v.ok)throw new Error(a.message||f.dataset.refused);" +
        "location.assign(a.redirect)}catch(x){say(x&&x.name==='NotAllowedError'?f.dataset.cancelled:(x&&x.message)||String(x))}})})();";

    private static readonly string ScriptHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(PasskeyScript)));

    /// <summary>An error page: a title and a message, already in the page's language.</summary>
    public static Task ErrorAsync(HttpContext context, PageText t, string title, string message, int status) =>
        WriteAsync(context, t, title, $"<h1>{E(title)}</h1><p>{E(message)}</p>", status, null);

    public static async Task WriteAsync(HttpContext context, PageText t, string title, string body, int status, string? formTarget, bool passkeys = false)
    {
        var response = context.Response;
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Frame-Options"] = "DENY";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        // A form post that redirects must be allowed to go to the redirect URI's origin too (browsers check form-action on the redirect).
        response.Headers.ContentSecurityPolicy =
            $"default-src 'none'; style-src 'self'; font-src 'self'; img-src 'self' https:; form-action 'self'{(formTarget is null ? "" : " " + formTarget)}; frame-ancestors 'none'; base-uri 'none'" +
            (passkeys ? $"; script-src 'sha256-{ScriptHash}'; connect-src 'self'" : "");
        await response.WriteAsync($"<!doctype html><html lang=\"{t.Language}\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            $"<meta name=\"robots\" content=\"noindex\"><title>{E(title)}</title><link rel=\"stylesheet\" href=\"{E($"{context.Request.PathBase}{StylePath}?v={StyleVersion}")}\"></head>" +
            $"<body>{Brand(context)}<main>{body}</main>" +
            (passkeys ? $"<script>{PasskeyScript}</script>" : "") + "</body></html>", context.RequestAborted).ConfigureAwait(false);
    }

    private static string E(string? value) => IdentityEndpoints.Encode(value);
}
