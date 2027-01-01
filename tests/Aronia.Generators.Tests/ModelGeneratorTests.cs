using Aronia.Operations.Schema;
using Aronia.Schema;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

public sealed class ModelGeneratorTests
{
    private const string Model = """
        using System;
        using Aronia;

        namespace Sample.Model;

        public sealed partial class SampleModel : IContentModel;

        [Site("main", "en")]
        public sealed partial class MainSite : ISite;

        [Site("docs", "en", "nb-NO")]
        public sealed partial class DocsSite : ISite;

        [Page("article")]
        public sealed partial record Article : IPage<Article>
        {
            public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>().Parent().Slug();

            [Title, MaxLength(120), MinLength(2)]
            public required string Heading { get; init; }

            public string? Summary { get; init; }

            public string Tagline { get; init; } = "Read on";

            public RichText Body { get; init; } = RichText.Empty;

            [Range(0, 600)]
            public int ReadingMinutes { get; init; }

            public long Views { get; init; } = 10;

            public double Score { get; init; } = 2.5;

            public double? Rating { get; init; }

            public bool Featured { get; init; }

            public required DateOnly PublishedOn { get; init; }

            public TimeOnly? OpensAt { get; init; }

            public DateTimeOffset? EventStart { get; init; }

            public int WordCount => 0;
        }

        [Entry("author")]
        public sealed partial record Author : IEntry
        {
            [Title]
            public required string Name { get; init; }

            public string Bio { get; init; } = string.Empty;
        }
        """;

    [Fact]
    public void Emits_the_manifest_registry_serializers_and_sites()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Model);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal(["DocsSite.Site.g.cs", "MainSite.Site.g.cs", "SampleModel.Model.g.cs", "aronia.graphql.g.cs", "aronia.schema.g.cs"], run.HintNames);
        Snapshot.Match("Model.aronia.schema", run.Source("aronia.schema.g.cs"));
        Snapshot.Match("Model.aronia.graphql", run.Source("aronia.graphql.g.cs"));
        Snapshot.Match("Model.SampleModel", run.Source("SampleModel.Model.g.cs"));
        Snapshot.Match("Model.MainSite", run.Source("MainSite.Site.g.cs"));
        Snapshot.Match("Model.DocsSite", run.Source("DocsSite.Site.g.cs"));
    }

    private const string BreadthModel = """
        using System;
        using Aronia;
        using Aronia.Assets;

        namespace Sample.Model;

        public sealed partial class SampleModel : IContentModel;

        [Site("main", "en", "nb", "nb-NO", UrlStrategy = UrlStrategy.LocalePrefixExceptDefault)]
        [Fallback("nb-NO", "nb", "en")]
        public sealed partial class MainSite : ISite;

        public interface ISection : IComponent;

        [Page("article"), Localized]
        public sealed partial record Article : IPage<Article>
        {
            [Title, MaxLength(120)]
            public required string Heading { get; init; }

            public RichText Body { get; init; } = RichText.Empty;

            public Asset<Image>? Hero { get; init; }

            [Invariant] public required DateOnly PublishedOn { get; init; }

            [Invariant] public Ref<Author>? Author { get; init; }

            [Invariant, MaxItems(5)] public Refs<Tag> Tags { get; init; } = [];

            [Invariant] public Refs<IPage> Related { get; init; } = [];

            public Components<ISection> Sections { get; init; } = [];

            [AllowComponents<Quote, Hero>]
            public Components<IComponent> Sidebar { get; init; } = [];

            public Component<Hero>? Lead { get; init; }

            public SeoMeta Seo { get; init; } = new();

            public Link? CallToAction { get; init; }
        }

        [Entry("author")]
        public sealed partial record Author : IEntry
        {
            [Title, Unique] public required string Name { get; init; }
            [Localized] public string? Bio { get; init; }
            public Asset<IImage>? Portrait { get; init; }
        }

        [Entry("tag")]
        public sealed partial record Tag : IEntry
        {
            [Title, Localized, Pattern("^[a-z]+$")] public required string Label { get; init; }
        }

        [Component("hero", Standalone = true)]
        public sealed partial record Hero : ISection
        {
            public required string Headline { get; init; }
            public Link? CallToAction { get; init; }
            public Asset<Image>? Background { get; init; }
        }

        [Component("faq")]
        public sealed partial record Faq : ISection
        {
            public Components<FaqItem> Items { get; init; } = [];
        }

        [Component("faqItem")]
        public sealed partial record FaqItem : IComponent
        {
            public required string Question { get; init; }
            public required RichText Answer { get; init; }
        }

        [Component("quote")]
        public sealed partial record Quote : IComponent
        {
            public required string Text { get; init; }
        }

        public sealed record SeoMeta
        {
            [MaxLength(60)] public string? Title { get; init; }
            public bool NoIndex { get; init; }
            public OpenGraph Social { get; init; } = new();
        }

        public sealed record OpenGraph
        {
            public string? Description { get; init; }
            public Asset<Image>? Image { get; init; }
        }
        """;

    [Fact]
    public void Emits_components_references_assets_objects_and_localization()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), BreadthModel);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Snapshot.Match("Breadth.aronia.schema", run.Source("aronia.schema.g.cs"));
        Snapshot.Match("Breadth.SampleModel", run.Source("SampleModel.Model.g.cs"));
    }

    [Fact]
    public void Generated_serializers_round_trip_every_new_kind()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), BreadthModel + """

            public static class Probe
            {
                public static string Run()
                {
                    var info = SampleModel.Model.Find<Article>()!;
                    var article = new Article
                    {
                        Heading = "Hello",
                        PublishedOn = new DateOnly(2027, 3, 1),
                        Author = new Ref<Author>(Guid.Parse("0195f3a2-0000-7000-8000-000000000001")),
                        Tags = [Guid.Parse("0195f3a2-0000-7000-8000-000000000002")],
                        Sections = [new(new Hero { Headline = "Hi" }, "k1"), new(new Faq { Items = [new(new FaqItem { Question = "Q", Answer = RichText.Empty })] }), Component<ISection>.Shared<Hero>(Guid.Parse("0195f3a2-0000-7000-8000-000000000003"), "k3")],
                        Seo = new SeoMeta { Title = "T" },
                        CallToAction = Link.Internal(Guid.Parse("0195f3a2-0000-7000-8000-000000000004"), "top"),
                    };
                    var json = info.ToFields(article);
                    var back = info.FromFields(json);
                    return (back == article ? "equal " : "different ") + json.ToJsonString();
                }
            }
            """);
        Assert.Empty(run.CompileErrors);
        using var stream = new MemoryStream();
        var emit = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        var result = (string)assembly.GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.StartsWith("equal ", result, StringComparison.Ordinal);
        Assert.Contains("\"sections\":[{\"key\":\"k1\",\"type\":\"hero\",\"fields\":", result, StringComparison.Ordinal);
        Assert.Contains("{\"key\":\"k3\",\"type\":\"hero\",\"ref\":\"0195f3a2-0000-7000-8000-000000000003\"}", result, StringComparison.Ordinal);
        Assert.Contains("\"callToAction\":{\"kind\":\"internal\",\"ref\":{\"id\":\"0195f3a2-0000-7000-8000-000000000004\"},\"anchor\":\"top\",\"query\":null}", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ARN0006", """public interface IEmpty : IComponent; [Entry("e")] public sealed partial record E : IEntry { public Components<IEmpty> Items { get; init; } = []; }""")]
    [InlineData("ARN0006", """[Component("c")] public sealed partial record C : IComponent; [Entry("e")] public sealed partial record E : IEntry { [AllowComponents<C, E2>] public Components<IComponent> Items { get; init; } = []; } public sealed record E2 : IComponent;""")]
    [InlineData("ARN0011", """[Component("c")] public sealed partial record C : IEntry;""")]
    [InlineData("ARN0011", """[Asset("a")] public sealed partial record A : IEntry;""")]
    [InlineData("ARN0012", """[Entry("e")] public sealed partial record E : IEntry { public Ref<E> Other { get; init; } = new(System.Guid.Empty); }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [MaxItems(3)] public string? Name { get; init; } }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [Unique] public RichText Body { get; init; } = RichText.Empty; }""")]
    [InlineData("ARN0020", """public interface INothing : IEntry; [Entry("e")] public sealed partial record E : IEntry { public Ref<INothing>? Other { get; init; } }""")]
    [InlineData("ARN0021", """[Component("c")] public sealed partial record C : IComponent { [Localized] public string? Text { get; init; } }""")]
    [InlineData("ARN0021", """[Entry("e")] public sealed partial record E : IEntry { [Localized, Invariant] public string? Text { get; init; } }""")]
    [InlineData("ARN0022", """public sealed record Node { public Node? Next { get; init; } } [Entry("e")] public sealed partial record E : IEntry { public Node? Root { get; init; } }""")]
    [InlineData("ARN0017", """[Site("s", "en", "nb"), Fallback("nb", "de")] public sealed partial class S : ISite;""")]
    // GraphQL names (M9-B1): a derived name another type takes, a root field two types would share.
    [InlineData("ARN0027", """[Entry("article")] public sealed partial record A : IEntry; [Entry("articleConnection")] public sealed partial record B : IEntry;""")]
    [InlineData("ARN0027", """[Entry("tree")] public sealed partial record T : IEntry { } [Singleton, Entry("search")] public sealed partial record S : IEntry;""")]
    // The names counts by a field's values take (#156): their root field, their enum, and the types every count returns.
    [InlineData("ARN0027", """[Entry("post")] public sealed partial record A : IEntry { [Filterable] public bool? Featured { get; init; } } [Entry("postCount")] public sealed partial record B : IEntry;""")]
    [InlineData("ARN0027", """[Entry("post")] public sealed partial record A : IEntry { [Filterable] public bool? Featured { get; init; } } [Component("postCountBy")] public sealed partial record B : IComponent;""")]
    [InlineData("ARN0027", """[Entry("post")] public sealed partial record A : IEntry { [Filterable] public bool? Featured { get; init; } } [Entry("countedValue")] public sealed partial record B : IEntry;""")]
    [InlineData("ARN0027", """[Entry("post")] public sealed partial record A : IEntry { [Filterable] public bool? Null { get; init; } }""")]
    public void Reports_errors_for_the_new_kinds(string id, string declaration) => Reports_model_errors(id, declaration);

    [Fact]
    public void An_enum_member_can_name_its_key()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public enum Language { [EnumKey("csharp")] CSharp, TypeScript }
            [Entry("sample")] public sealed partial record Sample : IEntry { public Language Language { get; init; } = Language.CSharp; }
            public static class Probe
            {
                public static string Run() =>
                    SampleModel.Model.Find<Sample>()!.ToFields(new Sample()).ToJsonString() + " " +
                    ((Sample)SampleModel.Model.Find<Sample>()!.FromFields((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse("{\"language\":\"typeScript\"}")!)).Language;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("\"values\": [\"csharp\", \"typeScript\"]", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
        using var stream = new MemoryStream();
        Assert.True(run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken).Success);
        var result = (string)System.Reflection.Assembly.Load(stream.ToArray()).GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.Equal("{\"language\":\"csharp\"} TypeScript", result);
    }

    [Fact]
    public void A_type_can_name_the_plural_its_GraphQL_listing_takes()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("person", Plural = "people")] public sealed partial record Person : IEntry { public string? Name { get; init; } }
            [Entry("tag")] public sealed partial record Tag : IEntry { public string? Label { get; init; } }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Contains("\"plural\": \"people\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
        var sdl = run.Source("aronia.graphql.g.cs");
        Assert.Contains("  people(site: String", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("persons(", sdl, StringComparison.Ordinal);
        Assert.Contains("  tags(site: String", sdl, StringComparison.Ordinal);

        var bad = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("person", Plural = "the people")] public sealed partial record Person : IEntry;
            """);
        Assert.Contains(bad.GeneratorDiagnostics, d => d.Id == "ARN0008");
    }

    [Fact]
    public void A_type_with_fields_to_count_by_gets_a_counts_field_and_an_enum_of_exactly_those()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            using System.Collections.Generic;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public enum Level { Easy, Hard }
            [Entry("person", Plural = "people")] public sealed partial record Person : IEntry
            {
                [Filterable] public Ref<Tag>? Home { get; init; }
                [Filterable] public Refs<Tag> Tags { get; init; } = [];
                [Filterable] public IReadOnlyList<int> Scores { get; init; } = [];
                [Filterable] public Level? Level { get; init; }
                [Filterable] public bool? Active { get; init; }
                [Filterable] public string? Name { get; init; }
                [Filterable] public int? Age { get; init; }
                [Filterable] public System.DateOnly? Born { get; init; }
                public bool? Hidden { get; init; }
            }
            [Entry("tag")] public sealed partial record Tag : IEntry { [Filterable] public string? Label { get; init; } }
            [Singleton, Entry("settings")] public sealed partial record Settings : IEntry { [Filterable] public bool? Open { get; init; } }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var sdl = run.Source("aronia.graphql.g.cs").ReplaceLineEndings("\n");
        Assert.Contains("enum PersonCountBy {\n  home\n  tags\n  scores\n  level\n  active\n}\n", sdl, StringComparison.Ordinal);
        // Named after the type, as the rest of its names are, not after its plural.
        Assert.Contains("  personCounts(site: String, locale: String, by: PersonCountBy!, where: PersonWhere, first: Int): ValueCounts\n", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("tagCounts", sdl, StringComparison.Ordinal);
        Assert.DoesNotContain("settingsCounts", sdl, StringComparison.Ordinal);

        // A model with nothing to count by has none of it, and may use the names.
        var none = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("valueCount")] public sealed partial record Count : IEntry { [Filterable] public string? Label { get; init; } }
            """);
        Assert.Empty(none.GeneratorDiagnostics);
        Assert.DoesNotContain("CountedValue", none.Source("aronia.graphql.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_that_has_a_name_counts_return_is_where_the_collision_is_reported()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("article")] public sealed partial record Article : IEntry { [Filterable] public bool? Featured { get; init; } }
            [Entry("countedEntry")] public sealed partial record Counted : IEntry;
            """);
        var error = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0027", error.Id);
        Assert.Contains("'CountedEntry' would name both the content type 'countedEntry'", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal(5, error.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void A_GraphQL_name_collision_names_the_name_and_is_reported_on_the_type_that_took_it()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("article")] public sealed partial record Article : IEntry;
            [Entry("articleConnection")] public sealed partial record ArticleConnectionType : IEntry;
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0027");
        Assert.Contains("'ArticleConnection'", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.DoesNotContain("'GraphQL'", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        // On the declaration of 'article' (the connection is derived from it, and claimed after the content type 'articleConnection').
        var line = error.Location.GetLineSpan().StartLinePosition.Line;
        Assert.True(line is 4 or 5, $"ARN0027 at line {line}");
    }

    [Fact]
    public void Records_interfaces_in_the_manifest_and_names_them_in_the_GraphQL_schema()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public interface IPromotable : IEntry;
            public interface IBlock : IComponent;
            [Entry("article")] public sealed partial record Article : IEntry, IPromotable { [Title] public required string Heading { get; init; } public string? Teaser { get; init; } public int Rank { get; init; } }
            [Entry("event")] public sealed partial record Event : IEntry, IPromotable { [Title] public required string Heading { get; init; } public string? Teaser { get; init; } public string? Rank { get; init; } }
            [Component("quote")] public sealed partial record Quote : IComponent, IBlock { public string? Text { get; init; } }
            [Component("callout")] public sealed partial record Callout : IComponent, IBlock { public string? Text { get; init; } }
            [Entry("home")] public sealed partial record Home : IEntry
            {
                public Ref<IPromotable>? Featured { get; init; }
                public Refs<IPromotable> More { get; init; } = [];
                public Components<IBlock> Blocks { get; init; } = [];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"interface\": \"IPromotable\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"interface\": \"IBlock\"", manifest, StringComparison.Ordinal);
        // The shared fields: the same key and shape in every type (rank is a number in one and text in the other).
        Assert.Contains("\"name\": \"IPromotable\",\n      \"kind\": \"entry\",\n      \"types\": [\"article\", \"event\"],\n      \"fields\": [\"heading\", \"teaser\"]", manifest, StringComparison.Ordinal);
        var sdl = run.Source("aronia.graphql.g.cs");
        Assert.Contains("interface Promotable implements Entry {", sdl, StringComparison.Ordinal);
        Assert.Contains("type Article implements Entry & Promotable {", sdl, StringComparison.Ordinal);
        Assert.Contains("union Block = Callout | Quote", sdl, StringComparison.Ordinal);
        Assert.Contains("  featured: Promotable\n  more: [Promotable!]!\n  blocks: [Block!]!", sdl, StringComparison.Ordinal);
        Assert.Contains("  heading: String\n  teaser: String\n}", sdl, StringComparison.Ordinal);
    }

    [Fact]
    public void The_manifest_is_deterministic_and_independent_of_declaration_order()
    {
        const string models = """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """;
        const string author = """
            using Aronia;
            namespace Sample.Model;
            [Entry("author")] public sealed partial record Author : IEntry { [Title] public required string Name { get; init; } }
            """;
        const string tag = """
            using Aronia;
            namespace Sample.Model;
            [Entry("tag")] public sealed partial record Tag : IEntry { public required string Label { get; init; } }
            """;

        var a = GeneratorHarness.RunGenerator(new ModelGenerator(), models, author, tag).Source("aronia.schema.g.cs");
        var b = GeneratorHarness.RunGenerator(new ModelGenerator(), tag, models, author).Source("aronia.schema.g.cs");
        var changed = GeneratorHarness.RunGenerator(new ModelGenerator(), models, author.Replace("Name", "FullName", StringComparison.Ordinal), tag).Source("aronia.schema.g.cs");

        Assert.Equal(a, b);
        Assert.NotEqual(a, changed);
    }

    [Theory]
    [InlineData("ARN0001", """[Page("p")] public sealed partial record P : IPage<P> { public required System.DateTime When { get; init; } }""")]
    [InlineData("ARN0002", """[Entry("same")] public sealed partial record A : IEntry; [Entry("same")] public sealed partial record B : IEntry;""")]
    [InlineData("ARN0008", """[Entry("Bad-Key")] public sealed partial record A : IEntry;""")]
    [InlineData("ARN0009", """[Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Slug().Parent(); }""")]
    [InlineData("ARN0009", """[Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Literal("x"); }""")]
    [InlineData("ARN0009", """[Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Parent().Literal("x").Slug(); }""")]
    [InlineData("ARN0009", """[Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Segment(p => p.When, "yyyy").Slug(); public System.DateOnly? When { get; init; } }""")]
    [InlineData("ARN0009", """[Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Segment(p => p.When).Slug(); public required System.DateOnly When { get; init; } }""")]
    [InlineData("ARN0009", """[Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Literal("Bad Segment").Slug(); }""")]
    [InlineData("ARN0009", """[Entry("s"), Singleton] public sealed partial record S : IEntry { public Ref<C>? Home { get; init; } } [Entry("c")] public sealed partial record C : IEntry { public required Slug Slug { get; init; } } [Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().MountedAt<S>(s => s.Home).Segment(p => p.Cat, c => c.Slug).Slug(); public required Ref<C> Cat { get; init; } }""")]
    [InlineData("ARN0009", """[Entry("s")] public sealed partial record S : IEntry { public Ref<T>? Home { get; init; } } [Page("t")] public sealed partial record T : IPage<T>; [Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().MountedAt<S>(s => s.Home).Slug(); }""")]
    [InlineData("ARN0009", """[Entry("s"), Singleton] public sealed partial record S : IEntry { public Ref<Q>? Home { get; init; } } [Page("q")] public sealed partial record Q : IPage<Q> { public static RoutePattern<Q> Route { get; } = RoutePattern.For<Q>().Literal("q").Slug(); } [Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().MountedAt<S>(s => s.Home).Slug(); }""")]
    [InlineData("ARN0009", """[Entry("c")] public sealed partial record C : IEntry { public string? Slug { get; init; } } [Page("p")] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Segment(p => p.Cat, c => c.Slug).Slug(); public required Ref<C> Cat { get; init; } }""")]
    [InlineData("ARN0010", """[Page("p"), LeafPage] public sealed partial record P : IPage<P> { public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Literal("p").Slug(); }""")]
    [InlineData("ARN0028", """[Component("c")] public sealed partial record C : IComponent { [PersonalData] public string? Email { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData] public required int Age { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData, Pattern("^[^@]+@[^@]+$")] public required string Email { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData, MinLength(20)] public required string Name { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "nobody"), Pattern("^[^@]+@[^@]+$")] public required string Email { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "user@example.invalid"), Unique] public required string Email { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "user-{hash}@example.invalid"), MaxLength(10)] public string? Email { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "Not A Slug")] public required Slug Handle { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "v1.2")] public required Slug Handle { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "0")] public int? Age { get; init; } }""")]
    // A $ is the end of the text here too, as publishing has it: not before a final newline.
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "nobody\n"), Pattern("^[a-z]+$")] public required string Handle { get; init; } }""")]
    // {hash} is any 8 hex characters: a pattern only mixed hex meets, or only letters, or only digits, is refused (M10-C1).
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "u-{hash}"), Pattern("^u-[0-9]*[a-f][0-9a-f]*$")] public required string Handle { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "u-{hash}"), Pattern("^u-[a-f]*[0-9][0-9a-f]*$")] public required string Handle { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "u-{hash}"), Pattern("^u-[0-9]{8}$")] public required string Handle { get; init; } }""")]
    // Lengths in text elements, as publishing counts them: "e" with a combining accent is one.
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "{hash}e\u0301"), MinLength(10)] public required string Name { get; init; } }""")]
    // An empty placeholder is no value for a required field.
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "")] public required string Name { get; init; } }""")]
    [InlineData("ARN0026", """[Component("c"), Singleton] public sealed partial record C : IComponent;""")]
    [InlineData("ARN0026", """[Entry("m"), Singleton(Key = "name")] public sealed partial record M : IEntry { [Localized] public required string Name { get; init; } }""")]
    [InlineData("ARN0011", """[Page("p")] public sealed partial record P : IEntry;""")]
    [InlineData("ARN0011", """[Entry("e")] public sealed partial record E : IPage<E>;""")]
    [InlineData("ARN0012", """[Entry("e")] public sealed partial record E : IEntry { public System.DateOnly On { get; init; } }""")]
    [InlineData("ARN0012", """[Entry("e")] public sealed partial record E : IEntry { public string Name { get; init; } = System.Guid.NewGuid().ToString(); }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [MaxLength(3)] public int N { get; init; } }""")]
    [InlineData("ARN0007", """[Entry("e")] public sealed partial record E : IEntry { [Filterable] public RichText Body { get; init; } = RichText.Empty; }""")]
    [InlineData("ARN0007", """[Entry("e")] public sealed partial record E : IEntry { [Sortable] public Refs<E> Related { get; init; } = []; }""")]
    [InlineData("ARN0007", """[Entry("e")] public sealed partial record E : IEntry { [Searchable(SearchWeight.A)] public int Count { get; init; } }""")]
    [InlineData("ARN0007", """[Entry("e")] public sealed partial record E : IEntry { public Components<C> Sections { get; init; } = []; } [Component("c")] public sealed partial record C : IComponent { [Searchable(SearchWeight.A)] public int Count { get; init; } }""")]
    [InlineData("ARN0007", """[Entry("e")] public sealed partial record E : IEntry { public O? Meta { get; init; } } public sealed record O { [Searchable] public bool Flag { get; init; } }""")]
    [InlineData("ARN0029", """[Entry("e")] public sealed partial record E : IEntry { [Computed, PersonalData(Placeholder = "x")] public string? N => null; }""")]
    [InlineData("ARN0014", """[Entry("e")] public sealed partial record E : IEntry { [Title] public int N { get; init; } }""")]
    [InlineData("ARN0014", """[Entry("e")] public sealed partial record E : IEntry { public required string Name { get; init; } [Title, Computed] public string Label => Name.ToUpperInvariant(); }""")]
    [InlineData("ARN0014", """[Entry("e")] public sealed partial record E : IEntry { public required string Name { get; init; } [Title] public string Label => Name; }""")]
    [InlineData("ARN0015", """[Page("p")] public sealed partial record P : IPage<P> { public string? Slug { get; init; } }""")]
    // ARN0015: every entry has its id, which queries filter on.
    [InlineData("ARN0015", """[Entry("e")] public sealed partial record E : IEntry { public string? Id { get; init; } }""")]
    [InlineData("ARN0016", """[Entry("e")] public sealed partial record E(string Name) : IEntry;""")]
    [InlineData("ARN0017", """[Site("main", "english")] public sealed partial class S : ISite;""")]
    [InlineData("ARN0017", """[Site("main")] public sealed partial class S : ISite;""")]
    [InlineData("ARN0017", """[Site("main", "en", "nb", UrlStrategy = UrlStrategy.SingleLocale)] public sealed partial class S : ISite;""")]
    [InlineData("ARN0019", """public sealed partial class Other : IContentModel;""")]
    public void Reports_model_errors(string id, string declaration)
    {
        var source = $$"""
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            {{declaration}}
            """;
        var run = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), source);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == id);
    }

    [Fact]
    public void Arn0007_says_filterable_inside_a_component_has_no_index()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("e")] public sealed partial record E : IEntry { public Components<C> Sections { get; init; } = []; }
            [Component("c")] public sealed partial record C : IComponent { [Filterable] public string? Text { get; init; } }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0007");
        Assert.EndsWith("has no index", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Searchable_fields_inside_components_and_plain_objects_are_accepted()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("page")] public sealed partial record Page : IEntry
            {
                [Title] public required string Heading { get; init; }
                public Components<Section> Sections { get; init; } = [];
                public Meta? Meta { get; init; }
            }
            [Component("section")] public sealed partial record Section : IComponent
            {
                [Searchable(SearchWeight.C)] public string? Text { get; init; }
                [Searchable(SearchWeight.B)] public required RichText Body { get; init; }
                public Components<Item> Items { get; init; } = [];
            }
            [Component("item")] public sealed partial record Item : IComponent
            {
                [Searchable] public required Slug Slug { get; init; }
            }
            public sealed record Meta
            {
                [Searchable(SearchWeight.A)] public string? Label { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0007");
        Assert.Empty(run.CompileErrors);
        var manifest = Manifest(run);
        Assert.Equal("C", manifest.FindType("section")!.FindField("text")!.Manifest.Searchable);
        Assert.Equal("B", manifest.FindType("section")!.FindField("body")!.Manifest.Searchable);
        Assert.Equal("B", manifest.FindType("item")!.FindField("slug")!.Manifest.Searchable);
        Assert.Equal("A", manifest.Objects.Single(o => o.Name == "Meta").FindField("label")!.Manifest.Searchable);
    }

    [Fact]
    public void Searchable_references_are_accepted_with_their_weight()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("author")] public sealed partial record Author : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            [Entry("tag")] public sealed partial record Tag : IEntry
            {
                [Title] public required string Label { get; init; }
            }
            [Entry("page")] public sealed partial record Page : IEntry
            {
                [Title] public required string Heading { get; init; }
                [Searchable(SearchWeight.C)] public Ref<Author>? Author { get; init; }
                [Searchable(SearchWeight.D)] public Refs<Tag> Tags { get; init; } = [];
                public Components<Section> Sections { get; init; } = [];
                public Meta? Meta { get; init; }
            }
            [Component("section")] public sealed partial record Section : IComponent
            {
                [Searchable(SearchWeight.B)] public Ref<Author>? Writer { get; init; }
            }
            public sealed record Meta
            {
                [Searchable] public Ref<Author>? Editor { get; init; }
            }
            """);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0007");
        Assert.Empty(run.CompileErrors);
        var manifest = Manifest(run);
        Assert.Equal("C", manifest.FindType("page")!.FindField("author")!.Manifest.Searchable);
        Assert.Equal("D", manifest.FindType("page")!.FindField("tags")!.Manifest.Searchable);
        Assert.Equal("B", manifest.FindType("section")!.FindField("writer")!.Manifest.Searchable);
        Assert.Equal("B", manifest.Objects.Single(o => o.Name == "Meta").FindField("editor")!.Manifest.Searchable);
    }

    [Theory]
    [InlineData("public Asset<Photo>? Target { get; init; }")]
    [InlineData("public Ref<IAsset>? Target { get; init; }")]
    [InlineData("public Ref<Photo>? Target { get; init; }")]
    [InlineData("public Ref<IImage>? Target { get; init; }")]
    [InlineData("public Refs<Photo> Target { get; init; } = [];")]
    [InlineData("public Refs<IImage> Target { get; init; } = [];")]
    [InlineData("public Refs<IAsset> Target { get; init; } = [];")]
    public void An_asset_title_cannot_be_searched_as_a_reference(string field)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), $$"""
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Asset("photo")] public sealed partial record Photo : IImage
            {
                [Invariant] public AssetBlob? Blob { get; init; }
            }
            [Entry("page")] public sealed partial record Page : IEntry
            {
                [Searchable] {{field}}
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0007");
        Assert.Contains("an asset's title is often its file name", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void Warns_when_types_have_no_content_model()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [Entry("e")] public sealed partial record E : IEntry;
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0018", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    private const string NeedsFields = """
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Entry("settings"), Singleton] public sealed partial record Settings : IEntry { [Title] public string? Name { get; init; } public Ref<Folder>? News { get; init; } }
        [Entry("panel"), Singleton(Key = "key")] public sealed partial record Panel : IEntry { public required string Key { get; init; } }
        [Entry("category")] public sealed partial record Category : IEntry { [Title] public required string Name { get; init; } public required Slug Slug { get; init; } }
        [Page("folder")] public sealed partial record Folder : IPage<Folder> { [Title] public string? Heading { get; init; } }
        [Page("story")] public sealed partial record Story : IPage<Story>
        {
            public static RoutePattern<Story> Route { get; } = RoutePattern.For<Story>().MountedAt<Settings>(s => s.News).Segment(s => s.On, "yyyy").Segment(s => s.On, "MM").Slug();
            [Title] public required string Heading { get; init; }
            public required System.DateOnly On { get; init; }
        }
        [Page("product")] public sealed partial record Product : IPage<Product>
        {
            public static RoutePattern<Product> Route { get; } = RoutePattern.For<Product>().Segment(p => p.Category, c => c.Slug).Slug();
            [Title] public required string Name { get; init; }
            public required Ref<Category> Category { get; init; }
        }
        """;

    /// <summary>The generated manifest, as the schema plan reads it.</summary>
    private static ContentSchema Manifest(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        return ContentSchema.Parse(source[source.IndexOf('{', source.IndexOf("\"\"\"", StringComparison.Ordinal))..(source.LastIndexOf('}', source.LastIndexOf("\"\"\"", StringComparison.Ordinal)) + 1)]);
    }

    /// <summary>The steps that say what something retired holds back (RetiredNeeds, the twin of ARN0040).</summary>
    private static List<SchemaStep> RetiredSteps(ContentSchema? applied, ContentSchema model) =>
        [.. SchemaPlanner.Plan(applied, model).Steps.Where(s => s.Description.Contains("is retired, so nobody can", StringComparison.Ordinal))];

    [Theory]
    [InlineData("public required System.DateOnly On", "story", "on", "'On' is [Retired], so nobody can set it, but the route pattern of 'Story' uses it: a page without a value")]
    [InlineData("public required Ref<Category> Category", "product", "category", "'Category' is [Retired], so nobody can set it, but the route pattern of 'Product' uses it: a page without a value")]
    [InlineData("public required Slug Slug", "category", "slug", "'Slug' is [Retired], so nobody can set it, but the route pattern of 'Product' takes a segment from it: a page that refers to a 'Category' without a value")]
    [InlineData("public Ref<Folder>? News", "settings", "news", "'News' is [Retired], so nobody can set it, but the route pattern of 'Story' mounts its pages under the page it points to: in a site where it is empty")]
    [InlineData("public required string Key", "panel", "key", "'Key' is [Retired], so nobody can set it, but it is the Key of the singleton 'Panel': no new one can be created")]
    [InlineData("""[Entry("settings"), Singleton]""", "settings", null, "'Settings' is [Retired], so nobody can create one, but the route pattern of 'Story' mounts its pages under the page its 'news' points to: in a site without one")]
    [InlineData("""[Page("folder")]""", "folder", null, "'Folder' is [Retired], so nobody can create one, but the route pattern of 'Story' mounts its pages under the page 'Settings' points to in 'news'")]
    [InlineData("""[Entry("category")]""", "category", null, "'Category' is [Retired], so nobody can create one, but the route pattern of 'Product' takes a segment from the entry its 'category' points to")]
    public void Warns_of_what_is_retired_that_new_content_needs_and_so_does_the_plan(string member, string type, string? field, string message)
    {
        var source = NeedsFields.Replace(member, "[Retired] " + member, StringComparison.Ordinal);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        // A warning: entries that have a value publish as before, so the manifest is written.
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id != "ARN0037");
        Assert.Equal(("ARN0040", DiagnosticSeverity.Warning), (diagnostic.Id, diagnostic.Severity));
        Assert.StartsWith(message, diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Equal(source[..source.IndexOf("[Retired]", StringComparison.Ordinal)].Count(c => c == '\n'), diagnostic.Location.GetLineSpan().StartLinePosition.Line);

        // The rule's twin in the core names the same field or type: in the step that retires it, and in a first plan.
        var model = Manifest(run);
        var step = Assert.Single(RetiredSteps(Manifest(GeneratorHarness.RunGenerator(new ModelGenerator(), NeedsFields)), model));
        Assert.Equal((SchemaStepKind.Retire, type, field), (step.Kind, step.Type, step.Field));
        var named = field is null ? $". '{type}' is retired, so nobody can create one: " : $". '{type}.{field}' is retired, so nobody can set it: ";
        Assert.Contains(named, step.Description, StringComparison.Ordinal);
        Assert.Contains(named, Assert.Single(RetiredSteps(null, model)).Description, StringComparison.Ordinal);
    }

    [Theory]
    // No field retired, one that nothing needs (an entry without a title still publishes), or a whole type.
    [InlineData("", "")]
    [InlineData("[Title] public required string Heading", "[Retired, Title] public required string Heading")]
    [InlineData("""[Page("product")]""", """[Page("product"), Retired]""")]
    // A keyed singleton as a whole, and one of the types a segment's reference can point to.
    [InlineData("""[Entry("panel"), Singleton(Key = "key")]""", """[Entry("panel"), Singleton(Key = "key"), Retired]""")]
    [InlineData("""[Entry("category")] public sealed partial record Category : IEntry {""", """
        public interface ISection : IEntry { Slug Slug { get; } }
        [Entry("brand"), Retired] public sealed partial record Brand : ISection { [Title] public required string Name { get; init; } public required Slug Slug { get; init; } }
        [Entry("category")] public sealed partial record Category : ISection {
        """)]
    public void Says_nothing_of_what_is_retired_that_new_content_can_do_without_and_nor_does_the_plan(string from, string to)
    {
        var source = from.Length == 0 ? NeedsFields : NeedsFields.Replace(from, to, StringComparison.Ordinal);
        if (from.StartsWith("""[Page("product")]""", StringComparison.Ordinal))
        {
            source = source.Replace("public required Ref<Category>", "[Retired] public required Ref<Category>", StringComparison.Ordinal)
                .Replace("public required Slug Slug", "[Retired] public required Slug Slug", StringComparison.Ordinal);
        }
        if (to.Contains("ISection", StringComparison.Ordinal))
        {
            source = source.Replace("Ref<Category> Category", "Ref<ISection> Category", StringComparison.Ordinal);
        }
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id != "ARN0037");

        var model = Manifest(run);
        Assert.Equal(from.Length > 0, model.Types.Any(t => t.Retired || t.Fields.Any(f => f.Retired)));
        Assert.Empty(RetiredSteps(Manifest(GeneratorHarness.RunGenerator(new ModelGenerator(), NeedsFields)), model));
        Assert.Empty(RetiredSteps(null, model));
    }

    [Fact]
    public void Tells_which_field_names_entries_of_a_type_without_a_title()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("question")] public sealed partial record Question : IEntry
            {
                [Visibility(Visibility.Nobody)] public string? Note { get; init; }
                public required string Text { get; init; }
                public string? Hint { get; init; }
            }
            """);
        var info = Assert.Single(run.AllDiagnostics, d => d.Id == "ARN0037");
        Assert.Equal(DiagnosticSeverity.Info, info.Severity);
        Assert.Contains("the first of 'Text', 'Hint' with a value", info.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Empty(run.CompileErrors);

        var shared = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Component("promo", Standalone = true)] public sealed partial record Promo : IComponent { public bool Wide { get; init; } }
            """);
        Assert.Contains("no text field every reader gets", Assert.Single(shared.AllDiagnostics, d => d.Id == "ARN0037").GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    // Named by [Title]; a singleton is named by its type; an inline-only component isn't picked or listed; an asset goes by its file.
    [InlineData("""[Entry("e")] public sealed partial record E : IEntry { [Title] public required string Name { get; init; } }""")]
    [InlineData("""[Entry("e"), Singleton] public sealed partial record E : IEntry { public string? Tagline { get; init; } }""")]
    [InlineData("""[Component("c")] public sealed partial record C : IComponent { public string? Text { get; init; } }""")]
    public void Says_nothing_about_titles_where_none_is_needed(string declaration)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), $$"""
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            {{declaration}}
            """);
        Assert.DoesNotContain(run.AllDiagnostics, d => d.Id == "ARN0037");
    }

    [Fact]
    public void A_model_with_errors_still_compiles_its_model_class()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            public sealed partial class SampleModel : IContentModel;
            [Entry("Bad")] public sealed partial record E : IEntry;
            """);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0008");
        Assert.DoesNotContain(run.CompileErrors, d => d.Id == "CS0535");
    }
}

/// <summary>The rest of the content model's kinds and rules (M2-C): diagnostics for every branch, and serializer round trips.</summary>
public sealed class CompleteModelGeneratorTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Text.Json;
        using Aronia;
        using Aronia.Assets;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        [Site("docs", "en", "nb")] public sealed partial class DocsSite : ISite;
        """;

    private static GeneratorHarness.Run Run(string declarations) => GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), Header + "\n" + declarations);

    [Theory]
    // ARN0001: lists hold primitives, never null items.
    [InlineData("ARN0001", """[Entry("e")] public sealed partial record E : IEntry { public IReadOnlyList<Ref<E>> Others { get; init; } = []; }""")]
    [InlineData("ARN0001", """[Entry("e")] public sealed partial record E : IEntry { public IReadOnlyList<int?> Numbers { get; init; } = []; }""")]
    [InlineData("ARN0001", """[Entry("e")] public sealed partial record E : IEntry { public IReadOnlyList<string>? Names { get; init; } }""")]
    // ARN0005: tree rules name tree pages, and only pages have them.
    [InlineData("ARN0005", """[Entry("e")] public sealed partial record E : IEntry; [Page("p"), ChildTypes<P>] public sealed partial record P : IPage<P>; [Page("q"), ParentTypes<P>] public sealed partial record Q : IPage<Q>; [Entry("x"), LeafPage] public sealed partial record X : IEntry;""")]
    [InlineData("ARN0005", """public interface INoPages : IPage; [Page("p"), ChildTypes<INoPages>] public sealed partial record P : IPage<P>;""")]
    // ARN0010: a leaf page takes no children.
    [InlineData("ARN0010", """[Page("p"), LeafPage, ChildTypes<P>] public sealed partial record P : IPage<P>;""")]
    // ARN0011: the attribute and the interfaces must agree.
    [InlineData("ARN0011", """[Component("c")] public sealed partial record C;""")]
    [InlineData("ARN0011", """[Entry("e")] public sealed partial record E : IImage;""")]
    [InlineData("ARN0011", """[Asset("a")] public sealed partial record A : IImage, IVideo;""")]
    [InlineData("ARN0011", """[Page("p")] public sealed partial record P : IPage<P>, ITerm<P>;""")]
    // ARN0013: constraints apply to some kinds only.
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [Range(0, 1)] public string? Name { get; init; } }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [MinLength(1)] public int N { get; init; } }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [Pattern("[")] public string? Name { get; init; } }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [Pattern("^a$")] public int N { get; init; } }""")]
    [InlineData("ARN0013", """[Entry("e")] public sealed partial record E : IEntry { [MaxLength(3)] public IReadOnlyList<int> Numbers { get; init; } = []; }""")]
    [InlineData("ARN0013", """[Component("c")] public sealed partial record C : IComponent { [Unique] public string? Code { get; init; } }""")]
    [InlineData("ARN0013", """public sealed record O { [Unique] public string? Code { get; init; } } [Entry("e")] public sealed partial record E : IEntry { public O Inner { get; init; } = new(); }""")]
    // ARN0020: a reference points to an entry type.
    [InlineData("ARN0020", """[Component("c")] public sealed partial record C : IComponent; [Entry("e")] public sealed partial record E : IEntry { public Ref<C>? Other { get; init; } }""")]
    // ARN0021: only entry types and standalone component types are localized.
    [InlineData("ARN0021", """[Component("c"), Localized] public sealed partial record C : IComponent;""")]
    [InlineData("ARN0021", """public sealed record O { [Localized] public string? Text { get; init; } } [Entry("e")] public sealed partial record E : IEntry { public O Inner { get; init; } = new(); }""")]
    // ARN0022: plain objects must be constructible and uniquely named.
    [InlineData("ARN0022", """public sealed record O(string Text); [Entry("e")] public sealed partial record E : IEntry { public O? Inner { get; init; } }""")]
    [InlineData("ARN0022", """[Entry("e")] public sealed partial record E : IEntry { public Sample.Model.A.Meta? First { get; init; } public Sample.Model.B.Meta? Second { get; init; } } namespace A { public sealed record Meta { public string? X { get; init; } } } namespace B { public sealed record Meta { public string? Y { get; init; } } }""")]
    // ARN0024: enums need one value per member, can't be flags, and are named uniquely.
    [InlineData("ARN0024", """[Flags] public enum Options { None = 0, A = 1 } [Entry("e")] public sealed partial record E : IEntry { public Options O { get; init; } }""")]
    [InlineData("ARN0024", """public enum Twice { A = 1, B = 1 } [Entry("e")] public sealed partial record E : IEntry { public Twice? T { get; init; } }""")]
    [InlineData("ARN0024", """[Entry("e")] public sealed partial record E : IEntry { public Sample.Model.A.Kind? First { get; init; } public Sample.Model.B.Kind? Second { get; init; } } namespace A { public enum Kind { X } } namespace B { public enum Kind { Y } }""")]
    // ARN0025: computed properties are get-only primitives on entry types.
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed] public int N { get; init; } }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed] public Ref<E>? Self => null; }""")]
    [InlineData("ARN0025", """[Component("c")] public sealed partial record C : IComponent { [Computed] public int N => 1; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Searchable] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Filterable] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Sortable] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Retired] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, RenamedFrom("old")] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, MaxLength(10)] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, MinLength(2)] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Pattern("[a-z]+")] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Unique] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Localized] public string? N => null; }""")]
    [InlineData("ARN0025", """[Entry("e")] public sealed partial record E : IEntry { [Computed, Invariant] public string? N => null; }""")]
    // ARN0012: a geo point or JSON value has no recordable default.
    [InlineData("ARN0012", """[Entry("e")] public sealed partial record E : IEntry { public GeoPoint Where { get; init; } }""")]
    // ARN0015: a term type has a built-in parent.
    [InlineData("ARN0015", """[Entry("t")] public sealed partial record T : ITerm<T> { public Ref<T>? Parent { get; init; } }""")]
    public void Reports_errors_for_the_complete_model(string id, string declarations)
    {
        var run = Run(declarations);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == id);
    }

    [Theory]
    [InlineData("Searchable", "[Computed, Searchable] public string? Name => null;", "never searched, filtered, sorted, retired or renamed")]
    [InlineData("Filterable", "[Computed, Filterable] public string? Name => null;", "never searched, filtered, sorted, retired or renamed")]
    [InlineData("Sortable", "[Computed, Sortable] public string? Name => null;", "never searched, filtered, sorted, retired or renamed")]
    [InlineData("Retired", "[Computed, Retired] public string? Name => null;", "never searched, filtered, sorted, retired or renamed")]
    [InlineData("RenamedFrom", "[Computed, RenamedFrom(\"old\")] public string? Name => null;", "never searched, filtered, sorted, retired or renamed")]
    [InlineData("MaxLength", "[Computed, MaxLength(10)] public string? Name => null;", "put the rule on the fields it is computed from")]
    [InlineData("MinLength", "[Computed, MinLength(2)] public string? Name => null;", "put the rule on the fields it is computed from")]
    [InlineData("MaxItems", "[Computed, MaxItems(2)] public IReadOnlyList<string> Names => [];", "put the rule on the fields it is computed from")]
    [InlineData("Range", "[Computed, Range(0, 10)] public int Count => 1;", "put the rule on the fields it is computed from")]
    [InlineData("Pattern", "[Computed, Pattern(\"[a-z]+\")] public string? Name => null;", "put the rule on the fields it is computed from")]
    [InlineData("Unique", "[Computed, Unique] public string? Name => null;", "put the rule on the fields it is computed from")]
    [InlineData("Localized", "[Computed, Localized] public string? Name => null;", "put the rule on the fields it is computed from")]
    [InlineData("Invariant", "[Computed, Invariant] public string? Name => null;", "put the rule on the fields it is computed from")]
    [InlineData("RichText", "[Computed, RichText] public string? Name => null;", "put the rule on the fields it is computed from")]
    public void Attributes_that_dont_apply_to_a_computed_value_name_their_attribute(string attribute, string member, string hint)
    {
        var run = Run($$"""
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                {{member}}
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0025", diagnostic.Id);
        Assert.Contains($"[{attribute}]", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains(hint, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    /// <summary>Each attribute a model's property can carry, and what it does on a computed value: work, or which diagnostic refuses it.</summary>
    private static readonly Dictionary<string, (string? Diagnostic, string Member)> ComputedAttributes = new(StringComparer.Ordinal)
    {
        ["Computed"] = (null, "[Computed] public int N => 1;"),
        ["PersonalData"] = (null, "[Computed, PersonalData] public string? N => null;"),
        ["RequiresPermission"] = (null, "[Computed, RequiresPermission<P>] public string? N => null;"),
        ["Visibility"] = (null, "[Computed, Visibility(Visibility.Nobody)] public partial string? N { get; } private string? ComputeN() => null;"),
        ["Title"] = ("ARN0014", "[Computed, Title] public string? N => null;"),
        ["MaxLength"] = ("ARN0025", "[Computed, MaxLength(10)] public string? N => null;"),
        ["MinLength"] = ("ARN0025", "[Computed, MinLength(2)] public string? N => null;"),
        ["Range"] = ("ARN0025", "[Computed, Range(0, 10)] public int N => 1;"),
        ["MaxItems"] = ("ARN0025", "[Computed, MaxItems(2)] public IReadOnlyList<string> Ns => [];"),
        ["Pattern"] = ("ARN0025", "[Computed, Pattern(\"[a-z]+\")] public string? N => null;"),
        ["Unique"] = ("ARN0025", "[Computed, Unique] public string? N => null;"),
        ["Localized"] = ("ARN0025", "[Computed, Localized] public string? N => null;"),
        ["Invariant"] = ("ARN0025", "[Computed, Invariant] public string? N => null;"),
        ["Matched"] = ("ARN0025", "[Computed, Matched] public string? N => null;"),
        ["Searchable"] = ("ARN0025", "[Computed, Searchable] public string? N => null;"),
        ["Filterable"] = ("ARN0025", "[Computed, Filterable] public string? N => null;"),
        ["Sortable"] = ("ARN0025", "[Computed, Sortable] public string? N => null;"),
        ["Retired"] = ("ARN0025", "[Computed, Retired] public string? N => null;"),
        ["RenamedFrom"] = ("ARN0025", "[Computed, RenamedFrom(\"old\")] public string? N => null;"),
        ["RichText"] = ("ARN0025", "[Computed, RichText] public string? N => null;"),
        ["AllowComponents"] = ("ARN0025", "[Computed, AllowComponents<C>] public string? N => null;"),
        ["Display"] = (null, "[Computed, Display(\"N\")] public string? N => null;"),
        ["Hidden"] = (null, "[Computed, Hidden] public string? N => null;"),
        ["ReadOnly"] = ("ARN0030", "[Computed, ReadOnly] public string? N => null;"),
        ["MultiLine"] = ("ARN0030", "[Computed, MultiLine] public string? N => null;"),
        ["Format"] = ("ARN0030", "[Computed, Format(\"email\")] public string? N => null;"),
        ["Editor"] = ("ARN0030", "[Computed, Editor(\"opening-hours/week\")] public string? N => null;"),
        ["Stega"] = ("ARN0033", "[Computed, Stega(false)] public string? N => null;"),
        ["RequiresTargetLanguage"] = ("ARN0053", "[Computed, RequiresTargetLanguage] public string? N => null;"),
        ["Default"] = ("ARN0025", "[Computed, Default(true)] public bool N => false;"),
    };

    public static IEnumerable<object?[]> ComputedAttributeCases() =>
        ComputedAttributes.Select(p => new object?[] { p.Key, p.Value.Diagnostic, p.Value.Member });

    /// <summary>
    /// A new attribute an Aronia model property can carry must be decided: it works on a computed value or is refused
    /// with a diagnostic that names it. Adding one to the model attributes fails here until it is in the table above.
    /// </summary>
    [Fact]
    public void Every_attribute_a_field_can_have_is_decided_for_computed_properties()
    {
        var declared = typeof(Aronia.ComputedAttribute).Assembly.GetTypes()
            .Where(t => t.IsPublic && typeof(Attribute).IsAssignableFrom(t) && t.GetCustomAttributes(typeof(AttributeUsageAttribute), false).OfType<AttributeUsageAttribute>().Any(u => (u.ValidOn & AttributeTargets.Property) != 0))
            .Select(t =>
            {
                var name = t.Name;
                var tick = name.IndexOf('`');
                if (tick >= 0)
                {
                    name = name[..tick];
                }
                return name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
            })
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(declared, ComputedAttributes.Keys.Order(StringComparer.Ordinal).ToList());
    }

    [Theory]
    [MemberData(nameof(ComputedAttributeCases))]
    public void Each_computed_property_attribute_either_works_or_is_refused_by_name(string attribute, string? diagnostic, string member)
    {
        var run = Run($$"""
            [Entry("note")]
            public sealed partial record Note : IEntry
            {
                [Title] public required string Title { get; init; }
                {{member}}
            }
            public sealed class P : IPermission;
            [Component("c")] public sealed partial record C : IComponent;
            """);
        if (diagnostic is null)
        {
            Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            return;
        }
        var found = Assert.Single(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal(diagnostic, found.Id);
        if (diagnostic != "ARN0029")
        {
            Assert.Contains($"[{attribute}]", found.GetMessage(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_slug_placeholder_and_a_route_literal_accept_underscores_and_repeated_hyphens()
    {
        var run = Run("""
            [Page("p")] public sealed partial record P : IPage<P>
            {
                public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Literal("x_y--z").Slug();
                [PersonalData(Placeholder = "a_b--c")] public required Slug Handle { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"literal:x_y--z\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"personalDataPlaceholder\": \"a_b--c\"", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void A_json_field_is_a_warning_and_still_generates()
    {
        var run = Run("""[Entry("e")] public sealed partial record E : IEntry { public JsonElement? Extra { get; init; } }""");
        var warning = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0023", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("\"kind\": \"json\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Personal_data_sync_can_scrub_builds_and_records_its_placeholder()
    {
        var run = Run("""
            [Entry("e")] public sealed partial record E : IEntry
            {
                [PersonalData(Placeholder = "user-{hash}@example.invalid"), Pattern("^[^@]+@[^@]+$"), Unique] public required string Email { get; init; }
                [PersonalData] public required string Name { get; init; }
                [PersonalData] public int? Age { get; init; }
                [PersonalData] public int Visits { get; init; }
                [PersonalData(Placeholder = "{hash}e\u0301"), MaxLength(9)] public required string Initials { get; init; }
                [PersonalData(Placeholder = "")] public string? Nickname { get; init; }
                [PersonalData(Placeholder = "u-{hash}"), Pattern("^u-[0-9a-f]{8}$")] public required string Handle { get; init; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"personalData\": true,\n          \"personalDataPlaceholder\": \"user-{hash}@example.invalid\"", manifest, StringComparison.Ordinal);
    }

    /// <summary>The pattern is left for publishing to check, and the placeholder's other rules still hold.</summary>
    [Fact]
    public void A_placeholder_whose_pattern_takes_too_long_to_check_is_left_unchecked()
    {
        var slow = new string('a', 60) + "!";
        var run = Run($$"""[Entry("e")] public sealed partial record E : IEntry { [PersonalData(Placeholder = "{{slow}}"), Pattern("^(?=a)(a+)+$")] public required string Handle { get; init; } }""");
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Contains("\"personalDataPlaceholder\": \"" + slow, run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_standalone_component_type_is_localized_like_an_entry_type()
    {
        var run = Run("""[Component("hero", Standalone = true), Localized] public sealed partial record Hero : IComponent { public required string Headline { get; init; } [Invariant] public string? Code { get; init; } }""");
        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"key\": \"headline\",\n          \"kind\": \"text\",\n          \"format\": null,\n          \"required\": true,\n          \"nullable\": false,\n          \"localized\": true", manifest, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"code\",\n          \"kind\": \"text\",\n          \"format\": null,\n          \"required\": false,\n          \"nullable\": true,\n          \"localized\": false", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void A_component_type_deriving_from_another_allowed_one_compiles()
    {
        // Without most-derived-first ordering, the generated switch has an unreachable arm (CS8510).
        var run = Run("""
            [Component("promo")] public partial record Promo : IComponent { public string? Text { get; init; } }
            [Component("bigPromo")] public sealed partial record BigPromo : Promo { public bool Wide { get; init; } }
            [Entry("e")] public sealed partial record E : IEntry { public Components<Promo> Promos { get; init; } = []; public Component<Promo>? One { get; init; } }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
    }

    [Fact]
    public void Entry_types_take_the_fields_of_abstract_base_records()
    {
        // Two levels of abstract base records share fields (attributes included) with a page and an entry type; an
        // interface with properties treats them alike as a reference target.
        var run = Run("""
            public sealed record Seo { public string? Description { get; init; } }
            public interface ITeaser : IEntry { string Heading { get; } string? Summary { get; } }
            public abstract record Content : ITeaser
            {
                [Title, MaxLength(80)] public required string Heading { get; init; }
                public string? Summary { get; init; }
            }
            public abstract record PageBase : Content { public Seo Seo { get; init; } = new(); }
            [Page("article")] public sealed partial record Article : PageBase, IPage<Article>
            {
                public static RoutePattern<Article> Route { get; } = RoutePattern.For<Article>().Slug();
                public RichText Body { get; init; } = RichText.Empty;
            }
            [Entry("author")] public sealed partial record Author : Content { public string? Bio { get; init; } }
            [Entry("list")] public sealed partial record Reading : IEntry { public Refs<ITeaser> Items { get; init; } = []; }
            public static class Probe
            {
                public static string Run()
                {
                    var article = new Article { Heading = "Hello", Summary = "S", Seo = new Seo { Description = "D" } };
                    var info = SampleModel.Model.Find<Article>()!;
                    var json = info.ToFields(article);
                    return (info.FromFields(json) == article ? "equal " : "different ") + json.ToJsonString();
                }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        // The base's fields come first, in declaration order from the root of the chain, then the type's own.
        Assert.Matches("\"key\": \"article\"[\\s\\S]*?\"key\": \"heading\"[\\s\\S]*?\"key\": \"summary\"[\\s\\S]*?\"key\": \"seo\"[\\s\\S]*?\"key\": \"body\"", manifest);
        Assert.Matches("\"key\": \"author\"[\\s\\S]*?\"key\": \"heading\"[\\s\\S]*?\"key\": \"summary\"[\\s\\S]*?\"key\": \"bio\"", manifest);
        Assert.Contains("\"maxLength\": 80", manifest, StringComparison.Ordinal);
        Assert.Matches("\"targets\": \\[\"article\", \"author\"\\]", manifest);
        using var stream = new MemoryStream();
        var emit = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        var result = (string)System.Reflection.Assembly.Load(stream.ToArray()).GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.StartsWith("equal {\"heading\":\"Hello\",\"summary\":\"S\",\"seo\":{\"description\":\"D\"},\"body\":", result, StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_of_objects_takes_Retired_and_RenamedFrom()
    {
        var run = Run("""
            public sealed record Line { public required string Label { get; init; } }
            [Entry("e")] public sealed partial record E : IEntry
            {
                [Retired] public IReadOnlyList<Line> Old { get; init; } = [];
                [RenamedFrom("links")] public IReadOnlyList<Line> Items { get; init; } = [];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"object\": \"Line\",\n          \"retired\": true", manifest, StringComparison.Ordinal);
        Assert.Contains("\"object\": \"Line\",\n          \"renamedFrom\": [\"links\"]", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Fallback_chains_are_written_only_when_declared()
    {
        var plain = Run("").Source("aronia.schema.g.cs");
        Assert.DoesNotContain("\"fallbacks\"", plain, StringComparison.Ordinal);
        var declared = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("docs", "en", "nb", "nn"), Fallback("nn", "nb", "en")] public sealed partial class DocsSite : ISite;
            """).Source("aronia.schema.g.cs");
        Assert.Contains("\"fallbacks\": {\n        \"en\": [],\n        \"nb\": [\"en\"],\n        \"nn\": [\"nb\", \"en\"]\n      }", declared, StringComparison.Ordinal);
    }

    private const string CompleteModel = """
        public interface IBlock : IComponent;

        public enum Mood { Calm, [RenamedFrom("loud")] Excited }

        [Page("page"), ChildTypes<Page>, AllowedIn<MainSite>]
        public sealed partial record Page : IPage<Page>
        {
            [Title] public required string Heading { get; init; }
            [Range(0, 100)] public decimal Price { get; init; } = 9.50m;
            public Mood Mood { get; init; } = Mood.Excited;
            public Mood? MaybeMood { get; init; }
            [MaxItems(3), MaxLength(10)] public IReadOnlyList<string> Words { get; init; } = [];
            public IReadOnlyList<DateOnly> Dates { get; init; } = [];
            public IReadOnlyList<Mood> Moods { get; init; } = [];
            public IReadOnlyList<decimal> Amounts { get; init; } = [];
            public Slug Alias { get; init; } = "start";
            public GeoPoint? Where { get; init; }
            public RichText<IBlock> Body { get; init; } = RichText<IBlock>.Empty;
            [AllowComponents<Note>] public RichText Aside { get; init; } = RichText.Empty;
            public Asset<Image>? Picture { get; init; }
            public Component<IBlock>? Feature { get; init; }
            [AllowComponents<Note, Banner>] public Components<IComponent> Extras { get; init; } = [];
            public Link? External { get; init; }
            [RequiresPermission<EditPermission>] public string? Secret { get; init; }
            [Computed] public int WordCount => Words.Count;
            [Computed] public Mood? Echo => MaybeMood;
        }

        [Page("leaf"), LeafPage, ParentTypes<Page>]
        public sealed partial record Leaf : IPage<Leaf> { [Title] public required string Heading { get; init; } }

        [Entry("tag")]
        public sealed partial record Tag : ITerm<Tag> { [Title] public required string Label { get; init; } }

        [Component("note")] public sealed partial record Note : IBlock { public required string Text { get; init; } }
        [Component("banner")] public sealed partial record Banner : IComponent { public string? Title { get; init; } }

        public sealed class EditPermission : IPermission;
        """;

    [Fact]
    public void Emits_the_complete_model()
    {
        var run = Run(CompleteModel);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Snapshot.Match("Complete.aronia.schema", run.Source("aronia.schema.g.cs"));
    }

    [Fact]
    public void Generated_serializers_round_trip_the_complete_model()
    {
        var run = Run(CompleteModel + """

            public static class Probe
            {
                public static string Run()
                {
                    var info = SampleModel.Model.Find<Page>()!;
                    var body = RichText<IBlock>.FromJson((System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(
                        "{\"type\":\"doc\",\"attrs\":{\"schemaVersion\":1},\"content\":[{\"type\":\"component\",\"attrs\":{\"key\":\"n1\",\"componentType\":\"note\",\"fields\":{\"text\":\"Hi\"}}}]}")!);
                    var page = new Page
                    {
                        Heading = "Hello",
                        Price = 12.30m,
                        Mood = Mood.Calm,
                        MaybeMood = Mood.Excited,
                        Words = ["a", "b"],
                        Dates = [new DateOnly(2027, 3, 1)],
                        Moods = [Mood.Excited],
                        Amounts = [1.5m],
                        Alias = "hello",
                        Where = new GeoPoint(59.9, 10.7),
                        Body = body,
                        Picture = new Asset<Image>(Guid.Parse("0195f3a2-0000-7000-8000-000000000005")),
                        Feature = new(new Note { Text = "One" }, "f1"),
                        Extras = [new(new Banner { Title = "B" }, "x1"), new(new Note { Text = "N" }, "x2")],
                        External = Link.External("https://docs.example.org/x"),
                    };
                    var json = info.ToFields(page);
                    var back = info.FromFields(json);
                    var same = back.Heading == page.Heading && back.Price == page.Price && back.Mood == page.Mood && back.MaybeMood == page.MaybeMood
                        && back.Words.SequenceEqual(page.Words) && back.Dates.SequenceEqual(page.Dates) && back.Moods.SequenceEqual(page.Moods)
                        && back.Amounts.SequenceEqual(page.Amounts) && back.Alias == page.Alias && back.Where == page.Where && back.Body.Equals(page.Body)
                        && Equals(back.Picture, page.Picture) && Equals(back.Feature, page.Feature) && Equals(back.Extras, page.Extras) && back.External == page.External;
                    var computed = info.Compute(json);
                    return (same ? "equal " : "different ") + json.ToJsonString() + " computed " + computed.ToJsonString();
                }
            }
            """);
        Assert.Empty(run.CompileErrors);
        using var stream = new MemoryStream();
        var emit = run.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        var result = (string)assembly.GetType("Sample.Model.Probe")!.GetMethod("Run")!.Invoke(null, null)!;
        Assert.StartsWith("equal ", result, StringComparison.Ordinal);
        Assert.Contains("\"price\":\"12.3\"", result, StringComparison.Ordinal);
        Assert.Contains("\"mood\":\"calm\",\"maybeMood\":\"excited\"", result, StringComparison.Ordinal);
        Assert.Contains("\"moods\":[\"excited\"],\"amounts\":[\"1.5\"]", result, StringComparison.Ordinal);
        Assert.Contains("\"where\":{\"lat\":59.9,\"lng\":10.7}", result, StringComparison.Ordinal);
        Assert.Contains("\"picture\":{\"id\":\"0195f3a2-0000-7000-8000-000000000005\"}", result, StringComparison.Ordinal);
        Assert.Contains("\"feature\":{\"key\":\"f1\",\"type\":\"note\",\"fields\":{\"text\":\"One\"}}", result, StringComparison.Ordinal);
        Assert.Contains("{\"key\":\"x1\",\"type\":\"banner\",\"fields\":{\"title\":\"B\"}}", result, StringComparison.Ordinal);
        Assert.Contains("\"external\":{\"kind\":\"external\",\"href\":\"https://docs.example.org/x\"}", result, StringComparison.Ordinal);
        Assert.EndsWith("computed {\"wordCount\":2,\"echo\":\"excited\"}", result, StringComparison.Ordinal);
    }
}
