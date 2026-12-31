using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Aronia.Generators.Tests;

/// <summary>ARN0038: a typed query's filter or sort, before or after <c>Select</c>, on a field the query engine refuses, reported at build time.</summary>
public sealed class QueryFieldAnalyzerTests
{
    private const string Model = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        namespace Shop;
        public sealed partial class ShopModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        [Site("docs", "en")] public sealed partial class DocsSite : ISite;
        public enum Tone { Calm, Loud }
        public interface IListed { string Heading { get; } int Rank { get; } }
        [Entry("person")] public sealed partial record Person : IEntry { [Title] public string Name { get; init; } = ""; }
        [Page("article")] public sealed partial record Article : IPage<Article>, IListed
        {
            [Title, Filterable, Sortable] public string Heading { get; init; } = "";
            public int Rank { get; init; }
            [Filterable, Sortable] public decimal Price { get; init; }
            [Filterable] public bool Featured { get; init; }
            [Filterable] public Refs<Person> Authors { get; init; } = [];
            [Filterable] public Ref<Person>? Editor { get; init; }
            [Filterable] public IReadOnlyList<string> Labels { get; init; } = [];
            [Filterable] public IReadOnlyList<GeoPoint> Stops { get; init; } = [];
            [Filterable, Sortable] public DateOnly? PublishedOn { get; init; }
            [Filterable] public Tone Tone { get; init; }
            [Filterable, Sortable] public string SKU { get; init; } = "";
        }
        [Page("note"), AllowedIn<DocsSite>] public sealed partial record Note : IPage<Note>, IListed
        {
            [Title, Filterable] public string Heading { get; init; } = "";
            [Filterable] public int Rank { get; init; }
        }
        public abstract record Listing { [Filterable, Sortable] public virtual string Teaser { get; init; } = ""; [Filterable] public int Weight { get; init; } }
        [Page("listed")] public sealed partial record Listed : Listing, IPage<Listed>
        {
            [Title] public string Name { get; init; } = "";
            public override string Teaser { get; init; } = "";
            public new int Weight { get; init; }
        }
        [Page("guide")] public sealed partial record Guide : IPage<Guide>, IListed
        {
            [Title, Filterable, Sortable] public string Heading { get; init; } = "";
            public int Rank { get; init; }
        }
        """;

    private static readonly CSharpParseOptions Options = new(LanguageVersion.Preview);

    private static async Task<IReadOnlyList<string>> RunAsync(string body, bool modelApart = false)
    {
        var usage = $$"""
            using System;
            using System.Linq;
            using Aronia;
            using Aronia.Reading;
            using Shop;
            namespace Shop.Site;
            public static class Reads
            {
                public static void Run(SiteReader site, Is comparison, Ref<Person> person, Refs<Person> people)
                {
                    {{body}}
                }
            }
            """;
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);
        Compilation site;
        if (modelApart)
        {
            var model = GeneratorHarness.RunGenerator(new ModelGenerator(), Model);
            Assert.Empty(model.CompileErrors);
            using var dll = new MemoryStream();
            Assert.True(model.Output.Emit(dll).Success);
            site = CSharpCompilation.Create("Shop.Site", [CSharpSyntaxTree.ParseText(usage, Options)],
                [.. GeneratorHarness.References, MetadataReference.CreateFromImage(dll.ToArray())], options);
        }
        else
        {
            site = GeneratorHarness.RunGenerator(new ModelGenerator(), Model, usage).Output;
        }
        Assert.Empty(site.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var found = await site.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        return [.. found.OrderBy(d => d.Location.SourceSpan.Start).Select(d => $"{d.Id} {d.Severity} {d.GetMessage(null)} [{d.Location.SourceTree?.GetText().ToString(d.Location.SourceSpan)}]")];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaves_filters_and_sorts_the_engine_takes_alone(bool modelApart)
    {
        Assert.Empty(await RunAsync("""
            site.Query<Article>()
                .Where(a => a.Heading, "Hello").Where(a => a.Heading, Is.StartingWith, "He").Where(a => a.Heading, Is.ContainingText, "ell").Where(a => a.Price, 10m)
                .Where(a => a.PublishedOn, Is.AtLeast, new DateOnly(2027, 1, 1)).Where(a => a.Tone, Is.LessThan, Tone.Loud)
                .Where(a => a.Featured, Is.NotEqualTo, true).Where(a => a.Editor, null).Where(a => a.Featured, comparison, false)
                .WhereIn(a => a.Heading, "a", "b").WhereContains(a => a.Authors, person).WhereContains(a => a.Labels, "x")
                .WhereExists(a => a.Labels).OrderBy(a => a.PublishedOn).OrderByDescending(a => a.Heading)
                .Where("publishedAt", Is.AtLeast, DateTimeOffset.UnixEpoch).OrderBy("heading").OrderByDescending("publishedAt").OrderBy("title")
                .Where("parent", Guid.Empty).Where("ancestor", Guid.Empty).Where("id", Is.NotEqualTo, Guid.Empty).Where("locale", comparison, "nb")
                .OrderBy("-publishedAt").OrderBy("heading, -title").OrderBy("sku").Where("sku", "x").OrderBy(a => a.SKU)
                .WhereIn("id", Guid.Empty).WhereIn("locale", "nb", "nn").Where(comparison.ToString(), "x").OrderBy(comparison.ToString());
            site.Query<IListed>().Where(l => l.Heading, "x");
            // An override inherits the base field's [Filterable] and [Sortable]; a new declaration keeps only its own attributes.
            site.Query<Listed>().Where(l => l.Teaser, "x").OrderBy(l => l.Teaser);
            """, modelApart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_field_declaration_does_not_inherit_its_bases_filter_or_sort(bool modelApart)
    {
        Assert.Equal([
            "ARN0038 Error WhereIn on 'weight' fails whenever the query is read: it isn't [Filterable] on Listed; mark the field [Filterable] [l.Weight]",
            "ARN0038 Error OrderBy on 'weight' fails whenever the query is read: it isn't [Sortable] on Listed; mark the field [Sortable] [l.Weight]",
        ], await RunAsync("""
            site.Query<Listed>().WhereIn(l => l.Weight, 1, 2).OrderBy(l => l.Weight);
            """, modelApart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reports_a_field_that_isnt_filterable_or_sortable(bool modelApart)
    {
        Assert.Equal([
            "ARN0038 Error Where on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [a.Rank]",
            "ARN0038 Error WhereExists on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [a.Rank]",
            "ARN0038 Error OrderBy on 'featured' fails whenever the query is read: it isn't [Sortable] on Article; mark the field [Sortable] [a.Featured]",
            "ARN0038 Error OrderByDescending on 'price' fails whenever the query is read: a decimal field can't be sorted on [a.Price]",
        ], await RunAsync("""
            site.Query<Article>().Where(a => a.Rank, 3).WhereExists(a => a.Rank).OrderBy(a => a.Featured).OrderByDescending(a => a.Price);
            """, modelApart));
    }

    [Fact]
    public async Task Counts_go_by_filterable_references_lists_enums_and_booleans()
    {
        Assert.Equal([], await RunAsync("""
            site.Query<Article>().CountByAsync(a => a.Authors);
            site.Query<Article>().CountByAsync(a => a.Editor, 10);
            site.Query<Article>().CountByAsync(a => a.Labels);
            site.Query<Article>().CountByAsync(a => a.Tone);
            site.Query<Article>().Where(a => a.Featured, true).CountByAsync(a => a.Featured);
            """));
        Assert.Equal(
        [
            "ARN0038 Error CountByAsync on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [a.Rank]",
            "ARN0038 Error CountByAsync on 'price' fails whenever the query is read: a decimal field can't be counted by; only ref, refs, list, enum, boolean fields can [a.Price]",
            "ARN0038 Error CountByAsync on 'publishedOn' fails whenever the query is read: a date field can't be counted by; only ref, refs, list, enum, boolean fields can [a.PublishedOn]",
            "ARN0038 Error CountByAsync on 'stops' fails whenever the query is read: a list of points can't be counted by [a.Stops]",
        ], await RunAsync("""
            site.Query<Article>().CountByAsync(a => a.Rank);
            site.Query<Article>().CountByAsync(a => a.Price);
            site.Query<Article>().CountByAsync(a => a.PublishedOn);
            site.Query<Article>().CountByAsync(a => a.Stops);
            """));
    }

    [Fact]
    public async Task Reports_an_operator_the_fields_kind_doesnt_take()
    {
        Assert.Equal([
            "ARN0038 Error Where on 'authors' fails whenever the query is read: a refs field doesn't take 'eq'; its operators: contains, exists [a.Authors]",
            "ARN0038 Error Where on 'price' fails whenever the query is read: a decimal field doesn't take 'gt'; its operators: eq, ne, in, nin, exists [a.Price]",
            "ARN0038 Error Where on 'featured' fails whenever the query is read: a boolean field doesn't take 'lt'; its operators: eq, ne, exists [a.Featured]",
            "ARN0038 Error Where on 'rank' fails whenever the query is read: a number field doesn't take 'startsWith'; its operators: eq, ne, in, nin, gt, gte, lt, lte, exists [n.Rank]",
            "ARN0038 Error WhereIn on 'featured' fails whenever the query is read: a boolean field doesn't take 'in'; its operators: eq, ne, exists [a.Featured]",
            "ARN0038 Error WhereContains on 'heading' fails whenever the query is read: a text field doesn't take 'contains'; its operators: eq, ne, in, nin, gt, gte, lt, lte, exists, startsWith, containsText, match [a.Heading]",
            "ARN0038 Error Where on 'rank' fails whenever the query is read: a number field doesn't take 'containsText'; its operators: eq, ne, in, nin, gt, gte, lt, lte, exists [n.Rank]",
        ], await RunAsync("""
            site.Query<Article>().Where(a => a.Authors, people).Where(a => a.Price, Is.GreaterThan, 1m).Where(a => a.Featured, Is.LessThan, true);
            site.Query<Note>().Where(n => n.Rank, Is.StartingWith, 1);
            site.Query<Article>().WhereIn(a => a.Featured, true).WhereContains(a => a.Heading, 'x');
            site.Query<Note>().Where(n => n.Rank, Is.ContainingText, 1);
            """));
    }

    [Fact]
    public async Task Reads_an_interface_through_the_types_that_have_it()
    {
        // Rank is [Filterable] only on Note: Article, in every site, refuses it. Heading is [Sortable] on every type but
        // Note, which only DocsSite has: elsewhere the sort works, so it isn't reported. A query of Note alone fails in
        // every site that has it.
        Assert.Equal([
            "ARN0038 Error Where on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [l.Rank]",
            "ARN0038 Error OrderBy on 'heading' fails whenever the query is read: it isn't [Sortable] on Note; mark the field [Sortable] [n.Heading]",
        ], await RunAsync("""
            site.Query<IListed>().Where(l => l.Rank, 1).OrderBy(l => l.Heading);
            site.Query<Note>().OrderBy(n => n.Heading);
            """));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reports_a_system_field_the_engine_doesnt_know_or_an_operator_it_doesnt_take(bool modelApart)
    {
        const string sorts = "it isn't a system field you can sort on (publishedAt, updatedAt, createdAt, firstPublishedAt, title); name a content field with a lambda";
        const string filters = "it isn't a system field you can filter on (id, type, parent, ancestor, publishedAt, updatedAt, createdAt, firstPublishedAt, locale); name a content field with a lambda";
        Assert.Equal([
            $"ARN0038 Error OrderByDescending on 'publishAt' fails whenever the query is read: {sorts} [\"publishAt\"]",
            $"ARN0038 Error OrderBy on 'parent' fails whenever the query is read: {sorts} [\"parent\"]",
            $"ARN0038 Error OrderBy on 'publishAt' fails whenever the query is read: {sorts} [\"title,-publishAt\"]",
            $"ARN0038 Error Where on 'PublishedAt' fails whenever the query is read: {filters} [\"PublishedAt\"]",
            "ARN0038 Error Where on 'ancestor' fails whenever the query is read: it doesn't take 'ne'; its operators: eq [\"ancestor\"]",
            "ARN0038 Error Where on 'publishedAt' fails whenever the query is read: it doesn't take 'startsWith'; its operators: eq, ne, gt, gte, lt, lte [\"publishedAt\"]",
            "ARN0038 Error WhereIn on 'type' fails whenever the query is read: WhereIn with these values takes the system field id or parent; name a content field with a lambda [\"type\"]",
            "ARN0038 Error WhereIn on 'id' fails whenever the query is read: WhereIn with these values takes the system field type or locale; name a content field with a lambda [\"id\"]",
        ], await RunAsync("""
            site.Query<Article>().OrderByDescending("publishAt");
            site.Query<IListed>().OrderBy("parent");
            site.Query<Article>().OrderBy("title,-publishAt");
            site.Query<Article>().Where("PublishedAt", DateTimeOffset.UnixEpoch);
            site.Query<Article>().Where("ancestor", Is.NotEqualTo, Guid.Empty);
            site.Query<Article>().Where("publishedAt", Is.StartingWith, "2027");
            site.Query<Article>().WhereIn("type", Guid.Empty);
            site.Query<Article>().WhereIn("id", "x");
            """, modelApart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reports_the_same_after_Select(bool modelApart)
    {
        Assert.Equal([
            "ARN0038 Error OrderBy on 'rank' fails whenever the query is read: it isn't [Sortable] on Article; mark the field [Sortable] [a.Rank]",
            "ARN0038 Error OrderByDescending on 'price' fails whenever the query is read: a decimal field can't be sorted on [a.Price]",
            "ARN0038 Error Where on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [a.Rank]",
            "ARN0038 Error Where on 'price' fails whenever the query is read: a decimal field doesn't take 'gt'; its operators: eq, ne, in, nin, exists [a.Price]",
            "ARN0038 Error WhereIn on 'featured' fails whenever the query is read: a boolean field doesn't take 'in'; its operators: eq, ne, exists [a.Featured]",
            "ARN0038 Error WhereContains on 'heading' fails whenever the query is read: a text field doesn't take 'contains'; its operators: eq, ne, in, nin, gt, gte, lt, lte, exists, startsWith, containsText, match [a.Heading]",
            "ARN0038 Error WhereExists on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [a.Rank]",
            "ARN0038 Error Where on 'rank' fails whenever the query is read: it isn't [Filterable] on Article; mark the field [Filterable] [l.Rank]",
            "ARN0038 Error Where on 'ancestor' fails whenever the query is read: it doesn't take 'ne'; its operators: eq [\"ancestor\"]",
            "ARN0038 Error WhereIn on 'type' fails whenever the query is read: WhereIn with these values takes the system field id or parent; name a content field with a lambda [\"type\"]",
            "ARN0038 Error WhereIn on 'id' fails whenever the query is read: WhereIn with these values takes the system field type or locale; name a content field with a lambda [\"id\"]",
            "ARN0038 Error OrderByDescending on 'publishAt' fails whenever the query is read: it isn't a system field you can sort on (publishedAt, updatedAt, createdAt, firstPublishedAt, title); name a content field with a lambda [\"publishAt\"]",
        ], await RunAsync("""
            site.Query<Article>().Select(a => a.Heading).OrderBy(a => a.Rank).OrderByDescending(a => a.Price);
            site.Query<Article>().Select(a => new { a.Heading, a.Rank }).Where(a => a.Rank, 3).Where(a => a.Price, Is.GreaterThan, 1m)
                .WhereIn(a => a.Featured, true).WhereContains(a => a.Heading, 'x').WhereExists(a => a.Rank);
            site.Query<IListed>().Select(l => l.Heading).Take(3).Where(l => l.Rank, 1);
            site.Query<Article>().Select(a => a.Heading).Where("ancestor", Is.NotEqualTo, Guid.Empty).WhereIn("type", Guid.Empty).WhereIn("id", "x").OrderByDescending("publishAt");
            """, modelApart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaves_what_the_engine_takes_after_Select_alone(bool modelApart)
    {
        // The selector itself, and LINQ in it, may read any field; only the queried type's fields decide, never the result's.
        Assert.Empty(await RunAsync("""
            site.Query<Article>().Select(a => new { a.Rank, Labels = a.Labels.Where(l => l.Length > 2).OrderBy(l => l.Length).ToList() })
                .Where(a => a.Heading, "Hello").Where(a => a.Heading, Is.StartingWith, "He").Where(a => a.Heading, Is.ContainingText, "ell").Where(a => a.Price, 10m)
                .Where(a => a.Tone, Is.LessThan, Tone.Loud).Where(a => a.Editor, null).Where(a => a.Featured, comparison, false)
                .WhereIn(a => a.Heading, "a", "b").WhereContains(a => a.Authors, person).WhereContains(a => a.Labels, "x")
                .WhereExists(a => a.Labels).OrderBy(a => a.PublishedOn).OrderByDescending(a => a.Heading)
                .Where("publishedAt", Is.AtLeast, DateTimeOffset.UnixEpoch).Where("parent", Guid.Empty).Where("locale", comparison, "nb")
                .WhereIn("id", Guid.Empty).WhereIn("locale", "nb", "nn").OrderBy("heading, -title").OrderByDescending("publishedAt")
                .Where(comparison.ToString(), "x").OrderBy(comparison.ToString());
            site.Query<Note>().Select(n => new Guide { Heading = n.Heading, Rank = n.Rank }).Where(n => n.Rank, Is.AtLeast, 1);
            // Heading is [Sortable] on every type but Note, which only one site has.
            site.Query<IListed>().Select(l => l.Rank).Where(l => l.Heading, "x").OrderBy(l => l.Heading);
            site.Query<Listed>().Select(l => l.Name).Where(l => l.Teaser, "x").OrderBy(l => l.Teaser);
            // The entries once read are a list of objects, not a query.
            site.Query<Article>().Select(a => a.Rank).ToListAsync().Result.Where(r => r.Value > 1).OrderBy(r => r.Value).ToList();
            """, modelApart));
    }

    [Fact]
    public async Task Leaves_a_query_over_a_type_parameter_alone()
    {
        // Which type is read isn't known here.
        Assert.Empty(await RunAsync("""
            static void Read<T>(SiteReader site) where T : class, IListed =>
                site.Query<T>().Where(l => l.Rank, 1).Select(l => l.Heading).Where(l => l.Rank, 1).OrderBy(l => l.Rank);
            Read<Article>(site);
            """));
    }


    [Fact]
    public async Task A_package_type_limited_to_sites_on_the_model_class_is_left_out_of_interface_queries()
    {
        const string packageTemplate = """
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Forms;
            public interface IFormListed { string Heading { get; } }
            [Entry("formEntry")] public sealed record FormEntry : IEntry, IFormListed
            {
                [Title] public required string Name { get; init; }
                public string Heading { get; init; } = "";
            }
            """;
        const string modelTemplate = """
            using Aronia;
            using Sample.Forms;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormEntry))]// allowed
            public sealed partial class ShopModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Site("docs", "en")] public sealed partial class DocsSite : ISite;
            [Entry("here")] public sealed record Here : IEntry, IFormListed
            {
                [Title] public required string Name { get; init; }
                [Filterable, Sortable] public string Heading { get; init; } = "";
            }
            """;
        const string usage = """
            using Aronia.Reading;
            using Sample.Forms;
            namespace Sample.Site;
            public static class Reads
            {
                public static void Run(SiteReader site) => site.Query<IFormListed>().OrderBy(l => l.Heading);
            }
            """;
        const string allowed = "\n[AllowedIn(typeof(FormEntry), typeof(MainSite))]";

        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);
        foreach (var name in new[] { "Acme.Forms", "Aronia.Forms" })
        {
            var package = GeneratorHarness.CompileAssemblyImage(name, packageTemplate);
            foreach (var (kind, reference) in package.AllReferences())
            {
                foreach (var modelApart in new[] { false, true })
                {
                    var source = modelTemplate.Replace("// allowed", allowed, StringComparison.Ordinal);
                    if (modelApart)
                    {
                        var model = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], source);
                        Assert.Empty(model.CompileErrors);
                        Assert.DoesNotContain(model.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
                        using var dll = new MemoryStream();
                        Assert.True(model.Output.Emit(dll, cancellationToken: TestContext.Current.CancellationToken).Success);
                        var compilation = CSharpCompilation.Create("Shop.Site",
                            [CSharpSyntaxTree.ParseText(usage, Options, cancellationToken: TestContext.Current.CancellationToken)],
                            [.. GeneratorHarness.References, reference, MetadataReference.CreateFromImage(dll.ToArray())], options);
                        Assert.DoesNotContain(compilation.GetDiagnostics(TestContext.Current.CancellationToken), d => d.Severity == DiagnosticSeverity.Error);
                        var found = await compilation.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
                        Assert.DoesNotContain(found, d => d.Id == "ARN0038");
                    }
                    else
                    {
                        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], source, usage);
                        Assert.Empty(run.CompileErrors);
                        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
                        var found = await run.Output.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
                        Assert.DoesNotContain(found, d => d.Id == "ARN0038");
                    }
                    _ = kind;
                }
            }
            if (name == "Acme.Forms")
            {
                var without = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference], modelTemplate.Replace("// allowed", "", StringComparison.Ordinal), usage);
                var found = await without.Output.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
                Assert.Contains(found, d => d.Id == "ARN0038" && d.GetMessage(null).Contains("isn't [Sortable] on FormEntry", StringComparison.Ordinal));
            }
        }
    }


    [Fact]
    public async Task Leaves_a_package_type_out_of_interface_queries_when_the_model_excepts_it()
    {
        const string packageSource = """
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Forms;
            public interface IFormListed { string Heading { get; } }
            [Component("formEmail", Standalone = true)]
            public sealed record EmailInput : IComponent, IFormListed
            {
                public string Heading { get; init; } = "";
            }
            """;
        const string modelTemplate = """
            using Aronia;
            using Sample.Forms;
            namespace Sample.Model;
            [ContentModel(Include = typeof(EmailInput))]
            public sealed partial class ShopModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("here")] public sealed record Here : IEntry, IFormListed
            {
                [Title] public required string Name { get; init; }
                [Filterable, Sortable] public string Heading { get; init; } = "";
            }
            """;
        const string usage = """
            using Aronia.Reading;
            using Sample.Forms;
            namespace Sample.Site;
            public static class Reads
            {
                public static void Run(SiteReader site) => site.Query<IFormListed>().OrderBy(l => l.Heading);
            }
            """;
        var excludedModel = modelTemplate.Replace("[ContentModel(Include = typeof(EmailInput))]",
            "[ContentModel(Include = typeof(EmailInput), Except = [typeof(EmailInput)])]", StringComparison.Ordinal);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);
        foreach (var name in new[] { "Acme.Forms", "Aronia.Forms" })
        {
            var package = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in package.AllReferences())
            {
                foreach (var modelApart in new[] { false, true })
                {
                    if (modelApart)
                    {
                        var model = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], excludedModel);
                        Assert.Empty(model.CompileErrors);
                        Assert.DoesNotContain(model.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
                        using var dll = new MemoryStream();
                        Assert.True(model.Output.Emit(dll, cancellationToken: TestContext.Current.CancellationToken).Success);
                        var compilation = CSharpCompilation.Create("Shop.Site",
                            [CSharpSyntaxTree.ParseText(usage, Options, cancellationToken: TestContext.Current.CancellationToken)],
                            [.. GeneratorHarness.References, reference, MetadataReference.CreateFromImage(dll.ToArray())], options);
                        Assert.DoesNotContain(compilation.GetDiagnostics(TestContext.Current.CancellationToken), d => d.Severity == DiagnosticSeverity.Error);
                        var found = await compilation.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
                        Assert.DoesNotContain(found, d => d.Id == "ARN0038");
                    }
                    else
                    {
                        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], excludedModel, usage);
                        Assert.Empty(run.CompileErrors);
                        var found = await run.Output.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
                        Assert.DoesNotContain(found, d => d.Id == "ARN0038");
                    }
                    _ = kind;
                }
            }
            if (name == "Acme.Forms")
            {
                var included = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference], modelTemplate, usage);
                Assert.Empty(included.CompileErrors);
                var found = await included.Output.WithAnalyzers([new QueryFieldAnalyzer()]).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
                Assert.Contains(found, d => d.Id == "ARN0038" && d.GetMessage(null).Contains("isn't [Sortable] on EmailInput", StringComparison.Ordinal));
            }
        }
    }
}
