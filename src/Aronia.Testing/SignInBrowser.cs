using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aronia.Testing;

/// <summary>
/// A scripted browser for Aronia's sign-in pages (docs/spec/11-dx-testing.md): it keeps cookies, follows redirects by
/// hand (so a client's redirect URI is never fetched), sends <c>Origin</c> with its posts as a browser would, and runs
/// the passkey script's two requests with a <see cref="SoftwarePasskey"/>: registering one from an invitation or
/// recovery link, and signing in with it on an authorization request's sign-in page, through the consent page.
/// </summary>
public sealed partial class SignInBrowser : IDisposable
{
    private readonly HttpClient _http;

    public SignInBrowser(SoftwarePasskey? passkey = null)
    {
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, CookieContainer = Cookies, UseCookies = true });
        Passkey = passkey ?? new SoftwarePasskey();
    }

    public CookieContainer Cookies { get; } = new();

    /// <summary>The <c>Accept-Language</c> the browser sends (none when null): the host's pages choose their language by it.</summary>
    public string? AcceptLanguage
    {
        get => _http.DefaultRequestHeaders.TryGetValues("Accept-Language", out var values) ? string.Join(",", values) : null;
        set
        {
            _http.DefaultRequestHeaders.Remove("Accept-Language");
            if (value is not null)
            {
                _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", value);
            }
        }
    }

    public SoftwarePasskey Passkey { get; }

    /// <summary>The last page's HTML.</summary>
    public string? Html { get; private set; }

    /// <summary>The last page's address.</summary>
    public Uri? Url { get; private set; }

    public Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken cancellationToken = default) => _http.GetAsync(url, cancellationToken);

    /// <summary>
    /// Opens <paramref name="url"/> and follows redirects until a page (200) or <paramref name="stopAt"/> (a client's
    /// redirect URI, never fetched); returns where it stopped.
    /// </summary>
    public async Task<Uri> FollowAsync(Uri url, Uri? stopAt = null, CancellationToken cancellationToken = default)
    {
        for (var hops = 0; hops < 12; hops++)
        {
            if (stopAt is not null && url.GetLeftPart(UriPartial.Path) == stopAt.GetLeftPart(UriPartial.Path))
            {
                return url;
            }
            using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.Found or HttpStatusCode.MovedPermanently)
            {
                url = new Uri(url, response.Headers.Location!);
                continue;
            }
            Html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Url = url;
            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new SignInBrowserException($"{url} answered {(int)response.StatusCode}", (int)response.StatusCode, Html);
            }
            return url;
        }
        throw new InvalidOperationException("Too many redirects.");
    }

    /// <summary>
    /// Registers <see cref="Passkey"/> from an invitation or recovery link: opens it, runs the creation ceremony, and
    /// returns the page it ends on (<c>/auth/done</c>). With <paramref name="revokeOthers"/>, a recovery also removes the
    /// user's other passkeys and revokes their other sign-ins.
    /// </summary>
    public async Task<Uri> RegisterPasskeyAsync(Uri link, bool revokeOthers = false, CancellationToken cancellationToken = default)
    {
        await FollowAsync(link, cancellationToken: cancellationToken).ConfigureAwait(false);
        var fields = PasskeyFields();
        if (revokeOthers)
        {
            fields["revokeOthers"] = "on";
        }
        var options = await PostJsonAsync(Attribute("data-options"), fields, cancellationToken).ConfigureAwait(false);
        fields["credential"] = Passkey.Create(options["options"]!.ToJsonString(), Origin);
        var answer = await PostJsonAsync(Attribute("data-verify"), fields, cancellationToken).ConfigureAwait(false);
        return await FollowAsync(new Uri(Url!, (string)answer["redirect"]!), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Follows an authorization URL to the sign-in page, signs in there (with <see cref="Passkey"/>, or through the
    /// identity provider named <paramref name="provider"/>, or as the local developer with <c>"local"</c>), then
    /// answers the consent page with <paramref name="decision"/> and the extra <paramref name="scopes"/>; returns where
    /// the browser is sent (the client's redirect URI with a code, never fetched).
    /// </summary>
    public async Task<Uri> AuthorizeAsync(Uri authorize, Uri redirectUri, string? provider = null, IEnumerable<string>? scopes = null, string decision = "approve",
        CancellationToken cancellationToken = default)
    {
        var url = await FollowAsync(authorize, redirectUri, cancellationToken).ConfigureAwait(false);
        if (url.GetLeftPart(UriPartial.Path) == redirectUri.GetLeftPart(UriPartial.Path))
        {
            return url;
        }
        if (url.AbsolutePath.EndsWith("/oauth/signin", StringComparison.Ordinal))
        {
            url = await SignInAsync(provider, redirectUri, cancellationToken).ConfigureAwait(false);
            if (url.GetLeftPart(UriPartial.Path) == redirectUri.GetLeftPart(UriPartial.Path))
            {
                return url;
            }
        }
        return await ConsentAsync(decision, scopes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Signs in on the sign-in page the browser is on; returns where it ends (the consent page, normally).</summary>
    public async Task<Uri> SignInAsync(string? provider, Uri? stopAt = null, CancellationToken cancellationToken = default)
    {
        if (provider == "local")
        {
            var form = Regex.Match(Html!, "<form method=\"post\" action=\"([^\"]+)\" data-local>");
            using var posted = await PostFormAsync(new Uri(Url!, WebUtility.HtmlDecode(form.Groups[1].Value)), Hidden(["request", "csrf"]), cancellationToken).ConfigureAwait(false);
            return await AfterPostAsync(posted, stopAt, cancellationToken).ConfigureAwait(false);
        }
        if (provider is not null)
        {
            var link = Regex.Match(Html!, $"data-provider=\"{Regex.Escape(provider)}\" href=\"([^\"]+)\"");
            if (!link.Success)
            {
                throw new SignInBrowserException($"The sign-in page offers no provider '{provider}'.", 200, Html);
            }
            return await FollowAsync(new Uri(Url!, WebUtility.HtmlDecode(link.Groups[1].Value)), stopAt, cancellationToken).ConfigureAwait(false);
        }
        var fields = PasskeyFields();
        var options = await PostJsonAsync(Attribute("data-options"), fields, cancellationToken).ConfigureAwait(false);
        fields["credential"] = Passkey.Get(options["options"]!.ToJsonString(), Origin);
        var answer = await PostJsonAsync(Attribute("data-verify"), fields, cancellationToken).ConfigureAwait(false);
        return await FollowAsync(new Uri(Url!, (string)answer["redirect"]!), stopAt, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Steps up in the browser's session (approving needs a recent one): opens the step-up page at <paramref name="stepUp"/>
    /// (<c>/auth/step-up?return=…</c>), confirms with <see cref="Passkey"/> (user verification), and returns where the page
    /// sends the browser (the return path). With <paramref name="provider"/>, confirms through that identity provider instead.
    /// </summary>
    public async Task<Uri> StepUpAsync(Uri stepUp, string? provider = null, CancellationToken cancellationToken = default)
    {
        await FollowAsync(stepUp, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (provider == "local")
        {
            var form = Regex.Match(Html!, "<form method=\"post\" action=\"([^\"]+)\" data-local>");
            using var posted = await PostFormAsync(new Uri(Url!, WebUtility.HtmlDecode(form.Groups[1].Value)), Hidden(["csrf", "return"]), cancellationToken).ConfigureAwait(false);
            return posted.StatusCode is HttpStatusCode.SeeOther or HttpStatusCode.Found
                ? new Uri(Url!, posted.Headers.Location!)
                : throw new SignInBrowserException($"The step-up answered {(int)posted.StatusCode}", (int)posted.StatusCode, await posted.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        if (provider is not null)
        {
            var link = Regex.Match(Html!, $"data-provider=\"{Regex.Escape(provider)}\" href=\"([^\"]+)\"");
            if (!link.Success)
            {
                throw new SignInBrowserException($"The step-up page offers no provider '{provider}'.", 200, Html);
            }
            var url = new Uri(Url!, WebUtility.HtmlDecode(link.Groups[1].Value));
            for (var hops = 0; hops < 12; hops++)
            {
                using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.SeeOther or HttpStatusCode.Found))
                {
                    Html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    throw new SignInBrowserException($"{url} answered {(int)response.StatusCode}", (int)response.StatusCode, Html);
                }
                var next = new Uri(url, response.Headers.Location!);
                if (next.Authority == Url!.Authority && !next.AbsolutePath.StartsWith("/oauth/callback", StringComparison.Ordinal) &&
                    !next.AbsolutePath.StartsWith("/auth/step-up", StringComparison.Ordinal))
                {
                    return next;
                }
                url = next;
            }
            throw new InvalidOperationException("Too many redirects.");
        }
        var fields = PasskeyFields();
        var options = await PostJsonAsync(Attribute("data-options"), fields, cancellationToken).ConfigureAwait(false);
        fields["credential"] = Passkey.Get(options["options"]!.ToJsonString(), Origin);
        var answer = await PostJsonAsync(Attribute("data-verify"), fields, cancellationToken).ConfigureAwait(false);
        return new Uri(Url!, (string)answer["redirect"]!);
    }

    /// <summary>
    /// A bearer token for the Authoring API bound to the browser's session (<c>POST /auth/session/token</c>, as the admin's
    /// pages ask for one): the JSON answer (<c>access_token</c>, <c>expires_in</c>, the user and the session's step-up).
    /// </summary>
    public async Task<JsonObject> SessionTokenAsync(Uri host, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, "/auth/session/token"));
        request.Headers.Add("Origin", host.GetLeftPart(UriPartial.Authority));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode ? JsonNode.Parse(text)!.AsObject() : throw new SignInBrowserException($"The session token answered {(int)response.StatusCode}", (int)response.StatusCode, text);
    }

    /// <summary>
    /// Signs out of the host's pages (<c>POST /auth/signout</c>, as the admin's sign-out button does) with the CSRF value
    /// a session token answer gave (<paramref name="csrf"/>); returns the status (204 when signed out).
    /// </summary>
    public async Task<int> SignOutAsync(Uri host, string? csrf, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host, "/auth/signout"))
        {
            Content = new StringContent(new JsonObject { ["csrf"] = csrf }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Origin", host.GetLeftPart(UriPartial.Authority));
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return (int)response.StatusCode;
    }

    /// <summary>
    /// Answers a device sign-in (<c>aronia login --device</c>) as its person would: opens the verification URL (with
    /// <c>user_code</c> filled in, or enters <paramref name="userCode"/>), signs in (with <see cref="Passkey"/>, the identity
    /// provider named <paramref name="provider"/>, or <c>"local"</c>), and answers the consent page, which shows the code
    /// again; returns the page it ends on (signed in, or declined).
    /// </summary>
    public async Task<string> ApproveDeviceAsync(Uri verification, string? userCode = null, string? provider = null, string decision = "approve",
        IEnumerable<string>? scopes = null, CancellationToken cancellationToken = default)
    {
        await FollowAsync(verification, cancellationToken: cancellationToken).ConfigureAwait(false);
        var fields = Hidden(["csrf"]);
        fields["user_code"] = userCode ?? (Regex.Match(Html!, "name=\"user_code\" value=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : "");
        var action = Regex.Match(Html!, "<form method=\"post\" action=\"([^\"]*/oauth/device)\">");
        using var posted = await PostFormAsync(new Uri(Url!, WebUtility.HtmlDecode(action.Groups[1].Value)), fields, cancellationToken).ConfigureAwait(false);
        var url = await AfterPostAsync(posted, null, cancellationToken).ConfigureAwait(false);
        if (url.AbsolutePath.EndsWith("/oauth/signin", StringComparison.Ordinal))
        {
            await SignInAsync(provider, null, cancellationToken).ConfigureAwait(false);
        }
        var consent = Hidden(["request", "csrf"]).Select(f => KeyValuePair.Create(f.Key, f.Value)).Append(KeyValuePair.Create("decision", decision))
            .Concat((scopes ?? ["content:write", "content:publish"]).Select(s => KeyValuePair.Create("scope", s)));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Url!, "/oauth/consent")) { Content = new FormUrlEncodedContent(consent) };
        request.Headers.Add("Origin", Origin);
        using var answered = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        Html = await answered.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (answered.StatusCode != HttpStatusCode.OK)
        {
            throw new SignInBrowserException($"The consent post answered {(int)answered.StatusCode}", (int)answered.StatusCode, Html);
        }
        return Html;
    }

    /// <summary>Signs in with a password on the sign-in page the browser is on; returns the response's status and where it ends.</summary>
    public async Task<(int Status, Uri Url)> PasswordSignInAsync(string email, string password, CancellationToken cancellationToken = default)
    {
        var action = Regex.Match(Html!, "<form method=\"post\" action=\"([^\"]*/oauth/signin/password)\">");
        var fields = Hidden(["request", "csrf"]);
        fields["email"] = email;
        fields["password"] = password;
        using var posted = await PostFormAsync(new Uri(Url!, WebUtility.HtmlDecode(action.Groups[1].Value)), fields, cancellationToken).ConfigureAwait(false);
        if (posted.StatusCode != HttpStatusCode.SeeOther)
        {
            Html = await posted.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ((int)posted.StatusCode, Url!);
        }
        return (303, await FollowAsync(new Uri(Url!, posted.Headers.Location!), cancellationToken: cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Answers the consent page the browser is on; returns where it is sent.</summary>
    public async Task<Uri> ConsentAsync(string decision = "approve", IEnumerable<string>? scopes = null, CancellationToken cancellationToken = default)
    {
        var fields = Hidden(["request", "csrf"]).Select(f => KeyValuePair.Create(f.Key, f.Value)).Append(KeyValuePair.Create("decision", decision))
            .Concat((scopes ?? ["content:write", "content:publish"]).Select(s => KeyValuePair.Create("scope", s)));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Url!, "/oauth/consent")) { Content = new FormUrlEncodedContent(fields) };
        request.Headers.Add("Origin", Origin);
        using var posted = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (posted.StatusCode != HttpStatusCode.SeeOther)
        {
            throw new SignInBrowserException($"The consent post answered {(int)posted.StatusCode}", (int)posted.StatusCode, await posted.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        return new Uri(Url!, posted.Headers.Location!);
    }

    private async Task<Uri> AfterPostAsync(HttpResponseMessage posted, Uri? stopAt, CancellationToken cancellationToken)
    {
        if (posted.StatusCode is not (HttpStatusCode.SeeOther or HttpStatusCode.Found))
        {
            throw new SignInBrowserException($"The post answered {(int)posted.StatusCode}", (int)posted.StatusCode, await posted.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
        return await FollowAsync(new Uri(Url!, posted.Headers.Location!), stopAt, cancellationToken).ConfigureAwait(false);
    }

    private string Origin => Url!.GetLeftPart(UriPartial.Authority);

    private Dictionary<string, string> PasskeyFields()
    {
        var form = Regex.Match(Html!, "<form id=\"passkey\"[^>]*>(.*?)</form>", RegexOptions.Singleline);
        if (!form.Success)
        {
            throw new SignInBrowserException("The page has no passkey form.", 200, Html);
        }
        return HiddenMatches().Matches(form.Groups[1].Value).ToDictionary(m => m.Groups[1].Value, m => WebUtility.HtmlDecode(m.Groups[2].Value));
    }

    private Dictionary<string, string> Hidden(IEnumerable<string> names) => names.ToDictionary(n => n, n =>
        Regex.Match(Html!, $"name=\"{n}\" value=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value)
            : throw new SignInBrowserException($"No {n} in the page.", 200, Html));

    private Uri Attribute(string name) =>
        Regex.Match(Html!, $"{name}=\"([^\"]+)\"") is { Success: true } m ? new Uri(Url!, WebUtility.HtmlDecode(m.Groups[1].Value)) : throw new SignInBrowserException($"No {name} in the page.", 200, Html);

    private async Task<JsonObject> PostJsonAsync(Uri url, Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        var body = new JsonObject();
        foreach (var (key, value) in fields)
        {
            body[key] = value;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Add("Origin", Origin);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new SignInBrowserException($"{url} answered {(int)response.StatusCode}: {text}", (int)response.StatusCode, text);
        }
        return JsonNode.Parse(text)!.AsObject();
    }

    private async Task<HttpResponseMessage> PostFormAsync(Uri url, Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(fields) };
        // The host's pages send Referrer-Policy: no-referrer, under which a browser's form post carries Origin: null (the
        // Fetch standard's origin serialization), with Sec-Fetch-Site saying it came from the same origin.
        request.Headers.Add("Origin", "null");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenMatches();

    public void Dispose()
    {
        _http.Dispose();
        Passkey.Dispose();
    }
}

/// <summary>A page or answer the <see cref="SignInBrowser"/> didn't expect: its status and body.</summary>
public sealed class SignInBrowserException(string message, int status, string? body) : Exception($"{message}: {body}")
{
    public int Status { get; } = status;

    public string? Body { get; } = body;
}
