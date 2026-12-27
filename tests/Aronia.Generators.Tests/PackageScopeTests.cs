using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// The scope of a package's types (docs/spec/04-schema.md#content-types-from-packages): what is checked in the
/// package's build and a site, what out-of-scope public types may do, and that Aronia's rules are found by contract
/// symbol rather than the assembly name.
/// </summary>
public sealed class PackageScopeTests
{
    private const string PackageHeader = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("form")]
        namespace Sample.Package;
        """;

    private const string SiteHeader = """
        using Aronia;
        using Sample.Package;
        namespace Sample.Model;
        [ContentModel(Include = typeof({0}))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private static string SiteFor(string typeName) => string.Format(CultureInfo.InvariantCulture, SiteHeader, typeName);

    private static JsonObject Manifest(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        var start = source.IndexOf("\"\"\"\"", StringComparison.Ordinal);
        var end = source.IndexOf("\"\"\"\"", start + 4, StringComparison.Ordinal);
        return JsonNode.Parse(source[(start + 4)..end])!.AsObject();
    }

    private static void AssertNoErrors(GeneratorHarness.Run run, string label)
    {
        Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
        Assert.Empty(run.CompileErrors);
    }

    [Fact]
    public void Out_of_scope_public_types_in_a_package_build_without_diagnostics()
    {
        var source = PackageHeader + """
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
            }

            public sealed class FormOptions
            {
                public string? Title { get; init; }
                public Dictionary<string, string> Values { get; init; } = new();
                public System.Text.Json.Nodes.JsonObject Extra { get; init; } = new();
            }

            public sealed record FormSubmitted(string Id, DateTimeOffset At);

            public sealed class FormMarker : Attribute;

            public sealed class FormList : List<string>;

            public sealed class FormException : Exception;
            """;
        foreach (var assemblyName in new[] { "Acme.Package", "Aronia.Package" })
        {
            var package = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), source);
            Assert.Empty(package.GeneratorDiagnostics);
            Assert.Empty(package.CompileErrors);

            var compiled = GeneratorHarness.CompileAssemblyImage(assemblyName, source);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var site = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteFor("FormEntry"));
                AssertNoErrors(site, $"{assemblyName} ({kind})");
                Assert.Contains("formEntry", site.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("FormOptions", "public sealed record FormOptions\r\n{\r\n    public string? Label { get; init; }\r\n}",
        "public FormOptions Options { get; init; } = new();")]
    [InlineData("FormMode", "public enum FormMode { Plain = 0, Fancy = 1 }",
        "public FormMode Mode { get; init; }")]
    public void A_site_field_using_a_package_type_outside_its_scope_reports_the_type_and_package(string typeName, string definition, string field)
    {
        var packageSource = PackageHeader + $$"""
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            {{definition}}
            """;
        var site = SiteFor("FormEntry") + $$"""
            [Component("siteInput")]
            public sealed partial record SiteInput : IComponent
            {
                {{field}}
            }
            """;
        foreach (var assemblyName in new[] { "Acme.Package", "Aronia.Package" })
        {
            var package = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), packageSource);
            Assert.Empty(package.GeneratorDiagnostics);
            var compiled = GeneratorHarness.CompileAssemblyImage(assemblyName, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
                var message = error.GetMessage(CultureInfo.InvariantCulture);
                Assert.Contains(typeName, message, StringComparison.Ordinal);
                Assert.Contains(assemblyName, message, StringComparison.Ordinal);
                Assert.Contains("outside the package's model scope", message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void A_site_can_use_a_package_type_reachable_from_a_package_content_field()
    {
        var packageSource = PackageHeader + """
            public sealed record FormMeta
            {
                [Default(true)] public bool Public { get; init; } = true;
                public string? Source { get; init; }
            }
            public enum FormMode { Plain = 0, Fancy = 1 }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public FormMeta Meta { get; init; } = new();
                [Default(FormMode.Fancy)] public FormMode Mode { get; init; } = FormMode.Fancy;
            }
            """;
        var site = SiteFor("FormEntry") + """
            [Component("siteInput")]
            public sealed partial record SiteInput : IComponent
            {
                public FormMeta Meta { get; init; } = new();
                public FormMode Mode { get; init; }
            }
            """;
        foreach (var assemblyName in new[] { "Acme.Package", "Aronia.Package" })
        {
            var package = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), packageSource);
            Assert.Empty(package.GeneratorDiagnostics);
            var compiled = GeneratorHarness.CompileAssemblyImage(assemblyName, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                AssertNoErrors(run, $"{assemblyName} ({kind})");
                Assert.Contains("\"name\": \"FormMeta\"", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
                Assert.Contains("\"default\": true", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void A_component_and_plain_object_nested_in_an_interface_are_read_and_keep_their_defaults()
    {
        var packageSource = PackageHeader + """
            public interface IFormHolder
            {
                public sealed record NestedMeta
                {
                    [Default(true)] public bool Public { get; init; } = true;
                    public string? Source { get; init; }
                }

                [Component("formNestedInput")]
                public sealed record NestedInput : IComponent
                {
                    public RequiredText Value { get; init; } = new();
                    public NestedMeta Meta { get; init; } = new();
                }
            }

            public sealed record RequiredText
            {
                public string Text { get; init; } = "";
            }

            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Component<IFormHolder.NestedInput>? Input { get; init; }
            }
            """;
        foreach (var assemblyName in new[] { "Acme.Package", "Aronia.Package" })
        {
            var package = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), packageSource);
            Assert.Empty(package.GeneratorDiagnostics);
            var compiled = GeneratorHarness.CompileAssemblyImage(assemblyName, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteFor("FormEntry"));
                AssertNoErrors(run, $"{assemblyName} ({kind})");
                var manifest = Manifest(run);
                Assert.Contains(manifest["types"]!.AsArray(), t => (string?)t!["key"] == "formNestedInput");
                Assert.Contains(manifest["objects"]!.AsArray(), o => (string?)o!["name"] == "NestedMeta");
                Assert.Contains(manifest["objects"]!.AsArray(), o => (string?)o!["name"] == "RequiredText");
            }
        }
    }

    [Fact]
    public void A_plain_object_nested_in_an_interface_with_a_wrong_default_is_refused_in_the_package_build()
    {
        var packageSource = PackageHeader + """
            public interface IFormHolder
            {
                public sealed record NestedMeta
                {
                    public bool Public { get; init; } = true;
                }
            }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public IFormHolder.NestedMeta Meta { get; init; } = new();
            }
            """;
        foreach (var assemblyName in new[] { "Acme.Package", "Aronia.Package" })
        {
            var package = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), packageSource);
            var error = Assert.Single(package.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
            var message = error.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("NestedMeta", message, StringComparison.Ordinal);
            Assert.Contains("Public", message, StringComparison.Ordinal);
            Assert.Contains("match the default the site records", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_generic_base_record_is_checked_and_a_site_type_can_derive_from_it()
    {
        var badSource = PackageHeader + """
            public abstract record FormBase<T> : IComponent
            {
                public bool On { get; init; } = true;
            }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Component<FormBase<string>>? Input { get; init; }
            }
            """;
        var bad = GeneratorHarness.RunGeneratorInAssembly("Aronia.Forms", new ModelGenerator(), badSource);
        var error = Assert.Single(bad.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
        var message = error.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("FormBase", message, StringComparison.Ordinal);
        Assert.Contains("On", message, StringComparison.Ordinal);
        Assert.Contains("match the default the site records", message, StringComparison.Ordinal);

        var goodSource = PackageHeader + """
            public abstract record FormBase<T> : IComponent
            {
                [Default(true)] public bool On { get; init; } = true;
            }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Component<FormBase<string>>? Input { get; init; }
            }
            """;
        var good = GeneratorHarness.RunGeneratorInAssembly("Aronia.Forms", new ModelGenerator(), goodSource);
        Assert.Empty(good.GeneratorDiagnostics);
        var compiled = GeneratorHarness.CompileAssemblyImage("Aronia.Forms", goodSource);
        var site = SiteFor("FormEntry") + """
            [Component("siteInput")]
            public sealed record SiteInput : FormBase<string>, IComponent
            {
                public string Name { get; init; } = "";
            }
            """;
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
            AssertNoErrors(run, kind);
            var manifest = Manifest(run);
            var input = manifest["types"]!.AsArray().Single(t => (string?)t!["key"] == "siteInput")!;
            Assert.Contains(input["fields"]!.AsArray(), f => (string?)f!["key"] == "on" && (bool?)f!["default"] == true);
        }
    }

    [Fact]
    public void A_generic_content_type_and_one_nested_in_a_generic_type_are_refused_with_a_diagnostic()
    {
        var sources = new[]
        {
            PackageHeader + """
                [Component("formGeneric")]
                public sealed record FormGeneric<T> : IComponent
                {
                    public string Text { get; init; } = "";
                }
                """,
            PackageHeader + """
                public sealed class FormContainer<T>
                {
                    [Component("formInner")]
                    public sealed record Inner : IComponent
                    {
                        public string Text { get; init; } = "";
                    }
                }
                """,
        };
        foreach (var source in sources)
        {
            foreach (var assemblyName in new[] { "Acme.Package", "Aronia.Package" })
            {
                var package = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), source);
                Assert.Contains(package.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error &&
                    d.GetMessage(CultureInfo.InvariantCulture).Contains("generic", StringComparison.OrdinalIgnoreCase));
                Assert.Empty(package.CompileErrors);
            }
        }
    }

    [Fact]
    public void A_package_named_like_aronia_is_still_checked()
    {
        var source = PackageHeader + """
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                private bool _on = true;
                [Title] public string Name { get; init; } = "";
                public bool On { get => _on; init => _on = value; }
                public FormEntry() { }
            }
            """;
        var package = GeneratorHarness.RunGeneratorInAssembly("Aronia.Forms", new ModelGenerator(), source);
        var messages = package.GeneratorDiagnostics.Where(d => d.Id == "ARN0044")
            .Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
        Assert.Contains(messages, m => m.Contains("FormEntry.On", StringComparison.Ordinal) && m.Contains("auto-property", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("FormEntry", StringComparison.Ordinal) && m.Contains("static factory method", StringComparison.Ordinal));

        var raw = PackageHeader + """
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public string? Internal { get; internal init; }
            }
            """;
        var compiled = GeneratorHarness.CompileAssemblyImage("Aronia.Forms", raw);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var site = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteFor("FormEntry"));
            var error = Assert.Single(site.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
            var message = error.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("Aronia.Forms", message, StringComparison.Ordinal);
            Assert.Contains("FormEntry.Internal", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_package_singleton_with_a_retired_key_warns_in_both_builds()
    {
        var source = PackageHeader + """
            [Entry("formSettings")]
            [Singleton(Key = "handle")]
            public sealed record FormSettings : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Retired] public required string Handle { get; init; }
            }
            """;
        var package = GeneratorHarness.RunGeneratorInAssembly("Acme.Forms", new ModelGenerator(), source);
        var warning = Assert.Single(package.GeneratorDiagnostics, d => d.Id == "ARN0040");
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains("FormSettings", warning.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var compiled = GeneratorHarness.CompileAssemblyImage("Acme.Forms", source);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var site = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteFor("FormSettings"));
            Assert.DoesNotContain(site.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            var siteWarning = Assert.Single(site.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Warning && d.GetMessage(CultureInfo.InvariantCulture).Contains("ARN0040", StringComparison.Ordinal));
            var message = siteWarning.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("FormSettings", message, StringComparison.Ordinal);
            Assert.Contains("Acme.Forms", message, StringComparison.Ordinal);
            _ = kind;
        }
    }

    [Fact]
    public void A_packages_arn0023_warning_names_the_package_in_the_site()
    {
        var source = PackageHeader + """
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public System.Text.Json.JsonElement? Extra { get; init; }
            }
            """;
        var package = GeneratorHarness.RunGeneratorInAssembly("Acme.Forms", new ModelGenerator(), source);
        Assert.Contains(package.GeneratorDiagnostics, d => d.Id == "ARN0023" && d.Severity == DiagnosticSeverity.Warning &&
            d.GetMessage(CultureInfo.InvariantCulture).Contains("Acme.Forms", StringComparison.Ordinal));
        var compiled = GeneratorHarness.CompileAssemblyImage("Acme.Forms", source);
        foreach (var (kind, reference) in compiled.AllReferences())
        {
            var site = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteFor("FormEntry"));
            var warning = Assert.Single(site.GeneratorDiagnostics, d => d.Id == "ARN0023");
            Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
            var message = warning.GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains("Extra", message, StringComparison.Ordinal);
            Assert.Contains("Acme.Forms", message, StringComparison.Ordinal);
            _ = kind;
        }
    }

    [Fact]
    public void A_package_that_declares_its_own_content_model_gets_a_clear_diagnostic()
    {
        var source = PackageHeader + """
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            public sealed partial class PackageModel : IContentModel;
            """;
        var run = GeneratorHarness.RunGeneratorAllowingCompileErrors(new ModelGenerator(), source);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
        var message = error.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("PackageModel", message, StringComparison.Ordinal);
        Assert.Contains("content model", message, StringComparison.Ordinal);
        Assert.Contains("ContentModel(Include", message, StringComparison.Ordinal);
    }
}
