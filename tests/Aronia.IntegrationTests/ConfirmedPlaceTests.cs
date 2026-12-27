using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The confirm token binds to where a page is placed (docs/spec/06-api.md#dry-runs): its parent and place, its addresses and its
/// effective visibility once published, none of which changes the page's own revisions.
/// </summary>
public sealed class ConfirmedPlaceTests
{
    private const string Token = "Aronia-Confirm-Token";

    private sealed record Tree(string Home, string Alpha, string Beta);

    private static async Task<Tree> TreeAsync(AroniaTestHost host)
    {
        var home = await Routes.PageAsync(host, "home");
        return new Tree(home, await Routes.PageAsync(host, "alpha", home), await Routes.PageAsync(host, "beta", home));
    }

    private static Task<string> DraftAsync(AroniaTestHost host, string slug, string parent) =>
        Entries.CreateAsync(host, Entries.LandingPage(slug, site: "main", parent: parent));

    private static async Task<string> TokenAsync(AroniaTestHost host, string url) =>
        (await host.Authoring.PostJson(url + "?dryRun=true")).Expect(HttpStatusCode.OK).Header(Token)!;

    private static Task<Reply> ConfirmAsync(AroniaTestHost host, string url, string token) =>
        host.Authoring.PostJson(url, null, r => r.Headers.Add(Token, token));

    private static async Task MoveAsync(AroniaTestHost host, string entry, JsonObject to) => (await Routes.MoveAsync(host, entry, to)).Expect(HttpStatusCode.OK);

    /// <summary>The token of a dry run before <paramref name="change"/> is refused after it, and a new one publishes.</summary>
    private static async Task StaleAfterAsync(AroniaTestHost host, string url, Func<Task> change)
    {
        var token = await TokenAsync(host, url);
        await change();
        (await ConfirmAsync(host, url, token)).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        (await ConfirmAsync(host, url, await TokenAsync(host, url))).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_page_moved_after_the_dry_run_makes_its_token_stale()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var page = await DraftAsync(host, "page", tree.Alpha);
        await StaleAfterAsync(host, $"entries/{page}/publish", () => MoveAsync(host, page, new JsonObject { ["parent"] = tree.Beta }));
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/beta/page"));
    }

    [Fact]
    public async Task A_page_moved_among_its_siblings_makes_its_token_stale_and_a_siblings_move_does_not()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var first = await DraftAsync(host, "first", tree.Alpha);
        var page = await DraftAsync(host, "page", tree.Alpha);
        var other = await DraftAsync(host, "other", tree.Alpha);
        var url = $"entries/{page}/publish";

        var token = await TokenAsync(host, url);
        await MoveAsync(host, first, new JsonObject { ["parent"] = tree.Alpha, ["after"] = other });
        await MoveAsync(host, other, new JsonObject { ["parent"] = tree.Beta });
        await MoveAsync(host, tree.Beta, new JsonObject { ["parent"] = tree.Home, ["before"] = tree.Alpha });
        (await ConfirmAsync(host, url, token)).Expect(HttpStatusCode.OK);

        var last = await DraftAsync(host, "last", tree.Alpha);
        await StaleAfterAsync(host, $"entries/{last}/publish", () => MoveAsync(host, last, new JsonObject { ["parent"] = tree.Alpha, ["before"] = page }));
    }

    [Fact]
    public async Task A_page_above_it_moved_or_renamed_makes_the_token_stale()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        var page = await DraftAsync(host, "page", section);
        await StaleAfterAsync(host, $"entries/{page}/publish", () => MoveAsync(host, section, new JsonObject { ["parent"] = tree.Beta }));
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/beta/section/page"));

        var next = await DraftAsync(host, "next", section);
        await StaleAfterAsync(host, $"entries/{next}/publish", async () =>
        {
            (await host.Authoring.PatchJson($"entries/{section}", new JsonObject { ["set"] = new JsonObject { ["slug"] = "renamed" } })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{section}/publish")).Expect(HttpStatusCode.OK);
        });
        Assert.Equal(next, await Routes.EntryAtAsync(host, "/beta/renamed/next"));
    }

    [Fact]
    public async Task Another_visibility_above_the_page_makes_the_token_stale()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        Task SetAsync(string visibility) => VisibilityAsync(host, tree.Alpha, visibility);

        var page = await DraftAsync(host, "page", section);
        await StaleAfterAsync(host, $"entries/{page}/publish", () => SetAsync("members"));
        var next = await DraftAsync(host, "next", section);
        await StaleAfterAsync(host, $"entries/{next}/publish", () => SetAsync("public"));
    }

    [Fact]
    public async Task A_changesets_token_binds_to_where_its_pages_are_placed()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        async Task<string> ChangesetAsync(string slug)
        {
            var id = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = slug })).Expect(HttpStatusCode.Created).Json["id"]!;
            var page = Entries.LandingPage(slug, site: "main", parent: section);
            page["changeset"] = id;
            var above = await Entries.CreateAsync(host, page);
            var below = Entries.LandingPage("below", site: "main", parent: above);
            below["changeset"] = id;
            await Entries.CreateAsync(host, below);
            return $"changesets/{id}/publish";
        }

        await StaleAfterAsync(host, await ChangesetAsync("one"), () => MoveAsync(host, section, new JsonObject { ["parent"] = tree.Beta }));
        Assert.NotNull(await Routes.EntryAtAsync(host, "/beta/section/one/below"));
        await StaleAfterAsync(host, await ChangesetAsync("two"), () => VisibilityAsync(host, tree.Beta, "members"));

        var url = await ChangesetAsync("three");
        var token = await TokenAsync(host, url);
        await MoveAsync(host, tree.Alpha, new JsonObject { ["parent"] = tree.Home, ["after"] = tree.Beta });
        (await ConfirmAsync(host, url, token)).Expect(HttpStatusCode.OK);
    }

    /// <summary>A call of an operation other than a publish that confirms with a dry run's token, for a page under <c>/alpha/section</c>.</summary>
    private static async Task<(HttpClient Client, string Url, JsonObject Body, string Page)> CallAsync(AroniaTestHost host, string operation, string section)
    {
        // Edited in a changeset or a plan, a page that isn't published keeps its place in the shared draft.
        var page = operation is "schedule" or "plan" or "delete a draft"
            ? await DraftAsync(host, "page", section)
            : await Routes.PageAsync(host, "page", section);
        switch (operation)
        {
            case "schedule":
                var changeset = await Cs.CreateAsync(host);
                (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = page, ["move"] = true })).Expect(HttpStatusCode.OK);
                return (host.Authoring, $"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") }, page);
            case "plan":
                return (Agent(host), "plans/apply", new JsonObject
                {
                    ["plan"] = new JsonObject
                    {
                        ["version"] = 1, ["namespace"] = "3d9f1a6b-4c2e-4f7a-9b8d-1e5a7c3f9d22", ["changeset"] = new JsonObject { ["title"] = "Plan" }, ["publish"] = true,
                        ["steps"] = new JsonArray(
                            new JsonObject { ["set"] = page, ["fields"] = new JsonObject { ["heading"] = "Planned" } },
                            // Made anew by every call, with an id and a time of its own: one with a key and one without.
                            new JsonObject { ["create"] = "landingPage", ["key"] = "made", ["site"] = "main", ["parent"] = section, ["fields"] = Fields("made") },
                            new JsonObject { ["create"] = "landingPage", ["site"] = "main", ["parent"] = section, ["fields"] = Fields("keyless") }),
                    },
                }, page);
            case "plan that deletes":
                return (Agent(host), "plans/apply", new JsonObject
                {
                    ["plan"] = new JsonObject
                    {
                        ["version"] = 1, ["namespace"] = "3d9f1a6b-4c2e-4f7a-9b8d-1e5a7c3f9d22", ["changeset"] = new JsonObject { ["title"] = "Plan" }, ["publish"] = true,
                        ["steps"] = new JsonArray(new JsonObject { ["delete"] = page }),
                    },
                }, page);
            case "unpublish":
                return (host.Authoring, $"entries/{page}/unpublish", [], page);
            case "delete in a changeset":
                return (Agent(host), $"entries/{page}/delete", new JsonObject { ["changeset"] = await Cs.CreateAsync(host) }, page);
            default:
                return operation == "delete a draft" ? (Agent(host), $"entries/{page}/delete", new JsonObject { ["target"] = "shared" }, page)
                    : (host.Authoring, $"entries/{page}/delete", [], page);
        }

        static JsonNode Fields(string slug) => Entries.LandingPage(slug)["fields"]!.DeepClone();
    }

    private static HttpClient Agent(AroniaTestHost host)
    {
        var client = host.CreateAuthoringClient();
        client.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        client.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        return client;
    }

    private static async Task<string> TokenAsync(HttpClient client, string url, JsonObject body) =>
        (await client.PostJson(url + "?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK).Header(Token) ?? throw new InvalidOperationException("No token.");

    public static TheoryData<string, string, bool> Changes()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var operation in new[] { "schedule", "plan", "plan that deletes", "unpublish", "delete", "delete in a changeset", "delete a draft" })
        {
            data.Add(operation, "page", true);
            // A page that was never published has no address, and its delete shows the page it is under.
            data.Add(operation, "above", operation != "delete a draft");
            data.Add(operation, "visibility", operation != "delete a draft");
            data.Add(operation, "siblings", false);
            // Its order counts where it is published, not where it is taken down.
            data.Add(operation, "order", operation is "schedule" or "plan");
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Every_other_operation_binds_its_token_to_the_place_its_dry_run_shows(string operation, string change, bool stale)
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        var first = await Routes.PageAsync(host, "first", section);
        var (client, url, body, page) = await CallAsync(host, operation, section);
        var draft = await DraftAsync(host, "draft", section);
        var last = await Routes.PageAsync(host, "last", section);

        var token = await TokenAsync(client, url, body);
        switch (change)
        {
            case "page":
                await MoveAsync(host, page, new JsonObject { ["parent"] = tree.Beta });
                break;
            case "above":
                await MoveAsync(host, tree.Alpha, new JsonObject { ["parent"] = tree.Beta });
                break;
            case "visibility":
                await VisibilityAsync(host, tree.Alpha, "members");
                break;
            case "order":
                await MoveAsync(host, page, new JsonObject { ["parent"] = section, ["after"] = last });
                break;
            default:
                await MoveAsync(host, first, new JsonObject { ["parent"] = section, ["after"] = last });
                await MoveAsync(host, draft, new JsonObject { ["parent"] = tree.Beta });
                await MoveAsync(host, last, new JsonObject { ["parent"] = tree.Beta });
                await Routes.PageAsync(host, "new", section);
                await MoveAsync(host, tree.Beta, new JsonObject { ["parent"] = tree.Home, ["before"] = tree.Alpha });
                break;
        }
        var reply = await client.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token));
        if (stale)
        {
            reply.Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
            token = await TokenAsync(client, url, body);
            reply = await client.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token));
        }
        reply.Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_deletes_token_binds_to_the_drafts_below_the_page_in_no_order()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var one = await DraftAsync(host, "one", tree.Alpha);
        var two = await DraftAsync(host, "two", tree.Alpha);
        var url = $"entries/{tree.Alpha}/delete";
        var token = await TokenAsync(host, url);
        await MoveAsync(host, one, new JsonObject { ["parent"] = tree.Alpha, ["after"] = two });
        await DraftAsync(host, "three", tree.Alpha);
        (await ConfirmAsync(host, url, token)).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        token = await TokenAsync(host, url);
        await MoveAsync(host, two, new JsonObject { ["parent"] = tree.Alpha, ["after"] = one });
        (await ConfirmAsync(host, url, token)).Expect(HttpStatusCode.OK);
    }

    /// <summary>Taking one locale down shows that locale's address: another one renamed above it is none of it.</summary>
    [Fact]
    public async Task Unpublishing_a_locale_binds_its_token_to_that_locales_address()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        async Task<string> LocalizedAsync(string page, string slug)
        {
            (await host.Authoring.PostJson($"entries/{page}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["slug"] = slug } })).Expect(HttpStatusCode.Created);
            await Routes.PublishAsync(host, page);
            return page;
        }
        await LocalizedAsync(root, "hjem");
        var parent = await LocalizedAsync(await Entries.CreateAndPublishAsync(host, Entries.Article("parent", "Parent", author, root)), "parent");
        var page = await LocalizedAsync(await Entries.CreateAndPublishAsync(host, Entries.Article("page", "Page", author, parent)), "page");
        var url = $"entries/{page}/unpublish";
        JsonObject body = new() { ["locales"] = new JsonArray("nb") };
        async Task RenameAsync(string locale, string slug)
        {
            (await host.Authoring.PatchJson($"entries/{parent}", new JsonObject { ["locale"] = locale, ["set"] = new JsonObject { ["slug"] = slug } })).Expect(HttpStatusCode.OK);
            await Routes.PublishAsync(host, parent, new JsonObject { ["locales"] = new JsonArray(locale) });
        }

        var token = await TokenAsync(host.Authoring, url, body);
        await RenameAsync("nb", "forelder");
        (await host.Authoring.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token))).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        token = await TokenAsync(host.Authoring, url, body);
        await RenameAsync("en", "renamed");
        (await host.Authoring.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token))).Expect(HttpStatusCode.OK);
    }

    /// <summary>
    /// Scheduling binds to where the pages would be published now, whatever is scheduled before it, and to where the changesets before it put
    /// them when it can't be published without those.
    /// </summary>
    [Fact]
    public async Task A_schedules_token_binds_to_what_a_publish_now_would_do()
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var section = await Routes.PageAsync(host, "section", tree.Alpha);
        var earlier = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, section, new JsonObject { ["parent"] = tree.Beta, ["changeset"] = earlier })).Expect(HttpStatusCode.OK);
        JsonObject At(int days) => new() { ["publishAt"] = host.Clock.GetUtcNow().AddDays(days).ToString("O") };
        (await host.Authoring.PostJson($"changesets/{earlier}/schedule", At(1))).Expect(HttpStatusCode.OK);

        var (_, url, _, _) = await CallAsync(host, "schedule", section);
        var body = At(2);
        var token = await TokenAsync(host.Authoring, url, body);
        // Where it is now changes, though the earlier changeset moves it from there.
        await MoveAsync(host, tree.Alpha, new JsonObject { ["parent"] = tree.Beta });
        (await host.Authoring.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token))).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        token = await TokenAsync(host.Authoring, url, body);
        (await host.Authoring.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token))).Expect(HttpStatusCode.OK);
    }

    /// <summary>A publish checks the scheduled changesets, and its dry run shows none of them: one that publishes meanwhile is no change to it.</summary>
    [Theory]
    [InlineData("publish")]
    [InlineData("schedule")]
    public async Task Another_changeset_published_elsewhere_does_not_make_a_token_stale(string operation)
    {
        await using var host = await Hosts.StartAsync();
        var tree = await TreeAsync(host);
        var other = await Cs.CreateAsync(host);
        var elsewhere = Entries.LandingPage("elsewhere", site: "main", parent: tree.Beta);
        elsewhere["changeset"] = other;
        await Entries.CreateAsync(host, elsewhere);
        (await host.Authoring.PostJson($"changesets/{other}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);

        var (_, url, body, _) = await CallAsync(host, "schedule", tree.Alpha);
        if (operation == "publish")
        {
            (url, body) = (url.Replace("/schedule", "/publish", StringComparison.Ordinal), []);
        }
        else
        {
            body["publishAt"] = host.Clock.GetUtcNow().AddDays(2).ToString("O");
        }
        var token = await TokenAsync(host.Authoring, url, body);
        (await host.Authoring.PostJson($"changesets/{other}/unschedule")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{other}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson(url, body.DeepClone(), r => r.Headers.Add(Token, token))).Expect(HttpStatusCode.OK);
    }

    private static async Task VisibilityAsync(AroniaTestHost host, string entry, string visibility) =>
        (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", new JsonObject { ["visibility"] = new JsonArray(visibility) })).Expect(HttpStatusCode.OK);
}
