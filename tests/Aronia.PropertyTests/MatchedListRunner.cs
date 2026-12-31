using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.PropertyTests;

/// <summary>
/// Runs generated programs of matched-list writes against a real host and checks the independent <see cref="MatchedModel"/>
/// after every step: refusals and their reasons, unchanged results, otherLocales, leases (warning or refusal), lost texts
/// in the history, and every language and layer's lists. A second writer and a language-limited actor write too.
/// </summary>
internal sealed class MatchedListRunner(AroniaTestHost host, bool blockingLeases, bool limitedActor)
{
    private const string OtherWriter = "kari@example.com";
    private const string LimitedWriter = "limited@example.com";

    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _kinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _layers = new(StringComparer.Ordinal);
    private readonly Dictionary<int, JsonObject?> _publishedViews = [];
    private readonly List<Dictionary<string, long>> _revisions = [];
    private readonly Dictionary<string, DateTimeOffset> _draftUpdated = new(StringComparer.Ordinal);
    private HttpClient? _other;
    private DateTimeOffset _otherIssuedAt;
    private HttpClient? _limited;
    private DateTimeOffset _limitedIssuedAt;
    private string? _changeset;

    public IReadOnlyDictionary<string, int> Counts => _counts;

    public IReadOnlyDictionary<string, int> Kinds => _kinds;

    public IReadOnlyDictionary<string, int> Reasons => _reasons;

    public static Task<AroniaTestHost> StartHostAsync(bool blocking, bool deFirst = false)
    {
        ThreeLocaleModel.Use(deFirst);
        return AroniaTestHost.StartAsync<ThreeLocaleModel>(cms => cms.AddSite<ThreeLocaleModel.Main>().AddSite<ThreeLocaleModel.Docs>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{OtherWriter}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{LimitedWriter}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{LimitedWriter}:Locales:0"] = "en",
                ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
                ["Aronia:Leases:Lifetime"] = "1.00:00:00",
            });
    }

    public async Task RunAsync(IReadOnlyList<MatchedCommand> program)
    {
        var model = new MatchedModel();
        _publishedViews.Clear();
        var id = await SetupAsync(model);
        _revisions.Clear();
        _revisions.Add(await CheckViewsAsync(id, model, commandCount: 0));
        _draftUpdated.Clear();
        _draftUpdated["shared:de"] = host.Clock.GetUtcNow();
        for (var step = 0; step < program.Count; step++)
        {
            var command = program[step];
            try
            {
                host.Clock.Advance(TimeSpan.FromMinutes(11));
                var now = host.Clock.GetUtcNow();
                var outcome = command is LeaseCommand lease
                    ? await SendLeaseAsync(step, id, lease, model)
                    : await SendWriteAsync(step, id, command, model);
                await CheckCommandAsync(step, id, command, outcome, model);
                if (command is not LeaseCommand && outcome.Reason is null && !outcome.Unchanged)
                {
                    await CheckAutosaveAsync(step, id, command, outcome, model);
                    _draftUpdated[(command.Changeset ? "changeset:" : "shared:") + MatchedModel.LocaleCode(command.Locale)] = now;
                    foreach (var locale in outcome.OtherLocales)
                    {
                        _draftUpdated[(command.Changeset ? "changeset:" : "shared:") + locale] = now;
                    }
                }
                _counts[command.Kind] = _counts.GetValueOrDefault(command.Kind) + 1;
                _kinds[command.Kind] = _kinds.GetValueOrDefault(command.Kind) + 1;
                var reason = outcome.Reason ?? "ok";
                _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;
                var layer = (command.Changeset ? "changeset" : "shared") + "|" + reason;
                _layers[layer] = _layers.GetValueOrDefault(layer) + 1;
                _counts[$"{command.Kind}|{(command.Changeset ? "changeset" : "shared")}|{reason}"] = _counts.GetValueOrDefault($"{command.Kind}|{(command.Changeset ? "changeset" : "shared")}|{reason}") + 1;
                if (outcome.LeasedBy > 0)
                {
                    _counts["warning:leasedBy"] = _counts.GetValueOrDefault("warning:leasedBy") + 1;
                }
                if (outcome.OtherLocales.Count > 0)
                {
                    _counts["otherLocales"] = _counts.GetValueOrDefault("otherLocales") + 1;
                }
                if (outcome.Lost.Count > 0)
                {
                    _counts["lost"] = _counts.GetValueOrDefault("lost") + outcome.Lost.Sum(l => l.Texts.Count);
                }
                _revisions.Add(await CheckViewsAsync(id, model, step + 1));
            }
            catch (Exception ex) when (ex is not PropertyFailure)
            {
                throw new PropertyFailure($"Step {step} ({command}) failed: {ex.Message}", ex);
            }
        }
    }

    private async Task<MatchedOutcome> SendWriteAsync(int step, string id, MatchedCommand command, MatchedModel model)
    {
        var outcome = model.Execute(command, blockingLeases, limitedActor);
        var body = Request(command, model);
        var baseRevision = BaseRevision(step, command);
        if (baseRevision is { } revision)
        {
            body["baseRevision"] = revision;
        }
        var path = $"entries/{id}";
        var client = command.Actor switch
        {
            0 => host.Authoring,
            1 => await OtherAsync(),
            _ => await LimitedAsync(),
        };
        if (command is AddLocaleCommand)
        {
            var (addedStatus, addedJson, addedText) = await SendAsync(client, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
            {
                ["locale"] = MatchedModel.LocaleCode(MatchedModel.Fr), ["target"] = "shared",
            });
            if (outcome.Reason is not null)
            {
                if (addedStatus != StatusOf(outcome.Reason) || (string?)addedJson?["reason"] != outcome.Reason)
                {
                    throw new PropertyFailure($"Step {step} ({command}): answered {(int)addedStatus} {(string?)addedJson?["reason"]}; the model says {outcome.Reason}: {addedText}");
                }
                return outcome;
            }
            if ((int)addedStatus != 201)
            {
                throw new PropertyFailure($"Step {step} ({command}): answered {(int)addedStatus}; the model says it succeeds: {addedText}");
            }
            return outcome;
        }
        long replaceRevision = 0;
        if (command is ReplacePartCommand)
        {
            if (_revisions.Count > 0 && _revisions[^1].TryGetValue("shared:fr", out var known))
            {
                replaceRevision = known;
            }
            else
            {
                var (readStatus, readJson, readText) = await SendAsync(client, HttpMethod.Get, $"entries/{id}?locale=fr", null);
                if ((int)readStatus != 200 || readJson?["sys"]?["revision"] is not { } currentRevision)
                {
                    throw new PropertyFailure($"Step {step} ({command}): reading the new language's revision answered {(int)readStatus}: {readText}");
                }
                replaceRevision = (long)currentRevision;
            }
            body = new JsonObject
            {
                ["fields"] = new JsonObject { ["title"] = "Formular" },
                ["baseRevision"] = replaceRevision,
                ["target"] = "shared",
            };
            path = $"entries/{id}/parts/fr";
        }
        var (status, json, text) = command is ReplacePartCommand
            ? await SendAsync(client, HttpMethod.Put, path, body)
            : await SendAsync(client, HttpMethod.Patch, path, body);
        if (outcome.Reason is not null)
        {
            if (status != StatusOf(outcome.Reason) || (string?)json?["reason"] != outcome.Reason)
            {
                throw new PropertyFailure($"Step {step} ({command}): answered {(int)status} {(string?)json?["reason"]}; the model says {outcome.Reason}: {text}");
            }
            if (outcome.Reason == "missingPermission" && outcome.RefusedLocales.Count > 0)
            {
                var detail = (string?)json?["detail"] ?? "";
                foreach (var locale in outcome.RefusedLocales)
                {
                    if (!detail.Contains($"'{locale}'", StringComparison.Ordinal))
                    {
                        throw new PropertyFailure($"Step {step} ({command}): the refusal doesn't name '{locale}': {text}");
                    }
                }
            }
            return outcome;
        }
        if ((int)status is < 200 or >= 300)
        {
            throw new PropertyFailure($"Step {step} ({command}): answered {(int)status}; the model says it succeeds: {text}");
        }
        if ((bool?)json?["unchanged"] != outcome.Unchanged)
        {
            throw new PropertyFailure($"Step {step} ({command}): answered unchanged {(bool?)json?["unchanged"]}; the model says {outcome.Unchanged}: {text}");
        }
        var actual = json?["otherLocales"]?.AsArray().Select(i => (string)i!["locale"]!).ToList() ?? [];
        if (!actual.SequenceEqual(outcome.OtherLocales, StringComparer.Ordinal))
        {
            throw new PropertyFailure($"Step {step} ({command}): otherLocales [{string.Join(", ", actual)}]; the model says [{string.Join(", ", outcome.OtherLocales)}]: {text}");
        }
        foreach (var changed in json?["otherLocales"]?.AsArray() ?? [])
        {
            if ((long?)changed!["revision"] is not > 0)
            {
                throw new PropertyFailure($"Step {step} ({command}): an other language has no new revision: {text}");
            }
        }
        var leased = (json?["warnings"]?.AsArray() ?? []).Count(w => (string?)w!["code"] == "leasedBy");
        if (leased != outcome.LeasedBy)
        {
            throw new PropertyFailure($"Step {step} ({command}): has {leased} leasedBy warnings; the model says {outcome.LeasedBy}: {text}");
        }
        return outcome;
    }

    private async Task<MatchedOutcome> SendLeaseAsync(int step, string id, LeaseCommand command, MatchedModel model)
    {
        var outcome = model.Execute(command, blockingLeases, limitedActor);
        var body = new JsonObject
        {
            ["locale"] = MatchedModel.LocaleCode(command.Locale),
        };
        if (command.Take)
        {
            body["takeOver"] = true;
        }
        if (command.Changeset)
        {
            body["changeset"] = _changeset!;
        }
        else
        {
            body["target"] = "shared";
        }
        var client = command.Actor switch
        {
            0 => host.Authoring,
            1 => await OtherAsync(),
            _ => await LimitedAsync(),
        };
        var (status, _, text) = await SendAsync(client, HttpMethod.Post, $"entries/{id}/leases" + (command.Take ? "" : "/release"), body);
        if ((int)status != 200)
        {
            throw new PropertyFailure($"Step {step} ({command}): lease answered {(int)status}: {text}");
        }
        return outcome;
    }

    private long? BaseRevision(int step, MatchedCommand command)
    {
        if (command.BaseAgo <= 0)
        {
            return null;
        }
        var baseStep = Math.Max(0, step - command.BaseAgo);
        var key = (command.Changeset ? "changeset:" : "shared:") + MatchedModel.LocaleCode(command.Locale);
        return _revisions[baseStep].TryGetValue(key, out var revision) ? revision : 0;
    }

    private async Task CheckCommandAsync(int step, string id, MatchedCommand command, MatchedOutcome outcome, MatchedModel model)
    {
        if (outcome.Reason is not null || outcome.Lost.Count == 0)
        {
            return;
        }
        await CheckHistoryAsync(step, id, outcome.Lost);
    }

    private async Task CheckHistoryAsync(int step, string id, IEnumerable<LostTexts> lost)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(CancellationToken.None);
        foreach (var entry in lost)
        {
            Guid? layer = entry.Changeset ? Guid.Parse(_changeset!) : null;
            var locale = MatchedModel.LocaleCode(entry.Locale);
            var versions = await session.Content.ListVersionsAsync(Guid.Parse(id), locale, null, layer, null, 500, CancellationToken.None);
            IReadOnlyList<VersionRow> full = versions.Count == 0 ? [] : await session.Content.GetVersionsAsync([.. versions.Select(v => v.Id)], CancellationToken.None);
            foreach (var text in entry.Texts)
            {
                if (!full.Any(v => ContainsString(v.Data, text)))
                {
                    throw new PropertyFailure($"Step {step}: the lost '{locale}' {(entry.Changeset ? "changeset" : "shared")} text '{text}' isn't in any version ({full.Count} versions).");
                }
            }
        }
    }

    private static bool ContainsString(JsonNode? node, string text) => node switch
    {
        JsonObject obj => obj.Any(p => ContainsString(p.Value, text)),
        JsonArray array => array.Any(i => ContainsString(i, text)),
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String => value.GetValue<string>() == text,
        _ => false,
    };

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
        var en = MatchedModel.FieldsJson(model.Published[MatchedModel.En]);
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
        var nb = MatchedModel.FieldsJson(model.Published[MatchedModel.Nb]);
        nb["title"] = "Skjema";
        var addedNb = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared", ["fields"] = nb,
        });
        if ((int)addedNb.Status != 201)
        {
            throw new PropertyFailure($"Adding nb answered {(int)addedNb.Status}: {addedNb.Text}");
        }
        var de = MatchedModel.FieldsJson(model.SharedView(MatchedModel.De));
        de["title"] = "Formular";
        var addedDe = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "de", ["target"] = "shared", ["fields"] = de,
        });
        if ((int)addedDe.Status != 201)
        {
            throw new PropertyFailure($"Adding de answered {(int)addedDe.Status}: {addedDe.Text}");
        }
        var published = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray("en", "nb") });
        if ((int)published.Status != 200)
        {
            throw new PropertyFailure($"Publishing en and nb answered {(int)published.Status}: {published.Text}");
        }
        var unpublish = await SendAsync(host.Authoring, HttpMethod.Post, $"entries/{id}/unpublish", new JsonObject
        {
            ["changeset"] = _changeset!, ["locales"] = new JsonArray("nb"),
        });
        if ((int)unpublish.Status != 200)
        {
            throw new PropertyFailure($"Recording the changeset's unpublish of nb answered {(int)unpublish.Status}: {unpublish.Text}");
        }
        return id;
    }

    private JsonObject Request(MatchedCommand command, MatchedModel model)
    {
        var body = new JsonObject { ["locale"] = MatchedModel.LocaleCode(command.Locale) };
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
            case OuterOpKeylessNested outer:
            {
                body["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "insert", ["path"] = "inputs", ["value"] = new JsonObject
                    {
                        ["key"] = outer.Key,
                        ["type"] = "formInput",
                        ["fields"] = new JsonObject { ["label"] = outer.Label, ["name"] = outer.Name },
                    },
                });
                var set = model.SetBodyFor(command);
                if (set.Count > 0)
                {
                    body["set"] = set;
                }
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
            case SetExtra extra:
                body["set"] = new JsonObject
                {
                    ["inputs[k:" + extra.ItemKey + "].extra"] = extra.Clear
                        ? null
                        : new JsonObject
                        {
                            ["key"] = "x" + extra.ItemKey,
                            ["type"] = "formExtra",
                            ["fields"] = new JsonObject { ["note"] = extra.Note, ["code"] = extra.Code },
                        },
                };
                break;
            case SetDetail detail:
                body["set"] = new JsonObject
                {
                    ["inputs[k:" + detail.ItemKey + "].detail"] = detail.Clear
                        ? null
                        : new JsonObject { ["value"] = detail.Value, ["text"] = detail.Text },
                };
                break;
            case SetFixed fixedList:
                body["set"] = new JsonObject
                {
                    ["inputs[k:" + fixedList.ItemKey + "].fixed"] = new JsonArray([.. fixedList.Items.Select(c => (JsonNode?)new JsonObject
                    {
                        ["key"] = c.Key,
                        ["fields"] = new JsonObject { ["value"] = c.Value, ["text"] = c.Text },
                    })]),
                };
                break;
            case ChangeType change:
                body["set"] = new JsonObject
                {
                    ["inputs[k:" + change.ItemKey + "]"] = new JsonObject
                    {
                        ["type"] = "formNote",
                        ["fields"] = new JsonObject { ["text"] = change.Text, ["code"] = change.Code },
                    },
                };
                break;
            case MoveOptionCase:
            case ResendKeys:
            case MoveOptionToNewChild:
            case MoveExtraToNewInput:
            case WholeListWithPath:
                body["set"] = model.SetBodyFor(command);
                break;
        }
        return body;
    }

    private async Task<Dictionary<string, long>> CheckViewsAsync(string id, MatchedModel model, int commandCount)
    {
        var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
        var sharedKeys = new List<(int Locale, List<string?> Keys)>();
        for (var locale = 0; locale < MatchedModel.LocaleCodes.Length; locale++)
        {
            if (!model.SharedExists(locale))
            {
                continue;
            }
            var url = $"entries/{id}?locale={MatchedModel.LocaleCode(locale)}";
            var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
            if ((int)status != 200)
            {
                throw new PropertyFailure($"Reading {url} answered {(int)status}: {text}");
            }
            revisions["shared:" + MatchedModel.LocaleCode(locale)] = (long)json!["sys"]!["revision"]!;
            var expected = model.SharedView(locale);
            CheckFields(json!, expected, $"shared {MatchedModel.LocaleCode(locale)}");
            sharedKeys.Add((locale, [.. json!["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])]));
        }
        if (sharedKeys.Count > 1 && sharedKeys.Any(k => !k.Keys.SequenceEqual(sharedKeys[0].Keys)))
        {
            throw new PropertyFailure($"shared languages differ in item keys: {string.Join(", ", sharedKeys.Select(k => $"{MatchedModel.LocaleCode(k.Locale)} [{string.Join(", ", k.Keys)}]"))}.");
        }
        var drafted = await ChangesetDraftedLocalesAsync(id);
        var shapes = new List<(int Locale, string Shape)>();
        foreach (var locale in new[] { MatchedModel.En, MatchedModel.Nb, MatchedModel.De, MatchedModel.Fr })
        {
            var expected = model.View(true, locale);
            if (expected is null && !drafted.Contains(locale))
            {
                continue;
            }
            if (expected is null)
            {
                throw new PropertyFailure($"changeset has a '{MatchedModel.LocaleCode(locale)}' draft that the model does not have.");
            }
            var url = $"entries/{id}?locale={MatchedModel.LocaleCode(locale)}&changeset={_changeset}";
            var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, url, null);
            if ((int)status != 200)
            {
                throw new PropertyFailure($"Reading {url} answered {(int)status}: {text}");
            }
            revisions["changeset:" + MatchedModel.LocaleCode(locale)] = (long)json!["sys"]!["revision"]!;
            CheckFields(json!, expected, $"changeset {MatchedModel.LocaleCode(locale)}");
            if (drafted.Contains(locale))
            {
                shapes.Add((locale, MatchedListInvariant.Shape(json)));
            }
        }
        await EnsurePublishedAsync(id);
        for (var i = 0; i < shapes.Count; i++)
        {
            for (var j = i + 1; j < shapes.Count; j++)
            {
                if (shapes[i].Shape != shapes[j].Shape && BaseShape(shapes[i].Locale) == BaseShape(shapes[j].Locale))
                {
                    throw new PropertyFailure($"changeset languages differ in items or invariant values while their published versions agree: {MatchedModel.LocaleCode(shapes[i].Locale)}: {shapes[i].Shape} | {MatchedModel.LocaleCode(shapes[j].Locale)}: {shapes[j].Shape}");
                }
            }
        }
        return revisions;
    }

    private async Task EnsurePublishedAsync(string id)
    {
        if (_publishedViews.Count > 0)
        {
            return;
        }
        for (var locale = 0; locale < MatchedModel.LocaleCodes.Length; locale++)
        {
            var code = MatchedModel.LocaleCode(locale);
            var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}/versions?locale={code}&kind=published&limit=1", null);
            if ((int)status != 200)
            {
                throw new PropertyFailure($"Reading published versions of {code} answered {(int)status}: {text}");
            }
            if (json?["items"] is not JsonArray items || items.Count == 0)
            {
                _publishedViews[locale] = null;
                continue;
            }
            var versionId = (string)items[0]!["id"]!;
            var (versionStatus, versionJson, versionText) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}/versions/{versionId}", null);
            if ((int)versionStatus != 200)
            {
                throw new PropertyFailure($"Reading published version {versionId} answered {(int)versionStatus}: {versionText}");
            }
            _publishedViews[locale] = versionJson!.AsObject();
        }
    }

    private string BaseShape(int locale)
    {
        if (_publishedViews.TryGetValue(locale, out var own) && own is not null)
        {
            return MatchedListInvariant.Shape(own);
        }
        for (var l = 0; l < MatchedModel.LocaleCodes.Length; l++)
        {
            if (_publishedViews.TryGetValue(l, out var live) && live is not null)
            {
                return MatchedListInvariant.Shape(live);
            }
        }
        return "";
    }

    private async Task<HashSet<int>> ChangesetDraftedLocalesAsync(string id)
    {
        var (status, json, text) = await SendAsync(host.Authoring, HttpMethod.Get, $"entries/{id}/drafts", null);
        if ((int)status != 200)
        {
            throw new PropertyFailure($"Reading drafts answered {(int)status}: {text}");
        }
        var result = new HashSet<int>();
        foreach (var item in json?["items"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            if ((string?)item["changeset"]?["id"] == _changeset && (string?)item["locale"] is { } locale)
            {
                var index = Array.IndexOf(MatchedModel.LocaleCodes, locale);
                if (index >= 0)
                {
                    result.Add(index);
                }
            }
        }
        return result;
    }

    private async Task CheckAutosaveAsync(int step, string id, MatchedCommand command, MatchedOutcome outcome, MatchedModel model)
    {
        var keys = new List<string> { (command.Changeset ? "changeset:" : "shared:") + MatchedModel.LocaleCode(command.Locale) };
        keys.AddRange(outcome.OtherLocales.Select(l => (command.Changeset ? "changeset:" : "shared:") + l));
        var storage = host.Services.GetRequiredService<IStorage>();
        foreach (var key in keys)
        {
            if (!_draftUpdated.TryGetValue(key, out var expectedTime) || !model.PendingBefore.Contains(key))
            {
                continue;
            }
            var changeset = key.StartsWith("changeset:", StringComparison.Ordinal);
            var locale = key[(key.IndexOf(':') + 1)..];
            await using var session = await storage.BeginAsync(CancellationToken.None);
            var latest = await session.Content.GetLatestCheckpointAsync(Guid.Parse(id), locale, changeset ? Guid.Parse(_changeset!) : null, CancellationToken.None);
            if (latest is null)
            {
                throw new PropertyFailure($"Step {step}: no checkpoint was written for '{key}' before the write.");
            }
            if (latest.CreatedAt != expectedTime)
            {
                throw new PropertyFailure($"Step {step}: the latest checkpoint for '{key}' is at {latest.CreatedAt:O}; the draft was last written at {expectedTime:O}.");
            }
            if (!model.BeforeViews.TryGetValue(key, out var before))
            {
                throw new PropertyFailure($"Step {step}: the model has no before view for '{key}'.");
            }
            CheckFields(new JsonObject { ["fields"] = latest.Data.DeepClone() }, before, $"step {step} checkpoint {key}", ignoreSys: true);
        }
    }

    private static void CheckFields(JsonNode entry, FieldsModel expected, string where, bool ignoreSys = false)
    {
        if ((string?)entry["fields"]!["summary"] != expected.Summary)
        {
            throw new PropertyFailure($"{where} summary is {(string?)entry["fields"]!["summary"] ?? "null"}; the model says {expected.Summary ?? "null"}.");
        }
        var expectedFields = MatchedModel.FieldsJson(expected);
        var actual = entry["fields"]!["inputs"]!;
        var model = expectedFields["inputs"]!;
        if (ignoreSys)
        {
            actual = WithoutSys(actual)!;
            model = WithoutSys(model)!;
        }
        if (MatchedModel.Canon(actual) != MatchedModel.Canon(model))
        {
            throw new PropertyFailure($"{where} inputs differ from the model.\nactual: {entry["fields"]!["inputs"]!.ToJsonString()}\nmodel:  {expectedFields["inputs"]!.ToJsonString()}");
        }
    }

    private static JsonNode? WithoutSys(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Where(p => p.Key != "sys").Select(p => KeyValuePair.Create(p.Key, WithoutSys(p.Value)))),
        JsonArray array => new JsonArray([.. array.Select(WithoutSys)]),
        _ => node?.DeepClone(),
    };

    private async Task<HttpClient> OtherAsync()
    {
        // Each step advances the host clock 11 minutes; a token lasts 90 days.
        if (_other is null || host.Clock.GetUtcNow() - _otherIssuedAt > TimeSpan.FromDays(80))
        {
            _other?.Dispose();
            _other = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(OtherWriter, "Kari", ["content:read", "content:write"], CancellationToken.None));
            _otherIssuedAt = host.Clock.GetUtcNow();
        }
        return _other;
    }

    private async Task<HttpClient> LimitedAsync()
    {
        if (_limited is null || host.Clock.GetUtcNow() - _limitedIssuedAt > TimeSpan.FromDays(80))
        {
            _limited?.Dispose();
            _limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(LimitedWriter, "Limited", ["content:read", "content:write"], CancellationToken.None));
            _limitedIssuedAt = host.Clock.GetUtcNow();
        }
        return _limited;
    }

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
        "badPath" or "badInput" or "unknownField" => HttpStatusCode.BadRequest,
        "component" => HttpStatusCode.NotFound,
        "fieldInvalid" => HttpStatusCode.UnprocessableEntity,
        "fieldConflict" or "variantExists" => HttpStatusCode.Conflict,
        _ => HttpStatusCode.Forbidden,
    };

    public void AssertCoverage(int iterations)
    {
        if (iterations < 300)
        {
            return;
        }
        string[] kinds =
        [
            "set-Summary", "set-Summary-unset", "set-Label", "set-Label-unset", "set-Name", "set-Name-unset",
            "set-OptionValue", "set-OptionValue-unset", "set-OptionText", "set-OptionText-unset",
            "set-ChoiceValue", "set-ChoiceValue-unset", "set-ChoiceText", "set-ChoiceText-unset",
            "insert-input", "remove-input", "move-input", "insert-option", "move-option", "remove-option",
            "insert-choice", "move-choice", "remove-choice", "set-whole", "set-extra", "clear-extra",
            "set-detail", "clear-detail", "set-fixed", "change-type", "lease", "release-lease", "add-locale", "replace-part",
            "move-option-0", "move-option-1", "move-option-2", "move-option-3", "set-nested-list-keyless", "resend-list-keyless",
            "insert-input-keyless-options", "whole-list-with-path", "move-option-to-new-child", "move-extra-to-new-input",
        ];
        var missing = kinds.Where(k => !_kinds.ContainsKey(k)).ToList();
        if (missing.Count > 0)
        {
            throw new PropertyFailure($"The long property run never reached command kinds: {string.Join(", ", missing)}.");
        }
        string[] required = blockingLeases
            ? ["ok", "badPath", "badInput", "component", "fieldInvalid", "fieldConflict", "missingPermission", "draftLeased"]
            : ["ok", "badPath", "badInput", "component", "fieldInvalid", "fieldConflict", "missingPermission"];
        var missingReasons = required.Where(r => !_reasons.ContainsKey(r)).ToList();
        if (missingReasons.Count > 0)
        {
            throw new PropertyFailure($"The long property run never reached outcomes: {string.Join(", ", missingReasons)}.");
        }
        if (!blockingLeases && (!_counts.ContainsKey("warning:leasedBy") || !_counts.ContainsKey("otherLocales") || !_counts.ContainsKey("lost")))
        {
            throw new PropertyFailure("The long property run never reached leasedBy warnings, otherLocales, or lost texts in history.");
        }
        if (blockingLeases && _counts.ContainsKey("warning:leasedBy"))
        {
            throw new PropertyFailure("A blocking lease run produced leasedBy warnings.");
        }
    }
}

/// <summary>The test model with de added to the docs site's locales, for three-language matched-list programs.</summary>
internal sealed class ThreeLocaleModel : IContentModel
{
    private static readonly AsyncLocal<ContentModel?> Current = new();

    public static ContentModel Model => Current.Value ?? TestModel.TestModel.Model;

    public static void Use(bool deFirst = false)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        var site = (JsonObject)manifest["sites"]!.AsArray().Single(s => (string?)s!["id"] == "docs")!;
        site["locales"] = deFirst ? new JsonArray("de", "en", "nb", "fr") : new JsonArray("en", "nb", "de", "fr");
        if (deFirst)
        {
            site["defaultLocale"] = "de";
        }
        var types = manifest["types"]!.AsArray().Select(t => t!.DeepClone()).OrderBy(t => (string)t["key"]!, StringComparer.Ordinal).ToArray();
        manifest["types"] = new JsonArray(types);
        var hash = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToJsonString())));
        manifest["hash"] = hash;
        Current.Value = new ContentModel(manifest.ToJsonString(), hash, TestModel.TestModel.Model.Types, TestModel.TestModel.Model.Sites);
    }

    /// <summary>A site as the edited manifest declares it.</summary>
    public static SiteDefinition Site(string id) => ContentSchema.Parse(Model.ManifestJson).FindSite(id)!;

    internal sealed class Main : ISite
    {
        public static SiteDefinition Definition => Site("main");
    }

    internal sealed class Docs : ISite
    {
        public static SiteDefinition Definition => Site("docs");
    }
}
