using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Media.NetVips;
using Aronia.Razor.Tests.Examples;
using Aronia.Razor.Tests.Site;
using Aronia.TestStorage;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>What the docs show for a Razor site's own code runs (docs/spec/07-frontend.md#visitors-who-sign-in, #forms, #page-endpoints).</summary>
public sealed partial class DocsExampleTests
{
    [GeneratedRegex("^```\\w+ example=(\\S+)\n(.*?)^```", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Examples();

    [Fact]
    public void The_docs_show_the_code_that_runs_here()
    {
        var folder = Path.Combine(FixtureTests.Root(), "tests", "Aronia.Razor.Tests", "Examples");
        var app = File.ReadAllText(Path.Combine(folder, "ExampleApp.cs"));
        var shown = Examples().Matches(File.ReadAllText(Path.Combine(FixtureTests.Root(), "docs", "spec", "07-frontend.md")));
        Assert.Equal(["visitor-services", "visitor-groups", "ContactPage.razor", "form", "page-endpoints", "MoreStories.razor", "StoryPages.razor"], shown.Select(m => m.Groups[1].Value));
        foreach (Match example in shown)
        {
            var name = example.Groups[1].Value;
            var code = name.EndsWith(".razor", StringComparison.Ordinal) ? File.ReadAllText(Path.Combine(folder, name))
                : Regex.Match(app, $"#region {name}\n(.*?)^ *#endregion", RegexOptions.Multiline | RegexOptions.Singleline).Groups[1].Value;
            var indent = Regex.Match(code, "^ *").Length;
            Assert.Equal(string.Join('\n', code.TrimEnd().Split('\n').Select(line => line.Length > indent ? line[indent..] : line.Trim())), example.Groups[2].Value.TrimEnd());
        }
    }

    [Fact]
    public async Task Visitors_who_sign_in_get_their_pages_and_forms_are_the_apps_own()
    {
        await using var content = await StartAsync().SeededAsync([Page("plain", "form", "home", "Form"),
            .. Enumerable.Range(1, 10).Select(i => Page("story", $"more-{i}", "home", $"More {i}", $"\"rank\": {i + 100}"))]);
        await content.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'members' WHERE entry_id = '{Id("jam")}'");

        // An app as a Program.cs makes it, over the same content.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Public) { ["Aronia:Environment"] = "development", ["Aronia:Roles"] = "web" });
        ExampleApp.Services(builder.Services);
        builder.AddAronia(cms => ExampleApp.Cms(TestDb.Use(cms, content.ConnectionString).AddContentModel<SiteModel>().AddSite<MainSite>().AddSite<HostsSite>()
            .UseNetVips().UseFileSystemBlobs(Path.Combine(Path.GetTempPath(), "aronia-razor-tests"))));
        await using var app = builder.Build();
        app.MapAronia();
        ExampleApp.Endpoints(app);
        app.MapPageEndpoint<Home>("stories", () => new SitePageResult<StoryPages>());
        app.MapGet("/bare", () => new Microsoft.AspNetCore.Http.HttpResults.RazorComponentResult<BarePage>());
        await app.StartAsync(TestContext.Current.CancellationToken);

        async Task<Reply> Send(HttpMethod method, string path, string? cookie = null, params (string Name, string Value)[] form)
        {
            using var request = new HttpRequestMessage(method, "https://www.example.com" + path) { Content = form.Length > 0 ? new FormUrlEncodedContent(form.Select(f => KeyValuePair.Create(f.Name, f.Value))) : null };
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var client = new HttpClient(app.GetTestServer().CreateHandler());
            var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), response);
        }
        static string Cookies(Reply reply) => string.Join("; ", reply.Cookies.Select(c => c.Split(';')[0]));

        // A members-only page: the visitors' scheme's challenge (its sign-in page), never kept by a cache.
        var anonymous = await Send(HttpMethod.Get, "/en/jam");
        Assert.Equal(HttpStatusCode.Redirect, anonymous.Status);
        Assert.StartsWith("https://www.example.com/sign-in", anonymous.Header("Location"), StringComparison.Ordinal);
        Assert.Contains("no-store", anonymous.Header("Cache-Control"), StringComparison.Ordinal);
        var signedIn = Cookies(await Send(HttpMethod.Post, "/sign-in?group=members"));
        var page = await Send(HttpMethod.Get, "/en/jam", signedIn);
        Assert.Equal((HttpStatusCode.OK, "private, max-age=0"), (page.Status, page.Header("Cache-Control")));
        // Signed in, in no group that admits them: the scheme's Forbid (its access-denied page).
        var others = await Send(HttpMethod.Get, "/en/jam", Cookies(await Send(HttpMethod.Post, "/sign-in?group=others")));
        Assert.Equal(HttpStatusCode.Redirect, others.Status);
        Assert.Contains("AccessDenied", others.Header("Location"), StringComparison.Ordinal);

        // The form: shown, refused without its token, with a problem, and sent.
        var inbox = app.Services.GetRequiredService<Inbox>();
        var shown = await Send(HttpMethod.Get, "/contact");
        Assert.Contains("<h1>Contact us</h1>", shown.Text, StringComparison.Ordinal);
        Assert.Contains("no-store", shown.Header("Cache-Control"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Head, "/contact")).Status);
        var token = WebUtility.HtmlDecode(Regex.Match(shown.Text, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        var cookie = Cookies(shown);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "/contact", null, ("email", "kari@example.com"), ("message", "Hello"))).Status);
        var wrong = await Send(HttpMethod.Post, "/contact", cookie, ("email", "kari"), ("message", "Hello"), ("__RequestVerificationToken", token));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.Status);
        Assert.Contains("<p id=\"problem\" role=\"alert\">Write an email address we can answer.</p>", wrong.Text, StringComparison.Ordinal);
        Assert.Contains("value=\"kari\"", wrong.Text, StringComparison.Ordinal);
        Assert.Empty(inbox.Messages);
        var sent = await Send(HttpMethod.Post, "/contact", cookie, ("email", "kari@example.com"), ("message", "Hello"), ("__RequestVerificationToken", token));
        Assert.Equal((HttpStatusCode.Redirect, "/contact?sent=true"), (sent.Status, sent.Header("Location")));
        Assert.Equal([("kari@example.com", "Hello")], inbox.Messages);
        Assert.Contains("role=\"status\"", (await Send(HttpMethod.Get, "/contact?sent=true")).Text, StringComparison.Ordinal);

        // A form in a page of the CMS: its token is one visitor's, so no cache keeps the page.
        var plain = await Send(HttpMethod.Get, "/en/form");
        Assert.Contains("__RequestVerificationToken", plain.Text, StringComparison.Ordinal);
        Assert.Contains("no-store", plain.Header("Cache-Control"), StringComparison.Ordinal);

        // Page endpoints: the front page's feed without the members-only story, and its next stories alone.
        var feed = await Send(HttpMethod.Get, "/en/feed.xml");
        Assert.Equal((HttpStatusCode.OK, "application/rss+xml; charset=utf-8"), (feed.Status, feed.Header("Content-Type")));
        Assert.Contains("<link>https://www.example.com/en/chutney</link>", feed.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("/en/jam<", feed.Text, StringComparison.Ordinal);
        var more = await Send(HttpMethod.Get, "/en/more");
        Assert.StartsWith("<li><a href=\"/en/chutney\">Chutney</a></li>", more.Text.TrimStart(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/en/more?after=made-up")).Status);

        // A page the site didn't open has a head all the same.
        var bare = await Send(HttpMethod.Get, "/bare");
        Assert.Equal(HttpStatusCode.OK, bare.Status);
        Assert.Contains("<title>Bare</title>", bare.Text, StringComparison.Ordinal);

        // A paged list: the first page's canonical URL is its own, the next one's has its cursor.
        Assert.Contains("<link rel=\"canonical\" href=\"https://www.example.com/en/stories\"", (await Send(HttpMethod.Get, "/en/stories")).Text, StringComparison.Ordinal);
        // An empty cursor reads the first page, so it is no page of its own.
        Assert.Contains("<link rel=\"canonical\" href=\"https://www.example.com/en/stories\"", (await Send(HttpMethod.Get, "/en/stories?after=")).Text, StringComparison.Ordinal);
        var older = Regex.Match((await Send(HttpMethod.Get, "/en/stories")).Text, "rel=\"next\" href=\"([^\"]+)\"").Groups[1].Value;
        Assert.StartsWith("?after=", older, StringComparison.Ordinal);
        Assert.Contains($"<link rel=\"canonical\" href=\"https://www.example.com/en/stories{older}\"", (await Send(HttpMethod.Get, "/en/stories" + older)).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://cms.example.com", false)]
    [InlineData("https://www.example.com", true)]
    [InlineData(null, true)]
    public async Task The_apps_own_pages_of_the_site_dont_run_on_the_admins_origin_where_the_two_are_apart(string? admin, bool shared)
    {
        await using var content = await StartAsync().SeededAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(Public) { ["Aronia:Environment"] = "development", ["Aronia:Roles"] = "web", ["Aronia:Admin:Origin"] = admin });
        ExampleApp.Services(builder.Services);
        builder.AddAronia(cms => ExampleApp.Cms(TestDb.Use(cms, content.ConnectionString).AddContentModel<SiteModel>().AddSite<MainSite>().AddSite<HostsSite>()
            .UseNetVips().UseFileSystemBlobs(Path.Combine(Path.GetTempPath(), "aronia-razor-tests"))));
        await using var app = builder.Build();
        // The app's own pages for failures.
        app.UseExceptionHandler("/oops");
        app.UseStatusCodePagesWithReExecute("/status/{0}");
        app.UseRouting();
        app.MapAronia();
        ExampleApp.Endpoints(app);
        app.Map("/oops", () => new SitePageResult<ContactPage>(statusCode: StatusCodes.Status500InternalServerError));
        app.Map("/status/{code:int}", (int code) => new SitePageResult<ContactPage>(statusCode: code));
        app.MapGet("/refused", () => Results.StatusCode(StatusCodes.Status401Unauthorized));
        app.MapGet("/fails", string () => throw new InvalidOperationException("It fails."));
        app.MapGet("/latest", () => new SiteFragmentResult<MoreStories>());
        app.MapGet("/ping", () => "pong");
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = new HttpClient(app.GetTestServer().CreateHandler());
        async Task<(HttpStatusCode Status, string Text)> Get(string url)
        {
            var response = await client.GetAsync(new Uri(url), TestContext.Current.CancellationToken);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
        // A name that is nobody's, such as a load balancer's probe by address, gets the site.
        foreach (var name in new[] { "https://www.example.com", "http://10.0.0.7:8080" })
        {
            Assert.Contains("<h1>Contact us</h1>", (await Get(name + "/contact")).Text, StringComparison.Ordinal);
            Assert.Contains("Jam", (await Get(name + "/latest")).Text, StringComparison.Ordinal);
        }
        foreach (var path in new[] { "/contact", "/latest" })
        {
            var there = await Get((admin ?? "https://www.example.com") + path);
            Assert.Equal((path, shared ? HttpStatusCode.OK : HttpStatusCode.NotFound, !shared), (path, there.Status, there.Text.Length == 0));
        }
        // The app's pages for failures leave the failure's status, whether they are shown or not.
        foreach (var (path, status) in new[] { ("/refused", HttpStatusCode.Unauthorized), ("/fails", HttpStatusCode.InternalServerError) })
        {
            var failed = await Get((admin ?? "https://www.example.com") + path);
            Assert.Equal((path, status, !shared), (path, failed.Status, failed.Text.Length == 0));
        }
        // Any other endpoint of the app's is the app's on every name.
        Assert.Equal((HttpStatusCode.OK, "pong"), await Get((admin ?? "https://www.example.com") + "/ping"));
    }
}
