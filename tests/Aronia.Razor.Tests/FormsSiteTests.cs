using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.Forms;
using Aronia.Forms.Razor;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Media.NetVips;
using Aronia.Razor.Tests.Site;
using Aronia.Testing;
using Aronia.TestStorage;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>
/// Forms on a Razor site (issue 830, the contract and Razor): the views, /__aronia/form, the page cache, the
/// statuses, the cookie, the limits and the site-only host's forward.
/// </summary>
public sealed class FormsSiteTests
{
    private const string Www = "https://www.example.com";
    private const string Submit = "/__aronia/form";
    private const string FormKey = "contact-form";
    private const string PageKey = "contact";
    private static readonly Guid FormId = Id(FormKey);

    private sealed class Logged : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }

    private static string FormStep(bool publish = true) => $$"""
        { "create": "form", "key": "{{FormKey}}", "site": "main", "locale": "en", "fields": {
            "title": "Contact us", "submitText": "Send", "successMessage": "Thank you for your message.",
            "inputs": [
              { "type": "siteCodeInput", "key": "code", "fields": { "label": "Code", "required": false, "name": "code" } },
              { "type": "formShortTextInput", "key": "name", "fields": { "label": "Your name", "required": true, "name": "name" } },
              { "type": "formEmailInput", "key": "email", "fields": { "label": "Email", "required": true, "name": "email", "helpText": "We answer by email." } },
              { "type": "formChoiceInput", "key": "topic", "fields": { "label": "Topic", "required": false, "name": "topic", "options": [
                { "type": "formOption", "key": "general", "fields": { "label": "General" } },
                { "type": "formOption", "key": "help", "fields": { "label": "Help" } } ] } },
              { "type": "formMultipleChoiceInput", "key": "topics", "fields": { "label": "More topics", "required": false, "name": "topics", "options": [
                { "type": "formOption", "key": "tips", "fields": { "label": "Tips" } },
                { "type": "formOption", "key": "repairs", "fields": { "label": "Repairs" } } ] } },
              { "type": "formCheckboxInput", "key": "agree", "fields": { "label": "I agree", "required": true, "name": "agree" } }
            ] } }
        """;

    private static string PageStep(bool twoForms = false) => $$"""
        { "create": "formPage", "key": "{{PageKey}}", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
            "slug": "contact", "heading": "Contact us", "form": { "$key": "{{FormKey}}" }, "twoForms": {{(twoForms ? "true" : "false")}} } }
        """;

    private static async Task<AroniaTestHost> StartAsync(Action<RazorSiteOptions>? configure = null, Action<AroniaBuilder>? more = null,
        ILoggerProvider? logs = null, bool cache = false, bool twoForms = false, Dictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>(Public);
        if (cache)
        {
            configuration["Aronia:PageCache:Megabytes"] = "8";
        }
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        var host = await SiteHost.StartAsync(configure, configuration, more: cms =>
        {
            if (logs is not null)
            {
                cms.Services.AddSingleton(logs);
            }
            more?.Invoke(cms);
        }).SeededAsync();
        await host.SeedAsync(FormStep(), PageStep(twoForms));
        if (cache)
        {
            await host.Services.GetRequiredService<PageCacheFollower>().FollowAsync(TestContext.Current.CancellationToken);
        }
        return host;
    }

    private static Task<Reply> PostJsonAsync(AroniaTestHost host, JsonObject body, params (string Name, string Value)[] headers)
    {
        var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return host.GetAsync(Submit, HttpMethod.Post, content, [("Sec-Fetch-Site", "same-origin"), .. headers]);
    }

    private static Task<Reply> PostFormAsync(AroniaTestHost host, IEnumerable<KeyValuePair<string, string>> fields, params (string Name, string Value)[] headers)
    {
        var content = new FormUrlEncodedContent(fields);
        return host.GetAsync(Submit, HttpMethod.Post, content, [("Sec-Fetch-Site", "same-origin"), .. headers]);
    }

    /// <summary>Sends a request to a host that listens on a real port, naming the site's host name.</summary>
    private static async Task<Reply> SendAsync(AroniaTestHost host, string path, HttpMethod method, HttpContent? content, params (string Name, string Value)[] headers)
    {
        using var client = new HttpClient(host.CreateHandler());
        using var request = new HttpRequestMessage(method, new Uri(host.Address!, path)) { Content = content };
        request.Headers.Host = "www.example.com";
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response);
    }

    private static JsonObject Body(string page = "/en/contact") => new()
    {
        ["id"] = Guid.CreateVersion7().ToString(),
        ["form"] = FormId.ToString(),
        ["locale"] = "en",
        ["page"] = page,
        ["instance"] = "0",
        ["answers"] = new JsonObject { ["name"] = "Ada", ["email"] = "ada@example.com", ["agree"] = "true" },
    };

    private static async Task<long> SubmissionsAsync(AroniaTestHost host)
    {
        await using var db = await TestDb.OpenAsync(host);
        return await db.NumberAsync(db.Of("SELECT count(*) FROM aronia.forms_submissions", "SELECT count(*) FROM forms_submissions"));
    }

    private static string? CookieOf(Reply reply) =>
        reply.Cookies.FirstOrDefault(c => c.StartsWith(FormSentCookie.Name + "=", StringComparison.Ordinal))?.Split(';')[0];

    [Fact]
    public async Task A_page_draws_a_form_and_stays_in_the_page_cache()
    {
        await using var host = await StartAsync(cache: true);
        var page = await host.GetAsync("/en/contact");
        Assert.Equal((HttpStatusCode.OK, "miss"), (page.Status, page.Header("X-Aronia-Cache")));
        Assert.Contains($"<form method=\"post\" action=\"{Submit}\"", page.Text, StringComparison.Ordinal);
        Assert.Contains($"name=\"form\" value=\"{FormId}\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"page\" value=\"/en/contact\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"instance\" value=\"0\"", page.Text, StringComparison.Ordinal);
        Assert.Contains(">Your name</label>", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-site-input", page.Text, StringComparison.Ordinal);
        Assert.Contains("type=\"email\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("inputmode=\"email\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"email\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("id=\"aronia-form-", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-form", page.Text, StringComparison.Ordinal);
        Assert.Contains("src=\"/__aronia/forms.js?v=", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", page.Text, StringComparison.Ordinal);
        Assert.Contains("class=\"aronia-form-protection\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"hidden\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("aria-hidden=\"true\"", page.Text, StringComparison.Ordinal);
        // The script is one cached file, with a hash in its address.
        var script = Regex.Match(page.Text, "src=\"(/__aronia/forms\\.js\\?v=[0-9a-f]{16})\"").Groups[1].Value;
        var served = await host.GetAsync(script);
        Assert.Equal((HttpStatusCode.OK, "text/javascript; charset=utf-8", "public, max-age=31536000, immutable"),
            (served.Status, served.Header("Content-Type"), served.Header("Cache-Control")));
        Assert.Contains("preventDefault", served.Text, StringComparison.Ordinal);
        // The next visitor gets the kept page, with no answers and no message in it.
        var again = await host.GetAsync("/en/contact");
        Assert.Equal((HttpStatusCode.OK, "hit", page.Text), (again.Status, again.Header("X-Aronia-Cache"), again.Text));
        Assert.DoesNotContain("aronia-form-sent", again.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fetch_post_sends_the_answers_and_gets_the_message_or_the_page()
    {
        await using var host = await StartAsync();
        var body = Body();
        var reply = await PostJsonAsync(host, body);
        Assert.Equal((HttpStatusCode.OK, "no-store"), (reply.Status, reply.Header("Cache-Control")));
        var json = JsonNode.Parse(reply.Text)!;
        Assert.Equal(("sent", "Thank you for your message."), ((string?)json["status"], (string?)json["successMessage"]));
        Assert.Equal(1, await SubmissionsAsync(host));

        // The same id again stores one submission.
        var repeat = await PostJsonAsync(host, body);
        Assert.Equal(HttpStatusCode.OK, repeat.Status);
        Assert.Equal(1, await SubmissionsAsync(host));

        // A page to go to.
        await host.EditAsync(FormKey, new JsonObject { ["successPage"] = null });
        await host.SendAsync($"entries/{FormId}/publish", new JsonObject { ["locales"] = new JsonArray("en") });
        var bad = await PostJsonAsync(host, Body());
        Assert.Equal(HttpStatusCode.OK, bad.Status);
    }

    [Fact]
    public async Task Problems_answer_422_with_the_errors_and_keep_the_form()
    {
        var logs = new Logged();
        await using var host = await StartAsync(logs: logs);
        var body = Body();
        body["answers"] = new JsonObject { ["name"] = "Ada", ["email"] = "not an email" };
        var reply = await PostJsonAsync(host, body);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "no-store"), (reply.Status, reply.Header("Cache-Control")));
        var json = JsonNode.Parse(reply.Text)!;
        Assert.Equal("problems", (string?)json["status"]);
        Assert.Equal("Enter a valid email address.", (string?)json["problems"]!["email"]);
        Assert.Equal(0, await SubmissionsAsync(host));
        Assert.DoesNotContain("not an email", string.Join('\n', logs.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_plain_form_post_redirects_and_shows_its_message_from_a_minute_cookie_without_sharing_the_page()
    {
        await using var host = await StartAsync(cache: true);
        var first = await host.GetAsync("/en/contact");
        Assert.Equal("miss", first.Header("X-Aronia-Cache"));
        var fields = new List<KeyValuePair<string, string>>
        {
            new("form", FormId.ToString()), new("locale", "en"), new("page", "/en/contact"), new("instance", "0"),
            new("answers[name]", "Ada"), new("answers[email]", "ada@example.com"), new("answers[agree]", "true"), new("hidden", ""),
        };
        var reply = await PostFormAsync(host, fields);
        Assert.Equal((HttpStatusCode.SeeOther, "no-store", "/en/contact"),
            (reply.Status, reply.Header("Cache-Control"), reply.Header("Location")));
        var cookie = CookieOf(reply);
        Assert.NotNull(cookie);
        Assert.Matches($"^{FormSentCookie.Name}={FormId:D}:0$", cookie);
        var setCookie = reply.Cookies.Single(c => c.StartsWith(FormSentCookie.Name + "=", StringComparison.Ordinal));
        Assert.Contains("max-age=60", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await SubmissionsAsync(host));
        // Does the cookie name only the form and its place? No message and no answer.
        Assert.DoesNotContain("Thank", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Ada", cookie, StringComparison.Ordinal);

        // The page after the 303: no-store, never from or into the cache, shows the message.
        var shown = await host.GetAsync("/en/contact", headers: ("Cookie", cookie!));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (shown.Status, shown.Header("Cache-Control")));
        Assert.Null(shown.Header("X-Aronia-Cache"));
        Assert.Contains("aronia-form-sent", shown.Text, StringComparison.Ordinal);
        Assert.Contains("Thank you for your message.", shown.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-aronia-form", shown.Text, StringComparison.Ordinal);
        // Nobody else sees the message: the kept page is still the plain form.
        var anyone = await host.GetAsync("/en/contact");
        Assert.Equal(("hit", false), (anyone.Header("X-Aronia-Cache"), anyone.Text.Contains("aronia-form-sent", StringComparison.Ordinal)));
        Assert.Contains("data-aronia-form", anyone.Text, StringComparison.Ordinal);
        // Another form's cookie doesn't show this one's message.
        var other = await host.GetAsync("/en/contact", headers: ("Cookie", $"{FormSentCookie.Name}={Guid.CreateVersion7():D}:0"));
        Assert.DoesNotContain("aronia-form-sent", other.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_invalid_plain_form_post_renders_the_page_again_with_422_the_errors_and_the_answers()
    {
        await using var host = await StartAsync(cache: true);
        Assert.Equal("miss", (await host.GetAsync("/en/contact")).Header("X-Aronia-Cache"));
        var fields = new List<KeyValuePair<string, string>>
        {
            new("form", FormId.ToString()), new("locale", "en"), new("page", "/en/contact"), new("instance", "0"),
            new("answers[name]", "Ada"), new("answers[email]", "not an email"), new("answers[agree]", "true"), new("hidden", ""),
        };
        var reply = await PostFormAsync(host, fields);
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "no-store"), (reply.Status, reply.Header("Cache-Control")));
        Assert.Null(reply.Header("X-Aronia-Cache"));
        Assert.Contains("<h1>Contact us</h1>", reply.Text, StringComparison.Ordinal);
        Assert.Contains("class=\"aronia-form-errors\"", reply.Text, StringComparison.Ordinal);
        Assert.Contains("autofocus", reply.Text, StringComparison.Ordinal);
        Assert.Contains("There are problems with your answers.", reply.Text, StringComparison.Ordinal);
        Assert.Contains("Enter a valid email address.", reply.Text, StringComparison.Ordinal);
        Assert.Contains("value=\"Ada\"", reply.Text, StringComparison.Ordinal);
        Assert.Contains("value=\"not an email\"", reply.Text, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", reply.Text, StringComparison.Ordinal);
        Assert.Equal(0, await SubmissionsAsync(host));
        // The cached page is untouched.
        var kept = await host.GetAsync("/en/contact");
        Assert.Equal(("hit", false), (kept.Header("X-Aronia-Cache"), kept.Text.Contains("aronia-form-errors", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Cross_origin_posts_are_refused_and_a_made_up_forwarding_header_changes_nothing()
    {
        await using var host = await StartAsync();
        var cross = await host.GetAsync(Submit, HttpMethod.Post, new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Origin", "https://evil.example.net"));
        Assert.Equal((HttpStatusCode.Forbidden, "no-store"), (cross.Status, cross.Header("Cache-Control")));
        var site = await host.GetAsync(Submit, HttpMethod.Post, new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-site"), ("Origin", Www));
        Assert.Equal(HttpStatusCode.Forbidden, site.Status);
        Assert.Equal(0, await SubmissionsAsync(host));

        // A made-up X-Forwarded-For doesn't change whom the post counts against.
        var limited = await StartAsync(extra: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        });
        limited.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.50");
        var first = await PostJsonAsync(limited, Body(), ("X-Forwarded-For", "198.51.100.1"));
        Assert.Equal(HttpStatusCode.OK, first.Status);
        var second = await PostJsonAsync(limited, Body(), ("X-Forwarded-For", "198.51.100.2"));
        Assert.Equal((HttpStatusCode.TooManyRequests, "no-store"), (second.Status, second.Header("Cache-Control")));
        Assert.Contains("Something went wrong. Your answers are still here. Please try again.", second.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.50", second.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100.2", second.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_razor_address_holds_the_cms_endpoints_body_and_text_limits()
    {
        await using var host = await StartAsync();
        // Over 256 KiB.
        var large = Body();
        large["answers"] = new JsonObject { ["name"] = new string('a', FormSubmissions.MaxBodyBytes), ["email"] = "ada@example.com", ["agree"] = "true" };
        var tooLarge = await PostJsonAsync(host, large);
        Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "no-store"), (tooLarge.Status, tooLarge.Header("Cache-Control")));
        Assert.Equal(0, await SubmissionsAsync(host));
        // A request text over its length.
        var longLocale = Body();
        longLocale["locale"] = new string('a', 101);
        var tooLong = await PostJsonAsync(host, longLocale);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.Status);
        Assert.Equal(0, await SubmissionsAsync(host));
        // A malformed body names no value.
        const string Secret = "UNIQUE-RAZOR-830";
        var bad = await host.GetAsync(Submit, HttpMethod.Post,
            new StringContent($$"""{ "form": "{{FormId}}", "locale": "en", "page": "/en/contact", "answers": { "name": "{{Secret}}" """, Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal((HttpStatusCode.BadRequest, "no-store"), (bad.Status, bad.Header("Cache-Control")));
        Assert.DoesNotContain(Secret, bad.Text, StringComparison.Ordinal);
        // Another origin or a GET.
        var get = await host.GetAsync(Submit);
        Assert.Equal((HttpStatusCode.MethodNotAllowed, "POST"), (get.Status, get.Header("Allow")));
    }

    [Fact]
    public async Task Two_forms_and_the_same_form_twice_have_unique_ids_and_errors_on_the_right_one()
    {
        await using var host = await StartAsync(twoForms: true);
        var page = await host.GetAsync("/en/contact");
        var ids = Regex.Matches(page.Text, "id=\"(aronia-form-[^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains("name=\"instance\" value=\"0\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"instance\" value=\"1\"", page.Text, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Matches(page.Text, "class=\"aronia-form\"").Count);
        // Post the second form: its answers and errors, not the first's.
        var fields = new List<KeyValuePair<string, string>>
        {
            new("form", FormId.ToString()), new("locale", "en"), new("page", "/en/contact"), new("instance", "1"),
            new("answers[name]", "Second"), new("answers[email]", "not an email"), new("answers[agree]", "true"), new("hidden", ""),
        };
        var reply = await PostFormAsync(host, fields);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        var first = Regex.Match(reply.Text, "(?s)<div class=\"aronia-form\">.*?</div>\\s*</form>\\s*</div>");
        var forms = Regex.Matches(reply.Text, "(?s)<form[^>]*>.*?</form>");
        Assert.Equal(2, forms.Count);
        var firstForm = forms[0].Value;
        var secondForm = forms[1].Value;
        Assert.DoesNotContain("value=\"Second\"", firstForm, StringComparison.Ordinal);
        Assert.DoesNotContain("Enter a valid email address.", firstForm, StringComparison.Ordinal);
        Assert.Contains("value=\"Second\"", secondForm, StringComparison.Ordinal);
        Assert.Contains("Enter a valid email address.", secondForm, StringComparison.Ordinal);
        Assert.Contains("aria-invalid=\"true\"", secondForm, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-invalid=\"true\"", firstForm, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_preview_draws_the_form_says_so_checks_everything_and_stores_nothing()
    {
        await using var host = await StartAsync();
        var created = await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var token = (string)created.Json["secret"]!;
        var entered = await host.GetAsync("/__aronia/preview", HttpMethod.Post,
            new FormUrlEncodedContent([new("token", token), new("path", "/en/contact")]), ("Sec-Fetch-Site", "same-origin"));
        var cookie = string.Join("; ", entered.Cookies.Select(c => c.Split(';')[0]).Where(c => !c.EndsWith('=')));
        var page = await host.GetAsync("/en/contact", headers: ("Cookie", cookie));
        Assert.Contains("aronia-form-preview", page.Text, StringComparison.Ordinal);
        Assert.Contains("Preview: nothing is sent or stored.", page.Text, StringComparison.Ordinal);
        // A post in preview checks problems and stores nothing.
        var bad = Body();
        bad["answers"] = new JsonObject { ["name"] = "Ada", ["email"] = "not an email" };
        var reply = await PostJsonAsync(host, bad, ("Cookie", cookie));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        Assert.Equal("Enter a valid email address.", (string?)System.Text.Json.Nodes.JsonNode.Parse(reply.Text)!["problems"]!["email"]);
        Assert.Equal(0, await SubmissionsAsync(host));
        var good = await PostJsonAsync(host, Body(), ("Cookie", cookie));
        Assert.Equal(HttpStatusCode.OK, good.Status);
        Assert.Equal(0, await SubmissionsAsync(host));
    }

    [Fact]
    public async Task Visitor_groups_from_the_sites_sign_in_decide_who_may_send()
    {
        await using var host = await StartAsync(configure: site => site.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers.TryGetValue("X-Test-Groups", out var groups)
                ? groups.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries)
                : null));
        var narrowed = await host.SendAsync($"entries/{FormId}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") });
        Assert.Equal(HttpStatusCode.OK, narrowed.Status);
        var anonymous = await PostJsonAsync(host, Body());
        Assert.Equal(HttpStatusCode.NotFound, anonymous.Status);
        Assert.Equal(0, await SubmissionsAsync(host));
        // A request header of the visitor cannot sign them in: the site's hook decides.
        var spoofed = await PostJsonAsync(host, Body(), ("Aronia-Visitor-Groups", "signedIn"));
        Assert.Equal(HttpStatusCode.NotFound, spoofed.Status);
        var signedIn = await PostJsonAsync(host, Body(), ("X-Test-Groups", "signedIn"));
        Assert.Equal(HttpStatusCode.OK, signedIn.Status);
        Assert.Equal(1, await SubmissionsAsync(host));
    }

    [Fact]
    public async Task A_site_only_host_forwards_with_its_token_the_visitors_address_and_groups()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests).");
        await using var host = await SiteHost.StartAsync(configure: site => site.VisitorGroups = context =>
            ValueTask.FromResult<IReadOnlyCollection<string>?>(context.Request.Headers.TryGetValue("X-Test-Groups", out var groups)
                ? groups.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries)
                : null),
            configuration: new Dictionary<string, string?>(Public)
            {
                ["Aronia:RateLimits:Enabled"] = "true",
                ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
                ["Aronia:RateLimits:Forms:PerActor"] = "100",
                ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
            }, listen: true).SeededAsync();
        await host.SeedAsync(FormStep(), PageStep(false));
        var token = await host.ExecuteAsync(new CreateToken { Name = "site", Kind = TokenKinds.Service, Scopes = [Scopes.FormsSubmit] });
        Assert.Equal(HttpStatusCode.OK, (await host.SendAsync($"entries/{FormId}/visibility",
            new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Status);
        host.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.1");
        await using var site = await host.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Roles"] = "site",
            ["Aronia:Forms:Forward:Url"] = host.Address!.GetLeftPart(UriPartial.Authority),
            ["Aronia:Forms:Forward:Token"] = token.Secret!,
        });

        // The form is for signed-in visitors: without groups the site forwards none and the CMS says unavailable.
        site.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.50");
        var anonymous = await SendAsync(site, Submit, HttpMethod.Post,
            new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.NotFound, anonymous.Status);
        Assert.Equal(0, await SubmissionsAsync(host));

        // With groups from the site's own hook, sent in Aronia-Visitor-Groups, the form is sent.
        site.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.51");
        var sent = await SendAsync(site, Submit, HttpMethod.Post,
            new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"), ("X-Test-Groups", "signedIn"));
        Assert.Equal(HttpStatusCode.OK, sent.Status);
        Assert.Equal(1, await SubmissionsAsync(host));

        // The visitor's address is the connection's: a made-up X-Forwarded-For doesn't change whom it counts against.
        var refused = await SendAsync(site, Submit, HttpMethod.Post,
            new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"), ("X-Test-Groups", "signedIn"), ("X-Forwarded-For", "198.51.100.9"));
        Assert.Equal((HttpStatusCode.TooManyRequests, "no-store"), (refused.Status, refused.Header("Cache-Control")));
        Assert.Contains("Something went wrong. Your answers are still here. Please try again.", refused.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.51", refused.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100.9", refused.Text, StringComparison.Ordinal);

        // Another visitor's address has its own limit, and the CMS stores the second one.
        site.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.52");
        var other = await SendAsync(site, Submit, HttpMethod.Post,
            new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"), ("X-Test-Groups", "signedIn"));
        Assert.Equal(HttpStatusCode.OK, other.Status);
        Assert.Equal(2, await SubmissionsAsync(host));
    }

    [Fact]
    public async Task No_answer_goes_to_the_site_logs_or_a_problem()
    {
        const string Secret = "UNIQUE-FORM-ANSWER-830";
        var logs = new Logged();
        await using var host = await StartAsync(logs: logs);
        var body = Body();
        body["answers"] = new JsonObject { ["name"] = Secret, ["email"] = "not an email" };
        var reply = await PostJsonAsync(host, body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        Assert.DoesNotContain(Secret, reply.Text, StringComparison.Ordinal);
        var bad = await host.GetAsync(Submit, HttpMethod.Post,
            new StringContent($$"""{ "form": "{{FormId}}", "locale": "en", "page": "/en/contact", "answers": { "name": "{{Secret}}" """, Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
        Assert.DoesNotContain(Secret, bad.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_form_that_is_not_live_draws_nothing()
    {
        await using var host = await StartAsync();
        var reply = await host.SendAsync($"entries/{FormId}/unpublish", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        var page = await host.GetAsync("/en/contact");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<h1>Contact us</h1>", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("data-aronia-form", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/__aronia/form", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_site_with_AddForms_and_no_AddRazorForms_is_told_which_package_has_the_views()
    {
        var logs = new Logged();
        await using var host = await AroniaTestHost.StartAsync<SiteModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<HostsSite>().UseFileSystemBlobs(Path.Combine(Path.GetTempPath(), "aronia-razor-tests")).UseNetVips()
                .AddForms().AddRazorSite<App>(o => o.Site = "main");
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        }, configuration: Public);
        Assert.Contains(logs.Lines, line => line.Contains("Aronia.Forms.Razor", StringComparison.Ordinal) && line.Contains("AddRazorForms", StringComparison.Ordinal));
        // With the package this host adds, there is no warning.
        var withViews = new Logged();
        await using var with = await SiteHost.StartAsync(configuration: Public, more: cms => cms.Services.AddSingleton<ILoggerProvider>(withViews));
        Assert.DoesNotContain(withViews.Lines, line => line.Contains("Aronia.Forms.Razor", StringComparison.Ordinal));
    }
}
