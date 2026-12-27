using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>
/// Runs a generated program of matched-list writes against a real host and checks it against <see cref="MatchedModel"/>
/// after every step: what each operation is refused with, which other language the result says changed, and every
/// layer's view of both languages (the same item keys in the same order, with the texts and invariant values the model
/// states). A second writer (Kari) writes too.
/// </summary>
internal sealed class MatchedListRunner(AroniaTestHost host)
{
    private const string OtherWriter = "kari@example.com";
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private HttpClient? _other;
    private string? _changeset;

    public IReadOnlyDictionary<string, int> Counts => _counts;

    public static Task<AroniaTestHost> StartHostAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{OtherWriter}:Roles:0"] = "editor",
            });

    public async Task RunAsync(IReadOnlyList<MatchedCommand> program)
    {
        var model = new MatchedModel();
        var id = await SetupAsync(model);
        for (var step = 0; step < program.Count; step++)
        {
            var command = program[step];
            try
            {
                model.Execute(command, out var reason, out var unchanged, out var otherLocales);
                var body = Request(command);
                var path = $"entries/{id}";
                var (status, json, text) = await SendAsync(command.Actor == 0 ? host.Authoring : await OtherAsync(), HttpMethod.Patch, path, body);
                if (reason is not null)
                {
                    if (status != StatusOf(reason) || (string?)json?["reason"] != reason)
                    {
                        throw new PropertyFailure($"Step {step} ({command}): answered {(int)status} {(string?)json?["reason"]}; the model says {reason}: {text}");
                    }
                }
                else
                {
                    if ((int)status is < 200 or >= 300)
                    {
                        throw new PropertyFailure($"Step {step} ({command}): answered {(int)status}; the model says it succeeds: {text}");
                    }
                    if ((bool?)json?["unchanged"] != unchanged)
                    {
                        throw new PropertyFailure($"Step {step} ({command}): answered unchanged {(bool?)json?["unchanged"]}; the model says {unchanged}.");
                    }
                    var actual = json?["otherLocales"]?.AsArray().Select(i => (string)i!["locale"]!).ToList() ?? [];
                    if (!actual.SequenceEqual(otherLocales, StringComparer.Ordinal))
                    {
                        throw new PropertyFailure($"Step {step} ({command}): otherLocales [{string.Join(", ", actual)}]; the model says [{string.Join(", ", otherLocales)}]: {text}");
                    }
                    foreach (var changed in json?["otherLocales"]?.AsArray() ?? [])
                    {
                        if ((long?)changed!["revision"] is not > 0)
                        {
                            throw new PropertyFailure($"Step {step} ({command}): an other language has no new revision: {text}");
                        }

                    }
                }
                await CheckViewsAsync(id, model);
                _counts[command.Kind] = _counts.GetValueOrDefault(command.Kind) + 1;
            }
            catch (Exception ex) when (ex is not PropertyFailure)
            {
                throw new PropertyFailure($"Step {step} ({command}) failed: {ex.Message}", ex);
            }
        }
    }

    private async Task<string> SetupAsync(MatchedModel model)
    {
        if (_changeset is null)
        {
            var created = await SendAsync(host.Authoring, HttpMethod.Post, "changesets", new JsonObject { ["title"] = "Matched list property run" });
            if ((int)created.Status != 201)
            {
                throw new PropertyFailure($"Creating a changeset answered {(int)created.Status}: {created.Text}");
            }
            _changeset = (string)created.Json!["id"]!;
        }
        var en = MatchedModel.FieldsJson(model.Published[0]);
        en["title"] = "Form";
        var createdEntry = await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared", ["fields"] = en,
        });
        if ((int)createdEntry.Status != 201)
        {
            throw new PropertyFailure($"Creating the entry answered {(int)createdEntry.Status}: {createdEntry.Text}");
        }
        var id = (string)createdEntry.Json!["entry"]!["id"]!;
        var nb = MatchedModel.FieldsJson(model.Published[1]);
        nb["title"] = "Skjema";
        var added = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared", ["fields"] = nb,
        });
        if ((int)added.Status != 201)
        {
            throw new PropertyFailure($"Adding nb answered {(int)added.Status}: {added.Text}");
        }
        var published = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/publish", null);
        if ((int)published.Status != 200)
        {
            throw new PropertyFailure($"Publishing the entry answered {(int)published.Status}: {published.Text}");
        }
        return id;
    }

    private JsonObject Request(MatchedCommand command)
    {
        var body = new JsonObject { ["locale"] = MatchedModel.Locales[command.Locale] };
        if (command.Changeset)
        {
            body["changeset"] = _changeset!;
        }
        else
        {
            body["target"] = "shared";
        }
        switch (command)
        {
            case PathWrite p:
            {
                var path = p.Target switch
                {
                    PathTarget.Summary => "summary",
                    PathTarget.Label => $"inputs[k:{p.ItemKey}].label",
                    PathTarget.Name => $"inputs[k:{p.ItemKey}].name",
                    PathTarget.OptionValue => $"inputs[k:{p.ItemKey}].options[k:{p.SubKey}].value",
                    PathTarget.OptionText => $"inputs[k:{p.ItemKey}].options[k:{p.SubKey}].text",
                    PathTarget.ChoiceValue => $"inputs[k:{p.ItemKey}].choices[k:{p.SubKey}].value",
                    PathTarget.ChoiceText => $"inputs[k:{p.ItemKey}].choices[k:{p.SubKey}].text",
                    _ => throw new InvalidOperationException(),
                };
                if (p.Unset)
                {
                    body["unset"] = new JsonArray(path);
                }
                else
                {
                    body["set"] = new JsonObject { [path] = p.Value };
                }
                break;
            }
            case InsertInput insert:
                body["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "insert", ["path"] = "inputs", ["value"] = new JsonObject
                    {
                        ["key"] = insert.Key,
                        ["type"] = "formInput",
                        ["fields"] = new JsonObject { ["label"] = insert.Label, ["name"] = insert.Name },
                    },
                });
                break;
            case RemoveInput remove:
                body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = remove.Key });
                break;
            case MoveInput move:
            {
                var op = new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = move.Key };
                if (move.Before is not null)
                {
                    op["before"] = move.Before;
                }
                body["ops"] = new JsonArray(op);
                break;
            }
            case NestedOp nested:
            {
                var list = $"inputs[k:{nested.ItemKey}].{(nested.Choices ? "choices" : "options")}";
                var op = new JsonObject { ["op"] = nested.Op, ["path"] = list };
                if (nested.Op == "insert")
                {
                    op["value"] = nested.Choices
                        ? (JsonNode)new JsonObject { ["key"] = nested.ChildKey, ["fields"] = new JsonObject { ["value"] = nested.InvariantValue, ["text"] = nested.Text } }
                        : new JsonObject { ["key"] = nested.ChildKey, ["type"] = "formOption", ["fields"] = new JsonObject { ["value"] = nested.InvariantValue, ["text"] = nested.Text } };
                }
                else
                {
                    op["key"] = nested.ChildKey;
                    if (nested.Op == "move" && nested.Before is not null)
                    {
                        op["before"] = nested.Before;
                    }
                }
                body["ops"] = new JsonArray(op);
                break;
            }
            case SetWhole whole:
                body["set"] = new JsonObject
                {
                    ["inputs"] = new JsonArray([.. whole.Items.Select(i => (JsonNode?)new JsonObject
                    {
                        ["key"] = i.Key,
                        ["type"] = "formInput",
                        ["fields"] = new JsonObject { ["label"] = i.Label, ["name"] = i.Name },
                    })]),
                };
                break;
        }
        return body;
    }

    private async Task CheckViewsAsync(string id, MatchedModel model)
    {
        foreach (var changeset in new[] { false, true })
        {
            var keys = new List<string?>[2];
            for (var locale = 0; locale < 2; locale++)
            {
                var url = $"entries/{id}?locale={MatchedModel.Locales[locale]}" + (changeset ? $"&changeset={_changeset}" : "");
                var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
                if ((int)status != 200)
                {
                    throw new PropertyFailure($"Reading {url} answered {(int)status}: {text}");
                }
                var actual = json!["fields"]!;
                var expected = model.View(changeset, locale);
                if ((string?)actual["summary"] != expected.Summary)
                {
                    throw new PropertyFailure($"{(changeset ? "changeset" : "shared")} {MatchedModel.Locales[locale]} summary is {(string?)actual["summary"] ?? "null"}; the model says {expected.Summary ?? "null"}.");
                }
                var expectedInputs = MatchedModel.FieldsJson(expected)["inputs"];
                if (MatchedModel.Canon(actual["inputs"]) != MatchedModel.Canon(expectedInputs))
                {
                    throw new PropertyFailure($"{(changeset ? "changeset" : "shared")} {MatchedModel.Locales[locale]} inputs differ from the model.\nactual: {actual["inputs"]!.ToJsonString()}\nmodel:  {expectedInputs!.ToJsonString()}");
                }
                keys[locale] = [.. actual["inputs"]!.AsArray().Select(i => (string?)i!["key"])];
            }
            if (!keys[0].SequenceEqual(keys[1]))
            {
                throw new PropertyFailure($"{(changeset ? "changeset" : "shared")} languages differ in item keys: en [{string.Join(", ", keys[0])}], nb [{string.Join(", ", keys[1])}].");
            }
        }
    }

    private async Task<HttpClient> OtherAsync() =>
        _other ??= host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(OtherWriter, "Kari", ["content:read", "content:write"], CancellationToken.None));

    private async Task<(HttpStatusCode Status, JsonNode? Json, string Text)> SendAsync(HttpClient client, HttpMethod method, string path, JsonObject? body)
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

    private static HttpStatusCode StatusOf(string reason) => reason switch
    {
        "badPath" or "badInput" => HttpStatusCode.BadRequest,
        "component" => HttpStatusCode.NotFound,
        "fieldInvalid" => HttpStatusCode.UnprocessableEntity,
        _ => HttpStatusCode.Forbidden,
    };
}
