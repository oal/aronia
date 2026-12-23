using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Statistics;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests.Statistics;

/// <summary>Hosts with the module, and what a site's server sends one.</summary>
internal static class Stats
{
    public const string Gpt = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; GPTBot/1.3; +https://openai.com/gptbot)";
    public const string SearchBot = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; OAI-SearchBot/1.3; +https://openai.com/searchbot)";
    public const string ClaudeUser = "Mozilla/5.0 AppleWebKit/537.36 (KHTML, like Gecko; compatible; Claude-User/1.0; +Claude-User@anthropic.com)";
    public const string GoogleBot = "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null, bool listen = false, Action<AroniaBuilder>? configure = null, DateTimeOffset? start = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Aronia:Statistics:Enabled"] = "true",
            ["Aronia:Sites:main:Origin"] = "https://www.example.com",
            ["Aronia:Sites:main:Aliases:0"] = "old.example.com",
            ["Aronia:Sites:docs:Origin"] = "https://docs.example.com",
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://hosts.example.com",
            ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://hosts.example.no",
        };
        foreach (var (key, value) in extra ?? [])
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddSite<HostsSite>().AddStatistics();
            configure?.Invoke(cms);
        }, start, configuration, listen);
    }

    public static async Task<string> TokenAsync(AroniaTestHost host, params string[] scopes) =>
        (await host.ExecuteAsync(new CreateToken { Name = "Website statistics", Kind = TokenKinds.Service, Scopes = scopes.Length == 0 ? [Scopes.StatisticsCollect] : scopes, Roles = ["viewer"] })).Secret!;

    public static JsonObject Event(string type, params (string Name, JsonNode? Value)[] fields)
    {
        var e = new JsonObject { ["type"] = type, ["site"] = "main", ["host"] = "www.example.com" };
        foreach (var (name, value) in fields)
        {
            e[name] = value;
        }
        return e;
    }

    public static JsonObject View(string entry, string? referrer = null, bool entrance = true, string locale = "en", string? source = null) =>
        Event("view", ("entry", entry), ("locale", locale), ("entrance", entrance), ("referrer", referrer), ("source", source));

    public static JsonObject Searched(string term, int results = 5, string? click = null, string locale = "en") =>
        Event("search", ("term", term), ("locale", locale), ("results", results), ("click", click));

    public static JsonObject Click(string term, string entry, string locale = "en") => Event("searchClick", ("term", term), ("locale", locale), ("entry", entry));

    public static JsonObject Missing(string path) => Event("missing", ("path", path));

    public static JsonObject Fetch(string entry, string userAgent = Gpt, string locale = "en") => Event("fetch", ("userAgent", userAgent), ("entry", entry), ("locale", locale));

    public static JsonObject FetchMissing(string path, string userAgent = Gpt) => Event("fetch", ("userAgent", userAgent), ("path", path));

    public static JsonObject On(this JsonObject e, string site, string? host = null)
    {
        e["site"] = site;
        e["host"] = host ?? (string?)e["host"];
        return e;
    }

    public static IEnumerable<JsonObject> Times(this JsonObject e, int times) => Enumerable.Range(0, times).Select(_ => e.DeepClone().AsObject());

    public static JsonObject Body(IEnumerable<JsonObject> events) => new() { ["events"] = new JsonArray([.. events]) };

    /// <summary>Counts events as if they came over HTTP, and writes them.</summary>
    public static async Task CountAsync(AroniaTestHost host, params IEnumerable<JsonObject> events)
    {
        var buffer = host.Services.GetRequiredService<StatisticsBuffer>();
        foreach (var e in events)
        {
            buffer.Add(StatisticsEventJson.Read(e, browser: false, out var problem) ?? throw new InvalidOperationException(problem));
        }
        await buffer.FlushAsync(Ct);
    }

    public static Task FlushAsync(AroniaTestHost host) => host.Services.GetRequiredService<StatisticsBuffer>().FlushAsync(Ct);

    public static async Task<JsonNode> ReadAsync(AroniaTestHost host, string what, string query = "site=main") =>
        (await host.Authoring.GetJson($"statistics/{what}?{query}")).Expect(HttpStatusCode.OK).Json;

    public static async Task<List<string>> FindingsAsync(AroniaTestHost host, string query = "site=main") =>
        [.. (await ReadAsync(host, "findings", query))["items"]!.AsArray().Select(f => (string)f!["id"]!)];

    public static async Task<JsonObject> FindingAsync(AroniaTestHost host, string id) =>
        (await ReadAsync(host, "findings"))["items"]!.AsArray().Select(f => f!.AsObject()).Single(f => (string?)f["id"] == id);

    public static Task<string> PageAsync(AroniaTestHost host, string slug, string? parent = null, string site = "main", string? heading = null) =>
        Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, heading ?? "Heading " + slug, site: site, parent: parent));

    /// <summary>Publishes a redirect on the site <c>main</c>.</summary>
    public static Task<string> RedirectAsync(AroniaTestHost host, string from, string to) => Entries.CreateAndPublishAsync(host, new JsonObject
    {
        ["type"] = "redirect", ["site"] = "main", ["fields"] = new JsonObject { ["from"] = from, ["to"] = new JsonObject { ["kind"] = "internal", ["ref"] = to } },
    });

    /// <summary>Somebody with one role, limited.</summary>
    public static Actor Limited(AroniaTestHost host, GrantLimits limits, string role = "editor") =>
        new Actor(ActorKind.User, "limited@example.com", "limited", null, ["*"]).WithGrants([new GrantedRole(role, limits)], host.Services.GetRequiredService<AccessOptions>());
}
