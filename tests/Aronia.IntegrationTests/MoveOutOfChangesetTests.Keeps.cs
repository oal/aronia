using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json.Nodes;

namespace Aronia.IntegrationTests;

/// <summary>What a move out never loses: a value kept under a conflict marker, a matched list's items in every language, and who may read the entry.</summary>
public sealed partial class MoveOutOfChangesetTests
{
    private static async Task<List<(string? Field, string? Theirs, bool Changeset)>> MarkersAsync(AroniaTestHost host, string entry, string? changeset = null, string? locale = null) =>
        [.. ((await Cs.EntryAsync(host, entry, changeset, locale))["sys"]!["conflicts"]?.AsArray() ?? [])
            .Select(m => ((string?)m!["field"], m["theirs"] is JsonValue value ? (string?)value : null, m["changeset"] is not null))];

    private static async Task<Reply> ResolveAsync(AroniaTestHost host, string entry, string field, string take, string? locale = null, string? changeset = null)
    {
        var body = new JsonObject { ["resolutions"] = new JsonArray(new JsonObject { ["field"] = field, ["take"] = take }) };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return await host.Authoring.PostJson($"entries/{entry}/conflicts", body);
    }

    /// <summary>An article whose shared draft says "Shared", in conflict with a changeset's value.</summary>
    private static async Task<string> KeptAsync(AroniaTestHost host, string theirs = "Kept")
    {
        var article = await ArticleAsync(host);
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["heading"] = theirs })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared" })).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, changeset, article)).Expect(HttpStatusCode.OK);
        return article;
    }

    private static async Task PublishFromChangesetAsync(AroniaTestHost host, string entry, JsonObject set)
    {
        var changeset = await Cs.CreateAsync(host, "Published");
        (await Cs.PatchAsync(host, entry, changeset, set)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_kept_value_outlasts_a_publish_of_another_value_and_both_are_decided_in_turn()
    {
        await using var host = await StartAsync();
        var article = await KeptAsync(host);
        await PublishFromChangesetAsync(host, article, new JsonObject { ["heading"] = "Other" });

        Assert.Equal([("heading", "Kept", true), ("heading", "Other", false)], await MarkersAsync(host, article));
        (await ResolveAsync(host, article, "heading", "theirs")).Expect(HttpStatusCode.OK);
        Assert.Equal("Kept", await FieldAsync(host, article, "heading"));
        Assert.Equal([("heading", "Other", false)], await MarkersAsync(host, article));
        (await host.Authoring.PostJson($"entries/{article}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        (await ResolveAsync(host, article, "heading", "mine")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Kept", await FieldAsync(host, article, "heading"));
    }

    [Fact]
    public async Task A_kept_value_outlasts_a_publish_of_the_drafts_own_value_and_edits_of_other_fields()
    {
        await using var host = await StartAsync();
        var article = await KeptAsync(host);
        await PublishFromChangesetAsync(host, article, new JsonObject { ["heading"] = "Shared" });
        Assert.Equal([("heading", "Kept", true)], await MarkersAsync(host, article));

        // Another field edited, and changed back; the field itself changed back to what is published; another language thrown away.
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = "More" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["summary"] = null })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Again" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Utkast" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{article}/drafts/discard", new JsonObject { ["locale"] = "nb" })).Expect(HttpStatusCode.OK);
        Assert.Equal([("heading", "Kept", true)], await MarkersAsync(host, article));

        (await ResolveAsync(host, article, "heading", "theirs")).Expect(HttpStatusCode.OK);
        Assert.Equal("Kept", await FieldAsync(host, article, "heading"));
        Assert.Empty(await MarkersAsync(host, article));
    }

    [Fact]
    public async Task A_kept_value_goes_along_into_a_changeset_and_out_again_or_is_decided_first()
    {
        await using var host = await StartAsync();
        var article = await KeptAsync(host);
        var second = await Cs.CreateAsync(host, "Second");
        (await host.Authoring.PostJson($"changesets/{second}/entries", new JsonObject { ["entry"] = article, ["move"] = true })).Expect(HttpStatusCode.OK);
        Assert.Equal([("heading", "Kept", true)], await MarkersAsync(host, article, second));

        // Changed in the shared draft too, there would be three values: the changeset's conflict is decided first.
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Newer" })).Expect(HttpStatusCode.OK);
        var refused = (await MoveOutAsync(host, second, article)).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        Assert.Contains("in the changeset", (string)refused["hint"]!, StringComparison.Ordinal);
        Assert.Equal([("heading", "Kept", true)], await MarkersAsync(host, article, second));

        // The same value in both: the marker goes over to the shared draft.
        (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Shared" })).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, second, article)).Expect(HttpStatusCode.OK);
        Assert.Equal([("heading", "Kept", true)], await MarkersAsync(host, article));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_a_part_the_structural_changes_stay_in_the_changeset(bool published)
    {
        await using var host = await StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "first", "second");
        var page = published ? pages[0] : await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", "main", root));
        var changeset = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = pages[1], ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, changeset, new JsonObject { ["summary"] = "Edited" })).Expect(HttpStatusCode.OK);

        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, page, parts: ["invariant"])).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(("Edited", root), (await FieldAsync(host, page, "summary"), (string?)(await Cs.EntryAsync(host, page))["sys"]!["parent"]));
        Assert.Equal(pages[1], (string?)(await Cs.EntryAsync(host, page, changeset))["sys"]!["parent"]);
    }

    [Fact]
    public async Task A_field_with_two_conflicts_is_decided_one_at_a_time()
    {
        await using var host = await StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var form = await FormWithNewLanguageAsync(host, changeset);
        await ChangeInputsAsync(host, form, null, RemoveB());
        (await MoveOutAsync(host, changeset, form)).Expect(HttpStatusCode.OK);

        var twice = new JsonArray([.. new[] { "theirs", "mine" }.Select(take => (JsonNode)new JsonObject { ["field"] = "inputs", ["take"] = take })]);
        (await host.Authoring.PostJson($"entries/{form}/conflicts", new JsonObject { ["locale"] = "nb", ["resolutions"] = twice })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await ResolveAsync(host, form, "inputs", "theirs", "nb")).Expect(HttpStatusCode.OK);
    }

    // Matched lists.

    private static JsonObject Input(string key, string label) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject { ["label"] = label, ["name"] = key },
    };

    private static async Task<string> FormAsync(AroniaTestHost host)
    {
        var form = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en"), Input("b", "B en")) },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{form}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb"), Input("b", "B nb")) },
        })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{form}/publish")).Expect(HttpStatusCode.OK);
        return form;
    }

    private static async Task ChangeInputsAsync(AroniaTestHost host, string form, string? changeset, JsonObject op, string locale = "en")
    {
        var body = new JsonObject { ["locale"] = locale, ["ops"] = new JsonArray(op) };
        body[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
        (await host.Authoring.PatchJson($"entries/{form}", body)).Expect(HttpStatusCode.OK);
    }

    private static JsonObject RemoveB() => new() { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" };

    private static async Task<string> InputsAsync(AroniaTestHost host, string form, string locale) =>
        string.Join(",", (await Cs.EntryAsync(host, form, null, locale))["fields"]!["inputs"]!.AsArray().Select(i => $"{(string?)i!["key"]}:{(string?)i["fields"]!["label"]}"));

    private static async Task RelabelAsync(AroniaTestHost host, string form, string? changeset, string label, string locale = "en")
    {
        var body = new JsonObject { ["locale"] = locale, ["set"] = new JsonObject { ["inputs[k:b].label"] = label } };
        body[changeset is null ? "target" : "changeset"] = changeset ?? "shared";
        (await host.Authoring.PatchJson($"entries/{form}", body)).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("mine", "a:A en,b:B new", "a:A nb,b:B nb")]
    [InlineData("theirs", "a:A en", "a:A nb")]
    public async Task A_conflict_over_a_matched_lists_items_covers_every_language(string take, string en, string nb)
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        var changeset = await Cs.CreateAsync(host);
        await ChangeInputsAsync(host, form, changeset, RemoveB());
        await RelabelAsync(host, form, null, "B new");

        Assert.Equal(2, Warnings((await MoveOutAsync(host, changeset, form)).Expect(HttpStatusCode.OK).Json).Count);
        Assert.Equal(("a:A en,b:B new", "a:A nb,b:B nb"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));

        // Decided in one language, the items are the same in the other, whose own texts are still to be decided.
        (await ResolveAsync(host, form, "inputs", take, "en")).Expect(HttpStatusCode.OK);
        Assert.Equal((en, nb), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        (await host.Authoring.PostJson($"entries/{form}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        (await ResolveAsync(host, form, "inputs", take, "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal((en, nb), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        await host.Authoring.PostJson($"entries/{form}/publish");
        Assert.Equal((en, nb), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
    }

    [Fact]
    public async Task One_language_moved_alone_leaves_a_matched_lists_items_to_be_decided()
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        var changeset = await Cs.CreateAsync(host);
        await ChangeInputsAsync(host, form, changeset, RemoveB());

        Assert.Equal([("fieldConflict", "/fields/inputs")], Warnings((await MoveOutAsync(host, changeset, form, parts: ["en"])).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(("a:A en,b:B en", "a:A nb,b:B nb"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        (await ResolveAsync(host, form, "inputs", "theirs", "en")).Expect(HttpStatusCode.OK);
        Assert.Equal(("a:A en", "a:A nb"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
    }

    [Fact]
    public async Task Keeping_a_matched_list_over_a_published_one_keeps_its_items_in_every_language()
    {
        await using var host = await StartAsync();
        var form = await FormAsync(host);
        await RelabelAsync(host, form, null, "B new");
        var changeset = await Cs.CreateAsync(host);
        await ChangeInputsAsync(host, form, changeset, RemoveB());
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);

        (await ResolveAsync(host, form, "inputs", "mine", "en")).Expect(HttpStatusCode.OK);
        Assert.Equal(("a:A en,b:B new", "a:A nb,b:"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        await RelabelAsync(host, form, null, "B ny", "nb");
        (await host.Authoring.PostJson($"entries/{form}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(("a:A en,b:B new", "a:A nb,b:B ny"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
    }

    /// <summary>A form published in English with the items a and b, and in Norwegian only in the changeset.</summary>
    private static async Task<string> FormWithNewLanguageAsync(AroniaTestHost host, string changeset)
    {
        var form = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en"), Input("b", "B en")) },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{form}/publish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{form}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["changeset"] = changeset,
            ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb"), Input("b", "B nb")) },
        })).Expect(HttpStatusCode.Created);
        return form;
    }

    [Theory]
    [InlineData("mine", "a:A en", "a:A nb")]
    [InlineData("theirs", "a:A en,b:", "a:A nb,b:B nb")]
    public async Task A_language_added_in_the_changeset_gets_the_shared_drafts_items(string take, string en, string nb)
    {
        await using var host = await StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var form = await FormWithNewLanguageAsync(host, changeset);
        await ChangeInputsAsync(host, form, null, RemoveB());

        Assert.Equal([("fieldConflict", "/fields/inputs")], Warnings((await MoveOutAsync(host, changeset, form)).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(("a:A en", "a:A nb"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        (await host.Authoring.PostJson($"entries/{form}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
        (await ResolveAsync(host, form, "inputs", take, "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal((en, nb), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
    }

    [Fact]
    public async Task A_language_added_in_the_changeset_moves_as_it_is_when_the_items_are_the_same()
    {
        await using var host = await StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var form = await FormWithNewLanguageAsync(host, changeset);
        await RelabelAsync(host, form, null, "B new");

        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, form)).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(("a:A en,b:B new", "a:A nb,b:B nb"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        (await host.Authoring.PostJson($"entries/{form}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_emptied_list_in_a_new_language_is_decided_too()
    {
        await using var host = await StartAsync();
        var changeset = await Cs.CreateAsync(host);
        var form = await FormWithNewLanguageAsync(host, changeset);
        foreach (var key in new[] { "a", "b" })
        {
            await ChangeInputsAsync(host, form, changeset, new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = key }, "nb");
        }

        Assert.Equal([("fieldConflict", "/fields/inputs")], Warnings((await MoveOutAsync(host, changeset, form, parts: ["nb"])).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(("a:A en,b:B en", "a:,b:"), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
        (await ResolveAsync(host, form, "inputs", "theirs", "nb")).Expect(HttpStatusCode.OK);
        Assert.Equal(("", ""), (await InputsAsync(host, form, "en"), await InputsAsync(host, form, "nb")));
    }

    // Visibility.

    private const string Publisher = "publisher@example.com";

    /// <summary>Someone who writes and publishes in the site without <c>content.visibility</c>, but for what <paramref name="more"/> grants.</summary>
    private static async Task<HttpClient> PublisherAsync(AroniaTestHost host, params GrantedRole[] more)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        var created = await host.Executor.ExecuteAsync(new CreateToken { Name = "Publisher's laptop", Scopes = ["admin"] }, new ExecutionOptions(Actor.ForUser(Publisher, access, ["*"])), Ct);
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = Publisher,
            ["grants"] = new JsonArray([.. more.Select(g => (JsonNode)new JsonObject { ["role"] = g.Role, ["site"] = g.Limits.Site, ["subtree"] = g.Limits.Subtree?.ToString() })]),
        })).Expect(HttpStatusCode.Created);
        return host.CreateAuthoringClient(created.Secret!);
    }

    private static Task<AroniaTestHost> StartWithPublisherAsync() => AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
        configuration: new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:publisher:0"] = "content.read",
            ["Aronia:Access:Roles:publisher:1"] = "content.write",
            ["Aronia:Access:Roles:publisher:2"] = "content.publish",
            [$"Aronia:Access:Grants:{Publisher}:Roles:0"] = "publisher",
        });

    private static async Task SetVisibilityAsync(AroniaTestHost host, string entry, string? changeset, string visibility)
    {
        var body = new JsonObject { ["visibility"] = new JsonArray(visibility) };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        (await host.Authoring.PostConfirmed($"entries/{entry}/visibility", body)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_entrys_visibility_goes_along_or_the_move_is_refused()
    {
        await using var host = await StartWithPublisherAsync();
        var (root, _) = await Cs.PagesAsync(host, "first");
        using var publisher = await PublisherAsync(host);
        var changeset = await Cs.CreateAsync(host);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("inside", "Inside", "main", root).With("changeset", changeset));
        await SetVisibilityAsync(host, page, changeset, "members");

        // Whoever may publish and not change visibility can't take it out, so can't publish it for everyone.
        (await MoveOutAsync(host, changeset, page, client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await MoveOutAsync(host, changeset, page, dryRun: true, client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal(["members"], JsonAssert.Strings((await Cs.EntryAsync(host, page, changeset))["sys"]!["visibility"]));

        (await MoveOutAsync(host, changeset, page)).Expect(HttpStatusCode.OK);
        (await publisher.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries/{page}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invariant")]
    public async Task A_published_entrys_narrower_visibility_is_set_first(string? part)
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "first");
        var changeset = await Cs.CreateAsync(host);
        await SetVisibilityAsync(host, pages[0], changeset, "members");
        (await Cs.PatchAsync(host, pages[0], changeset, new JsonObject { ["summary"] = "For members" })).Expect(HttpStatusCode.OK);
        string[]? parts = part is null ? null : [part];

        // Its text would go to everyone without it.
        (await MoveOutAsync(host, changeset, pages[0], parts: parts)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "visibilityLeftOut");
        Assert.Null(await FieldAsync(host, pages[0], "summary"));

        await SetVisibilityAsync(host, pages[0], null, "members");
        (await MoveOutAsync(host, changeset, pages[0], parts: parts)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{pages[0]}/publish")).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson($"entries/{pages[0]}?site=main")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "restricted");
    }

    [Fact]
    public async Task Wider_visibility_needs_the_permission_where_the_entry_is_and_confirming()
    {
        await using var host = await StartWithPublisherAsync();
        var (root, pages) = await Cs.PagesAsync(host, "blog", "about");
        using var publisher = await PublisherAsync(host, new GrantedRole("editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(pages[0]) }));
        var changeset = await Cs.CreateAsync(host);
        var drafts = new List<string>();
        foreach (var parent in pages)
        {
            var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", "main", parent));
            await SetVisibilityAsync(host, draft, null, "members");
            await SetVisibilityAsync(host, draft, changeset, "public");
            drafts.Add(draft);
        }

        (await MoveOutAsync(host, changeset, drafts[1], client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await MoveOutAsync(host, changeset, drafts[0], client: publisher)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await publisher.PostConfirmed($"changesets/{changeset}/entries/{drafts[0]}/remove", new JsonObject { ["move"] = true })).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1::uuid AND visibility = 'public'", drafts[0]));

        // A place under a more public page widens it as a visibility does.
        await SetVisibilityAsync(host, pages[1], null, "members");
        var moved = await Entries.CreateAsync(host, Entries.LandingPage("moved", "Moved", "main", pages[1]));
        (await Routes.MoveAsync(host, moved, new JsonObject { ["parent"] = root, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await MoveOutAsync(host, changeset, moved, client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await MoveOutAsync(host, changeset, moved)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
    }

    [Fact]
    public async Task Wider_readers_need_the_permission_where_the_page_lands()
    {
        await using var host = await StartWithPublisherAsync();
        var (root, pages) = await Cs.PagesAsync(host, "club", "news");
        using var publisher = await PublisherAsync(host, new GrantedRole("editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(pages[0]) }));
        await SetVisibilityAsync(host, pages[0], null, "members");
        var changeset = await Cs.CreateAsync(host);
        // In the changeset the public page is under the members' page, where the person may change visibility. In the shared draft it isn't.
        (await Routes.MoveAsync(host, pages[1], new JsonObject { ["parent"] = pages[0], ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        var page = await Entries.CreateAsync(host, Entries.LandingPage("inside", "Inside", "main", pages[1]).With("changeset", changeset));

        (await publisher.PostJson($"entries/{pages[1]}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await MoveOutAsync(host, changeset, page, dryRun: true, client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await MoveOutAsync(host, changeset, page, client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await publisher.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        // Whoever may change it in both places is asked.
        await AsksAsync(host, changeset, page, pages[0]);
        Assert.NotEqual(root, page);
    }

    /// <summary>Asserts that the move asks because members alone may read the page in the changeset, and that the write goes through with the token.</summary>
    private static async Task AsksAsync(AroniaTestHost host, string changeset, string page, params string[] restrictedBy)
    {
        var dry = (await MoveOutAsync(host, changeset, page, dryRun: true)).Expect(HttpStatusCode.OK);
        var warning = Assert.Single(dry.Json["warnings"]!.AsArray(), w => (string?)w!["code"] == "widerReaders")!;
        Assert.Equal("changeset", (string?)warning["readers"]!["in"]);
        Assert.Equal("[[\"members\"]]", warning["readers"]!["before"]!.ToJsonString());
        Assert.Equal("[]", warning["readers"]!["after"]!.ToJsonString());
        Assert.Equal(restrictedBy, warning["readers"]!["restrictedBy"]!.AsArray().Select(r => (string)r!["entry"]!));
        Assert.All(warning["readers"]!["restrictedBy"]!.AsArray(), r => Assert.Contains((string)r!["title"]!, (string)warning["message"]!, StringComparison.Ordinal));
        (await MoveOutAsync(host, changeset, page)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{page}/remove", new JsonObject { ["move"] = true })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_dropped_move_under_a_restricted_page_asks_before_more_may_read_it()
    {
        await using var host = await StartWithPublisherAsync();
        var (_, pages) = await Cs.PagesAsync(host, "club", "news");
        using var publisher = await PublisherAsync(host);
        await SetVisibilityAsync(host, pages[0], null, "members");
        var changeset = await Cs.CreateAsync(host);
        (await Routes.MoveAsync(host, pages[1], new JsonObject { ["parent"] = pages[0], ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[1], changeset, new JsonObject { ["summary"] = "For members" })).Expect(HttpStatusCode.OK);

        (await MoveOutAsync(host, changeset, pages[1], client: publisher)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await MoveOutAsync(host, changeset, pages[1], parts: ["invariant"])).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        await AsksAsync(host, changeset, pages[1], pages[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_page_above_narrowed_only_in_the_changeset_asks_before_more_may_read_it(bool published)
    {
        await using var host = await StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "club");
        // Two levels up, so every page above counts, a drafted one too.
        var section = Entries.LandingPage("section", "Section", "main", pages[0]);
        var middle = published ? await Entries.CreateAndPublishAsync(host, section) : await Entries.CreateAsync(host, section);
        var changeset = await Cs.CreateAsync(host);
        await SetVisibilityAsync(host, pages[0], changeset, "members");
        var page = await Entries.CreateAsync(host, Entries.LandingPage("inside", "Inside", "main", middle).With("changeset", changeset));
        await AsksAsync(host, changeset, page, pages[0]);
        Assert.NotEqual(root, page);
    }

    [Fact]
    public async Task Nothing_is_asked_when_the_same_or_fewer_may_read_it()
    {
        await using var host = await StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "club", "open", "staff");
        await SetVisibilityAsync(host, pages[0], null, "members");
        var changeset = await Cs.CreateAsync(host);
        async Task QuietAsync(string page)
        {
            var moved = (await MoveOutAsync(host, changeset, page)).Expect(HttpStatusCode.OK);
            Assert.DoesNotContain(moved.Json["warnings"]?.AsArray() ?? [], w => (string?)w!["code"] == "widerReaders");
        }

        // The same: the page above is as restricted outside the changeset.
        await QuietAsync(await Entries.CreateAsync(host, Entries.LandingPage("inside", "Inside", "main", pages[0]).With("changeset", changeset)));
        // Everyone in both.
        await QuietAsync(await Entries.CreateAsync(host, Entries.LandingPage("news", "News", "main", pages[1]).With("changeset", changeset)));
        // Fewer: the page above is narrowed outside the changeset, and made public only in it.
        await SetVisibilityAsync(host, pages[2], null, "members");
        await SetVisibilityAsync(host, pages[2], changeset, "public");
        await QuietAsync(await Entries.CreateAsync(host, Entries.LandingPage("plan", "Plan", "main", pages[2]).With("changeset", changeset)));
    }

    [Fact]
    public async Task An_end_time_isnt_dropped_without_a_word()
    {
        await using var host = await Hosts.StartAsync();
        var (root, pages) = await Cs.PagesAsync(host, "live", "part");
        var draft = await Entries.CreateAsync(host, Entries.LandingPage("draft", "Draft", "main", root));
        var changeset = await Cs.CreateAsync(host);
        var made = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("made", "Made", "main", root).With("changeset", changeset))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var until = host.Clock.GetUtcNow().AddHours(3).UtcDateTime.ToString("O");
        foreach (var entry in (string[])[.. pages, draft, made])
        {
            (await Cs.PatchAsync(host, entry, changeset, new JsonObject { ["summary"] = "Edited" })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{entry}/publish-until", new JsonObject { ["publishUntil"] = until, ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        }

        // Only what is published has an end time, so the shared draft holds none, of a published entry or of another.
        foreach (var entry in (string[])[pages[0], draft, made])
        {
            foreach (var dryRun in (bool[])[true, false])
            {
                var answer = (await MoveOutAsync(host, changeset, entry, dryRun)).Expect(HttpStatusCode.OK).Json;
                Assert.Equal([("changeLeftOut", "/changes/publishUntil")], Warnings(answer));
                Assert.Contains(until, (string?)answer["warnings"]!.AsArray().Single(w => (string?)w!["code"] == "changeLeftOut")!["message"]);
            }
            Assert.Equal("Edited", await FieldAsync(host, entry, "summary"));
            Assert.Null((await Cs.EntryAsync(host, entry))["sys"]!["publishUntil"]);
        }

        // A part that moves alone leaves it in the changeset.
        Assert.Empty(Warnings((await MoveOutAsync(host, changeset, pages[1], parts: ["invariant"])).Expect(HttpStatusCode.OK).Json));
        Assert.NotNull((await Cs.EntryAsync(host, pages[1], changeset))["sys"]!["publishUntil"]);
    }
}
