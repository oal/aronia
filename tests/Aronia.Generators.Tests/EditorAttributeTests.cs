using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// [Editor("extension/editor")] (docs/spec/04-schema.md#editor-and-query-metadata): the custom admin editor a field
/// names, written to the manifest only when declared, and what doesn't take one.
/// </summary>
public sealed class EditorAttributeTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json;
        using Aronia;
        using Aronia.Assets;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        public enum Tone { Plain, Warm }
        public sealed record Meta { public string? Text { get; init; } }
        public sealed record RichMeta { public RichText Body { get; init; } = RichText.Empty; }
        public sealed record DeepMeta { public Inner Inner { get; init; } = new(); }
        public sealed record Inner { public Ref<Target>? Link { get; init; } }
        [Entry("target")] public sealed partial record Target : IEntry { [Title] public required string Title { get; init; } }
        public interface IBlock : IComponent;
        [Component("acmeBlock")] public sealed partial record Block : IBlock;
        """;

    private static GeneratorHarness.Run Run(string field) =>
        GeneratorHarness.RunGenerator(new ModelGenerator(), Header + "\n" + $$"""
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                {{field}}
            }
            """);

    [Theory]
    [InlineData("text", """[Editor("acme/text")] public string? Text { get; init; }""")]
    [InlineData("slug", """[Editor("acme/slug")] public Slug Handle { get; init; } = "x";""")]
    [InlineData("number", """[Editor("acme/number")] public int Count { get; init; }""")]
    [InlineData("decimal", """[Editor("acme/decimal")] public decimal Price { get; init; }""")]
    [InlineData("boolean", """[Editor("acme/boolean")] public bool On { get; init; }""")]
    [InlineData("date", """[Editor("acme/date")] public DateOnly? OnDate { get; init; }""")]
    [InlineData("time", """[Editor("acme/time")] public TimeOnly? At { get; init; }""")]
    [InlineData("instant", """[Editor("acme/instant")] public DateTimeOffset? StartsAt { get; init; }""")]
    [InlineData("enum", """[Editor("acme/enum")] public Tone Tone { get; init; }""")]
    [InlineData("list", """[Editor("acme/list")] public IReadOnlyList<string> Tags { get; init; } = [];""")]
    [InlineData("geo", """[Editor("acme/geo")] public GeoPoint? Where { get; init; }""")]
    [InlineData("json", """[Editor("acme/json")] public JsonElement? Raw { get; init; }""")]
    [InlineData("link", """[Editor("acme/link")] public Link? To { get; init; }""")]
    [InlineData("object", """[Editor("acme/object")] public Meta Meta { get; init; } = new();""")]
    public void Allowed_kinds_are_written_to_the_manifest(string kind, string field)
    {
        var run = Run(field);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0030");
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains($"\"editor\": \"acme/{kind}\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_custom_editor_is_written_on_plain_objects_fields_at_any_depth()
    {
        var run = Run("""
            [Editor("acme/meta")] public Nested Meta { get; init; } = new();
            public sealed record Nested { [Editor("acme/title")] public string? Title { get; init; } }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"editor\": \"acme/meta\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"editor\": \"acme/title\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void An_objects_inner_editor_does_not_change_localization_checks()
    {
        var run = Run("""
            [Editor("acme/meta")] public LocalizedMeta Meta { get; init; } = new();
            public sealed record LocalizedMeta
            {
                [Invariant, Editor("acme/code")] public string? Code { get; init; }
                [Localized, Editor("acme/title")] public string? Title { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0030");
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0021" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("LocalizedMeta.Code", StringComparison.Ordinal));
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0021" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("on 'Title'", StringComparison.Ordinal));
    }

    [Fact]
    public void A_custom_editor_is_written_on_page_component_and_asset_types()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Header + """

            [Page("acmePage")]
            public sealed partial record AcmePage : IPage<AcmePage>
            {
                [Title, Editor("acme/page")] public required string Heading { get; init; }
            }

            [Component("acmeCard")]
            public sealed partial record AcmeCard : IComponent
            {
                [Editor("acme/card")] public string? Caption { get; init; }
            }

            [Asset("acmeImage")]
            public sealed partial record AcmeImage : IImage
            {
                [Invariant] public AssetBlob? Blob { get; init; }
                [Editor("acme/alt")] public string? Alt { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"editor\": \"acme/page\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"editor\": \"acme/card\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"editor\": \"acme/alt\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void The_editor_key_changes_the_manifest_hash_and_no_generated_graphql()
    {
        var without = Run("public string? Text { get; init; }");
        var with = Run("""[Editor("opening-hours/week")] public string? Text { get; init; }""");
        static string Hash(GeneratorHarness.Run run)
        {
            var source = run.Source("aronia.schema.g.cs");
            var start = source.IndexOf("ManifestHash = \"", StringComparison.Ordinal) + "ManifestHash = \"".Length;
            return source[start..source.IndexOf('"', start)];
        }
        Assert.NotEqual(Hash(without), Hash(with));
        static string Sdl(GeneratorHarness.Run run) =>
            System.Text.RegularExpressions.Regex.Replace(run.Source("aronia.graphql.g.cs"), "sha256:[0-9a-f]{64}", "sha256:…");
        Assert.Equal(Sdl(without), Sdl(with));
        Assert.DoesNotContain("\"editor\":", without.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
        Assert.Contains("\"editor\": \"opening-hours/week\"", with.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[Editor("opening-hours")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("Opening-Hours/week")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("opening_hours/week")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("opening-hours/Week-2")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("opening-hours/2week")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("opening-hours/week/extra")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("opening-hours/week\n")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/week")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("week/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] public string? Text { get; init; }""", "isn't an editor key")]
    [InlineData("""[Editor("acme/x")] public RichText Body { get; init; } = RichText.Empty;""", "its kind is 'richText'")]
    [InlineData("""[Editor("acme/x")] public Component<Block>? Hero { get; init; }""", "its kind is 'component'")]
    [InlineData("""[Editor("acme/x")] public Components<Block> Blocks { get; init; } = [];""", "its kind is 'components'")]
    [InlineData("""[Editor("acme/x")] public Ref<Target>? TargetRef { get; init; }""", "its kind is 'ref'")]
    [InlineData("""[Editor("acme/x")] public Refs<Target> TargetRefs { get; init; } = [];""", "its kind is 'refs'")]
    [InlineData("""[Editor("acme/x")] public Asset<Image>? Picture { get; init; }""", "its kind is 'asset'")]
    [InlineData("""[Editor("acme/x")] public AssetBlob? Data { get; init; }""", "its kind is 'blob'")]
    [InlineData("""[Editor("acme/x")] public IReadOnlyList<Meta> Items { get; init; } = [];""", "it is an objects field")]
    [InlineData("""[Editor("acme/x")] public RichMeta Meta { get; init; } = new();""", "its field 'body' has kind 'richText'")]
    [InlineData("""[Editor("acme/x")] public DeepMeta Meta { get; init; } = new();""", "its field 'inner.link' has kind 'ref'")]
    [InlineData("""[MultiLine, Editor("acme/x")] public string? Text { get; init; }""", "also [MultiLine]")]
    public void Misused_editor_attributes_are_ARN0030_with_what_to_do(string field, string says)
    {
        var run = Run(field);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0030");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains(says, error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_types_custom_editor_is_read_from_metadata()
    {
        const string package = """
            using System.Collections.Generic;
            using Aronia;
            [assembly: ContentPackage("acme")]
            namespace Sample.Package;
            public sealed record AcmeMeta
            {
                [Editor("acme/alias")] public string? Alias { get; init; }
            }
            [Entry("acmeForm")]
            public sealed record AcmeForm : IEntry
            {
                [Title, Editor("acme/title")] public required string Name { get; init; }
                [Editor("acme/week")] public IReadOnlyList<string> Hours { get; init; } = [];
                public AcmeMeta Meta { get; init; } = new();
            }
            """;
        const string site = """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(AcmeForm))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """;
        var packageRun = GeneratorHarness.RunGeneratorInAssembly("Acme.Package", new ModelGenerator(), package);
        Assert.Empty(packageRun.GeneratorDiagnostics);
        var reference = GeneratorHarness.CompileAssembly("Acme.Package", package);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"editor\": \"acme/title\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"editor\": \"acme/week\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"editor\": \"acme/alias\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_types_refused_editor_is_an_error_in_the_package_and_through_its_site()
    {
        const string package = """
            using Aronia;
            [assembly: ContentPackage("acme")]
            namespace Sample.Package;
            [Entry("acmeForm")]
            public sealed record AcmeForm : IEntry
            {
                [Title] public required string Name { get; init; }
                [Editor("acme/body")] public RichText Body { get; init; } = RichText.Empty;
            }
            """;
        const string site = """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(AcmeForm))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """;
        var packageRun = GeneratorHarness.RunGeneratorInAssembly("Acme.Package", new ModelGenerator(), package);
        Assert.Contains(packageRun.GeneratorDiagnostics, d => d.Id == "ARN0030" && d.Severity == DiagnosticSeverity.Error);
        var reference = GeneratorHarness.CompileAssembly("Acme.Package", package);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        Assert.Contains("ARN0030", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}
