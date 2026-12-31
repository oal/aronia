using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Testing;
using CsCheck;

namespace Aronia.PropertyTests;

internal enum FormStep
{
    Insert,
    Remove,
    Relabel,
    AddLanguage,
    Publish,
    MoveOut,
    MoveOutLanguage,
    Resolve,
}

/// <summary>A step on one form: <paramref name="Layer"/> 0 is the shared draft, 1 and 2 are changesets.</summary>
internal sealed record FormCommand(FormStep Step, int Layer, bool Norwegian, int Key, bool Theirs);

/// <summary>
/// A form with a matched list, published in English, edited in the shared draft and two changesets, given Norwegian in any of
/// them, published and moved out whole or by language in random order (docs/spec/03-content-model.md#changesets-planned-and-reviewable-changes). A step may be refused. After each one:
/// the shared draft has the same items in both languages unless a conflict on the list waits, so has the site after a
/// publish, and a move out loses no text the changeset had. Changeset publishes and moves in are kept out.
/// </summary>
public sealed class MatchedListMoveProperties(ITestOutputHelper output)
{
    private static readonly string[] Keys = ["a", "b", "c", "d"];

    private static readonly Gen<FormCommand> Command = Gen.Select(
        Gen.Frequency((2, Gen.Const(FormStep.Insert)), (4, Gen.Const(FormStep.Remove)), (2, Gen.Const(FormStep.Relabel)), (3, Gen.Const(FormStep.AddLanguage)), (1, Gen.Const(FormStep.Publish)),
            (3, Gen.Const(FormStep.MoveOut)), (1, Gen.Const(FormStep.MoveOutLanguage)), (3, Gen.Const(FormStep.Resolve))),
        Gen.Frequency((3, Gen.Const(0)), (4, Gen.Const(1)), (1, Gen.Const(2))), Gen.Bool, Gen.Frequency((3, Gen.Int[0, 1]), (1, Gen.Int[2, Keys.Length - 1])), Gen.Bool,
        (step, layer, norwegian, key, theirs) => new FormCommand(step, step switch
        {
            // A move out leaves a changeset, and only the shared draft's conflicts come from one.
            FormStep.MoveOut or FormStep.MoveOutLanguage => Math.Max(1, layer),
            FormStep.Resolve => 0,
            _ => layer,
        }, norwegian, key, theirs));

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

    [Fact]
    public async Task A_move_out_leaves_the_same_items_in_every_language_or_a_conflict()
    {
        await using var host = await MatchedListRunner.StartHostAsync(blocking: false);
        await Command.List[6, 18].SampleAsync(
            async program => await RunAsync(host, program),
            seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
            iter: Math.Max(1, MatchedListProperties.Iterations / 3),
            threads: 1,
            print: program => string.Join("\n", program.Select((c, i) => $"{i}: {c}")));
        output.WriteLine(string.Join(", ", _counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key} {c.Value}")));
        if (MatchedListProperties.Iterations >= 300)
        {
            Assert.All(new[] { "MoveOut ok", "MoveOutLanguage ok", "Publish ok", "Resolve ok", "new language in conflict" }, kind => Assert.True(_counts.GetValueOrDefault(kind) > 0, kind));
        }
    }

    private async Task RunAsync(AroniaTestHost host, IReadOnlyList<FormCommand> program)
    {
        var form = (string)(await SendAsync(host, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "a en"), Input("b", "b en")) },
        })).Json!["entry"]!["id"]!;
        await SendAsync(host, HttpMethod.Post, $"entries/{form}/publish", []);
        var changesets = new string?[3];
        for (var i = 1; i < changesets.Length; i++)
        {
            changesets[i] = (string)(await SendAsync(host, HttpMethod.Post, "changesets", new JsonObject { ["title"] = $"Changeset {i}" })).Json!["id"]!;
        }
        for (var i = 0; i < program.Count; i++)
        {
            var command = program[i];
            var changeset = changesets[command.Layer];
            // A language comes from entries.addLocale here, never from a patch that finds none.
            if (command is { Step: FormStep.Insert or FormStep.Relabel or FormStep.Remove, Norwegian: true } && await ReadAsync(host, form, "nb", changeset) is null)
            {
                continue;
            }
            var leaves = command.Step is FormStep.MoveOut or FormStep.MoveOutLanguage;
            var texts = leaves && changeset is not null ? await DraftedTextsAsync(host, form, changeset, command.Step == FormStep.MoveOutLanguage ? Locale(command) : null) : [];
            var isNew = leaves && await ReadAsync(host, form, "nb", null) is null;
            var (status, _, text) = await StepAsync(host, form, command, changeset, i);
            if ((int)status >= 500)
            {
                throw new PropertyFailure($"Step {i} ({command}) answered {(int)status}: {text}");
            }
            Count($"{command.Step} {((int)status < 300 ? "ok" : "refused")}");
            if ((int)status >= 300)
            {
                continue;
            }
            var (en, nb) = (await ReadAsync(host, form, "en", null), await ReadAsync(host, form, "nb", null));
            var waiting = Waits(en) || Waits(nb);
            if (isNew && Waits(nb))
            {
                Count("new language in conflict");
            }
            if (!waiting && en is not null && nb is not null && Items(en) != Items(nb))
            {
                throw new PropertyFailure($"Step {i} ({command}): the shared draft has the items {Items(en)} in English and {Items(nb)} in Norwegian, with no conflict.");
            }
            if (command.Step == FormStep.Publish)
            {
                var (liveEn, liveNb) = (await LiveAsync(host, form, "en"), await LiveAsync(host, form, "nb"));
                if (liveEn is not null && liveNb is not null && liveEn != liveNb)
                {
                    throw new PropertyFailure($"Step {i} ({command}): the site has the items {liveEn} in English and {liveNb} in Norwegian.");
                }
            }
            var now = (en?.ToJsonString() ?? "") + nb?.ToJsonString();
            if (texts.FirstOrDefault(t => !now.Contains($"\"{t}\"", StringComparison.Ordinal)) is { } lost)
            {
                throw new PropertyFailure($"Step {i} ({command}): '{lost}' was in the changeset, and is neither in the shared draft nor in a conflict there.");
            }
        }
    }

    private static string Locale(FormCommand command) => command.Norwegian ? "nb" : "en";

    private static Task<(HttpStatusCode Status, JsonNode? Json, string Text)> StepAsync(AroniaTestHost host, string form, FormCommand command, string? changeset, int step)
    {
        var (locale, key) = (Locale(command), Keys[command.Key]);
        JsonObject In(JsonObject body)
        {
            body[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
            return body;
        }
        JsonObject Op(JsonObject op) => In(new JsonObject { ["locale"] = locale, ["ops"] = new JsonArray(op) });
        return command.Step switch
        {
            FormStep.Insert => SendAsync(host, HttpMethod.Patch, $"entries/{form}", Op(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input(key, $"{key} {locale} {step}") })),
            FormStep.Remove => SendAsync(host, HttpMethod.Patch, $"entries/{form}", Op(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = key })),
            FormStep.Relabel => SendAsync(host, HttpMethod.Patch, $"entries/{form}", In(new JsonObject { ["locale"] = locale, ["set"] = new JsonObject { [$"inputs[k:{key}].label"] = $"{key} {locale} {step}" } })),
            FormStep.AddLanguage => SendAsync(host, HttpMethod.Post, $"entries/{form}/locales", In(new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["title"] = "Skjema" } })),
            FormStep.Publish => SendAsync(host, HttpMethod.Post, $"entries/{form}/publish", []),
            FormStep.MoveOut => SendAsync(host, HttpMethod.Post, $"changesets/{changeset ?? Guid.Empty.ToString()}/entries/{form}/remove", new JsonObject { ["move"] = true }),
            FormStep.MoveOutLanguage => SendAsync(host, HttpMethod.Post, $"changesets/{changeset ?? Guid.Empty.ToString()}/entries/{form}/remove", new JsonObject { ["move"] = true, ["parts"] = new JsonArray(locale) }),
            _ => SendAsync(host, HttpMethod.Post, $"entries/{form}/conflicts",
                new JsonObject { ["locale"] = locale, ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "inputs", ["take"] = command.Theirs ? "theirs" : "mine" }) }),
        };
    }

    private static JsonObject Input(string key, string label) => new()
    {
        ["key"] = key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = label, ["name"] = key },
    };

    private static string Items(JsonNode entry) => string.Join(",", (entry["fields"]?["inputs"] as JsonArray ?? []).Select(i => (string?)i!["key"]));

    private static bool Waits(JsonNode? entry) => (entry?["sys"]?["conflicts"] as JsonArray ?? []).Any(c => (string?)c!["field"] == "inputs");

    /// <summary>The texts of the languages the changeset has a draft of the list in.</summary>
    private static async Task<IReadOnlyList<string>> DraftedTextsAsync(AroniaTestHost host, string form, string changeset, string? only)
    {
        var drafts = (await SendAsync(host, HttpMethod.Get, $"entries/{form}/drafts", null)).Json!["items"]!.AsArray();
        var texts = new List<string>();
        foreach (var draft in drafts.Where(d => (string?)d!["changeset"]?["id"] == changeset && d["changedFields"]!.AsArray().Any(f => (string?)f == "inputs")))
        {
            if ((string?)draft!["locale"] is { } locale && (only is null || only == locale) && await ReadAsync(host, form, locale, changeset) is { } entry)
            {
                texts.AddRange((entry["fields"]?["inputs"] as JsonArray ?? []).Select(i => (string?)i!["fields"]?["label"]).OfType<string>().Where(t => t.Length > 0));
            }
        }
        return texts;
    }

    private static async Task<JsonNode?> ReadAsync(AroniaTestHost host, string form, string locale, string? changeset)
    {
        var (status, json, _) = await SendAsync(host, HttpMethod.Get, $"entries/{form}?locale={locale}{(changeset is null ? "" : $"&changeset={changeset}")}", null);
        return status == HttpStatusCode.OK && json!["sys"]!["locales"]!.AsArray().Any(l => (string?)l == locale) ? json : null;
    }

    private static async Task<string?> LiveAsync(AroniaTestHost host, string form, string locale)
    {
        using var response = await host.Query.GetAsync(new Uri($"entries/{form}?locale={locale}", UriKind.Relative));
        return response.IsSuccessStatusCode && JsonNode.Parse(await response.Content.ReadAsStringAsync()) is { } entry ? Items(entry) : null;
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(AroniaTestHost host, HttpMethod method, string path, JsonObject? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await host.Authoring.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    private void Count(string kind) => _counts[kind] = _counts.GetValueOrDefault(kind) + 1;
}
