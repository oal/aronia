using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>
/// Runs generated programs of the part 3 matched-list operations against a real host and compares every step with
/// <see cref="MatchedListOperationModel"/>: refusals and their reasons, unchanged results, otherLocales, revisions,
/// conflict markers, the items and texts of both languages in both layers, and that each layer's languages keep the
/// same item keys in the same order.
/// </summary>
internal sealed class MatchedListOperationRunner(AroniaTestHost host)
{
    private const string OtherWriter = "kari@example.com";
    private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
    private readonly List<Dictionary<string, long>> _revisions = [];
    private readonly Dictionary<int, string> _versions = [];
    private readonly Dictionary<string, string> _versionContents = new(StringComparer.Ordinal);
    private HttpClient? _other;
    private string? _entry;
    private string _changeset = "";
    private int _step;

    public IReadOnlyDictionary<string, int> Reasons => _reasons;

    public static Task<AroniaTestHost> StartHostAsync() => MatchedListRunner.StartHostAsync(blocking: false);

    public async Task RunAsync(IReadOnlyList<OpCommand> program)
    {
        var model = new MatchedListOperationModel();
        await SetupAsync(model);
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
                await SendAsync(command, model, outcome);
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

    private string Locale(int locale) => MatchedListOperationModel.Locales[locale];

    private static JsonObject ItemJson(OpItem item)
    {
        var fields = new JsonObject { ["label"] = item.Label, ["name"] = item.Name };
        if (item.Extra is { } extra)
        {
            fields["extra"] = MatchedListOperationModel.ExtraJson(extra);
        }
        return new JsonObject { ["key"] = item.Key, ["type"] = "formInput", ["fields"] = fields };
    }

    private static JsonObject ExtraFields(string note, string? code) => new() { ["note"] = note, ["code"] = code };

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

    private long? BaseRevision(OpCommand command)
    {
        if (command.BaseAgo <= 0)
        {
            return null;
        }
        var baseStep = Math.Max(0, _step - command.BaseAgo);
        var key = (command.Changeset ? "changeset:" : "shared:") + Locale(command.Locale);
        return _revisions[baseStep].GetValueOrDefault(key);
    }

    private async Task SendAsync(OpCommand command, MatchedListOperationModel model, OpOutcome outcome)
    {
        var client = command.Actor == 0 ? host.Authoring : await OtherAsync();
        HttpMethod method;
        string path;
        var body = Layer(command.Changeset, command.Locale);
        switch (command)
        {
            case OpWrite write:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                if (BaseRevision(write) is { } revision)
                {
                    body["baseRevision"] = revision;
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
                            ["value"] = ItemJson(new OpItem(write.Key!, write.Value, write.Before)),
                        });
                        break;
                    case OpWriteKind.Remove:
                        body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = write.Key });
                        break;
                    case OpWriteKind.Move:
                        var move = new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = write.Key };
                        if (write.Before is not null)
                        {
                            move["before"] = write.Before;
                        }
                        body["ops"] = new JsonArray(move);
                        break;
                    case OpWriteKind.Whole:
                        body["set"] = new JsonObject { ["inputs"] = new JsonArray([.. (write.Items ?? []).Select(i => (JsonNode?)ItemJson(i))]) };
                        break;
                }
                break;
            case OpSetExtra setExtra:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                if (BaseRevision(setExtra) is { } setRevision)
                {
                    body["baseRevision"] = setRevision;
                }
                body["set"] = new JsonObject
                {
                    [$"inputs[k:{setExtra.ItemKey}].extra"] = setExtra.ExtraKey is null
                        ? null
                        : MatchedListOperationModel.ExtraJson(new OpExtra(setExtra.ExtraKey, setExtra.Note, setExtra.Code)),
                };
                break;
            case OpMoveExtra moveExtra:
                path = $"entries/{_entry}";
                method = HttpMethod.Patch;
                if (BaseRevision(moveExtra) is { } moveRevision)
                {
                    body["baseRevision"] = moveRevision;
                }
                body["set"] = new JsonObject
                {
                    [$"inputs[k:{moveExtra.FromKey}].extra"] = null,
                    [$"inputs[k:{moveExtra.ToKey}].extra"] = MatchedListOperationModel.ExtraJson(
                        new OpExtra(moveExtra.ExtraKey, moveExtra.Note, moveExtra.Code)),
                };
                break;
            case OpDiscard discard:
                path = $"entries/{_entry}/drafts/discard";
                method = HttpMethod.Post;
                body = Layer(discard.Changeset, discard.DiscardLocale ?? 0);
                body.Remove("locale");
                if (discard.DiscardLocale is { } discardLocale)
                {
                    body["locale"] = Locale(discardLocale);
                }
                break;
            case OpRestore restore:
                path = $"entries/{_entry}/versions/{_versions[restore.Locale]}/restore";
                method = HttpMethod.Post;
                body.Remove("locale");
                break;
            case OpResolve resolve:
                path = $"entries/{_entry}/conflicts";
                method = HttpMethod.Post;
                body.Remove("target");
                var resolution = new JsonObject { ["field"] = "inputs", ["take"] = resolve.Take };
                if (resolve.Take == "value")
                {
                    resolution["value"] = new JsonArray([.. (resolve.NewItems ?? []).Select(i => (JsonNode?)ItemJson(i))]);
                }
                body["resolutions"] = new JsonArray(resolution);
                break;
            case OpPublish publish:
                path = $"entries/{_entry}/publish";
                method = HttpMethod.Post;
                body = new JsonObject { ["locales"] = new JsonArray(Locale(publish.Locale)) };
                break;
            case OpPublishChangeset:
                path = $"changesets/{_changeset}/publish";
                method = HttpMethod.Post;
                body = new JsonObject();
                break;
            case OpUnpublish unpublish:
                path = $"entries/{_entry}/unpublish";
                method = HttpMethod.Post;
                body = new JsonObject { ["target"] = "shared", ["locales"] = new JsonArray(Locale(unpublish.Locale)) };
                break;
            case OpEndLanguage end:
                if (outcome.Unchanged)
                {
                    return;
                }
                path = $"entries/{_entry}/publish-until";
                method = HttpMethod.Post;
                body = new JsonObject
                {
                    ["target"] = "shared",
                    ["locales"] = new JsonArray(Locale(end.Locale)),
                    ["publishUntil"] = host.Clock.GetUtcNow().AddMinutes(1).ToString("O"),
                };
                break;
            case OpForkIntoChangeset fork:
                path = $"changesets/{_changeset}/entries";
                method = HttpMethod.Post;
                body = new JsonObject { ["entry"] = _entry, ["from"] = "shared", ["parts"] = new JsonArray(Locale(fork.Locale)) };
                break;
            default:
                throw new InvalidOperationException();
        }
        var (status, json, text) = await SendAsync(client, method, path, body);
        if (outcome.Reason is not null)
        {
            var (expectedStatus, reason) = Expected(outcome.Reason);
            if (status != expectedStatus || (string?)json?["reason"] != reason)
            {
                throw new PropertyFailure($"Step {_step} ({command}): answered {(int)status} {(string?)json?["reason"]}; the model says {outcome.Reason}: {text}");
            }
            return;
        }
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Step {_step} ({command}): answered {(int)status}; the model says it succeeds: {text}");
        }
        if (command is OpEndLanguage)
        {
            host.Clock.Advance(TimeSpan.FromMinutes(2));
            await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(CancellationToken.None);
            return;
        }
        if (command is OpPublishChangeset)
        {
            var next = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Operations" }, HttpStatusCode.Created);
            _changeset = (string)next.Json!["id"]!;
        }
        if (command is OpWrite or OpRestore && (bool?)json?["unchanged"] != outcome.Unchanged)
        {
            throw new PropertyFailure($"Step {_step} ({command}): answered unchanged {(bool?)json?["unchanged"]}; the model says {outcome.Unchanged}: {text}");
        }
        if (command is not OpDiscard)
        {
            var actual = json?["otherLocales"]?.AsArray().Select(o => (string)o!["locale"]!).ToList() ?? [];
            if (!actual.SequenceEqual(outcome.OtherLocales, StringComparer.Ordinal))
            {
                throw new PropertyFailure($"Step {_step} ({command}): otherLocales [{string.Join(", ", actual)}]; the model says [{string.Join(", ", outcome.OtherLocales)}]: {text}");
            }
        }
        foreach (var lost in outcome.Lost)
        {
            if (!await PreservedAsync(command.Changeset, lost.Locale, lost.Text))
            {
                throw new PropertyFailure($"Step {_step} ({command}): text '{lost.Text}' taken from {Locale(lost.Locale)} is in no checkpoint or published version.");
            }
        }
    }

    private async Task<bool> PreservedAsync(bool changeset, int locale, string text)
    {
        var code = Locale(locale);
        var checkpointUrl = $"entries/{_entry}/versions?locale={code}&kind=checkpoint&limit=100" +
            (changeset ? $"&changeset={_changeset}" : "");
        if (await VersionsHoldAsync(checkpointUrl, text)) return true;
        if (changeset && await VersionsHoldAsync($"entries/{_entry}/versions?locale={code}&kind=checkpoint&limit=100", text)) return true;
        return await VersionsHoldAsync($"entries/{_entry}/versions?locale={code}&kind=published&limit=100", text);
    }

    private async Task<bool> VersionsHoldAsync(string url, string text)
    {
        var (status, json, body) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
        if (status != HttpStatusCode.OK)
        {
            throw new PropertyFailure($"Reading {url} answered {(int)status}: {body}");
        }
        foreach (var item in json?["items"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var id = (string)item["id"]!;
            if (!_versionContents.TryGetValue(id, out var content))
            {
                var (versionStatus, _, versionText) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions/{id}", null);
                if (versionStatus != HttpStatusCode.OK)
                {
                    throw new PropertyFailure($"Reading version {id} answered {(int)versionStatus}: {versionText}");
                }
                _versionContents[id] = content = versionText;
            }
            if (content.Contains($"\"{text}\"", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static (HttpStatusCode Status, string Reason) Expected(string reason) => reason switch
    {
        "badPath" => (HttpStatusCode.BadRequest, "badPath"),
        "badInput" => (HttpStatusCode.BadRequest, "badInput"),
        "component" => (HttpStatusCode.NotFound, "component"),
        "draft" => (HttpStatusCode.NotFound, "draft"),
        "fieldInvalid" => (HttpStatusCode.UnprocessableEntity, "fieldInvalid"),
        "fieldConflict" => (HttpStatusCode.Conflict, "fieldConflict"),
        "requiredMissing" => (HttpStatusCode.UnprocessableEntity, "requiredMissing"),
        _ => throw new InvalidOperationException(reason),
    };

    private async Task<string> SetupAsync(MatchedListOperationModel model)
    {
        var created = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(ItemJson(new OpItem("a", "A en", "inv-a") { Extra = new OpExtra("x1", "A extra en", "xcode") })),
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
                    ["inputs"] = new JsonArray(ItemJson(new OpItem("a", $"A {locale}", "inv-a") { Extra = new OpExtra("x1", $"A extra {locale}", "xcode") })),
                },
            }, HttpStatusCode.Created);
        }
        await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{_entry}/publish", null, HttpStatusCode.OK);
        for (var localeIndex = 0; localeIndex < MatchedListOperationModel.Locales.Length; localeIndex++)
        {
            var locale = MatchedListOperationModel.Locales[localeIndex];
            var versions = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{_entry}/versions?locale={locale}&kind=published", null, HttpStatusCode.OK);
            _versions[localeIndex] = (string)versions.Json!["items"]![0]!["id"]!;
        }

        // Conflict markers on all shared drafts: an edit before a changeset that publishes the same field.
        for (var localeIndex = 0; localeIndex < MatchedListOperationModel.Locales.Length; localeIndex++)
        {
            var locale = Locale(localeIndex);
            var shared = $"Shared {locale}";
            var publishedLabel = $"Pub {locale}";
            await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{_entry}", new JsonObject
            {
                ["locale"] = locale, ["target"] = "shared",
                ["set"] = new JsonObject
                {
                    ["inputs[k:a].label"] = shared,
                    ["inputs[k:a].extra.note"] = $"Shared extra {locale}",
                },
            }, HttpStatusCode.OK);
            var changeset = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = $"Conflict {locale}" }, HttpStatusCode.Created);
            var id = (string)changeset.Json!["id"]!;
            await SendAsync(host.Authoring, HttpMethod.Patch, $"entries/{_entry}", new JsonObject
            {
                ["locale"] = Locale(localeIndex), ["changeset"] = id,
                ["set"] = new JsonObject
                {
                    ["inputs[k:a].label"] = publishedLabel,
                    ["inputs[k:a].extra.note"] = $"Pub extra {locale}",
                },
            }, HttpStatusCode.OK);
            await SendAsync(host.Authoring, HttpMethod.Post, $"changesets/{id}/publish", null, HttpStatusCode.OK);
        }
        var programChangeset = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Operations" }, HttpStatusCode.Created);
        _changeset = (string)programChangeset.Json!["id"]!;
        return _entry;
    }

    private async Task<Dictionary<string, long>> CheckViewsAsync(MatchedListOperationModel model, string where)
    {
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var changeset in new[] { false, true })
        {
            var keys = new List<(int Locale, List<string?> Keys)>();
            for (var locale = 0; locale < MatchedListOperationModel.Locales.Length; locale++)
            {
                if (changeset && !model.InLayer(true, locale))
                {
                    continue;
                }
                var url = $"entries/{_entry}?locale={Locale(locale)}" + (changeset ? $"&changeset={_changeset}" : "");
                var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
                if (status != HttpStatusCode.OK)
                {
                    throw new PropertyFailure($"{where}: reading {url} answered {(int)status}: {text}");
                }
                var entry = json!;
                var expected = model.View(changeset, locale);
                CheckItems(entry, expected, $"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}");
                keys.Add((locale, [.. entry["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])]));
                revisions[(changeset ? "changeset:" : "shared:") + Locale(locale)] = (long)entry["sys"]!["revision"]!;
                var hasConflict = entry["sys"]?["conflicts"]?.AsArray().Any(m => (string?)m!["field"] == "inputs") == true;
                if (hasConflict != expected.Conflict)
                {
                    throw new PropertyFailure($"{where} {(changeset ? "changeset" : "shared")} {Locale(locale)}: conflict marker is {hasConflict}; the model says {expected.Conflict}.");
                }
            }
            if (keys.Count > 1 && keys.Any(k => !k.Keys.SequenceEqual(keys[0].Keys)))
            {
                throw new PropertyFailure($"{where}: {(changeset ? "changeset" : "shared")} languages differ in item keys: {string.Join(", ", keys.Select(k => $"{Locale(k.Locale)} [{string.Join(", ", k.Keys)}]"))}.");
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
                throw new PropertyFailure($"{where}: item {i} differs from the model.\nactual: {entry["fields"]!["inputs"]!.ToJsonString()}\nexpected: [{string.Join(", ", expected.Items.Select(x => $"({x.Key},{x.Label ?? "null"},{x.Name ?? "null"},{x.Extra?.Key ?? "null"},{x.Extra?.Note ?? "null"},{x.Extra?.Code ?? "null"})"))}]");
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
