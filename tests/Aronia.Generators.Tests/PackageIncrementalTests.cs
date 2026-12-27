using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Aronia.Generators.Tests;

/// <summary>
/// The package metadata step is incremental: an unrelated edit to the site leaves it cached, and leaves the source
/// output cached or unchanged, without a Compilation or a symbol kept in what it caches.
/// </summary>
public sealed class PackageIncrementalTests
{
    private const string Package = """
        using Aronia;
        [assembly: ContentPackage("survey")]
        namespace Sample.Package;
        [Entry("surveyForm")]
        public sealed record SurveyForm : IEntry
        {
            [Title]
            public required string Name { get; init; }
        }
        """;

    private const string Site = """
        using Aronia;
        using Sample.Package;
        namespace Sample.Model;
        [ContentModel(Include = typeof(SurveyForm))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private static readonly MetadataReference PackageReference = GeneratorHarness.CompileAssembly("Sample.Package", Package);

    private sealed record Tracked(GeneratorDriver Driver, CSharpCompilation Compilation, GeneratorDriverRunResult Result);

    private static Tracked RunTracked(string source)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create(
            "Sample.Model",
            [CSharpSyntaxTree.ParseText(source, parse, path: "Source0.cs")],
            [.. GeneratorHarness.References, PackageReference],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ModelGenerator().AsSourceGenerator()],
            parseOptions: parse,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return new Tracked(driver, compilation, driver.GetRunResult());
    }

    private static Tracked Rerun(Tracked previous, string source)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var oldTree = previous.Compilation.SyntaxTrees.Single();
        var compilation = previous.Compilation.ReplaceSyntaxTree(oldTree, CSharpSyntaxTree.ParseText(source, parse, path: oldTree.FilePath));
        var driver = previous.Driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        return new Tracked(driver, compilation, driver.GetRunResult());
    }

    [Fact]
    public void An_unrelated_site_edit_leaves_the_package_step_and_the_output_cached_or_unchanged()
    {
        var first = RunTracked(Site);
        var firstResult = first.Result.Results.Single();
        Assert.Empty(firstResult.Diagnostics);
        Assert.Contains(firstResult.TrackedSteps, s => s.Key == "Packages" && s.Value.Length > 0);
        var firstManifest = firstResult.GeneratedSources.Single(s => s.HintName == "aronia.schema.g.cs").SourceText.ToString();

        var second = Rerun(first, Site + "\n// An unrelated comment.\n");
        var secondResult = second.Result.Results.Single();
        Assert.Empty(secondResult.Diagnostics);
        var secondManifest = secondResult.GeneratedSources.Single(s => s.HintName == "aronia.schema.g.cs").SourceText.ToString();
        Assert.Equal(firstManifest, secondManifest);

        var packageSteps = secondResult.TrackedSteps["Packages"];
        Assert.NotEmpty(packageSteps);
        Assert.All(packageSteps.SelectMany(step => step.Outputs), output =>
            Assert.True(output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, $"Packages step output was {output.Reason}"));

        Assert.NotEmpty(secondResult.TrackedOutputSteps);
        Assert.All(secondResult.TrackedOutputSteps.SelectMany(entry => entry.Value).SelectMany(step => step.Outputs), output =>
            Assert.True(output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged, $"Source output was {output.Reason}"));
    }
}
