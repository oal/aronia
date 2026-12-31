using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>Runs generated programs of components.extract and components.inline on a matched list and compares each
/// step with <see cref="MatchedListComponentModel"/>: refusals, otherLocales, each language's texts and shared
/// reference (or embedded copy), and the item keys and order of both languages in both layers.</summary>
internal sealed class MatchedListComponentRunner(AroniaTestHost host)
{
    private const string OtherWriter = "kari@example.com";
    private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, long>> _revisions = [];
    private HttpClient? _other;
    private string? _entry;
    private string _changeset = "";
    private int _step;

    public IReadOnlyDictionary<string, int> Reasons => _reasons;

    public static Task<AroniaTestHost> StartHostAsync() => MatchedListRunner.StartHostAsync(blocking: false);

    public async Task RunAsync(IReadOnlyList<ComponentCommand> program, ComponentSetup setup = ComponentSetup.AllPublished)
    {
        var model = new MatchedListComponentModel(setup);
        await SetupAsync(setup);
        _revisions.Clear();
        _revisions.Add(await CheckViewsAsync(model, "setup"));
        _step = 0;
        for (var index = 0; index < program.Count; index++)
        {
            var command = program[index];
            _step = index;
            try
            {
                var outcome = model.Execute(command, index);
                await SendAsync(command, outcome);
                var key = outcome.Reason ?? "ok";
                _reasons[key] = _reasons.GetValueOrDefault(key) + 1;
                _revisions.Add(await CheckViewsAsync(model, $"step {index} ({command})"));
            }
            catch (Exception ex) when (ex is not PropertyFailure)
            {
                throw new PropertyFailure($"Step {index} ({command}) failed: {ex.Message}", ex);
            }
        }
    }

    private static string Locale(int locale) => MatchedListComponentModel.Locales[locale];

    private static JsonObject InputJson(OpItem item, string? headline = null)
    {
        var fields = new JsonObject
        {
            ["label"] = item.Label,
            ["name"] = item.Name,
            ["shared"] = headline is null ? null : new JsonObject
            {
                ["key"] = "s1",
                ["type"] = "hero",
                ["fields"] = new JsonObject { ["headline"] = headline, ["callToAction"] = null },
            },
        };
        if (item.Extra is { } extra)
        {
            fields["extra"] = MatchedListOperationModel.ExtraJson(extra);
        }
        return new JsonObject { ["key"] = item.Key, ["type"] = "formInput", ["fields"] = fields };
    }

    private JsonObject Layer(bool changeset, int locale)
    {
        var body = new JsonObject { ["locale"] = Locale(locale) };
        if (changeset)
        {
            body["changeset"] = _changeset;
        }
        else
        {
            body["target"] = "shared";
        }
        return body;
    }

    private async Task SendAsync(ComponentCommand command, ComponentOutcome outcome)
    {
        var client = command.Actor == 0 ? host.Authoring : await OtherAsync();
        HttpMethod method;
        string path;
        var body = Layer(command.Changeset, command.Locale);
        switch (command)
        {
            case ComponentWrite write:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                if (write.BaseAgo > 0)
                {
                    var baseStep = Math.Max(0, _step - write.BaseAgo);
                    body["baseRevision"] = _revisions[baseStep][(write.Changeset ? "changeset:" : "shared:") + Locale(write.Locale)];
                }
                switch (write.Write)
                {
                    case OpWriteKind.Label:
                        body["set"] = new JsonObject { [$"inputs[k:{write.Key}].label"] = write.Value };
                        break;
                    case OpWriteKind.Name:
                        body["set"] = new JsonObject { [$"inputs[k:{write.Key}].name"] = write.Value };
                        break;
                    case OpWriteKind.Insert:
                        body["ops"] = new JsonArray(new JsonObject
                        {
                            ["op"] = "insert",
                            ["path"] = "inputs",
                            ["value"] = InputJson(new OpItem(write.Key!, write.Value, write.Before)),
                        });
                        break;
                    case OpWriteKind.Remove:
                        body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = write.Key });
                        break;
                    default:
                        var move = new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = write.Key };
                        if (write.Before is not null)
                        {
                            move["before"] = write.Before;
                        }
                        body["ops"] = new JsonArray(move);
                        break;
                }
                break;
            case ComponentSetExtra setExtra:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                if (setExtra.BaseAgo > 0)
                {
                    var baseStep = Math.Max(0, _step - setExtra.BaseAgo);
                    body["baseRevision"] = _revisions[baseStep][(setExtra.Changeset ? "changeset:" : "shared:") + Locale(setExtra.Locale)];
                }
                body["set"] = new JsonObject
                {
                    [$"inputs[k:{setExtra.ItemKey}].extra"] = setExtra.ExtraKey is null
                        ? null
                        : MatchedListOperationModel.ExtraJson(new OpExtra(setExtra.ExtraKey, setExtra.Note, setExtra.Code)),
                };
                break;
            case ComponentMoveExtra moveExtra:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                if (moveExtra.BaseAgo > 0)
                {
                    var baseStep = Math.Max(0, _step - moveExtra.BaseAgo);
                    body["baseRevision"] = _revisions[baseStep][(moveExtra.Changeset ? "changeset:" : "shared:") + Locale(moveExtra.Locale)];
                }
                body["set"] = new JsonObject
                {
                    [$"inputs[k:{moveExtra.FromKey}].extra"] = null,
                    [$"inputs[k:{moveExtra.ToKey}].extra"] = MatchedListOperationModel.ExtraJson(
                        new OpExtra(moveExtra.ExtraKey, moveExtra.Note, moveExtra.Code)),
                };
                break;
            case ComponentToggle toggle:
                path = $"entries/{_entry}/components/s1/{(toggle.Extract ? "extract" : "inline")}";
                method = HttpMethod.Post;
                break;
            case ComponentOtherUnpublish otherUnpublish:
                await UnpublishInOtherChangesetAsync(Locale(otherUnpublish.Locale)).ConfigureAwait(false);
                return;
            case ComponentUnpublish unpublish:
                path = $"entries/{_entry}/unpublish";
                method = HttpMethod.Post;
                body = new JsonObject { ["target"] = "shared", ["locales"] = new JsonArray(Locale(unpublish.Locale)) };
                break;
            case ComponentPublish:
                path = $"changesets/{_changeset}/publish";
                method = HttpMethod.Post;
                body = new JsonObject();
                break;
            default:
                throw new InvalidOperationException();
        }
        var (status, json, text) = await SendAsync(client, method, path, body);
        if (outcome.Reason is not null)
        {
            var (expectedStatus, expectedReason) = Expected(outcome.Reason);
            if (status != expectedStatus || (string?)json?["reason"] != expectedReason)
            {
                throw new PropertyFailure($"Step {_step} ({command}): answered {(int)status} {(string?)json?["reason"]}; the model says {outcome.Reason}: {text}");
            }
            return;
        }
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Step {_step} ({command}): answered {(int)status}; the model says it succeeds: {text}");
        }
        if (command is ComponentWrite or ComponentSetExtra or ComponentMoveExtra)
        {
            if ((bool?)json?["unchanged"] != outcome.Unchanged)
            {
                throw new PropertyFailure($"Step {_step} ({command}): answered unchanged {(bool?)json?["unchanged"]}; the model says {outcome.Unchanged}: {text}");
            }
            var actual = json?["otherLocales"]?.AsArray().Select(o => (string)o!["locale"]!).ToList() ?? [];
            if (!actual.SequenceEqual(outcome.OtherLocales, StringComparer.Ordinal))
            {
                throw new PropertyFailure($"Step {_step} ({command}): otherLocales [{string.Join(", ", actual)}]; the model says [{string.Join(", ", outcome.OtherLocales)}]: {text}");
            }
        }
        else if (command is ComponentToggle)
        {
            var result = json?["entry"];
            var actual = result?["otherLocales"]?.AsArray().Select(o => (string)o!["locale"]!).ToList() ?? [];
            if (!actual.SequenceEqual(outcome.OtherLocales, StringComparer.Ordinal))
            {
                throw new PropertyFailure($"Step {_step} ({command}): otherLocales [{string.Join(", ", actual)}]; the model says [{string.Join(", ", outcome.OtherLocales)}]: {text}");
            }
        }
        if (command is ComponentPublish)
        {
            var next = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Components" }, HttpStatusCode.Created);
            _changeset = (string)next.Json!["id"]!;
        }
    }

    private async Task UnpublishInOtherChangesetAsync(string locale)
    {
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Other changeset" }, HttpStatusCode.Created);
        var changeset = (string)created.Json!["id"]!;
        await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{_entry}/unpublish", new JsonObject
        {
            ["changeset"] = changeset, ["locales"] = new JsonArray(locale),
        }, HttpStatusCode.OK);
    }

    private static (HttpStatusCode Status, string Reason) Expected(string reason) => reason switch
    {
        "badPath" => (HttpStatusCode.BadRequest, "badPath"),
        "badInput" => (HttpStatusCode.BadRequest, "badInput"),
        "component" => (HttpStatusCode.NotFound, "component"),
        "notSupported" => (HttpStatusCode.BadRequest, "notSupported"),
        "fieldInvalid" => (HttpStatusCode.UnprocessableEntity, "fieldInvalid"),
        "fieldConflict" => (HttpStatusCode.Conflict, "fieldConflict"),
        _ => throw new InvalidOperationException(reason),
    };

    private async Task SetupAsync(ComponentSetup setup)
    {
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(InputJson(new OpItem("a", "A en", "inv-a"), "Hero en")),
            },
        }, HttpStatusCode.Created);
        _entry = (string)created.Json!["entry"]!["id"]!;
        foreach (var (locale, title) in new[] { ("nb", "Skjema"), ("de", "Formular") })
        {
            await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{_entry}/locales", new JsonObject
            {
                ["locale"] = locale,
                ["from"] = "en",
                ["target"] = "shared",
                ["fields"] = new JsonObject
                {
                    ["title"] = title,
                    ["inputs"] = new JsonArray(InputJson(new OpItem("a", $"A {locale}", "inv-a"), $"Hero {locale}")),
                },
            }, HttpStatusCode.Created);
        }
        var publishBody = setup == ComponentSetup.NbNeverPublished
            ? new JsonObject { ["locales"] = new JsonArray("en", "de") }
            : null;
        await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{_entry}/publish", publishBody, HttpStatusCode.OK);
        var changeset = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Components" }, HttpStatusCode.Created);
        _changeset = (string)changeset.Json!["id"]!;
    }

    private async Task<Dictionary<string, long>> CheckViewsAsync(MatchedListComponentModel model, string where)
    {
        await using (var db = await TestDb.OpenAsync(host))
        {
            for (var locale = 0; locale < MatchedListComponentModel.Locales.Length; locale++)
            {
                var live = await db.NumberAsync("SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = $2",
                    Guid.Parse(_entry!), Locale(locale)) > 0;
                if (live != model.Live(locale))
                {
                    throw new PropertyFailure($"{where}: {Locale(locale)} live is {live}; the model says {model.Live(locale)}.");
                }
            }
        }
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var changeset in new[] { false, true })
        {
            var keys = new List<(int Locale, List<string?> Keys)>();
            string? sharedId = null;
            var sharedLocales = new List<int>();
            for (var locale = 0; locale < MatchedListComponentModel.Locales.Length; locale++)
            {
                var url = $"entries/{_entry}?locale={Locale(locale)}" + (changeset ? $"&changeset={_changeset}" : "");
                var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
                if (status != HttpStatusCode.OK)
                {
                    throw new PropertyFailure($"{where}: reading {url} answered {(int)status}: {text}");
                }
                var entry = json!;
                _ = text;
                if (changeset && !model.Live(locale) && !model.HasDraft(true, locale))
                {
                    continue;
                }
                var expected = model.View(changeset, locale);
                CheckItems(entry, expected, $"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}");
                keys.Add((locale, [.. entry["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])]));
                revisions[(changeset ? "changeset:" : "shared:") + Locale(locale)] = (long)entry["sys"]!["revision"]!;

                var itemA = entry["fields"]!["inputs"]!.AsArray().OfType<JsonObject>().FirstOrDefault(i => (string?)i["key"] == "a");
                if (itemA is null)
                {
                    continue;
                }
                var component = itemA["fields"]!["shared"]!.AsObject();
                if (model.IsShared(changeset, locale))
                {
                    var reference = component["sys"]?["ref"] ?? component["ref"];
                    if (reference is not JsonValue value || !Guid.TryParse(value.ToString(), out var id))
                    {
                        throw new PropertyFailure($"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}: item a's shared component is not a reference: {itemA.ToJsonString()}");
                    }
                    if (sharedId is null)
                    {
                        sharedId = id.ToString();
                    }
                    else if (sharedId != id.ToString())
                    {
                        throw new PropertyFailure($"{where}: the languages refer to different shared components ({sharedId} and {id}).");
                    }
                    sharedLocales.Add(locale);
                }
                else
                {
                    if (component["sys"]?["ref"] is JsonValue || component["ref"] is JsonValue)
                    {
                        throw new PropertyFailure($"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}: item a's component is still shared.");
                    }
                    var headline = (string?)component["fields"]?["headline"];
                    if (headline != model.EmbeddedHeadline(changeset, locale))
                    {
                        throw new PropertyFailure($"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}: embedded headline is '{headline}'; the model says '{model.EmbeddedHeadline(changeset, locale)}'.");
                    }
                }
            }
            if (keys.Count > 1 && !keys[0].Keys.SequenceEqual(keys[1].Keys))
            {
                throw new PropertyFailure($"{where}: {(changeset ? "changeset" : "shared")} languages differ in item keys: {string.Join(", ", keys.Select(k => $"{Locale(k.Locale)} [{string.Join(", ", k.Keys)}]"))}.");
            }
            if (sharedId is not null)
            {
                foreach (var locale in sharedLocales)
                {
                    var url = $"entries/{sharedId}?locale={Locale(locale)}" + (changeset ? $"&changeset={_changeset}" : "");
                    var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
                    if (status != HttpStatusCode.OK)
                    {
                        throw new PropertyFailure($"{where}: reading shared component {url} answered {(int)status}: {text}");
                    }
                    var headline = (string?)json!["fields"]!["headline"];
                    if (headline != model.SharedHeadline(changeset, locale))
                    {
                        throw new PropertyFailure($"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}: shared component headline is '{headline}'; the model says '{model.SharedHeadline(changeset, locale)}'.");
                    }
                }
            }
        }
        return revisions;
    }

    private static void CheckItems(JsonNode entry, OpView expected, string where)
    {
        var actual = entry["fields"]!["inputs"]!.AsArray();
        if (actual.Count != expected.Items.Count)
        {
            throw new PropertyFailure($"{where}: {actual.Count} items; the model says {expected.Items.Count}.\nactual: {entry["fields"]!["inputs"]!.ToJsonString()}");
        }
        for (var i = 0; i < actual.Count; i++)
        {
            var item = actual[i]!;
            var fields = item["fields"]!;
            var want = expected.Items[i];
            var actualExtra = fields["extra"] as JsonObject;
            var extraOk = want.Extra is { } extra
                ? actualExtra is not null && (string?)actualExtra["key"] == extra.Key &&
                    (string?)actualExtra["fields"]?["note"] == extra.Note && (string?)actualExtra["fields"]?["code"] == extra.Code
                : actualExtra is null;
            if ((string?)item["key"] != want.Key || (string?)fields["label"] != want.Label || (string?)fields["name"] != want.Name || !extraOk)
            {
                throw new PropertyFailure($"{where}: item {i} differs from the model.\nactual: {entry["fields"]!["inputs"]!.ToJsonString()}");
            }
        }
    }

    private async Task<HttpClient> OtherAsync() =>
        _other ??= host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(OtherWriter, "Kari", ["content:read", "content:write"], CancellationToken.None));

    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(HttpClient client, HttpMethod method, string path, JsonNode? body, HttpStatusCode expected)
    {
        var result = await SendAsync(client, method, path, body);
        if (result.Status != expected)
        {
            throw new PropertyFailure($"{method} {path} answered {(int)result.Status}; expected {(int)expected}: {result.Text}");
        }
        return result;
    }
}
