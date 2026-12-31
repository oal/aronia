using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aronia.IntegrationTests;

internal static class Hosts
{
    /// <summary>A host for the test model, serving both of its sites, over a database of its own.</summary>
    public static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);

    /// <summary>
    /// A host that serves main and the hosts site (each locale on its own host: en on https://www.example.com, nb on
    /// https://www.example.no, unless the configuration says otherwise).
    /// </summary>
    public static Task<AroniaTestHost> StartWithHostsAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<HostsSite>(), configuration: configuration ?? new Dictionary<string, string?>
        {
            ["Aronia:Sites:hosts:Locales:en:Origin"] = "https://www.example.com",
            ["Aronia:Sites:hosts:Locales:nb:Origin"] = "https://www.example.no",
            ["Aronia:Sites:hosts:Locales:nb:Aliases:0"] = "example.no",
        });

    /// <summary>A host that also serves the canonical site (fallback routing in canonical mode, field fallback on).</summary>
    public static Task<AroniaTestHost> StartWithCanonicalAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddSite<CanonicalSite>());
}

/// <summary>A response with its JSON body parsed.</summary>
internal sealed record Reply(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)
{
    public JsonObject Json => Body as JsonObject ?? throw new InvalidOperationException($"Expected a JSON object, got {Body?.ToJsonString() ?? "nothing"} ({Status}).");

    public string? Header(string name) =>
        Response.Headers.TryGetValues(name, out var values) || Response.Content.Headers.TryGetValues(name, out values) ? string.Join(",", values) : null;

    public Reply Expect(HttpStatusCode status)
    {
        Assert.True(Status == status, $"Expected {(int)status}, got {(int)Status}: {Body?.ToJsonString()}");
        return this;
    }

    /// <summary>Asserts a problem response with a code and reason.</summary>
    public JsonObject Problem(HttpStatusCode status, string code, string reason)
    {
        Expect(status);
        Assert.Equal("application/problem+json", Response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(code, (string?)Json["code"]);
        Assert.Equal(reason, (string?)Json["reason"]);
        Assert.Equal($"urn:aronia:problem:{code}", (string?)Json["type"]);
        return Json;
    }
}

internal static class Http
{
    public static Task<Reply> GetJson(this HttpClient client, string url, Action<HttpRequestMessage>? configure = null) =>
        client.SendJsonAsync(HttpMethod.Get, url, null, configure);

    public static Task<Reply> PostJson(this HttpClient client, string url, JsonNode? body = null, Action<HttpRequestMessage>? configure = null) =>
        client.SendJsonAsync(HttpMethod.Post, url, body, configure);

    /// <summary>
    /// A POST confirmed with the token from its dry run, when the dry run gives one (a move of a published page in the
    /// shared draft, M14-A2): the dry run's refusal, if any, is the reply.
    /// </summary>
    public static async Task<Reply> PostConfirmed(this HttpClient client, string url, JsonNode? body = null)
    {
        var dry = await client.PostJson(url + (url.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "dryRun=true", body?.DeepClone());
        // A creating operation's dry run answers 201, as its call does.
        if (dry.Status is not (HttpStatusCode.OK or HttpStatusCode.Created))
        {
            return dry;
        }
        var token = dry.Header("Aronia-Confirm-Token");
        return await client.PostJson(url, body, token is null ? null : r => r.Headers.Add("Aronia-Confirm-Token", token));
    }

    public static Task<Reply> PatchJson(this HttpClient client, string url, JsonNode body, Action<HttpRequestMessage>? configure = null) =>
        client.SendJsonAsync(HttpMethod.Patch, url, body, configure);

    public static Task<Reply> PutJson(this HttpClient client, string url, JsonNode body, Action<HttpRequestMessage>? configure = null) =>
        client.SendJsonAsync(HttpMethod.Put, url, body, configure);

    public static async Task<Reply> SendJsonAsync(this HttpClient client, HttpMethod method, string url, JsonNode? body, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        configure?.Invoke(request);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Reply(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text, documentOptions: StoredJson.Options), response);
    }
}

/// <summary>Builders for the test model's entries, over the Authoring API.</summary>
internal static class Entries
{
    public static JsonObject LandingPage(string slug, string heading = "Hello", string? site = null, string? parent = null, JsonObject? extra = null)
    {
        var fields = new JsonObject { ["slug"] = slug, ["heading"] = heading, ["publishedOn"] = "2027-03-01" };
        foreach (var (key, value) in extra ?? [])
        {
            fields[key] = value?.DeepClone();
        }
        var body = new JsonObject { ["type"] = "landingPage", ["fields"] = fields };
        if (site is not null)
        {
            body["site"] = site;
        }
        if (parent is not null)
        {
            body["parent"] = parent;
        }
        return body;
    }

    /// <summary>A shared author (its name is invariant, its bio localized).</summary>
    public static JsonObject Author(string name, string? bio = null) =>
        new() { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = name, ["bio"] = bio } };

    /// <summary>A localized article in the docs site (en, nb with locale prefixes), written in <paramref name="locale"/>.</summary>
    public static JsonObject Article(string slug, string heading, string author, string? parent = null, string? locale = null, JsonObject? extra = null)
    {
        var fields = new JsonObject { ["slug"] = slug, ["heading"] = heading, ["publishedOn"] = "2027-03-01", ["author"] = author };
        foreach (var (key, value) in extra ?? [])
        {
            fields[key] = value?.DeepClone();
        }
        var body = new JsonObject { ["type"] = "article", ["site"] = "docs", ["fields"] = fields };
        if (parent is not null)
        {
            body["parent"] = parent;
        }
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        return body;
    }

    /// <summary>A published author and a published root article (at /en) in the docs site.</summary>
    public static async Task<(string Author, string Root)> DocsRootAsync(AroniaTestHost host)
    {
        var author = await CreateAndPublishAsync(host, Author("Kari"));
        var root = await CreateAndPublishAsync(host, Article("home", "Home", author));
        return (author, root);
    }

    public static async Task<string> CreateAsync(AroniaTestHost host, JsonObject body)
    {
        var reply = (await host.Authoring.PostJson("entries", body)).Expect(HttpStatusCode.Created);
        return (string)reply.Json["entry"]!["id"]!;
    }

    public static async Task<string> CreateAndPublishAsync(AroniaTestHost host, JsonObject body)
    {
        var id = await CreateAsync(host, body);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        return id;
    }
}

internal static class Database
{
    public static async Task<long> ScalarAsync(AroniaTestHost host, string sql, params object[] args)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(sql);
        foreach (var arg in args)
        {
            command.Bind(arg);
        }
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static async Task<string?> ScalarTextAsync(AroniaTestHost host, string sql, params object[] args)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(sql);
        foreach (var arg in args)
        {
            command.Bind(arg);
        }
        return await command.ExecuteScalarAsync() as string;
    }

    public static async Task ExecuteAsync(AroniaTestHost host, string sql, params object[] args)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(sql);
        foreach (var arg in args)
        {
            command.Bind(arg);
        }
        await command.ExecuteNonQueryAsync();
    }

    public static Task<long> CountEventsAsync(AroniaTestHost host, string type) =>
        ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = $1", type);

    /// <summary>How many SQL statements the host sent while <paramref name="act"/> ran (a Postgres batch counts once).</summary>
    public static async Task<long> StatementsAsync(AroniaTestHost host, Func<Task> act)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await act();
            var ran = sqlite.StatementCount - before;
            Assert.True(ran > 0, "SQLite ran statements");
            return ran;
        }
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await act();
        Assert.True(count > 0, "Npgsql names its database in its activities");
        return Interlocked.Read(ref count);
    }
}

internal static class JsonAssert
{
    /// <summary>A JSON array of strings as a list, for assertions.</summary>
    public static List<string?> Strings(JsonNode? node) => [.. node!.AsArray().Select(n => (string?)n)];

    public static void Empty(JsonNode? node) => Assert.True(node is JsonObject { Count: 0 } or JsonArray { Count: 0 }, $"Expected an empty object or array, got {node?.ToJsonString()}");
}
