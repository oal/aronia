using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Where languages are when they are aligned: taken down, deleted, live, drafted and in a changeset.</summary>
public sealed partial class AlignListTests
{
    private static async Task<JsonNode> InputsStepAsync(AroniaTestHost host) =>
        (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray()
            .Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;

    private static async Task<string> ChangesetAsync(AroniaTestHost host) =>
        (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Later" })).Expect(HttpStatusCode.Created).Json["id"]!;

    private static async Task WriteAsync(AroniaTestHost host, string entry, string locale, string field, JsonNode value, string? changeset = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["set"] = new JsonObject { [field] = value } };
        if (changeset is null) body["target"] = "shared";
        else body["changeset"] = changeset;
        (await host.Authoring.PatchJson($"entries/{entry}", body)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_language_taken_down_stays_down_when_the_others_publish_after_an_alignment()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host, [Input("a", "A en"), Input("b", "B en")], [Input("a", "A nb"), Input("b", "B nb")], "ordinary");
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb"), ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        await WriteAsync(host, id, "en", "ordinary", Items(Input("b", "B en"), Input("a", "A en")));

        (await AlignAsync(host, id, "ordinary", "en")).Expect(HttpStatusCode.OK);
        Assert.Equal(["b", "a"], Keys(await EntryAsync(host, id, "nb"), "ordinary"));
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'en' AND published_version_id IS NOT NULL", Guid.Parse(id)));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND published_version_id IS NOT NULL", Guid.Parse(id)));
    }

    [Fact]
    public async Task A_base_revision_older_than_the_from_list_is_refused_also_when_that_list_stays_as_it_is()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host, [Input("a", "A en")], [Input("a", "A nb")], "ordinary");
        var read = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;
        await WriteAsync(host, id, "en", "ordinary", Items(Input("z", "Z en"), Input("a", "A en")));

        (await AlignAsync(host, id, "ordinary", "en", baseRevision: read)).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Equal(["a"], Keys(await EntryAsync(host, id, "nb"), "ordinary"));
    }

    [Fact]
    public async Task Aligning_refuses_items_that_would_nest_too_deep_and_writes_nothing()
    {
        static JsonObject Option(string key, JsonObject? inner) => new()
        {
            ["key"] = key, ["type"] = "formOption",
            ["fields"] = new JsonObject { ["options"] = inner is null ? new JsonArray() : new JsonArray(inner) },
        };
        static JsonObject With(string key, JsonObject option)
        {
            var input = Input(key, "Label");
            input["fields"]!["options"] = new JsonArray(option);
            return input;
        }
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [With("a", Option("b", Option("c", Option("d", null))))],
            [With("a", Option("d", Option("e", null)))], "ordinary");

        var refused = (await AlignAsync(host, id, "ordinary", "en")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("more than 4 levels deep", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.DoesNotContain("\"e\"", Inputs(await EntryAsync(host, id, "en"), "ordinary").ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_plan_names_the_changeset_whose_languages_differ()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host, [Input("a", "A en")], [Input("a", "A nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = await ChangesetAsync(host);
        await WriteAsync(host, id, "nb", "title", "Skjema senere", changeset);
        await SetDraftListAsync(host, id, "nb", Items(Input("a", "A nb"), Input("c", "C nb")), changeset);
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "form", "inputs").Remove("matched"));

        Assert.Contains($"{id} (changeset {changeset})", (string?)(await InputsStepAsync(host))["description"], StringComparison.Ordinal);
        (await AlignAsync(host, id, "inputs", "en", changeset)).Expect(HttpStatusCode.OK);
        Assert.True((bool)(await InputsStepAsync(host))["supported"]!);
    }

    [Fact]
    public async Task The_plan_says_an_entry_is_deleted_and_accepts_it_once_it_is_restored_aligned_and_deleted_again()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host, [Input("a", "A en")], [Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "form", "inputs").Remove("matched"));

        Assert.Contains($"{id} (deleted, restore it to align it)", (string?)(await InputsStepAsync(host))["description"], StringComparison.Ordinal);
        (await host.Authoring.PostJson($"entries/{id}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/delete", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        var step = await InputsStepAsync(host);
        Assert.True((bool)step["supported"]!, (string?)step["description"]);
    }

    [Fact]
    public async Task Random_entries_come_back_from_their_checkpoints_and_the_new_model_starts_once_they_are_aligned_and_published()
    {
        var iterations = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var given) ? given : 10;
        var random = new Random(int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var seed) ? seed : 1151);
        EditedModel.Use(_ => { });
        var host = await EditedModel.StartAsync();
        try
        {
            var differed = 0;
            for (var i = 0; i < iterations; i++)
            {
                differed += await RandomEntryAsync(host, random) ? 1 : 0;
            }
            Assert.True(differed > iterations / 2, $"only {differed} of {iterations} entries differed");
            EditedModel.Use(m => EditedModel.Field(m, "form", "ordinary")["matched"] = true);
            host = await host.RestartAsync();
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    /// <summary>One entry with random lists live, in shared drafts and in a changeset, aligned everywhere and published; whether its languages differed.</summary>
    private static async Task<bool> RandomEntryAsync(AroniaTestHost host, Random random)
    {
        string[] locales = ["en", "nb"];
        var id = await FormWithLanguagesAsync(host, RandomInputs(random, "en"), RandomInputs(random, "nb"), "ordinary");
        if (random.Next(2) == 0)
        {
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        foreach (var locale in locales.Where(_ => random.Next(2) == 0))
        {
            var other = locales.Single(l => l != locale);
            var before = Inputs(await EntryAsync(host, id, other), "ordinary").ToJsonString();
            await WriteAsync(host, id, locale, "ordinary", Items(RandomInputs(random, locale)));
            // An ordinary list carries nothing.
            Assert.Equal(before, Inputs(await EntryAsync(host, id, other), "ordinary").ToJsonString());
        }
        var differed = false;
        string? changeset = random.Next(2) == 0 ? await ChangesetAsync(host) : null;
        if (changeset is not null)
        {
            await WriteAsync(host, id, locales[random.Next(2)], "ordinary", Items(RandomInputs(random, "later")), changeset);
        }
        // The shared drafts first: publishing them changes what a changeset shows of the languages it doesn't draft.
        foreach (var layer in changeset is null ? new string?[] { null } : [null, changeset])
        {
            if (layer is not null)
            {
                await PublishWithLabelsAsync(host, id, locales);
            }
            var read = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            foreach (var locale in locales)
            {
                var entry = await host.Authoring.GetJson($"entries/{id}?locale={locale}" + (layer is null ? "" : $"&changeset={layer}"));
                if (entry.Status == HttpStatusCode.OK && (string?)entry.Json["locale"] == locale) read[locale] = Inputs(entry.Json, "ordinary");
            }
            var from = read.Keys.ElementAt(random.Next(read.Count));
            var reply = await AlignAsync(host, id, "ordinary", from, layer);
            if (reply.Status == HttpStatusCode.UnprocessableEntity)
            {
                // The merged items would nest too deep: nothing is written, and the languages are made alike by hand.
                Assert.Contains("levels deep", (string?)reply.Json["detail"], StringComparison.Ordinal);
                foreach (var locale in read.Keys)
                {
                    Assert.True(JsonNode.DeepEquals(read[locale], Inputs(await EntryAsync(host, id, locale, layer), "ordinary")));
                    await WriteAsync(host, id, locale, "ordinary", new JsonArray(), layer);
                }
                continue;
            }
            var result = reply.Expect(HttpStatusCode.OK).Json;
            if ((bool)result["unchanged"]!)
            {
                continue;
            }
            differed = true;
            foreach (var (locale, version) in result["checkpoints"]!.AsObject())
            {
                (await RestoreAsync(host, id, (string)version!, layer)).Expect(HttpStatusCode.OK);
                var back = Inputs(await EntryAsync(host, id, locale, layer), "ordinary");
                Assert.True(JsonNode.DeepEquals(WithoutNulls(read[locale]), WithoutNulls(back)), $"{locale}\n{read[locale].ToJsonString()}\n{back.ToJsonString()}");
            }
            (await AlignAsync(host, id, "ordinary", from, layer)).Expect(HttpStatusCode.OK);
        }
        if (changeset is null)
        {
            await PublishWithLabelsAsync(host, id, locales);
        }
        return differed;
    }

    /// <summary>Publishes the entry once the labels it requires are written.</summary>
    private static async Task PublishWithLabelsAsync(AroniaTestHost host, string id, string[] locales)
    {
        foreach (var locale in locales)
        {
            var list = (JsonArray)Inputs(await EntryAsync(host, id, locale), "ordinary").DeepClone();
            foreach (var item in list)
            {
                item!["fields"]!["label"] ??= "Written " + locale;
                item["fields"]!.AsObject().Remove("secret");
                item["fields"]!.AsObject().Remove("legacy");
            }
            await WriteAsync(host, id, locale, "ordinary", list);
        }
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
    }

    /// <summary>A value without its null members: a restore writes a field left out as null.</summary>
    private static JsonNode? WithoutNulls(JsonNode? node) => node switch
    {
        JsonObject item => new JsonObject(item.Where(p => p.Value is not null).Select(p => KeyValuePair.Create(p.Key, WithoutNulls(p.Value)))),
        JsonArray list => new JsonArray([.. list.Select(WithoutNulls)]),
        _ => node?.DeepClone(),
    };

    /// <summary>Inputs with nested options, choices and a single component under a few keys, each key once.</summary>
    private static JsonObject[] RandomInputs(Random random, string locale)
    {
        var keys = new Queue<string>(Enumerable.Range(0, 14).Select(i => "k" + i).OrderBy(_ => random.Next()));
        string? Text() => random.Next(4) == 0 ? null : $"{locale} {random.Next(1000)}";
        JsonObject Option(int depth) => new()
        {
            ["key"] = keys.Dequeue(), ["type"] = "formOption",
            ["fields"] = new JsonObject
            {
                ["value"] = Text(), ["text"] = Text(),
                ["options"] = new JsonArray(depth < 3 && random.Next(2) == 0 && keys.Count > 4 ? [Option(depth + 1)] : []),
                ["child"] = depth < 3 && random.Next(3) == 0 && keys.Count > 4 ? Option(depth + 1) : null,
            },
        };
        JsonObject Choice() => new() { ["key"] = keys.Dequeue(), ["fields"] = new JsonObject { ["value"] = Text(), ["text"] = Text() } };
        return [.. Enumerable.Range(0, random.Next(4)).TakeWhile(_ => keys.Count > 5).Select(_ =>
        {
            var input = Input(keys.Dequeue(), $"{locale} label", Text());
            var fields = input["fields"]!.AsObject();
            fields.Remove("secret");
            fields.Remove("legacy");
            fields["options"] = new JsonArray(random.Next(2) == 0 && keys.Count > 4 ? [Option(1)] : []);
            fields["choices"] = new JsonArray(random.Next(2) == 0 && keys.Count > 4 ? [Choice()] : []);
            fields["fixed"] = new JsonArray(random.Next(3) == 0 && keys.Count > 4 ? [Choice()] : []);
            fields["detail"] = random.Next(2) == 0 ? new JsonObject { ["value"] = Text(), ["text"] = Text() } : null;
            fields["extra"] = random.Next(2) == 0 && keys.Count > 4
                ? new JsonObject { ["key"] = keys.Dequeue(), ["type"] = "formExtra", ["fields"] = new JsonObject { ["note"] = Text(), ["code"] = Text() } } : null;
            return input;
        })];
    }
}
