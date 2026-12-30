using System.Globalization;
using Aronia.Schema;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// [RequiresTargetLanguage] on a Ref&lt;T&gt; or Refs&lt;T&gt; field (issue 837): recorded as
/// <c>requiresTargetLanguage: true</c> in the manifest and refused on every other field with ARN0053.
/// </summary>
public sealed class RequiresTargetLanguageTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        using Aronia.Assets;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
        """;

    private static GeneratorHarness.Run Run(string declarations) => GeneratorHarness.RunGenerator(new ModelGenerator(), Header + "\n" + declarations);

    [Fact]
    public void Records_the_mark_on_references_and_reference_lists_in_the_manifest()
    {
        var run = Run("""
            [Entry("tag")]
            public sealed partial record Tag : IEntry
            {
                [Title] public required string Label { get; init; }
            }
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                [RequiresTargetLanguage] public Ref<Tag>? Target { get; init; }
                [RequiresTargetLanguage] public Refs<Tag> Targets { get; init; } = [];
                public Ref<Tag>? Plain { get; init; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Snapshot.Match("TargetLanguage.aronia.schema", manifest);
        Assert.Equal(2, manifest.Split("\"requiresTargetLanguage\": true").Length - 1);
        const string marker = "ManifestJson = \"\"\"\"\n";
        var start = manifest.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        var schema = ContentSchema.Parse(manifest[start..manifest.IndexOf("\"\"\"\";", start, StringComparison.Ordinal)]);
        var note = schema.FindType("note")!;
        Assert.True(note.FindField("target")!.RequiresTargetLanguage);
        Assert.True(note.FindField("targets")!.RequiresTargetLanguage);
        Assert.False(note.FindField("plain")!.RequiresTargetLanguage);
    }

    [Theory]
    [InlineData("""[RequiresTargetLanguage] public string? Text { get; init; }""", "text")]
    [InlineData("""[RequiresTargetLanguage] public Link? CallToAction { get; init; }""", "link")]
    [InlineData("""[RequiresTargetLanguage] public Asset<Image>? Hero { get; init; }""", "asset")]
    [InlineData("""[RequiresTargetLanguage] public IReadOnlyList<string> Names { get; init; } = [];""", "list")]
    [InlineData("""[RequiresTargetLanguage] public Item? Item { get; init; }""", "object")]
    [InlineData("""[RequiresTargetLanguage] public IReadOnlyList<Item> Items { get; init; } = [];""", "list of plain objects")]
    [InlineData("""[RequiresTargetLanguage] public Components<C> Items { get; init; } = [];""", "components")]
    [InlineData("""[Computed, RequiresTargetLanguage] public string? Line => null;""", "computed value")]
    public void On_a_field_that_is_not_a_reference_it_is_an_error(string member, string kind)
    {
        var run = Run($$"""
            public sealed record Item { public string? Text { get; init; } }
            public interface ISection : IComponent;
            [Component("c")] public sealed partial record C : ISection { public string? Text { get; init; } }
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                {{member}}
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0053");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.StartsWith($"[RequiresTargetLanguage] doesn't apply to '{MemberName(member)}': it is a {kind}", diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static string MemberName(string member)
    {
        var end = member.IndexOf(" {", StringComparison.Ordinal);
        if (end < 0)
        {
            end = member.IndexOf(" =>", StringComparison.Ordinal);
        }
        var head = member[..end];
        return head[(head.LastIndexOfAny([' ', '>', ']']) + 1)..];
    }
}
