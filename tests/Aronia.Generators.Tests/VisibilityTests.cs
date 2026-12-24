using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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

    /// <summary>
    /// The shared names in tests/fixtures/visibility, also run by the client's tests (<c>packages/client/test/visibility.test.ts</c>):
    /// what the client sends in <c>Aronia-Visitor-Groups</c> is what a model can declare.
    /// </summary>
    [Fact]
    public void Groups_are_named_by_the_rule_the_client_has()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Aronia.slnx")))
        {
            root = root.Parent ?? throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
        }
        using var names = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "tests", "fixtures", "visibility", "groups.json")));
        foreach (var (kind, refused) in new[] { ("valid", false), ("invalid", true) })
        {
            foreach (var name in names.RootElement.GetProperty(kind).EnumerateArray().Select(n => n.GetString()!))
            {
                var literal = SymbolDisplay.FormatLiteral(name, quote: true);
                var run = Run($"[assembly: VisibilityGroup({literal})]");
                Assert.True(refused == run.GeneratorDiagnostics.Concat(run.CompileErrors).Any(d => d.Id == "ARN0036"), literal);
            }
        }
    }

    [Fact]
    public void Writes_a_computed_values_rules_into_the_manifest()
    {
        var run = Run("""
            [assembly: VisibilityGroup("members")]
            public sealed class SeoPermission : IPermission;
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                [Computed, Visibility("members")] public partial string? Inside { get; } private string? ComputeInside() => Title;
                [Computed, Visibility(Visibility.Nobody)] public partial IReadOnlyList<string> Words { get; } private string[] ComputeWords() => Title.Split(' ');
                [Computed, PersonalData, RequiresPermission<SeoPermission>] public int Length => Title.Length;
                [Computed] public string Open => Title;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var note = Aronia.Schema.ContentSchema.Parse(ManifestOf(run.Source("aronia.schema.g.cs"))).FindType("note")!;
        Assert.Equal(["title", "inside", "words", "length", "open"], note.DocumentFields.Select(f => f.Key));
        Assert.Equal(["members||False", "nobody||False", "|SeoPermission|True", "||False"],
            note.Computed.Select(c => $"{string.Join(',', c.Visibility?.Names ?? [])}|{string.Join(',', c.RequiredPermissions)}|{c.PersonalData}"));
    }

    [Theory]
    [InlineData("PersonalData(Placeholder = \"x-{hash}\")", "ARN0029", "takes no placeholder")]
    [InlineData("Visibility(\"members\")", "ARN0036", "isn't a declared visibility group")]
    [InlineData("Visibility(Visibility.SignedIn)", null, null)]
    [InlineData("PersonalData", null, null)]
    public void A_computed_values_rules_are_checked_as_a_fields(string rule, string? id, string? message)
    {
        var run = Run($$"""
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                {{(rule.StartsWith("Visibility", StringComparison.Ordinal) ? $"[Computed, {rule}] public partial string? Line {{ get; }} private string? ComputeLine() => Title;" : $"[Computed, {rule}] public string? Line => Title;")}}
            }
            """);
        var found = run.GeneratorDiagnostics.Concat(run.CompileErrors).ToList();
        if (id is null)
        {
            Assert.Empty(found);
            return;
        }
        var diagnostic = Assert.Single(found);
        Assert.Equal(id, diagnostic.Id);
        Assert.Contains(message!, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>A getter of its own would run for every reader of an instance: the generator writes it, and asks for what it needs.</summary>
    [Theory]
    [InlineData("[Computed, Visibility(\"signedIn\")] public string? Line => Title;", "write 'public partial string? Line { get; }' and compute the value in 'private string? ComputeLine()'")]
    [InlineData("[Computed, Visibility(\"signedIn\")] public partial string? Line { get; } public partial string? Line => Title;", "write 'public partial string? Line { get; }'")]
    [InlineData("[Computed, Visibility(\"signedIn\")] public partial string? Line { get; }", "'private string? ComputeLine()'")]
    [InlineData("[Computed, Visibility(\"signedIn\")] public partial string? Line { get; } public string? ComputeLine() => Title;", "a private method")]
    [InlineData("[Computed, Visibility(\"signedIn\")] public partial string? Line { get; } private int ComputeLine() => 1;", "'private string? ComputeLine()'")]
    public void A_computed_value_with_a_visibility_is_partial(string members, string message)
    {
        var run = Run($$"""
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                {{members}}
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0025", diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void Writes_a_fields_visibility_into_the_manifest()
    {
        var run = Run("""
            [assembly: VisibilityGroup("staff")]
            [assembly: VisibilityGroup("members")]
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public string? Title { get; init; }
                [Visibility("staff", "members")] public string? Inside { get; init; }
                [Visibility(Visibility.SignedIn)] public required string? Signed { get; init; }
                [Visibility(Visibility.Nobody)] public IReadOnlyList<string> Private { get; init; } = [];
                public string? Open { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var schema = Aronia.Schema.ContentSchema.Parse(ManifestOf(run.Source("aronia.schema.g.cs")));
        var note = schema.FindType("note")!;
        Assert.Equal(["members", "staff"], note.Fields.Single(f => f.Key == "inside").Manifest.Visibility);
        Assert.Equal(["signedIn"], note.Fields.Single(f => f.Key == "signed").Manifest.Visibility);
        Assert.Equal(["nobody"], note.Fields.Single(f => f.Key == "private").Manifest.Visibility);
        Assert.Null(note.Fields.Single(f => f.Key == "open").Manifest.Visibility);
    }

    [Theory]
    // Inside a component or a plain object, on a computed value that can't be left out, the title, a route pattern's field.
    [InlineData("[Component(\"c\")] public sealed partial record C : IComponent { [Visibility(\"signedIn\")] public string? Text { get; init; } }")]
    [InlineData("public sealed record Box { [Visibility(\"signedIn\")] public string? Text { get; init; } }\n[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } public Box? Box { get; init; } }")]
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title, Visibility(\"signedIn\")] public string? Title { get; init; } }")]
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Computed, Visibility(\"signedIn\")] public string Upper => \"\"; }")]
    [InlineData("[Page(\"p\")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Segment(p => p.Year).Slug(); [Title] public string? Title { get; init; } [Visibility(\"signedIn\")] public string? Year { get; init; } }")]
    // What it names: nothing, public, an undeclared group, nobody or signedIn combined; a property that can't be left out.
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility] public string? Text { get; init; } }")]
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility(\"public\")] public string? Text { get; init; } }")]
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility(\"members\")] public string? Text { get; init; } }")]
    [InlineData("[assembly: VisibilityGroup(\"members\")]\n[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility(\"nobody\", \"members\")] public string? Text { get; init; } }")]
    [InlineData("[assembly: VisibilityGroup(\"members\")]\n[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility(\"signedIn\", \"members\")] public string? Text { get; init; } }")]
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility(\"signedIn\")] public required string Text { get; init; } }")]
    [InlineData("[Entry(\"e\")] public sealed partial record E : IEntry { [Title] public string? Title { get; init; } [Visibility(\"signedIn\")] public int Count { get; init; } }")]
    public void What_cant_have_a_field_visibility_is_an_error(string declaration)
    {
        var run = Run(declaration);
        Assert.True(run.GeneratorDiagnostics.Concat(run.CompileErrors).Any(d => d.Id == "ARN0036" && d.Severity == DiagnosticSeverity.Error),
            string.Join("\n", run.GeneratorDiagnostics.Concat(run.CompileErrors)));
    }
}
