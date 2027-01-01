using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// The editor attributes and label translations (M11-A, docs/spec/04-schema.md#editor-and-query-metadata): what they
/// write into the manifest, that a model without them keeps its manifest, and what misusing them reports.
/// </summary>
public sealed class EditorMetadataTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en", "nb")] public sealed partial class MainSite : ISite;
        """;

    private const string Model = """
        [Page("article"), WriteMode, Display("Article", Description = "A news story.")]
        public sealed partial record Article : IPage<Article>
        {
            [Title, Display("Heading", Description = "Shown at the top.", Order = 1, Placeholder = "Give it a heading")]
            public required string Heading { get; init; }

            [MultiLine, Display(Name = "Summary", Group = "Teaser")]
            public string? Summary { get; init; }

            [Format(TextFormats.Email), Editor("opening-hours/week"), Display("Contact", Group = "Teaser")]
            public string? Contact { get; init; }

            [Format(TextFormats.Url)]
            public IReadOnlyList<string> Links { get; init; } = [];

            [Hidden]
            public string? Legacy { get; init; }

            [ReadOnly, Format(TextFormats.Color)]
            public string Accent { get; init; } = "#1a7f5a";

            public Kind Kind { get; init; } = Kind.Story;

            [Display("Search engines", Group = "SEO")]
            public Seo Seo { get; init; } = new();

            [Display("Notes")]
            public IReadOnlyList<Note> Notes { get; init; } = [];
        }

        public enum Kind
        {
            [Display("News story")] Story,
            Guide,
        }

        public sealed record Seo
        {
            [Display("Title", Group = "SEO", Placeholder = "As the heading")]
            public string? Title { get; init; }
        }

        public sealed record Note
        {
            public string? Text { get; init; }
        }
        """;

    private const string Labels = """
        <?xml version="1.0" encoding="utf-8"?>
        <root>
          <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
          <data name="article" xml:space="preserve"><value>Artikkel</value></data>
          <data name="article:description" xml:space="preserve"><value>En nyhetssak.</value></data>
          <data name="article.heading" xml:space="preserve"><value>Overskrift</value></data>
          <data name="article.heading:description" xml:space="preserve"><value>Vises øverst.</value></data>
          <data name="article.heading:placeholder" xml:space="preserve"><value>Gi den en overskrift</value></data>
          <data name="article.summary" xml:space="preserve"><value>Sammendrag</value></data>
          <data name="article.contact" xml:space="preserve"><value>Kontakt</value></data>
          <data name="article.seo" xml:space="preserve"><value>Søkemotorer</value></data>
          <data name="article.seo.title" xml:space="preserve"><value>Tittel i søk</value></data>
          <data name="article.notes" xml:space="preserve"><value>Notater</value></data>
          <data name="article.slug" xml:space="preserve"><value>Adresse</value></data>
          <data name="redirect.from" xml:space="preserve"><value>Fra adresse</value></data>
          <data name="redirect.from:description" xml:space="preserve"><value>Adressen som skal omdirigeres, eller et prefiks som slutter på /*.</value></data>
          <data name="redirect.to" xml:space="preserve"><value>Til</value></data>
          <data name="redirect.to:description" xml:space="preserve"><value>Hvor den går. La stå tom for 410 (borte).</value></data>
          <data name="redirect.status" xml:space="preserve"><value>Statuskode</value></data>
          <data name="redirect.status:description" xml:space="preserve"><value>301, 302, 307, 308 eller 410 (borte, uten mål).</value></data>
          <data name="redirect.fromLocale" xml:space="preserve"><value>Språk for adressen</value></data>
          <data name="redirect.fromLocale:description" xml:space="preserve"><value>Språket adressen hører til, på et nettsted med eget vertsnavn per språk.</value></data>
          <data name="Seo.title" xml:space="preserve"><value>Tittel</value></data>
          <data name="Seo.title:placeholder" xml:space="preserve"><value>Som overskriften</value></data>
          <data name="group:Teaser" xml:space="preserve"><value>Ingress</value></data>
          <data name="group:SEO" xml:space="preserve"><value>Søk</value></data>
          <data name="Kind.story" xml:space="preserve"><value>Nyhetssak</value></data>
          <data name="Kind.guide" xml:space="preserve"><value>Veiledning</value></data>
        </root>
        """;

    private static GeneratorHarness.Run Run(string declarations, params (string Path, string Text)[] files) =>
        GeneratorHarness.RunGenerator(new ModelGenerator(), files, Header + "\n" + declarations);

    [Fact]
    public void Writes_labels_hints_and_translations_into_the_manifest()
    {
        var run = Run(Model, ("/model/Labels.nb.resx", Labels));
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Snapshot.Match("Editor.aronia.schema", run.Source("aronia.schema.g.cs"));
        // The GraphQL schema doesn't carry labels: it is the same as without them, but for the manifest hash it names.
        static string Sdl(GeneratorHarness.Run r) => System.Text.RegularExpressions.Regex.Replace(r.Source("aronia.graphql.g.cs"), "sha256:[0-9a-f]{64}", "sha256:…");
        Assert.Equal(Sdl(Run(Plain)), Sdl(run));
    }

    [Fact]
    public void A_model_without_editor_attributes_keeps_its_manifest_and_hash()
    {
        // The labels file of a model that has none of the attributes translates nothing that has a default; without it, and
        // without the attributes, the manifest is byte for byte what it was before M11.
        var stripped = Run(Plain);
        Assert.Empty(stripped.GeneratorDiagnostics);
        var manifest = stripped.Source("aronia.schema.g.cs");
        // The built-in redirect carries its own default labels and help texts; nothing the model declared gets any.
        var custom = manifest[..manifest.IndexOf("\"key\": \"redirect\"", StringComparison.Ordinal)];
        foreach (var member in new[] { "\"label\": ", "\"description\": ", "\"group\": ", "\"order\": ", "\"hidden\": ", "\"readOnly\": ", "\"multiLine\": ", "\"editor\": ", "\"placeholder\": ", "\"writeMode\": ", "\"labels\": " })
        {
            Assert.DoesNotContain(member, custom, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("\"format\": \"email\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Built_in_types_are_not_required_in_a_labels_file_but_can_be_translated()
    {
        var onlyOne = """
            <root>
              <data name="redirect.to" xml:space="preserve"><value>Til</value></data>
            </root>
            """;
        var run = Run(Plain, ("/model/Labels.nb.resx", onlyOne));
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Contains("\"redirect.to\": \"Til\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_language_lacking_a_default_text_is_a_warning_and_still_builds()
    {
        var partial = """
            <root>
              <data name="article" xml:space="preserve"><value>Artikkel</value></data>
            </root>
            """;
        var run = Run(Model, ("/model/Labels.nb.resx", partial));
        var warning = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0032", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("Labels.nb.resx", warning.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("article.heading", warning.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("\"nb\": {\n      \"article\": \"Artikkel\"\n    }", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    // An unknown key, a type's description by the field rule (description is a field key here), a non-string resource,
    // an empty text, a key twice, a file whose language isn't one, and XML that doesn't parse.
    [InlineData("Labels.nb.resx", """<root><data name="article.nope"><value>x</value></data></root>""")]
    [InlineData("Labels.nb.resx", """<root><data name="article.description"><value>x</value></data></root>""")]
    [InlineData("Labels.nb.resx", """<root><data name="article" type="System.Byte[]"><value>AA==</value></data></root>""")]
    [InlineData("Labels.nb.resx", """<root><data name="article"><value> </value></data></root>""")]
    [InlineData("Labels.nb.resx", """<root><data name="article"><value>a</value></data><data name="article"><value>b</value></data></root>""")]
    [InlineData("Labels.Norsk.resx", """<root/>""")]
    [InlineData("Labels.nb.resx", """<root><data name="article"><value>a</value></root>""")]
    public void Invalid_translations_are_errors(string file, string text)
    {
        var run = Run("""[Entry("article"), Display("Article")] public sealed partial record Article : IEntry { public string? Title { get; init; } }""",
            ("/model/" + file, text));
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0031" && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(run.HintNames, n => n == "aronia.schema.g.cs");
    }

    [Theory]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [MultiLine] public int Count { get; init; } }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Format("email")] public bool Flag { get; init; } }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Format("phone")] public string? Phone { get; init; } }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [MultiLine] public IReadOnlyList<string> Lines { get; init; } = []; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Display(Placeholder = "Type here")] [Computed] public int Count => 1; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [ReadOnly] [Computed] public int Count => 1; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [MultiLine] [Computed] public int Count => 1; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Format("email")] [Computed] public int Count => 1; }""")]
    [InlineData("""[Entry("e"), Display("E", Group = "Main")] public sealed partial record E : IEntry;""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Display(Name = "")] public string? Title { get; init; } }""")]
    [InlineData("""public enum K { [Display("A", Description = "The first")] A, B } [Entry("e")] public sealed partial record E : IEntry { public K K { get; init; } }""")]
    [InlineData("""[Display("Meta")] public sealed record Meta { public string? Title { get; init; } } [Entry("e")] public sealed partial record E : IEntry { public Meta Meta { get; init; } = new(); }""")]
    [InlineData("""public sealed record Item { public string? T { get; init; } } [Entry("e")] public sealed partial record E : IEntry { [Format("url")] public IReadOnlyList<Item> Items { get; init; } = []; }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [MultiLine] public Slug Handle { get; init; } = "x"; }""")]
    [InlineData("""[Entry("e"), Display("E", Placeholder = "Something")] public sealed partial record E : IEntry;""")]
    [InlineData("""public enum K { [Display("A", Placeholder = "x")] A, B } [Entry("e")] public sealed partial record E : IEntry { public K K { get; init; } }""")]
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Display(Placeholder = " ")] public string? Title { get; init; } }""")]
    public void Misused_editor_attributes_are_errors(string declaration)
    {
        var run = Run(declaration);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0030" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void A_computed_value_takes_display_and_hidden_and_its_label_translations()
    {
        const string declaration = """
            [Entry("article")]
            public sealed partial record Article : IEntry
            {
                [Title] public required string Heading { get; init; }
                [Computed, Display("Words", Description = "Counted on publish.", Group = "Details", Order = 2)]
                public int Words => Heading.Length;
                [Computed, Hidden] public int HiddenCount => Heading.Length;
                [Computed] public int Plain => Heading.Length;
            }
            """;
        const string labels = """
            <root>
              <data name="article.words" xml:space="preserve"><value>Ord</value></data>
              <data name="article.words:description" xml:space="preserve"><value>Telles ved publisering.</value></data>
              <data name="group:Details" xml:space="preserve"><value>Detaljer</value></data>
            </root>
            """;
        var run = Run(declaration, ("/model/Labels.nb.resx", labels));
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        var start = manifest.IndexOf("\"computed\": [", StringComparison.Ordinal);
        var computed = manifest[start..manifest.IndexOf("]\n    }", start, StringComparison.Ordinal)];
        Assert.Contains("\"key\": \"words\"", computed, StringComparison.Ordinal);
        Assert.Contains("\"label\": \"Words\"", computed, StringComparison.Ordinal);
        Assert.Contains("\"description\": \"Counted on publish.\"", computed, StringComparison.Ordinal);
        Assert.Contains("\"group\": \"Details\"", computed, StringComparison.Ordinal);
        Assert.Contains("\"order\": 2", computed, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"hiddenCount\"", computed, StringComparison.Ordinal);
        Assert.Contains("\"hidden\": true", computed, StringComparison.Ordinal);
        Assert.DoesNotContain("\"placeholder\"", computed, StringComparison.Ordinal);
        Assert.DoesNotContain("\"readOnly\"", computed, StringComparison.Ordinal);
        Assert.DoesNotContain("\"multiLine\"", computed, StringComparison.Ordinal);
        Assert.Contains("\"article.words\": \"Ord\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"article.words:description\": \"Telles ved publisering.\"", manifest, StringComparison.Ordinal);
        // A computed value without a display name or description has neither.
        var plainStart = computed.IndexOf("\"key\": \"plain\"", StringComparison.Ordinal);
        var plain = computed[plainStart..];
        Assert.DoesNotContain("\"label\"", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("\"description\"", plain, StringComparison.Ordinal);
        Assert.DoesNotContain("\"hidden\"", plain, StringComparison.Ordinal);

        // A language that lacks a computed value's default text is warned about, as for a field.
        var missing = Run(declaration, ("/model/Labels.nb.resx", "<root/>"));
        var warning = Assert.Single(missing.GeneratorDiagnostics);
        Assert.Equal("ARN0032", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("article.words", warning.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[Display(Placeholder = "Type here")] [Computed] public int Count => 1;""")]
    [InlineData("""[ReadOnly] [Computed] public int Count => 1;""")]
    [InlineData("""[MultiLine] [Computed] public int Count => 1;""")]
    [InlineData("""[Format("email")] [Computed] public int Count => 1;""")]
    public void A_refused_editor_attribute_on_a_computed_value_says_it_is_shown_calculated_and_never_typed(string member)
    {
        var run = Run($$"""
            [Entry("e")] public sealed partial record E : IEntry
            {
                [Title] public required string Title { get; init; }
                {{member}}
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0030", error.Id);
        Assert.Contains("shown in the form, calculated and never typed", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_sites_display_is_its_label_translated_as_site_id()
    {
        const string Site = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en"), Display("Main site")] public sealed partial class MainSite : ISite;
            [Site("docs", "en")] public sealed partial class DocsSite : ISite;
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [("/model/Labels.nb.resx", """
            <root><data name="site:main" xml:space="preserve"><value>Hovednettsted</value></data></root>
            """)], Site);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"id\": \"main\",\n      \"label\": \"Main site\",", manifest, StringComparison.Ordinal);
        Assert.Contains("\"site:main\": \"Hovednettsted\"", manifest, StringComparison.Ordinal);
        // A site without [Display] has no label: its id is its name.
        Assert.Contains("\"id\": \"docs\",\n      \"locales\"", manifest, StringComparison.Ordinal);

        // A language that leaves the label out is warned about; a key for a site the model doesn't have fails.
        var missing = GeneratorHarness.RunGenerator(new ModelGenerator(), [("/model/Labels.nb.resx", "<root/>")], Site);
        Assert.Contains(missing.GeneratorDiagnostics, d => d.Id == "ARN0032" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("site:main", StringComparison.Ordinal));
        var unknown = GeneratorHarness.RunGenerator(new ModelGenerator(), [("/model/Labels.nb.resx", """
            <root><data name="site:main" xml:space="preserve"><value>Hoved</value></data><data name="site:nope" xml:space="preserve"><value>x</value></data></root>
            """)], Site);
        Assert.Contains(unknown.GeneratorDiagnostics, d => d.Id == "ARN0031" && d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void A_site_takes_a_name_only()
    {
        var run = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en"), Display("Main", Description = "The main site")] public sealed partial class MainSite : ISite;
            """);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0030");
    }

    [Theory]
    // A component or asset type, a plain object, a type whose every place is grouped, hidden, a reference or a date, and a retired text.
    [InlineData("""[Component("c"), WriteMode] public sealed partial record C : IComponent { public string? Text { get; init; } }""")]
    [InlineData("""[Asset("a"), WriteMode] public sealed partial record A : IImage { public string? Caption { get; init; } }""")]
    [InlineData("""[WriteMode] public sealed record Seo { public string? Title { get; init; } } [Entry("e")] public sealed partial record E : IEntry { public string? Title { get; init; } public Seo Seo { get; init; } = new(); }""")]
    [InlineData("""[Entry("e"), WriteMode] public sealed partial record E : IEntry { [Display(Group = "Details")] public string? Title { get; init; } }""")]
    [InlineData("""[Entry("e"), WriteMode] public sealed partial record E : IEntry { [Hidden] public string? Title { get; init; } public DateOnly? On { get; init; } }""")]
    [InlineData("""[Page("p"), WriteMode] public sealed partial record P : IPage<P> { [Retired] public string? Title { get; init; } }""")]
    public void Write_mode_needs_an_entry_or_page_type_with_a_place_to_write_in(string declaration)
    {
        var run = Run(declaration);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0039");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.DoesNotContain("\"writeMode\"", run.HintNames.Contains("aronia.schema.g.cs") ? run.Source("aronia.schema.g.cs") : "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""[Entry("e"), WriteMode] public sealed partial record E : IEntry { [Display(Group = "Details")] public string? Title { get; init; } public RichText Body { get; init; } = RichText.Empty; }""")]
    [InlineData("""[Component("c")] public sealed partial record C : IComponent { public string? Text { get; init; } } [Page("p"), WriteMode] public sealed partial record P : IPage<P> { public Components<C> Blocks { get; init; } = []; }""")]
    public void Write_mode_is_recorded_on_a_type_with_a_place(string declaration)
    {
        var run = Run(declaration);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains("\"writeMode\": true", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    /// <summary>The same model without its editor attributes.</summary>
    private const string Plain = """
        [Page("article")]
        public sealed partial record Article : IPage<Article>
        {
            [Title]
            public required string Heading { get; init; }

            public string? Summary { get; init; }

            public string? Contact { get; init; }

            public IReadOnlyList<string> Links { get; init; } = [];

            public string? Legacy { get; init; }

            public string Accent { get; init; } = "#1a7f5a";

            public Kind Kind { get; init; } = Kind.Story;

            public Seo Seo { get; init; } = new();

            public IReadOnlyList<Note> Notes { get; init; } = [];
        }

        public enum Kind
        {
            Story,
            Guide,
        }

        public sealed record Seo
        {
            public string? Title { get; init; }
        }

        public sealed record Note
        {
            public string? Text { get; init; }
        }
        """;
}
