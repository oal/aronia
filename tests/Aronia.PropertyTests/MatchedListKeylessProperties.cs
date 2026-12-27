using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using CsCheck;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>One random write to an entry whose other language's stored list starts without unique keys.</summary>
internal abstract record KeylessCommand(int Actor)
{
    public abstract string Kind { get; }
}

internal sealed record KeylessPath(int Actor, bool Name, string ItemKey, string? Value, bool Unset) : KeylessCommand(Actor)
{
    public override string Kind => $"{(Name ? "set-Name" : "set-Label")}{(Unset ? "-unset" : "")}";
}

internal sealed record KeylessInsert(int Actor, string Key, string? Label, string? Name) : KeylessCommand(Actor)
{
    public override string Kind => "insert-input";
}

internal sealed record KeylessRemove(int Actor, string Key) : KeylessCommand(Actor)
{
    public override string Kind => "remove-input";
}

internal sealed record KeylessMove(int Actor, string Key, string? Before) : KeylessCommand(Actor)
{
    public override string Kind => "move-input";
}

internal sealed record KeylessWhole(int Actor, IReadOnlyList<WholeItem> Items) : KeylessCommand(Actor)
{
    public override string Kind => "set-whole";
}

/// <summary>
/// Property suite for matched lists whose other language's stored items lack unique keys (missing or duplicated): the
/// write pairs them by position and type when it can, warns matchedListKeys, aligns their keys and order, and otherwise
/// replaces them with new items. The model states pairing and alignment itself from the stored states, and checks every
/// list view and warning count after every step.
/// </summary>
public sealed class MatchedListKeylessProperties(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Gen<string> Key => Gen.Int[0, MatchedListPrograms.Keys.Length - 1].Select(i => MatchedListPrograms.Keys[i]);
    private static Gen<string?> Text => Gen.Int[0, MatchedListPrograms.Texts.Length - 1].Select(i => MatchedListPrograms.Texts[i]);
    private static Gen<bool> Unset => Gen.Frequency((7, Gen.Const(false)), (1, Gen.Const(true)));

    private static Gen<KeylessCommand> CommandFor(int actor) =>
        Gen.Frequency(
            (3, Gen.Const(0)),
            (3, Gen.Const(1)),
            (2, Gen.Const(2)),
            (2, Gen.Const(3))).SelectMany(kind => kind switch
        {
            0 => Gen.Select(Key, Gen.Bool, Text, Unset, (item, name, value, unset) => (KeylessCommand)new KeylessPath(actor, name, item, value, unset)),
            1 => Gen.Select(Key, Text, Text, (key, label, name) => (KeylessCommand)new KeylessInsert(actor, key, label, name)),
            2 => Key.Select(key => (KeylessCommand)new KeylessRemove(actor, key)),
            _ => Gen.Select(Key, Gen.Int[-1, MatchedListPrograms.Keys.Length - 1], (key, before) => (KeylessCommand)new KeylessMove(actor, key, before < 0 ? null : MatchedListPrograms.Keys[before])),
        });

    private static Gen<KeylessCommand> Command => Gen.Bool.SelectMany(flag => CommandFor(flag ? 1 : 0));

    private static Gen<KeylessCommand[]> Program =>
        Gen.Frequency((5, Command), (1, Gen.Select(Key, Text, Text, (key, label, name) => new WholeItem(key, label, name)).Array[0, 3]
            .Select(items => (KeylessCommand)new KeylessWhole(0, [.. items])))).Array[1, 8];

    [Fact]
    public async Task Matched_lists_pair_lists_without_unique_keys_by_position_and_warn()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:Access:Grants:kari@example.com:Roles:0"] = "editor" });
        var iterations = MatchedListProperties.Iterations;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var warnings = 0;
        var otherChanges = 0;
        foreach (var mode in new[] { "keyless", "duplicate" })
        {
            await Program.SampleAsync(
                async program =>
                {
                    var model = new KeylessModel();
                    var id = await SetupAsync(host, mode);
                    foreach (var command in program)
                    {
                        var outcome = await SendAsync(host, id, command, model, mode);
                        if (outcome.Warning)
                        {
                            warnings++;
                        }
                        if (outcome.OtherLocales)
                        {
                            otherChanges++;
                        }
                        counts[command.Kind] = counts.GetValueOrDefault(command.Kind) + 1;
                        reasons[outcome.Reason ?? "ok"] = reasons.GetValueOrDefault(outcome.Reason ?? "ok") + 1;
                    }
                },
                seed: Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"),
                iter: iterations,
                threads: 1,
                print: p => string.Join("\n", p.Select((c, i) => $"{i}: {c}")));
        }
        var kindText = string.Join(", ", counts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        var reasonText = string.Join(", ", reasons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}: {p.Value}"));
        output.WriteLine($"Keyless list kinds: {kindText}");
        output.WriteLine($"Keyless list outcomes: {reasonText}, warnings: {warnings}, otherLocales: {otherChanges}");
        Console.WriteLine($"Keyless list kinds: {kindText}");
        Console.WriteLine($"Keyless list outcomes: {reasonText}, warnings: {warnings}, otherLocales: {otherChanges}");
        if (iterations >= 100)
        {
            foreach (var kind in new[] { "set-Label", "set-Name", "insert-input", "remove-input", "move-input", "set-whole" })
            {
                if (!counts.ContainsKey(kind))
                {
                    throw new PropertyFailure($"The long keyless run never reached command kind {kind}.");
                }
            }
            foreach (var reason in new[] { "ok", "badPath", "badInput", "component", "fieldInvalid" })
            {
                if (!reasons.ContainsKey(reason))
                {
                    throw new PropertyFailure($"The long keyless run never reached outcome {reason}.");
                }
            }
            if (warnings == 0 || otherChanges == 0)
            {
                throw new PropertyFailure("The long keyless run never reached matchedListKeys warnings or carried changes.");
            }
        }
    }

    private sealed record Reply(HttpStatusCode Status, JsonNode? Json, string Text)
    {
        public Reply Expect(HttpStatusCode status) =>
            Status == status ? this : throw new PropertyFailure($"Expected {(int)status}, got {(int)Status}: {Text}");
    }

    private static async Task<Reply> SendAsync(HttpClient client, HttpMethod method, string path, JsonObject? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Reply(response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text), text);
    }

    // SetupAsync lives outside the loop so each generated program starts from a fresh entry with the same stored shape.
    private static async Task<string> SetupAsync(AroniaTestHost host, string mode)
    {
        var created = (await SendAsync(host.Authoring, HttpMethod.Post, "entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(
                    new JsonObject { ["key"] = "a", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "A en", ["name"] = "name-a" } },
                    new JsonObject { ["key"] = "b", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "B en", ["name"] = "name-b" } }),
            },
        })).Expect(HttpStatusCode.Created).Json!;
        var id = (string)created["entry"]!["id"]!;
        (await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Skjema",
                ["inputs"] = new JsonArray(
                    new JsonObject { ["key"] = "a", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "A nb", ["name"] = "name-a" } },
                    new JsonObject { ["key"] = "b", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "B nb", ["name"] = "name-b" } }),
            },
        })).Expect(HttpStatusCode.Created);
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == "nb");
        var data = (JsonObject)draft.Data.DeepClone();
        foreach (var item in data["inputs"]!.AsArray().OfType<JsonObject>())
        {
            if (mode == "keyless")
            {
                item.Remove("key");
            }
            else
            {
                item["key"] = "dup";
            }
        }
        await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
        await session.CommitAsync(Ct);
        return id;
    }

    private static async Task<(string? Reason, bool Warning, bool OtherLocales)> SendAsync(AroniaTestHost host, string id, KeylessCommand command, KeylessModel model, string mode)
    {
        var expected = model.Execute(command, mode);
        var body = Request(command);
        using var client = command.Actor == 0 ? host.CreateAuthoringClient() : host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("kari@example.com", "Kari", ["content:read", "content:write"], Ct));
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"entries/{id}");
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = text.Length == 0 ? null : JsonNode.Parse(text);
        if (expected.Reason is not null)
        {
            if (response.StatusCode != StatusOf(expected.Reason) || (string?)json?["reason"] != expected.Reason)
            {
                throw new PropertyFailure($"{command}: answered {(int)response.StatusCode} {(string?)json?["reason"]}; the model says {expected.Reason}: {text}");
            }
            return (expected.Reason, false, false);
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new PropertyFailure($"{command}: answered {(int)response.StatusCode}; the model says it succeeds: {text}");
        }
        if ((bool?)json?["unchanged"] != expected.Unchanged)
        {
            throw new PropertyFailure($"{command}: answered unchanged {(bool?)json?["unchanged"]}; the model says {expected.Unchanged}: {text}");
        }
        var other = json?["otherLocales"]?.AsArray().Any() == true;
        if (other != expected.OtherLocales)
        {
            throw new PropertyFailure($"{command}: otherLocales present {other}; the model says {expected.OtherLocales}: {text}");
        }
        var warn = (json?["warnings"]?.AsArray() ?? []).Any(w => (string?)w!["code"] == "matchedListKeys");
        if (warn != expected.Warning)
        {
            throw new PropertyFailure($"{command}: matchedListKeys warning {warn}; the model says {expected.Warning}: {text}");
        }
        await CheckAsync(host, id, model, mode);
        return (null, expected.Warning, expected.OtherLocales);
    }

    private static JsonObject Request(KeylessCommand command)
    {
        var body = new JsonObject { ["locale"] = "en", ["target"] = "shared" };
        switch (command)
        {
            case KeylessPath p:
            {
                var path = $"inputs[k:{p.ItemKey}].{(p.Name ? "name" : "label")}";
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
            case KeylessInsert insert:
                body["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "insert", ["path"] = "inputs", ["value"] = new JsonObject
                    {
                        ["key"] = insert.Key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = insert.Label, ["name"] = insert.Name },
                    },
                });
                break;
            case KeylessRemove remove:
                body["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = remove.Key });
                break;
            case KeylessMove move:
            {
                var op = new JsonObject { ["op"] = "move", ["path"] = "inputs", ["key"] = move.Key };
                if (move.Before is not null)
                {
                    op["before"] = move.Before;
                }
                body["ops"] = new JsonArray(op);
                break;
            }
            case KeylessWhole whole:
                body["set"] = new JsonObject
                {
                    ["inputs"] = new JsonArray([.. whole.Items.Select(i => (JsonNode?)new JsonObject
                    {
                        ["key"] = i.Key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = i.Label, ["name"] = i.Name },
                    })]),
                };
                break;
        }
        return body;
    }

    private static async Task CheckAsync(AroniaTestHost host, string id, KeylessModel model, string mode)
    {
        var en = (await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json!;
        var expectedEn = MatchedModel.FieldsJson(model.En);
        if (MatchedModel.Canon(en["fields"]!["inputs"]) != MatchedModel.Canon(expectedEn["inputs"]))
        {
            throw new PropertyFailure($"en inputs differ from the model.\nactual: {en["fields"]!["inputs"]!.ToJsonString()}\nmodel:  {expectedEn["inputs"]!.ToJsonString()}");
        }
        if (!model.NbAligned)
        {
            return;
        }
        var nb = (await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json!;
        var expectedNb = MatchedModel.FieldsJson(model.Nb);
        if (MatchedModel.Canon(nb["fields"]!["inputs"]) != MatchedModel.Canon(expectedNb["inputs"]))
        {
            throw new PropertyFailure($"nb inputs differ from the model ({mode}).\nactual: {nb["fields"]!["inputs"]!.ToJsonString()}\nmodel:  {expectedNb["inputs"]!.ToJsonString()}");
        }
    }

    private static HttpStatusCode StatusOf(string reason) => reason switch
    {
        "badPath" or "badInput" or "unknownField" => HttpStatusCode.BadRequest,
        "component" => HttpStatusCode.NotFound,
        "fieldInvalid" => HttpStatusCode.UnprocessableEntity,
        _ => HttpStatusCode.Forbidden,
    };

    private sealed record Expected(string? Reason, bool Unchanged, bool Warning, bool OtherLocales);

    private sealed class KeylessModel
    {
        public FieldsModel En { get; } = Initial("en");
        public FieldsModel Nb { get; } = Initial("nb");
        public bool NbAligned { get; private set; }

        private static FieldsModel Initial(string locale) => new()
        {
            Summary = $"Start {locale}",
            Inputs =
            [
                new InputModel { Key = "a", Label = $"A {locale}", Name = "name-a" },
                new InputModel { Key = "b", Label = $"B {locale}", Name = "name-b" },
            ],
        };

        public Expected Execute(KeylessCommand command, string mode)
        {
            var before = En.Clone();
            var after = En.Clone();
            var reason = Apply(after, command);
            if (reason is not null)
            {
                return new Expected(reason, false, false, false);
            }
            if (MatchedModel.Canon(MatchedModel.FieldsJson(before)) == MatchedModel.Canon(MatchedModel.FieldsJson(after)))
            {
                return new Expected(null, true, false, false);
            }
            En.Summary = after.Summary;
            En.Inputs = [.. after.Inputs.Select(i => i.Clone())];
            if (!MatchedModel.HasCarriage(before.Inputs, En.Inputs))
            {
                return new Expected(null, false, false, false);
            }
            if (NbAligned)
            {
                var oldInputs = Nb.Inputs;
                var carried = MatchedModel.CarryInputs(before.Inputs, En.Inputs, oldInputs);
                var changed = MatchedModel.Canon(MatchedModel.FieldsJson(new FieldsModel { Inputs = oldInputs })) != MatchedModel.Canon(MatchedModel.FieldsJson(new FieldsModel { Inputs = carried }));
                Nb.Inputs = carried;
                return new Expected(null, false, false, changed);
            }
            // Stored keys are missing or duplicated: pair the other language's items by position and type when both
            // lists have the same length and the same item types in each place; otherwise replace them.
            var positional = Nb.Inputs.Count == En.Inputs.Count
                && Nb.Inputs.Zip(En.Inputs).All(p => p.First.Type == p.Second.Type);
            var old = Nb.Inputs;
            if (positional)
            {
                var paired = new List<InputModel>();
                for (var i = 0; i < En.Inputs.Count; i++)
                {
                    var mine = old[i];
                    var theirs = En.Inputs[i];
                    var prior = before.Inputs.FirstOrDefault(x => x.Key == theirs.Key);
                    paired.Add(prior is null
                        // A new item replaces the item that sat there: the other language gets defaults for it.
                        ? new InputModel { Key = theirs.Key, Type = theirs.Type, Label = null, Name = theirs.Name }
                        : new InputModel
                        {
                            Key = theirs.Key,
                            Type = theirs.Type,
                            Label = mine.Label,
                            Name = prior.Name != theirs.Name ? theirs.Name : mine.Name,
                        });
                }
                Nb.Inputs = paired;
            }
            else
            {
                Nb.Inputs = [.. En.Inputs.Select(item => new InputModel
                {
                    Key = item.Key,
                    Type = item.Type,
                    Label = null,
                    Name = item.Name,
                })];
            }
            NbAligned = true;
            return new Expected(null, false, true, true);
        }

        private static string? Apply(FieldsModel fields, KeylessCommand command)
        {
            switch (command)
            {
                case KeylessPath p:
                {
                    var input = fields.Inputs.FirstOrDefault(i => i.Key == p.ItemKey);
                    if (input is null)
                    {
                        return "badPath";
                    }
                    if (p.Name)
                    {
                        input.Name = p.Unset ? null : p.Value;
                    }
                    else
                    {
                        input.Label = p.Unset ? null : p.Value;
                    }
                    return null;
                }
                case KeylessInsert insert:
                {
                    if (fields.Inputs.Any(i => i.Key == insert.Key))
                    {
                        return "badInput";
                    }
                    if (fields.Inputs.SelectMany(i => i.Keys()).Contains(insert.Key))
                    {
                        return "fieldInvalid";
                    }
                    fields.Inputs.Add(new InputModel { Key = insert.Key, Label = insert.Label, Name = insert.Name });
                    return null;
                }
                case KeylessRemove remove:
                {
                    var index = fields.Inputs.FindIndex(i => i.Key == remove.Key);
                    if (index < 0)
                    {
                        return "component";
                    }
                    fields.Inputs.RemoveAt(index);
                    return null;
                }
                case KeylessMove move:
                {
                    var index = fields.Inputs.FindIndex(i => i.Key == move.Key);
                    if (index < 0 || (move.Before is not null && (move.Before == move.Key || fields.Inputs.All(i => i.Key != move.Before))))
                    {
                        return "component";
                    }
                    var item = fields.Inputs[index];
                    fields.Inputs.RemoveAt(index);
                    if (move.Before is { } before)
                    {
                        fields.Inputs.Insert(fields.Inputs.FindIndex(i => i.Key == before), item);
                    }
                    else
                    {
                        fields.Inputs.Add(item);
                    }
                    return null;
                }
                case KeylessWhole whole:
                {
                    if (whole.Items.Select(i => i.Key).Distinct(StringComparer.Ordinal).Count() != whole.Items.Count)
                    {
                        return "fieldInvalid";
                    }
                    fields.Inputs = [.. whole.Items.Select(i => new InputModel { Key = i.Key, Label = i.Label, Name = i.Name })];
                    return null;
                }
                default:
                    return "badInput";
            }
        }
    }
}
