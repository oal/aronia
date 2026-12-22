using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Which entries a publish finds with a <c>[Unique]</c> value it publishes (docs/spec/03-content-model.md), and that it asks storage for all its values at once (#355).
/// </summary>
public sealed class UniqueValueTests(ITestOutputHelper output)
{
    private static async Task<string> DraftAsync(AroniaTestHost host, string changeset, JsonObject create) =>
        await Entries.CreateAsync(host, create.With("changeset", changeset));

    private static JsonObject Note(JsonObject fields) => new() { ["type"] = "note", ["fields"] = new JsonObject([.. fields.Select(f => KeyValuePair.Create(f.Key, f.Value?.DeepClone())), new("heading", "Note")]) };

    /// <summary>What validating a changeset says of each entry: the pointers and messages of its <c>notUnique</c> problem.</summary>
    private static async Task<Dictionary<string, string[]>> RefusedAsync(AroniaTestHost host, string changeset)
    {
        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        var problems = validation["problems"]?.AsArray() ?? [];
        Assert.All(problems, p => Assert.Equal("notUnique", (string?)p!["problem"]!["reason"]));
        return problems.ToDictionary(p => (string)p!["entry"]!, p => p!["problem"]!["errors"]!.AsArray().Select(e => $"{e!["pointer"]} {e["message"]}").ToArray());
    }

    [Fact]
    public async Task Each_entry_of_a_changeset_names_the_first_live_entry_with_its_value()
    {
        await using var host = await Hosts.StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var others = new List<string>();
        foreach (var name in new[] { "Ola", "Per", "Anne" })
        {
            others.Add(await Entries.CreateAndPublishAsync(host, Entries.Author(name)));
        }
        // Published while 'name' wasn't unique: the two share a value.
        await Database.ExecuteAsync(host, "UPDATE aronia.published_documents SET doc = jsonb_set(doc, '{fields,name}', '\"Ola\"') WHERE entry_id = $1::uuid", others[1]);
        await Entries.CreateAsync(host, Entries.Author("Drafted"));

        var changeset = await Cs.CreateAsync(host);
        var stored = await DraftAsync(host, changeset, Entries.Author("Kari"));
        var shared = await DraftAsync(host, changeset, Entries.Author("Ola"));
        var one = await DraftAsync(host, changeset, Entries.Author("Twice"));
        var two = await DraftAsync(host, changeset, Entries.Author("Twice"));
        await DraftAsync(host, changeset, Entries.Author("kari"));
        await DraftAsync(host, changeset, Entries.Author("Drafted"));
        // A value an entry of the changeset gives up is free, and one it takes isn't.
        (await Cs.PatchAsync(host, others[2], changeset, new JsonObject { ["name"] = "Renamed" })).Expect(HttpStatusCode.OK);
        await DraftAsync(host, changeset, Entries.Author("Anne"));
        var taken = await DraftAsync(host, changeset, Entries.Author("Renamed"));

        var refused = await RefusedAsync(host, changeset);
        Assert.Equal(new[] { stored, shared, one, two, taken, others[2] }.Order(StringComparer.Ordinal), refused.Keys.Order(StringComparer.Ordinal));
        AssertNames(refused[stored], "Kari", kari);
        AssertNames(refused[shared], "Ola", new[] { others[0], others[1] }.Order(StringComparer.Ordinal).First());
        AssertNames(refused[one], "Twice", two);
        AssertNames(refused[two], "Twice", one);
        AssertNames(refused[taken], "Renamed", others[2]);
        AssertNames(refused[others[2]], "Renamed", taken);

        static void AssertNames(string[] errors, string value, string other) => Assert.All(errors, e =>
        {
            Assert.StartsWith($"/fields/name 'name' is \"{value}\" in '", e, StringComparison.Ordinal);
            Assert.EndsWith($"like entry '{other}'", e, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Entries_can_swap_their_values_in_one_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var one = await Entries.CreateAndPublishAsync(host, Entries.Author("One"));
        var two = await Entries.CreateAndPublishAsync(host, Entries.Author("Two"));
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, one, changeset, new JsonObject { ["name"] = "Two" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, two, changeset, new JsonObject { ["name"] = "One" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        Assert.Equal("Two", (string?)(await Cs.EntryAsync(host, one))["fields"]!["name"]);
    }

    /// <summary>A localized value is compared within its locale, and several fields of an entry are each answered for.</summary>
    [Fact]
    public async Task Values_are_compared_within_their_locale_and_field()
    {
        EditedModel.Use(m => EditedModel.Field(m, "author", "bio")["constraints"] = new JsonObject { ["unique"] = true });
        await using var host = await EditedModel.StartAsync();
        var live = await Entries.CreateAsync(host, Entries.Author("Live", "English").With("locale", "en"));
        (await Cs.PatchAsync(host, live, null, new JsonObject { ["bio"] = "Norsk" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{live}/publish")).Expect(HttpStatusCode.OK);

        var changeset = await Cs.CreateAsync(host);
        var other = await DraftAsync(host, changeset, Entries.Author("English", "Norsk").With("locale", "en"));
        var same = await DraftAsync(host, changeset, Entries.Author("Live", "Norsk").With("locale", "nb"));

        var refused = await RefusedAsync(host, changeset);
        Assert.DoesNotContain(other, refused.Keys);
        Assert.Equal([$"/fields/name 'name' is \"Live\" in 'nb', like entry '{live}'", $"/fields/bio 'bio' is \"Norsk\" in 'nb', like entry '{live}'"], refused[same]);
    }

    /// <summary>Numbers are the same however they are written, with storage and within the changeset; text is compared as it is.</summary>
    [Fact]
    public async Task Numbers_are_compared_by_value_and_text_exactly()
    {
        EditedModel.Use(m =>
        {
            var rating = EditedModel.Field(m, "landingPage", "rating").DeepClone().AsObject();
            (rating["required"], rating["nullable"], rating["default"], rating["constraints"]) = (false, true, null, new JsonObject { ["unique"] = true });
            SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(rating);
            EditedModel.Field(m, "note", "tagline")["constraints"] = new JsonObject { ["unique"] = true };
        });
        await using var host = await EditedModel.StartAsync();
        var live = await Entries.CreateAndPublishAsync(host, Note(new() { ["rating"] = JsonNode.Parse("4.0"), ["tagline"] = "It's \"4\" \\ ærlig 🙂" }));

        var changeset = await Cs.CreateAsync(host);
        var four = await DraftAsync(host, changeset, Note(new() { ["rating"] = 4, ["tagline"] = "4" }));
        var text = await DraftAsync(host, changeset, Note(new() { ["rating"] = 4.5, ["tagline"] = "It's \"4\" \\ ærlig 🙂" }));
        var one = await DraftAsync(host, changeset, Note(new() { ["rating"] = JsonNode.Parse("7"), ["tagline"] = "7" }));
        var two = await DraftAsync(host, changeset, Note(new() { ["rating"] = JsonNode.Parse("7.0"), ["tagline"] = "7.0" }));
        // Empty values are nobody's.
        await DraftAsync(host, changeset, Note(new() { ["rating"] = null, ["tagline"] = "" }));
        await DraftAsync(host, changeset, Note(new() { ["rating"] = null, ["tagline"] = "" }));

        var refused = await RefusedAsync(host, changeset);
        Assert.Equal(new[] { four, text, one, two }.Order(StringComparer.Ordinal), refused.Keys.Order(StringComparer.Ordinal));
        AssertField(four, "rating", live);
        AssertField(text, "tagline", live);
        AssertField(one, "rating", two);
        AssertField(two, "rating", one);

        void AssertField(string entry, string field, string other) => Assert.All(refused[entry], e =>
        {
            Assert.StartsWith($"/fields/{field} ", e, StringComparison.Ordinal);
            Assert.EndsWith($"like entry '{other}'", e, StringComparison.Ordinal);
        });
    }

    /// <summary>A scheduled changeset is checked against what a publish before it takes, and what the publish gives up.</summary>
    [Fact]
    public async Task A_scheduled_changeset_is_checked_with_the_values_as_they_will_be()
    {
        await using var host = await Hosts.StartAsync();
        var live = await Entries.CreateAndPublishAsync(host, Entries.Author("Live"));
        var scheduled = await Cs.CreateAsync(host);
        await DraftAsync(host, scheduled, Entries.Author("Later"));
        (await host.Authoring.PostConfirmed($"changesets/{scheduled}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        var now = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, live, now, new JsonObject { ["name"] = "Later" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{now}/publish", new JsonObject())).Problem(HttpStatusCode.UnprocessableEntity, "validation", "breaksScheduled");
        (await Cs.PatchAsync(host, live, now, new JsonObject { ["name"] = "Sooner" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{now}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_changeset_asks_storage_for_its_unique_values_once_however_many_it_has()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read is decided in the core, for both storages.");
        await using var host = await Hosts.StartAsync();
        var trips = new Dictionary<int, long>();
        foreach (var size in new[] { 5, 40 })
        {
            var changeset = await Cs.CreateAsync(host);
            for (var i = 0; i < size; i++)
            {
                await DraftAsync(host, changeset, Entries.Author($"Author {size} {i}"));
            }
            trips[size] = await DerivedDraftRouteTests.RoundTripsAsync(host, async () => (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK));
        }
        Assert.Equal(trips[5], trips[40]);
    }

    /// <summary>Validating a changeset that changes every author of many, with and without <c>[Unique]</c> on their name, and one that changes one of them (docs/perf/v2.md).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_changeset_of_many_unique_values_validates(bool unique)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure many [Unique] values in one publish (docs/perf/v2.md).");
        var size = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var n) && n > 0 ? n : 2_000;
        EditedModel.Use(m => EditedModel.Field(m, "author", "name")["constraints"]!.AsObject()["unique"] = unique);
        await using var host = await EditedModel.StartAsync();
        var first = await host.ExecuteAsync(new CreateChangeset { Title = "Authors" });
        var authors = new List<Guid>();
        for (var i = 0; i < size; i++)
        {
            authors.Add((await host.ExecuteAsync(new CreateEntry { Type = "author", Changeset = first.Id, Fields = new JsonObject { ["name"] = $"Author {i}" } })).Entry.Id);
        }
        await host.ExecuteAsync(new PublishChangeset { Changeset = first.Id });
        foreach (var changed in new[] { size, 1 })
        {
            var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Changes" });
            foreach (var author in authors.Take(changed))
            {
                await host.ExecuteAsync(new UpdateEntry { Entry = author, Changeset = changeset.Id, Set = new JsonObject { ["email"] = "author@example.com" } });
            }
            var times = new List<double>();
            for (var run = 0; run < 7; run++)
            {
                var started = Stopwatch.GetTimestamp();
                Assert.True((await host.ExecuteAsync(new ValidateChangeset { Changeset = changeset.Id })).Valid);
                times.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            times.Sort();
            output.WriteLine($"{(SqliteTestStorage.Selected ? "SQLite" : "Postgres")}, {(unique ? "[Unique]" : "not unique")}, {changed} of {size} authors: median {times[3]:F0} ms ({times[0]:F0}–{times[^1]:F0})");
        }
    }
}
