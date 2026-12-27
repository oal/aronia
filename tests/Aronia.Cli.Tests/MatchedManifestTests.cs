using Aronia.Cli.Codegen;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Tests;

/// <summary>
/// The CLI's own manifest shape and generated TypeScript for matched lists (issue #826, part 1): fields[].matched and
/// fields[].matchedInvariant are read, and the runtime field metadata and comments carry them.
/// </summary>
public sealed class MatchedManifestTests
{
    private const string Model = """
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Entry("form"), Localized]
        public sealed partial record Form : IEntry
        {
            [Title] public required string Name { get; init; }
            [Matched] public Components<Input> Inputs { get; init; } = [];
        }
        [Component("input")] public sealed partial record Input : IComponent
        {
            [Invariant] public string? Code { get; init; }
            public string? Label { get; init; }
        }
        """;

    private static readonly string ManifestJson = ModelCompiler.Manifest(Model);

    [Fact]
    public void Reads_matched_and_matchedInvariant_from_the_manifest_and_leaves_them_false_when_absent()
    {
        var manifest = ManifestLoader.Parse(ManifestJson, "matched");

        var inputs = manifest.Types.Single(t => t.Key == "form").Fields.Single(f => f.Key == "inputs");
        Assert.True(inputs.Matched);
        Assert.True(inputs.Localized);
        var input = manifest.Types.Single(t => t.Key == "input");
        Assert.True(input.Fields.Single(f => f.Key == "code").MatchedInvariant);
        Assert.False(input.Fields.Single(f => f.Key == "code").Localized);
        Assert.False(input.Fields.Single(f => f.Key == "label").MatchedInvariant);
        Assert.False(input.Fields.Single(f => f.Key == "label").Matched);
        // A manifest without the members reads as before.
        var plain = ModelCompiler.Manifest("""
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("note")] public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
            }
            """);
        var note = ManifestLoader.Parse(plain, "plain").Types.Single();
        Assert.False(note.Fields.Single().Matched);
        Assert.False(note.Fields.Single().MatchedInvariant);
    }

    [Fact]
    public void Generated_TypeScript_carries_the_field_metadata_and_comments()
    {
        var code = TypeScriptGenerator.Generate(ManifestLoader.Parse(ManifestJson, "matched"));

        Assert.Contains("Matched across languages: the items are the same in every language, each with its own texts.", code, StringComparison.Ordinal);
        Assert.Contains("The same in every language of its matched list.", code, StringComparison.Ordinal);
        Assert.Contains("matched: true", code, StringComparison.Ordinal);
        Assert.Contains("matchedInvariant: true", code, StringComparison.Ordinal);
        Assert.Contains("inputs: Input[];", code, StringComparison.Ordinal);
        Assert.Contains("code: string | null;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_without_matched_lists_generates_no_matched_metadata()
    {
        var plain = ManifestLoader.Parse(ModelCompiler.Manifest("""
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("note")] public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
            }
            """), "plain");
        var code = TypeScriptGenerator.Generate(plain);

        Assert.DoesNotContain("matched: true", code, StringComparison.Ordinal);
        Assert.DoesNotContain("matchedInvariant", code, StringComparison.Ordinal);
    }
}
