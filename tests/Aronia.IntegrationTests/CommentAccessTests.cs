using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>Who reads, writes, resolves and deletes comments (docs/spec/15-comments.md#who).</summary>
public sealed class CommentAccessTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";
    private const string Nora = "nora@example.com";
    private const string Viewer = "viewer@example.com";
    private const string MainEditor = "main@example.com";

    /// <summary>An editor of main who reads docs: the write limit is narrower than what they read.</summary>
    private const string Mixed = "mixed@example.com";

    private const string Withholding = "withholding";
    private const string Confined = "confined";

    /// <summary>The same person's with and without an agent's mark, and without users.manage.</summary>
    private const string Editing = "editing";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Func<Guid?>? only = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity();
            cms.Services.TransformActors(a => a.Client switch
            {
                Editing => a with { Permissions = [Permissions.ContentRead, Permissions.ContentWrite] },
                Withholding => a with { WithholdsPersonalData = true },
                Confined => a with { ConfinedTo = only?.Invoke() ?? Guid.Empty, Agent = true },
                _ => a,
            });
        }, configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Nora}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Viewer}:Roles:0"] = "viewer",
            [$"Aronia:Access:Grants:{MainEditor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{MainEditor}:Site"] = "main",
            ["Aronia:Access:Grants:edits:User"] = Mixed,
            ["Aronia:Access:Grants:edits:Roles:0"] = "editor",
            ["Aronia:Access:Grants:edits:Site"] = "main",
            ["Aronia:Access:Grants:reads:User"] = Mixed,
            ["Aronia:Access:Grants:reads:Roles:0"] = "viewer",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static async Task<(string Main, string Docs, string Shared)> EntriesAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        return (await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main")), root, author);
    }

    [Fact]
    public async Task A_reader_of_one_site_gets_its_comments_and_the_shared_ones_and_no_trace_of_the_others()
    {
        await using var host = await StartAsync();
        var (main, docs, shared) = await EntriesAsync(host);
        using var limited = await ClientAsync(host, MainEditor);
        var mine = (string)(await Comments.CreateAsync(host, main, client: limited))["id"]!;
        var about = (string)(await Comments.CreateAsync(host, shared))["id"]!;
        var hidden = (string)(await Comments.CreateAsync(host, docs))["id"]!;

        var list = await Comments.ListAsync(host, client: limited);
        Assert.Equal(2, (int)list["total"]!);
        Assert.Equal(new[] { mine, about }.Order(), Comments.Ids(list).Order());
        Assert.Equal(0, (int)(await Comments.ListAsync(host, "?ids=" + hidden, limited))["total"]!);
        (await Comments.AskAsync(host, "?site=docs", limited)).Problem(HttpStatusCode.NotFound, "not_found", "site");
        // Another site's entry is left out as one that isn't there is, and says nothing of the others.
        foreach (var unseen in new[] { docs, Guid.CreateVersion7().ToString() })
        {
            Assert.Equal("""{"items":[],"total":0,"next":null}""", (await Comments.ListAsync(host, "?entries=" + unseen, limited)).ToJsonString());
            Assert.Equal([mine], Comments.Ids(await Comments.ListAsync(host, $"?entries={main}&entries={unseen}", limited)));
        }
        (await limited.PostJson("comments", new JsonObject { ["entry"] = docs, ["body"] = "Hm." })).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        var changeset = await Cs.CreateAsync(host);
        foreach (var (action, body) in new[] { ("replies", new JsonObject { ["body"] = "Hm." }), ("fixed", new JsonObject { ["changeset"] = changeset }), ("resolve", null), ("reopen", null), ("delete", (JsonObject?)null) })
        {
            (await limited.PostJson($"comments/{hidden}/{action}", body)).Problem(HttpStatusCode.NotFound, "not_found", "comment");
        }
    }

    [Fact]
    public async Task Writing_a_comment_takes_the_right_to_write_somewhere_and_to_read_the_entry()
    {
        await using var host = await StartAsync();
        var (main, docs, _) = await EntriesAsync(host);
        using var viewer = await ClientAsync(host, Viewer);
        using var mixed = await ClientAsync(host, Mixed);
        // They may not change the docs site, and still say what is wrong there.
        (await mixed.PatchJson($"entries/{docs}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "No" } })).Expect(HttpStatusCode.Forbidden);
        var comment = (string)(await Comments.CreateAsync(host, docs, client: mixed))["id"]!;
        Assert.Equal([comment], Comments.Ids(await Comments.ListAsync(host, client: viewer)));
        (await viewer.PostJson("comments", new JsonObject { ["entry"] = main, ["body"] = "Hm." })).Expect(HttpStatusCode.Forbidden);
        foreach (var (action, body) in new[] { ("replies", new JsonObject { ["body"] = "Hm." }), ("resolve", (JsonObject?)null), ("delete", null) })
        {
            (await viewer.PostJson($"comments/{comment}/{action}", body)).Expect(HttpStatusCode.Forbidden);
        }

        // The changeset is content: a mark in it takes the right to write there.
        var changeset = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, docs, changeset, new JsonObject { ["heading"] = "New" }, "en")).Expect(HttpStatusCode.OK);
        (await mixed.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await Cs.PatchAsync(host, main, changeset, new JsonObject { ["heading"] = "New" })).Expect(HttpStatusCode.OK);
        (await mixed.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_mark_in_a_changeset_the_reader_doesnt_see_says_only_that_it_is_fixed()
    {
        await using var host = await StartAsync();
        var (main, docs, _) = await EntriesAsync(host);
        var changeset = await Cs.CreateAsync(host, "Secret plans");
        (await Cs.PatchAsync(host, docs, changeset, new JsonObject { ["heading"] = "New" }, "en")).Expect(HttpStatusCode.OK);
        var comment = await Comments.FixAsync(host, (string)(await Comments.CreateAsync(host, main))["id"]!, changeset);
        using var limited = await ClientAsync(host, MainEditor);
        var fix = Assert.Single((await Comments.ListAsync(host, client: limited))["items"]!.AsArray())!["fixedIn"]!;
        Assert.Equal((null, null, null, null), (fix["changeset"], fix["title"], fix["state"], fix["owner"]));
        Assert.NotNull(fix["by"]);
        (await Comments.AskAsync(host, "?fixedIn=" + changeset, limited)).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
        (await limited.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = changeset })).Problem(HttpStatusCode.NotFound, "not_found", "changeset");
    }

    [Fact]
    public async Task An_agent_answers_and_marks_fixed_and_a_person_resolves()
    {
        await using var host = await StartAsync();
        var (main, _, _) = await EntriesAsync(host);
        var comment = (string)(await Comments.CreateAsync(host, main))["id"]!;
        using var agent = Comments.AgentOf(host);
        var answered = (await agent.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "I can't tell." })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)Assert.Single(answered["replies"]!.AsArray())!["agent"]!);
        (await agent.PostJson($"comments/{comment}/resolve")).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        (await agent.PostJson($"comments/{comment}/reopen")).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        var marked = (await agent.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = await Cs.CreateAsync(host), ["reply"] = "Done." })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(("open", true, 2), ((string?)marked["state"], (bool)marked["fixedIn"]!["agent"]!, marked["replies"]!.AsArray().Count));
    }

    [Fact]
    public async Task The_writer_deletes_a_comment_and_so_does_whoever_manages_users()
    {
        await using var host = await StartAsync();
        var (main, _, _) = await EntriesAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var comment = (string)(await Comments.CreateAsync(host, main, client: kari))["id"]!;
        var reply = (string)(await ola.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Hm." })).Expect(HttpStatusCode.OK).Json["replies"]![0]!["id"]!;

        var seen = Assert.Single((await Comments.ListAsync(host, client: ola))["items"]!.AsArray())!;
        Assert.Equal((false, true), ((bool)seen["mayDelete"]!, (bool)seen["replies"]![0]!["mayDelete"]!));
        (await ola.PostConfirmed($"comments/{comment}/delete")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await kari.PostConfirmed($"comments/{comment}/delete", new JsonObject { ["reply"] = reply })).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ola.PostConfirmed($"comments/{comment}/delete", new JsonObject { ["reply"] = Guid.CreateVersion7().ToString() })).Problem(HttpStatusCode.NotFound, "not_found", "comment");
        (await ola.PostConfirmed($"comments/{comment}/delete", new JsonObject { ["reply"] = reply })).Expect(HttpStatusCode.OK);
        Assert.Empty(Assert.Single((await Comments.ListAsync(host))["items"]!.AsArray())!["replies"]!.AsArray());
        (await ola.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Again." })).Expect(HttpStatusCode.OK);
        (await kari.PostConfirmed($"comments/{comment}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT (SELECT count(*) FROM aronia.comments) + (SELECT count(*) FROM aronia.comment_replies)"));

        // An agent deletes what it wrote itself, not what the person it works for did; the person deletes both.
        using var person = host.CreateAuthoringClient();
        person.DefaultRequestHeaders.Add("Aronia-Client", Editing);
        using var agent = Comments.AgentOf(host, Editing);
        var persons = (string)(await Comments.CreateAsync(host, main, client: person))["id"]!;
        var agents = new[] { (string)(await Comments.CreateAsync(host, main, client: agent))["id"]!, (string)(await Comments.CreateAsync(host, main, client: agent))["id"]! };
        (await agent.PostConfirmed($"comments/{persons}/delete")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await agent.PostConfirmed($"comments/{agents[0]}/delete")).Expect(HttpStatusCode.OK);
        (await person.PostConfirmed($"comments/{agents[1]}/delete")).Expect(HttpStatusCode.OK);
        (await person.PostConfirmed($"comments/{persons}/delete")).Expect(HttpStatusCode.OK);
        var other = (string)(await Comments.CreateAsync(host, main, client: kari))["id"]!;
        (await host.Authoring.PostConfirmed($"comments/{other}/delete")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_quote_from_personal_data_is_withheld_from_who_doesnt_get_it()
    {
        await using var host = await StartAsync();
        var author = await Entries.CreateAsync(host, new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "kari@private.example" } });
        await Comments.CreateAsync(host, author, anchor: new() { ["path"] = "email", ["quote"] = "private", ["before"] = "kari@", ["after"] = ".example" });
        host.Clock.Advance(TimeSpan.FromSeconds(1));
        var open = await Comments.CreateAsync(host, author, anchor: new() { ["path"] = "name", ["quote"] = "Kari" });
        using var reader = host.CreateAuthoringClient();
        reader.DefaultRequestHeaders.Add("Aronia-Client", Withholding);
        var items = (await Comments.ListAsync(host, client: reader))["items"]!.AsArray();
        var (personal, plain) = (items[0]!["anchor"]!, items[1]!["anchor"]!);
        Assert.Equal(("email", null, null, null, true), ((string?)personal["path"], personal["quote"], personal["before"], personal["after"], (bool)personal["withheld"]!));
        Assert.Equal(("Kari", null), ((string?)plain["quote"], plain["withheld"]));
        var answer = (await reader.PostJson($"comments/{items[0]!["id"]}/replies", new JsonObject { ["body"] = "Hm." })).Expect(HttpStatusCode.OK).Json;
        Assert.DoesNotContain("private", answer.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("Kari", (string?)open["anchor"]!["quote"]);
    }

    [Fact]
    public async Task A_confined_assistant_marks_fixed_only_in_its_changeset()
    {
        Guid? only = null;
        await using var host = await StartAsync(() => only);
        var (main, _, _) = await EntriesAsync(host);
        var comment = (string)(await Comments.CreateAsync(host, main))["id"]!;
        var own = await Cs.CreateAsync(host, "The conversation's");
        only = Guid.Parse(own);
        using var assistant = host.CreateAuthoringClient();
        assistant.DefaultRequestHeaders.Add("Aronia-Client", Confined);
        (await assistant.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = await Cs.CreateAsync(host) })).Problem(HttpStatusCode.Forbidden, "refused", "outsideChangeset");
        (await assistant.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Looking." })).Expect(HttpStatusCode.OK);
        (await assistant.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = own })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_deleted_user_leaves_comments_without_their_name()
    {
        await using var host = await StartAsync();
        var (main, _, _) = await EntriesAsync(host);
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = Nora, ["name"] = "Nora", ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        using var nora = await ClientAsync(host, Nora);
        var comment = (string)(await Comments.CreateAsync(host, main, client: nora))["id"]!;
        (await nora.PostJson($"comments/{comment}/fixed", new JsonObject { ["changeset"] = await Cs.CreateAsync(host), ["reply"] = "Done." })).Expect(HttpStatusCode.OK);
        var resolved = (string)(await Comments.CreateAsync(host, main))["id"]!;
        (await nora.PostJson($"comments/{resolved}/resolve")).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostConfirmed($"users/{Nora}/delete")).Expect(HttpStatusCode.OK);
        var left = (await Comments.ListAsync(host, "?state=all"))["items"]!.AsArray();
        Assert.Equal(2, left.Count);
        Assert.DoesNotContain("nora", left.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        var written = left.Single(i => (string?)i!["id"] == comment)!;
        Assert.All(new[] { written["author"], written["fixedIn"]!["by"], written["replies"]![0]!["author"], left.Single(i => (string?)i!["id"] == resolved)!["resolvedBy"] },
            actor => Assert.StartsWith("deleted-user:", (string?)actor!["id"], StringComparison.Ordinal));
    }
}
