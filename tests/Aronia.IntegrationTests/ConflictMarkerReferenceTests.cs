using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Conflict markers as <c>entries.get</c> returns them name their entries as an entry's own fields do: reference stubs
/// with title and address, expanded in the same reads as the fields and never stored (docs/spec/03-content-model.md#three-kinds-of-state-per-part).
/// </summary>
public sealed class ConflictMarkerReferenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Link(string target) => new() { ["kind"] = "internal", ["ref"] = target };

    private static JsonObject Hero(string headline, string target) => new()
    {
        ["type"] = "hero", ["key"] = "h", ["fields"] = new JsonObject { ["headline"] = headline, ["callToAction"] = Link(target) },
    };

    private static async Task<(string Article, string Changeset, string[] Authors, string[] Tags, string[] Targets)> ConflictAsync(AroniaTestHost host)
    {
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari Base"));
        var ola = await Entries.CreateAndPublishAsync(host, Entries.Author("Ola Theirs"));
        var per = await Entries.CreateAndPublishAsync(host, Entries.Author("Per Mine"));
        var (_, root) = await Entries.DocsRootAsync(host);
        var mineTarget = await Entries.CreateAndPublishAsync(host, Entries.Article("mine-target", "Mine target", kari, parent: root));
        var theirTarget = await Entries.CreateAndPublishAsync(host, Entries.Article("their-target", "Their target", kari, parent: root));
        var mineTag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "MineTag" } });
        var theirTag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "TheirTag" } });
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("conflicted", "Conflicted", kari, parent: root));
        var changeset = await Cs.CreateAsync(host);
        var mine = new JsonObject
        {
            ["heading"] = "Mine heading",
            ["summary"] = "Mine summary",
            ["author"] = per,
            ["tags"] = new JsonArray(mineTag),
            ["related"] = mineTarget,
            ["callToAction"] = Link(mineTarget),
            ["sections"] = new JsonArray(Hero("Mine hero", mineTarget)),
        };
        var theirs = new JsonObject
        {
            ["heading"] = "Their heading",
            ["summary"] = "Their summary",
            ["author"] = ola,
            ["tags"] = new JsonArray(theirTag),
            ["related"] = theirTarget,
            ["callToAction"] = Link(theirTarget),
            ["sections"] = new JsonArray(Hero("Their hero", theirTarget)),
        };
        (await Cs.PatchAsync(host, article, changeset, mine)).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, theirs)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        return (article, changeset, [kari, ola, per], [mineTag, theirTag], [mineTarget, theirTarget]);
    }

    private static void Stub(JsonNode? value, string title, string? url = null)
    {
        var stub = Assert.IsType<JsonObject>(value);
        Assert.Equal(title, (string?)stub["sys"]!["title"]);
        Assert.Equal(url, (string?)stub["sys"]!["url"]);
    }

    [Fact]
    public async Task Conflict_markers_name_their_references_by_title_and_address_on_every_side()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset, authors, tags, targets) = await ConflictAsync(host);
        var view = await Cs.EntryAsync(host, article, changeset);
        var markers = view["sys"]!["conflicts"]!.AsArray().OfType<JsonObject>().ToDictionary(m => (string)m["field"]!);
        Assert.Equal(["author", "callToAction", "heading", "related", "sections", "summary", "tags"], markers.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(authors[2], (string?)markers["author"]!["mine"]!["id"]);
        Assert.Equal(authors[1], (string?)markers["author"]!["theirs"]!["id"]);

        // A reference, its list, an internal link and references in embedded components.
        Stub(markers["author"]!["mine"], "Per Mine");
        Stub(markers["author"]!["theirs"], "Ola Theirs");
        Stub(markers["tags"]!["mine"]![0], "MineTag");
        Stub(markers["tags"]!["theirs"]![0], "TheirTag");
        Stub(markers["related"]!["mine"], "Mine target", "/en/mine-target");
        Stub(markers["related"]!["theirs"], "Their target", "/en/their-target");
        var mineLink = markers["callToAction"]!["mine"]!;
        Assert.Equal("internal", (string?)mineLink["kind"]);
        Stub(mineLink["ref"], "Mine target", "/en/mine-target");
        Assert.Equal("/en/mine-target", (string?)mineLink["url"]);
        var theirLink = markers["callToAction"]!["theirs"]!;
        Stub(theirLink["ref"], "Their target", "/en/their-target");
        Assert.Equal("/en/their-target", (string?)theirLink["url"]);
        var mineHero = markers["sections"]!["mine"]![0]!;
        Assert.Equal(("hero", "Mine hero"), ((string?)mineHero["type"], (string?)mineHero["fields"]!["headline"]));
        Stub(mineHero["fields"]!["callToAction"]!["ref"], "Mine target", "/en/mine-target");
        var theirHero = markers["sections"]!["theirs"]![0]!;
        Assert.Equal(("hero", "Their hero"), ((string?)theirHero["type"], (string?)theirHero["fields"]!["headline"]));
        Stub(theirHero["fields"]!["callToAction"]!["ref"], "Their target", "/en/their-target");

        // The base side is a version read the same way (the marker itself names only its version).
        var baseVersion = (string)markers["author"]!["base"]!;
        var baseView = (await host.Authoring.GetJson($"entries/{article}/versions/{baseVersion}")).Expect(HttpStatusCode.OK).Json;
        Stub(baseView["fields"]!["author"], "Kari Base");

        // Nothing stored in the marker changed: a draft read directly still has the plain stored reference.
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var drafts = await session.Content.GetDraftsAsync(Guid.Parse(article), Ct);
            var stored = drafts.Where(d => d.ChangesetId == Guid.Parse(changeset)).SelectMany(d => d.Conflicts.OfType<JsonObject>())
                .ToDictionary(m => (string)m["field"]!);
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = authors[2], ["type"] = "author" }, stored["author"]!["mine"]));
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = targets[1], ["type"] = "article" }, stored["related"]!["theirs"]));
            Assert.False(stored["sections"]!.ToJsonString().Contains("\"sys\"", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Resolving_a_marker_with_theirs_writes_the_plain_reference()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset, _, _, targets) = await ConflictAsync(host);
        var resolved = (await host.Authoring.PostJson($"entries/{article}/conflicts", new JsonObject
        {
            ["changeset"] = changeset,
            ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "related", ["take"] = "theirs" }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(resolved["draft"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "related");
        var author = resolved["draft"]!["conflicts"]!.AsArray().OfType<JsonObject>().Single(m => (string?)m["field"] == "author");
        Stub(author["mine"], "Per Mine");
        Stub(author["theirs"], "Ola Theirs");
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            var draft = (await session.Content.GetDraftsAsync(Guid.Parse(article), Ct))
                .Single(d => d.ChangesetId == Guid.Parse(changeset) && d.Locale == PartRow.Invariant);
            var stored = Assert.IsType<JsonObject>(draft.Data["related"]);
            Assert.False(stored.ContainsKey("sys"));
            Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = targets[1], ["type"] = "article" }, stored));
        }
        var read = await Cs.EntryAsync(host, article, changeset);
        Stub(read["fields"]!["related"], "Their target", "/en/their-target");
    }

    [Fact]
    public async Task Updating_another_field_keeps_markers_with_reference_titles()
    {
        await using var host = await Hosts.StartAsync();
        var (article, changeset, authors, _, targets) = await ConflictAsync(host);
        var written = (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["memberNote"] = "A note" })).Expect(HttpStatusCode.OK).Json;
        var markers = written["draft"]!["conflicts"]!.AsArray().OfType<JsonObject>().ToDictionary(m => (string)m["field"]!);
        Assert.Equal(7, markers.Count);
        Stub(markers["author"]!["mine"], "Per Mine");
        Stub(markers["author"]!["theirs"], "Ola Theirs");
        Assert.Equal(authors[2], (string?)markers["author"]!["mine"]!["id"]);
        Stub(markers["related"]!["mine"], "Mine target", "/en/mine-target");
        Stub(markers["sections"]!["theirs"]![0]!["fields"]!["callToAction"]!["ref"], "Their target", "/en/their-target");
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        var drafts = await session.Content.GetDraftsAsync(Guid.Parse(article), Ct);
        var stored = drafts.Where(d => d.ChangesetId == Guid.Parse(changeset)).SelectMany(d => d.Conflicts.OfType<JsonObject>())
            .ToDictionary(m => (string)m["field"]!);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = authors[2], ["type"] = "author" }, stored["author"]!["mine"]));
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["id"] = targets[1], ["type"] = "article" }, stored["related"]!["theirs"]));
    }

    [Fact]
    public async Task Updating_another_field_expands_markers_with_the_same_statements_as_without_them()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; the core reads the same on both.");
        await using var host = await Hosts.StartAsync();
        var (article, changeset, _, _, _) = await ConflictAsync(host);
        var withMarkers = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
            (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["memberNote"] = "With markers" })).Expect(HttpStatusCode.OK));
        (await host.Authoring.PostJson($"entries/{article}/conflicts", new JsonObject
        {
            ["changeset"] = changeset,
            ["resolutions"] = new JsonArray([.. new[] { "heading", "summary", "author", "tags", "related", "callToAction", "sections" }
                .Select(f => (JsonNode)new JsonObject { ["field"] = f, ["take"] = "mine" })]),
        })).Expect(HttpStatusCode.OK);
        var withoutMarkers = await DerivedDraftRouteTests.RoundTripsAsync(host, async () =>
            (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["memberNote"] = "Without markers" })).Expect(HttpStatusCode.OK));
        Assert.Equal(withoutMarkers, withMarkers);
    }

    [Fact]
    public async Task Reading_markers_expands_them_with_the_fields_in_one_lookup_per_level()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; the core reads the same on both.");
        await using var host = await Hosts.StartAsync();
        var (article, changeset, _, _, _) = await ConflictAsync(host);
        JsonArray Markers(JsonObject read) => read["sys"]!["conflicts"]!.AsArray();
        var withMarkers = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Cs.EntryAsync(host, article, changeset));
        Assert.True(Markers(await Cs.EntryAsync(host, article, changeset)).Count >= 7);
        // Resolving every marker takes the published values, with the same reference shapes and no marker lookups.
        (await host.Authoring.PostJson($"entries/{article}/conflicts", new JsonObject
        {
            ["changeset"] = changeset,
            ["resolutions"] = new JsonArray([.. new[] { "heading", "summary", "author", "tags", "related", "callToAction", "sections" }
                .Select(f => (JsonNode)new JsonObject { ["field"] = f, ["take"] = "theirs" })]),
        })).Expect(HttpStatusCode.OK);
        var withoutMarkers = await DerivedDraftRouteTests.RoundTripsAsync(host, () => Cs.EntryAsync(host, article, changeset));
        Assert.Empty(Markers(await Cs.EntryAsync(host, article, changeset)));
        Assert.Equal(withoutMarkers, withMarkers);
    }
}
