using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Json;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Schema;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Serialization;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Applying a schema plan is a platform permission: an actor that reads the content of some sites only applies a plan that
/// writes entries of another site (#775), and is told nothing of them.
/// </summary>
public sealed class SchemaApplyAccessTests
{
    private const string Mark = "Elsewhere";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Applies plans everywhere and reads the content of <c>main</c> only.</summary>
    private static Actor Deployer()
    {
        var access = new AccessOptions { Roles = { ["deployer"] = [Permissions.SchemaApply] } };
        return Actor.ForUser("nils@example.com", access, ["*"]).WithGrants(
            [new GrantedRole("deployer", GrantLimits.None), new GrantedRole("viewer", new GrantLimits { Site = "main" })], access);
    }

    /// <summary>
    /// The newer model renames a landing page's field, removes another, gives articles their localized fields and changes the URLs of the
    /// <c>docs</c> site.
    /// </summary>
    private static async Task<(AroniaTestHost Host, List<string> Ids, string Page)> HeldAsync()
    {
        EditedModel.Use(m =>
        {
            m["sites"]!.AsArray().Single(x => (string?)x!["id"] == "docs")!["urlStrategy"] = "localePrefixExceptDefault";
            SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "summary")!["key"] = "abstract";
            foreach (var field in SchemaPlanTests.Type(m, "article")["fields"]!.AsArray())
            {
                field!["localized"] = false;
            }
        });
        var older = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(older, Entries.Author("Kari"));
        var page = await Entries.CreateAndPublishAsync(older, Entries.LandingPage("promo", $"{Mark} promo", "docs", extra: new JsonObject { ["abstract"] = $"{Mark} summary" }));
        var article = await Entries.CreateAndPublishAsync(older, Entries.Article("first", $"{Mark} first", author, page));
        (await older.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["abstract"] = $"{Mark} draft" } })).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(older);
        (await Cs.PatchAsync(older, article, changeset, new JsonObject { ["heading"] = $"{Mark} changed" })).Expect(HttpStatusCode.OK);

        EditedModel.Use(m =>
        {
            SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray().Single(f => (string?)f!["key"] == "summary")!["renamedFrom"] = new JsonArray("abstract");
            var fields = SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray();
            fields.Remove(fields.Single(f => (string?)f!["key"] == "tagline"));
        });
        return (await older.RestartAsync(), [page, article], page);
    }

    [Fact]
    public async Task A_plan_that_writes_entries_of_a_site_the_actor_does_not_read_is_applied()
    {
        var (host, ids, page) = await HeldAsync();
        await using var _ = host;

        foreach (var dryRun in new[] { true, false })
        {
            var result = await host.Executor.ExecuteAsync(new ApplySchema { AllowDestructive = true }, new ExecutionOptions(Deployer(), dryRun), Ct);

            var text = JsonSerializer.Serialize(result, AroniaJsonContext.Default.SchemaApplyResult);
            Assert.True(result.Applied);
            Assert.Contains(result.Plan.Steps, x => x.Actions.Any(y => y.Kind == SchemaActionKind.RerouteSite));
            Assert.Contains(result.Plan.Steps, x => x.Actions.Any(y => y.Kind == SchemaActionKind.CreateVariants));
            Assert.DoesNotContain(Mark, text, StringComparison.Ordinal);
            Assert.All(ids, id => Assert.DoesNotContain(id, text, StringComparison.Ordinal));
        }

        var fields = (await host.Query.GetJson($"entries/{page}?site=docs&locale=en")).Expect(HttpStatusCode.OK).Json["fields"]!;
        Assert.Equal($"{Mark} summary", (string?)fields["summary"]);
        Assert.Null(fields["tagline"]);
        Assert.Equal($"{Mark} first", (string?)(await host.Query.GetJson($"entries/{ids[1]}?site=docs&locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!["heading"]);

        // The actor still doesn't read them.
        var refused = await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new Operations.Entries.GetEntry { Entry = new EntryRef(Guid.Parse(page)) }, new ExecutionOptions(Deployer()), Ct));
        Assert.Equal(ProblemCode.NotFound, refused.Problem.Code);
    }
}
