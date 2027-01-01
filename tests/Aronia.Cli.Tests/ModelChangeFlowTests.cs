using Aronia.Cli.Codegen;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Tests;

/// <summary>
/// The second half of M1's "done when": a change to a C# content type flows through the source generator's manifest
/// into the generated TypeScript. This runs the real generator over the sample model's sources, then over them with
/// fields added to the Article type.
/// </summary>
public sealed class ModelChangeFlowTests
{
    /// <summary>The sample model's own source files, as committed, plus the implicit usings its project has.</summary>
    private static string[] Model() =>
        [.. new[] { "ExampleModel.cs", "Article.cs", "OpeningHours.cs" }.Select(f => File.ReadAllText(Repo.PathOf("samples", "Example.Model", f))), "global using System;", "global using System.Collections.Generic;", "global using System.Threading;"];

    /// <summary>The label translations of the sample's model and of the forms package, which its build passes to the generator.</summary>
    private static (string Path, string Text)[] Labels() =>
        [.. new[] { Repo.PathOf("samples", "Example.Model", "Labels.nb.resx"), Repo.PathOf("src", "Aronia.Forms", "Labels.en.resx"), Repo.PathOf("src", "Aronia.Forms", "Labels.nb.resx") }
            .Select(path => (path, File.ReadAllText(path)))];

    private const string PublishedOn = "    public required DateOnly PublishedOn { get; init; }\n";

    private const string AddedFields = """
            [Range(1, 120)]
            public int ReadingMinutes { get; init; } = 5;

            public string? Subtitle { get; init; }

            public required DateTimeOffset UpdatedOn { get; init; }
        """;

    [Fact]
    public void The_sample_model_source_gives_the_committed_manifest()
    {
        // Guards the test itself: compiling the sample's sources here gives what its build committed.
        var committed = File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json")).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Equal(committed, ModelCompiler.Manifest(Labels(), Model()));
    }

    [Fact]
    public void Adding_fields_to_the_CSharp_type_adds_them_to_the_TypeScript_types()
    {
        var model = Model();
        var before = Generate(model);
        Assert.Contains(PublishedOn, model[1].Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        var after = Generate([model[0], model[1].Replace("\r\n", "\n", StringComparison.Ordinal).Replace(PublishedOn, PublishedOn + "\n" + AddedFields + "\n", StringComparison.Ordinal), .. model[2..]]);

        Assert.DoesNotContain("readingMinutes", before, StringComparison.Ordinal);
        Assert.Contains("  readingMinutes: number;\n", after, StringComparison.Ordinal);
        Assert.Contains("  subtitle: string | null;\n", after, StringComparison.Ordinal);
        Assert.Contains("  updatedOn: Aronia.IsoInstant;\n", after, StringComparison.Ordinal);
        Assert.Contains("readingMinutes: { kind: \"number\", required: false, nullable: false, localized: true }", after, StringComparison.Ordinal);

        // Nothing else about the module changes except the manifest hash it records.
        var removed = Lines(before).Except(Lines(after)).ToList();
        Assert.All(removed, line => Assert.Contains("sha256:", line, StringComparison.Ordinal));
        Assert.Equal(2, removed.Count);
    }

    private static string Generate(string[] sources) =>
        TypeScriptGenerator.Generate(ManifestLoader.Parse(ModelCompiler.Manifest(Labels(), sources), "test"));

    private static string[] Lines(string code) => code.Split('\n');
}
