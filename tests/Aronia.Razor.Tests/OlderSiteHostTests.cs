using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Aronia.Hosting;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Razor.Tests.Site;
using Aronia.Reading;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestStorage;
using static Aronia.Razor.Tests.SiteHost;

namespace Aronia.Razor.Tests;

/// <summary>
/// A site-only host on an older model follows the applied model for what it doesn't know
/// (docs/spec/04-schema.md#applying-plans): who reads a field, types and fields it has no name for. The newer model is this
/// one's manifest edited and recorded as the other host applies it, with the content stored the way that host stores it.
/// </summary>
public sealed class OlderSiteHostTests
{
    private const string Api = "/__aronia/api/query/v1/";
    private const string Intro = "Boil it.";
    private const string Skip = "A site-only host is a second process on the database, which SQLite storage refuses (HostRuleTests.A_site_only_host_is_refused_everywhere). OlderModelTests hold the rule.";

    private static readonly Dictionary<string, string?> SiteOnly = new() { ["Aronia:Roles"] = "site" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly (string, string)[] Anonymous = [];

    private static JsonObject Type(JsonObject manifest, string type) => manifest["types"]!.AsArray().OfType<JsonObject>().Single(t => (string?)t["key"] == type);

    private static JsonObject Field(JsonObject manifest, string type, string key) => Type(manifest, type)["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == key);

    private static void Admit(JsonObject manifest, string type, string key, params string[] names) =>
        Field(manifest, type, key)["visibility"] = new JsonArray([.. names.Select(n => (JsonNode)n)]);

    private static void Rename(JsonObject manifest, string type, string from, string to)
    {
        var field = Field(manifest, type, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    private static void AddField(JsonObject manifest, string type, string key) =>
        Type(manifest, type)["fields"]!.AsArray().Add((JsonNode)new JsonObject { ["key"] = key, ["kind"] = "text", ["required"] = false, ["nullable"] = true, ["localized"] = false, ["constraints"] = new JsonObject() });

    /// <summary>Records this model's manifest, edited, as the model the other host applied last.</summary>
    private static async Task ApplyAsync(AroniaTestHost host, int number, Action<JsonObject> edit)
    {
        var manifest = JsonNode.Parse(SiteModel.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = $"sha256:next{number}";
        await host.SqlAsync($"""
            INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by)
            SELECT gen_random_uuid(), {number}, 'sha256:next{number}', '{manifest.ToJsonString().Replace("'", "''", StringComparison.Ordinal)}'::jsonb, plan, applied_at + interval '{number} minutes', applied_by
            FROM aronia.schema_revisions WHERE number = 1
            """);
    }

    /// <summary>Has the site-only host check which model is applied, as its loop does: the one recorded last.</summary>
    private static async Task FollowsAsync(AroniaTestHost site, int number)
    {
        await site.Services.GetRequiredService<SchemaFollower>().FollowAsync(Ct);
        Assert.Equal($"sha256:next{number}", site.Services.GetRequiredService<Schema.SchemaRegistry>().AppliedHash);
    }

    /// <summary>A read token's header: its reader is signed in, and in <paramref name="groups"/>.</summary>
    private static async Task<(string, string)[]> TokenAsync(AroniaTestHost host, params string[] groups)
    {
        var reply = await host.SendAsync("tokens", new JsonObject { ["kind"] = "read", ["site"] = "main", ["name"] = "The app", ["groups"] = new JsonArray([.. groups.Select(g => (JsonNode)g)]) });
        Assert.True(reply.Status == HttpStatusCode.Created, reply.Text);
        return [("Authorization", "Bearer " + (string)reply.Json["secret"]!)];
    }

    private static async Task<Reply> GetOkAsync(AroniaTestHost site, string path, (string, string)[] reader)
    {
        var reply = await site.GetAsync(Api + path, headers: reader);
        Assert.True(reply.Status == HttpStatusCode.OK, $"{path}: {reply.Text}");
        return reply;
    }

    private static async Task<Reply> PostOkAsync(AroniaTestHost site, string path, JsonObject body, (string, string)[] reader)
    {
        var reply = await site.GetAsync(Api + path, HttpMethod.Post, new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), reader);
        Assert.True(reply.Status == HttpStatusCode.OK, $"{path}: {reply.Text}");
        return reply;
    }

    private static string Entry(string key, string select = "") => $"entries/{Id(key)}?site=main&locale=en{(select.Length > 0 ? "&select=" + select : "")}";

    /// <summary>Every kind of read that could carry a story's intro, as text.</summary>
    private static async Task<List<string>> StoryReadsAsync(AroniaTestHost site, (string, string)[] reader)
    {
        var bodies = new List<string>();
        foreach (var path in new[]
        {
            Entry("jam"), Entry("jam", "heading,intro"), "entries?site=main&locale=en&type=story", "entries?site=main&locale=en",
            "entries?site=main&locale=en&type=story,plain&select=*", "sites/main/resolve?path=/en/jam", "sites/main/tree?locale=en&select=*",
            "search?site=main&locale=en&q=jam&snippet=true", Entry("chutney", "more{*}"),
        })
        {
            bodies.Add((await GetOkAsync(site, path, reader)).Text);
        }
        bodies.Add((await PostOkAsync(site, "batch", new JsonObject
        {
            ["one"] = new JsonObject { ["entry"] = new JsonObject { ["site"] = "main", ["locale"] = "en", ["id"] = Id("jam").ToString() } },
        }, reader)).Text);
        var graphql = (await PostOkAsync(site, "graphql", new JsonObject { ["query"] = $$"""{ stories(site: "main", locale: "en", first: 10) { nodes { intro } } entry(site: "main", locale: "en", id: "{{Id("chutney")}}") { ... on Story { more { ref { ... on Story { intro } } } } } }""" }, reader)).Json;
        Assert.Null(graphql["errors"]);
        bodies.Add(graphql.ToJsonString());
        return bodies;
    }

    private static async Task<string?> TypedIntroAsync(AroniaTestHost site, IReadOnlyCollection<string>? groups)
    {
        using var scope = site.Services.CreateScope();
        var reader = await scope.ServiceProvider.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main", Locale = "en", VisitorGroups = groups }, cancellationToken: Ct);
        return (await reader.EntryAsync<Story>(Id("jam"), cancellationToken: Ct))!.Entry.Intro;
    }

    private static Task<AroniaTestHost> SeededAsync() => SiteHost.StartAsync(configuration: new(Public) { ["Aronia:Admin:Origin"] = "http://localhost:5180" }).SeededAsync(
        $$"""{ "set": { "$key": "chutney" }, "locale": "en", "fields": { "more": { "kind": "internal", "ref": { "$key": "jam" } } } }""");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_field_goes_to_the_readers_the_applied_model_admits(bool renamed)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        await using var site = await host.StartReplicaAsync(SiteOnly);
        var signedIn = await TokenAsync(host);
        Assert.All(await StoryReadsAsync(site, Anonymous), b => Assert.Contains(Intro, b, StringComparison.Ordinal));
        Assert.Equal(Intro, await TypedIntroAsync(site, null));

        await ApplyAsync(host, 2, m =>
        {
            Admit(m, "story", "intro", "signedIn");
            if (renamed)
            {
                Rename(m, "story", "intro", "lead");
            }
        });
        if (renamed)
        {
            await host.SqlAsync("""UPDATE aronia.published_documents SET doc = replace(doc::text, '"intro":', '"lead":')::jsonb WHERE type = 'story'""");
        }
        await FollowsAsync(site, 2);

        Assert.All(await StoryReadsAsync(site, Anonymous), b => Assert.DoesNotContain(Intro, b, StringComparison.Ordinal));
        Assert.False((await GetOkAsync(site, Entry("jam"), Anonymous)).Json["fields"]!.AsObject().ContainsKey("intro"));
        Assert.Null(await TypedIntroAsync(site, null));
        Assert.DoesNotContain(Intro, (await site.GetAsync("https://www.example.com/en/jam")).Text, StringComparison.Ordinal);

        Assert.All((await StoryReadsAsync(site, signedIn)).Where(b => !b.Contains("snippet", StringComparison.Ordinal)), b => Assert.Contains(Intro, b, StringComparison.Ordinal));
        Assert.Equal(Intro, await TypedIntroAsync(site, []));
        Assert.Contains("private", (await GetOkAsync(site, Entry("jam"), signedIn)).Header("Cache-Control"), StringComparison.Ordinal);

        // The next model gives it to every reader again.
        await ApplyAsync(host, 3, m =>
        {
            if (renamed)
            {
                Rename(m, "story", "intro", "lead");
            }
        });
        await FollowsAsync(site, 3);
        Assert.Equal(Intro, (string?)(await GetOkAsync(site, Entry("jam"), Anonymous)).Json["fields"]!["intro"]);
    }

    [Fact]
    public async Task Filtering_sorting_and_counting_by_a_field_take_a_reader_the_applied_model_admits()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await using var site = await host.StartReplicaAsync(SiteOnly);
        var signedIn = await TokenAsync(host);
        await ApplyAsync(host, 2, m =>
        {
            Admit(m, "story", "rank", "signedIn");
            Admit(m, "person", "cover", "signedIn");
        });
        await FollowsAsync(site, 2);
        foreach (var path in new[]
        {
            "entries?site=main&locale=en&type=story&where[rank][gte]=2", "entries?site=main&locale=en&type=story&sort=-rank",
            "entries?site=main&locale=en&type=story&where[not][rank]=2", "entries/counts?site=main&locale=en&type=person&by=cover",
        })
        {
            var refused = await site.GetAsync(Api + path, headers: Anonymous);
            Assert.Equal((HttpStatusCode.BadRequest, "fieldHidden"), (refused.Status, (string?)refused.Json["reason"]));
            await GetOkAsync(site, path, signedIn);
        }
    }

    [Fact]
    public async Task A_group_only_the_applied_model_declares_admits_its_own_readers_alone()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await using var site = await host.StartReplicaAsync(SiteOnly);
        var (signedIn, patron) = (await TokenAsync(host), await TokenAsync(host, "patrons"));
        await ApplyAsync(host, 2, m =>
        {
            m["visibilityGroups"] = new JsonArray(new JsonObject { ["key"] = "patrons" });
            Admit(m, "story", "intro", "patrons");
            // The type's minimum is in what the other host stores for each entry.
            Type(m, "person")["visibility"] = new JsonArray("patrons");
        });
        await host.SqlAsync($"UPDATE aronia.published_documents SET visibility = 'patrons' WHERE type = 'person'");
        await FollowsAsync(site, 2);

        foreach (var reader in new[] { Anonymous, signedIn })
        {
            Assert.All(await StoryReadsAsync(site, reader), b => Assert.DoesNotContain(Intro, b, StringComparison.Ordinal));
            Assert.NotEqual(HttpStatusCode.OK, (await site.GetAsync(Api + Entry("nora"), headers: reader)).Status);
            Assert.Null((await GetOkAsync(site, Entry("jam", "author{*}"), reader)).Json["fields"]!["author"]);
            Assert.DoesNotContain("Nora", (await GetOkAsync(site, "entries?site=main&locale=en", reader)).Text, StringComparison.Ordinal);
        }
        Assert.Equal(Intro, (string?)(await GetOkAsync(site, Entry("jam"), patron)).Json["fields"]!["intro"]);
        Assert.Equal("Nora", (string?)(await GetOkAsync(site, Entry("nora"), patron)).Json["fields"]!["name"]);
    }

    [Fact]
    public async Task An_entry_of_a_type_only_the_applied_model_has_shows_no_more_than_a_stub()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await using var site = await host.StartReplicaAsync(SiteOnly);
        var signedIn = await TokenAsync(host);
        await ApplyAsync(host, 2, m =>
        {
            foreach (var (from, to) in new[] { ("person", "guest"), ("banner", "poster") })
            {
                var added = (JsonObject)Type(m, from).DeepClone();
                added["key"] = to;
                m["types"]!.AsArray().Add((JsonNode)added);
                AddField(m, to, "aside");
            }
            Admit(m, "guest", "aside", "signedIn");
        });
        await host.SqlAsync($$"""UPDATE aronia.published_documents SET type = 'guest', doc = jsonb_set(jsonb_set(doc, '{type}', '"guest"'), '{fields,aside}', '"Unlisted"') WHERE entry_id IN ('{{Id("nora")}}', '{{Id("kari")}}')""");
        await host.SqlAsync($$"""UPDATE aronia.entries SET type = 'guest' WHERE id IN ('{{Id("nora")}}', '{{Id("kari")}}')""");
        // A shared component of such a type too, in the page that holds it.
        await host.SqlAsync($$"""UPDATE aronia.published_documents SET type = 'poster', doc = jsonb_set(jsonb_set(doc, '{type}', '"poster"'), '{fields,aside}', '"Unlisted"') WHERE entry_id = '{{Id("shared")}}'""");
        await host.SqlAsync($$"""UPDATE aronia.published_documents SET doc = replace(doc::text, '"type": "banner"', '"type": "poster"')::jsonb WHERE entry_id = '{{Id("home")}}'""");
        await FollowsAsync(site, 2);

        foreach (var reader in new[] { Anonymous, signedIn })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await site.GetAsync(Api + Entry("kari"), headers: reader)).Status);
            var author = (await GetOkAsync(site, Entry("jam", "author{*,editor{*}}"), reader)).Json["fields"]!["author"]!.AsObject();
            Assert.Equal(["id", "type", "sys"], author.Select(p => p.Key));
            Assert.Equal(("guest", "Kari Ås"), ((string?)author["type"], (string?)author["sys"]!["title"]));
            var bodies = new List<string>();
            foreach (var path in new[] { "entries?site=main&locale=en", "entries?site=main&locale=en&type=story&select=*,author{*}", Entry("home"), Entry("home", "sections{*}"), "sites/main/resolve?path=/en/jam&select=author{*}" })
            {
                bodies.Add((await GetOkAsync(site, path, reader)).Text);
            }
            var graphql = (await PostOkAsync(site, "graphql", new JsonObject { ["query"] = $$"""{ entry(site: "main", locale: "en", id: "{{Id("jam")}}") { ... on Story { author { id name image } } } }""" }, reader)).Json;
            Assert.Null(graphql["errors"]);
            bodies.Add(graphql.ToJsonString());
            Assert.All(bodies, b => Assert.DoesNotContain("Unlisted", b, StringComparison.Ordinal));
            var item = (await GetOkAsync(site, "entries?site=main&locale=en", reader)).Json["items"]!.AsArray().Single(i => (string?)i!["id"] == Id("nora").ToString())!;
            Assert.Empty(item["fields"]!.AsObject());
        }
        var page = await site.GetAsync("https://www.example.com/en/jam");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Boil it.", page.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fields_the_applied_model_added_are_left_out_at_every_depth()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await using var site = await host.StartReplicaAsync(SiteOnly);
        await ApplyAsync(host, 2, m =>
        {
            foreach (var type in new[] { "story", "fact", "quote", "banner", "columns" })
            {
                AddField(m, type, "aside");
            }
            var seo = m["objects"]!.AsArray().OfType<JsonObject>().Single(o => (string?)o["name"] == "Seo");
            seo["fields"]!.AsArray().Add((JsonNode)new JsonObject { ["key"] = "aside", ["kind"] = "text", ["required"] = false, ["nullable"] = true, ["localized"] = false, ["constraints"] = new JsonObject() });
            var sticker = (JsonObject)Type(m, "fact").DeepClone();
            sticker["key"] = "sticker";
            m["types"]!.AsArray().Add((JsonNode)sticker);
        });
        // Beside every text a component holds, in the story itself, its plain object and its rich text, and a component of a new type.
        await host.SqlAsync("""UPDATE aronia.published_documents SET doc = regexp_replace(doc::text, '"fields": \{', '"fields": {"aside": "Unlisted", ', 'g')::jsonb WHERE type IN ('story', 'home', 'banner')""");
        await host.SqlAsync($$"""UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,seo}', '{"description": "Jars", "hidden": false, "aside": "Unlisted"}') WHERE entry_id = '{{Id("jam")}}'""");
        await host.SqlAsync($$$"""UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,sections,0}', '{"key": "new", "type": "sticker", "fields": {"text": "Unlisted"}}') WHERE entry_id = '{{{Id("home")}}}'""");
        await FollowsAsync(site, 2);

        var jam = (await GetOkAsync(site, Entry("jam"), Anonymous)).Json["fields"]!;
        Assert.Equal("""{"text":"Sweet"}""", jam["fact"]!["fields"]!.ToJsonString());
        Assert.Equal(["description", "hidden"], jam["seo"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["text", "by"], jam["body"]!["content"]![1]!["attrs"]!["fields"]!.AsObject().Select(p => p.Key).OrderDescending(StringComparer.Ordinal));
        var sections = (await GetOkAsync(site, Entry("home"), Anonymous)).Json["fields"]!["sections"]!.AsArray();
        Assert.Equal("sticker", (string?)sections[0]!["type"]);
        Assert.Empty(sections[0]!["fields"]!.AsObject());
        Assert.Equal("""{"text":"Lent"}""", sections[1]!["fields"]!.ToJsonString());
        Assert.Equal("Deep", (string?)sections[3]!["fields"]!["items"]![0]!["fields"]!["text"]);
        foreach (var body in await StoryReadsAsync(site, Anonymous))
        {
            Assert.DoesNotContain("Unlisted", body, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("Unlisted", sections.ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("Sweet", (await site.GetAsync("https://www.example.com/en/jam")).Text, StringComparison.Ordinal);
        Assert.Contains("Lent", (await site.GetAsync("https://www.example.com/en")).Text, StringComparison.Ordinal);
    }

    private const string Www = "https://www.example.com";

    /// <summary>Outside development, where a page that fails is the site's error page.</summary>
    private static readonly Dictionary<string, string?> LiveSiteOnly = new(SiteOnly) { ["Aronia:Environment"] = "test", ["Aronia:Authoring:DevelopmentToken"] = null };

    private static string GraphQL(string query) => new JsonObject { ["query"] = query }.ToJsonString();

    private static Task<Reply> PostAsync(AroniaTestHost site, string path, string body, params (string, string)[] headers) =>
        site.GetAsync(Api + path, HttpMethod.Post, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), headers);

    /// <summary>Holds the published documents, so that a read begun now waits in the database; waits until one does.</summary>
    private sealed class Held(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public static async Task<Held> StartAsync(AroniaTestHost host)
        {
            var connection = new NpgsqlConnection(host.ConnectionString);
            await connection.OpenAsync(Ct);
            var transaction = await connection.BeginTransactionAsync(Ct);
            await using var command = new NpgsqlCommand("LOCK TABLE aronia.published_documents IN ACCESS EXCLUSIVE MODE", connection, transaction);
            await command.ExecuteNonQueryAsync(Ct);
            return new Held(connection, transaction);
        }

        public async Task WaitedForAsync(Task read)
        {
            await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE NOT granted AND relation = 'aronia.published_documents'::regclass", connection, transaction);
            while ((long)(await command.ExecuteScalarAsync(Ct))! == 0)
            {
                Assert.False(read.IsCompleted, "The read should wait.");
                await Task.Yield();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("rest")]
    [InlineData("batch")]
    [InlineData("graphql")]
    [InlineData("typed")]
    [InlineData("page")]
    public async Task A_read_ends_with_the_model_it_began_with(string surface)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await using var site = await host.StartReplicaAsync(SiteOnly);
        async Task<string> ReadAsync()
        {
            switch (surface)
            {
                case "rest":
                    return (await GetOkAsync(site, "entries?site=main&locale=en&type=story&where[rank]=1", Anonymous)).Text;
                case "batch":
                    var sub = new JsonObject { ["entry"] = new JsonObject { ["site"] = "main", ["locale"] = "en", ["id"] = Id("jam").ToString() } };
                    var both = (await PostOkAsync(site, "batch", new JsonObject { ["one"] = sub, ["two"] = sub.DeepClone() }, Anonymous)).Json;
                    Assert.Equal(both["one"]!["fields"]!.ToJsonString(), both["two"]!["fields"]!.ToJsonString());
                    return both.ToJsonString();
                case "graphql":
                    var field = $$"""entry(site: "main", locale: "en", id: "{{Id("jam")}}") { ... on Story { intro } }""";
                    var answer = (await PostOkAsync(site, "graphql", new JsonObject { ["query"] = $"{{ one: {field} two: {field} }}" }, Anonymous)).Json["data"]!;
                    Assert.Equal(answer["one"]!.ToJsonString(), answer["two"]!.ToJsonString());
                    return answer.ToJsonString();
                case "typed":
                    return await TypedIntroAsync(site, null) ?? "";
                default:
                    return (await site.GetAsync(Www + "/en/jam")).Text;
            }
        }
        Assert.Contains(Intro, await ReadAsync(), StringComparison.Ordinal);

        await ApplyAsync(host, 2, m => Admit(m, "story", "intro", "signedIn"));
        Task<string> read;
        await using (var held = await Held.StartAsync(host))
        {
            read = ReadAsync();
            await held.WaitedForAsync(read);
            await FollowsAsync(site, 2);
        }
        Assert.Contains(Intro, await read, StringComparison.Ordinal);
        Assert.DoesNotContain(Intro, await ReadAsync(), StringComparison.Ordinal);
    }

    private sealed class Logged : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_applied_model_this_version_cannot_read_is_a_503_until_it_can(bool starting)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        var log = new Logged();
        await using var host = await SiteHost.StartAsync(configuration: new(Public) { ["Aronia:Admin:Origin"] = "http://localhost:5180" }, more: cms => cms.Services.AddSingleton<ILoggerProvider>(log)).SeededAsync();
        static void Unknown(JsonObject m) => Field(m, "story", "intro")["kind"] = "hologram";
        if (starting)
        {
            await ApplyAsync(host, 2, Unknown);
        }
        await using var site = await host.StartReplicaAsync(LiveSiteOnly);
        if (!starting)
        {
            Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/en/jam")).Status);
            await ApplyAsync(host, 2, Unknown);
        }
        var follower = site.Services.GetRequiredService<SchemaFollower>();
        for (var i = 0; i < 3; i++)
        {
            await follower.FollowAsync(Ct);
        }

        foreach (var reply in new[]
        {
            await site.GetAsync(Www + "/en/jam"), await site.GetAsync(Www + "/sitemap.xml"), await site.GetAsync(Api + Entry("jam")), await site.GetAsync(Api + "entries?site=main&locale=en"),
            await PostAsync(site, "batch", "{}"), await PostAsync(site, "graphql", GraphQL("""{ stories(site: "main", locale: "en", first: 1) { nodes { heading } } }""")),
        })
        {
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "no-store"), (reply.Status, reply.Header("Cache-Control")));
            Assert.NotNull(reply.Header("Retry-After"));
        }
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await site.GetAsync(Www + "/__aronia/health/ready")).Status);
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/__aronia/health/live")).Status);
        Assert.Single(log.Lines, l => l.Contains("hologram", StringComparison.Ordinal));

        await ApplyAsync(host, 3, _ => { });
        await FollowsAsync(site, 3);
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/en/jam")).Status);
        Assert.Equal(Intro, (string?)(await GetOkAsync(site, Entry("jam"), Anonymous)).Json["fields"]!["intro"]);
    }

    [Fact]
    public async Task A_sites_own_query_by_a_field_only_the_applied_model_restricts_is_unavailable()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await SeededAsync();
        await using var site = await host.StartReplicaAsync(LiveSiteOnly);
        async Task<ProblemException> RefusedAsync(Func<SiteReader, Task> read)
        {
            using var scope = site.Services.CreateScope();
            var reader = await scope.ServiceProvider.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: Ct);
            return await Assert.ThrowsAsync<ProblemException>(() => read(reader));
        }
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/en")).Status);
        await ApplyAsync(host, 2, m => Admit(m, "story", "rank", "signedIn"));
        await FollowsAsync(site, 2);

        // The front page lists stories by rank.
        var page = await site.GetAsync(Www + "/en");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "no-store"), (page.Status, page.Header("Cache-Control")));
        Assert.NotNull(page.Header("Retry-After"));
        foreach (var read in new Func<SiteReader, Task>[]
        {
            r => r.Query<Story>().OrderBy(s => s.Rank).ToListAsync(Ct), r => r.Query<Story>().Where(s => s.Rank, 2).ToListAsync(Ct),
        })
        {
            Assert.Equal((ProblemCode.Unavailable, "schemaAhead"), (await RefusedAsync(read) is { Problem: var p } ? p.Code : default, (await RefusedAsync(read)).Problem.Reason));
        }
        // Who asks the API names the field, and is told about it.
        var refused = await site.GetAsync(Api + "entries?site=main&locale=en&type=story&sort=-rank");
        Assert.Equal((HttpStatusCode.BadRequest, "fieldHidden"), (refused.Status, (string?)refused.Json["reason"]));
        Assert.Equal(HttpStatusCode.OK, (await site.GetAsync(Www + "/en/jam")).Status);
    }
}
