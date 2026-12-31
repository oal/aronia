using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>How large an operation's input may be, and how much a refusal says of it (docs/spec/06-api.md#input-limits).</summary>
public sealed class InputLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpContent Text(string json) => new StringContent(json, Encoding.UTF8, "application/json");

    private static async Task<JsonObject> SendAsync(HttpClient client, HttpMethod method, string path, HttpContent content)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        using var response = await client.SendAsync(request, Ct);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();
    }

    /// <summary>A request whose body is only declared: the answer comes before any of it is sent.</summary>
    private static async Task<JsonObject> DeclareAsync(AroniaTestHost host, string token, string method, string path, long bytes)
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(host.Address!.Host, host.Address.Port, Ct);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{method} /api/authoring/v1/{path} HTTP/1.1\r\nHost: {host.Address.Authority}\r\nAuthorization: Bearer {token}\r\n" +
            $"Content-Type: application/json\r\nContent-Length: {bytes}\r\nExpect: 100-continue\r\nConnection: close\r\n\r\n"), Ct);
        using var received = new MemoryStream();
        try
        {
            await stream.CopyToAsync(received, Ct);
        }
        catch (IOException)
        {
            // The server answers and may then reset the connection, as the body never comes.
        }
        var response = Encoding.UTF8.GetString(received.ToArray());
        Assert.DoesNotContain("100 Continue", response, StringComparison.Ordinal);
        return JsonNode.Parse(response[response.IndexOf('{', StringComparison.Ordinal)..(response.LastIndexOf('}') + 1)])!.AsObject();
    }

    [Fact]
    public async Task Every_operation_declares_what_it_takes_and_the_catalog_says_so()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Plans:MaxRequestBytes"] = "60000000" });
        var sizes = (await host.Authoring.GetJson("operations")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray().ToDictionary(o => (string)o!["name"]!, o => (int)o!["maxInputBytes"]!);
        Assert.Equal(60_000_000, sizes["plans.apply"]);
        Assert.Equal(60_000_000, sizes["plans.check"]);
        Assert.Equal(InputSizes.Bulk, sizes["sync.push"]);
        Assert.Equal(InputSizes.Content, sizes["entries.update"]);
        Assert.Equal(InputSizes.Default, sizes["changesets.create"]);
        Assert.Equal(
            ["drafts.checkpoint", "drafts.resolveConflicts", "entries.addLocale", "entries.alignList", "entries.create", "entries.replacePart", "entries.update", "graphql.registerDocuments", "plans.apply", "plans.check", "sync.push"],
            sizes.Where(s => s.Value != InputSizes.Default).Select(s => s.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_body_over_its_operations_limit_is_refused_with_or_without_a_length()
    {
        await using var host = await Hosts.StartAsync();
        var over = "{\"title\":\"x\",\"description\":\"" + new string('d', InputSizes.Default) + "\"}";
        foreach (var content in new[] { Text(over), new StreamContent(new Unsized(Encoding.UTF8.GetBytes(over))) { Headers = { ContentType = new("application/json") } } })
        {
            var problem = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", content);
            Assert.Equal("tooComplex", (string?)problem["reason"]);
            Assert.Contains("1048576", (string?)problem["detail"], StringComparison.Ordinal);
        }
        Assert.Equal("tooComplex", (string?)(await SendAsync(host.Authoring, HttpMethod.Post, "plans/apply", Text(new string(' ', InputSizes.Bulk + 1))))["reason"]);
        Assert.Contains("Aronia:Plans:MaxRequestBytes", (string?)(await SendAsync(host.Authoring, HttpMethod.Post, "plans/apply", Text(new string(' ', InputSizes.Bulk + 1))))["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_setting_takes_the_servers_own_limit_with_it()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Plans:MaxRequestBytes"] = "40000000" }, listen: true);
        using var http = new HttpClient { BaseAddress = new Uri(host.Address!, "/api/authoring/v1/") };
        http.DefaultRequestHeaders.Authorization = new("Bearer", AroniaTestHost.DevelopmentToken);
        // Past the 30 000 000 bytes the server takes by itself: it is read, and is refused for what it is.
        var problem = await SendAsync(http, HttpMethod.Post, "plans/apply", Text("{\"plan\":1" + new string(' ', 35_000_000) + "}"));
        Assert.Equal("badInput", (string?)problem["reason"]);
        Assert.Equal("/plan", (string?)problem["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task Who_may_not_run_an_operation_is_refused_before_its_body_is_read()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(), listen: true);
        var reader = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "Reader", ["scopes"] = new JsonArray("content:read") })).Expect(HttpStatusCode.Created).Json["secret"]!;
        Assert.Equal("missingScope", (string?)(await DeclareAsync(host, reader, "POST", "plans/apply", 20_000_000))["reason"]);
        Assert.Equal("missingScope", (string?)(await DeclareAsync(host, reader, "PATCH", "entries/0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", 20_000_000))["reason"]);
        Assert.Equal("tooComplex", (string?)(await DeclareAsync(host, AroniaTestHost.DevelopmentToken, "POST", "changesets", InputSizes.Default + 1))["reason"]);
    }

    [Fact]
    public async Task A_setting_that_is_no_size_stops_the_host() =>
        Assert.Contains("Aronia:Sync:MaxRequestBytes is '30MB'", (await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Sync:MaxRequestBytes"] = "30MB" });
        })).ToString(), StringComparison.Ordinal);

    [Fact]
    public async Task A_refusal_of_an_input_lists_50_errors_and_says_so()
    {
        await using var host = await Hosts.StartAsync();
        // By the schema.
        var steps = new JsonArray([.. Enumerable.Range(0, 5000).Select(_ => (JsonNode)new JsonObject { ["nothing"] = 1 })]);
        var problem = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = new JsonObject { ["version"] = 1, ["steps"] = steps } })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(InputBinding.MaxErrors, problem["errors"]!.AsArray().Count);
        Assert.Equal("/plan/steps/49/nothing", (string?)problem["errors"]![49]!["pointer"]);
        Assert.EndsWith("Only the first 50 errors are listed.", (string?)problem["detail"], StringComparison.Ordinal);

        // By the input's own rules.
        var ops = new JsonArray([.. Enumerable.Range(0, 900).Select(_ => (JsonNode)new JsonObject { ["op"] = "move", ["path"] = "sections" })]);
        problem = (await host.Authoring.PatchJson("entries/0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90", new JsonObject { ["ops"] = ops })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(InputBinding.MaxErrors, problem["errors"]!.AsArray().Count);
        Assert.EndsWith("Only the first 50 errors are listed.", (string?)problem["detail"], StringComparison.Ordinal);

        // All of them when they are few.
        problem = (await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "x", ["a"] = 1, ["b"] = 1 })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(2, problem["errors"]!.AsArray().Count);
        Assert.DoesNotContain("listed", (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lists_and_texts_have_the_limits_their_schema_declares()
    {
        await using var host = await Hosts.StartAsync();
        JsonArray Names(int count) => new([.. Enumerable.Range(0, count).Select(i => (JsonNode)$"g{i}")]);
        JsonObject Paths(int count) => new(Enumerable.Range(0, count).Select(i => KeyValuePair.Create($"p{i}", (JsonNode?)1)));
        var entry = "entries/0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
        await RefusedAsync(host.Authoring.PostJson("tokens", new JsonObject { ["name"] = "t", ["kind"] = "read", ["site"] = "main", ["groups"] = Names(101) }), "/groups");
        await RefusedAsync(host.Authoring.PostJson("clients", new JsonObject { ["name"] = "c", ["roles"] = Names(101) }), "/roles");
        await RefusedAsync(host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["roles"] = Names(101) }), "/roles");
        await RefusedAsync(host.Authoring.PostJson("changesets", new JsonObject { ["title"] = new string('t', 501) }), "/title");
        await RefusedAsync(host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "t", ["description"] = new string('d', 10_001) }), "/description");
        await RefusedAsync(host.Authoring.PatchJson(entry, new JsonObject { ["set"] = Paths(2001) }), "/set");
        await RefusedAsync(host.Authoring.PatchJson(entry, new JsonObject { ["set"] = Paths(1500), ["unset"] = Names(501) }), "/set");
        await RefusedAsync(host.Authoring.PatchJson(entry, new JsonObject { ["ops"] = new JsonArray([.. Enumerable.Range(0, 1001).Select(_ => (JsonNode)new JsonObject { ["op"] = "remove", ["path"] = "s", ["key"] = "k" })]) }), "/ops");
        await RefusedAsync(host.Authoring.PostJson("plans/apply", new JsonObject
        {
            ["plan"] = new JsonObject { ["version"] = 1, ["steps"] = new JsonArray(new JsonObject { ["create"] = "author", ["key"] = new string('k', 201) }) },
        }), "/plan/steps/0/key");

        // Characters, not UTF-16 units.
        (await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = string.Concat(Enumerable.Repeat("🌿", 500)) })).Expect(HttpStatusCode.Created);

        static async Task RefusedAsync(Task<Reply> sent, string pointer) =>
            Assert.Equal(pointer, (string?)Assert.Single((await sent).Problem(HttpStatusCode.BadRequest, "usage", "badInput")["errors"]!.AsArray())!["pointer"]);
    }

    private sealed class Unsized(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}

public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task A_tool_call_has_its_operations_limits()
    {
        await using var setup = await StartAsync();
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);
        async Task<string> CallAsync(string tool, Dictionary<string, object?> arguments)
        {
            var result = await claude.CallToolAsync(tool, arguments, cancellationToken: Ct);
            Assert.True(result.IsError);
            return result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text;
        }
        Assert.Contains("\"reason\":\"tooComplex\"", await CallAsync("create_changeset", new() { ["title"] = "x", ["description"] = new string('d', InputSizes.Default) }), StringComparison.Ordinal);
        Assert.Contains("at most 500 characters", await CallAsync("create_changeset", new() { ["title"] = new string('t', 501) }), StringComparison.Ordinal);
        var many = await CallAsync("update_entry", new() { ["entry"] = Guid.NewGuid().ToString(), ["ops"] = Enumerable.Range(0, 900).Select(_ => new { op = "move", path = "s" }).ToArray() });
        Assert.Contains("Only the first 50 errors are listed.", many, StringComparison.Ordinal);
    }
}
