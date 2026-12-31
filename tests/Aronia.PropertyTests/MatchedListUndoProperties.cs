using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Json;
using Aronia.Testing;
using CsCheck;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>
/// Random writes to a form's matched list and its languages, in the shared drafts and in a changeset, each followed by
/// the undo the result gives and sometimes by a second writer: afterwards every language is as it was, with the second
/// writer's text kept. Covers removed, moved and replaced items, inserted items, text edits, invariant values and
/// plain objects. Fails when a write that changed something offers no undo.
/// </summary>
public sealed class MatchedListUndoProperties(ITestOutputHelper output)
{
    private static readonly string[] Locales = ["en", "nb", "de"];
    private const string SecondWriter = "kari@example.com";

    private sealed record Step(int Kind, int Locale, int Pick, int Value, int Layer);

    private static readonly Gen<Step> StepGen = Gen.Select(
        Gen.Int[0, 7], Gen.Int[0, Locales.Length - 1], Gen.Int[0, 5], Gen.Int[0, 3], Gen.Int[0, 1],
        (kind, locale, pick, value, layer) => new Step(kind, locale, pick, value, layer));

    private static long Iterations => Math.Max(1, MatchedListProperties.Iterations / 6);

    private static JsonObject Input(string key, string? label, string? name = null, JsonObject? detail = null, JsonArray? choices = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name ?? "inv-" + key,
            ["options"] = new JsonArray(),
            ["choices"] = choices ?? new JsonArray(),
            ["detail"] = detail,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
            ["secret"] = null,
            ["legacy"] = null,
        },
    };

    private static JsonObject Detail(string text) => new() { ["value"] = "v", ["text"] = text };
    private static JsonObject Choice(string key, string text) => new() { ["key"] = key, ["fields"] = new JsonObject { ["value"] = "one", ["text"] = text } };

    private static JsonObject Note(string key, string? text) => new()
    {
        ["key"] = key,
        ["type"] = "formNote",
        ["fields"] = new JsonObject { ["text"] = text, ["code"] = "inv-" + key },
    };

    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(HttpClient client, HttpMethod method, string url, JsonNode? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : StoredJson.Parse(text), text);
    }

    private static string Place(string? changeset) => changeset is null ? "shared" : $"changeset '{changeset}'";

    private static async Task<Dictionary<string, JsonNode?>> ReadAllAsync(AroniaTestHost host, string id, string? changeset)
    {
        var all = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var locale in Locales)
        {
            var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get,
                $"entries/{id}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}"));
            if (status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Reading '{locale}' in {Place(changeset)} answered {(int)status}: {text}");
            }
            all[locale] = json?["fields"]?.DeepClone();
        }
        return all;
    }

    private static void AssertSame(Dictionary<string, JsonNode?> expected, Dictionary<string, JsonNode?> actual, string what)
    {
        foreach (var locale in Locales)
        {
            if (!StoredJson.Same(expected[locale], actual[locale]))
            {
                throw new PropertyFailure($"{what}: '{locale}' is {actual[locale]?.ToJsonString() ?? "null"}, and was {expected[locale]?.ToJsonString() ?? "null"}");
            }
        }
    }

    private static async Task<HashSet<string>> DraftedAsync(AroniaTestHost host, string id, string changeset)
    {
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}/drafts");
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading the drafts answered {(int)status}: {text}");
        }
        var drafted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in (json?["items"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)item["changeset"]?["id"] == changeset && item["locale"] is JsonValue locale && locale.TryGetValue<string>(out var code))
            {
                drafted.Add(code);
            }
        }
        return drafted;
    }

    private static async Task<long> LayerRevisionAsync(AroniaTestHost host, string id, string locale, string? changeset)
    {
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get,
            $"entries/{id}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}"));
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading '{locale}' for its revision answered {(int)status}: {text}");
        }
        return (long)json!["sys"]!["revision"]!;
    }

    private static Dictionary<string, JsonNode?> CloneAll(Dictionary<string, JsonNode?> fields) =>
        fields.ToDictionary(p => p.Key, p => p.Value?.DeepClone(), StringComparer.Ordinal);

    private static JsonArray Items(JsonNode? fields) => fields?["inputs"] as JsonArray ?? [];
    private static JsonObject? Item(JsonNode? fields, string key) =>
        Items(fields).OfType<JsonObject>().FirstOrDefault(i => (string?)i["key"] == key);
    private static string? TypeOf(JsonObject item) => (string?)item["type"];
    private static string TextField(JsonObject item) => TypeOf(item) == "formInput" ? "label" : "text";

    [Fact]
    public async Task A_write_and_its_undo_leave_every_language_as_it_was()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        await StepGen.Array[3, 10].SampleAsync(
            async steps => await RunAsync(host, steps),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Iterations,
            threads: 1,
            print: steps => string.Join("\n", steps.Select((s, i) => $"{i}: {s}")));
        output.WriteLine($"Undo checked on {Iterations} programs.");
    }

    private static async Task RunAsync(AroniaTestHost host, IReadOnlyList<Step> steps)
    {
        var detail = (string locale) => Detail($"Detail {locale}");
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(
                    Input("a", "A en", "inv-a", detail("en"), new JsonArray(Choice("c1", "Choice en"))),
                    Input("b", "B en", "inv-b")),
            },
        });
        if (created.Status != HttpStatusCode.Created)
        {
            throw new PropertyFailure($"Creating the form answered {(int)created.Status}: {created.Text}");
        }
        var id = (string)created.Json!["entry"]!["id"]!;
        foreach (var (locale, title) in new[] { ("nb", "Skjema"), ("de", "Formular") })
        {
            var added = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
            {
                ["locale"] = locale, ["from"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject
                {
                    ["title"] = title,
                    ["inputs"] = new JsonArray(
                        Input("a", $"A {locale}", "inv-a", detail(locale), new JsonArray(Choice("c1", $"Choice {locale}"))),
                        Input("b", $"B {locale}", "inv-b")),
                },
            });
            if (added.Status != HttpStatusCode.Created)
            {
                throw new PropertyFailure($"Adding '{locale}' answered {(int)added.Status}: {added.Text}");
            }
        }
        var published = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/publish");
        if (published.Status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Publishing answered {(int)published.Status}: {published.Text}");
        }
        var made = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Undo" });
        if (made.Status != HttpStatusCode.Created)
        {
            throw new PropertyFailure($"Creating a changeset answered {(int)made.Status}: {made.Text}");
        }
        var changeset = (string)made.Json!["id"]!;
        using var secondClient = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(SecondWriter, "Kari", ["content:read", "content:write"], TestContext.Current.CancellationToken));

        var addedCount = 0;
        var choiceCount = 1;
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            var locale = Locales[step.Locale];
            var layer = step.Layer == 0 ? null : changeset;
            var before = await ReadAllAsync(host, id, layer);
            var beforeDrafted = layer is null ? [] : await DraftedAsync(host, id, layer);
            var items = Items(before[locale]).OfType<JsonObject>().ToList();
            var key = items.Count == 0 ? null : (string)items[step.Pick % items.Count]["key"]!;
            var picked = key is null ? null : items.First(i => (string?)i["key"] == key);
            var other = items.FirstOrDefault(i => (string?)i["key"] != key) is { } otherItem ? (string)otherItem["key"]! : null;
            var body = new JsonObject { ["locale"] = locale };
            if (layer is null)
            {
                body["target"] = "shared";
            }
            else
            {
                body["changeset"] = layer;
            }
            switch (step.Kind)
            {
                case 0 when picked is not null:
                    body["set"] = new JsonObject
                    {
                        [$"inputs[k:{key}].{TextField(picked)}"] = $"Text {step.Value} {locale}",
                    };
                    break;
                case 1:
                    var newKey = $"n{++addedCount}";
                    body["ops"] = new JsonArray(new JsonObject
                    {
                        ["op"] = "insert", ["path"] = "inputs",
                        ["value"] = Input(newKey, $"New {step.Value} {locale}", detail: step.Value % 2 == 0 ? Detail($"New detail {locale}") : null),
                    });
                    break;
                case 2 when key is not null && items.Count > 1:
                    body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = key });
                    break;
                case 3 when key is not null && other is not null:
                    body["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = key, ["before"] = other });
                    break;
                case 4 when picked is not null:
                    body["set"] = new JsonObject
                    {
                        [$"inputs[k:{key}]"] = picked["type"]?.GetValue<string>() == "formInput"
                            ? Note(key!, $"Note {step.Value} {locale}")
                            : Input(key!, $"Text {step.Value} {locale}"),
                    };
                    break;
                case 5 when picked is not null && TypeOf(picked) == "formInput":
                    body["set"] = new JsonObject { [$"inputs[k:{key}].name"] = $"inv-{step.Value}" };
                    break;
                case 6 when picked is not null && TypeOf(picked) == "formInput":
                    body["set"] = new JsonObject
                    {
                        [$"inputs[k:{key}].detail"] = picked["fields"]?["detail"] is JsonObject ? null : Detail($"Plain {step.Value} {locale}"),
                    };
                    break;
                case 7 when picked is not null && TypeOf(picked) == "formInput":
                    body["set"] = new JsonObject
                    {
                        [$"inputs[k:{key}].choices"] = (picked["fields"]?["choices"] as JsonArray)?.Count > 0
                            ? new JsonArray()
                            : new JsonArray(Choice($"c{++choiceCount}", $"Choice {step.Value} {locale}")),
                    };
                    break;
                default:
                    continue;
            }
            var sent = await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{id}", body);
            if (sent.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Step {index} ({step}) in {Place(layer)} answered {(int)sent.Status}: {sent.Text}");
            }
            if ((bool?)sent.Json?["unchanged"] == true)
            {
                continue;
            }
            var after = await ReadAllAsync(host, id, layer);
            var undo = sent.Json?["undo"]?["input"]?.DeepClone().AsObject()
                ?? throw new PropertyFailure($"Step {index} ({step}) in {Place(layer)} changed something and offered no undo: {sent.Text}");
            if (undo["otherLocales"] is not null)
            {
                throw new PropertyFailure($"The undo of step {index} ({step}) carries otherLocales: {undo.ToJsonString()}");
            }

            // Take a language the write pulled into the changeset out again, and leave it out of restoreTexts: the undo
            // must leave it out too (issue 826 review, item 1).
            string? takenOut = null;
            if (layer is not null)
            {
                var afterDrafted = await DraftedAsync(host, id, layer);
                var newly = afterDrafted.Where(l => l != locale && !beforeDrafted.Contains(l)).Order(StringComparer.Ordinal).ToList();
                if (newly.Count > 0 && step.Value % 2 == 0)
                {
                    takenOut = newly[step.Pick % newly.Count];
                    var tookOut = await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{layer}/entries/{id}/remove",
                        new JsonObject { ["parts"] = new JsonArray(takenOut) });
                    if (tookOut.Status != HttpStatusCode.OK)
                    {
                        throw new PropertyFailure($"Taking '{takenOut}' out of the changeset in step {index} ({step}) answered {(int)tookOut.Status}: {tookOut.Text}");
                    }
                    if (undo["restoreTexts"] is JsonObject restoreTexts)
                    {
                        restoreTexts.Remove(takenOut);
                    }
                    undo["baseRevision"] = await LayerRevisionAsync(host, id, locale, layer);
                }
            }

            // Sometimes a second writer edits an item that exists before and after, in another language.
            string? secondLocale = null, secondKey = null, secondText = null;
            var expected = CloneAll(before);
            if (step.Value == 1)
            {
                foreach (var candidate in Locales.Where(l => l != locale && l != takenOut))
                {
                    var beforeItems = Items(before[candidate]).OfType<JsonObject>().ToList();
                    var afterItems = Items(after[candidate]).OfType<JsonObject>().ToList();
                    var stable = beforeItems.FirstOrDefault(b => (string?)b["key"] is { } k &&
                        afterItems.Any(a => (string?)a["key"] == k && TypeOf(a) == TypeOf(b)));
                    if (stable is null)
                    {
                        continue;
                    }
                    secondLocale = candidate;
                    secondKey = (string)stable["key"]!;
                    secondText = $"Second {step.Value} {candidate}";
                    var secondBody = new JsonObject { ["locale"] = candidate };
                    if (layer is null)
                    {
                        secondBody["target"] = "shared";
                    }
                    else
                    {
                        secondBody["changeset"] = layer;
                    }
                    secondBody["set"] = new JsonObject { [$"inputs[k:{secondKey}].{TextField(stable)}"] = secondText };
                    var secondSent = await SendAsync(secondClient, HttpMethod.Patch, $"entries/{id}", secondBody);
                    if (secondSent.Status != HttpStatusCode.OK)
                    {
                        throw new PropertyFailure($"The second writer's step {index} ({step}) in {Place(layer)} answered {(int)secondSent.Status}: {secondSent.Text}");
                    }
                    expected = CloneAll(before);
                    expected[candidate]!["inputs"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["key"] == secondKey)["fields"]![TextField(stable)] = secondText;
                    break;
                }
            }
            undo.Remove("entry");
            var undone = await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{id}", undo);
            if (undone.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Undoing step {index} ({step}) in {Place(layer)} answered {(int)undone.Status}: {undone.Text}");
            }
            AssertSame(expected, await ReadAllAsync(host, id, layer), $"Undo of step {index} ({step}) in {Place(layer)}");
            if (takenOut is not null)
            {
                // The language taken out of the changeset stays out; the next step starts from the restored state.
                continue;
            }
            var redo = undone.Json?["undo"]?["input"]?.DeepClone().AsObject()
                ?? throw new PropertyFailure($"The undo of step {index} ({step}) in {Place(layer)} offered no undo of its own: {undone.Text}");
            redo.Remove("entry");
            var redone = await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{id}", redo);
            if (redone.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Undoing the undo of step {index} ({step}) in {Place(layer)} answered {(int)redone.Status}: {redone.Text}");
            }
            if (secondLocale is null)
            {
                AssertSame(after, await ReadAllAsync(host, id, layer), $"Undo of the undo of step {index} ({step}) in {Place(layer)}");
            }
        }
    }
}
