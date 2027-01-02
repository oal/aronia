using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Statistics;

namespace Aronia.IntegrationTests;

/// <summary>
/// What the core gives the admin assistant (M22-B, docs/spec/08-agents.md#the-admin-assistant-m22): its tools marked in the
/// catalog (<c>[McpTool(Assistant = true)]</c>, <c>list_tree</c> on <c>sites.tree</c>), <c>[PersonalData]</c> withheld from
/// its entry reads, the person's own leases not counting against its writes, and <c>changesets.list</c>'s
/// <c>authorClient</c>. The assistant's actor is the person's user through <see cref="Actor.AssistantClient"/>, an agent.
/// </summary>
public sealed class AssistantCoreTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The tools 08 lists under "Its tools".</summary>
    private static readonly string[] AssistantTools =
    [
        "add_locale", "check_address", "create_entry", "delete_entry", "diff_versions", "find_entries", "get_changeset", "get_entry", "get_history", "get_version", "list_comments", "list_redirects", "list_tree",
        "mark_comment_fixed", "move_entry", "reply_to_comment", "request_review", "restore_version", "search", "update_entry", "validate_changeset", "where_used",
    ];

    private static Task<AroniaTestHost> StartAsync(bool blocking = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
        });

    /// <summary>The assistant acting for <paramref name="user"/>, as <c>Aronia.Assistant</c> builds it.</summary>
    private static Actor Assistant(AroniaTestHost host, string user, bool withhold = true) =>
        Actor.ForUser(user, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"], Actor.AssistantClient) with
        {
            Agent = true,
            Assistant = true,
            WithholdsPersonalData = withhold,
        };

    private static Task<T> AsAsync<T>(AroniaTestHost host, Actor actor, IOperation<T> operation) =>
        host.Executor.ExecuteAsync(operation, new ExecutionOptions(actor));

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    [Fact]
    public async Task The_catalog_marks_the_assistants_tools_and_lists_the_tree_as_an_MCP_tool()
    {
        await using var host = await StartAsync();
        var items = (await host.Authoring.GetJson("operations")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();

        var marked = items.Where(o => o!["mcpTool"] is JsonObject tool && (bool)tool["assistant"]!).Select(o => (string)o!["mcpTool"]!["name"]!).Order(StringComparer.Ordinal);
        Assert.Equal(AssistantTools, marked);
        // Everything else the MCP servers offer says so too, and never publishing, approving or the platform.
        var unmarked = items.Where(o => o!["mcpTool"] is JsonObject tool && !(bool)tool["assistant"]!).Select(o => (string)o!["mcpTool"]!["name"]!).ToList();
        Assert.Contains("publish_changeset", unmarked);
        Assert.Contains("create_changeset", unmarked);
        Assert.Contains("set_entry_visibility", unmarked);

        var tree = items.Single(o => (string?)o!["name"] == "sites.tree")!["mcpTool"]!;
        Assert.Equal("list_tree", (string?)tree["name"]);
        Assert.Equal("List the page tree", (string?)tree["title"]);
        Assert.True((bool)tree["annotations"]!["readOnlyHint"]!);
        Assert.False((bool)tree["annotations"]!["destructiveHint"]!);

        // The core's catalog carries the same flag the generator read from the attribute.
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        Assert.Equal(AssistantTools, catalog.Operations.Where(o => o.Metadata.McpTool is { Assistant: true }).Select(o => o.Metadata.McpTool!.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task The_statistics_module_gives_the_assistant_three_tools_where_the_host_has_it()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddStatistics());
        var tools = host.Services.GetRequiredService<OperationCatalog>().Operations.Where(o => o.Metadata.McpTool is not null)
            .ToDictionary(o => o.Metadata.McpTool!.Name, o => o.Metadata.McpTool!.Assistant);

        Assert.Equal(AssistantTools.Concat(["entry_statistics", "list_findings", "site_searches"]).Order(StringComparer.Ordinal), tools.Where(t => t.Value).Select(t => t.Key).Order(StringComparer.Ordinal));
        Assert.False(tools["page_statistics"]);
        Assert.False(tools["missing_pages"]);
    }

    [Fact]
    public async Task The_assistants_entry_reads_leave_personal_data_out_and_name_it_withheld()
    {
        await using var host = await StartAsync();
        var written = await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari Nordmann", ["email"] = "kari@example.com", ["bio"] = "Writes" },
        });
        var author = written.Entry.Id;
        var quiet = (await host.ExecuteAsync(new CreateEntry { Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Ola" } })).Entry.Id;
        await host.PublishAsync(author);
        var assistant = Assistant(host, Kari);

        // entries.get: the value is gone, the field is named; a person's read has it.
        var read = await AsAsync(host, assistant, new GetEntry { Entry = new EntryRef(author), Locale = "en" });
        Assert.False(read.Fields.ContainsKey("email"));
        // A computed value that is personal data goes as a field does.
        Assert.False(read.Fields.ContainsKey("emailLine"));
        Assert.Equal(["email", "emailLine"], read.Withheld);
        Assert.Equal("Kari Nordmann", read.Sys.Title);
        Assert.Equal("Writes", (string?)read.Fields["bio"]);
        var person = await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Locale = "en" });
        Assert.Equal("kari@example.com", (string?)person.Fields["email"]);
        Assert.Equal("Email: kari@example.com", (string?)person.Fields["emailLine"]);
        Assert.Null(person.Withheld);
        // Without a value there is nothing to withhold; without the flag (SendPersonalData) nothing is withheld.
        var empty = await AsAsync(host, assistant, new GetEntry { Entry = new EntryRef(quiet), Locale = "en" });
        Assert.Null(empty.Withheld);
        Assert.Equal("kari@example.com", (string?)(await AsAsync(host, Assistant(host, Kari, withhold: false), new GetEntry { Entry = new EntryRef(author), Locale = "en" })).Fields["email"]);

        // Over HTTP the result names it beside the fields.
        var json = System.Text.Json.JsonSerializer.SerializeToNode(read, Json.AroniaJsonContext.Default.EntryView)!;
        Assert.Equal("email", (string?)json["withheld"]![0]);
        Assert.Null(System.Text.Json.JsonSerializer.SerializeToNode(person, Json.AroniaJsonContext.Default.EntryView)!["withheld"]);

        // A write's result is withheld alike, and the field it didn't name keeps its value.
        var changeset = (await AsAsync(host, assistant, new CreateChangeset { Title = "Assistant: shorter bio" })).Id;
        var updated = await AsAsync(host, assistant, new UpdateEntry { Entry = new EntryRef(author), Locale = "en", Set = new JsonObject { ["bio"] = "Short" }, Changeset = changeset });
        Assert.False(updated.Entry.Fields.ContainsKey("email"));
        Assert.Equal(["email", "emailLine"], updated.Entry.Withheld);
        var inChangeset = await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Locale = "en", Changeset = changeset });
        Assert.Equal("kari@example.com", (string?)inChangeset.Fields["email"]);
        Assert.Equal("Short", (string?)inChangeset.Fields["bio"]);

        // entries.getVersion and a published version read by id (id@version).
        var versions = await AsAsync(host, assistant, new ListVersions { Entry = new EntryRef(author), Kind = "published" });
        var version = versions.Items.First(v => v.Locale is null).Id;
        var held = await AsAsync(host, assistant, new GetVersion { Entry = new EntryRef(author), Version = version });
        Assert.False(held.Fields.ContainsKey("email"));
        Assert.Equal(["email"], held.Withheld);
        Assert.Equal("kari@example.com", (string?)(await host.ExecuteAsync(new GetVersion { Entry = new EntryRef(author), Version = version })).Fields["email"]);
        var asOf = await AsAsync(host, assistant, new GetEntry { Entry = new EntryRef(author) with { Version = version }, Locale = "en" });
        Assert.Equal(["email", "emailLine"], asOf.Withheld);

        // The assistant may still set the field when the person tells it the value: no write is refused.
        var set = await AsAsync(host, assistant, new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = "kari@example.org" }, Changeset = changeset });
        Assert.Equal(["email", "emailLine"], set.Entry.Withheld);
        Assert.Equal("kari@example.org", (string?)(await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Changeset = changeset })).Fields["email"]);
    }

    [Fact]
    public async Task The_assistants_write_results_withhold_personal_data_in_changes_undo_and_conflicts()
    {
        await using var host = await StartAsync();
        var author = (await host.ExecuteAsync(new CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari Nordmann", ["email"] = "kari.private@example.com", ["internalNote"] = "old note" },
        })).Entry.Id;
        await host.PublishAsync(author);
        var assistant = Assistant(host, Kari);
        var changeset = (await AsAsync(host, assistant, new CreateChangeset { Title = "Assistant: new address" })).Id;
        var update = new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = "kari.new@example.com", ["internalNote"] = "new note" }, Changeset = changeset };
        static string Text(object result) => System.Text.Json.JsonSerializer.Serialize(result, Json.AroniaJsonContext.Default.EntryWriteResult);

        // The dry run and the write: the change is named, its values aren't there, and the undo leaves the field out.
        var dry = await host.Executor.ExecuteAsync(update, new ExecutionOptions(assistant, DryRun: true), TestContext.Current.CancellationToken);
        var written = await AsAsync(host, assistant, update);
        foreach (var result in new[] { dry, written })
        {
            Assert.DoesNotContain("@example.com", Text(result).Replace(Kari, "", StringComparison.Ordinal), StringComparison.Ordinal);
            var email = result.Changes.Single(c => c.Path == "email");
            Assert.True(email.Withheld);
            Assert.Null(email.Before);
            Assert.Null(email.After);
            var note = result.Changes.Single(c => c.Path == "internalNote");
            Assert.Null(note.Withheld);
            Assert.Equal("old note", (string?)note.Before);
            Assert.Equal(["email"], result.Undo!.Withheld);
            Assert.Equal(["internalNote"], result.Undo.Input["set"]!.AsObject().Select(f => f.Key));
        }
        // A write of nothing else has no undo to offer: putting a null back would clear the field.
        Assert.Null((await AsAsync(host, assistant, update with { Set = new JsonObject { ["email"] = "kari.third@example.com" } })).Undo);
        // The person's own write shows what it did.
        var person = await host.ExecuteAsync(update with { Set = new JsonObject { ["email"] = "kari.fourth@example.com" } });
        Assert.Equal("kari.third@example.com", (string?)person.Changes.Single().Before);
        Assert.Null(person.Changes.Single().Withheld);
        Assert.NotNull(person.Undo);

        // Restoring a version is a write as any other.
        var version = (await AsAsync(host, assistant, new ListVersions { Entry = new EntryRef(author), Kind = "published" })).Items.First(v => v.Locale is null).Id;
        var restored = await AsAsync(host, assistant, new RestoreVersion { Entry = new EntryRef(author), Version = version, Changeset = changeset });
        Assert.Contains(restored.Changes, c => c.Path == "email" && c.Withheld == true);
        Assert.DoesNotContain("@example.com", Text(restored).Replace(Kari, "", StringComparison.Ordinal), StringComparison.Ordinal);

        // A conflict marker names the field, without the published value or the draft's, in a write's result and in a read.
        await AsAsync(host, assistant, update with { Set = new JsonObject { ["email"] = "kari.mine@example.com" } });
        await host.ExecuteAsync(new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = "kari.theirs@example.com" }, Target = "shared" });
        await host.PublishAsync(author);
        var conflicted = await AsAsync(host, assistant, update with { Set = new JsonObject { ["internalNote"] = "another" } });
        var read = await AsAsync(host, assistant, new GetEntry { Entry = new EntryRef(author), Changeset = changeset });
        foreach (var marker in new[] { conflicted.Draft!.Conflicts, read.Sys.Conflicts! }.Select(m => Assert.Single(m)!))
        {
            Assert.Equal("email", (string?)marker["field"]);
            Assert.True((bool)marker["withheld"]!);
            Assert.Null(marker["theirs"]);
            Assert.Null(marker["mine"]);
        }
        var own = await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Changeset = changeset });
        Assert.Equal("kari.theirs@example.com", (string?)Assert.Single(own.Sys.Conflicts!)!["theirs"]);
    }

    [Fact]
    public async Task The_persons_own_leases_dont_count_against_the_assistant_and_others_still_do()
    {
        await using var host = await StartAsync();
        var (article, changeset) = await LeasedArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var assistant = Assistant(host, Kari);

        // Kari's own form (her lease) on the variant: her assistant's write meets no lease.
        (await kari.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["changeset"] = changeset.ToString() })).Expect(HttpStatusCode.OK);
        var mine = await AsAsync(host, assistant, Heading(article, changeset, "By the assistant"));
        Assert.DoesNotContain(mine.Warnings, w => w.Code == "leasedBy");

        // Another agent acting for Kari is a holder of its own: her lease warns it, as before.
        var claude = Actor.ForUser(Kari, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"], "claude-code") with { Agent = true };
        var other = await AsAsync(host, claude, Heading(article, changeset, "By another agent"));
        Assert.Contains(other.Warnings, w => w.Code == "leasedBy");

        // Ola's lease (on the nb variant, and the entry for the invariant part) warns Kari's assistant.
        (await ola.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "nb", ["changeset"] = changeset.ToString() })).Expect(HttpStatusCode.OK);
        var theirs = await AsAsync(host, assistant, Heading(article, changeset, "Av assistenten", "nb"));
        Assert.Contains(theirs.Warnings, w => w.Code == "leasedBy" && w.Message.Contains(Ola, StringComparison.Ordinal));
        Assert.DoesNotContain(theirs.Warnings, w => w.Message.Contains(Kari, StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_blocking_leases_the_persons_own_lease_lets_the_assistant_write_and_anothers_refuses_it()
    {
        await using var host = await StartAsync(blocking: true);
        var (article, changeset) = await LeasedArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var assistant = Assistant(host, Kari);

        (await kari.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["changeset"] = changeset.ToString() })).Expect(HttpStatusCode.OK);
        var written = await AsAsync(host, assistant, Heading(article, changeset, "By the assistant"));
        Assert.Equal("By the assistant", (string?)written.Entry.Fields["heading"]);

        (await ola.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "nb", ["changeset"] = changeset.ToString() })).Expect(HttpStatusCode.OK);
        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => AsAsync(host, assistant, Heading(article, changeset, "Av assistenten", "nb")));
        Assert.Equal("draftLeased", refused.Problem.Reason);
    }

    [Fact]
    public async Task Changesets_list_finds_the_ones_written_through_the_assistants_client()
    {
        await using var host = await StartAsync();
        var (article, _) = await LeasedArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        var assistant = Assistant(host, Kari);

        var theAssistants = (await AsAsync(host, assistant, new CreateChangeset { Title = "Assistant: shorter headings" })).Id;
        await AsAsync(host, assistant, Heading(article, theAssistants, "Shorter"));
        // One Kari wrote herself, and one she wrote to herself after her assistant did: the client is recorded per write.
        var hers = (string)(await kari.PostJson("changesets", new JsonObject { ["title"] = "By hand" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await kari.PatchJson($"entries/{article}", new JsonObject { ["changeset"] = hers, ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "By hand" } }))
            .Expect(HttpStatusCode.OK);
        (await kari.PatchJson($"entries/{article}", new JsonObject { ["changeset"] = theAssistants.ToString(), ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Also by hand" } }))
            .Expect(HttpStatusCode.OK);

        static List<string> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];
        Assert.Equal([theAssistants.ToString()], Ids((await kari.GetJson("changesets?author=me&authorClient=aronia-assistant")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal([theAssistants.ToString()], Ids((await kari.GetJson("changesets?authorClient=aronia-assistant&finished=false")).Expect(HttpStatusCode.OK).Json));
        Assert.Empty(Ids((await kari.GetJson($"changesets?author={Ola}&authorClient=aronia-assistant")).Expect(HttpStatusCode.OK).Json));
        Assert.Contains(hers, Ids((await kari.GetJson("changesets?author=me")).Expect(HttpStatusCode.OK).Json));
        var blank = (await kari.GetJson("changesets?authorClient=%20")).Expect(HttpStatusCode.BadRequest).Json;
        Assert.Equal("/authorClient", (string?)blank["errors"]![0]!["pointer"]);
    }

    [Fact]
    public async Task A_token_named_like_the_assistant_isnt_the_assistant_and_a_personal_tokens_name_isnt_an_author_client()
    {
        await using var host = await StartAsync();
        var (article, changeset) = await LeasedArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        // An agent acting for Kari under the assistant's client name: only Aronia.Assistant's actor is the assistant, so her
        // lease warns it as it warns any other agent.
        var lookalike = Actor.ForUser(Kari, host.Services.GetRequiredService<AccessOptions>(), ["content:read", "content:write"], Actor.AssistantClient) with { Agent = true };
        Assert.False(lookalike.IsAssistant);
        (await kari.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["changeset"] = changeset.ToString() })).Expect(HttpStatusCode.OK);
        var warned = await AsAsync(host, lookalike, Heading(article, changeset, "Lookalike"));
        Assert.Contains(warned.Warnings, w => w.Code == "leasedBy");

        // A personal token Kari named after the assistant's client writes a changeset of its own: it isn't listed as the
        // assistant's, and no personal token's name is recorded as a client (only OAuth and service clients, and the assistant).
        using var named = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, Actor.AssistantClient, ["content:read", "content:write"], Ct));
        var its = (string)(await named.PostJson("changesets", new JsonObject { ["title"] = "Named" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await named.PostJson($"changesets/{its}/entries", new JsonObject { ["entry"] = article.ToString() })).Expect(HttpStatusCode.OK);
        static List<string> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string)i!["id"]!)];
        Assert.Empty(Ids((await kari.GetJson("changesets?authorClient=aronia-assistant")).Expect(HttpStatusCode.OK).Json));
        // Nor is any personal token's name recorded as a client: only OAuth and service clients, and the assistant.
        Assert.Equal(0L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changeset_authors WHERE cardinality(clients) > 0"));
    }

    [Theory]
    [InlineData("editor")]
    [InlineData("author")]
    public async Task A_custom_role_without_assistant_use_still_grants_editor_and_author(string role)
    {
        const string lead = "lead@example.com";
        string[] permissions =
        [
            Permissions.ContentRead, Permissions.ContentWrite, Permissions.ContentPublish, Permissions.ContentDelete,
            Permissions.ContentVisibility, Permissions.ChangesetsApprove, Permissions.AssetsUpload,
            Permissions.UsersManage, Permissions.RolesManage,
        ];
        var configuration = new Dictionary<string, string?> { [$"Aronia:Access:Grants:{lead}:Roles:0"] = "lead" };
        foreach (var (permission, i) in permissions.Select((p, i) => (p, i)))
        {
            configuration[$"Aronia:Access:Roles:lead:{i}"] = permission;
        }
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>(), configuration: configuration);
        var now = host.Clock.GetUtcNow();
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ($1, $1, $1, $2)", "new@example.com", now);
        var access = host.Services.GetRequiredService<AccessOptions>();

        // assistant.use gives nothing beyond the person's own rights, so a granter needn't hold it.
        var user = await host.Executor.ExecuteAsync(new Operations.Users.SetUserRoles { User = "new@example.com", Roles = [role] },
            new ExecutionOptions(Actor.ForUser(lead, access, ["admin"])), Ct);
        Assert.Equal(role, user.Roles.Single().Role);
    }

    private static UpdateEntry Heading(Guid article, Guid changeset, string heading, string locale = "en") =>
        new() { Entry = new EntryRef(article), Locale = locale, Set = new JsonObject { ["heading"] = heading }, Changeset = changeset };

    /// <summary>A published article with an nb variant, and an open changeset Kari made, which holds it.</summary>
    private static async Task<(Guid Article, Guid Changeset)> LeasedArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("leased", "Leased", author, parent: root));
        (await host.Authoring.PostJson($"entries/{article}/locales",
            new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "leid", ["heading"] = "Leid" } })).Expect(HttpStatusCode.Created);
        using var kari = await ClientAsync(host, Kari);
        var changeset = (string)(await kari.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await kari.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = article })).Expect(HttpStatusCode.OK);
        return (Guid.Parse(article), Guid.Parse(changeset));
    }
}
