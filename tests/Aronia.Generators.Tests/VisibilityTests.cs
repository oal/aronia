using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Visibility groups and type minimums (M20-A, docs/spec/04-schema.md): <c>[assembly: VisibilityGroup]</c> in the manifest
/// with its labels and earlier names, <c>[Visibility]</c> on a type, and ARN0036 on what can't be.
/// </summary>
public sealed class VisibilityTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        """;

    private const string Header = """
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    // Assembly attributes come before the namespace.
    private static GeneratorHarness.Run Run(string declarations)
    {
        var lines = declarations.Split('\n');
        var assembly = string.Join('\n', lines.Where(l => l.TrimStart().StartsWith("[assembly:", StringComparison.Ordinal)));
        var rest = string.Join('\n', lines.Where(l => !l.TrimStart().StartsWith("[assembly:", StringComparison.Ordinal)));
        return GeneratorHarness.RunGenerator(new ModelGenerator(), Usings + "\n" + assembly + "\n" + Header + "\n" + rest);
    }

    [Fact]
    public void Writes_groups_and_a_types_minimum_into_the_manifest()
    {
        var run = Run("""
            [assembly: VisibilityGroup("members", Label = "Members", Description = "Signed-in members", RenamedFrom = ["subscribers"])]
            [assembly: VisibilityGroup("staff")]
            [Entry("note"), Visibility("staff", "members")]
            public sealed partial record Note : IEntry { [Title] public string? Title { get; init; } }
            [Entry("open")]
            public sealed partial record Open : IEntry { [Title] public string? Title { get; init; } }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"visibilityGroups\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"Members\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"subscribers\"", manifest, StringComparison.Ordinal);
        // The minimum's names, sorted; a type without one has none.
        var schema = Aronia.Schema.ContentSchema.Parse(ManifestOf(manifest));
        Assert.Equal(["members", "staff"], schema.FindType("note")!.Manifest.Visibility);
        Assert.Null(schema.FindType("open")!.Manifest.Visibility);
    }

    /// <summary>The manifest's JSON in the generated <c>ManifestJson</c> constant (a raw string literal).</summary>
    private static string ManifestOf(string source)
    {
        var start = source.IndexOf("ManifestJson = \"\"\"\"\n", StringComparison.Ordinal) + "ManifestJson = \"\"\"\"\n".Length;
        return source[start..source.IndexOf("\"\"\"\";", start, StringComparison.Ordinal)];
    }

    [Fact]
    public void A_model_without_groups_has_none_in_its_manifest()
    {
        var run = Run("""[Entry("note")] public sealed partial record Note : IEntry { [Title] public string? Title { get; init; } }""");
        Assert.DoesNotContain("visibilityGroups", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
        Assert.DoesNotContain("\"visibility\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[assembly: VisibilityGroup("Members")]""")]
    [InlineData("""[assembly: VisibilityGroup("signedIn")]""")]
    [InlineData("""[assembly: VisibilityGroup("public")]""")]
    [InlineData("""[assembly: VisibilityGroup("a|b")]""")]
    [InlineData("[assembly: VisibilityGroup(\"members\")]\n[assembly: VisibilityGroup(\"members\")]")]
    [InlineData("[assembly: VisibilityGroup(\"members\", RenamedFrom = [\"staff\"])]\n[assembly: VisibilityGroup(\"staff\")]")]
    [InlineData("""[Entry("e"), Visibility("members")] public sealed partial record E : IEntry { }""")]
    [InlineData("[assembly: VisibilityGroup(\"members\")]\n[Entry(\"e\"), Visibility(\"public\")] public sealed partial record E : IEntry { }")]
    [InlineData("[assembly: VisibilityGroup(\"members\")]\n[Entry(\"e\"), Visibility(\"signedIn\", \"members\")] public sealed partial record E : IEntry { }")]
    [InlineData("[assembly: VisibilityGroup(\"members\")]\n[Component(\"c\"), Visibility(\"members\")] public sealed partial record C : IComponent { }")]
    public void What_cant_be_a_visibility_is_an_error(string declaration)
    {
        var run = Run(declaration);
        Assert.True(run.GeneratorDiagnostics.Concat(run.CompileErrors).Any(d => d.Id == "ARN0036" && d.Severity == DiagnosticSeverity.Error),
            string.Join("\n", run.GeneratorDiagnostics.Concat(run.CompileErrors)));
    }
}
