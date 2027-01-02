using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Razor.Tests.Site;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestStorage;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>
/// Which host name is whose, and a host that serves the site alone (docs/spec/02-architecture.md#one-process-two-host-names-m19,
/// docs/spec/02-architecture.md#site-only-hosts-m19).
/// </summary>
public sealed class HostNameTests
{
    // The local developer, whom the tests write as, signs in at localhost only.
    private const string Cms = "http://localhost:5180";
    private const string Www = "https://www.example.com";

    private static readonly Dictionary<string, string?> Apart = new(Public) { ["Aronia:Admin:Origin"] = Cms };

    private static readonly Dictionary<string, string?> SiteOnly = new() { ["Aronia:Roles"] = "site" };

    /// <summary>Outside development, where a failure is the site's error page.</summary>
    private static readonly Dictionary<string, string?> LiveSiteOnly = new(SiteOnly) { ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null };

    private static readonly string[] CmsPaths = ["/api/authoring/v1/operations", "/api/query/v1/sites", "/health/live", "/health/ready"];

    [Fact]
    public async Task Each_host_name_answers_its_own_only_once_they_are_apart()
    {
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();

        foreach (var path in CmsPaths)
        {
            var cms = await host.GetAsync(Cms + path);
            Assert.True(cms.Status is HttpStatusCode.OK or HttpStatusCode.Unauthorized, path + " " + cms.Status);
            // On the site's host name it is a path like any other: the site's own 404 page.
            var site = await host.GetAsync(Www + path);
            Assert.Equal((HttpStatusCode.NotFound, "text/html; charset=utf-8"), (site.Status, site.Header("Content-Type")));
            Assert.Contains("<html", site.Text, StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(Www + "/en/jam")).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(Www + "/__aronia/health/live")).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(Www + "/__aronia/api/query/v1/sites")).Status);

        // The site's pages don't run on the admin's origin.
        foreach (var path in new[] { "/en/jam", "/__aronia/preview?path=/", "/sitemap.xml", "/robots.txt" })
        {
            var refused = await host.GetAsync(Cms + path);
            Assert.True(refused.Status == HttpStatusCode.NotFound, path + " " + refused.Status);
            Assert.DoesNotContain("<html", refused.Text, StringComparison.Ordinal);
        }
        // A probe comes by address and finds its checks; the app's own endpoints are the app's on every name.
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("http://10.0.0.7:8080/health/live")).Status);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("http://localhost:8080/health/ready")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync("http://10.0.0.7:8080/api/authoring/v1/operations")).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Www)]
    public async Task On_one_address_the_cms_keeps_its_paths_beside_the_pages(string? origin)
    {
        var configuration = origin is null ? new Dictionary<string, string?>() : new(Public) { ["Aronia:Admin:Origin"] = origin };
        await using var host = await SiteHost.StartAsync(configuration: configuration).SeededAsync();
        foreach (var path in CmsPaths)
        {
            var reply = await host.GetAsync(Www + path);
            Assert.True(reply.Status is HttpStatusCode.OK or HttpStatusCode.Unauthorized, path + " " + reply.Status);
        }
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(Www + "/en/jam")).Status);
        // A path no API has is a problem, not the site's page.
        Assert.StartsWith("application/problem+json", (await host.GetAsync(Www + "/api/query/v1/nothing")).Header("Content-Type"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_internationalized_host_name_is_the_cms_s_in_either_form()
    {
        // The client sends the first in its ASCII form, as browsers do; ASP.NET Core decodes it.
        await using var content = await SiteHost.StartAsync().SeededAsync();
        await using var host = await content.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Admin:Origin"] = "https://redaktør.example.com", ["Aronia:Sites:main:Origin"] = "https://blåbær.example.com",
        });
        foreach (var cms in new[] { "https://redaktør.example.com", "https://xn--redaktr-v1a.example.com", "https://REDAKTØR.example.com:443" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetAsync(cms + "/api/authoring/v1/operations")).Status);
            Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(cms + "/health/ready")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync(cms + "/en/jam")).Status);
        }
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync("https://blåbær.example.com/en/jam")).Status);
        Assert.Equal("text/html; charset=utf-8", (await host.GetAsync("https://blåbær.example.com/api/authoring/v1/operations")).Header("Content-Type"));
    }

    [Fact]
    public async Task Each_locale_with_a_host_name_of_its_own_is_apart_from_the_cms_by_itself()
    {
        // en is on the CMS's origin, and nb on its own.
        await using var host = await SiteHost.StartAsync(site: "hosts", configuration: new(Public) { ["Aronia:Admin:Origin"] = "https://example.com" });
        await host.SeedAsync(Page("home", "top", null, "Top", site: "hosts"), Variant("top", "nb", "top", "Topp"),
            Page("story", "about", "top", "About", site: "hosts"), Variant("about", "nb", "admin", "Om oss"));
        foreach (var (name, cms) in new[] { ("https://example.com", true), ("https://example.no", false), ("http://10.0.0.7", true) })
        {
            var api = await host.GetAsync(name + "/api/authoring/v1/operations");
            Assert.Equal((name, cms), (name, api.Status == HttpStatusCode.Unauthorized));
            Assert.Equal((name, cms), (name, (await host.GetAsync(name + "/health/live")).Status == HttpStatusCode.OK));
        }
        Assert.Contains("About", (await host.GetAsync("https://example.com/about")).Text, StringComparison.Ordinal);
        Assert.Contains("Om oss", (await host.GetAsync("https://example.no/admin")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_site_of_a_host_is_apart_from_the_cms_by_itself()
    {
        // The host renders both: one on the CMS's origin, one on host names of its own.
        await using var host = await SiteHost.StartAsync(site: null, more: cms => cms.AddMcpLike(), configuration: new(Public) { ["Aronia:Admin:Origin"] = Www }).SeededAsync();
        await host.SeedAsync(Page("home", "top", null, "Top", site: "hosts"), Page("story", "admin", "top", "Not the admin", site: "hosts"));
        Assert.Equal("the CMS's", (await host.GetAsync(Www + "/admin")).Text);
        Assert.Equal("the CMS's", (await host.GetAsync(Www + "/Admin")).Text);
        Assert.Equal(HttpStatusCode.OK, (await host.GetAsync(Www + "/en/jam")).Status);
        Assert.Contains("Not the admin", (await host.GetAsync("https://example.com/admin")).Text, StringComparison.Ordinal);
        // The other way round: the CMS is on that site's origin, and the first has its own.
        await using var other = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Admin:Origin"] = "https://example.com" });
        Assert.Equal("the CMS's", (await other.GetAsync("https://example.com/admin")).Text);
        Assert.Equal("the CMS's", (await other.GetAsync("https://example.com/Admin")).Text);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(Www + "/admin")).Status);
        // A page that was at /admin before the CMS shared its site's address stays there, and the CMS's path in other case is still the CMS's.
        await using var before = await SiteHost.StartAsync(configuration: Apart, more: cms => cms.AddMcpLike());
        await before.SeedAsync(Page("home", "home", null, "Home"), Page("story", "admin", "home", "The old page"));
        await using var shared = await before.StartReplicaAsync(new Dictionary<string, string?>(Public) { ["Aronia:Admin:Origin"] = Www });
        Assert.Equal("the CMS's", (await shared.GetAsync(Www + "/admin")).Text);
        Assert.Equal("the CMS's", (await shared.GetAsync(Www + "/Admin")).Text);
    }

    [Fact]
    public async Task Sign_in_answers_on_the_issuers_name_where_the_admin_has_another()
    {
        await using var content = await SiteHost.StartAsync(more: cms => cms.AddMcpLike()).SeededAsync();
        await using var host = await content.StartReplicaAsync(new Dictionary<string, string?>
        {
            ["Aronia:Admin:Origin"] = "https://cms.example.com", ["Aronia:Identity:Issuer"] = "https://id.example.com/cms",
        });
        foreach (var name in new[] { "https://cms.example.com", "https://id.example.com" })
        {
            Assert.Equal("the CMS's", (await host.GetAsync(name + "/.well-known/oauth-authorization-server")).Text);
            Assert.Equal("the CMS's", (await host.GetAsync(name + "/admin")).Text);
            Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync(name + "/en/jam")).Status);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await host.GetAsync(Www + "/admin")).Status);
        // An issuer left on the site's origin: they share that name again, so nobody is locked out and the addresses are reserved.
        await using var left = await host.StartReplicaAsync(new Dictionary<string, string?> { ["Aronia:Identity:Issuer"] = Www });
        Assert.Equal("the CMS's", (await left.GetAsync(Www + "/oauth/token")).Text);
        Assert.Equal(HttpStatusCode.OK, (await left.GetAsync(Www + "/en/jam")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await left.GetAsync("https://cms.example.com/en/jam")).Status);
        Assert.Equal(Www[8..], left.Services.GetRequiredService<Operations.Entries.ISharedAddresses>().Of("main", "en")?.HostName);
    }

    [Fact]
    public async Task The_health_checks_address_is_reserved_where_the_host_renders_the_site()
    {
        await using var host = await SiteHost.StartAsync(site: "hosts", configuration: new(Public) { ["Aronia:Admin:Origin"] = "https://example.com" });
        await host.SeedAsync(Page("home", "top", null, "Top", site: "hosts"), Variant("top", "nb", "top", "Topp"));
        Task<Reply> Publish(string slug) => host.SendAsync("plans/apply", new JsonObject { ["plan"] = JsonNode.Parse($$"""
            { "version": 1, "namespace": "{{Guid.NewGuid()}}", "publish": true, "steps": [ {{Page("story", slug, null, "Checks", site: "hosts").Replace("\"locale\"", $"\"parent\": \"{Id("top")}\", \"locale\"", StringComparison.Ordinal)}} ] }
            """) });
        Assert.Equal("addressReserved", (string?)(await Publish("health")).Json["reason"]);
        Assert.Equal(HttpStatusCode.OK, (await Publish("healthy")).Status);
    }

    [Fact]
    public async Task Images_come_from_the_sites_own_address_in_every_host()
    {
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();
        await host.PictureAsync("jam");
        await using var site = await host.StartReplicaAsync(SiteOnly);
        foreach (var each in new[] { host, site })
        {
            var url = WebUtility.HtmlDecode(Regex.Match((await each.GetAsync(Www + "/en/jam")).Text, "<img [^>]*src=\"([^\"]+)\"").Groups[1].Value);
            Assert.StartsWith("/__aronia/api/query/v1/assets/", url, StringComparison.Ordinal);
            var image = await each.GetAsync(Www + url);
            Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (image.Status, image.Header("Content-Type")));
            Assert.Contains("immutable", image.Header("Cache-Control"), StringComparison.Ordinal);
        }
        // The Query API says where its own are: at the address it was asked at.
        foreach (var (at, prefix) in new[] { (Cms, "/api/query/v1/assets/"), (Www + "/__aronia", "/__aronia/api/query/v1/assets/") })
        {
            Assert.Contains($"\"{prefix}", (await host.GetAsync($"{at}/api/query/v1/entries/{Id("jar")}?site=main&locale=en")).Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_site_only_host_serves_the_site_and_nothing_of_the_cms()
    {
        await using var host = await SiteHost.StartAsync(configuration: Apart, more: cms => cms.AddMcpLike()).SeededAsync();
        await using var site = await host.StartReplicaAsync(SiteOnly);

        var (theirs, ours) = (await host.GetAsync(Www + "/en/jam"), await site.GetAsync(Www + "/en/jam"));
        // The test's stylesheet is one of the module's endpoints, which a site-only host doesn't map.
        Assert.Equal(theirs.Text.Replace("/site.abc123.css", "site.css", StringComparison.Ordinal), ours.Text);
        Assert.Equal((theirs.Status, theirs.Header("Cache-Control"), theirs.Header("Cache-Tag")), (ours.Status, ours.Header("Cache-Control"), ours.Header("Cache-Tag")));
        foreach (var path in new[] { "/sitemap.xml", "/robots.txt" })
        {
            Assert.Equal((await host.GetAsync(Www + path)).Text, (await site.GetAsync(Www + path)).Text);
        }
        foreach (var name in new[] { Www, Cms, "http://localhost:5000" })
        {
            foreach (var path in (string[])[.. CmsPaths, "/admin", "/oauth/token", "/mcp", "/.well-known/oauth-authorization-server"])
            {
                var reply = await site.GetAsync(name + path);
                Assert.True(reply.Status == HttpStatusCode.NotFound && reply.Header("Content-Type") == "text/html; charset=utf-8", name + path + " " + reply.Status);
            }
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await site.GetAsync(name + "/api/authoring/v1/entries", HttpMethod.Post, new StringContent("{}"))).Status);
            Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(name + "/__aronia/health/live")).Status);
        }
        Assert.Equal("Healthy", (await site.GetAsync(Www + "/__aronia/health/ready")).Text);
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/__aronia/api/query/v1/sites")).Status);

        // What is published there shows here, and a preview link made there works here, for the admin there.
        await host.EditAsync("jam", new JsonObject { ["heading"] = "Drafted" });
        var token = (string)(await host.SendAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true })).Json["secret"]!;
        var entered = await site.GetAsync(Www + "/__aronia/preview", HttpMethod.Post,
            new FormUrlEncodedContent([new("token", token), new("path", "/en/jam"), new("admin", Cms), new("slot", "AAAAbbbb1111")]), ("Sec-Fetch-Site", "same-origin"));
        var preview = await site.GetAsync(Www + entered.Header("Location"), headers:
            [("Cookie", string.Join("; ", entered.Cookies.Select(c => c.Split(';')[0]).Where(c => !c.EndsWith('=')))), ("Sec-Fetch-Dest", "iframe")]);
        Assert.Contains("Drafted", preview.Text, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'self' " + Cms, preview.Header("Content-Security-Policy"), StringComparison.Ordinal);
        Assert.DoesNotContain("Drafted", (await site.GetAsync(Www + "/en/jam")).Text, StringComparison.Ordinal);
        var published = await host.SendAsync($"entries/{Id("jam")}/publish", new JsonObject());
        Assert.True(published.Status == HttpStatusCode.OK, published.Text);
        Assert.Contains("Drafted", (await site.GetAsync(Www + "/en/jam")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_site_only_host_runs_none_of_the_background_work_and_writes_nothing()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();
        // Every connection it opens can only read.
        await host.SqlAsync("DO $$ BEGIN EXECUTE format('ALTER DATABASE %I SET default_transaction_read_only = on', current_database()); END $$");
        await using var site = await host.StartReplicaAsync(SiteOnly);
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/en/jam")).Status);
        Assert.Equal("Healthy", (await site.GetAsync(Www + "/__aronia/health/ready")).Text);
        var running = site.Services.GetServices<IHostedService>().OfType<BackgroundService>()
            .Where(s => s.GetType().Namespace!.StartsWith("Aronia", StringComparison.Ordinal) && s.ExecuteTask is { IsCompleted: false }).Select(s => s.GetType().Name);
        Assert.Equal(["SchemaFollowService"], running);
    }

    [Fact]
    public async Task A_site_only_host_deployed_first_waits_for_the_database_and_reads_pages_as_they_are_stored()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();
        // The database before the host with the CMS has started on it, and then with the model before this one.
        await host.SqlAsync("CREATE TABLE public.kept AS SELECT * FROM aronia.schema_revisions");
        await host.SqlAsync("DELETE FROM aronia.schema_revisions");
        await using var site = await host.StartReplicaAsync(LiveSiteOnly);
        var waiting = await site.GetAsync(Www + "/en/jam");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "no-store"), (waiting.Status, waiting.Header("Cache-Control")));
        Assert.NotNull(waiting.Header("Retry-After"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await site.GetAsync(Www + "/__aronia/health/ready")).Status);
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/__aronia/health/live")).Status);

        await host.SqlAsync("INSERT INTO aronia.schema_revisions SELECT * FROM public.kept");
        await host.SqlAsync("""
            UPDATE aronia.schema_revisions SET hash = 'sha256:older', manifest = jsonb_set(jsonb_set(manifest, '{hash}', '"sha256:older"'), '{types}',
                (SELECT jsonb_agg(CASE WHEN t ->> 'key' = 'story' THEN jsonb_set(t, '{fields}', (SELECT jsonb_agg(f) FROM jsonb_array_elements(t -> 'fields') f WHERE f ->> 'key' <> 'more')) ELSE t END)
                 FROM jsonb_array_elements(manifest -> 'types') t))
            """);
        var early = await site.UntilAsync("/en/jam", r => r.Status == HttpStatusCode.OK);
        Assert.Contains("Jam", early.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("class=\"more\"", early.Text, StringComparison.Ordinal);
        Assert.Equal("Degraded", (await site.GetAsync(Www + "/__aronia/health/ready")).Text);
        Assert.Equal(1L, await host.CountAsync("SELECT count(*) FROM aronia.schema_revisions"));

        // The other host applies the plan, and this one follows.
        await host.SqlAsync("UPDATE aronia.schema_revisions r SET hash = k.hash, manifest = k.manifest FROM public.kept k WHERE k.id = r.id");
        await site.UntilAsync("/en/jam", r => r.Text.Contains("class=\"more\"", StringComparison.Ordinal));
        Assert.Equal("Healthy", (await site.GetAsync(Www + "/__aronia/health/ready")).Text);
    }

    [Fact]
    public async Task A_site_only_host_left_behind_by_the_model_serves_what_it_knows_and_never_says_not_found()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere).");
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();
        await using var site = await host.StartReplicaAsync(LiveSiteOnly);
        var shared = await site.GetAsync(Www + "/sitemap.xml");
        Assert.Equal((HttpStatusCode.OK, "public, max-age=0, s-maxage=3600, stale-while-revalidate=60"), (shared.Status, shared.Header("Cache-Control")));
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/en/chutney")).Status);

        // The other host is deployed with a type this one doesn't have, and a page of it.
        const string next = """
            INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by, history)
            SELECT gen_random_uuid(), number + 1, '{0}', jsonb_set(jsonb_set(manifest, '{{hash}}', '"{0}"'), '{{types}}', {1}), plan, applied_at + interval '1 minute', applied_by, history
            FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1
            """;
        await host.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, next, "sha256:next",
            "manifest -> 'types' || (SELECT jsonb_set(t, '{key}', '\"recipe\"') FROM jsonb_array_elements(manifest -> 'types') t WHERE t ->> 'key' = 'plain')"));
        await host.SqlAsync($"UPDATE aronia.entries SET type = 'recipe' WHERE id = '{Id("chutney")}'");
        await host.SqlAsync($"UPDATE aronia.published_documents SET type = 'recipe', doc = jsonb_set(doc, '{{type}}', '\"recipe\"') WHERE entry_id = '{Id("chutney")}'");
        var unknown = await site.UntilAsync("/en/chutney", r => r.Status == HttpStatusCode.ServiceUnavailable);
        Assert.Equal("no-store", unknown.Header("Cache-Control"));
        Assert.Equal("Degraded", (await site.GetAsync(Www + "/__aronia/health/ready")).Text);
        var known = await site.GetAsync(Www + "/en/relish");
        Assert.Equal((HttpStatusCode.OK, "public, max-age=0, s-maxage=31536000, stale-while-revalidate=60"), (known.Status, known.Header("Cache-Control")));
        Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync(Www + "/en/none")).Status);

        // A model without a field its templates read: what it shows may lack content, so nothing keeps it.
        await host.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, next, "sha256:after", """
            (SELECT jsonb_agg(CASE WHEN t ->> 'key' = 'story' THEN jsonb_set(t, '{fields}', (SELECT jsonb_agg(f) FROM jsonb_array_elements(t -> 'fields') f WHERE f ->> 'key' <> 'intro')) ELSE t END)
             FROM jsonb_array_elements(manifest -> 'types') t)
            """));
        await site.UntilAsync("/en/relish", r => r.Status == HttpStatusCode.OK && r.Header("Cache-Control") is "no-store" or "private, no-store");
        var unshared = await site.GetAsync(Www + "/sitemap.xml");
        Assert.Equal((HttpStatusCode.OK, "no-store"), (unshared.Status, unshared.Header("Cache-Control")));
    }

    /// <summary>The newest model as the other host applies it next, edited, with a person's values stored the way it stores them.</summary>
    private static async Task ApplyNextAsync(AroniaTestHost host, int number, Action<JsonObject> edit, string person)
    {
        var manifest = JsonNode.Parse(SiteModel.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = $"sha256:next{number}";
        var history = new SchemaHistory(SchemaHistory.Fold(new(), ContentSchema.Parse(SiteModel.ManifestJson), ContentSchema.Parse(manifest.ToJsonString()), number), new Dictionary<string, int>()).Serialize();
        await host.SqlAsync($"""
            INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by, history)
            SELECT gen_random_uuid(), {number}, 'sha256:next{number}', '{manifest.ToJsonString().Replace("'", "''", StringComparison.Ordinal)}'::jsonb, plan, applied_at + interval '{number} minutes', applied_by, '{history}'::jsonb
            FROM aronia.schema_revisions WHERE number = 1
            """);
        await host.SqlAsync($"UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{{fields}}', '{person}'::jsonb) WHERE entry_id = '{Id("nora")}'");
    }

    private static JsonArray Fields(JsonObject manifest, string type) => manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!["fields"]!.AsArray();

    private static void RenameField(JsonObject manifest, string type, string from, string to)
    {
        var field = Fields(manifest, type).Single(f => (string?)f!["key"] == from)!;
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    [Fact]
    public async Task A_site_only_host_left_behind_reads_renamed_fields_from_their_new_keys()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere). OlderModelTests hold the rule.");
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();
        await using var site = await host.StartReplicaAsync(LiveSiteOnly);
        const string Api = "/__aronia/api/query/v1/entries/";
        var person = $"{Api}{Id("nora")}?site=main&locale=en";
        var story = $"{Api}{Id("jam")}?site=main&locale=en";

        await ApplyNextAsync(host, 2, m =>
        {
            RenameField(m, "person", "cover", "lead");
            RenameField(m, "fact", "text", "words");
        }, """{ "name": "Nora", "lead": "video", "image": "A jar" }""");
        await host.SqlAsync($$"""UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,fact,fields}', '{ "words": "Sweet" }') WHERE entry_id = '{{Id("jam")}}'""");
        var fields = (await site.UntilAsync(person, r => r.Status == HttpStatusCode.OK && (string?)r.Json["fields"]!["cover"] == "video")).Json["fields"]!.AsObject();
        Assert.Equal("A jar", (string?)fields["image"]);
        Assert.False(fields.ContainsKey("lead"));
        Assert.Equal("""{"text":"Sweet"}""", (await site.GetAsync(story)).Json["fields"]!["fact"]!["fields"]!.ToJsonString());
        var page = await site.GetAsync(Www + "/en/jam");
        Assert.Contains("Sweet", page.Text, StringComparison.Ordinal);
        Assert.Contains("s-maxage", page.Header("Cache-Control"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_site_only_host_left_behind_reads_each_fields_own_value_after_a_member_rename(bool keepsImage)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere). OlderModelTests hold the rule.");
        await using var host = await SiteHost.StartAsync(configuration: Apart).SeededAsync();
        await using var site = await host.StartReplicaAsync(LiveSiteOnly);
        // The member's earlier key is another field's.
        await ApplyNextAsync(host, 2, m =>
        {
            var cover = m["enums"]!.AsArray().Single(e => (string?)e!["name"] == "CoverKind")!;
            cover["values"] = new JsonArray("photo", "video");
            cover["renamedFrom"] = new JsonObject { ["photo"] = new JsonArray("image") };
            if (!keepsImage)
            {
                Fields(m, "person").RemoveAll(f => (string?)f!["key"] == "image");
            }
        }, """{ "name": "Nora", "cover": "photo" }""");
        // The page isn't kept by caches once the host has read the newer model.
        await site.UntilAsync("/en/jam", r => r.Header("Cache-Control") is "no-store" or "private, no-store");
        var fields = (await site.GetAsync($"/__aronia/api/query/v1/entries/{Id("nora")}?site=main&locale=en")).Json["fields"]!.AsObject();
        Assert.Equal("photo", (string?)fields["cover"]);
        Assert.Null(fields["image"]);
    }

    [Fact]
    public async Task A_host_name_that_cant_be_read_is_a_bad_request_everywhere_and_every_other_is_answered()
    {
        string[] unreadable = ["xn--a", "xn--a.example:8080", "!c!c-", ":_", "a=b", "a..b", "a:b"];
        string?[] readable = ["www.example.com", "WWW.example.com:443", "nobody.example.org", "xn--bcher-kva.example:8080", "XN--BCHER-KVA.example", "a_b:80", "a.example.", "127.0.0.1:80", "[::1]:80", "", null];
        // A page, one of the app's own, a missing one, files the site makes, the site's own addresses, the app's endpoints and the CMS's.
        string[] paths = ["/en/jam", "/en/search?q=a", "/en/nothing", "/sitemap.xml", "/robots.txt", "/__aronia/preview", "/own/x", "/api/none", .. CmsPaths];
        foreach (var configuration in new[] { new(), Public, Apart })
        {
            await using var host = await SiteHost.StartAsync(configuration: configuration, listen: true).SeededAsync();
            foreach (var path in paths)
            {
                foreach (var name in unreadable)
                {
                    Assert.Equal((name, path, 400), (name, path, await StatusAsync(host, name, path)));
                }
                foreach (var name in readable)
                {
                    Assert.True(await StatusAsync(host, name, path) is 200 or 401 or 404, $"{name} {path}");
                }
            }
            Assert.Equal(200, await StatusAsync(host, "www.example.com", "/en/jam"));
            Assert.Equal(200, await StatusAsync(host, null, "/en/jam"));
        }
    }

    [Fact]
    public async Task A_trusted_proxy_does_not_choose_the_host_name_unless_ForwardHost_is_on()
    {
        await using var host = await SiteHost.StartAsync(configuration: new(Apart)
        {
            ["Aronia:ForwardedHeaders:KnownProxies:0"] = "127.0.0.1",
        }).SeededAsync();
        host.RemoteAddress = IPAddress.Parse("127.0.0.1");

        // X-Forwarded-Host is not applied by default, even from a known proxy: the Host header still decides.
        var other = await host.GetAsync(Www + "/en/jam", headers: ("X-Forwarded-Host", "example.com"));
        Assert.Equal(HttpStatusCode.OK, other.Status);
        Assert.Contains("Jam", other.Text, StringComparison.Ordinal);
        var unknown = await host.GetAsync(Www + "/en/jam", headers: ("X-Forwarded-Host", "evil.example.org"));
        Assert.Equal(HttpStatusCode.OK, unknown.Status);
        var cms = await host.GetAsync(Www + "/api/authoring/v1/operations", headers: ("X-Forwarded-Host", "localhost:5180"));
        Assert.Equal(HttpStatusCode.NotFound, cms.Status);
        // The same proxy's X-Forwarded-For and X-Forwarded-Proto are applied.
        var client = await host.GetAsync(Www + "/en/jam", null, null, ("X-Forwarded-For", "198.51.100.9"), ("X-Forwarded-Proto", "https"));
        Assert.Equal(HttpStatusCode.OK, client.Status);
    }

    [Fact]
    public async Task The_host_name_a_trusted_proxy_forwards_is_the_one_that_must_be_readable()
    {
        await using var host = await SiteHost.StartAsync(configuration: new(Public)
        {
            ["Aronia:ForwardedHeaders:KnownProxies:0"] = "127.0.0.1",
            ["Aronia:ForwardedHeaders:ForwardHost"] = "true",
        }, listen: true).SeededAsync();
        const string from = "X-Forwarded-For: 198.51.100.9\r\nX-Forwarded-Proto: https\r\nX-Forwarded-Host: ";

        Assert.Equal(200, await StatusAsync(host, "upstream:8080", "/en/jam", from + "xn--bcher-kva.example\r\n"));
        Assert.Equal(400, await StatusAsync(host, "upstream:8080", "/en/jam", from + "a..b\r\n"));
        // From anyone else the header isn't read.
        host.RemoteAddress = IPAddress.Parse("203.0.113.7");
        Assert.Equal(200, await StatusAsync(host, "www.example.com", "/en/jam", from + "a..b\r\n"));
    }

    /// <summary>The status of a request as it is on the wire; without a host name it is HTTP/1.0.</summary>
    private static async Task<int> StatusAsync(AroniaTestHost host, string? name, string path, string headers = "")
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = new TcpClient();
        await client.ConnectAsync(host.Address!.Host, host.Address.Port, ct);
        await using var stream = client.GetStream();
        var version = name is null ? "1.0" : $"1.1\r\nHost: {name}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/{version}\r\n{headers}Connection: close\r\n\r\n"), ct);
        using var reader = new StreamReader(stream, Encoding.Latin1);
        return int.Parse((await reader.ReadToEndAsync(ct)).Split(' ')[1], CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("site,web")]
    [InlineData("site,worker")]
    public async Task The_site_role_stands_alone(string roles)
    {
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => SiteHost.StartAsync(configuration: new(Apart) { ["Aronia:Roles"] = roles }));
        Assert.Contains("site", refused.Message, StringComparison.Ordinal);
    }
}

internal static class HostNameSupport
{
    /// <summary>A page once the site-only host has read the schema again: its clock is the test's.</summary>
    public static async Task<Reply> UntilAsync(this AroniaTestHost site, string path, Func<Reply, bool> shows)
    {
        for (var i = 0; ; i++)
        {
            site.Clock.Advance(TimeSpan.FromSeconds(11));
            var reply = await site.GetAsync(path);
            if (shows(reply))
            {
                return reply;
            }
            Assert.True(i < 200, $"{reply.Status} {reply.Header("Cache-Control")}\n{reply.Text}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    public static async Task<long> CountAsync(this AroniaTestHost host, string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }

    /// <summary>Endpoints of the CMS as a module maps them, at the addresses of the sign-in, the admin and the MCP server.</summary>
    public static void AddMcpLike(this AroniaBuilder cms) => cms.Services.AddSingleton<IAroniaEndpoints, Module>();

    private sealed class Module : IAroniaEndpoints
    {
        public void Map(IEndpointRouteBuilder endpoints)
        {
            foreach (var path in new[] { "/admin", "/oauth/token", "/mcp", "/.well-known/oauth-authorization-server" })
            {
                endpoints.MapGet(path, () => "the CMS's");
            }
        }
    }
}
