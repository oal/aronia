using System.Text.Json.Nodes;
using Aronia.Cli.Codegen;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Tests;

/// <summary>
/// The CLI's view of an optional package reference with no target type in the site's model
/// (docs/spec/04-schema.md#content-types-from-packages): the manifest keeps the field with no targets, codegen names no
/// target type, the GraphQL schema stays valid, and the agent reference says so.
/// </summary>
public sealed class PackageReferenceCliTests
{
    private static readonly string ManifestJson = ModelCompiler.Manifest("""
        using Aronia;
        using Aronia.Forms;
        namespace Sample.Model;
        [ContentModel(Include = typeof(IFormInput))]
        public sealed partial class NoPageModel : IContentModel;
        [Site("main", "en")]
        public sealed partial class MainSite : ISite;
        """);

    private static JsonObject SuccessPage() =>
        JsonNode.Parse(ManifestJson)!["types"]!.AsArray().OfType<JsonObject>().Single(t => (string?)t["key"] == "form")!
        ["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == "successPage")!;

    [Fact]
    public void A_forms_site_with_no_page_type_keeps_successPage_in_the_manifest_with_no_targets()
    {
        var successPage = SuccessPage();
        Assert.Empty(successPage["targets"]!.AsArray());
        Assert.Equal("IPage", (string?)successPage["interface"]);
        Assert.False((bool?)successPage["required"]!);

        var manifest = JsonNode.Parse(ManifestJson)!;
        var pageInterface = manifest["interfaces"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["name"] == "IPage")!;
        Assert.Empty(pageInterface["types"]!.AsArray());
        Assert.Empty(pageInterface["fields"]!.AsArray());
    }

    [Fact]
    public void Codegen_names_no_target_type_for_a_reference_with_no_targets()
    {
        var schema = ManifestLoader.Parse(ManifestJson, "no-page");
        var code = TypeScriptGenerator.Generate(schema);

        Assert.Contains("successPage: Aronia.RefStub<never> | null;", code, StringComparison.Ordinal);
        Assert.Contains("successPage: { kind: \"ref\", required: false, nullable: true, localized: true, targets: [] }", code, StringComparison.Ordinal);
    }

    [Fact]
    public void The_graphql_schema_keeps_the_interface_and_field_with_no_implementers()
    {
        var graphql = Aronia.GraphQL.Sdl.SdlWriter.Write(ManifestJson);

        Assert.Empty(graphql.Errors);
        Assert.Contains("interface Page implements Entry", graphql.Sdl, StringComparison.Ordinal);
        Assert.Contains("successPage: Page", graphql.Sdl, StringComparison.Ordinal);
    }

    [Fact]
    public void The_agent_reference_says_a_reference_has_no_target_type()
    {
        var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root };
        var root = AroniaCli.Build(context, () => null!);
        var skill = SkillGenerator.Generate(root, [], ManifestLoader.Parse(ManifestJson, "no-page"), hasModel: true);

        Assert.Contains("- `successPage`: ref (localized, no target type)", skill.ReferenceMd, StringComparison.Ordinal);
    }
}
