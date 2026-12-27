using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.TestStorage;

namespace Aronia.PropertyTests;

/// <summary>
/// Due work on trees, mounts and shared addresses: random tree suffixes and mounted-story swaps fall due together with
/// a changeset at their moment, after an earlier entry already ended. A run over downtime gives the same result as
/// running each moment in turn, and what stays live is what something live still needs.
/// </summary>
public sealed class DueWorkRichProperties(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int Iterations => int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(4, n / 2) : 6;

    private sealed record Setup(AroniaTestHost Host, DateTimeOffset Start) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Host.DisposeAsync();

        public DateTimeOffset At(int seconds) => Start.AddSeconds(seconds);

        public async Task<string> CreateAndPublishAsync(JsonObject body)
        {
            var entry = (string)(await PostAsync(Host.Authoring, "entries", body, HttpStatusCode.Created))["entry"]!["id"]!;
            await PostAsync(Host.Authoring, $"entries/{entry}/publish", null, HttpStatusCode.OK);
            return entry;
        }
    }

    private static async Task<JsonObject> SendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body, params HttpStatusCode[] expected)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        if (!expected.Contains(response.StatusCode))
        {
            throw new PropertyFailure($"{method} {path} answered {(int)response.StatusCode}, expected {string.Join(" or ", expected.Select(s => (int)s))}: {text}");
        }
        return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
    }

    private static Task<JsonObject> PostAsync(HttpClient client, string path, JsonNode? body, params HttpStatusCode[] expected) =>
        SendAsync(client, HttpMethod.Post, path, body, expected);

    private static Task<JsonObject> PatchAsync(HttpClient client, string path, JsonNode? body, params HttpStatusCode[] expected) =>
        SendAsync(client, HttpMethod.Patch, path, body, expected);

    private static Task<JsonObject> GetAsync(HttpClient client, string path, params HttpStatusCode[] expected) =>
        SendAsync(client, HttpMethod.Get, path, null, expected);

    private static JsonObject Page(string slug, string? parent) => new()
    {
        ["type"] = "landingPage", ["site"] = "main",
        ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = "Heading " + slug, ["publishedOn"] = "2027-03-01" },
        ["parent"] = parent,
    };

    private static JsonObject WithKey(JsonObject body, string key, JsonNode? value)
    {
        body[key] = value;
        return body;
    }

    private static async Task<Setup> StartAsync()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        return new Setup(host, host.Clock.GetUtcNow());
    }

    private static async Task SetUntilAsync(Setup s, string entry, DateTimeOffset until) =>
        await PostAsync(s.Host.Authoring, $"entries/{entry}/publish-until",
            new JsonObject { ["publishUntil"] = until.ToString("O"), ["target"] = "shared" }, HttpStatusCode.OK);

    /// <summary>Stores an end time directly, as a later deploy can leave something the rules would have refused.</summary>
    private static async Task StoreUntilDirectlyAsync(Setup s, string entry, DateTimeOffset until, string locale = "")
    {
        await using var connection = await TestDb.OpenAsync(s.Host.ConnectionString);
        await using var command = connection.Command("UPDATE aronia.parts SET publish_until = $1 WHERE entry_id = $2 AND locale = $3");
        command.Bind(until);
        command.Bind(Guid.Parse(entry));
        command.Bind(locale);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<string> NewChangesetAsync(Setup s) =>
        (string)(await PostAsync(s.Host.Authoring, "changesets", new JsonObject { ["title"] = "At the end" }, HttpStatusCode.Created))["id"]!;

    private sealed record Outcome(List<string> Live, List<string> Absent, List<string> Check);

    [Fact]
    public async Task Due_work_on_trees_mounts_and_shared_addresses_is_the_rule_and_after_downtime_matches_step_by_step()
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        void Count(string key) => counts[key] = counts.GetValueOrDefault(key) + 1;
        for (var seed = 0; seed < Iterations; seed++)
        {
            var random = new Random(seed);
            var template = seed % 3;
            var suffixLength = random.Next(1, 4);
            var changedAtMoment = template switch
            {
                0 => random.Next(4) != 0,
                1 => true,
                _ => random.Next(4) != 0,
            };
            var storyEnds = template == 1 && random.Next(2) == 0;
            Count(template switch { 0 => "treeSuffix", 1 => "mountSwap", _ => "treeSuffixRandom" });
            if (changedAtMoment)
            {
                Count("vsChangesetAtMoment");
            }
            if (template == 1)
            {
                Count(storyEnds ? "mountStoryEnds" : "mountStoryStays");
            }

            async Task<Outcome> RunAsync(Setup s, bool stepByStep)
            {
                const int earlySeconds = 30 * 60;
                const int momentSeconds = 2 * 3600;
                var root = await s.CreateAndPublishAsync(Page("home", null));
                if (template == 1)
                {
                    var news = await s.CreateAndPublishAsync(Page("news", root));
                    var settings = await s.CreateAndPublishAsync(new JsonObject
                    {
                        ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = news },
                    });
                    var story = await s.CreateAndPublishAsync(new JsonObject
                    {
                        ["type"] = "story", ["site"] = "main",
                        ["fields"] = new JsonObject { ["slug"] = "story", ["heading"] = "Story", ["publishedOn"] = "2027-03-01" },
                    });
                    if (storyEnds)
                    {
                        await SetUntilAsync(s, story, s.At(momentSeconds));
                        await SetUntilAsync(s, news, s.At(momentSeconds));
                    }
                    else
                    {
                        await StoreUntilDirectlyAsync(s, news, s.At(momentSeconds));
                    }
                    var cs = await NewChangesetAsync(s);
                    var replacement = (string)(await PostAsync(s.Host.Authoring, "entries",
                        WithKey(Page("news", root), "changeset", cs), HttpStatusCode.Created))["entry"]!["id"]!;
                    await PatchAsync(s.Host.Authoring, $"entries/{settings}",
                        new JsonObject { ["changeset"] = cs, ["set"] = new JsonObject { ["newsPage"] = replacement } }, HttpStatusCode.OK);
                    await PostAsync(s.Host.Authoring, $"changesets/{cs}/schedule",
                        new JsonObject { ["publishAt"] = s.At(momentSeconds).ToString("O") }, HttpStatusCode.OK);
                    await AdvanceAsync(s, stepByStep, earlySeconds, momentSeconds);
                    var liveNews = await ResolveAsync(s.Host, "/news");
                    var liveStory = await ResolveAsync(s.Host, "/news/2027/story");
                    var state = (string?)(await GetAsync(s.Host.Authoring, $"changesets/{cs}", HttpStatusCode.OK))["state"];
                    if (storyEnds)
                    {
                        return new Outcome(
                            [liveNews == replacement ? "replacement" : "missing-news"],
                            [liveNews == replacement ? "old-news-down" : "old-news-still", liveStory == story ? "story-still-live" : "story-down"],
                            [liveNews == replacement ? "replacement" : "missing-news", liveStory == story ? "story-still-live" : "story-down", state ?? "null"]);
                    }
                    return new Outcome(
                        [liveNews == replacement ? "replacement" : "missing-news", liveStory == story ? "story" : "missing-story"],
                        [liveNews == replacement ? "old-news-down" : "old-news-still", liveStory == story ? "story" : "story-down"],
                        [liveNews == replacement ? "replacement" : "missing-news", liveStory == story ? "story" : "story-down", state ?? "null"]);
                }

                var early = await s.CreateAndPublishAsync(Page("early", root));
                await SetUntilAsync(s, early, s.At(earlySeconds));
                var chain = new List<(string Id, string Slug, string? Parent)>();
                string? parent = root;
                for (var i = 0; i < 3; i++)
                {
                    var slug = "p" + (i + 1);
                    var id = await s.CreateAndPublishAsync(Page(slug, parent));
                    chain.Add((id, slug, parent));
                    parent = id;
                }
                for (var i = chain.Count - 1; i >= 0; i--)
                {
                    if (chain.Count - i <= suffixLength)
                    {
                        await SetUntilAsync(s, chain[i].Id, s.At(momentSeconds));
                    }
                }
                string changeCs = "";
                if (changedAtMoment)
                {
                    changeCs = await NewChangesetAsync(s);
                    await PatchAsync(s.Host.Authoring, $"entries/{root}",
                        new JsonObject { ["changeset"] = changeCs, ["set"] = new JsonObject { ["heading"] = "Changed at the moment" } }, HttpStatusCode.OK);
                    await PostAsync(s.Host.Authoring, $"changesets/{changeCs}/schedule",
                        new JsonObject { ["publishAt"] = s.At(momentSeconds).ToString("O") }, HttpStatusCode.OK);
                }
                await AdvanceAsync(s, stepByStep, earlySeconds, momentSeconds);
                var live = new List<string>();
                var absent = new List<string>();
                absent.Add(await ResolveAsync(s.Host, "/early") is null ? "early-down" : "early-still-live");
                for (var i = 0; i < chain.Count; i++)
                {
                    var path = "/" + string.Join("/", chain.Take(i + 1).Select(c => c.Slug));
                    var found = await ResolveAsync(s.Host, path);
                    if (i >= chain.Count - suffixLength)
                    {
                        absent.Add(found is null ? chain[i].Slug : "still-live-" + chain[i].Slug);
                    }
                    else
                    {
                        live.Add(found == chain[i].Id ? chain[i].Slug : "missing-" + chain[i].Slug);
                    }
                }
                var rootView = await GetAsync(s.Host.Authoring, $"entries/{root}", HttpStatusCode.OK);
                var check = new List<string> { (string?)rootView["fields"]!["heading"] ?? "null" };
                if (changeCs != "")
                {
                    var state = (string?)(await GetAsync(s.Host.Authoring, $"changesets/{changeCs}", HttpStatusCode.OK))["state"];
                    check.Add(state ?? "null");
                    if (state == "published")
                    {
                        Count("sameMomentChangeset");
                    }
                }
                return new Outcome(live, absent, check);
            }

            await using var batch = await StartAsync();
            await using var stepped = await StartAsync();
            var batchResult = await RunAsync(batch, stepByStep: false);
            var steppedResult = await RunAsync(stepped, stepByStep: true);
            if (batchResult.Absent.Any(a => a.Contains("still-live", StringComparison.Ordinal)) || batchResult.Live.Any(l => l.Contains("missing", StringComparison.Ordinal)))
            {
                throw new PropertyFailure($"Seed {seed}: due entries didn't come down or live ones disappeared: absent [{string.Join(", ", batchResult.Absent)}], live [{string.Join(", ", batchResult.Live)}].");
            }
            if (!batchResult.Absent.SequenceEqual(steppedResult.Absent) || !batchResult.Live.SequenceEqual(steppedResult.Live)
                || !batchResult.Check.SequenceEqual(steppedResult.Check))
            {
                throw new PropertyFailure($"Seed {seed}: a batch over downtime differs from stepping: absent [{string.Join(",", batchResult.Absent)}] vs [{string.Join(",", steppedResult.Absent)}]; live [{string.Join(",", batchResult.Live)}] vs [{string.Join(",", steppedResult.Live)}]; check [{string.Join(",", batchResult.Check)}] vs [{string.Join(",", steppedResult.Check)}].");
            }
            Count("snapshotsCompared");
            Count("downtimeMoments");
        }
        output.WriteLine("DUE_PROPERTY_COUNTS " + string.Join(",", counts.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}")));
    }

    private static async Task AdvanceAsync(Setup s, bool stepByStep, int earlySeconds, int momentSeconds)
    {
        if (stepByStep)
        {
            s.Host.Clock.Advance(s.At(earlySeconds) - s.Host.Clock.GetUtcNow() + TimeSpan.FromMinutes(1));
            await RunDueAsync(s.Host);
            s.Host.Clock.Advance(s.At(momentSeconds) - s.Host.Clock.GetUtcNow() + TimeSpan.FromMinutes(4));
            await RunDueAsync(s.Host);
        }
        else
        {
            s.Host.Clock.Advance(s.At(momentSeconds) - s.Host.Clock.GetUtcNow() + TimeSpan.FromMinutes(5));
            await RunDueAsync(s.Host);
        }
    }

    private static async Task RunDueAsync(AroniaTestHost host) =>
        await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct);

    private static async Task<string?> ResolveAsync(AroniaTestHost host, string path)
    {
        using var response = await host.Query.GetAsync("sites/main/resolve?path=" + Uri.EscapeDataString(path), Ct);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }
        var text = await response.Content.ReadAsStringAsync(Ct);
        var json = JsonNode.Parse(text)!.AsObject();
        return json["kind"] is JsonValue value && value.TryGetValue<string>(out var kind) && kind == "entry" ? (string?)json["entry"]!["id"] : null;
    }
}
