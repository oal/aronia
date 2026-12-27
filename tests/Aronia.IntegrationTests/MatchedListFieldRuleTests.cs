using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Search;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// Matched-list items with fields that carry rules beyond texts (issue 826 review): a field needing a permission, a
/// retired field, personal data and a visibility field. Covers carries, removals with checkpoints, new items and who may
/// write them, plus the draft search index for the language carried to.
/// </summary>
public sealed class MatchedListFieldRuleTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Input(string key, string label, string? name, string? secret = null, string? contact = null, string? member = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name,
            ["secret"] = secret,
            ["contact"] = contact,
            ["memberNote"] = member,
        },
    };

    private static Task<AroniaTestHost> StartAsync()
    {
        EditedModel.Use(m =>
        {
            var fields = SchemaPlanTests.Type(m, "formInput")["fields"]!.AsArray();
            var label = fields.Single(f => (string?)f!["key"] == "label")!;
            JsonObject Added(string key)
            {
                var field = (JsonObject)label.DeepClone();
                field["key"] = key;
                field["required"] = false;
                field["nullable"] = true;
                field["default"] = null;
                return field;
            }
            var contact = Added("contact");
            contact["personalData"] = true;
            fields.Add((JsonNode)contact);
            var member = Added("memberNote");
            member["visibility"] = new JsonArray("members");
            fields.Add((JsonNode)member);
        });
        return EditedModel.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:seo:0"] = "SeoPermission",
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:1"] = "seo",
            ["Aronia:Access:Roles:hooks:0"] = "content.read",
            ["Aronia:Access:Roles:hooks:1"] = "webhooks.manage",
        });
    }

    private static async Task<string> FormAsync(AroniaTestHost host)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en", "inv-a", "Secret en", "Contact en", "Member en")),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Skjema",
                ["inputs"] = new JsonArray(Input("a", "A nb", "inv-a", "Secret nb", "Contact nb", "Member nb")),
            },
        })).Expect(HttpStatusCode.Created);
        // A retired field can't be written through the API: put its stored values in place as an older model wrote them.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        foreach (var (locale, legacy) in new[] { ("en", "Legacy en"), ("nb", "Legacy nb") })
        {
            var draft = (await session.Content.GetSharedDraftsAsync(Guid.Parse(id), Ct)).Single(d => d.Locale == locale);
            var data = (JsonObject)draft.Data.DeepClone();
            data["inputs"]![0]!["fields"]!["legacy"] = legacy;
            await session.Content.SaveDraftAsync(draft with { Data = data }, Ct);
        }
        await session.CommitAsync(Ct);
        return id;
    }

    private static IEnumerable<JsonNode> Strings(JsonNode? node) => node switch
    {
        JsonObject obj => obj.SelectMany(p => Strings(p.Value)),
        JsonArray array => array.SelectMany(Strings),
        JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String => [value],
        _ => [],
    };

    private static async Task<bool> CheckpointHasAsync(AroniaTestHost host, string id, string locale, string text)
    {
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        var versions = await session.Content.ListVersionsAsync(Guid.Parse(id), locale, "checkpoint", Guid.Empty, null, 200, Ct);
        var full = versions.Count == 0 ? [] : await session.Content.GetVersionsAsync([.. versions.Select(v => v.Id)], Ct);
        return full.Any(v => Strings(v.Data).Any(s => (string?)s == text));
    }

    [Fact]
    public async Task Permission_retired_personal_and_visible_fields_carry_and_their_removal_is_checkpointed()
    {
        await using var host = await StartAsync();
        var id = await FormAsync(host);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        // A reader without the members group doesn't get the visible field on the published document; a member does.
        var publicRead = (await host.Query.GetJson($"entries/{id}?site=docs&locale=nb")).Expect(HttpStatusCode.OK);
        Assert.DoesNotContain("Member nb", await publicRead.Response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        var readToken = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "read", ["name"] = "Front end", ["site"] = "docs", ["groups"] = new JsonArray("members"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        var member = (await host.Query.GetJson($"entries/{id}?site=docs&locale=nb", r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readToken);
            r.Headers.TryAddWithoutValidation("Aronia-Visitor-Groups", "members");
        })).Expect(HttpStatusCode.OK);
        Assert.Contains("Member nb", await member.Response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        // Draft search indexes personal data but never a field with a visibility.
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var personal = (await host.Authoring.GetJson("entries/search?q=Contact%20nb&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(personal["items"]!.AsArray(), i => (string?)i!["entry"]!["id"] == id);
        var hidden = (await host.Authoring.GetJson("entries/search?q=Member%20nb&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(hidden["items"]!.AsArray(), i => (string?)i!["entry"]!["id"] == id);

        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, "Kari", ["content:read", "content:write"], Ct));
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, "Ola", ["content:read", "content:write"], Ct));

        // Without the field's permission Kari can't change the secret or add an item with one, but can add one without.
        (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].secret"] = "Changed secret" },
        })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "inputs",
                ["value"] = new JsonObject { ["key"] = "b", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "B en", ["name"] = "inv-b", ["secret"] = "Secret b" } },
            }),
        })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "inputs",
                ["value"] = new JsonObject { ["key"] = "b", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "B en", ["name"] = "inv-b" } },
            }),
        })).Expect(HttpStatusCode.OK);
        var nbAfterKari = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        var nbB = nbAfterKari["fields"]!["inputs"]!.AsArray().Single(i => (string?)i!["key"] == "b")!;
        Assert.Equal((null, "inv-b", null, null, null), ((string?)nbB["fields"]!["label"], (string?)nbB["fields"]!["name"],
            (string?)nbB["fields"]!["secret"], (string?)nbB["fields"]!["contact"], (string?)nbB["fields"]!["memberNote"]));

        // Ola has the permission: the secret changes in en only, and other language's own values stay.
        (await ola.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].secret"] = "Ola secret" },
        })).Expect(HttpStatusCode.OK);
        var nbAfterOla = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        var nbA = nbAfterOla["fields"]!["inputs"]!.AsArray().Single(i => (string?)i!["key"] == "a")!;
        Assert.Equal(("Secret nb", "Contact nb", "Member nb", "Legacy nb"), ((string?)nbA["fields"]!["secret"], (string?)nbA["fields"]!["contact"],
            (string?)nbA["fields"]!["memberNote"], (string?)nbA["fields"]!["legacy"]));

        // Nobody can change a retired field.
        (await ola.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].legacy"] = "Changed legacy" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:a].label"] = "A en changed" },
        })).Expect(HttpStatusCode.OK);
        var enA = (await host.Authoring.GetJson($"entries/{id}?locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!["inputs"]!.AsArray()
            .Single(i => (string?)i!["key"] == "a")!;
        Assert.Equal("Legacy en", (string?)enA["fields"]!["legacy"]);

        // New items in the other language get defaults for the restricted fields, even one Ola writes in the writer language.
        (await ola.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "inputs",
                ["value"] = Input("c", "C en", "inv-c", "Secret c", "Contact c", "Member c"),
            }),
        })).Expect(HttpStatusCode.OK);
        var nbC = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!["inputs"]!.AsArray()
            .Single(i => (string?)i!["key"] == "c")!;
        Assert.Equal((null, "inv-c", null, null, null, null), ((string?)nbC["fields"]!["label"], (string?)nbC["fields"]!["name"],
            (string?)nbC["fields"]!["secret"], (string?)nbC["fields"]!["contact"], (string?)nbC["fields"]!["memberNote"], (string?)nbC["fields"]!["legacy"]));

        // Removing the item loses every restricted text in both languages; each is checkpointed.
        (await kari.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }),
        })).Expect(HttpStatusCode.OK);
        foreach (var (locale, texts) in new[]
        {
            ("en", new[] { "A en changed", "Ola secret", "Contact en", "Member en", "Legacy en" }),
            ("nb", new[] { "A nb", "Secret nb", "Contact nb", "Member nb", "Legacy nb" }),
        })
        {
            foreach (var text in texts)
            {
                Assert.True(await CheckpointHasAsync(host, id, locale, text), $"a '{locale}' checkpoint holds the removed text '{text}'");
            }
        }
    }

    [Fact]
    public async Task A_webhook_document_for_the_carried_language_has_its_items_and_omits_fields_the_reader_lacks()
    {
        await using var host = await StartAsync();
        var id = await FormAsync(host);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var service = (string)(await host.Authoring.PostJson("tokens", new JsonObject
        {
            ["kind"] = "service", ["name"] = "Hooks", ["roles"] = new JsonArray("hooks"), ["scopes"] = new JsonArray("admin", "content:read"),
        })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var hooks = host.CreateAuthoringClient(service);
        // A service with content.read but no SeoPermission and no members group.
        var webhook = (string)(await hooks.PostJson("webhooks", new JsonObject
        {
            ["name"] = "drafts", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new JsonArray("entry.draftSaved"),
            ["types"] = new JsonArray("form"), ["include"] = "document", ["select"] = "title,inputs",
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "inputs",
                ["value"] = Input("b", "Search B en", "inv-b", "Secret b", "Contact b", "Member b"),
            }),
        })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        await host.WaitForEventsAsync(Ct);
        var dispatcher = host.Services.GetRequiredService<WebhookDispatcher>();
        List<JsonObject> deliveries = [];
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            await dispatcher.RunAsync(Ct);
            deliveries = (await host.Authoring.GetJson($"webhooks/{webhook}/deliveries?payloads=true&limit=50")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .Select(d => (JsonObject)d!).ToList();
            if (deliveries.Any(d => d["payload"]!["data"] is JsonObject data && (string?)data["entryId"] == id && (string?)data["locale"] == "nb"))
            {
                break;
            }
            Assert.True(DateTime.UtcNow < deadline, "the carried language's webhook delivery is dispatched");
            await Task.Delay(100, Ct);
        }
        var delivery = deliveries.First(d => d["payload"]!["data"] is JsonObject data && (string?)data["entryId"] == id && (string?)data["locale"] == "nb");
        var document = delivery["payload"]!["data"]!["document"]!.AsObject();
        var inputs = document["body"]!["fields"]!["inputs"]!.AsArray();
        Assert.Equal(["a", "b"], inputs.Select(i => (string?)i!["key"]));
        // A webhook reads as an authoring actor, so the visibility field reaches it; the field needing a permission it lacks doesn't.
        Assert.Contains("Member nb", document.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Secret nb", document.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Draft_search_in_the_carried_language_follows_the_carried_removal()
    {
        await using var host = await Hosts.StartAsync();
        var setup = await CreateAsync(host);
        var id = (string)setup["id"]!;
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var before = (await host.Authoring.GetJson("entries/search?q=Alpha&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(before["items"]!.AsArray(), i => (string?)i!["entry"]!["id"] == id);

        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "a" }),
        })).Expect(HttpStatusCode.OK);
        await host.WaitForEventsAsync(Ct);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var after = (await host.Authoring.GetJson("entries/search?q=Alpha&locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain(after["items"]!.AsArray(), i => (string?)i!["entry"]!["id"] == id);
    }

    private static async Task<JsonObject> CreateAsync(AroniaTestHost host)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(new JsonObject { ["key"] = "a", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "Alpha en", ["name"] = "inv-a" } }),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Skjema",
                ["inputs"] = new JsonArray(new JsonObject { ["key"] = "a", ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = "Alpha nb", ["name"] = "inv-a" } }),
            },
        })).Expect(HttpStatusCode.Created);
        return new JsonObject { ["id"] = id };
    }
}
