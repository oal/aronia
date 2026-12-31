using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Content types from packages (docs/spec/04-schema.md#content-types-from-packages): the site reads the named package
/// assemblies from metadata, a package's own build refuses what a compiled assembly can't express, and errors come back
/// with the type's and the assembly's name.
/// </summary>
public sealed class PackageContentTests
{
    private const string Package = """
        using System.Collections.Generic;
        using Aronia;

        [assembly: ContentPackage("survey")]

        namespace Sample.Package;

        public enum SurveyTone
        {
            Plain = 0,
            Friendly = 1,
        }

        public sealed record SurveyMeta
        {
            public string? Source { get; init; }
            public bool? Public { get; init; }
        }

        public interface ISurveyInput : IComponent;

        [Entry("surveyForm")]
        public sealed record SurveyForm : IEntry
        {
            [Title]
            public required string Name { get; init; }

            public bool Enabled { get; init; } = false;

            [Default(true)]
            public bool Anonymous { get; init; } = true;

            [Default(3)]
            public int Rounds { get; init; } = 3;

            [Default("Say it plainly")]
            public string Hint { get; init; } = "Say it plainly";

            [Default(SurveyTone.Friendly)]
            public SurveyTone Tone { get; init; } = SurveyTone.Friendly;

            [Default("one", "two")]
            public IReadOnlyList<string> Tags { get; init; } = ["one", "two"];

            public SurveyMeta Meta { get; init; } = new();

            public Components<ISurveyInput> Inputs { get; init; } = [];
        }

        [Component("surveyText")]
        public sealed record SurveyText : ISurveyInput
        {
            public required string Prompt { get; init; }
            public bool Required { get; init; } = false;
        }
        """;

    private const string Site = """
        using Aronia;
        using Sample.Package;

        namespace Sample.Model;

        [ContentModel(Include = typeof(SurveyForm))]
        public sealed partial class PackageModel : IContentModel;

        [Site("main", "en")]
        public sealed partial class MainSite : ISite;

        [Component("surveyNote")]
        public sealed partial record SurveyNote : ISurveyInput
        {
            public required string Text { get; init; }
        }
        """;

    private static readonly MetadataReference PackageReference = GeneratorHarness.CompileAssembly("Sample.Package", Package);

    [Fact]
    public void A_package_and_the_sites_own_component_make_one_manifest()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [PackageReference], Site);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Snapshot.Match("Packages.aronia.schema", run.Source("aronia.schema.g.cs"));
        Snapshot.Match("Packages.aronia.graphql", run.Source("aronia.graphql.g.cs"));
        Snapshot.Match("Packages.PackageModel", run.Source("PackageModel.Model.g.cs"));
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"key\": \"surveyForm\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"surveyText\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"key\": \"surveyNote\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"name\": \"SurveyMeta\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"SurveyTone\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": true", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": \"friendly\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": [\"one\", \"two\"]", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_build_writes_no_manifest_and_reports_no_missing_model()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Package);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
    }

    [Fact]
    public void Types_of_an_assembly_the_model_doesnt_name_are_not_read()
    {
        var other = GeneratorHarness.CompileAssembly("Other.Package", """
            using Aronia;
            [assembly: ContentPackage("other")]
            namespace Other.Package;
            [Entry("otherThing")]
            public sealed record OtherThing : IEntry
            {
                [Title]
                public required string Name { get; init; }
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [PackageReference, other], Site);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.DoesNotContain("otherThing", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("OtherThing", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("OtherThing", run.Source("PackageModel.Model.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void An_include_without_a_content_package_attribute_is_an_error()
    {
        var plain = GeneratorHarness.CompileAssembly("Plain.Package", """
            using Aronia;
            namespace Plain.Package;
            [Entry("plainThing")]
            public sealed record PlainThing : IEntry
            {
                [Title]
                public required string Name { get; init; }
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [plain], """
            using Aronia;
            using Plain.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(PlainThing))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0043");
        Assert.Contains("Plain.Package", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("ContentPackage", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void An_error_in_a_package_type_is_reported_in_the_site_with_its_type_and_assembly()
    {
        var bad = GeneratorHarness.CompileAssembly("Bad.Package", """
            using System;
            using Aronia;
            [assembly: ContentPackage("bad")]
            namespace Bad.Package;
            [Entry("badThing")]
            public sealed record BadThing : IEntry
            {
                [Title]
                public required string Name { get; init; }
                public DateTime When { get; init; }
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [bad], """
            using Aronia;
            using Bad.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(BadThing))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("BadThing", message, StringComparison.Ordinal);
        Assert.Contains("Bad.Package", message, StringComparison.Ordinal);
        Assert.Contains("ARN0001", message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_error_a_package_type_has_after_resolving_is_reported_with_its_type_and_assembly_too()
    {
        var bad = GeneratorHarness.CompileAssembly("Resolve.Package", """
            using Aronia;
            [assembly: ContentPackage("resolve")]
            namespace Resolve.Package;
            public interface IInput : IComponent;
            [Entry("resolveThing")]
            public sealed record ResolveThing : IEntry
            {
                [Title]
                public required string Name { get; init; }
                public Components<IInput> Inputs { get; init; } = [];
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [bad], """
            using Aronia;
            using Resolve.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(ResolveThing))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("ResolveThing", message, StringComparison.Ordinal);
        Assert.Contains("Resolve.Package", message, StringComparison.Ordinal);
        Assert.Contains("ARN0006", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""
        [Page("formPage")]
        public sealed record FormPage : IPage<FormPage>
        {
            [Title] public required string Name { get; init; }
        }
        """, "page types")]
    [InlineData("""
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
            public static StartingContent<FormEntry> StartingContent { get; } = StartingContent.For<FormEntry>();
        }
        """, "starting content")]
    [InlineData("""
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
            [Computed, Visibility("signedIn")] public int? Count => 1;
        }
        """, "computed value with a visibility")]
    [InlineData("""
        [Entry("formEntry")]
        internal sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
        }
        """, "isn't public")]
    [InlineData("""
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
            public string? Internal { get; internal init; }
        }
        """, "property and its setter must be public")]
    [InlineData("""
        [Entry("otherEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
        }
        """, "doesn't start with the package prefix")]
    [InlineData("""
        [Entry("formentry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public required string Name { get; init; }
        }
        """, "doesn't start with the package prefix")]
    public void A_package_build_refuses_what_a_compiled_assembly_cant_express(string type, string message)
    {
        var source = $$"""
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Package;
            {{type}}
            [Entry("formOther")]
            public sealed record FormOther : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);

        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("ARN0044", error.Id);
        Assert.Contains(message, error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("Sample.Model", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_build_refuses_a_declared_constructor_whatever_its_accessibility()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Package;
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                internal FormEntry() { }
                [Title] public required string Name { get; init; }
            }
            [Entry("formOther")]
            public sealed record FormOther : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("parameterless constructor the compiler makes", message, StringComparison.Ordinal);
        Assert.Contains("static factory method", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_build_refuses_an_invalid_prefix()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            [assembly: ContentPackage("Form")]
            namespace Sample.Package;
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            """);
        Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("prefix", StringComparison.Ordinal));
    }

    [Fact]
    public void A_sites_own_type_reads_the_default_attribute_too()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(true)] public bool Flag { get; init; } = true;
                [Default(7)] public int Count { get; init; } = 7;
                [Default("Hello")] public string Label { get; init; } = "Hello";
                [Default(new[] { "a", "b" })] public IReadOnlyList<string> Tags { get; init; } = ["a", "b"];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = run.Source("aronia.schema.g.cs");
        Assert.Contains("\"default\": true", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": 7", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": \"Hello\"", manifest, StringComparison.Ordinal);
        Assert.Contains("\"default\": [\"a\", \"b\"]", manifest, StringComparison.Ordinal);
    }

    private static string ManifestJson(GeneratorHarness.Run run)
    {
        const string start = "ManifestJson = \"\"\"\"\n";
        var generated = run.Source("aronia.schema.g.cs");
        var from = generated.IndexOf(start, StringComparison.Ordinal) + start.Length;
        var to = generated.IndexOf("\"\"\"\";", from, StringComparison.Ordinal);
        return generated[from..to];
    }

    [Theory]
    [InlineData("public Ref<IPage>? Page { get; init; }", "IPage", "page")]
    [InlineData("public Refs<IPage> Pages { get; init; } = [];", "IPage", "pages")]
    [InlineData("public Asset<IPhoto>? Photo { get; init; }", "IPhoto", "photo")]
    public void An_optional_package_reference_to_an_interface_without_a_target_stays_in_the_manifest_with_no_targets(string field, string interfaceName, string key)
    {
        var package = GeneratorHarness.CompileAssembly("Sample.Package", $$"""
            using Aronia;
            [assembly: ContentPackage("survey")]
            namespace Sample.Package;
            public interface IPhoto : IAsset;
            [Entry("surveyForm")]
            public sealed record SurveyForm : IEntry
            {
                [Title] public required string Name { get; init; }
                {{field}}
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package], """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(SurveyForm))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var manifest = JsonNode.Parse(ManifestJson(run))!;
        var form = manifest["types"]!.AsArray().OfType<JsonObject>().Single(t => (string?)t["key"] == "surveyForm")!;
        var written = form["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["key"] == key)!;
        Assert.Empty(written["targets"]!.AsArray());
        Assert.Equal(interfaceName, (string?)written["interface"]);
        Assert.False((bool?)written["required"]!);
        var declaredInterface = manifest["interfaces"]!.AsArray().OfType<JsonObject>().Single(i => (string?)i["name"] == interfaceName)!;
        Assert.Empty(declaredInterface["types"]!.AsArray());
    }

    [Theory]
    [InlineData("public Ref<OtherItem>? Item { get; init; }", "content")]
    [InlineData("public Refs<OtherItem> Items { get; init; } = [];", "content")]
    [InlineData("public Asset<OtherAsset>? Photo { get; init; }", "asset")]
    public void An_optional_package_reference_to_a_concrete_type_outside_the_site_model_is_an_error(string field, string kind)
    {
        var other = GeneratorHarness.CompileAssembly("Other.Package", """
            using Aronia;
            [assembly: ContentPackage("other")]
            namespace Other.Package;
            [Entry("otherItem")]
            public sealed record OtherItem : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            [Asset("otherAsset")]
            public sealed record OtherAsset : IImage
            {
                [Invariant] public AssetBlob? Blob { get; init; }
            }
            """);
        var package = GeneratorHarness.CompileAssembly("Sample.Package", [other], $$"""
            using Aronia;
            using Other.Package;
            [assembly: ContentPackage("survey")]
            namespace Sample.Package;
            [Entry("surveyForm")]
            public sealed record SurveyForm : IEntry
            {
                [Title] public required string Name { get; init; }
                {{field}}
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package, other], """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(SurveyForm))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        var error = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0044", error.Id);
        var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("SurveyForm", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Package", message, StringComparison.Ordinal);
        Assert.Contains("ARN0020", message, StringComparison.Ordinal);
        Assert.Contains($"no {kind} type in the model is or implements 'Other.Package.Other", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_required_package_reference_without_a_target_is_an_error()
    {
        var package = GeneratorHarness.CompileAssembly("Sample.Package", """
            using Aronia;
            [assembly: ContentPackage("survey")]
            namespace Sample.Package;
            [Entry("surveyForm")]
            public sealed record SurveyForm : IEntry
            {
                [Title] public required string Name { get; init; }
                public required Ref<IPage> Page { get; init; }
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package], """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(SurveyForm))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        var error = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0044", error.Id);
        var message = error.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("SurveyForm", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Package", message, StringComparison.Ordinal);
        Assert.Contains("ARN0020", message, StringComparison.Ordinal);
        Assert.Contains("no content type in the model is or implements 'Aronia.IPage'", message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_optional_reference_in_a_sites_own_type_without_a_target_is_still_an_error()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public interface INothing : IEntry;
            [Entry("thing")]
            public sealed partial record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                public Ref<INothing>? Other { get; init; }
            }
            """);

        var error = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0020", error.Id);
        Assert.Contains("no content type in the model is or implements 'Sample.Model.INothing'", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_reference_to_an_abstract_base_still_names_it_in_the_manifest()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public abstract record Person : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            [Entry("author")] public sealed partial record Author : Person;
            [Entry("editor")] public sealed partial record Editor : Person;
            [Entry("article")]
            public sealed partial record Article : IEntry
            {
                [Title] public required string Heading { get; init; }
                public Ref<Person>? By { get; init; }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        var manifest = JsonNode.Parse(ManifestJson(run))!;
        var by = manifest["types"]!.AsArray().OfType<JsonObject>().Single(t => (string?)t["key"] == "article")["fields"]!.AsArray()
            .OfType<JsonObject>().Single(f => (string?)f["key"] == "by");
        Assert.Equal(["author", "editor"], by["targets"]!.AsArray().Select(t => (string?)t));
        Assert.Equal("Person", (string?)by["interface"]);
    }

    [Fact]
    public void A_sites_own_default_attribute_must_match_its_initializer()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(true)] public bool Flag { get; init; } = false;
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Contains("initializer doesn't match [Default", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_sites_own_constant_list_initializer_records_its_default_without_a_default_attribute()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                public IReadOnlyList<string> Tags { get; init; } = ["b", "c"];
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Contains("\"default\": [\"b\", \"c\"]", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_sites_own_default_attribute_must_match_a_constant_collection()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default("a")] public IReadOnlyList<string> Tags { get; init; } = ["b"];
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("initializer doesn't match [Default", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_sites_own_default_attribute_without_initializer_must_match_the_csharp_default()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default(true)] public bool Flag { get; init; }
                [Default(false)] public bool Off { get; init; }
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("without an initializer", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("Flag", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""
        using System;
        using System.Collections.Generic;
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Entry("thing")]
        public sealed record Thing : IEntry
        {
            [Title] public required string Name { get; init; }
            [Default((string[])null!)] public IReadOnlyList<string> Tags { get; init; } = [];
        }
        """)]
    [InlineData("""
        using System;
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("thing")]
        namespace Sample.Package;
        [Entry("thingEntry")]
        public sealed record ThingEntry : IEntry
        {
            [Title] public required string Name { get; init; }
            [Default((string[])null!)] public IReadOnlyList<string> Tags { get; init; } = [];
        }
        """)]
    public void A_null_default_array_is_an_error_not_a_crash(string source)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("null isn't a default", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public void A_default_attribute_that_doesnt_fit_the_field_is_refused()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("thing")]
            public sealed record Thing : IEntry
            {
                [Title] public required string Name { get; init; }
                [Default("not a bool")] public bool Flag { get; init; }
            }
            """);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0045");
        Assert.Contains("boolean field wants true or false", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }
}
