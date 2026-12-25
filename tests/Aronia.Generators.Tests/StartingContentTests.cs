using System.Globalization;
using Aronia.Schema;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Aronia.Generators.Tests;

/// <summary>
/// Starting content (<c>StartingContent&lt;T&gt;</c>, issue 242): what the typed declaration writes into the manifest
/// and what ARN0042 refuses, with the expression's location.
/// </summary>
public sealed class StartingContentTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;

        namespace Sample.Model;

        public sealed partial class SampleModel : IContentModel;

        [Site("main", "en")]
        public sealed partial class MainSite : ISite;

        public interface ISection : IComponent;

        public enum Level
        {
            Low,
            High,
            [EnumKey("custom")] Custom,
        }

        public sealed record Seo
        {
            [MaxLength(5)] public string? Title { get; init; }
            public string? Note { get; init; }
        }

        public sealed record LinkItem
        {
            [MaxLength(3)] public string? Label { get; init; }
        }

        [Component("hero")]
        public sealed partial record Hero : ISection
        {
            [Title] public required string Headline { get; init; }
            public RichText Answer { get; init; } = RichText.Empty;
        }

        [Component("faqItem")]
        public sealed partial record FaqItem : IComponent
        {
            public required string Question { get; init; }
            public required RichText Answer { get; init; }
        }

        [Component("faq")]
        public sealed partial record Faq : ISection
        {
            public Components<FaqItem> Items { get; init; } = [];
        }

        [Entry("author")]
        public sealed partial record Author : IEntry
        {
            [Title] public required string Name { get; init; }
        }

        [Entry("article")]
        public sealed partial record Article : IEntry
        {
            private const string Prefix = "A";
            private const int CountConstant = 7;
            private const bool FeaturedConstant = true;
            private const Level DefaultLevel = Level.Custom;
            private static readonly string DynamicText = "not constant";

        %STARTING%

            [Title, MaxLength(20)] public required string Heading { get; init; }
            public string? Summary { get; init; }
            [MaxLength(5)] public string? Short { get; init; }
            [MinLength(2)] public string? Longer { get; init; }
            [Range(0, 10)] public int Score { get; init; }
            [Range(0, 10)] public decimal Amount { get; init; }
            [Pattern("^[a-z]+$")] public string? Patterned { get; init; }
            [Format(TextFormats.Email)] public string? Email { get; init; }
            public GeoPoint? Place { get; init; }
            public string Tagline { get; init; } = "Welcome";
            public int Count { get; init; }
            public long Views { get; init; }
            public bool Featured { get; init; }
            public decimal Price { get; init; }
            public Level Rank { get; init; }
            [MaxItems(2)] public IReadOnlyList<string> Keywords { get; init; } = [];
            public IReadOnlyList<Level> Levels { get; init; } = [];
            public IReadOnlyList<LinkItem> Links { get; init; } = [];
            public Seo Seo { get; init; } = new();
            public RichText Body { get; init; } = RichText.Empty;
            public Components<ISection> Sections { get; init; } = [];
            [AllowComponents<Hero>] public Components<ISection> AllowedHero { get; init; } = [];
            public Component<Hero>? Feature { get; init; }
            public Ref<Author>? Author { get; init; }
            public Link? CallToAction { get; init; }
            public DateTimeOffset? StartsAt { get; init; }
            [Retired] public string? Old { get; init; }
            [Unique] public string? Code { get; init; }
            [Computed] public int Words => 0;
        }
        """;

    private static string Model(string chain) =>
        Header.Replace("%STARTING%", $"public static StartingContent<Article> StartingContent {{ get; }} = {chain};", StringComparison.Ordinal);

    private static GeneratorHarness.Run Run(string chain) => GeneratorHarness.RunGenerator(new ModelGenerator(), Model(chain));

    private static ContentSchema Manifest(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        return ContentSchema.Parse(source[source.IndexOf('{', source.IndexOf("\"\"\"", StringComparison.Ordinal))..(source.LastIndexOf('}', source.LastIndexOf("\"\"\"", StringComparison.Ordinal)) + 1)]);
    }

    private static List<Diagnostic> Errors(GeneratorHarness.Run run) => [.. run.GeneratorDiagnostics.Where(d => d.Id == "ARN0042")];

    private static int LineOf(string source, string expression, int occurrence = 0)
    {
        var lines = source.Split('\n');
        var seen = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var at = 0;
            while ((at = lines[i].IndexOf(expression, at, StringComparison.Ordinal)) >= 0)
            {
                if (seen++ == occurrence)
                {
                    return i;
                }
                at += expression.Length;
            }
        }
        throw new InvalidOperationException($"'{expression}' isn't in the model.");
    }

    [Fact]
    public void Writes_every_accepted_form_into_the_manifest()
    {
        var chain = """"
            StartingContent.For<Article>()
                .Set(a => a.Heading, """A start""")
                .Set(a => a.Summary, $"{Prefix} summary")
                .Set(a => a.Count, CountConstant)
                .Set(a => a.Views, 9L)
                .Set(a => a.Featured, FeaturedConstant)
                .Set(a => a.Price, 19.90m)
                .Set(a => a.Rank, DefaultLevel)
                .Set(a => a.Keywords, ["one", "two"])
                .Set(a => a.Levels, [Level.Low, Level.High])
                .Set(a => a.Links, [new() { Label = "Go" }])
                .Set(a => a.Seo, new() { Title = "Short", Note = "N" })
                .Markdown(a => a.Body, """
                    ## Overview
                    Start here.
                    """)
                .Set(a => a.Sections, [
                    new Hero { Headline = "Banner", Answer = StartingMarkdown.From("**Bold** answer") },
                    new Faq { Items = [new FaqItem { Question = "Q", Answer = StartingMarkdown.From("## Answer") }] }
                ])
                .Set(a => a.Feature, new Hero { Headline = "Feature" })
            """";
        var run = Run(chain);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);

        const string expected = """
            {
              "heading": "A start",
              "summary": "A summary",
              "count": 7,
              "views": 9,
              "featured": true,
              "price": "19.9",
              "rank": "custom",
              "keywords": ["one", "two"],
              "levels": ["low", "high"],
              "links": [ { "fields": { "label": "Go" } } ],
              "seo": { "title": "Short", "note": "N" },
              "body": { "$markdown": "## Overview\nStart here." },
              "sections": [
                { "type": "hero", "fields": { "headline": "Banner", "answer": { "$markdown": "**Bold** answer" } } },
                { "type": "faq", "fields": { "items": [ { "type": "faqItem", "fields": { "question": "Q", "answer": { "$markdown": "## Answer" } } } ] } }
              ],
              "feature": { "type": "hero", "fields": { "headline": "Feature" } }
            }
            """;
        var manifest = Manifest(run);
        Assert.Equal(System.Text.Json.Nodes.JsonNode.Parse(expected)!.ToJsonString(), manifest.FindType("article")!.Manifest.StartingContent!.ToJsonString());
        Assert.Null(manifest.FindType("author")!.Manifest.StartingContent);
    }

    [Fact]
    public void Accepts_an_empty_starting_content_and_a_lone_const()
    {
        var empty = Run("StartingContent.For<Article>()");
        Assert.Empty(empty.GeneratorDiagnostics);
        Assert.Equal("{}", Manifest(empty).FindType("article")!.Manifest.StartingContent!.ToJsonString());

        var one = Run("""StartingContent.For<Article>().Set(a => a.Summary, "Only")""");
        Assert.Empty(one.GeneratorDiagnostics);
        Assert.Equal("""{"summary":"Only"}""", Manifest(one).FindType("article")!.Manifest.StartingContent!.ToJsonString());
    }

    [Fact]
    public void A_declaration_is_ignored_on_types_without_one_and_an_instance_field_named_StartingContent_stays_a_field()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                public string? StartingContent { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = Manifest(run);
        var type = manifest.FindType("thing")!;
        Assert.Null(type.Manifest.StartingContent);
        Assert.Equal("text", type.FindField("startingContent")!.Kind.ToString().ToLowerInvariant());
    }

    [Fact]
    public void A_method_call_is_refused_at_its_expression()
    {
        const string chain = """StartingContent.For<Article>().Set(a => a.Heading, Method())""";
        var source = Header.Replace("%STARTING%", $"private static string Method() => \"x\";\npublic static StartingContent<Article> StartingContent {{ get; }} = {chain};", StringComparison.Ordinal);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        var error = Assert.Single(Errors(run));
        Assert.Contains("must be a constant", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal(LineOf(source, "Method())"), error.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Theory]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Summary, DynamicText)""", "must be a constant", "DynamicText)")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.StartsAt, DateTimeOffset.Now)""", "have no constant form", "DateTimeOffset.Now")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Author, null)""", "references", "null")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Code, "Same code")""", "[Unique]", "\"Same code\"")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Summary, "a").Set(a => a.Summary, "b")""", "is set more than once", "a => a.Summary")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Words, 3)""", "is a computed value, not a field", "a => a.Words")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Body, RichText.Empty)""", "rich-text fields take .Markdown", "RichText.Empty)")]
    [InlineData("""StartingContent.For<Article>().Markdown(a => a.Body, DynamicText)""", "must be a constant string of Markdown", "DynamicText)")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Seo, new() { Title = "Too long" })""", "is 8 characters; the maximum is 5", "\"Too long\"")]
    [InlineData("""StartingContent.For<Article>().Set(a => a.Keywords, ["one", "two", "three"])""", "has 3 items; the maximum is 2", "three")]
    public void Refuses_unsupported_or_invalid_starting_content_at_the_offending_expression(string chain, string expected, string offending)
    {
        var source = Model(chain);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        var error = Assert.Single(Errors(run));
        Assert.Contains(expected, error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal(LineOf(source, offending), error.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void Refuses_every_shared_fixture_case_with_the_same_rule_the_core_names()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "fixtures", "starting-content", "cases.json");
        var cases = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!["cases"]!.AsArray();
        foreach (var item in cases)
        {
            var fixture = item!.AsObject();
            var field = (string)fixture["field"]!;
            var csharp = (string)fixture["csharp"]!;
            var expected = (string)fixture["error"]!;
            var chain = $"StartingContent.For<Article>().Set(a => a.{field}, {csharp})";
            var source = Model(chain);
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
            var error = Assert.Single(Errors(run));
            Assert.True(error.GetMessage(CultureInfo.InvariantCulture).Contains(expected, StringComparison.Ordinal),
                $"{fixture["name"]}: expected '{expected}' in '{error.GetMessage(CultureInfo.InvariantCulture)}'");
            Assert.Equal(LineOf(source, "StartingContent.For<Article>().Set("), error.Location.GetLineSpan().StartLinePosition.Line);
        }
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("Can't find the repository root (Aronia.slnx).");
    }

    [Fact]
    public void Refuses_a_singleton_key()
    {
        var source = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("panel"), Singleton(Key = "key")]
            public sealed partial record Panel : IEntry
            {
                public static StartingContent<Panel> StartingContent { get; } = StartingContent.For<Panel>()
                    .Set(p => p.Key, "fixed")
                    .Set(p => p.Heading, "Hello");
                [Title] public required string Key { get; init; }
                public required string Heading { get; init; }
                [Unique] public string? Code { get; init; }
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        var error = Assert.Single(Errors(run));
        Assert.Contains("is the singleton's Key", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal(LineOf(source, "\"fixed\""), error.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void Refuses_a_static_StartingContent_that_is_not_the_builder_property()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                public static string StartingContent { get; } = "x";
                [Title] public required string Name { get; init; }
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0042");
        Assert.Contains("must be a property of type StartingContent<Thing>", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Refuses_starting_content_that_is_too_deep_or_too_long_markdown_without_crashing()
    {
        var deep = "new Node { Headline = \"Leaf\" }";
        for (var i = 0; i < 70; i++)
        {
            deep = $"new Node {{ Headline = \"Level {i}\", Next = {deep} }}";
        }
        var deepSource = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("tree")]
            public sealed partial record Tree : IEntry
            {
                public static StartingContent<Tree> StartingContent { get; } = StartingContent.For<Tree>().Set(t => t.Root, %DEEP%);
                [Title] public required string Name { get; init; }
                public Component<Node>? Root { get; init; }
            }
            [Component("node")]
            public sealed partial record Node : IComponent
            {
                public required string Headline { get; init; }
                public Component<Node>? Next { get; init; }
            }
            """.Replace("%DEEP%", deep, StringComparison.Ordinal);
        var deepRun = GeneratorHarness.RunGenerator(new ModelGenerator(), deepSource);
        var deepError = Assert.Single(Errors(deepRun));
        Assert.Contains("nests more than 16 levels deep", deepError.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var longMarkdown = new string('a', 200_001);
        var longSource = Model($"StartingContent.For<Article>().Markdown(a => a.Body, \"{longMarkdown}\")");
        var longRun = GeneratorHarness.RunGenerator(new ModelGenerator(), longSource);
        var longError = Assert.Single(Errors(longRun));
        Assert.Contains("characters of Markdown", longError.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Leaves_wrong_types_and_unknown_fields_to_the_C_sharp_compiler()
    {
        var unknown = GeneratorHarness.RunGenerator(new ModelGenerator(), Model("""StartingContent.For<Article>().Set(a => a.Nope, "x")"""));
        Assert.Contains(unknown.CompileErrors, d => d.Id == "CS1061");
        var wrongType = GeneratorHarness.RunGenerator(new ModelGenerator(), Model("""StartingContent.For<Article>().Set(a => a.Count, "x")"""));
        Assert.NotEmpty(wrongType.CompileErrors);
        // A component list takes component values directly (the implicit conversion), or wrapped in Component<T>.
        var typed = Run("""
            StartingContent.For<Article>().Set(a => a.Sections, [new Hero { Headline = "Direct" }])
            """);
        Assert.Empty(typed.CompileErrors);
        Assert.Empty(typed.GeneratorDiagnostics);
    }

    [Fact]
    public void Incremental_generation_caches_an_unchanged_model_and_regenerates_when_starting_content_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var article = Model("""StartingContent.For<Article>().Set(a => a.Summary, "One")""");
        var other = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class Other { }
            """;
        var compilation = CSharpCompilation.Create("Sample.Model",
            [CSharpSyntaxTree.ParseText(article, parse, path: "Article.cs", cancellationToken: ct), CSharpSyntaxTree.ParseText(other, parse, path: "Other.cs", cancellationToken: ct)],
            GeneratorHarness.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new ModelGenerator().AsSourceGenerator()], parseOptions: parse,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

        driver = driver.RunGenerators(compilation, ct);
        var first = driver.GetRunResult().Results[0];
        Assert.Contains("\"summary\": \"One\"", Source(first, "aronia.schema.g.cs"), StringComparison.Ordinal);

        // The same compilation again: every output comes from the cache.
        driver = driver.RunGenerators(compilation, ct);
        var second = driver.GetRunResult().Results[0];
        var cached = second.TrackedOutputSteps.SelectMany(p => p.Value).SelectMany(s => s.Outputs).ToList();
        Assert.NotEmpty(cached);
        Assert.All(cached, output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason));

        // Changing one type's starting content reruns the generator and writes the new manifest.
        var changed = compilation.ReplaceSyntaxTree(
            compilation.SyntaxTrees.First(t => t.FilePath == "Article.cs"),
            CSharpSyntaxTree.ParseText(Model("""StartingContent.For<Article>().Set(a => a.Summary, "Two")"""), parse, path: "Article.cs", cancellationToken: ct));
        driver = driver.RunGenerators(changed, ct);
        var third = driver.GetRunResult().Results[0];
        Assert.Contains("\"summary\": \"Two\"", Source(third, "aronia.schema.g.cs"), StringComparison.Ordinal);
        Assert.Contains(third.TrackedOutputSteps.SelectMany(p => p.Value).SelectMany(s => s.Outputs),
            output => output.Reason is IncrementalStepRunReason.Modified or IncrementalStepRunReason.New);
    }

    private static string Source(GeneratorRunResult result, string hintName) =>
        result.GeneratedSources.Single(s => s.HintName == hintName).SourceText.ToString();

    [Fact]
    public void Snapshot_of_the_typed_manifest_matches_the_model_schema()
    {
        var run = Run(""""
            StartingContent.For<Article>()
                .Set(a => a.Summary, "Typed")
                .Markdown(a => a.Body, """
                    ## Overview
                    """)
                .Set(a => a.Sections, [new Hero { Headline = "Banner" }])
            """");
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = Manifest(run);
        Assert.Equal(
            """{"summary":"Typed","body":{"$markdown":"## Overview"},"sections":[{"type":"hero","fields":{"headline":"Banner"}}]}""",
            manifest.FindType("article")!.Manifest.StartingContent!.ToJsonString());
    }
}
