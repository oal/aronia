using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Identity;
using Aronia.TestModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Half a surrogate pair, a property given twice and bytes that aren't UTF-8 in a request's JSON: a bad request as other malformed JSON is, on
/// every surface, and on both storages.
/// </summary>
public sealed class MalformedJsonTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Sends each body, and lists those not answered as malformed: 400 with <paramref name="reason"/>, and <paramref name="detail"/> in its text.</summary>
    private static async Task<List<string>> WrongAsync(IEnumerable<string> bodies, Func<string, Task<(HttpStatusCode Status, string Text)>> send, string reason, string detail = "")
    {
        var wrong = new List<string>();
        foreach (var body in bodies)
        {
            var (status, text) = await send(body);
            if (status != HttpStatusCode.BadRequest || !text.Contains($"\"{reason}\"", StringComparison.Ordinal) || !text.Contains(detail, StringComparison.Ordinal))
            {
                wrong.Add($"{body}: {(int)status} {text}");
            }
        }
        return wrong;
    }

    private static async Task<(HttpStatusCode Status, string Text)> SendAsync(HttpClient http, HttpMethod method, string url, string? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
        using var response = await http.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<JsonNode> ReadAsync(HttpClient http, HttpMethod method, string url, string? body = null)
    {
        var (status, text) = await SendAsync(http, method, url, body);
        Assert.True((int)status is 200 or 201, $"{url} {body}: {(int)status} {text}");
        return JsonNode.Parse(text)!;
    }

    [Fact]
    public async Task An_Authoring_API_body()
    {
        await using var host = await Hosts.StartAsync();
        static string Create(string fields) => $$"""{"type":"landingPage","site":"main","locale":"en","fields":{"slug":"a","heading":"A"{{fields}} } }""";
        var bodies = new[]
        {
            Create(""","summary":"\ud800" """), Create(""","summary":"x \udc00" """), Create(""","summary":"a","summary":"b" """), Create(""","\ud800":"a" """),
            Create(""","keywords":["a","\ud800"] """), Create(""","body":{"type":"doc","type":"doc"} """),
            """{"type":"landingPage","type":"landingPage"}""", """{"type":"\ud800"}""", """{"\ud800":1}""",
        };
        Assert.Empty(await WrongAsync(bodies, b => SendAsync(host.Authoring, HttpMethod.Post, "entries", b), "badInput", "valid JSON: "));
        Assert.Empty(await WrongAsync(["""{"client":"\ud800"}""", """{"client":"a","client":"b"}"""],
            b => SendAsync(host.Authoring, HttpMethod.Post, "auth/local", b), "badInput", "valid JSON: "));
        // An object in the query string that doesn't parse is a text, as before, which no object's schema takes.
        Assert.Empty(await WrongAsync(["""{"heading":"\ud800"}""", """{"heading":"a","heading":"b"}""", """{"heading":"""],
            f => SendAsync(host.Authoring, HttpMethod.Post, "entries?type=landingPage&site=main&locale=en&fields=" + Uri.EscapeDataString(f)), "badInput", "/fields"));

        var id = (string)(await ReadAsync(host.Authoring, HttpMethod.Post, "entries", Create(""","summ\u0061ry":"\ud83d\ude00 and 😀" """)))["entry"]!["id"]!;
        Assert.Equal("😀 and 😀", (string?)(await ReadAsync(host.Authoring, HttpMethod.Get, $"entries/{id}"))["fields"]!["summary"]);
    }

    [Fact]
    public async Task A_batch()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["summary"] = "😀" }));
        static string Where(string where) => $$"""{"ok":{"entries":{"site":"main"} },"x":{"entries":{"site":"main","type":"landingPage","where":{{where}} } } }""";
        var bodies = new[]
        {
            Where("""{"summary":"\ud800"}"""), Where("""{"summary":"a","summary":"b"}"""), Where("""{"\udc00":"a"}"""), Where("""{"and":[{"summary":{"in":["\ud800"]}}]}"""),
            Where("""{"not":{"summary":{"eq":"a","eq":"b"}}}"""),
            """{"x":{"search":{"site":"main","q":"\ud800"}}}""", """{"x":{"entries":{"site":"\ud800"}}}""", """{"x":{"entries":{"site":"main","sort":["\ud800"]}}}""",
            """{"\ud800":{"entries":{"site":"main"}}}""", """{"x":{"entries":{"site":"main"}},"x":{"entries":{"site":"main"}}}""",
        };
        Assert.Empty(await WrongAsync(bodies, b => SendAsync(host.Query, HttpMethod.Post, "batch", b), "badInput", "valid JSON: "));
        Assert.Empty(await WrongAsync(bodies, b => SendAsync(host.Query, HttpMethod.Get, "batch?q=" + Uri.EscapeDataString(b)), "badInput", "q must be the batch as a JSON object."));

        var good = Where("""{"or":[{"summ\u0061ry":"\ud83d\ude00"},{"summary":"b"}]}""");
        Assert.Single((await ReadAsync(host.Query, HttpMethod.Post, "batch", good))["x"]!["items"]!.AsArray());
        Assert.Single((await ReadAsync(host.Query, HttpMethod.Get, "batch?q=" + Uri.EscapeDataString(good)))["x"]!["items"]!.AsArray());
    }

    [Fact]
    public async Task A_GraphQL_request()
    {
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("a", "A", site: "main", extra: new JsonObject { ["summary"] = "😀" }));
        const string query = "query($s: String) { landingPages(site: \\\"main\\\", where: { summary: { eq: $s } }) { nodes { heading } } }";
        var raw = query.Replace("\\\"", "\"", StringComparison.Ordinal);
        static string Post(string query, string rest) => $$"""{"query":"{{query}}"{{rest}}}""";
        var bodies = new[]
        {
            Post(query, ""","variables":{"s":"\ud800"}"""), Post(query, ""","variables":{"s":"a","s":"b"}"""), Post(query, ""","variables":{"\ud800":"a"}"""),
            Post(query, ""","variables":{"s":{"deep":[{"a":1,"a":2}]}}"""), Post(query, ""","variables":{},"variables":{}"""), Post(query, ""","extensions":{"a":"\ud800"}"""),
            Post(query, ""","operationName":"\ud800" """), Post("{ \\ud800 }", ""), Post(query, ""","\udc00":1"""),
        };
        Assert.Empty(await WrongAsync(bodies, b => SendAsync(host.Query, HttpMethod.Post, "graphql", b), "badInput", "valid JSON: "));

        var url = $"graphql?query={Uri.EscapeDataString(raw)}";
        string[] objects = ["""{"s":"\ud800"}""", """{"s":"a","s":"b"}""", """{"\ud800":"a"}""", """{"persistedQuery":{"a":1,"a":2}}"""];
        Assert.Empty(await WrongAsync(objects, v => SendAsync(host.Query, HttpMethod.Get, $"{url}&variables={Uri.EscapeDataString(v)}"), "badVariables", "variables must be a JSON object."));
        Assert.Empty(await WrongAsync(objects, e => SendAsync(host.Query, HttpMethod.Get, $"{url}&extensions={Uri.EscapeDataString(e)}"), "badInput", "extensions must be a JSON object."));

        // Half a pair a GraphQL literal escapes itself is the document's own mistake, as a syntax error is.
        static string Literal(string text) => $$"""{ landingPages(site: "main", where: { summary: { eq: "{{text}}" } }) { nodes { heading } } }""";
        string[] documents = [Literal("""\ud800"""), Literal("""a \udc00"""), """query($s: String = "\ud800") { landingPages(site: "main") { nodes { heading } } }"""];
        Assert.Empty(await WrongAsync(documents, d => SendAsync(host.Query, HttpMethod.Get, "graphql?query=" + Uri.EscapeDataString(d)), "badDocument", "surrogate"));
        Assert.Empty(await WrongAsync(documents, d => SendAsync(host.Query, HttpMethod.Post, "graphql", new JsonObject { ["query"] = d }.ToJsonString()), "badDocument", "surrogate"));
        Assert.Empty(await WrongAsync(documents, d => SendAsync(host.Authoring, HttpMethod.Post, "graphql/documents", new JsonObject { ["documents"] = new JsonArray(d) }.ToJsonString()),
            "badDocument", "surrogate"));

        foreach (var found in new[]
        {
            await ReadAsync(host.Query, HttpMethod.Post, "graphql", Post(query, ""","v\u0061riables":{"s":"\ud83d\ude00"},"extensions":{"s":"\ud83d\ude00"}""")),
            await ReadAsync(host.Query, HttpMethod.Get, $"{url}&variables={Uri.EscapeDataString("""{"s":"\ud83d\ude00"}""")}"),
            await ReadAsync(host.Query, HttpMethod.Get, "graphql?query=" + Uri.EscapeDataString(Literal("""\ud83d\ude00"""))),
        })
        {
            Assert.Equal("A", (string?)found["data"]!["landingPages"]!["nodes"]!.AsArray().Single()!["heading"]);
        }
    }

    [Fact]
    public async Task Bytes_that_arent_UTF_8()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(), listen: true);
        using var identity = new HttpClient { BaseAddress = host.Address };
        identity.DefaultRequestHeaders.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
        // Each body's ÿ is sent as the byte 0xFF.
        async Task<(HttpStatusCode Status, string Text)> Send(HttpClient http, string url, string body)
        {
            using var content = new ByteArrayContent(Encoding.Latin1.GetBytes(body));
            content.Headers.ContentType = new("application/json");
            using var response = await http.PostAsync(new Uri(url, UriKind.Relative), content, Ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
        }
        Assert.Empty(await WrongAsync(["""{"type":"landingPage","site":"main","fields":{"slug":"a","heading":"ÿ"}}""", """{"ÿ":1}"""],
            b => Send(host.Authoring, "entries", b), "badInput", "valid UTF-8"));
        Assert.Empty(await WrongAsync(["""{"x":{"search":{"site":"main","q":"ÿ"}}}""", """{"ÿ":{"entries":{"site":"main"}}}"""], b => Send(host.Query, "batch", b), "badInput", "valid UTF-8"));
        Assert.Empty(await WrongAsync(["""{"query":"{ ÿ }"}""", """{"query":"{ a }","variables":{"ÿ":1}}"""], b => Send(host.Query, "graphql", b), "badInput", "valid UTF-8"));
        foreach (var path in new[] { "/oauth/signin/passkey/options", "/oauth/register" })
        {
            Assert.Equal(await Send(identity, path, "{"), await Send(identity, path, """{"client_name":"ÿ"}"""));
        }
    }

    [Fact]
    public async Task A_sign_in_pages_body_and_a_clients_registration()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(), listen: true);
        using var http = new HttpClient { BaseAddress = host.Address };
        http.DefaultRequestHeaders.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
        // Whatever these answer to JSON that doesn't parse at all.
        foreach (var path in new[] { "/oauth/signin/passkey/options", "/oauth/register" })
        {
            var malformed = await SendAsync(http, HttpMethod.Post, path, "{");
            Assert.Equal(HttpStatusCode.BadRequest, malformed.Status);
            foreach (var body in new[] { """{"request":"\ud800"}""", """{"request":"a","request":"b"}""", """{"client_name":"a","client_name":"b"}""", """{"redirect_uris":["\ud800"]}""", """{"jwks":{"\ud800":1}}""" })
            {
                Assert.Equal(malformed, await SendAsync(http, HttpMethod.Post, path, body));
            }
        }
    }
}
