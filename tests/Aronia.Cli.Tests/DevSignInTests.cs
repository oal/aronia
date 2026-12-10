using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Tests;

/// <summary>
/// Signing in by itself on a development host (docs/spec/08-agents.md#install-and-connect): with nothing stored, the
/// person's CLI signs in as the local developer as the agent's does; a stored token the host doesn't know (a token from
/// an earlier project on the same URL) is replaced once and the request sent again. Never on a host that isn't on
/// loopback, nor on one that refuses the local developer (not a development environment).
/// </summary>
public sealed class DevSignInTests : IDisposable
{
    private const string Local = "http://localhost:5180";
    private const string Remote = "https://cms.example.com";

    private readonly string _dir = Directory.CreateTempSubdirectory("aronia-devsignin-").FullName;
    private readonly ConcurrentQueue<(string Path, string? Bearer, string? Body)> _requests = new();
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private readonly HashSet<string> _valid = [];
    private bool _development = true;
    private bool _forget;
    private int _issued;

    public DevSignInTests() => _env["ARONIA_CONFIG_DIR"] = Path.Combine(_dir, "config");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private CliContext Context(TextWriter output, TextWriter error) => new()
    {
        Out = output,
        Error = error,
        In = TextReader.Null,
        IsTerminal = false,
        WorkingDirectory = _dir,
        GetEnvironmentVariable = name => _env.GetValueOrDefault(name),
        CreateHttpHandler = () => new Handler(this),
        Delay = (_, _) => Task.CompletedTask,
    };

    /// <summary>A host: <c>POST /auth/local</c> issues a new token in development (refused otherwise), and only tokens it issued (and didn't forget) sign in.</summary>
    private sealed class Handler(DevSignInTests owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var bearer = request.Headers.Authorization?.Parameter;
            owner._requests.Enqueue((path, bearer, body));
            if (path == "/api/query/v1/health")
            {
                return Json(new JsonObject { ["status"] = "healthy" });
            }
            if (path == "/api/authoring/v1/auth/local")
            {
                if (!owner._development)
                {
                    return Json(Problem("refused", "localIdentityNotAllowed", "Only a development environment, over loopback, issues the local developer identity."), HttpStatusCode.Forbidden);
                }
                var secret = $"aru_local_{Interlocked.Increment(ref owner._issued)}";
                lock (owner._valid)
                {
                    if (!owner._forget)
                    {
                        owner._valid.Add(secret);
                    }
                }
                return Json(new JsonObject { ["secret"] = secret, ["token"] = new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["user"] = "local" } }, HttpStatusCode.Created);
            }
            bool valid;
            lock (owner._valid)
            {
                valid = bearer is not null && owner._valid.Contains(bearer);
            }
            if (!valid)
            {
                return Json(Problem("unauthenticated", "invalidToken", "The token isn't valid on the Authoring API."), HttpStatusCode.Unauthorized);
            }
            return Json(new JsonObject
            {
                ["version"] = CliOutput.Version, ["environment"] = owner._development ? "development" : "staging", ["catalogHash"] = "", ["schemaHash"] = "s",
                ["actor"] = new JsonObject { ["kind"] = "user", ["id"] = "local", ["name"] = "Local developer" },
                ["scopes"] = new JsonArray("content:read"), ["permissions"] = new JsonArray("*"), ["features"] = new JsonArray(),
            });
        }
    }

    private static JsonObject Problem(string code, string reason, string detail) => new() { ["code"] = code, ["reason"] = reason, ["detail"] = detail };

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };

    private void Project(string url) => File.WriteAllText(Path.Combine(_dir, "aronia.json"), $$"""{ "environments": { "local": { "url": "{{url}}" } } }""");

    private bool AsAgent
    {
        set => _env["ARONIA_AGENT"] = value ? "1" : "0";
    }

    private CredentialStore Store => new(Context(TextWriter.Null, TextWriter.Null));

    private async Task<(int Exit, JsonObject Out, string Error)> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await AroniaCli.RunAsync(args, Context(output, error), TestContext.Current.CancellationToken);
        return (exit, (JsonObject)JsonNode.Parse(output.ToString())!, error.ToString());
    }

    private int Requests(string path) => _requests.Count(r => r.Path == path);

    [Fact]
    public async Task A_person_with_nothing_stored_signs_in_as_the_local_developer_on_a_development_host_over_loopback()
    {
        Project(Local);
        AsAgent = false;
        var (exit, json, error) = await RunAsync("whoami");
        Assert.True(exit == 0, json.ToJsonString() + error);
        Assert.Contains("Signed in to local as the local developer.", error);
        Assert.DoesNotContain("local developer", json.ToJsonString());
        var local = Assert.Single(_requests, r => r.Path == "/api/authoring/v1/auth/local");
        Assert.Equal("aronia-cli", (string?)JsonNode.Parse(local.Body!)!["client"]);
        Assert.False((bool)JsonNode.Parse(local.Body!)!["agent"]!);
        // Stored as aronia login would: the next command uses it and says nothing.
        Assert.Equal("aru_local_1", Store.Get(new Uri(Local), agent: false)!.Token);
        var again = await RunAsync("whoami");
        Assert.Equal(0, again.Exit);
        Assert.Equal(1, Requests("/api/authoring/v1/auth/local"));
        Assert.DoesNotContain("Signed in", again.Error);
    }

    [Fact]
    public async Task A_person_isnt_signed_in_by_itself_on_a_host_that_isnt_on_loopback()
    {
        Project(Remote);
        AsAgent = false;
        var (exit, json, _) = await RunAsync("whoami");
        Assert.Equal(8, exit);
        Assert.Equal("notSignedIn", (string?)json["error"]!["reason"]);
        Assert.Equal(0, Requests("/api/authoring/v1/auth/local"));
        Assert.Null(Store.Get(new Uri(Remote), agent: false));
    }

    [Fact]
    public async Task A_person_isnt_signed_in_by_itself_on_a_loopback_host_that_isnt_a_development_environment()
    {
        Project(Local);
        AsAgent = false;
        _development = false;
        var (exit, json, error) = await RunAsync("whoami");
        Assert.Equal(8, exit);
        Assert.Equal("notSignedIn", (string?)json["error"]!["reason"]);
        Assert.Equal("aronia login --env local", (string?)json["error"]!["fix"]!["command"]);
        Assert.DoesNotContain("Signed in", error);
        Assert.Null(Store.Get(new Uri(Local), agent: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_token_from_an_earlier_project_on_the_same_url_is_replaced_and_the_request_sent_again(bool agent)
    {
        Project(Local);
        AsAgent = agent;
        Store.Save(new Uri(Local), agent, new StoredToken { Token = "aru_earlier_project", Agent = agent });
        var (exit, json, error) = await RunAsync("whoami");
        Assert.True(exit == 0, json.ToJsonString() + error);
        Assert.Contains("a token from an earlier project on the same URL", error);
        Assert.Equal(["aru_earlier_project", "aru_local_1"], _requests.Where(r => r.Path == "/api/authoring/v1/meta").Select(r => r.Bearer));
        var local = Assert.Single(_requests, r => r.Path == "/api/authoring/v1/auth/local");
        Assert.Equal(agent, (bool)JsonNode.Parse(local.Body!)!["agent"]!);
        Assert.Equal("aru_local_1", Store.Get(new Uri(Local), agent)!.Token);
        // The other token of the host is left alone.
        Assert.Null(Store.Get(new Uri(Local), !agent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_token_the_host_doesnt_know_stays_on_a_host_that_isnt_on_loopback(bool agent)
    {
        Project(Remote);
        AsAgent = agent;
        Store.Save(new Uri(Remote), agent, new StoredToken { Token = "aru_unknown", Agent = agent });
        var (exit, json, _) = await RunAsync("whoami");
        Assert.Equal(8, exit);
        Assert.Equal("invalidToken", (string?)json["error"]!["reason"]);
        Assert.Equal(0, Requests("/api/authoring/v1/auth/local"));
        Assert.Equal(1, Requests("/api/authoring/v1/meta"));
        Assert.Equal("aru_unknown", Store.Get(new Uri(Remote), agent)!.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stored_token_the_host_doesnt_know_stays_on_a_loopback_host_that_isnt_a_development_environment(bool agent)
    {
        Project(Local);
        AsAgent = agent;
        _development = false;
        Store.Save(new Uri(Local), agent, new StoredToken { Token = "aru_unknown", Agent = agent });
        var (exit, json, error) = await RunAsync("whoami");
        Assert.Equal(8, exit);
        Assert.Equal("invalidToken", (string?)json["error"]!["reason"]);
        Assert.Equal(1, Requests("/api/authoring/v1/meta"));
        Assert.Equal("aru_unknown", Store.Get(new Uri(Local), agent)!.Token);
        Assert.DoesNotContain("signed in again", error);
    }

    [Fact]
    public async Task Signing_in_again_happens_once()
    {
        Project(Local);
        AsAgent = false;
        _forget = true;
        Store.Save(new Uri(Local), agent: false, new StoredToken { Token = "aru_earlier_project" });
        var (exit, json, _) = await RunAsync("whoami");
        Assert.Equal(8, exit);
        Assert.Equal("invalidToken", (string?)json["error"]!["reason"]);
        Assert.Equal(1, Requests("/api/authoring/v1/auth/local"));
        Assert.Equal(["aru_earlier_project", "aru_local_1"], _requests.Where(r => r.Path == "/api/authoring/v1/meta").Select(r => r.Bearer));
    }

    [Fact]
    public async Task A_token_from_aronia_token_is_never_replaced()
    {
        Project(Local);
        AsAgent = false;
        _env["ARONIA_TOKEN"] = "aru_from_the_environment";
        var (exit, json, _) = await RunAsync("whoami");
        Assert.Equal(8, exit);
        Assert.Equal("invalidToken", (string?)json["error"]!["reason"]);
        Assert.Equal(0, Requests("/api/authoring/v1/auth/local"));
    }

    [Fact]
    public async Task Doctor_names_a_stored_token_the_host_doesnt_know()
    {
        Project(Remote);
        AsAgent = false;
        Store.Save(new Uri(Remote), agent: false, new StoredToken { Token = "aru_unknown" });
        _env["ARONIA_COMMAND"] = "dotnet aronia";
        var (_, json, _) = await RunAsync("doctor");
        var finding = json["data"]!["findings"]!.AsArray().Single(f => (string?)f!["check"] == "signedIn")!;
        Assert.Equal("warning", (string?)finding["severity"]);
        Assert.Contains("a token from an earlier project on the same URL", (string?)finding["message"]);
        // Printed the way the CLI was started.
        Assert.Equal("dotnet aronia login --env local", (string?)finding["fix"]!["command"]);
    }
}
