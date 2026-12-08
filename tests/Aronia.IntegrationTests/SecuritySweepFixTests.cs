using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Search;
using Aronia.Identity;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Fixes from the v1 security sweep (scripts/stress/security.sh's fuzzing).</summary>
public sealed class SecuritySweepFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_NUL_character_in_any_query_input_is_a_usage_problem_never_a_500()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        const string nul = "%00";
        string[] urls =
        [
            $"search?site=main&q=a{nul}b",
            $"search?site=main&q={nul}",
            $"sites/main/resolve?path=/{nul}",
            $"resolve?url=https://www.example.com/{nul}",
            $"entries?site=main&where[slug][eq]=a{nul}",
            $"entries?site=main&type=landingPage&where[heading][startsWith]=a{nul}",
            $"entries?site=main&where[heading][in]=a{nul}",
            $"entries?site=main&sort=heading{nul}",
            $"entries?site=main&select=heading{nul}",
            $"entries?site=main&cursor=a{nul}",
            $"entries?site=main&locale=en{nul}",
            $"entries?site=main&type=landing{nul}Page",
            $"entries/{root}?site=main&locale=a{nul}",
            $"sites/main/tree?locale={nul}",
            $"sites/main/routes?cursor={nul}",
            $"sites/main/singletons/settings?key=a{nul}",
            $"feed?site=main&since={nul}",
            $"batch?q=" + Uri.EscapeDataString("""{"a":{"search":{"q":"a\u0000b","site":"main"}}}"""),
            $"graphql?query=" + Uri.EscapeDataString("""{ search(q: "a\u0000b") { nodes { id } } }"""),
            $"graphql?query=" + Uri.EscapeDataString("""{ resolve(site: "main", path: "/\u0000") { __typename } }"""),
        ];
        var failures = new List<string>();
        foreach (var url in urls)
        {
            var reply = await host.Query.GetJson(url);
            if ((int)reply.Status >= 500 || reply.Body?.ToJsonString().Contains("\"internal\"", StringComparison.Ordinal) == true)
            {
                failures.Add($"{url}: {(int)reply.Status} {reply.Body?.ToJsonString()}");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task A_dry_run_flag_that_is_neither_true_nor_false_is_refused_and_writes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var body = new JsonObject { ["title"] = "Mistyped" };
        foreach (var url in new[] { "changesets?dryRun=yes", "changesets?dryRun=tru", "changesets?dryRun=null&dryRun=null" })
        {
            (await host.Authoring.PostJson(url, body.DeepClone())).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        }
        (await host.Authoring.PostJson("changesets", body.DeepClone(), request => request.Headers.Add("Aronia-Dry-Run", "maybe")))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.DoesNotContain("Mistyped", (await host.Authoring.GetJson("changesets")).Json.ToJsonString(), StringComparison.Ordinal);

        foreach (var url in new[] { "changesets?dryRun", "changesets?dryRun=TRUE", "changesets?dryRun=1" })
        {
            var dry = await host.Authoring.PostJson(url, body.DeepClone());
            Assert.True(dry.Response.Headers.TryGetValues("Aronia-Dry-Run", out var flag) && flag.Single() == "true", url);
        }
        Assert.DoesNotContain("Mistyped", (await host.Authoring.GetJson("changesets")).Json.ToJsonString(), StringComparison.Ordinal);
        var real = await host.Authoring.PostJson("changesets?dryRun=false", body.DeepClone());
        Assert.False(real.Response.Headers.Contains("Aronia-Dry-Run"));
        Assert.Contains("Mistyped", (await host.Authoring.GetJson("changesets")).Json.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_NUL_character_anywhere_in_an_operations_input_is_a_usage_problem_never_a_500()
    {
        await using var host = await Hosts.StartAsync();
        var failures = new List<string>();
        async Task Check(string what, Task<Reply> call)
        {
            var reply = await call;
            if (reply.Status != HttpStatusCode.BadRequest || (string?)reply.Body?["reason"] != "badInput")
            {
                failures.Add($"{what}: {(int)reply.Status} {reply.Body?.ToJsonString()}");
            }
        }
        await Check("query string", host.Authoring.GetJson("users?after=a%00"));
        // (A NUL in the path itself never gets this far: Kestrel refuses the request line.)
        await Check("search words", host.Authoring.GetJson("entries?deleted=true&q=a%00&limit=26"));
        await Check("body string", host.Authoring.PostJson("users", new JsonObject { ["email"] = "a\0@example.com", ["roles"] = new JsonArray("viewer") }));
        await Check("nested field", host.Authoring.PostJson("entries", Entries.LandingPage("nul", heading: "a\0b", site: "main")));
        await Check("property name", host.Authoring.PostJson("entries", Entries.LandingPage("nul", site: "main", extra: new JsonObject { ["x\0"] = "y" })));
        await Check("plan step", host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject
        {
            ["plan"] = new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["create"] = "author", ["key"] = "nul", ["fields"] = new JsonObject { ["name"] = "a\0b" } }) },
        }));
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task A_NUL_character_in_a_sign_in_or_OAuth_parameter_is_a_bad_request_never_a_500()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(), listen: true);
        using var http = new HttpClient { BaseAddress = host.Address };
        var failures = new List<string>();
        async Task Form(string path, params (string Name, string Value)[] fields)
        {
            using var response = await http.PostAsync(path, new FormUrlEncodedContent(fields.Select(f => KeyValuePair.Create(f.Name, f.Value))), Ct);
            if (response.StatusCode != HttpStatusCode.BadRequest)
            {
                failures.Add($"POST {path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
            }
        }
        await Form("/oauth/token", ("grant_type", "authorization_code"), ("code", "a\0"), ("client_id", "x"));
        await Form("/oauth/token", ("grant_type", "authorization_code"), ("code", "a"), ("client_id", "x\0"));
        await Form("/oauth/token", ("grant_type", "refresh_token"), ("refresh_token", "arr_\0"), ("client_id", "x"));
        await Form("/oauth/token", ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("device_code", "\0"), ("client_id", "x"));
        await Form("/oauth/token", ("grant_type", "client_credentials"), ("client_id", "svc_\0"), ("client_secret", "arcs_x"));
        await Form("/oauth/revoke", ("token", "aru_\0"));
        await Form("/oauth/device_authorization", ("client_id", "x\0"), ("scope", "content:read"));
        await Form("/oauth/signin/password", ("email", "a\0@example.com"), ("password", "x"));
        using (var page = await http.GetAsync("/oauth/authorize?client_id=a%00b&response_type=code", Ct))
        {
            Assert.True((int)page.StatusCode < 500, $"authorize: {(int)page.StatusCode}");
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task A_plan_without_steps_is_an_empty_plan_not_a_500()
    {
        await using var host = await Hosts.StartAsync();
        foreach (var plan in new[] { new JsonObject(), new JsonObject { ["version"] = 1 }, new JsonObject { ["changeset"] = new JsonObject { ["title"] = "Empty" } } })
        {
            var dry = await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() });
            Assert.True((int)dry.Status < 500, $"{plan.ToJsonString()}: {(int)dry.Status} {dry.Body?.ToJsonString()}");
            var real = await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan.DeepClone() });
            Assert.True((int)real.Status < 500, $"{plan.ToJsonString()}: {(int)real.Status} {real.Body?.ToJsonString()}");
        }
    }
}
