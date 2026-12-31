using System.Net;
using System.Text.Json.Nodes;
using Aronia.Assistant;
using Aronia.Content;
using Aronia.Forms;
using Aronia.FormsModel;
using Aronia.IntegrationTests.GraphQL;
using Aronia.Reading;
using Aronia.Schema;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests.Forms;

/// <summary>
/// A site whose model has no page types includes the forms package (issue #1011): the package's optional page
/// reference has no targets, so it stays in the manifest, is omitted from the admin, and refuses writes, while the
/// form works with its message after sending.
/// </summary>
public sealed class NoPageFormsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class NoPageFormsModel : IContentModel
    {
        public static ContentModel Model { get; } = Build();

        private static ContentModel Build()
        {
            var source = FormsTestModel.Model;
            var manifest = JsonNode.Parse(source.ManifestJson)!.AsObject();
            var types = manifest["types"]!.AsArray();
            var formPage = types.OfType<JsonObject>().Single(t => (string?)t["key"] == "formPage");
            types.Remove(formPage);
            var form = types.OfType<JsonObject>().Single(t => (string?)t["key"] == "form")!;
            var successPage = form["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "successPage")!;
            successPage["targets"] = new JsonArray();
            var pageInterface = manifest["interfaces"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["name"] == "IPage")!;
            pageInterface["types"] = new JsonArray();
            pageInterface["fields"] = new JsonArray();
            manifest["hash"] = "sha256:nopageforms00001";
            return new ContentModel(manifest.ToJsonString(), "sha256:nopageforms00001",
                [.. source.Types.Where(t => t.Key != "formPage")], source.Sites);
        }
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<NoPageFormsModel>(cms => cms.AddSite<MainSite>().AddForms());

    [Fact]
    public void The_model_keeps_successPage_with_no_targets()
    {
        var schema = ContentSchema.From(NoPageFormsModel.Model);
        Assert.Empty(schema.FindType("form")!.FindField("successPage")!.Targets);
        Assert.Null(schema.FindType("formPage"));
    }

    [Fact]
    public void The_assistant_prompt_names_a_reference_with_no_target_type()
    {
        var summary = AssistantPrompt.Summarize(JsonNode.Parse(NoPageFormsModel.Model.ManifestJson)!.AsObject());
        Assert.Contains("successPage ref, localized, no target type", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_site_with_no_page_type_can_include_forms_and_send_with_its_message()
    {
        await using var host = await StartAsync();
        using var root = FormsSubmissions.Root(host);
        var token = await FormsSubmissions.TokenAsync(host);
        var form = await FormsSubmissions.CreateFormAsync(host, successMessage: "Thanks from the message.");
        var id = Guid.CreateVersion7();

        var reply = await FormsSubmissions.SubmitAsync(root, token, FormsSubmissions.Submission(id, form, FormsSubmissions.GoodAnswers()));
        FormsSubmissions.ExpectSent(reply, "Thanks from the message.", null);

        var read = (await host.Authoring.GetJson($"entries/{form}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(read["fields"]!["successPage"]);
    }

    [Fact]
    public async Task A_typed_read_of_the_form_works_without_a_page_type()
    {
        await using var host = await StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host, successMessage: "Thanks.");
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: Ct);
        var read = (await reader.EntryAsync<FormEntry>(Guid.Parse(form), cancellationToken: Ct))!;

        Assert.Equal("Thanks.", read.Entry.SuccessMessage);
        Assert.Null(read.Entry.SuccessPage);

        var included = (await reader.EntryAsync<FormEntry>(Guid.Parse(form), ["SuccessPage"], cancellationToken: Ct))!;
        Assert.Null(included.Entry.SuccessPage);
    }

    [Fact]
    public async Task An_include_inside_successPage_says_it_has_no_targets()
    {
        await using var host = await StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host, successMessage: "Thanks.");
        var reader = await host.Services.GetRequiredService<SiteReaders>().OpenAsync(new ReadRequest { Site = "main", Locale = "en" }, cancellationToken: Ct);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.EntryAsync<FormEntry>(Guid.Parse(form), ["SuccessPage.Title"], cancellationToken: Ct));

        Assert.Contains("The include (\"SuccessPage\", \"Title\") of FormEntry can't be read: 'successPage' has no target types, so nothing in it can be selected.", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_write_to_successPage_is_refused_when_no_type_is_allowed()
    {
        await using var host = await StartAsync();
        var form = await FormsSubmissions.CreateFormAsync(host, successMessage: "Thanks.");

        var refused = await host.Authoring.PatchJson($"entries/{form}", new JsonObject
        {
            ["locale"] = "en",
            ["target"] = "shared",
            ["set"] = new JsonObject { ["successPage"] = form },
        });

        var problem = refused.Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Contains("must point to an allowed type, and the field allows none", (string?)problem["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task GraphQL_reads_the_form_with_its_successPage_when_no_page_type_exists()
    {
        await using var host = await StartAsync();
        await FormsSubmissions.CreateFormAsync(host, successMessage: "Thanks.");
        var gql = new GraphQLHarness(host);

        var body = await gql.RunAsync("""
            {
              forms(site: "main") {
                nodes { title successPage { id sys { title } } }
              }
            }
            """);

        Assert.True(body["errors"] is null, body.ToJsonString());
        var node = Assert.Single(body["data"]!["forms"]!["nodes"]!.AsArray());
        Assert.Equal("Contact us", (string?)node!["title"]);
        Assert.Null(node["successPage"]);
    }
}
