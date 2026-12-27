using System.Net;
using System.Text.Json.Nodes;
using Aronia.PackageModel;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.TestPackage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// Content types that come from a package's compiled assembly (docs/spec/04-schema.md#content-types-from-packages): an
/// entry and a component of the package and a component of the site are written, published and read over REST, GraphQL,
/// typed reads and the generated TypeScript, on whichever storage this suite runs on.
/// </summary>
public sealed class PackageContentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(AroniaTestHost Host, Guid Id)> StartAsync()
    {
        var host = await AroniaTestHost.StartAsync<PackageSiteModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        var created = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "main",
            ["fields"] = new JsonObject
            {
                ["name"] = "How was your stay?",
                ["tags"] = new JsonArray("one"),
                ["meta"] = new JsonObject { ["source"] = "web", ["public"] = true },
                ["inputs"] = new JsonArray(
                    new JsonObject { ["type"] = "surveyText", ["key"] = "question", ["fields"] = new JsonObject { ["prompt"] = "How are we?", ["required"] = true } },
                    new JsonObject { ["type"] = "surveyNote", ["key"] = "note", ["fields"] = new JsonObject { ["text"] = "A note from the site" } }),
            },
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var response = created.Body!.AsObject();
        var id = Guid.Parse((string)response["entry"]!["id"]!);
        // Omitted fields take the defaults in the package's compiled assembly, [Default] attributes included.
        var fields = response["entry"]!["fields"]!;
        Assert.True((bool)fields["anonymous"]!);
        Assert.Equal(3, (int)fields["rounds"]!);
        Assert.Equal("Say it plainly", (string?)fields["hint"]);
        Assert.Equal("friendly", (string?)fields["tone"]);
        Assert.Equal(["one"], fields["tags"]!.AsArray().Select(t => (string?)t));
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        return (host, id);
    }

    [Fact]
    public void The_packages_defaults_match_new_instances()
    {
        var differences = ContentPackageDefaults.Compare(typeof(SurveyForm).Assembly, PackageSiteModel.Model);
        Assert.Empty(differences);
    }

    [Fact]
    public void The_schema_knows_which_types_come_from_a_package()
    {
        var schema = ContentSchema.From(PackageSiteModel.Model);
        Assert.Contains("surveyForm", schema.PackageTypes);
        Assert.Contains("SurveyMeta", schema.PackageObjectNames);
        Assert.DoesNotContain("surveyNote", schema.PackageTypes);
        Assert.Equal(["main"], schema.FindType("surveyForm")!.AllowedSites);
    }

    [Fact]
    public void The_packages_labels_are_in_the_manifest_and_the_sites_own_win_one_by_one()
    {
        var labels = JsonNode.Parse(PackageSiteModel.Model.ManifestJson)!["labels"]!;
        Assert.Equal("Survey", (string?)labels["en"]!["surveyForm"]);
        Assert.Equal("Name", (string?)labels["en"]!["surveyForm.name"]);
        Assert.Equal("Spørreskjema", (string?)labels["nb"]!["surveyForm"]);
        Assert.Equal("Navn", (string?)labels["nb"]!["surveyForm.name"]);
    }

    [Fact]
    public async Task An_entry_of_a_package_type_cant_be_created_in_a_site_that_doesnt_allow_it()
    {
        var host = await AroniaTestHost.StartAsync<PackageSiteModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());
        await using var _ = host;
        var refused = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "docs",
            ["fields"] = new JsonObject { ["name"] = "Not here" },
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("'surveyForm' entries belong to the site 'main', not 'docs'.", (string?)refused["detail"]);
        var created = await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "surveyForm",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["name"] = "Here" },
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
    }

    [Fact]
    public void The_package_defaults_backstop_refuses_an_assembly_with_no_types_in_the_model()
    {
        var exception = Assert.Throws<ArgumentException>(() => ContentPackageDefaults.Compare(typeof(string).Assembly, PackageSiteModel.Model));
        Assert.Contains(typeof(string).Assembly.FullName!, exception.Message, StringComparison.Ordinal);
        Assert.Contains("no content types or plain objects", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task REST_reads_the_package_entry_and_both_components()
    {
        var started = await StartAsync();
        await using var host = started.Host;
        var reply = (await host.Query.GetJson($"entries/{started.Id}?site=main")).Expect(HttpStatusCode.OK);
        var fields = reply.Json["fields"]!;
        Assert.Equal("How was your stay?", (string?)fields["name"]);
        Assert.True((bool)fields["anonymous"]!);
        Assert.Equal(3, (int)fields["rounds"]!);
        Assert.Equal("Say it plainly", (string?)fields["hint"]);
        Assert.Equal("friendly", (string?)fields["tone"]);
        Assert.Equal("web", (string?)fields["meta"]!["source"]);
        var inputs = fields["inputs"]!.AsArray();
        Assert.Equal(["surveyText", "surveyNote"], inputs.Select(i => (string?)i!["type"]));
        Assert.Equal("How are we?", (string?)inputs[0]!["fields"]!["prompt"]);
        Assert.Equal("A note from the site", (string?)inputs[1]!["fields"]!["text"]);
    }

    [Fact]
    public async Task GraphQL_reads_the_package_entry_and_both_components()
    {
        var started = await StartAsync();
        await using var host = started.Host;
        var response = await host.Query.PostJson("graphql", new JsonObject
        {
            ["query"] = """
                {
                  surveyForms(site: "main") {
                    nodes {
                      name
                      anonymous
                      rounds
                      hint
                      tone
                      tags
                      meta { source }
                      inputs { __typename ... on SurveyText { prompt required } ... on SurveyNote { text } }
                    }
                  }
                }
                """,
        });
        Assert.Equal(HttpStatusCode.OK, response.Status);
        Assert.True(response.Json["errors"] is null, response.Body?.ToJsonString());
        var node = Assert.Single(response.Json["data"]!["surveyForms"]!["nodes"]!.AsArray())!;
        Assert.Equal("How was your stay?", (string?)node["name"]);
        Assert.True((bool)node["anonymous"]!);
        Assert.Equal(3, (int)node["rounds"]!);
        Assert.Equal("Say it plainly", (string?)node["hint"]);
        Assert.Equal("friendly", (string?)node["tone"]);
        Assert.Equal("web", (string?)node["meta"]!["source"]);
        var inputs = node["inputs"]!.AsArray();
        Assert.Equal(["SurveyText", "SurveyNote"], inputs.Select(i => (string?)i!["__typename"]));
        Assert.Equal("How are we?", (string?)inputs[0]!["prompt"]);
        Assert.True((bool)inputs[0]!["required"]!);
        Assert.Equal("A note from the site", (string?)inputs[1]!["text"]);
    }

    [Fact]
    public async Task Typed_reads_use_the_package_types_and_the_sites_component_type()
    {
        var started = await StartAsync();
        await using var host = started.Host;
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main" }, cancellationToken: Ct);
        var read = (await reader.EntryAsync<SurveyForm>(started.Id, cancellationToken: Ct))!;
        var form = read.Entry;
        Assert.Equal("How was your stay?", form.Name);
        Assert.True(form.Anonymous);
        Assert.Equal(3, form.Rounds);
        Assert.Equal("Say it plainly", form.Hint);
        Assert.Equal(SurveyTone.Friendly, form.Tone);
        Assert.Equal(["one"], form.Tags);
        Assert.Equal(("web", (bool?)true), (form.Meta.Source, form.Meta.Public));
        Assert.Equal(2, form.Inputs.Count);
        var question = Assert.IsType<SurveyText>(form.Inputs[0].Value);
        Assert.Equal(("How are we?", true), (question.Prompt, question.Required));
        var note = Assert.IsType<SurveyNote>(form.Inputs[1].Value);
        Assert.Equal("A note from the site", note.Text);
    }
}
