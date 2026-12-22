using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Operations.Changesets;
using Aronia.Schema;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>One thing a changeset does to where pages are.</summary>
public abstract record MoveChange;

/// <summary>Gives a page, a category, a product or the story another slug.</summary>
public sealed record ReSlug(int Entry, int Slug) : MoveChange;

/// <summary>Puts a section below another page (never below one that moves itself, so no program makes a loop).</summary>
public sealed record MoveSection(int Section, int Parent) : MoveChange;

/// <summary>Puts a product below another category.</summary>
public sealed record MoveProduct(int Product, int Category) : MoveChange;

/// <summary>Mounts the story at another page.</summary>
public sealed record MoveMount(int Page) : MoveChange;

/// <summary>A new page, below another.</summary>
public sealed record AddBelow(int Parent, int Slug) : MoveChange;

/// <summary>A step of a program: a changeset published now or scheduled, one taken off the schedule, or an hour that passes.</summary>
public abstract record ScheduleStep;

public sealed record PublishNow(MoveChange[] Changes) : ScheduleStep;

public sealed record ScheduleAt(MoveChange[] Changes, int Minutes) : ScheduleStep;

public sealed record TakeOff(int Scheduled) : ScheduleStep;

public sealed record HourPasses : ScheduleStep;

/// <summary>
/// Scheduled changesets that move sections, category prefixes and a mount, and publish pages, over a small pool of paths (#327): a
/// publish, a schedule or an unschedule is refused exactly when two pages would have one URL after it or after a changeset that comes
/// due later, whatever moved them there; and so nothing scheduled fails when it is due, and every page is where the model has it.
/// </summary>
/// <remarks>
/// A slug or a place is changed by one scheduled changeset at a time, as a second one would be a conflict of its own. Every category keeps
/// a product of its own, whose prefix therefore stays.
/// </remarks>
public sealed class ScheduledMoveProperties
{
    private static readonly string[] Slugs = ["a", "b", "c", "d"];

    private static long Iterations => long.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? n : 60;

    private static readonly Gen<MoveChange> AnyChange = Gen.Frequency(
        (8, Gen.Select(Gen.Int[0, 11], Gen.Int[0, 3], (e, s) => (MoveChange)new ReSlug(e, s))),
        (3, Gen.Select(Gen.Int[0, 1], Gen.Int[0, 2], (s, p) => (MoveChange)new MoveSection(s, p))),
        (1, Gen.Select(Gen.Int[0, 1], Gen.Int[0, 1], (p, c) => (MoveChange)new MoveProduct(p, c))),
        (2, Gen.Int[0, 5].Select(p => (MoveChange)new MoveMount(p))),
        (1, Gen.Select(Gen.Int[0, 5], Gen.Int[0, 3], (p, s) => (MoveChange)new AddBelow(p, s))));

    private static readonly Gen<MoveChange[]> SomeChanges = Gen.Frequency((3, AnyChange.Array[1, 1]), (2, AnyChange.Array[2, 4]));

    private static readonly Gen<ScheduleStep[]> Program = Gen.Frequency(
        (4, SomeChanges.Select(c => (ScheduleStep)new PublishNow(c))),
        (7, Gen.Select(SomeChanges, Gen.Int[1, 240], (c, m) => (ScheduleStep)new ScheduleAt(c, m))),
        (1, Gen.Int[0, 5].Select(s => (ScheduleStep)new TakeOff(s))),
        (1, Gen.Const((ScheduleStep)new HourPasses()))).Array[3, 16];

    [Fact]
    public async Task What_would_fail_when_it_is_due_is_refused_before()
    {
        await Program.SampleAsync(
            async program =>
            {
                await using var host = await AroniaTestHost.StartAsync<ShortPaths>(cms => cms.AddSite<MainSite>());
                await new Runner(host).RunAsync(program);
            },
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: program => string.Join("\n", program.Select((step, i) => $"{i}: {Print(step)}")));
    }

    private static string Print(ScheduleStep step) => step switch
    {
        PublishNow(var changes) => $"now: {string.Join("; ", changes.Select(c => c.ToString()))}",
        ScheduleAt(var changes, var minutes) => $"in {minutes} minutes: {string.Join("; ", changes.Select(c => c.ToString()))}",
        _ => step.ToString(),
    };

    /// <summary>The test model with products right below their category and stories right below their mount, so that both can meet pages of the tree.</summary>
    private sealed class ShortPaths : IContentModel
    {
        public static ContentModel Model { get; } = Edited();

        private static ContentModel Edited()
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            foreach (var (type, first) in new[] { ("product", "ref:category:slug"), ("story", "mount:settings:newsPage") })
            {
                manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == type)!["route"] = new JsonObject { ["tokens"] = new JsonArray(first, "slug"), ["tree"] = false };
            }
            var hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
            manifest["hash"] = hash;
            return new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
        }
    }

    private sealed class Runner(AroniaTestHost host)
    {
        /// <summary>
        /// Where everything is: slugs by entry, and what each page is below (a page, a category, or the mount for the story; the mount is
        /// below the page it is at).
        /// </summary>
        private sealed record World(IReadOnlyDictionary<string, string> Slug, IReadOnlyDictionary<string, string> Below)
        {
            public World With(IEnumerable<(string Entry, bool Place, string Value)> changes)
            {
                var (slug, below) = (new Dictionary<string, string>(Slug, StringComparer.Ordinal), new Dictionary<string, string>(Below, StringComparer.Ordinal));
                foreach (var (entry, place, value) in changes)
                {
                    (place ? below : slug)[entry] = value;
                }
                return new World(slug, below);
            }
        }

        private sealed record Scheduled(string Id, DateTimeOffset At, List<(string Entry, bool Place, string Value)> Changes);

        private const string MountKey = "mount";
        private World _now = new(new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal));
        private readonly List<Scheduled> _scheduled = [];
        private string _root = "", _settings = "", _story = "";
        private string[] _sections = [], _tops = [], _pages = [], _categories = [], _named = [];

        public async Task RunAsync(ScheduleStep[] program)
        {
            _root = await PageAsync("home", null);
            // Two pages that stay below the home page, two sections that move, and pages below those.
            _tops = [await PageAsync("a", _root), await PageAsync("b", _root)];
            _sections = [await PageAsync("c", _root), await PageAsync("s", _root)];
            var children = new List<string>();
            foreach (var section in _sections)
            {
                children.Add(await PageAsync("a", section));
                children.Add(await PageAsync("b", children[^1]));
            }
            _pages = [.. _tops, .. _sections, .. children];
            _categories = [await CategoryAsync("x"), await CategoryAsync("y")];
            await ProductAsync("keep", _categories[0]);
            await ProductAsync("keep", _categories[1]);
            var products = new[] { await ProductAsync("a", _categories[0]), await ProductAsync("b", _categories[1]) };
            _settings = await PublishedAsync(new JsonObject { ["type"] = "settings", ["site"] = "main", ["fields"] = new JsonObject { ["newsPage"] = _tops[0] } });
            _story = await PublishedAsync(new JsonObject { ["type"] = "story", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = "d", ["heading"] = "d", ["publishedOn"] = "2027-03-01" } });
            _now = _now.With([(MountKey, true, _tops[0]), (_story, false, "d"), (_story, true, MountKey)]);
            // The sections, their pages and the categories more often than the others.
            _named = [.. _sections, .. children, .. _categories, .. _categories, .. products];
            await CheckAsync("At the start");
            for (var step = 0; step < program.Length; step++)
            {
                await StepAsync(program[step], $"After step {step} ({Print(program[step])})", products);
            }
            while (_scheduled.Count > 0)
            {
                await StepAsync(new HourPasses(), "At the end", products);
            }
        }

        private async Task StepAsync(ScheduleStep step, string when, string[] products)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            switch (step)
            {
                case PublishNow(var wanted):
                    var (id, changes) = await DraftAsync(wanted, products);
                    if (changes.Count > 0)
                    {
                        var after = _now.With(changes);
                        if (await ExpectAsync(when, $"changesets/{id}/publish", new JsonObject(), Shared(after, _scheduled), id))
                        {
                            _now = after;
                        }
                    }
                    break;
                case ScheduleAt(var wanted, var minutes):
                    (id, changes) = await DraftAsync(wanted, products);
                    if (changes.Count > 0)
                    {
                        var added = new Scheduled(id, host.Clock.GetUtcNow().AddMinutes(minutes), changes);
                        List<Scheduled> with = [.. _scheduled.Append(added).OrderBy(s => s.At)];
                        if (await ExpectAsync(when, $"changesets/{id}/schedule", new JsonObject { ["publishAt"] = added.At.ToString("O") }, Shared(_now, with), id))
                        {
                            _scheduled.Clear();
                            _scheduled.AddRange(with);
                        }
                    }
                    break;
                case TakeOff(var which) when _scheduled.Count > 0:
                    var off = _scheduled[which % _scheduled.Count];
                    if (await ExpectAsync(when, $"changesets/{off.Id}/unschedule", new JsonObject(), Shared(_now, [.. _scheduled.Where(s => s != off)]), null))
                    {
                        _scheduled.Remove(off);
                    }
                    break;
                case HourPasses:
                    host.Clock.Advance(TimeSpan.FromHours(1));
                    await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(TestContext.Current.CancellationToken);
                    foreach (var due in _scheduled.Where(s => s.At <= host.Clock.GetUtcNow()).ToList())
                    {
                        _now = _now.With(due.Changes);
                        _scheduled.Remove(due);
                    }
                    break;
            }
            await CheckAsync(when);
        }

        /// <summary>A URL two pages would have, or a path two categories would, now or after one of the scheduled changesets.</summary>
        private string? Shared(World now, IReadOnlyList<Scheduled> scheduled)
        {
            foreach (var changes in scheduled.Select(s => s.Changes).Prepend([]))
            {
                now = now.With(changes);
                var urls = Urls(now).Select(u => u.Url).Concat(_categories.Select(c => $"/{now.Slug[c]} (category)"));
                if (urls.GroupBy(u => u, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } shared)
                {
                    return shared.Key;
                }
            }
            return null;
        }

        private IEnumerable<(string Url, string Entry)> Urls(World world)
        {
            return world.Slug.Keys.Where(e => !_categories.Contains(e)).Select(e => (Url(e), e));

            string Url(string entry) => entry == _root ? "/"
                : entry == MountKey ? Url(world.Below[MountKey])
                : _categories.Contains(entry) ? "/" + world.Slug[entry]
                : Url(world.Below[entry]).TrimEnd('/') + "/" + world.Slug[entry];
        }

        /// <summary>Drafts what of the changes is one, and isn't about something a scheduled changeset changes, in a changeset.</summary>
        private async Task<(string Id, List<(string Entry, bool Place, string Value)>)> DraftAsync(MoveChange[] wanted, string[] products)
        {
            var id = (string)(await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Step" })).Json!["id"]!;
            var changes = new List<(string Entry, bool Place, string Value)>();
            foreach (var change in wanted)
            {
                if (change is AddBelow(var parent, var added))
                {
                    var page = await CreateAsync(Page(Slugs[added], _pages[parent]), id);
                    changes.AddRange([(page, false, Slugs[added]), (page, true, _pages[parent])]);
                    continue;
                }
                var (entry, place, value) = change switch
                {
                    ReSlug(var e, var slug) => (e < _named.Length ? _named[e] : _story, false, Slugs[slug]),
                    MoveSection(var section, var to) => (_sections[section], true, to == 2 ? _root : _tops[to]),
                    MoveProduct(var product, var category) => (products[product], true, _categories[category]),
                    MoveMount(var page) => (MountKey, true, _pages[page]),
                    _ => throw new InvalidOperationException(),
                };
                if ((place ? _now.Below : _now.Slug)[entry] == value || changes.Concat(_scheduled.SelectMany(s => s.Changes)).Any(c => c.Entry == entry && c.Place == place))
                {
                    continue;
                }
                var (status, json) = place && _sections.Contains(entry)
                    ? await SendAsync(HttpMethod.Post, $"entries/{entry}/move", new JsonObject { ["parent"] = value, ["changeset"] = id })
                    : await SetAsync(entry == MountKey ? _settings : entry, id, entry == MountKey ? "newsPage" : place ? "category" : "slug", value);
                Expect(status == HttpStatusCode.OK, $"{change} couldn't be drafted: {json}");
                changes.Add((entry, place, value));
            }
            return (id, changes);
        }

        /// <summary>Does what the step does, and compares its answer with the model's. True when it was done.</summary>
        private async Task<bool> ExpectAsync(string when, string url, JsonObject body, string? shared, string? changeset)
        {
            var (status, json) = await SendAsync(HttpMethod.Post, url, body);
            if (shared is null)
            {
                Expect(status == HttpStatusCode.OK, $"{when}: refused, though no two pages would ever have one URL: {json}");
                return true;
            }
            Expect(status != HttpStatusCode.OK, $"{when}: two pages would have {shared}, but it was accepted.");
            Expect(((string?)json?["reason"] == "breaksScheduled" ? (string?)json["cause"]?["reason"] : (string?)json?["reason"]) == "routeTaken", $"{when}: {shared} is taken, but the refusal is {json}");
            if (changeset is not null)
            {
                await SendAsync(HttpMethod.Post, $"changesets/{changeset}/abandon", new JsonObject());
            }
            return false;
        }

        /// <summary>Nothing scheduled failed, and every page is where the model has it.</summary>
        private async Task CheckAsync(string when)
        {
            await using var connection = await TestDb.OpenAsync(host.ConnectionString);
            await using (var failed = connection.Command("SELECT count(*) FROM aronia.changesets WHERE state = 'failed'"))
            {
                Expect(Convert.ToInt64(await failed.ExecuteScalarAsync(), CultureInfo.InvariantCulture) == 0, $"{when}, a scheduled changeset failed when it was due.");
            }
            var stored = new List<string>();
            await using var command = connection.Command(
                """
                SELECT CASE WHEN a.id IS NULL THEN r.path WHEN a.path = '/' THEN '/' || r.path ELSE a.path || '/' || r.path END, r.entry_id
                FROM aronia.routes r LEFT JOIN aronia.routes a ON a.id = r.anchor_route_id WHERE r.kind = 'canonical'
                """);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                stored.Add($"{reader.GetString(0)} {reader.GetGuid(1)}");
            }
            var expected = Urls(_now).Select(u => $"{u.Url} {u.Entry}").Order(StringComparer.Ordinal).ToList();
            Expect(expected.SequenceEqual(stored.Order(StringComparer.Ordinal)), $"{when}, the pages are at\n{string.Join("\n", stored.Order(StringComparer.Ordinal))}\nand not at\n{string.Join("\n", expected)}");
        }

        private static JsonObject Page(string slug, string? parent)
        {
            var body = new JsonObject { ["type"] = "landingPage", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["heading"] = slug, ["publishedOn"] = "2027-03-01" } };
            if (parent is not null)
            {
                body["parent"] = parent;
            }
            return body;
        }

        private async Task<string> PageAsync(string slug, string? parent)
        {
            var id = await PublishedAsync(Page(slug, parent));
            _now = _now.With(parent is null ? [(id, false, slug)] : [(id, false, slug), (id, true, parent)]);
            return id;
        }

        private async Task<string> CategoryAsync(string slug)
        {
            var id = await PublishedAsync(new JsonObject { ["type"] = "category", ["fields"] = new JsonObject { ["name"] = slug, ["slug"] = slug } });
            _now = _now.With([(id, false, slug)]);
            return id;
        }

        private async Task<string> ProductAsync(string slug, string category)
        {
            var id = await PublishedAsync(new JsonObject { ["type"] = "product", ["site"] = "main", ["fields"] = new JsonObject { ["slug"] = slug, ["name"] = slug, ["category"] = category } });
            _now = _now.With([(id, false, slug), (id, true, category)]);
            return id;
        }

        private async Task<string> PublishedAsync(JsonObject body)
        {
            var id = await CreateAsync(body, null);
            var published = await SendAsync(HttpMethod.Post, $"entries/{id}/publish", new JsonObject());
            Expect(published.Status == HttpStatusCode.OK, $"Publishing {body.ToJsonString()} answered {published.Json}");
            return id;
        }

        private async Task<string> CreateAsync(JsonObject body, string? changeset)
        {
            if (changeset is not null)
            {
                body["changeset"] = changeset;
            }
            var (status, json) = await SendAsync(HttpMethod.Post, "entries", body);
            Expect(status == HttpStatusCode.Created, $"Creating {body.ToJsonString()} answered {(int)status}: {json}");
            return (string)json!["entry"]!["id"]!;
        }

        private Task<(HttpStatusCode Status, JsonNode? Json)> SetAsync(string entry, string changeset, string field, string value)
        {
            var body = new JsonObject { ["set"] = new JsonObject { [field] = value }, ["changeset"] = changeset };
            if (_categories.Contains(entry))
            {
                body["locale"] = "en";
            }
            return SendAsync(HttpMethod.Patch, $"entries/{entry}", body);
        }

        private async Task<(HttpStatusCode Status, JsonNode? Json)> SendAsync(HttpMethod method, string url, JsonObject body)
        {
            using var request = new HttpRequestMessage(method, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            using var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
        }

        private static void Expect(bool condition, string message)
        {
            if (!condition)
            {
                throw new PropertyFailure(message);
            }
        }
    }
}
