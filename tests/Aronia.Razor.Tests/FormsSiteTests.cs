using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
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

    private static string FormStep(string site = "main") => $$"""
        { "create": "form", "key": "{{FormKey}}", "site": "{{site}}", "locale": "en", "fields": {
            "title": "Contact us", "submitText": "Send", "successMessage": "Thank you for your message.",
            "inputs": [
              { "type": "siteCodeInput", "key": "code", "fields": { "label": "Code", "required": false, "name": "code" } },
              { "type": "formShortTextInput", "key": "name", "fields": { "label": "Your name", "required": true, "name": "name" } },
              { "type": "formEmailInput", "key": "email", "fields": { "label": "Email", "required": true, "name": "email", "helpText": "We answer by email." } },
              { "type": "formChoiceInput", "key": "topic", "fields": { "label": "Topic", "helpText": "Choose a topic.", "required": true, "name": "topic", "options": [
                { "type": "formOption", "key": "general", "fields": { "label": "General" } },
                { "type": "formOption", "key": "help", "fields": { "label": "Help" } } ] } },
              { "type": "formMultipleChoiceInput", "key": "topics", "fields": { "label": "More topics", "helpText": "Pick any that fit.", "required": true, "name": "topics", "options": [
                { "type": "formOption", "key": "tips", "fields": { "label": "Tips" } },
                { "type": "formOption", "key": "repairs", "fields": { "label": "Repairs" } } ] } },
              { "type": "formLongTextInput", "key": "message", "fields": { "label": "Message", "required": false, "name": "message" } },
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
        ["answers"] = new JsonObject { ["name"] = "Ada", ["email"] = "ada@example.com", ["topic"] = "general", ["topics"] = "tips", ["agree"] = "true" },
    };

    private static List<KeyValuePair<string, string>> PlainFields(string email = "ada@example.com", string name = "Ada",
        string instance = "0", bool withTopic = true, string page = "/en/contact")
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("form", FormId.ToString()), new("locale", "en"), new("page", page),
            new("answers[name]", name), new("answers[email]", email),
        };
        if (instance.Length > 0)
        {
            fields.Add(new("instance", instance));
        }
        if (withTopic)
        {
            fields.Add(new("answers[topic]", "general"));
        }
        fields.Add(new("answers[topics]", "tips"));
        fields.Add(new("answers[agree]", "true"));
        fields.Add(new("hidden", ""));
        return fields;
    }

    private sealed class EarlierCookie : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, following) =>
            {
                context.Response.Headers.Append("Set-Cookie", "earlier=1; Path=/");
                await following();
            });
            next(app);
        };
    }

    /// <summary>A stand-in CMS host that answers the submit endpoint with a chosen status.</summary>
    private sealed class FakeCms : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private FakeCms(WebApplication app, Uri address)
        {
            _app = app;
            Address = address;
        }

        public Uri Address { get; }

        public int Status { get; set; } = 200;

        public string? SuccessPage { get; set; }

        public int Requests;

        public static async Task<FakeCms> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
            var app = builder.Build();
            FakeCms? self = null;
            app.Run(async context =>
            {
                Interlocked.Increment(ref self!.Requests);
                context.Response.StatusCode = self.Status;
                if (self.Status == 200)
                {
                    context.Response.ContentType = "application/json";
                    var successPage = self.SuccessPage is null ? "null" : System.Text.Json.JsonSerializer.Serialize(self.SuccessPage);
                    await context.Response.WriteAsync($$"""{"status":"sent","successMessage":"Thank you for your message.","successPage":{{successPage}}}""");
                }
                else if (self.Status == 422)
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"status":"problems","problems":{"email":"Enter a valid email address."}}""");
                }
            });
            await app.StartAsync();
            var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
            self = new FakeCms(app, address);
            return self;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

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
        Assert.Contains("<span class=\"aronia-form-required\" aria-hidden=\"true\">Required</span>", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-site-input", page.Text, StringComparison.Ordinal);
        // Required fields say so visibly, with the text hidden from assistive technology so required isn't read twice.
        Assert.Matches("<span class=\"aronia-form-required\" aria-hidden=\"true\">Required</span>", page.Text);
        Assert.Contains("required", page.Text, StringComparison.Ordinal);
        // aria-describedby is left out when there is nothing to describe, and a choice group's fieldset carries it.
        Assert.DoesNotContain("aria-describedby=\"\"", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-describedby", Regex.Match(page.Text, "<input type=\"text\" id=\"[^\"]+\" name=\"answers\\[name\\]\"[^>]*>").Value, StringComparison.Ordinal);
        Assert.Matches("aria-describedby=\"[^\"]+-help\"", Regex.Match(page.Text, "<input type=\"email\" id=\"[^\"]+\" name=\"answers\\[email\\]\"[^>]*>").Value);
        var fieldsets = Regex.Matches(page.Text, "<fieldset[^>]*class=\"aronia-form-choices\"[^>]*>").Select(m => m.Value).ToList();
        Assert.Equal(2, fieldsets.Count);
        // One choice is a radiogroup and may say aria-required; several choices may not and lets the visible Required text be read.
        Assert.Contains("role=\"radiogroup\"", fieldsets[0], StringComparison.Ordinal);
        Assert.Contains("aria-required=\"true\"", fieldsets[0], StringComparison.Ordinal);
        Assert.Matches("aria-describedby=\"[^\"]+-help\"", fieldsets[0]);
        Assert.DoesNotContain("aria-required", fieldsets[1], StringComparison.Ordinal);
        Assert.Matches("aria-describedby=\"[^\"]+-help\"", fieldsets[1]);
        Assert.Contains("<legend>More topics <span class=\"aronia-form-required\">Required</span></legend>", page.Text, StringComparison.Ordinal);
        Assert.Matches("<label for=\"[^\"]+\">Your name <span class=\"aronia-form-required\" aria-hidden=\"true\">Required</span></label>", page.Text);
        // A required checkbox says aria-invalid="false" while it has no error.
        Assert.Contains("aria-invalid=\"false\"", Regex.Match(page.Text, "<input type=\"checkbox\" id=\"[^\"]+\" name=\"answers\\[agree\\]\"[^>]*>").Value, StringComparison.Ordinal);
        Assert.Contains("autocomplete=\"name\"", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("autocomplete", Regex.Match(page.Text, "<textarea[^>]*>").Value, StringComparison.Ordinal);
        Assert.DoesNotContain("autocomplete", Regex.Match(page.Text, "<input[^>]*name=\"answers\\[code\\]\"[^>]*>").Value, StringComparison.Ordinal);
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
        var reply = await PostFormAsync(host, PlainFields());
        Assert.Equal((HttpStatusCode.SeeOther, "no-store"),
            (reply.Status, reply.Header("Cache-Control")));
        Assert.Matches("^/en/contact\\?aronia_form=[0-9a-f]{32}$", reply.Header("Location")!);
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
        // The message needs both the cookie and the query parameter.
        var cookieOnly = await host.GetAsync("/en/contact", headers: ("Cookie", cookie!));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (cookieOnly.Status, cookieOnly.Header("Cache-Control")));
        Assert.DoesNotContain("aronia-form-sent", cookieOnly.Text, StringComparison.Ordinal);
        var shown = await host.GetAsync(reply.Header("Location")!, headers: ("Cookie", cookie!));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (shown.Status, shown.Header("Cache-Control")));
        Assert.Null(shown.Header("X-Aronia-Cache"));
        Assert.Contains("aronia-form-sent", shown.Text, StringComparison.Ordinal);
        Assert.Contains("Thank you for your message.", shown.Text, StringComparison.Ordinal);
        Assert.Matches("<p class=\"aronia-form-sent\" role=\"status\" tabindex=\"-1\" autofocus>", shown.Text);
        Assert.DoesNotContain("data-aronia-form", shown.Text, StringComparison.Ordinal);
        Assert.Equal("strict-origin-when-cross-origin", reply.Header("Referrer-Policy"));
        Assert.NotEqual("no-referrer", reply.Header("Referrer-Policy"));
        // Nobody else sees the message: the kept page is still the plain form.
        var anyone = await host.GetAsync("/en/contact");
        Assert.Equal(("hit", false), (anyone.Header("X-Aronia-Cache"), anyone.Text.Contains("aronia-form-sent", StringComparison.Ordinal)));
        Assert.Contains("data-aronia-form", anyone.Text, StringComparison.Ordinal);
        // Another form's cookie doesn't show this one's message.
        var other = await host.GetAsync("/en/contact", headers: ("Cookie", $"{FormSentCookie.Name}={Guid.CreateVersion7():D}:0"));
        Assert.DoesNotContain("aronia-form-sent", other.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_long_answer_that_starts_with_a_line_break_keeps_it_when_the_page_is_drawn_again()
    {
        await using var host = await StartAsync();
        List<KeyValuePair<string, string>> fields = [.. PlainFields("not an email"), new("answers[message]", "\nHello <b>")];
        var reply = await PostFormAsync(host, fields);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        // A browser drops the first line break after <textarea>, also one written as a character reference.
        var written = Regex.Match(reply.Text, "<textarea[^>]*>([^<]*)</textarea>").Groups[1].Value;
        Assert.Equal("\n\nHello <b>", WebUtility.HtmlDecode(written));
        var empty = await host.GetAsync("/en/contact");
        Assert.Matches("<textarea[^>]*></textarea>", empty.Text);
    }

    [Fact]
    public async Task An_invalid_plain_form_post_renders_the_page_again_with_422_the_errors_and_the_answers()
    {
        await using var host = await StartAsync(cache: true);
        Assert.Equal("miss", (await host.GetAsync("/en/contact")).Header("X-Aronia-Cache"));
        var reply = await PostFormAsync(host, PlainFields("not an email", withTopic: false));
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
        Assert.Contains("Choose a topic.", reply.Text, StringComparison.Ordinal);
        // A choice group's fieldset carries the help and the error; its radio buttons do not repeat them.
        var fieldset = Regex.Match(reply.Text, "<fieldset[^>]*class=\"aronia-form-choices\"[^>]*>").Value;
        Assert.Contains("aria-invalid=\"true\"", fieldset, StringComparison.Ordinal);
        Assert.Matches("aria-describedby=\"[^\"]+-help [^\"]+-error\"", fieldset);
        foreach (Match radio in Regex.Matches(reply.Text, "<input type=\"radio\"[^>]*>"))
        {
            Assert.DoesNotContain("aria-describedby", radio.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("aria-invalid", radio.Value, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("aria-describedby=\"\"", reply.Text, StringComparison.Ordinal);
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
        // An untrusted X-Forwarded-Host never makes another origin the site's own, and the scheme is compared too.
        var spoofed = await host.GetAsync(Submit, HttpMethod.Post, new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Origin", "https://evil.example.net"), ("X-Forwarded-Host", "evil.example.net"));
        Assert.Equal(HttpStatusCode.Forbidden, spoofed.Status);
        var scheme = await host.GetAsync(Submit, HttpMethod.Post, new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"),
            ("Origin", "http://www.example.com"));
        Assert.Equal(HttpStatusCode.Forbidden, scheme.Status);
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
        // Before the body is read the visitor's language isn't known: the script has the right text.
        Assert.Equal("""{"status":"retry"}""", second.Text);
        Assert.DoesNotContain("203.0.113.50", second.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("198.51.100.2", second.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_forwarded_public_host_counts_only_from_a_known_proxy()
    {
        async Task<Reply> PostAsync(AroniaTestHost host, string url, string origin, string forwardedHost)
        {
            var content = new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json");
            return await host.GetAsync(url, HttpMethod.Post, content,
                ("Origin", origin), ("X-Forwarded-Host", forwardedHost), ("X-Forwarded-Proto", "https"));
        }

        // Without a trusted proxy the request URL stays the internal one, so neither a spoofed nor a public host passes.
        await using var untrusted = await StartAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(untrusted, "http://internal.example/__aronia/form", "https://evil.example.net", "evil.example.net")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(untrusted, "http://internal.example/__aronia/form", Www, "www.example.com")).Status);
        Assert.Equal(0, await SubmissionsAsync(untrusted));

        // A known proxy's X-Forwarded-Host is ignored until ForwardHost is on.
        await using var known = await StartAsync(extra: new Dictionary<string, string?>
        {
            ["Aronia:ForwardedHeaders:KnownProxies:0"] = "127.0.0.1",
        });
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(known, "http://internal.example/__aronia/form", Www, "www.example.com")).Status);
        Assert.Equal(0, await SubmissionsAsync(known));

        // With ForwardHost on, the known proxy's X-Forwarded-Host and X-Forwarded-Proto give the request its public origin.
        await using var trusted = await StartAsync(extra: new Dictionary<string, string?>
        {
            ["Aronia:ForwardedHeaders:KnownProxies:0"] = "127.0.0.1",
            ["Aronia:ForwardedHeaders:ForwardHost"] = "true",
        });
        var accepted = await PostAsync(trusted, "http://internal.example/__aronia/form", Www, "www.example.com");
        Assert.Equal(HttpStatusCode.OK, accepted.Status);
        Assert.Equal(1, await SubmissionsAsync(trusted));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(trusted, "http://internal.example/__aronia/form", "https://evil.example.net", "www.example.com")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(trusted, "http://internal.example/__aronia/form", "http://www.example.com", "www.example.com")).Status);

        // Preview's entry reads the same public origin.
        var token = (string)(await trusted.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Json["secret"]!;
        var form = () => new FormUrlEncodedContent([new("token", token), new("path", "/en/contact")]);
        var enter = await trusted.GetAsync("http://internal.example/__aronia/preview", HttpMethod.Post, form(),
            ("Origin", Www), ("X-Forwarded-Host", "www.example.com"), ("X-Forwarded-Proto", "https"));
        Assert.Equal(HttpStatusCode.SeeOther, enter.Status);
        var spoofedEnter = await trusted.GetAsync("http://internal.example/__aronia/preview", HttpMethod.Post, form(),
            ("Origin", "https://evil.example.net"), ("X-Forwarded-Host", "www.example.com"), ("X-Forwarded-Proto", "https"));
        Assert.Equal(HttpStatusCode.Forbidden, spoofedEnter.Status);
        var untrustedEnter = await untrusted.GetAsync("http://internal.example/__aronia/preview", HttpMethod.Post, form(),
            ("Origin", Www), ("X-Forwarded-Host", "www.example.com"), ("X-Forwarded-Proto", "https"));
        Assert.Equal(HttpStatusCode.Forbidden, untrustedEnter.Status);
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
        // Another origin, a media type neither accepts, or a GET.
        var get = await host.GetAsync(Submit);
        Assert.Equal((HttpStatusCode.MethodNotAllowed, "POST"), (get.Status, get.Header("Allow")));
        var media = await host.GetAsync(Submit, HttpMethod.Post, new StringContent("x", Encoding.UTF8, "text/plain"), ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal((HttpStatusCode.UnsupportedMediaType, "no-store"), (media.Status, media.Header("Cache-Control")));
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
        var reply = await PostFormAsync(host, PlainFields("not an email", "Second", instance: "1"));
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
    public async Task A_success_page_that_is_not_a_same_site_path_is_not_sent_on()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests).");
        await using var cms = await FakeCms.StartAsync();
        cms.SuccessPage = "https://evil.example.net/thanks";
        await using var content = await StartAsync();
        await using var site = await content.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Roles"] = "site",
            ["Aronia:Forms:Forward:Url"] = cms.Address.GetLeftPart(UriPartial.Authority),
            ["Aronia:Forms:Forward:Token"] = "test-token",
        });
        // JSON: the answer carries no successPage it may not follow.
        var json = await PostJsonAsync(site, Body());
        Assert.Equal(HttpStatusCode.OK, json.Status);
        Assert.Equal("""{"status":"sent","successMessage":"Thank you for your message.","successPage":null}""", json.Text);
        // Plain: the posted page with the sent cookie, not the other site.
        var plain = await PostFormAsync(site, PlainFields());
        Assert.Equal(HttpStatusCode.SeeOther, plain.Status);
        Assert.Matches("^/en/contact\\?aronia_form=[0-9a-f]{32}$", plain.Header("Location")!);
        Assert.NotNull(CookieOf(plain));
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
    public async Task A_stale_or_other_sites_preview_cookie_does_not_refuse_a_post()
    {
        await using var host = await StartAsync();
        // A stale token: the page is published, and the post is too.
        const string Stale = "Cookie";
        var stale = "aronia_preview=arp_aaaaaaaaaaaaaaaaaaaaaaaa";
        var page = await host.GetAsync("/en/contact", headers: (Stale, stale));
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("data-aronia-form", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia-form-preview", page.Text, StringComparison.Ordinal);
        var posted = await PostJsonAsync(host, Body(), (Stale, stale));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (posted.Status, posted.Header("Cache-Control")));
        Assert.Equal("sent", (string?)JsonNode.Parse(posted.Text)!["status"]);
        Assert.Equal(1, await SubmissionsAsync(host));

        // A preview token of another site: the site ignores it, and the post still goes through as published.
        var other = await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "hosts", ["shared"] = true });
        Assert.Equal(HttpStatusCode.Created, other.Status);
        var cookie = "aronia_preview=" + (string)other.Json["secret"]!;
        var otherPage = await host.GetAsync("/en/contact", headers: (Stale, cookie));
        Assert.Equal(HttpStatusCode.OK, otherPage.Status);
        Assert.DoesNotContain("aronia-form-preview", otherPage.Text, StringComparison.Ordinal);
        var otherPosted = await PostJsonAsync(host, Body(), (Stale, cookie));
        Assert.Equal(HttpStatusCode.OK, otherPosted.Status);
        Assert.Equal(2, await SubmissionsAsync(host));
    }

    [Fact]
    public async Task The_message_redirect_adds_a_fresh_query_parameter_that_is_never_cached()
    {
        await using var host = await StartAsync(cache: true);
        var first = await PostFormAsync(host, PlainFields());
        var location1 = first.Header("Location")!;
        Assert.Matches("^/en/contact\\?aronia_form=[0-9a-f]{32}$", location1);
        var cookie = CookieOf(first)!;
        var second = await PostFormAsync(host, PlainFields());
        var location2 = second.Header("Location")!;
        Assert.Matches("^/en/contact\\?aronia_form=[0-9a-f]{32}$", location2);
        Assert.NotEqual(location1, location2);

        // With the cookie the message shows, no-store, never from or into the cache, and no form parameter in the canonical URL.
        var shown = await host.GetAsync(location1, headers: ("Cookie", cookie));
        Assert.Equal((HttpStatusCode.OK, "no-store"), (shown.Status, shown.Header("Cache-Control")));
        Assert.Null(shown.Header("X-Aronia-Cache"));
        Assert.Contains("aronia-form-sent", shown.Text, StringComparison.Ordinal);
        Assert.Contains("Thank you for your message.", shown.Text, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"canonical\" href=\"https://www.example.com/en/contact\"", shown.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia_form=", Regex.Match(shown.Text, "<link rel=\"canonical\"[^>]*>").Value, StringComparison.Ordinal);

        // The parameter alone (a shared address) shows only the form, is no-store and is never kept in the page cache.
        var shared = await host.GetAsync(location1);
        Assert.Equal((HttpStatusCode.OK, "no-store"), (shared.Status, shared.Header("Cache-Control")));
        Assert.Null(shared.Header("X-Aronia-Cache"));
        Assert.DoesNotContain("aronia-form-sent", shared.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-form", shared.Text, StringComparison.Ordinal);
        // A plain request is still cached as usual.
        Assert.Equal("miss", (await host.GetAsync("/en/contact")).Header("X-Aronia-Cache"));
        Assert.Equal("hit", (await host.GetAsync("/en/contact")).Header("X-Aronia-Cache"));
    }

    [Fact]
    public async Task Drawing_the_page_again_with_422_429_or_503_logs_nothing()
    {
        var logs = new Logged();
        await using var host = await StartAsync(logs: logs);
        var reply = await PostFormAsync(host, PlainFields("not an email"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        Assert.DoesNotContain(logs.Lines, line => line.Contains("Headers are read-only", StringComparison.OrdinalIgnoreCase)
            || line.Contains("failed", StringComparison.OrdinalIgnoreCase) || line.Contains("Taking a form post", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains("Ada", StringComparison.Ordinal) || line.Contains("not an email", StringComparison.Ordinal));

        // A site-only host whose CMS answers 429 or 503 draws the page again too, and logs no failure either.
        await using var cms = await FakeCms.StartAsync();
        var siteLogs = new Logged();
        await using var content = await StartAsync(logs: siteLogs);
        await using var site = await content.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Roles"] = "site",
            ["Aronia:Forms:Forward:Url"] = cms.Address.GetLeftPart(UriPartial.Authority),
            ["Aronia:Forms:Forward:Token"] = "test-token",
        });
        foreach (var status in new[] { 429, 503 })
        {
            cms.Status = status;
            while (siteLogs.Lines.TryDequeue(out _))
            {
            }
            var drawn = await PostFormAsync(site, PlainFields());
            Assert.Equal(status, (int)drawn.Status);
            Assert.Contains("Something went wrong. Your answers are still here. Please try again.", drawn.Text, StringComparison.Ordinal);
            Assert.Contains("value=\"Ada\"", drawn.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(siteLogs.Lines, line => line.Contains("Headers are read-only", StringComparison.OrdinalIgnoreCase)
                || line.Contains("failed", StringComparison.OrdinalIgnoreCase) || line.Contains("Taking a form post", StringComparison.Ordinal));
            Assert.DoesNotContain(siteLogs.Lines, line => line.Contains("Ada", StringComparison.Ordinal) || line.Contains("ada@example.com", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_page_drawn_on_a_host_that_is_not_the_sites_own_can_be_posted_from()
    {
        await using var host = await SiteHost.StartAsync(site: "hosts");
        await host.SeedAsync(
            SiteHost.Page("home", "home", null, "Home", site: "hosts"),
            FormStep("hosts"),
            $$"""{ "create": "formPage", "key": "{{PageKey}}", "site": "hosts", "parent": { "$key": "home" }, "locale": "en", "fields": { "slug": "contact", "heading": "Contact us", "form": { "$key": "{{FormKey}}" } } }""");
        const string Away = "http://localhost:8080";
        var page = await host.GetAsync(Away + "/contact");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("data-aronia-form", page.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"page\" value=\"/contact\"", page.Text, StringComparison.Ordinal);
        var reply = await host.GetAsync(Away + Submit, HttpMethod.Post,
            new StringContent(Body("/contact").ToJsonString(), Encoding.UTF8, "application/json"),
            ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(HttpStatusCode.OK, reply.Status);
        Assert.Equal("sent", (string?)JsonNode.Parse(reply.Text)!["status"]);
        await using var db = await TestDb.OpenAsync(host);
        Assert.Equal(1, await db.NumberAsync(db.Of("SELECT count(*) FROM aronia.forms_submissions WHERE site_id = 'hosts'", "SELECT count(*) FROM forms_submissions WHERE site_id = 'hosts'")));
    }

    [Fact]
    public async Task A_post_without_instance_uses_the_first_form()
    {
        await using var host = await StartAsync();
        var reply = await PostFormAsync(host, PlainFields("not an email", instance: ""));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        Assert.Contains("There are problems with your answers.", reply.Text, StringComparison.Ordinal);
        Assert.Contains("Enter a valid email address.", reply.Text, StringComparison.Ordinal);
        Assert.Contains("value=\"Ada\"", reply.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Setting_the_sent_cookie_keeps_earlier_cookies()
    {
        await using var host = await StartAsync(more: cms => cms.Services.AddSingleton<IStartupFilter, EarlierCookie>());
        var reply = await PostFormAsync(host, PlainFields());
        Assert.Equal(HttpStatusCode.SeeOther, reply.Status);
        Assert.Contains(reply.Cookies, cookie => cookie.StartsWith("earlier=1", StringComparison.Ordinal));
        Assert.Contains(reply.Cookies, cookie => cookie.StartsWith(FormSentCookie.Name + "=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_rate_limit_is_taken_before_the_body_and_after_the_origin_check()
    {
        await using var host = await StartAsync(extra: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
        });
        host.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.60");
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(host, Body())).Status);
        // Another origin is refused before the limit is asked, and the limit before the body is read.
        var cross = await host.GetAsync(Submit, HttpMethod.Post,
            new StringContent(Body().ToJsonString(), Encoding.UTF8, "application/json"), ("Origin", "https://evil.example.net"));
        Assert.Equal(HttpStatusCode.Forbidden, cross.Status);
        var large = Body();
        large["answers"] = new JsonObject { ["name"] = new string('a', FormSubmissions.MaxBodyBytes), ["email"] = "ada@example.com", ["agree"] = "true" };
        var refused = await PostJsonAsync(host, large);
        Assert.Equal((HttpStatusCode.TooManyRequests, "no-store"), (refused.Status, refused.Header("Cache-Control")));
        Assert.Equal(1, await SubmissionsAsync(host));
    }

    [Fact]
    public async Task A_sites_own_form_markup_works_with_and_without_the_script()
    {
        await using var host = await StartAsync();
        await host.SeedAsync($$"""
            { "create": "formPage", "key": "custom-contact", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                "slug": "custom", "heading": "Custom contact", "form": { "$key": "{{FormKey}}" }, "customForm": true } }
            """);
        var page = await host.GetAsync("/en/custom");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("data-custom-form", page.Text, StringComparison.Ordinal);
        Assert.Contains("action=\"/__aronia/form\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-form", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-try-again=", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-cannot-send=", page.Text, StringComparison.Ordinal);
        Assert.Contains("src=\"/__aronia/forms.js?v=", page.Text, StringComparison.Ordinal);
        Assert.Contains($"name=\"form\" value=\"{FormId}\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-input=\"email\"", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-aronia-error-id=", page.Text, StringComparison.Ordinal);
        Assert.Contains("class=\"aronia-form-protection\"", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"aronia-form-field", page.Text, StringComparison.Ordinal);

        // Without JavaScript: a 422 draws the site's markup with its problems and kept answers.
        var invalid = await PostFormAsync(host, PlainFields("not an email", page: "/en/custom"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.Status);
        Assert.Contains("data-custom-form", invalid.Text, StringComparison.Ordinal);
        Assert.Contains("value=\"Ada\"", invalid.Text, StringComparison.Ordinal);
        Assert.Contains("Enter a valid email address.", invalid.Text, StringComparison.Ordinal);
        Assert.Contains("name=\"page\" value=\"/en/custom\"", invalid.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("value=\"not an email\"", Regex.Match(invalid.Text, "<span data-custom-email-error>.*?</span>").Value, StringComparison.Ordinal);

        // And a successful plain post shows the sent state the site's markup draws.
        var sent = await PostFormAsync(host, PlainFields(page: "/en/custom"));
        Assert.Equal(HttpStatusCode.SeeOther, sent.Status);
        var cookie = CookieOf(sent);
        Assert.NotNull(cookie);
        var shown = await host.GetAsync(sent.Header("Location")!, headers: ("Cookie", cookie!));
        Assert.Equal(HttpStatusCode.OK, shown.Status);
        Assert.Contains("data-custom-sent", shown.Text, StringComparison.Ordinal);
        Assert.Contains("Thank you for your message.", shown.Text, StringComparison.Ordinal);
        // The script is the one page script, at the address FormContext gave.
        var script = Regex.Match(page.Text, "src=\"(/__aronia/forms\\.js\\?v=[0-9a-f]{16})\"").Groups[1].Value;
        var served = await host.GetAsync(script);
        Assert.Equal(HttpStatusCode.OK, served.Status);
        Assert.Contains("aroniaSubmissionId", served.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_post_for_an_apps_page_a_page_endpoint_or_a_404_draws_the_form_alone()
    {
        var counter = new PostCounter();
        await using var host = await StartAsync(more: cms =>
        {
            cms.Services.AddSingleton(counter);
            cms.Services.AddSingleton<IAroniaEndpoints, CounterEndpoints>();
        });
        foreach (var page in new[] { "/en/search", "/en/post-counter", "/en/nope" })
        {
            var reply = await PostFormAsync(host, PlainFields("not an email", page: page));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
            Assert.Contains("data-aronia-form", reply.Text, StringComparison.Ordinal);
            Assert.Contains("value=\"Ada\"", reply.Text, StringComparison.Ordinal);
            Assert.Contains("Enter a valid email address.", reply.Text, StringComparison.Ordinal);
            Assert.Contains($"name=\"page\" value=\"{page}\"", reply.Text, StringComparison.Ordinal);
            Assert.Contains("<title>Contact us</title>", reply.Text, StringComparison.Ordinal);
            Assert.Contains("<h1>Contact us</h1>", reply.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Counter page", reply.Text, StringComparison.Ordinal);
        }
        // A post never runs a page endpoint.
        Assert.Equal(0, counter.Hits);
    }

    [Fact]
    public async Task A_site_only_host_limits_every_post_before_the_body()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests).");
        await using var cms = await FakeCms.StartAsync();
        var logs = new Logged();
        await using var content = await StartAsync(logs: logs, extra: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Query:PerNetwork"] = "1",
            ["Aronia:RateLimits:Query:PerPrefix"] = "100",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "100",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
        });
        await using var site = await content.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Roles"] = "site",
            ["Aronia:Forms:Forward:Url"] = cms.Address.GetLeftPart(UriPartial.Authority),
            ["Aronia:Forms:Forward:Token"] = "test-token",
        });
        site.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.80");
        var first = await PostFormAsync(site, PlainFields());
        Assert.Equal(HttpStatusCode.SeeOther, first.Status);
        Assert.Equal(1, cms.Requests);
        // A JSON post is counted too, before its body is read (even one over 256 KiB).
        var large = Body();
        large["answers"] = new JsonObject { ["name"] = new string('a', FormSubmissions.MaxBodyBytes), ["email"] = "ada@example.com", ["agree"] = "true" };
        var refused = await PostJsonAsync(site, large);
        Assert.Equal((HttpStatusCode.TooManyRequests, "no-store"), (refused.Status, refused.Header("Cache-Control")));
        Assert.Equal("""{"status":"retry"}""", refused.Text);
        Assert.NotNull(refused.Header("Retry-After"));
        Assert.Equal(1, cms.Requests);
    }

    [Fact]
    public async Task A_form_in_the_layout_is_drawn_once_in_the_answer()
    {
        await using var host = await StartAsync();
        foreach (var place in new[] { "layout-header", "layout-footer" })
        {
            var page = "/en/" + place;
            var drawn = await host.GetAsync(page);
            Assert.Equal(HttpStatusCode.NotFound, drawn.Status);
            Assert.Single(Regex.Matches(drawn.Text, "data-aronia-form").Cast<System.Text.RegularExpressions.Match>());
            // Several posts, since the layout's form and the page's are read at the same time and either may be first.
            for (var post = 0; post < 25; post++)
            {
                var reply = await PostFormAsync(host, PlainFields("not an email", page: page));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
                Assert.Contains("<title>Contact us</title>", reply.Text, StringComparison.Ordinal);
                Assert.Contains("<h1>Contact us</h1>", reply.Text, StringComparison.Ordinal);
                Assert.Single(Regex.Matches(reply.Text, "data-aronia-form").Cast<System.Text.RegularExpressions.Match>());
                var ids = Regex.Matches(reply.Text, "(?:^|\\s)id=\"(aronia-form-[^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
                Assert.NotEmpty(ids);
                Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
                Assert.Contains("Enter a valid email address.", reply.Text, StringComparison.Ordinal);
                Assert.Contains("value=\"Ada\"", reply.Text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task Another_form_in_the_layout_never_takes_the_posted_forms_answers()
    {
        await using var host = await StartAsync();
        await host.SeedAsync("""
            { "create": "form", "key": "newsletter-form", "site": "main", "locale": "en", "fields": {
                "title": "Newsletter", "submitText": "Sign up", "successMessage": "Welcome.", "inputs": [
                  { "type": "formEmailInput", "key": "email", "fields": { "label": "Newsletter address", "required": true, "name": "email" } } ] } }
            """);
        var newsletter = Id("newsletter-form").ToString("N");
        foreach (var instance in new[] { "0", "1" })
        {
            for (var post = 0; post < 10; post++)
            {
                var reply = await PostFormAsync(host, PlainFields("not an email", instance: instance, page: "/en/newsletter-footer"));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
                Assert.Contains("value=\"Ada\"", reply.Text, StringComparison.Ordinal);
                Assert.Contains("Email: Enter a valid email address.", reply.Text, StringComparison.Ordinal);
                Assert.Contains($" id=\"aronia-form-{FormId:N}-{instance}-errors\"", reply.Text, StringComparison.Ordinal);
                Assert.Contains($" id=\"aronia-form-{newsletter}-0-0\"", reply.Text, StringComparison.Ordinal);
                Assert.DoesNotContain($" id=\"aronia-form-{newsletter}-0-errors\"", reply.Text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task A_view_that_is_given_another_form_takes_a_number_of_that_form()
    {
        await using var host = await StartAsync();
        await host.SeedAsync($$"""
            { "create": "formPage", "key": "switching", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                "slug": "switching-footer", "heading": "Contact", "form": { "$key": "{{FormKey}}" } } }
            """);
        var page = await host.GetAsync("/en/switching-footer");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Equal(2, Regex.Matches(page.Text, $"name=\"form\" value=\"{FormId}\"").Count);
        var ids = Regex.Matches(page.Text, " id=\"(aronia-form-[^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task A_site_can_replace_only_the_wrapper_and_the_button_and_still_use_input_views()
    {
        await using var host = await StartAsync();
        await host.SeedAsync($$"""
            { "create": "formPage", "key": "wrapper-contact", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                "slug": "wrapper", "heading": "Wrapper contact", "form": { "$key": "{{FormKey}}" }, "wrapperForm": true } }
            """);
        var page = await host.GetAsync("/en/wrapper");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("data-wrapper-form", page.Text, StringComparison.Ordinal);
        Assert.Contains("data-wrapper-button", page.Text, StringComparison.Ordinal);
        // The package's input views rendered inside the site's wrapper, reading the cascading FormContext.
        Assert.Contains(">Your name <span class=\"aronia-form-required\" aria-hidden=\"true\">Required</span></label>", page.Text, StringComparison.Ordinal);
        Assert.Contains("type=\"email\"", page.Text, StringComparison.Ordinal);
        var reply = await PostFormAsync(host, PlainFields("not an email", page: "/en/wrapper"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reply.Status);
        Assert.Contains("data-wrapper-form", reply.Text, StringComparison.Ordinal);
        // form.Fields brings the wrapper the script looks for, and the error text that aria-describedby names.
        Assert.Contains("data-aronia-input=\"email\"", reply.Text, StringComparison.Ordinal);
        var described = Regex.Matches(reply.Text, "aria-describedby=\"([^\"]+)\"").SelectMany(m => m.Groups[1].Value.Split(' ')).ToList();
        Assert.Contains(described, id => id.EndsWith("-error", StringComparison.Ordinal));
        Assert.All(described, id => Assert.Contains($"id=\"{id}\"", reply.Text, StringComparison.Ordinal));
        Assert.Contains("value=\"not an email\"", reply.Text, StringComparison.Ordinal);
        Assert.Contains("Enter a valid email address.", reply.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_post_with_an_instance_that_isnt_one_to_three_digits_is_refused()
    {
        await using var host = await StartAsync();
        foreach (var instance in new[] { "abc", "1234", "-1", "1<script>" })
        {
            var reply = await PostFormAsync(host, PlainFields(instance: instance));
            Assert.Equal(HttpStatusCode.BadRequest, reply.Status);
            Assert.Empty(reply.Cookies);
            Assert.DoesNotContain("<script>", reply.Text, StringComparison.Ordinal);
        }
        Assert.Equal(0, await SubmissionsAsync(host));
    }

    [Theory]
    [InlineData("development")]
    [InlineData("production")]
    public async Task A_view_that_throws_while_redrawing_a_post_logs_only_the_type_and_stack(string environment)
    {
        const string Secret = "UNIQUE-ANSWER-REVIEW-2";
        const string Message = "The view failed with the answer";
        var logs = new Logged();
        var seeded = await SiteHost.StartAsync(more: cms => cms.Services.AddSingleton<ILoggerProvider>(logs)).SeededAsync();
        await seeded.SeedAsync($$"""
            { "create": "form", "key": "broken-form", "site": "main", "locale": "en", "fields": {
                "title": "Broken", "submitText": "Send", "successMessage": "Sent.",
                "inputs": [
                  { "type": "formEmailInput", "key": "email", "fields": { "label": "Email", "required": true, "name": "email" } },
                  { "type": "throwingInput", "key": "secret", "fields": { "label": "Secret" } } ] } }
            """, $$"""
            { "create": "formPage", "key": "broken", "site": "main", "parent": { "$key": "home" }, "locale": "en", "fields": {
                "slug": "broken", "heading": "Broken", "form": { "$key": "broken-form" } } }
            """);
        await using var host = environment == "production"
            ? await seeded.RestartAsync(new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = "production",
                ["Aronia:Authoring:DevelopmentToken"] = null,
            })
            : seeded;
        var traced = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) || source.Name.StartsWith("Aronia", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                foreach (var tag in activity.TagObjects) traced.Enqueue($"{tag.Key}={tag.Value}");
                foreach (var item in activity.Events) traced.Enqueue($"{item.Name}:{string.Join(';', item.Tags.Select(t => $"{t.Key}={t.Value}"))}");
            },
        };
        ActivitySource.AddActivityListener(listener);
        var fields = PlainFields("not an email", page: "/en/broken");
        fields[0] = new("form", Id("broken-form").ToString());
        fields.Add(new("answers[secret]", Secret));
        var reply = await PostFormAsync(host, fields);
        Assert.Equal(HttpStatusCode.InternalServerError, reply.Status);
        Assert.DoesNotContain(Secret, reply.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Message, reply.Text, StringComparison.Ordinal);
        Assert.Contains(logs.Lines, line => line.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.Contains(logs.Lines, line => line.Contains("ThrowingInputView", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Message, StringComparison.Ordinal));
        Assert.DoesNotContain(traced, line => line.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_rate_limit_keeps_a_plain_posts_answers_when_the_query_policy_allows()
    {
        await using var host = await StartAsync(extra: new Dictionary<string, string?>
        {
            ["Aronia:RateLimits:Enabled"] = "true",
            ["Aronia:RateLimits:Forms:PerNetwork"] = "1",
            ["Aronia:RateLimits:Forms:PerActor"] = "100",
            ["Aronia:RateLimits:Forms:PerPrefix"] = "100",
            ["Aronia:RateLimits:Query:PerNetwork"] = "1",
            ["Aronia:RateLimits:Query:PerPrefix"] = "100",
            ["Aronia:RateLimits:Query:PerActor"] = "100",
        });
        host.RemoteAddress = System.Net.IPAddress.Parse("203.0.113.70");
        Assert.Equal(HttpStatusCode.OK, (await PostJsonAsync(host, Body())).Status);
        // The forms limit refuses the plain post; the query policy still allows reading a page, so the body is read
        // and the posted page is drawn again with 429 and the answers kept.
        var first = await PostFormAsync(host, PlainFields());
        Assert.Equal((HttpStatusCode.TooManyRequests, "no-store"), (first.Status, first.Header("Cache-Control")));
        Assert.Contains("Something went wrong. Your answers are still here. Please try again.", first.Text, StringComparison.Ordinal);
        Assert.Contains("value=\"Ada\"", first.Text, StringComparison.Ordinal);
        // Now the query policy refuses too: a bare 429.
        var second = await PostFormAsync(host, PlainFields());
        Assert.Equal((HttpStatusCode.TooManyRequests, ""), (second.Status, second.Text));
        // A JSON post is refused without its body being read, even one over 256 KiB.
        var large = Body();
        large["answers"] = new JsonObject { ["name"] = new string('a', FormSubmissions.MaxBodyBytes), ["email"] = "ada@example.com", ["agree"] = "true" };
        var refused = await PostJsonAsync(host, large);
        Assert.Equal((HttpStatusCode.TooManyRequests, "no-store"), (refused.Status, refused.Header("Cache-Control")));
        Assert.Equal("""{"status":"retry"}""", refused.Text);
    }

    [Fact]
    public async Task An_ordinary_page_failure_still_logs_its_exception_message()
    {
        var logs = new Logged();
        var seeded = await SiteHost.StartAsync(more: cms => cms.Services.AddSingleton<ILoggerProvider>(logs)).SeededAsync();
        await using var host = await seeded.RestartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "test",
            ["Aronia:Authoring:DevelopmentToken"] = null,
        });
        var failed = await host.GetAsync("/en?fail");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        Assert.Contains(logs.Lines, line => line.Contains("InvalidOperationException", StringComparison.Ordinal)
            && line.Contains("The template failed.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_site_only_host_without_forward_settings_is_warned_at_startup()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests).");
        var logs = new Logged();
        await using var host = await SiteHost.StartAsync(configuration: new Dictionary<string, string?>(Public) { ["Aronia:Roles"] = "site" }, more: cms => cms.Services.AddSingleton<ILoggerProvider>(logs));
        Assert.Contains(logs.Lines, line => line.Contains("Aronia:Forms:Forward:Url", StringComparison.Ordinal) && line.Contains("Aronia:Forms:Forward:Token", StringComparison.Ordinal));
    }

    private sealed class PostCounter
    {
        public int Hits;
    }

    private sealed class CounterEndpoints(PostCounter counter) : IAroniaEndpoints
    {
        public void Map(Microsoft.AspNetCore.Routing.IEndpointRouteBuilder endpoints) =>
            endpoints.MapPageEndpoint<Home>("post-counter", () =>
            {
                counter.Hits++;
                return "Counter page";
            });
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
