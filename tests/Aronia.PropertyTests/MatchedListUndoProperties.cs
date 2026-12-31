using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Testing;
using CsCheck;

namespace Aronia.PropertyTests;

/// <summary>
/// Random writes to a form's matched list and its languages, each followed by the undo the result gives: afterwards
/// every language is as it was, and undoing that undo gives the written state again. Covers removed, moved and
/// replaced items, inserted items, text edits and invariant values.
/// </summary>
public sealed class MatchedListUndoProperties(ITestOutputHelper output)
{
    private static readonly string[] Locales = ["en", "nb", "de"];

    private sealed record Step(int Kind, int Locale, int Pick, int Value);

    private static readonly Gen<Step> StepGen = Gen.Select(
        Gen.Int[0, 5], Gen.Int[0, Locales.Length - 1], Gen.Int[0, 5], Gen.Int[0, 3],
        (kind, locale, pick, value) => new Step(kind, locale, pick, value));

    private static long Iterations => Math.Max(1, MatchedListProperties.Iterations / 6);

    private static JsonObject Input(string key, string? label, string? name = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name ?? "inv-" + key,
            ["options"] = new JsonArray(),
            ["choices"] = new JsonArray(),
            ["detail"] = null,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
            ["secret"] = null,
            ["legacy"] = null,
        },
    };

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

    private static async Task<Dictionary<string, JsonNode?>> ReadAllAsync(AroniaTestHost host, string id)
    {
        var all = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var locale in Locales)
        {
            var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}?locale={locale}");
            if (status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Reading '{locale}' answered {(int)status}: {text}");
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
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en", "inv-a"), Input("b", "B en", "inv-b")),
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
                        Input("a", locale == "nb" ? "A nb" : "A de", "inv-a"),
                        Input("b", locale == "nb" ? "B nb" : "B de", "inv-b")),
                },
            });
            if (added.Status != HttpStatusCode.Created)
            {
                throw new PropertyFailure($"Adding '{locale}' answered {(int)added.Status}: {added.Text}");
            }
        }

        var addedCount = 0;
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            var locale = Locales[step.Locale];
            var before = await ReadAllAsync(host, id);
            var keys = ((JsonArray?)before[locale]?["inputs"] ?? []).OfType<JsonObject>().Select(i => (string)i["key"]!).ToList();
            var body = new JsonObject { ["locale"] = locale, ["target"] = "shared" };
            var key = keys.Count == 0 ? null : keys[step.Pick % keys.Count];
            var other = keys.FirstOrDefault(k => k != key);
            var keyType = key is null
                ? null
                : before[locale]!["inputs"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["key"] == key)["type"]?.GetValue<string>();
            switch (step.Kind)
            {
                case 0 when key is not null:
                    body["set"] = new JsonObject
                    {
                        [$"inputs[k:{key}].{(keyType == "formInput" ? "label" : "text")}"] = $"Text {step.Value} {locale}",
                    };
                    break;
                case 1:
                    var newKey = $"n{++addedCount}";
                    body["ops"] = new JsonArray(new JsonObject
                    {
                        ["op"] = "insert", ["path"] = "inputs",
                        ["value"] = Input(newKey, $"New {step.Value} {locale}"),
                    });
                    break;
                case 2 when key is not null && keys.Count > 1:
                    body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = key });
                    break;
                case 3 when key is not null && other is not null:
                    body["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = key, ["before"] = other });
                    break;
                case 4 when key is not null:
                    body["set"] = new JsonObject
                    {
                        [$"inputs[k:{key}]"] = keyType == "formInput"
                            ? Note(key, $"Note {step.Value} {locale}")
                            : Input(key, $"Text {step.Value} {locale}"),
                    };
                    break;
                case 5 when key is not null && keyType == "formInput":
                    body["set"] = new JsonObject { [$"inputs[k:{key}].name"] = $"inv-{step.Value}" };
                    break;
                default:
                    continue;
            }
            if (body["set"] is null && body["ops"] is null)
            {
                continue;
            }
            var sent = await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{id}", body);
            if (sent.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Step {index} ({step}) answered {(int)sent.Status}: {sent.Text}");
            }
            if ((bool?)sent.Json?["unchanged"] == true)
            {
                continue;
            }
            var after = await ReadAllAsync(host, id);
            var undo = sent.Json?["undo"]?["input"]?.DeepClone().AsObject();
            if (undo is null)
            {
                continue;
            }
            undo.Remove("entry");
            var undone = await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{id}", undo);
            if (undone.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Undoing step {index} ({step}) answered {(int)undone.Status}: {undone.Text}");
            }
            AssertSame(before, await ReadAllAsync(host, id), $"Undo of step {index} ({step})");
            var redo = undone.Json?["undo"]?["input"]?.DeepClone().AsObject();
            if (redo is null)
            {
                throw new PropertyFailure($"The undo of step {index} ({step}) offered no undo of its own: {undone.Text}");
            }
            redo.Remove("entry");
            var redone = await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{id}", redo);
            if (redone.Status != HttpStatusCode.OK)
            {
                throw new PropertyFailure($"Undoing the undo of step {index} ({step}) answered {(int)redone.Status}: {redone.Text}");
            }
            AssertSame(after, await ReadAllAsync(host, id), $"Undo of the undo of step {index} ({step})");
        }
    }
}
