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

        [Component("deck")]
        public sealed partial record Deck : IComponent
        {
            public RichText<Hero> Body { get; init; } = RichText<Hero>.Empty;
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
            private static readonly Article Defaults = new() { Heading = "D", Alias = new Slug("d") };

        %STARTING%

            [Title, MaxLength(20)] public required string Heading { get; init; }
            public string? Summary { get; init; }
            public required Slug Alias { get; init; }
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
            [Range(0, double.MaxValue)] public decimal Huge { get; init; }
            public double Rating { get; init; }
            public int? OptionalScore { get; init; }
            public Level Rank { get; init; }
            [MaxItems(2)] public IReadOnlyList<string> Keywords { get; init; } = [];
            public IReadOnlyList<Level> Levels { get; init; } = [];
            public IReadOnlyList<LinkItem> Links { get; init; } = [];
            public Seo Seo { get; init; } = new();
            public RichText Body { get; init; } = RichText.Empty;
            public Components<ISection> Sections { get; init; } = [];
            [AllowComponents<Hero>] public Components<ISection> AllowedHero { get; init; } = [];
            public Component<Hero>? Feature { get; init; }
            public Component<Deck>? Deck { get; init; }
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
                .Set(a => a.Alias, "start-slug")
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
                .Set(a => a.Deck, new Deck { Body = StartingMarkdown.From("## Deck") })
            """";
        var run = Run(chain);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);

        const string expected = """
            {
              "heading": "A start",
              "summary": "A summary",
              "alias": "start-slug",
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
              "feature": { "type": "hero", "fields": { "headline": "Feature" } },
              "deck": { "type": "deck", "fields": { "body": { "$markdown": "## Deck" } } }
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
        var unknown = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), Model("""StartingContent.For<Article>().Set(a => a.Nope, "x")"""));
        Assert.Contains(unknown.CompileErrors, d => d.Id == "CS1061");
        var wrongType = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), Model("""StartingContent.For<Article>().Set(a => a.Count, "x")"""));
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
    public void Nullable_values_and_plain_object_lists_convert()
    {
        var run = Run("""
            StartingContent.For<Article>()
                .Set(a => a.OptionalScore, 5)
                .Set(a => a.Seo, new Seo { Title = "Named", Note = "N" })
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("""{"optionalScore":5,"seo":{"title":"Named","note":"N"}}""",
            Manifest(run).FindType("article")!.Manifest.StartingContent!.ToJsonString());
    }

    [Fact]
    public void Refuses_spreads_nested_selectors_and_values_that_dont_convert_to_the_field_type()
    {
        var spread = Run("""StartingContent.For<Article>().Set(a => a.Keywords, [.. new[] { "a" }, "b"])""");
        var spreadError = Assert.Single(Errors(spread));
        Assert.Contains("spread elements", spreadError.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var nested = Run("""StartingContent.For<Article>().Set(a => a.Seo.Title, "abc")""");
        Assert.Contains("directly on the lambda's own parameter", Assert.Single(Errors(nested)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var other = Run("""StartingContent.For<Article>().Set(a => Defaults.Summary, "abc")""");
        Assert.Contains("directly on the lambda's own parameter", Assert.Single(Errors(other)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var spreadSections = Run("""StartingContent.For<Article>().Set(a => a.Sections, [.. new Component<ISection>[] { new Hero { Headline = "a" } }])""");
        Assert.Contains("spread elements", Assert.Single(Errors(spreadSections)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        foreach (var value in new[] { "1.5", "2.7m" })
        {
            var rounding = Run($"StartingContent.For<Article>().Set(a => a.Count, {value})");
            var error = Assert.Single(Errors(rounding));
            Assert.Contains("must convert implicitly to 'int'", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        var boxed = Run("""StartingContent.For<Article>().Set<object>(a => a.Count, "x")""");
        Assert.Contains("must convert implicitly to 'int'", Assert.Single(Errors(boxed)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.DoesNotContain(boxed.GeneratorDiagnostics, d => d.Id == "CS8785");
    }

    [Fact]
    public void Refuses_integer_values_outside_the_json_safe_range()
    {
        var tooBig = Run("""StartingContent.For<Article>().Set(a => a.Views, 9007199254740992L)""");
        Assert.Contains("outside ±9007199254740991", Assert.Single(Errors(tooBig)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var tooBigInt = Run("""StartingContent.For<Article>().Set<long>(a => a.Count, 99999999999L)""");
        Assert.Single(Errors(tooBigInt));
    }

    [Fact]
    public void A_range_beyond_decimals_and_a_char_are_refused_without_crashing()
    {
        var huge = Run("""StartingContent.For<Article>().Set(a => a.Huge, 10m)""");
        Assert.Empty(huge.GeneratorDiagnostics);
        Assert.Empty(huge.CompileErrors);
        Assert.Equal("""{"huge":"10"}""", Manifest(huge).FindType("article")!.Manifest.StartingContent!.ToJsonString());

        foreach (var chain in new[] { """StartingContent.For<Article>().Set(a => a.Rating, 'a')""", """StartingContent.For<Article>().Set(a => a.Price, 'a')""" })
        {
            var fromChar = Run(chain);
            var error = Assert.Single(Errors(fromChar));
            Assert.Contains("char", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.DoesNotContain(fromChar.GeneratorDiagnostics, d => d.Id == "CS8785");
        }
    }

    [Fact]
    public void Refuses_For_of_another_type_and_starting_content_on_a_type_that_cannot_have_one()
    {
        var wrongType = Run("""StartingContent.For<Author>().Set(a => a.Summary, "x")""");
        var typeError = Assert.Single(Errors(wrongType));
        Assert.Contains("must name 'Article'", typeError.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var plain = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                public static StartingContent<Thing> StartingContent { get; } = StartingContent.For<Thing>();
                public Seo? Seo { get; init; }
                [Title] public required string Name { get; init; }
            }
            public sealed record Seo
            {
                public static StartingContent<Seo> StartingContent { get; } = StartingContent.For<Seo>();
                public string? Title { get; init; }
            }
            """);
        Assert.Contains("a plain object has no entries", Assert.Single(Errors(plain)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var component = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Component("badge")]
            public sealed partial record Badge : IComponent
            {
                public static StartingContent<Badge> StartingContent { get; } = StartingContent.For<Badge>();
                public string? Text { get; init; }
            }
            """);
        Assert.Contains("a component type that isn't standalone can't have starting content", Assert.Single(Errors(component)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var inherited = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public abstract record Base : IEntry
            {
                public static StartingContent<Base> StartingContent { get; } = StartingContent.For<Base>();
            }
            [Entry("thing")]
            public sealed partial record Thing : Base
            {
                [Title] public required string Name { get; init; }
            }
            """);
        Assert.Contains("base type", Assert.Single(Errors(inherited)).GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_derived_from_another_entry_type_has_its_own_or_none()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public partial record Thing : IEntry
            {
                public static StartingContent<Thing> StartingContent { get; } = StartingContent.For<Thing>().Set(t => t.Name, "Thing");
                [Title] public required string Name { get; init; }
            }
            [Entry("own")]
            public sealed partial record Own : Thing
            {
                public static new StartingContent<Own> StartingContent { get; } = StartingContent.For<Own>().Set(t => t.Name, "Own");
            }
            [Entry("none")]
            public sealed partial record None : Thing;
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("""{"name":"Thing"}""", Manifest(run).FindType("thing")!.Manifest.StartingContent!.ToJsonString());
        Assert.Equal("""{"name":"Own"}""", Manifest(run).FindType("own")!.Manifest.StartingContent!.ToJsonString());
        Assert.Null(Manifest(run).FindType("none")!.Manifest.StartingContent);
    }

    [Fact]
    public void Reads_an_expression_bodied_property_and_named_arguments()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                public static StartingContent<Thing> StartingContent => StartingContent.For<Thing>().Set(value: "Named", field: t => t.Name);
                [Title] public required string Name { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("""{"name":"Named"}""", Manifest(run).FindType("thing")!.Manifest.StartingContent!.ToJsonString());
    }

    [Fact]
    public void Reads_a_partial_type_split_over_two_files()
    {
        var first = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("article")]
            public sealed partial record Article : IEntry
            {
                [Title] public required string Heading { get; init; }
                public string? Summary { get; init; }
            }
            """;
        var second = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial record Article
            {
                public const string Prefix = "A";
                public static StartingContent<Article> StartingContent { get; } = StartingContent.For<Article>()
                    .Set(a => a.Summary, $"{Prefix} summary");
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), first, second);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("""{"summary":"A summary"}""", Manifest(run).FindType("article")!.Manifest.StartingContent!.ToJsonString());
    }

    [Fact]
    public void A_model_without_implicit_usings_compiles_with_starting_content()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            namespace Sample.Model;
            public sealed partial class SampleModel : Aronia.IContentModel;
            [Aronia.Site("main", "en")] public sealed partial class MainSite : Aronia.ISite;
            [Aronia.Entry("article")]
            public sealed partial record Article : Aronia.IEntry
            {
                public static Aronia.StartingContent<Article> StartingContent { get; } = Aronia.StartingContent.For<Article>()
                    .Set(a => a.Summary, "Without usings");
                [Aronia.Title, Aronia.MaxLength(40)] public required string Heading { get; init; }
                public string? Summary { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal("""{"summary":"Without usings"}""", Manifest(run).FindType("article")!.Manifest.StartingContent!.ToJsonString());
    }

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
