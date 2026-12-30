using System.Net;
using System.Text.Json.Nodes;
using Aronia.Identity;
using Aronia.Operations.Access;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Who a writer is told can approve (docs/spec/09-security.md#who-can-approve): exactly those whose approval would count, by name alone,
/// from <c>changesets.get</c> and, before there is a changeset, <c>entries.approvers</c>.
/// </summary>
public sealed class ApproverNamesTests
{
    private const string Writer = "writer@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(), configuration: extra ?? []);

    private static async Task UserAsync(AroniaTestHost host, string id, string? name, IReadOnlyList<GrantedRole> grants, bool signedIn = true, bool disabled = false,
        string source = "assigned")
    {
        var now = host.Clock.GetUtcNow();
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await session.Identity.InsertUserAsync(new UserRow(id, id, name, now, signedIn ? now : null) { InvitedAt = now }, Ct);
        await session.Identity.SetGrantsAsync(id, source, grants, now, Ct);
        if (disabled)
        {
            await session.Identity.SetUserDisabledAsync(id, now, Ct);
        }
        await session.CommitAsync(Ct);
    }

    private static Task UserAsync(AroniaTestHost host, string id, string? name, string role, GrantLimits? limits = null, bool signedIn = true, bool disabled = false) =>
        UserAsync(host, id, name, [new GrantedRole(role, limits ?? GrantLimits.None)], signedIn, disabled);

    private static async Task<HttpClient> SignInAsync(AroniaTestHost host, string user) => host.CreateAuthoringClient(await GrantLimitTests.TokenForAsync(host, user));

    private static JsonObject? OfChangeset(JsonObject view) => view["review"]!["approvers"] as JsonObject;

    private static async Task<JsonObject?> ApproversAsync(HttpClient client, string changeset) =>
        OfChangeset((await client.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json);

    private static async Task<JsonObject> AskAsync(HttpClient client, params string[] entries) =>
        (JsonObject)(await client.PostJson("entries/approvers", Of(entries))).Expect(HttpStatusCode.OK).Json["approvers"]!;

    private static async Task NothingAsync(HttpClient client, params string[] entries)
    {
        var answer = (await client.PostJson("entries/approvers", Of(entries))).Expect(HttpStatusCode.OK).Json;
        Assert.True(answer.ContainsKey("approvers"));
        Assert.Null(answer["approvers"]);
    }

    private static JsonObject Of(params string[] entries) => new() { ["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)e)]) };

    /// <summary><paramref name="people"/> can, and so can the local developer: a test host is a development host. They are counted and never named.</summary>
    private static void Named(JsonObject? approvers, bool you, int people, params string[] names) => Counted(approvers, you, people + 1, names);

    private static void Counted(JsonObject? approvers, bool you, int count, params string[] names)
    {
        Assert.NotNull(approvers);
        Assert.Equal(names, approvers["names"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(count, (int)approvers["count"]!);
        Assert.Equal(you, (bool)approvers["you"]!);
        // Names, and nothing else about anybody.
        Assert.Equal(["count", "names", "you"], approvers.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("@", approvers.ToJsonString(), StringComparison.Ordinal);
    }

    private static async Task<(string Page, string Changeset)> WorkAsync(AroniaTestHost host, HttpClient writer)
    {
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var changeset = (string)(await writer.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await writer.PatchJson($"entries/{page}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "Spring" } })).Expect(HttpStatusCode.OK);
        // An edit in the shared draft too, which is what entries.approvers asks about.
        (await writer.PatchJson($"entries/{page}", new JsonObject { ["changeset"] = null, ["set"] = new JsonObject { ["heading"] = "Shared" } })).Expect(HttpStatusCode.OK);
        return (page, changeset);
    }

    [Fact]
    public async Task A_writer_is_told_the_names_of_those_who_can_approve_and_of_nobody_else()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Access:Grants:configured@example.com:Roles:0"] = "editor",
            ["Aronia:Access:Grants:nobody-yet@example.com:Roles:0"] = "admin",
            // Approving takes content.publish too, and roles add up.
            ["Aronia:Access:Roles:signs:0"] = "changesets.approve",
            ["Aronia:Access:Roles:publishes:0"] = "content.publish",
            ["Aronia:Access:Roles:publishes:1"] = "content.read",
        });
        await UserAsync(host, Writer, "Wilma Writer", "author");
        using var writer = await SignInAsync(host, Writer);
        var (page, changeset) = await WorkAsync(host, writer);

        // No person can.
        Named(await ApproversAsync(writer, changeset), you: false, 0);
        Named(await AskAsync(writer, page), you: false, 0);

        await UserAsync(host, "kari@example.com", "Kari Nord", "editor");
        await UserAsync(host, "both@example.com", "Berit Both", [new GrantedRole("signs", GrantLimits.None), new GrantedRole("publishes", GrantLimits.None)]);
        await UserAsync(host, "configured@example.com", "Carl Configured", []);
        await UserAsync(host, "signs@example.com", "Siri Signs", "signs");
        await UserAsync(host, "author@example.com", "Arne Author", "author");
        await UserAsync(host, "off@example.com", "Dina Disabled", "editor", disabled: true);
        await UserAsync(host, "invited@example.com", "Ivar Invited", "editor", signedIn: false);
        Named(await ApproversAsync(writer, changeset), you: false, 3, "Berit Both", "Carl Configured", "Kari Nord");
        Named(await AskAsync(writer, page), you: false, 3, "Berit Both", "Carl Configured", "Kari Nord");

        // A few are named, and all are counted: also those without a name, or whose name is an address.
        await UserAsync(host, "unnamed@example.com", null, "editor");
        await UserAsync(host, "address@example.com", "address@example.com", "editor");
        await UserAsync(host, "anna@example.com", "Anna Aas", "admin");
        Named(await ApproversAsync(writer, changeset), you: false, 6, "Anna Aas", "Berit Both", "Carl Configured");

        // The same while it waits, and nothing once it is finished.
        (await writer.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(writer, changeset), you: false, 6, "Anna Aas", "Berit Both", "Carl Configured");
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);
        Assert.Null(await ApproversAsync(writer, changeset));
    }

    [Fact]
    public async Task With_four_eyes_whoever_wrote_to_it_is_not_named_and_without_it_whoever_asks_is_told_they_can_themselves()
    {
        await using (var one = await StartAsync())
        {
            await UserAsync(one, "kari@example.com", "Kari Nord", "editor");
            using var alone = await SignInAsync(one, "kari@example.com");
            var (page, changeset) = await WorkAsync(one, alone);
            Named(await ApproversAsync(alone, changeset), you: true, 0);
            Named(await AskAsync(alone, page), you: true, 0);
        }

        await using var host = await StartAsync(new() { ["Aronia:Approvals:FourEyes"] = "true" });
        await UserAsync(host, "kari@example.com", "Kari Nord", "editor");
        await UserAsync(host, "ola@example.com", "Ola Berg", "editor");
        using var kari = await SignInAsync(host, "kari@example.com");
        using var ola = await SignInAsync(host, "ola@example.com");
        var (entry, work) = await WorkAsync(host, kari);
        Named(await ApproversAsync(kari, work), you: false, 1, "Ola Berg");
        Named(await AskAsync(kari, entry), you: false, 1, "Ola Berg");
        Named(await ApproversAsync(ola, work), you: true, 0);
        (await ola.PatchJson($"entries/{entry}", new JsonObject { ["changeset"] = work, ["set"] = new JsonObject { ["summary"] = "Also Ola's" } })).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(kari, work), you: false, 0);
        Counted(await ApproversAsync(host.Authoring, work), you: true, 0);

        // The local developer wrote to it too, so nobody is left: that is an answer, not the lack of one.
        (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["changeset"] = work, ["set"] = new JsonObject { ["heading"] = "And the developer's" } })).Expect(HttpStatusCode.OK);
        Counted(await ApproversAsync(kari, work), you: false, 0);
    }

    [Fact]
    public async Task Someone_with_limited_grants_is_named_only_where_every_entry_is_theirs_to_approve()
    {
        await using var host = await StartAsync();
        await UserAsync(host, Writer, "Wilma Writer", "author");
        using var writer = await SignInAsync(host, Writer);
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var blog = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", site: "main", parent: home));
        var post = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("first", site: "main", parent: blog));
        await UserAsync(host, "site@example.com", "Mia Main", "editor", new GrantLimits { Site = "main" });
        await UserAsync(host, "docs@example.com", "Dag Docs", "editor", new GrantLimits { Site = "docs" });
        await UserAsync(host, "tree@example.com", "Bo Blog", "editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(blog) });
        await UserAsync(host, "type@example.com", "Tor Type", "editor", new GrantLimits { Types = ["author"] });
        await UserAsync(host, "locale@example.com", "Liv Locale", "editor", new GrantLimits { Locales = ["nb"] });
        foreach (var entry in new[] { home, post })
        {
            (await writer.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        }
        Named(await AskAsync(writer, post), you: false, 2, "Bo Blog", "Mia Main");
        Named(await AskAsync(writer, home), you: false, 1, "Mia Main");
        Named(await AskAsync(writer, post, home), you: false, 1, "Mia Main");

        // The changeset they are moved into says the same.
        var changeset = await Cs.CreateAsync(host);
        (await writer.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = post, ["move"] = true })).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(writer, changeset), you: false, 2, "Bo Blog", "Mia Main");
        (await writer.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = home, ["move"] = true })).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(writer, changeset), you: false, 1, "Mia Main");
    }

    [Fact]
    public async Task Where_there_is_nothing_to_approve_nobody_is_named()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var blog = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("blog", site: "main", parent: home));
        await UserAsync(host, Writer, "Wilma Writer", "author", new GrantLimits { Site = "main" });
        await UserAsync(host, "all@example.com", "Alma All", "editor");
        await UserAsync(host, "docs@example.com", "Dag Docs", "editor", new GrantLimits { Site = "docs" });
        await UserAsync(host, "tree@example.com", "Bo Blog", "editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(blog) });
        await UserAsync(host, "type@example.com", "Tor Type", "editor", new GrantLimits { Types = ["author"] });
        using var writer = await SignInAsync(host, Writer);

        // Pages without an edit, alone and together; beside an edited one, that one decides.
        await NothingAsync(writer, home);
        await NothingAsync(writer, home, blog);
        (await writer.PatchJson($"entries/{blog}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        Named(await AskAsync(writer, blog), you: false, 2, "Alma All", "Bo Blog");
        Named(await AskAsync(writer, blog, home), you: false, 2, "Alma All", "Bo Blog");

        // A changeset that is empty, holds an edit, and is empty again.
        var changeset = (string)(await writer.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        Assert.Null(await ApproversAsync(writer, changeset));
        (await writer.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = blog, ["move"] = true })).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(writer, changeset), you: false, 2, "Alma All", "Bo Blog");
        await NothingAsync(writer, blog);
        (await writer.PostConfirmed($"changesets/{changeset}/entries/{blog}/remove", new JsonObject { ["move"] = true })).Expect(HttpStatusCode.OK);
        Assert.Null(await ApproversAsync(writer, changeset));

        // Published since: nothing is left of the edit in the shared draft.
        (await host.Authoring.PostConfirmed($"entries/{blog}/publish")).Expect(HttpStatusCode.OK);
        await NothingAsync(writer, blog);

        // An edit set back to what is published, and one whose value was published since by another way.
        async Task HeadingAsync(HttpClient client, string? layer, string heading) =>
            (await client.PatchJson($"entries/{blog}", new JsonObject { ["changeset"] = layer, ["set"] = new JsonObject { ["heading"] = heading } })).Expect(HttpStatusCode.OK);
        await HeadingAsync(writer, changeset, "Again");
        Named(await ApproversAsync(writer, changeset), you: false, 2, "Alma All", "Bo Blog");
        await HeadingAsync(writer, changeset, "Edited");
        Assert.Null(await ApproversAsync(writer, changeset));
        await HeadingAsync(writer, changeset, "Again");
        await HeadingAsync(host.Authoring, null, "Again");
        (await host.Authoring.PostConfirmed($"entries/{blog}/publish")).Expect(HttpStatusCode.OK);
        Assert.Null(await ApproversAsync(writer, changeset));

        // A structural change alone is something to approve, until the same was done by another way.
        var gone = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Gone" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PostConfirmed($"entries/{blog}/delete", new JsonObject { ["changeset"] = gone })).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(writer, gone), you: false, 2, "Alma All", "Bo Blog");
        (await host.Authoring.PostConfirmed($"entries/{blog}/delete")).Expect(HttpStatusCode.OK);
        Assert.Null(await ApproversAsync(writer, gone));
    }

    [Fact]
    public async Task Entries_whoever_asks_cannot_read_still_decide_who_is_named()
    {
        await using var host = await StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var docs = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs", site: "docs"));
        await UserAsync(host, Writer, "Wilma Writer", "author", new GrantLimits { Site = "main" });
        await UserAsync(host, "all@example.com", "Alma All", "editor");
        await UserAsync(host, "main@example.com", "Mia Main", "editor", new GrantLimits { Site = "main" });
        await UserAsync(host, "docs@example.com", "Dag Docs", "editor", new GrantLimits { Site = "docs" });
        using var writer = await SignInAsync(host, Writer);
        var changeset = (string)(await writer.PostJson("changesets", new JsonObject { ["title"] = "Both" })).Expect(HttpStatusCode.Created).Json["id"]!;
        async Task EditAsync(HttpClient client, string entry) =>
            (await client.PatchJson($"entries/{entry}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "Edited" } })).Expect(HttpStatusCode.OK);
        await EditAsync(writer, home);
        Named(await ApproversAsync(writer, changeset), you: false, 2, "Alma All", "Mia Main");
        await EditAsync(host.Authoring, docs);
        Named(await ApproversAsync(writer, changeset), you: false, 1, "Alma All");
        // Only the one they can't read is left: it decides alone.
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/entries/{home}/remove")).Expect(HttpStatusCode.OK);
        Named(await ApproversAsync(writer, changeset), you: false, 2, "Alma All", "Dag Docs");
    }

    [Fact]
    public async Task Only_someone_who_may_work_with_it_is_told()
    {
        await using var host = await StartAsync();
        await UserAsync(host, "kari@example.com", "Kari Nord", "editor");
        await UserAsync(host, Writer, "Wilma Writer", "author");
        await UserAsync(host, "reader@example.com", "Rune Reader", "viewer");
        await UserAsync(host, "docs@example.com", "Dag Docs", "author", new GrantLimits { Site = "docs" });
        await UserAsync(host, "reads@example.com", "Randi Reads", [new GrantedRole("viewer", GrantLimits.None), new GrantedRole("author", new GrantLimits { Site = "docs" })]);
        using var writer = await SignInAsync(host, Writer);
        var (page, changeset) = await WorkAsync(host, writer);

        // One who only reads it gets the changeset without the names.
        foreach (var user in new[] { "reader@example.com", "reads@example.com" })
        {
            using var client = await SignInAsync(host, user);
            Assert.Null(await ApproversAsync(client, changeset));
            (await client.PostJson("entries/approvers", Of(page))).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        }

        // For one who doesn't read the site, neither is there.
        using var docs = await SignInAsync(host, "docs@example.com");
        (await docs.GetJson($"changesets/{changeset}")).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        (await docs.PostJson("entries/approvers", Of(page))).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await writer.PostJson("entries/approvers", Of(page, Guid.NewGuid().ToString()))).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        (await writer.PostJson("entries/approvers", Of())).Expect(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_role_from_a_provider_counts_as_long_as_it_does_for_an_approval()
    {
        await using var host = await StartAsync();
        await UserAsync(host, Writer, "Wilma Writer", "author");
        await UserAsync(host, "mapped@example.com", "Pia Provider", [new GrantedRole("editor", GrantLimits.None)], source: "provider:entra");
        using var writer = await SignInAsync(host, Writer);
        var (_, changeset) = await WorkAsync(host, writer);
        Named(await ApproversAsync(writer, changeset), you: false, 1, "Pia Provider");
        host.Clock.Advance(TimeSpan.FromDays(8));
        Named(await ApproversAsync(writer, changeset), you: false, 0);
    }

    [Fact]
    public async Task Many_approvers_take_no_more_reads_than_one()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Counts Postgres round trips; what is read is decided in the core, for both storages.");
        await using var host = await StartAsync();
        await UserAsync(host, Writer, "Wilma Writer", "author");
        using var writer = await SignInAsync(host, Writer);
        var (page, changeset) = await WorkAsync(host, writer);
        await UserAsync(host, "first@example.com", "Person 00", "editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(page) });
        async Task<long> ReadsAsync()
        {
            await ApproversAsync(writer, changeset);
            return await DerivedDraftRouteTests.RoundTripsAsync(host, () => ApproversAsync(writer, changeset));
        }
        var one = await ReadsAsync();
        for (var i = 1; i < 20; i++)
        {
            await UserAsync(host, $"p{i}@example.com", $"Person {i:00}", "editor", new GrantLimits { Site = "main", Subtree = Guid.Parse(page) });
        }
        Assert.Equal(one, await ReadsAsync());
        Named(await ApproversAsync(writer, changeset), you: false, 20, "Person 00", "Person 01", "Person 02");
    }
}
