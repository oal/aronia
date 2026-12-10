using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// <c>[Stega(false)]</c> (M17-A, docs/spec/04-schema.md#editor-and-query-metadata): <c>stega: false</c> in the manifest on
/// text, rich text and lists of text; nothing without it; ARN0033 on a field that is never marked.
/// </summary>
public sealed class StegaAttributeTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private static GeneratorHarness.Run Run(string declarations) => GeneratorHarness.RunGenerator(new ModelGenerator(), Header + "\n" + declarations);

    [Fact]
    public void Writes_stega_false_on_the_fields_that_turn_it_off()
    {
        var run = Run("""
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public string? Title { get; init; }
                [Stega(false)] public string? Code { get; init; }
                [Stega(false)] public RichText? Body { get; init; }
                [Stega(false)] public IReadOnlyList<string> Keys { get; init; } = [];
                [Stega(true)] public string? Label { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Equal(3, manifest.Split("\"stega\": false").Length - 1);
        Assert.Contains("\"key\": \"code\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_without_it_has_no_stega_in_its_manifest()
    {
        var run = Run("""[Entry("note")] public sealed partial record Note : IEntry { [Title] public string? Title { get; init; } }""");
        Assert.DoesNotContain("\"stega\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Stega(false)] public int Count { get; init; } }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Stega(false)] public Slug Handle { get; init; } = "x"; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Stega(false)] public IReadOnlyList<int> Numbers { get; init; } = []; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Stega(false)] public Ref<E>? Other { get; init; } }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Stega(false)] [Computed] public string Upper => ""; }""")]
    [InlineData("""public sealed record Item { public string? T { get; init; } } [Entry("e")] public sealed partial record E : IEntry { [Stega(false)] public IReadOnlyList<Item> Items { get; init; } = []; }""")]
    [InlineData("""public sealed record Meta { public string? T { get; init; } } [Entry("e")] public sealed partial record E : IEntry { [Stega(false)] public Meta Meta { get; init; } = new(); }""")]
    public void On_a_field_that_is_never_marked_it_is_an_error(string declaration)
    {
        var run = Run(declaration);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0033" && d.Severity == DiagnosticSeverity.Error);
    }
}
