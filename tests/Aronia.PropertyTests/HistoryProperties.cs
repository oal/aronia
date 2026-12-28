using System.Text.Json.Nodes;
using CsCheck;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.PropertyTests;

/// <summary>
/// An entry's history by what was saved together (docs/spec/03-content-model.md#history): a row stands for a state the entry had. After every
/// step of a random program the entry's state is noted, published and in each layer, and every row's versions must be one of them.
/// </summary>
public sealed class HistoryProperties
{
    /// <summary>What a step does: to a part (0 the shared fields, 1 en, 2 nb, 3 en and the shared fields), in the shared draft or a changeset.</summary>
    private sealed record Step(string What, int Part, bool Changeset, bool Back, int Minutes);

    private static readonly Gen<Step[]> Steps = Gen.Select(
        Gen.Frequency((10, Gen.Const("set")), (2, Gen.Const("save")), (2, Gen.Const("publish")), (1, Gen.Const("discard")), (1, Gen.Const("unpublish")), (1, Gen.Const("publishChangeset"))),
        Gen.Int[0, 3], Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))), Gen.Frequency((2, Gen.Const(false)), (1, Gen.Const(true))), Gen.OneOfConst(0, 1, 30),
        (what, part, changeset, back, minutes) => new Step(what, part, changeset, back, minutes)).Array[6, 24];

    [Fact]
    public async Task Every_row_is_a_state_the_entry_had()
    {
        await using var host = await ProgramRunner.StartHostAsync();
        var whole = 0;
        await Steps.SampleAsync(async steps => whole += await RunAsync(host, steps), seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: DraftsAndChangesetsProperties.Iterations * 2, threads: 1, print: steps => string.Join("\n", steps.Select((s, i) => $"{i}: {s}")));
        Assert.True(whole > 0, "No row named both parts.");
    }

    private sealed record State(string Layer, string Locale, string? Heading, string? Tagline);

    private static async Task<int> RunAsync(AroniaTestHost host, Step[] steps)
    {
        var seen = new HashSet<State>();
        var value = 0;
        var created = (await SendAsync(HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "note", ["locale"] = "en", ["target"] = "shared", ["fields"] = new JsonObject { ["heading"] = "Start", ["tagline"] = "First" },
        })).Json;
        var id = (string)created["entry"]!["id"]!;
        await SendAsync(HttpMethod.Post, $"entries/{id}/publish");
        var changesets = new List<string> { await NewChangesetAsync() };
        await NoteAsync();
        foreach (var step in steps)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(step.Minutes));
            var layer = step.Changeset ? changesets[^1] : null;
            var locale = step.Part == 2 ? "nb" : "en";
            JsonObject Body(JsonObject body)
            {
                body[layer is null ? "target" : "changeset"] = layer ?? "shared";
                return body;
            }
            // A step that has nothing to do is refused, which changes nothing.
            switch (step.What)
            {
                case "set":
                    var published = await PublishedAsync();
                    string? Next(string part, string field) => step.Back && published.GetValueOrDefault(part) is { } had ? (string?)had[field] : $"Value {++value}";
                    var set = new JsonObject();
                    if (step.Part is 0 or 3)
                    {
                        set["tagline"] = Next("", "tagline");
                    }
                    if (step.Part != 0)
                    {
                        set["heading"] = Next(locale, "heading");
                    }
                    await SendAsync(HttpMethod.Patch, $"entries/{id}", Body(new JsonObject { ["locale"] = locale, ["set"] = set }));
                    break;
                case "save":
                    await SendAsync(HttpMethod.Post, $"entries/{id}/checkpoints", Body(new JsonObject { ["locale"] = step.Part == 0 ? "" : locale }));
                    break;
                case "publish":
                    await SendAsync(HttpMethod.Post, $"entries/{id}/publish");
                    break;
                case "unpublish":
                    await SendAsync(HttpMethod.Post, $"entries/{id}/unpublish", step.Part is 0 or 3 ? null : new JsonObject { ["locales"] = new JsonArray(locale) });
                    break;
                case "discard":
                    await SendAsync(HttpMethod.Post, $"entries/{id}/discard", Body([]));
                    break;
                default:
                    if ((await SendAsync(HttpMethod.Post, $"changesets/{changesets[^1]}/publish")).Status == System.Net.HttpStatusCode.OK)
                    {
                        changesets.Add(await NewChangesetAsync());
                    }
                    break;
            }
            await NoteAsync();
        }

        var both = 0;
        foreach (var locale in new[] { "en", "nb" })
        {
            foreach (var row in (await SendAsync(HttpMethod.Get, $"entries/{id}/versions?locale={locale}&together=true&limit=100")).Json["items"]!.AsArray())
            {
                var layer = (string?)row!["kind"] == "published" ? "published" : (string?)row["changeset"] ?? "shared";
                var parts = new Dictionary<string, JsonNode?>();
                foreach (var part in row["whole"]!.AsArray())
                {
                    parts[(string?)part!["locale"] ?? ""] = JsonNode.Parse((await RowsAsync("SELECT id, CAST(data AS text) FROM versions WHERE id = $1", Guid.Parse((string)part["id"]!))).Single().Data);
                }
                var (text, shared) = (parts.GetValueOrDefault(locale), parts.GetValueOrDefault(""));
                if (text is not null && shared is not null)
                {
                    both++;
                    Assert.True((bool)row["wholeKnown"]!);
                    var state = new State(layer, locale, (string?)text["heading"], (string?)shared["tagline"]);
                    Assert.True(seen.Contains(state), $"The row {row.ToJsonString()} is {state}, which the entry never was.");
                }
                else if ((bool)row["wholeKnown"]!)
                {
                    // The other part is as the draft has it, or wasn't there yet.
                    var now = await LayerAsync(layer, locale);
                    var state = text is null ? now with { Tagline = (string?)shared!["tagline"] } : now with { Heading = (string?)text["heading"] };
                    var without = text is null ? state with { Heading = null } : state with { Tagline = null };
                    Assert.True(seen.Contains(state) || seen.Contains(without), $"The row {row.ToJsonString()} with the draft is {state}, which the entry never was.");
                }
            }
        }
        return both;

        async Task<(System.Net.HttpStatusCode Status, JsonNode Json)> SendAsync(HttpMethod method, string path, JsonObject? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
            using var response = await host.Authoring.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode < 500, $"{method} {path} answered {(int)response.StatusCode}: {text}");
            return (response.StatusCode, text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!);
        }

        async Task<string> NewChangesetAsync() => (string)(await SendAsync(HttpMethod.Post, "changesets", new JsonObject { ["title"] = $"Property run {Guid.NewGuid():N}" })).Json["id"]!;

        async Task<List<(string Key, string Data, string Changed)>> RowsAsync(string sql, params object?[] args)
        {
            await using var connection = await TestDb.OpenAsync(host.ConnectionString);
            await using var command = connection.Command(sql.Replace("FROM ", "FROM aronia.", StringComparison.Ordinal).Replace("JOIN ", "JOIN aronia.", StringComparison.Ordinal));
            foreach (var arg in args)
            {
                command.Bind(arg);
            }
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<(string, string, string)>();
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetValue(0).ToString()!, reader.GetString(1), reader.FieldCount > 2 ? reader.GetString(2) : ""));
            }
            return rows;
        }

        async Task<Dictionary<string, JsonNode>> PublishedAsync(string version = "p.published_version_id") =>
            (await RowsAsync($"SELECT p.locale, CAST(v.data AS text) FROM parts p JOIN versions v ON v.id = {version} WHERE p.entry_id = $1", Guid.Parse(id)))
                .ToDictionary(r => r.Key, r => JsonNode.Parse(r.Data)!);

        async Task<State> LayerAsync(string layer, string locale)
        {
            // A changeset's part that isn't published reads as it last was.
            var parts = layer == "published" ? await PublishedAsync() : await PublishedAsync("(SELECT x.id FROM versions x WHERE x.entry_id = p.entry_id AND x.locale = p.locale AND x.kind = 'published' ORDER BY x.number DESC LIMIT 1)");
            if (layer != "published")
            {
                var drafts = layer == "shared"
                    ? await RowsAsync("SELECT locale, CAST(data AS text), CAST(changed_fields AS text) FROM drafts WHERE entry_id = $1 AND changeset_id IS NULL", Guid.Parse(id))
                    : await RowsAsync("SELECT locale, CAST(data AS text), CAST(changed_fields AS text) FROM drafts WHERE entry_id = $1 AND changeset_id = $2", Guid.Parse(id), Guid.Parse(layer));
                foreach (var draft in drafts)
                {
                    // A draft reads as its changed fields over what is published.
                    var view = JsonNode.Parse(draft.Data)!.AsObject();
                    foreach (var field in parts.GetValueOrDefault(draft.Key)?.AsObject().Where(f => !draft.Changed.Contains(f.Key, StringComparison.Ordinal)).ToList() ?? [])
                    {
                        view[field.Key] = field.Value?.DeepClone();
                    }
                    parts[draft.Key] = view;
                }
            }
            return new State(layer, locale, (string?)parts.GetValueOrDefault(locale)?["heading"], (string?)parts.GetValueOrDefault("")?["tagline"]);
        }

        async Task NoteAsync()
        {
            foreach (var layer in new[] { "published", "shared", changesets[^1] })
            {
                seen.Add(await LayerAsync(layer, "en"));
                seen.Add(await LayerAsync(layer, "nb"));
            }
        }
    }
}
