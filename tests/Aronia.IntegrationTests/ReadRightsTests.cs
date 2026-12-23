using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Search;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// What an operation answers with, or copies, is what its actor may read and set: a field of a permission, a site a grant's
/// site limit leaves out, and everything for a token that writes without reading (docs/spec/09-security.md#authorization).
/// </summary>
public sealed class ReadRightsTests
{
    private const string Editor = "editor@example.com";
    private const string Seo = "seo@example.com";
    private const string MainOnly = "main@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() => AroniaTestHost.StartAsync<TestModel.TestModel>(
        cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddIdentity(),
        configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Editor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Seo}:Roles:0"] = "admin",
            [$"Aronia:Access:Grants:{MainOnly}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{MainOnly}:Site"] = "main",
            ["Aronia:Access:Roles:issuer:0"] = "tokens.manage",
            ["Aronia:Access:Grants:issuer:User"] = MainOnly,
            ["Aronia:Access:Grants:issuer:Roles:0"] = "issuer",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user, params string[] scopes)
    {
        var made = await host.Executor.ExecuteAsync(new CreateToken { Name = "Narrow", Scopes = scopes.Length == 0 ? ["admin"] : scopes },
            new ExecutionOptions(Actor.ForUser(user, host.Services.GetRequiredService<AccessOptions>(), ["*"])), Ct);
        return host.CreateAuthoringClient(made.Secret);
    }

    private static string Text(Reply reply) => reply.Json.ToJsonString();

    [Fact]
    public async Task A_locale_copied_from_another_leaves_out_what_the_actor_may_not_set()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        async Task<string> ArticleAsync(string slug) => await Entries.CreateAsync(host,
            Entries.Article(slug, "Copied heading", author, root, "en", new JsonObject { ["seo"] = new JsonObject { ["title"] = "Protected title" } }));
        using var editor = await ClientAsync(host, Editor);
        using var seo = await ClientAsync(host, Seo);
        var body = new JsonObject { ["locale"] = "nb", ["from"] = "en" };

        var left = (await editor.PostJson($"entries/{await ArticleAsync("one")}/locales", body.DeepClone())).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Copied heading", (string?)left["entry"]!["fields"]!["heading"]);
        Assert.NotEqual("Protected title", (string?)left["entry"]!["fields"]!["seo"]?["title"]);
        Assert.Contains(left["warnings"]!.AsArray(), w => (string?)w!["code"] == "fieldNotCopied" && (string?)w["path"] == "/fields/seo");

        var copied = (await seo.PostJson($"entries/{await ArticleAsync("two")}/locales", body.DeepClone())).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Protected title", (string?)copied["entry"]!["fields"]!["seo"]!["title"]);
        Assert.DoesNotContain(copied["warnings"]!.AsArray(), w => (string?)w!["code"] == "fieldNotCopied");
    }

    [Fact]
    public async Task A_token_is_made_only_for_a_site_its_creator_reads()
    {
        await using var host = await StartAsync();
        using var limited = await ClientAsync(host, MainOnly);

        var refused = await limited.PostJson("tokens", new JsonObject { ["name"] = "Docs", ["kind"] = "read", ["site"] = "docs" });
        refused.Problem(HttpStatusCode.NotFound, "not_found", "site");
        Assert.DoesNotContain("docs,", Text(refused), StringComparison.Ordinal);
        (await limited.PostJson("tokens", new JsonObject { ["name"] = "Main", ["kind"] = "read", ["site"] = "main" })).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_path_names_a_page_only_in_a_site_the_actor_reads_and_only_for_an_operation_it_may_run()
    {
        await using var host = await StartAsync();
        await Entries.DocsRootAsync(host);
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        using var limited = await ClientAsync(host, MainOnly);
        using var writer = await ClientAsync(host, Editor, "content:write");

        (await host.Authoring.GetJson("entries/docs:%2Fen")).Expect(HttpStatusCode.OK);
        (await limited.GetJson("entries/main:%2F")).Expect(HttpStatusCode.OK);
        // The same whether a page is there, none is, or there is no such site.
        async Task<string> SaidAsync(string path) => (string)(await limited.GetJson($"entries/{path.Replace("/", "%2F", StringComparison.Ordinal)}"))
            .Problem(HttpStatusCode.BadRequest, "usage", "badRef")["detail"]!;
        Assert.Equal((await SaidAsync("docs:/en")).Replace("docs:/en", "", StringComparison.Ordinal), (await SaidAsync("docs:/nowhere")).Replace("docs:/nowhere", "", StringComparison.Ordinal));
        Assert.Equal((await SaidAsync("docs:/en")).Replace("docs", "", StringComparison.Ordinal), (await SaidAsync("none:/en")).Replace("none", "", StringComparison.Ordinal));
        // A bare path in the other site alone is nowhere.
        (await limited.GetJson("entries/%2Fen")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        // Refused for want of the scope, whatever the path names.
        (await writer.GetJson("entries/docs:%2Fen")).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
        (await writer.GetJson("entries/docs:%2Fnowhere")).Problem(HttpStatusCode.Forbidden, "refused", "missingScope");
    }

    [Fact]
    public async Task A_search_snippet_has_no_personal_data_for_an_actor_that_withholds_it()
    {
        EditedModel.Use(m => EditedModel.Field(m, "author", "email")["searchable"] = "B");
        await using var host = await EditedModel.StartAsync();
        await host.ExecuteAsync(new Operations.Entries.CreateEntry
        {
            Type = "author", Target = "shared", Fields = new JsonObject { ["name"] = "Kari", ["email"] = "kari@nordmann.example" },
        });
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct);
        var person = Actor.LocalDeveloper("test");
        async Task<string> FoundAsync(Actor actor) => Assert.Single(
            (await host.Executor.ExecuteAsync(new Operations.Entries.SearchEntries { Q = "kari@nordmann.example" }, new ExecutionOptions(actor), Ct)).Items).ToString();

        Assert.Contains("nordmann", await FoundAsync(person), StringComparison.Ordinal);
        // Found by it all the same: only what is said of the match leaves it out.
        Assert.DoesNotContain("nordmann", await FoundAsync(person with { WithholdsPersonalData = true }), StringComparison.Ordinal);
    }
}
