using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// A package's stored fields need defaults a new C# instance reliably has (docs/spec/04-schema.md#content-types-from-packages):
/// auto-properties in the package, no constructor or other initializer that can change them, and public containing types.
/// </summary>
public sealed class PackageStructureTests
{
    private const string Header = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("form")]
        namespace Sample.Package;
        """;

    private static GeneratorHarness.Run RunPackage(string declarations, params MetadataReference[] references) =>
        GeneratorHarness.RunGenerator(new ModelGenerator(), references, Header + "\n" + declarations);

    private static string PackageError(GeneratorHarness.Run run)
    {
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        return diagnostic.GetMessage(CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("""
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public string Name { get; init; } = "";
            public bool On { get; init; } = false;
            public FormEntry() { On = true; }
        }
        """, "FormEntry")]
    [InlineData("""
        [Component("formInput")]
        public sealed record FormInput : IComponent
        {
            public bool On { get; init; } = false;
            public FormInput() { On = true; }
        }
        """, "FormInput")]
    [InlineData("""
        public sealed record FormMeta
        {
            public bool On { get; init; } = false;
            public FormMeta() { On = true; }
        }
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public string Name { get; init; } = "";
            public FormMeta Meta { get; init; } = new();
        }
        """, "FormMeta")]
    public void A_package_refuses_a_parameterless_constructor_with_a_body(string declarations, string typeName)
    {
        var message = PackageError(RunPackage(declarations));
        Assert.Contains($"{typeName}.On", message, StringComparison.Ordinal);
        Assert.Contains("parameterless constructor has a body", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", message, StringComparison.Ordinal);
        Assert.Contains("remove it", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_refuses_a_parameterless_constructor_with_a_this_or_base_argument()
    {
        var thisMessage = PackageError(RunPackage("""
            [Entry("formEntry")]
            public sealed record FormEntry(bool On) : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public FormEntry() : this(true) { }
            }
            """));
        Assert.Contains("FormEntry.On", thisMessage, StringComparison.Ordinal);
        Assert.Contains("calls this(…)", thisMessage, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", thisMessage, StringComparison.Ordinal);

        var baseMessage = PackageError(RunPackage("""
            public abstract record BaseEntry : IEntry
            {
                public bool On { get; init; } = false;
            }
            [Entry("formEntry")]
            public sealed record FormEntry : BaseEntry
            {
                [Title] public string Name { get; init; } = "";
                public FormEntry() : base() { }
            }
            """));
        Assert.Contains("FormEntry.On", baseMessage, StringComparison.Ordinal);
        Assert.Contains("calls base(…)", baseMessage, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", baseMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            private bool _on = true;
            [Title] public string Name { get; init; } = "";
            public bool On { get => _on; init => _on = value; }
        }
        """, "FormEntry")]
    [InlineData("""
        [Component("formInput")]
        public sealed record FormInput : IComponent
        {
            private bool _on = true;
            public bool On { get => _on; init => _on = value; }
        }
        """, "FormInput")]
    [InlineData("""
        public sealed record FormMeta
        {
            private bool _on = true;
            public bool On { get => _on; init => _on = value; }
        }
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public string Name { get; init; } = "";
            public FormMeta Meta { get; init; } = new();
        }
        """, "FormMeta")]
    [InlineData("""
        [Entry("formEntry")]
        public sealed partial record FormEntry : IEntry
        {
            private bool _on = true;
            [Title] public string Name { get; init; } = "";
            public partial bool On { get; init; }
            public partial bool On { get => _on; init => _on = value; }
        }
        """, "FormEntry")]
    public void A_package_refuses_an_accessor_over_a_backing_field_including_partial_properties(string declarations, string typeName)
    {
        var message = PackageError(RunPackage(declarations));
        Assert.Contains($"{typeName}.On", message, StringComparison.Ordinal);
        Assert.Contains("auto-property", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public override bool On { get; init; } = true;", "")]
    [InlineData("public override bool On { get; init; } = false;", "[Default(true)]")]
    [InlineData("public new bool On { get; init; } = true;", "")]
    [InlineData("public new bool On { get; init; } = false;", "[Default(true)]")]
    public void A_package_refuses_a_redeclared_field_even_with_a_default_attribute_on_it(string member, string attribute)
    {
        var message = PackageError(RunPackage($$"""
            public abstract record BaseEntry : IEntry
            {
                public virtual bool On { get; init; } = false;
                [Title] public string Name { get; init; } = "";
            }
            [Entry("formEntry")]
            public sealed record FormEntry : BaseEntry
            {
                {{attribute}} {{member}}
            }
            """));
        Assert.Contains("FormEntry.On", message, StringComparison.Ordinal);
        Assert.Contains("redeclared from base type", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_refuses_a_field_inherited_from_a_base_type_in_another_assembly()
    {
        var external = GeneratorHarness.CompileAssembly("External.Base", """
            using Aronia;
            namespace External.Base;
            public abstract record BaseForm : IEntry
            {
                public bool On { get; init; } = true;
            }
            """);
        var run = RunPackage("""
            using External.Base;
            [Entry("formEntry")]
            public sealed record FormEntry : BaseForm
            {
                [Title] public string Name { get; init; } = "";
            }
            """, external);
        var message = PackageError(run);
        Assert.Contains("FormEntry.On", message, StringComparison.Ordinal);
        Assert.Contains("External.Base", message, StringComparison.Ordinal);
        Assert.Contains("inherited from base type", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_checks_the_whole_base_chain_for_constructors_and_initializers()
    {
        var constructor = PackageError(RunPackage("""
            public abstract record BaseEntry : IEntry
            {
                public bool On { get; init; } = false;
                protected BaseEntry() { On = true; }
            }
            [Entry("formEntry")]
            public sealed record FormEntry : BaseEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            """));
        Assert.Contains("BaseEntry()", constructor, StringComparison.Ordinal);
        Assert.Contains("FormEntry.On", constructor, StringComparison.Ordinal);
        Assert.Contains("parameterless constructor has a body", constructor, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", constructor, StringComparison.Ordinal);

        var initializer = PackageError(RunPackage("""
            public abstract record BaseEntry : IEntry
            {
                public bool On { get; init; } = true;
            }
            [Entry("formEntry")]
            public sealed record FormEntry : BaseEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            """));
        Assert.Contains("BaseEntry.On", initializer, StringComparison.Ordinal);
        Assert.Contains("initializer", initializer, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", initializer, StringComparison.Ordinal);
    }

    [Fact]
    public void A_computed_value_is_nothing_stored_and_stays_allowed_in_a_package()
    {
        var run = RunPackage("""
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                private bool _on = true;
                [Title] public string Name { get; init; } = "";
                [Computed] public bool On => _on;
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
    }

    [Theory]
    [InlineData("public required bool On { get; init; }")]
    [InlineData("public required bool On { get; init; } = false;")]
    public void A_required_package_field_whose_new_instance_has_its_value_is_allowed(string member)
    {
        var run = RunPackage($$"""
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public required string Name { get; init; }
                {{member}}
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
    }

    [Fact]
    public void A_package_refuses_sets_required_members_a_nonconstant_field_initializer_and_a_record_copy_constructor()
    {
        var setsRequired = PackageError(RunPackage("""
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public required string Name { get; init; } = "";
                public bool On { get; init; } = false;
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
                public FormEntry() { }
            }
            """));
        Assert.Contains("SetsRequiredMembers", setsRequired, StringComparison.Ordinal);
        Assert.Contains("FormEntry.On", setsRequired, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", setsRequired, StringComparison.Ordinal);

        var initializer = PackageError(RunPackage("""
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                private static bool DefaultOn = true;
                [Title] public string Name { get; init; } = "";
                public bool On { get; init; } = DefaultOn;
            }
            """));
        Assert.Contains("FormEntry.On", initializer, StringComparison.Ordinal);
        Assert.Contains("initializer", initializer, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", initializer, StringComparison.Ordinal);

        var copy = PackageError(RunPackage("""
            [Entry("formEntry")]
            public record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public bool On { get; init; } = false;
                protected FormEntry(FormEntry original) { On = !original.On; }
            }
            """));
        Assert.Contains("FormEntry()", copy, StringComparison.Ordinal);
        Assert.Contains("copy constructor", copy, StringComparison.Ordinal);
        Assert.Contains("FormEntry.On", copy, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", copy, StringComparison.Ordinal);
    }

    [Fact]
    public void Site_types_keep_their_existing_default_behaviour()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Entry("siteEntry")]
            public sealed record SiteEntry : IEntry
            {
                private bool _on = true;
                [Title] public required string Name { get; init; }
                public bool On { get; set; } = false;
                public SiteEntry() { On = true; }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Contains("\"default\": false", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""
        [Entry("formEntry")]
        internal sealed record FormEntry : IEntry
        {
            [Title] public string Name { get; init; } = "";
        }
        """, "FormEntry")]
    [InlineData("""
        internal static class Container
        {
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
            }
        }
        """, "FormEntry")]
    [InlineData("""
        internal static class Container
        {
            public enum FormKind { Plain = 0 }
        }
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public string Name { get; init; } = "";
            public Container.FormKind Kind { get; init; }
        }
        """, "FormKind")]
    [InlineData("""
        internal static class Container
        {
            public sealed record FormMeta { public bool? On { get; init; } }
        }
        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title] public string Name { get; init; } = "";
            public Container.FormMeta? Meta { get; init; }
        }
        """, "FormMeta")]
    public void A_package_refuses_a_type_whose_containing_type_isnt_public(string declarations, string typeName)
    {
        var run = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), Header + "\n" + declarations);
        var message = PackageError(run);
        Assert.Contains(typeName, message, StringComparison.Ordinal);
        Assert.Contains("isn't public", message, StringComparison.Ordinal);
        Assert.Contains("Sample.Model", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_allows_get_only_helpers_and_explicit_interface_properties_and_the_site_reads_them()
    {
        var package = """
            public interface ILabelled { string Label { get; } }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry, ILabelled
            {
                [Title] public string Name { get; init; } = "";
                public string Label => Name;
                string ILabelled.Label => Name;
            }
            """;
        var run = RunPackage(package);
        Assert.Empty(run.GeneratorDiagnostics);

        var compiled = GeneratorHarness.CompileAssemblyImage("Package.Structure", Header + "\n" + package);
        const string site = """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormEntry))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """;
        foreach (var reference in new[] { compiled.Reference, compiled.CompilationReference })
        {
            var siteRun = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
            Assert.DoesNotContain(siteRun.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(siteRun.CompileErrors);
            var manifest = JsonNode.Parse(siteRun.Source("aronia.schema.g.cs")
                .Split("\"\"\"\"")[1])!.AsObject();
            var type = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "formEntry")!;
            Assert.Equal(["name"], type["fields"]!.AsArray().Select(f => (string?)f!["key"]));
        }
    }

    [Fact]
    public void A_package_compilation_reference_does_not_ask_this_compilation_for_other_syntax()
    {
        var package = """
            using Aronia;
            [assembly: ContentPackage("form")]
            namespace Sample.Package;
            [Page("formPage")]
            public sealed record FormPage : IPage<FormPage>
            {
                public static RoutePattern<FormPage> Route { get; } = RoutePattern.For<FormPage>().Slug();
                public static StartingContent<FormPage> StartingContent { get; } = StartingContent.For<FormPage>();
                [Title] public string Name { get; init; } = "";
            }
            """;
        var compiled = GeneratorHarness.CompileAssemblyImage("Package.Compilation", package);
        const string site = """
            using Aronia;
            using Sample.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormPage))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """;
        var emitted = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.Reference], site);
        var reference = GeneratorHarness.RunGenerator(new ModelGenerator(), [compiled.CompilationReference], site);
        Assert.Empty(emitted.CompileErrors);
        Assert.Empty(reference.CompileErrors);
        Assert.Equal(
            emitted.GeneratorDiagnostics.Select(d => (d.Id, d.GetMessage(CultureInfo.InvariantCulture))).Order(),
            reference.GeneratorDiagnostics.Select(d => (d.Id, d.GetMessage(CultureInfo.InvariantCulture))).Order());
    }

    [Fact]
    public void A_content_model_without_include_or_with_a_non_package_type_reports_arn0043()
    {
        var missing = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            [ContentModel] public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);
        Assert.Contains(missing.GeneratorDiagnostics, d => d.Id == "ARN0043" &&
            d.GetMessage(CultureInfo.InvariantCulture).Contains("Include", StringComparison.Ordinal));

        var array = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using Aronia;
            namespace Sample.Model;
            [ContentModel(Include = typeof(string[]))] public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);
        Assert.Contains(array.GeneratorDiagnostics, d => d.Id == "ARN0043" &&
            d.GetMessage(CultureInfo.InvariantCulture).Contains("string[]", StringComparison.Ordinal));
        Assert.Empty(array.CompileErrors);
    }
}
