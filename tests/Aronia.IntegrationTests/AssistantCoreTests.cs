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
        "add_locale", "create_entry", "delete_entry", "diff_versions", "find_entries", "get_changeset", "get_entry", "get_history", "get_version", "list_tree",
        "move_entry", "request_review", "restore_version", "search", "update_entry", "validate_changeset", "where_used",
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
        Assert.Equal(["email"], read.Withheld);
        Assert.Equal("Kari Nordmann", read.Sys.Title);
        Assert.Equal("Writes", (string?)read.Fields["bio"]);
        var person = await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Locale = "en" });
        Assert.Equal("kari@example.com", (string?)person.Fields["email"]);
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
        Assert.Equal(["email"], updated.Entry.Withheld);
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
        Assert.Equal(["email"], asOf.Withheld);

        // The assistant may still set the field when the person tells it the value: no write is refused.
        var set = await AsAsync(host, assistant, new UpdateEntry { Entry = new EntryRef(author), Set = new JsonObject { ["email"] = "kari@example.org" }, Changeset = changeset });
        Assert.Equal(["email"], set.Entry.Withheld);
        Assert.Equal("kari@example.org", (string?)(await host.ExecuteAsync(new GetEntry { Entry = new EntryRef(author), Changeset = changeset })).Fields["email"]);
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
