using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// <c>refNotLive</c> (docs/spec/03-content-model.md#references): publishing says which optional references will lead nowhere, in every
/// answer about a publish. Required ones are refused (<see cref="PublishTogetherTests"/>).
/// </summary>
public sealed class ReferenceNotLiveTests
{
    private static List<(string? Entry, string? Path, string? Target, string Locales)> NotLive(JsonNode answer) =>
        [.. answer["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "refNotLive")
            .Select(w => ((string?)w!["entry"], (string?)w["path"], (string?)w["target"], string.Join(",", JsonAssert.Strings(w["locales"]))))];

    private static async Task<JsonNode> EditAsync(AroniaTestHost host, string entry, JsonObject set, string? locale = null, string? changeset = null)
    {
        var body = new JsonObject { ["set"] = set };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return (await host.Authoring.PatchJson($"entries/{entry}{(locale is null ? "" : $"?locale={locale}")}", body)).Expect(HttpStatusCode.OK).Json;
    }

    private static async Task<string> ChangesetAsync(AroniaTestHost host) =>
        (string)((await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Pictures" })).Expect(HttpStatusCode.Created).Json["id"])!;

    private static async Task<JsonNode> PublishAsync(AroniaTestHost host, string entry, bool dryRun = false, params string[] with) =>
        (await host.Authoring.PostJson($"entries/{entry}/publish{(dryRun ? "?dryRun=true" : "")}",
            with.Length == 0 ? [] : new JsonObject { ["with"] = new JsonArray([.. with.Select(w => (JsonNode)w)]) })).Expect(HttpStatusCode.OK).Json;

    [Fact]
    public async Task A_publish_and_its_dry_run_name_each_optional_reference_that_wont_be_live()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var related = await Entries.CreateAsync(host, Entries.Article("related", "Related", author, parent: root));
        var tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Ridge" } });
        var article = await Entries.CreateAsync(host, Entries.Article("walk", "Walk", author, parent: root, extra: new JsonObject
        {
            ["related"] = related,
            ["tags"] = new JsonArray(tag),
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = related },
            ["body"] = new JsonObject
            {
                ["type"] = "doc",
                ["attrs"] = new JsonObject { ["schemaVersion"] = 1 },
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "paragraph",
                    ["content"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = "Read on",
                        ["marks"] = new JsonArray(new JsonObject { ["type"] = "link", ["attrs"] = new JsonObject { ["kind"] = "internal", ["ref"] = related } }),
                    }),
                }),
            },
            ["feature"] = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Up", ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = related } } },
        }));

        var dry = NotLive(await PublishAsync(host, article, dryRun: true));
        Assert.Equal([(article, "/fields/callToAction/ref", related, "en"), (article, "/fields/feature/fields/callToAction/ref", related, "en"),
            (article, "/fields/related", related, "en"), (article, "/fields/tags/0", tag, "en")], dry.Where(w => !w.Path!.StartsWith("/fields/body/", StringComparison.Ordinal)).OrderBy(w => w.Path, StringComparer.Ordinal));
        Assert.Equal((article, related), Assert.Single(dry, w => w.Path!.StartsWith("/fields/body/", StringComparison.Ordinal)) is var text ? (text.Entry, text.Target) : default);

        // One that goes live with it needs no word; its own references are judged too.
        Assert.Equal([tag], NotLive(await PublishAsync(host, article, dryRun: true, related)).Select(w => w.Target));
        Assert.Equal([tag], NotLive(await PublishAsync(host, article, dryRun: false, related)).Select(w => w.Target));
        await PublishAsync(host, tag);
        await EditAsync(host, article, new JsonObject { ["heading"] = "A walk" });
        Assert.Empty(NotLive(await PublishAsync(host, article)));

        // One taken down or deleted is as absent as one that never was live.
        (await host.Authoring.PostJson($"entries/{tag}/unpublish")).Expect(HttpStatusCode.OK);
        await EditAsync(host, article, new JsonObject { ["publishedOn"] = "2027-03-02" });
        Assert.Equal([(article, "/fields/tags/0", tag, "en")], NotLive(await PublishAsync(host, article)));
    }

    [Fact]
    public async Task Only_the_published_parts_speak_and_in_the_languages_the_target_is_missing_in()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        await PublishAsync(host, root);
        var related = await Entries.CreateAndPublishAsync(host, Entries.Article("relatert", "Relatert", author, parent: root, locale: "nb"));
        var hidden = await Entries.CreateAsync(host, Entries.Article("hidden", "Hidden", author, parent: root));
        var article = await Entries.CreateAsync(host, Entries.Article("walk", "Walk", author, parent: root, extra: new JsonObject
        {
            ["callToAction"] = new JsonObject { ["kind"] = "internal", ["ref"] = hidden },
        }));
        Assert.Equal([(article, "/fields/callToAction/ref", hidden, "en")], NotLive(await PublishAsync(host, article)));
        (await host.Authoring.PostJson($"entries/{article}/locales", new JsonObject { ["locale"] = "nb" })).Expect(HttpStatusCode.Created);
        await EditAsync(host, article, new JsonObject { ["heading"] = "Tur", ["slug"] = "tur" }, locale: "nb");

        // The Norwegian part has no link of its own, and the shared part isn't published.
        Assert.Empty(NotLive(await PublishAsync(host, article)));
        // The shared part is live in both, and what it refers to in Norwegian only, which English doesn't fall back to.
        await EditAsync(host, article, new JsonObject { ["related"] = related });
        Assert.Equal([(article, "/fields/related", related, "en")], NotLive(await PublishAsync(host, article)));
    }

    [Fact]
    public async Task A_changeset_says_it_when_it_is_validated_reviewed_approved_scheduled_and_published()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var related = await Entries.CreateAsync(host, Entries.Article("related", "Related", author, parent: root));
        var changeset = await ChangesetAsync(host);
        await EditAsync(host, root, new JsonObject { ["related"] = related }, changeset: changeset);
        List<(string?, string?, string?, string)> expected = [(root, "/fields/related", related, "en")];

        var validated = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)validated["valid"]!);
        Assert.Equal(expected, NotLive(validated));

        var at = host.Clock.GetUtcNow().AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, NotLive((await host.Authoring.PostJson($"changesets/{changeset}/schedule?dryRun=true", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK).Json));
        // Scheduled after one that brings it, it is live by then.
        var before = await ChangesetAsync(host);
        (await host.Authoring.PostJson($"changesets/{before}/entries", new JsonObject { ["entry"] = related, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{before}/schedule", new JsonObject
        {
            ["publishAt"] = host.Clock.GetUtcNow().AddMinutes(30).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        })).Expect(HttpStatusCode.OK);
        Assert.Empty(NotLive((await host.Authoring.PostJson($"changesets/{changeset}/schedule?dryRun=true", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK).Json));

        Assert.Equal(expected, NotLive((await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(expected, NotLive((await host.Authoring.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(expected, NotLive((await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task A_target_that_ends_before_a_changeset_publishes_isnt_live_then()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var related = await Entries.CreateAndPublishAsync(host, Entries.Article("related", "Related", author, parent: root));
        var changeset = await ChangesetAsync(host);
        await EditAsync(host, root, new JsonObject { ["related"] = related }, changeset: changeset);
        string At(double hours) => host.Clock.GetUtcNow().AddHours(hours).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var end = At(2);
        (await host.Authoring.PostJson($"entries/{related}/publish-until", new JsonObject { ["publishUntil"] = end, ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        async Task<JsonNode> ScheduleAsync(string at, bool dryRun = true) =>
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule{(dryRun ? "?dryRun=true" : "")}", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK).Json;
        List<(string?, string?, string?, string)> expected = [(root, "/fields/related", related, "en")];

        Assert.Empty(NotLive((await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json));
        Assert.Empty(NotLive(await ScheduleAsync(At(1))));
        foreach (var at in (string[])[end, At(3)])
        {
            var answer = await ScheduleAsync(at);
            Assert.Equal(expected, NotLive(answer));
            Assert.Contains(end, (string?)answer["warnings"]!.AsArray().Single(w => (string?)w!["code"] == "refNotLive")!["message"]);
        }
        Assert.Equal(expected, NotLive(await ScheduleAsync(At(3), dryRun: false)));
        // A scheduled changeset is validated as it will be then.
        Assert.Equal(expected, NotLive((await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json));

        // Ending later, it is live then.
        (await host.Authoring.PostJson($"entries/{related}/publish-until", new JsonObject { ["publishUntil"] = At(5), ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        Assert.Empty(NotLive((await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task Where_an_approval_is_needed_the_refusal_carries_the_warnings()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Types:0"] = "article" });
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Ridge" } });
        var article = await Entries.CreateAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        var refused = (await host.Authoring.PostJson($"entries/{article}/publish", new JsonObject { ["with"] = new JsonArray() }))
            .Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Equal([(article, "/fields/tags/0", tag, "en")], NotLive(refused));
        // The check of a writer who may not publish says the same.
        Assert.Equal(NotLive(refused), NotLive((await host.Authoring.PostJson($"entries/{article}/validate")).Expect(HttpStatusCode.OK).Json));
    }
}
