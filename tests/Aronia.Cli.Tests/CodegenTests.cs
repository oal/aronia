using System.Text.RegularExpressions;
using Aronia.Cli.Codegen;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Tests;

/// <summary>The generated TypeScript for the sample site's and the test model's committed manifests.</summary>
public sealed partial class CodegenTests
{
    public static TheoryData<string, string> Manifests => new()
    {
        { "Sample", "samples/Example.Model/aronia.schema.json" },
        { "TestModel", "tests/Aronia.TestModel/aronia.schema.json" },
        { "PackageModel", "tests/Aronia.PackageModel/aronia.schema.json" },
    };

    private static string Generate(string relativePath)
    {
        var text = File.ReadAllText(Repo.PathOf(relativePath.Split('/')));
        return TypeScriptGenerator.Generate(ManifestLoader.Parse(text, relativePath));
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void Matches_the_snapshot(string name, string manifest) =>
        Snapshot.Match($"Codegen.{name}", Generate(manifest));

    /// <summary>The quality bar from M1 on: no loose types anywhere in the generated module.</summary>
    [Theory]
    [MemberData(nameof(Manifests))]
    public void Has_no_any_or_unknown(string name, string manifest)
    {
        var code = Generate(manifest);
        var loose = LooseType().Matches(code).Select(m => m.Value).ToList();
        Assert.True(loose.Count == 0, $"{name}: the generated module contains {string.Join(", ", loose)}.");
    }

    /// <summary>
    /// The sample front end's committed aronia.gen.ts is what codegen writes from the committed manifest, so a change to
    /// the C# model that isn't regenerated fails here (and aronia codegen --check fails in CI).
    /// </summary>
    [Fact]
    public void The_sample_front_ends_module_is_current()
    {
        var committed = File.ReadAllText(Repo.PathOf("samples", "web", "src", "aronia.gen.ts")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(committed == Generate("samples/Example.Model/aronia.schema.json"),
            "samples/web/src/aronia.gen.ts is stale. Run: dotnet run --project src/Aronia.Cli -- codegen (in samples/).");
    }

    /// <summary>
    /// The starter's committed aronia.gen.ts (dotnet new aronia) is what codegen writes from the starter's committed
    /// manifest. scripts/e2e-template.sh builds the starter and checks the manifest itself is current.
    /// </summary>
    [Theory]
    [InlineData("", "web")]
    [InlineData("", "web-astro")]
    [InlineData("/starters/blog", "web-shared")]
    public void The_templates_front_end_module_is_current(string starter, string frontEnd)
    {
        var root = "templates/Aronia.Templates/content/aronia" + starter;
        var committed = File.ReadAllText(Repo.PathOf(root, frontEnd, "src", "aronia.gen.ts")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(committed == Generate($"{root}/AroniaStarter.Model/aronia.schema.json"),
            $"{root}/{frontEnd}/src/aronia.gen.ts is stale: regenerate it from AroniaStarter.Model/aronia.schema.json (aronia codegen --manifest … --out …).");
        Assert.DoesNotMatch(LooseType(), committed);
    }

    [Fact]
    public void A_computed_values_description_is_read_from_the_manifest()
    {
        var manifest = ModelCompiler.Manifest("""
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("e")] public sealed partial record E : IEntry
            {
                [Title] public required string Name { get; init; }
                [Computed, Display("Name length", Description = "Counted when the entry is published.")]
                public int NameLength => Name.Length;
            }
            """);
        var code = TypeScriptGenerator.Generate(ManifestLoader.Parse(manifest, "model"));
        Assert.Contains("Counted when the entry is published.", code, StringComparison.Ordinal);
        Assert.Contains("Computed from the other fields when the entry is published; read-only.", code, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_in_the_global_namespace_generates_the_same_TypeScript()
    {
        const string usings = "using Aronia;\n";
        const string declarations = """
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public sealed record Seo { public string? Title { get; init; } }
            public enum Kind { Story, Guide }
            [Page("article")] public sealed partial record Article : IPage<Article>
            {
                [Title] public required string Heading { get; init; }
                public Seo Seo { get; init; } = new();
                public Kind Kind { get; init; } = Kind.Story;
            }
            """;
        var global = ModelCompiler.Manifest(usings + declarations);
        var namespaced = ModelCompiler.Manifest(usings + "namespace Sample.Model;\n" + declarations);
        Assert.Equal(
            TypeScriptGenerator.Generate(ManifestLoader.Parse(namespaced, "namespaced")),
            TypeScriptGenerator.Generate(ManifestLoader.Parse(global, "global")));
    }

    [Fact]
    public void Generated_TypeScript_carries_the_package_types_and_the_sites_component()
    {
        var code = Generate("tests/Aronia.PackageModel/aronia.schema.json");
        Assert.Contains("export type SurveyForm = Aronia.Entry<\"surveyForm\", SurveyFormFields, Locale>;", code, StringComparison.Ordinal);
        Assert.Contains("export type SurveyText = Aronia.Component<\"surveyText\", SurveyTextFields>;", code, StringComparison.Ordinal);
        Assert.Contains("export type SurveyNote = Aronia.Component<\"surveyNote\", SurveyNoteFields>;", code, StringComparison.Ordinal);
        Assert.Contains("export interface SurveyFormFields", code, StringComparison.Ordinal);
        Assert.Contains("inputs: (SurveyNote | SurveyText)[];", code, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\b(any|unknown)\b")]
    private static partial Regex LooseType();
}
