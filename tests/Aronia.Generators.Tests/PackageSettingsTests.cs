using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// What a site can adjust about a package's types (docs/spec/04-schema.md#content-types-from-packages): which sites
/// allow them, which component types it leaves out, and the labels the package ships. Every rule is read from an
/// emitted assembly, a metadata-only one and ToMetadataReference(), with an Acme.* and an Aronia.* package.
/// </summary>
public sealed class PackageSettingsTests
{
    private static readonly string[] PackageNames = ["Acme.Forms", "Aronia.Forms"];

    private static string PackageSource(string assemblyName) => $$"""
        using System.Collections.Generic;
        using Aronia;

        [assembly: ContentPackage("form")]

        namespace {{NamespaceOf(assemblyName)}};

        public interface IInput : IComponent;

        [Component("formText")]
        public sealed record TextInput : IInput
        {
            public required string Prompt { get; init; }
        }

        [Component("formEmail")]
        public sealed record EmailInput : IInput
        {
            public required string Address { get; init; }
        }

        [Entry("formEntry")]
        public sealed record FormEntry : IEntry
        {
            [Title]
            public required string Name { get; init; }

            public Components<IInput> Inputs { get; init; } = [];
        }
        """;

    private static string NamespaceOf(string assemblyName) => "Sample." + assemblyName.Split('.')[^1];

    private static string SiteSource(string assemblyName, string attributes, string declarations = "") => $$"""
        using System;
        using Aronia;
        using {{NamespaceOf(assemblyName)}};

        namespace Sample.Model;

        [ContentModel(Include = typeof(IInput))]{{attributes}}
        public sealed partial class PackageModel : IContentModel;

        [Site("main", "en")] public sealed partial class MainSite : ISite;
        [Site("docs", "en")] public sealed partial class DocsSite : ISite;
        {{declarations}}
        """;

    private static JsonObject Manifest(GeneratorHarness.Run run)
    {
        var source = run.Source("aronia.schema.g.cs");
        var start = source.IndexOf("\"\"\"\"", StringComparison.Ordinal);
        var end = source.IndexOf("\"\"\"\"", start + 4, StringComparison.Ordinal);
        return JsonNode.Parse(source[(start + 4)..end])!.AsObject();
    }

    private static void AssertNoErrors(GeneratorHarness.Run run, string label)
    {
        Assert.True(run.GeneratorDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error), label + ": " +
            string.Join("; ", run.GeneratorDiagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture))));
        Assert.Empty(run.CompileErrors);
    }

    private static string SingleError(GeneratorHarness.Run run, string id)
    {
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == id && d.Severity == DiagnosticSeverity.Error);
        return diagnostic.GetMessage(CultureInfo.InvariantCulture);
    }

    private static GeneratorHarness.CompiledAssembly BuildPackage(string assemblyName)
    {
        var source = PackageSource(assemblyName);
        var build = GeneratorHarness.RunGeneratorInAssembly(assemblyName, new ModelGenerator(), source);
        AssertNoErrors(build, $"{assemblyName} package");
        return GeneratorHarness.CompileAssemblyImage(assemblyName, source);
    }

    [Fact]
    public void Allowed_in_on_the_model_limits_the_package_type_to_the_named_sites_in_every_reference_kind()
    {
        foreach (var name in PackageNames)
        {
            var package = BuildPackage(name);
            foreach (var (kind, reference) in package.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference],
                    SiteSource(name, "\n[AllowedIn(typeof(FormEntry), typeof(MainSite))]"));
                AssertNoErrors(run, $"{name} ({kind})");
                var types = Manifest(run)["types"]!.AsArray();
                var form = types.Single(t => (string?)t!["key"] == "formEntry")!;
                Assert.Equal(["main"], form["allowedSites"]!.AsArray().Select(s => (string?)s));
                Assert.Null(types.Single(t => (string?)t!["key"] == "formText")!["allowedSites"]);
                Assert.Null(types.Single(t => (string?)t!["key"] == "formEmail")!["allowedSites"]);
            }
        }
    }

    [Fact]
    public void A_type_named_twice_unions_and_deduplicates_its_sites()
    {
        foreach (var name in PackageNames)
        {
            var package = BuildPackage(name);
            foreach (var (kind, reference) in package.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference],
                    SiteSource(name, "\n[AllowedIn(typeof(FormEntry), typeof(MainSite))]\n[AllowedIn(typeof(FormEntry), typeof(MainSite), typeof(DocsSite))]"));
                AssertNoErrors(run, $"{name} ({kind})");
                var form = Manifest(run)["types"]!.AsArray().Single(t => (string?)t!["key"] == "formEntry")!;
                Assert.Equal(["docs", "main"], form["allowedSites"]!.AsArray().Select(s => (string?)s));
                _ = kind;
            }
        }
    }

    [Theory]
    [InlineData("[AllowedIn(typeof(TextInput), typeof(MainSite))]", "component")]
    [InlineData("[AllowedIn(typeof(FormEntry))]", "no site")]
    [InlineData("[AllowedIn(typeof(FormEntry), typeof(NotASite))]", "isn't a site")]
    [InlineData("[AllowedIn(typeof(OwnEntry), typeof(MainSite))]", "isn't a content package")]
    public void Allowed_in_refuses_what_doesnt_apply(string attribute, string expected)
    {
        const string declarations = """
            [Entry("ownEntry")] public sealed record OwnEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            public sealed class NotASite;
            """;
        var name = PackageNames[0];
        var package = BuildPackage(name);
        foreach (var (kind, reference) in package.AllReferences())
        {
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteSource(name, "\n" + attribute, declarations));
            var message = SingleError(run, "ARN0048");
            Assert.Contains(expected == "isn't a content package" ? "content package" : expected, message, StringComparison.Ordinal);
            Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
            _ = kind;
        }
    }

    [Fact]
    public void Allowed_in_refuses_a_package_type_the_model_does_not_include()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var other = GeneratorHarness.CompileAssembly("Acme.Other", """
            using Aronia;
            [assembly: ContentPackage("other")]
            namespace Sample.Other;
            [Entry("otherEntry")] public sealed record OtherEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            """);
        foreach (var (kind, reference) in package.AllReferences())
        {
            var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference, other], """
                using Aronia;
                using Sample.Other;
                namespace Sample.Model;
                [ContentModel(Include = typeof(Sample.Forms.IInput))]
                [AllowedIn(typeof(OtherEntry), typeof(MainSite))]
                public sealed partial class PackageModel : IContentModel;
                [Site("main", "en")] public sealed partial class MainSite : ISite;
                """);
            var message = SingleError(run, "ARN0048");
            Assert.Contains("isn't included", message, StringComparison.Ordinal);
            _ = kind;
        }
    }

    [Fact]
    public void Except_leaves_a_component_type_out_and_updates_an_interface_field_in_every_reference_kind()
    {
        foreach (var name in PackageNames)
        {
            var package = BuildPackage(name);
            foreach (var (kind, reference) in package.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference],
                    SiteSource(name, "", "").Replace("[ContentModel(Include = typeof(IInput))]", "[ContentModel(Include = typeof(IInput), Except = [typeof(EmailInput)])]", StringComparison.Ordinal));
                AssertNoErrors(run, $"{name} ({kind})");
                var manifest = Manifest(run);
                var types = manifest["types"]!.AsArray();
                Assert.DoesNotContain(types, t => (string?)t!["key"] == "formEmail");
                Assert.Contains(types, t => (string?)t!["key"] == "formText");
                var inputs = types.Single(t => (string?)t!["key"] == "formEntry")!["fields"]!.AsArray()
                    .Single(f => (string?)f!["key"] == "inputs")!;
                Assert.Equal(["formText"], inputs["components"]!.AsArray().Select(c => (string?)c));
                _ = kind;
            }
        }
    }

    [Fact]
    public void Except_refuses_a_component_type_a_field_names_directly()
    {
        foreach (var name in PackageNames)
        {
            var packageSource = $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(name)}};
                [Component("formEmail")] public sealed record EmailInput : IComponent
                {
                    public required string Address { get; init; }
                }
                [Entry("formEntry")] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                    public Components<EmailInput> Inputs { get; init; } = [];
                }
                """;
            var built = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            AssertNoErrors(built, name + " package");
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], $$"""
                    using Aronia;
                    using {{NamespaceOf(name)}};
                    namespace Sample.Model;
                    [ContentModel(Include = typeof(EmailInput), Except = [typeof(EmailInput)])]
                    public sealed partial class PackageModel : IContentModel;
                    [Site("main", "en")] public sealed partial class MainSite : ISite;
                    """);
                var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0048" && d.Severity == DiagnosticSeverity.Error);
                var message = error.GetMessage(CultureInfo.InvariantCulture);
                Assert.Contains("FormEntry.Inputs", message, StringComparison.Ordinal);
                Assert.Contains("EmailInput", message, StringComparison.Ordinal);
                Assert.Contains("directly", message, StringComparison.Ordinal);
                Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0006");
                _ = kind;
            }
        }
    }

    [Fact]
    public void Leaving_out_every_implementer_of_an_interface_field_asks_for_what_to_do()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference],
            SiteSource(name, "", "").Replace("[ContentModel(Include = typeof(IInput))]",
                "[ContentModel(Include = typeof(IInput), Except = [typeof(TextInput), typeof(EmailInput)])]", StringComparison.Ordinal));
        var message = SingleError(run, "ARN0048");
        Assert.Contains("FormEntry.Inputs", message, StringComparison.Ordinal);
        Assert.Contains("IInput", message, StringComparison.Ordinal);
        Assert.Contains("component type", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Except_refuses_an_entry_type_and_a_type_from_no_package()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference], """
            using Aronia;
            using Sample.Forms;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormEntry), Except = [typeof(FormEntry)])]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("ownEntry")] public sealed record OwnEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            """);
        var message = SingleError(run, "ARN0048");
        Assert.Contains("entry type", message, StringComparison.Ordinal);
        Assert.Contains("only component types", message, StringComparison.Ordinal);

        var run2 = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference], """
            using Aronia;
            using Sample.Forms;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormEntry), Except = [typeof(OwnEntry)])]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("ownEntry")] public sealed record OwnEntry : IEntry
            {
                [Title] public required string Name { get; init; }
            }
            """);
        var message2 = SingleError(run2, "ARN0048");
        Assert.Contains("isn't a content package", message2, StringComparison.Ordinal);
    }

    [Fact]
    public void Except_refuses_a_type_from_a_package_the_model_does_not_include_and_twice_names_the_same_type_once()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var other = GeneratorHarness.CompileAssembly("Acme.Other", """
            using Aronia;
            [assembly: ContentPackage("other")]
            namespace Sample.Other;
            [Component("otherInput")] public sealed record OtherInput : IComponent
            {
                public required string Text { get; init; }
            }
            """);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference, other], """
            using Aronia;
            using Sample.Forms;
            namespace Sample.Model;
            [ContentModel(Include = typeof(FormEntry), Except = [typeof(Sample.Other.OtherInput)])]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);
        Assert.Contains("isn't included", SingleError(run, "ARN0048"), StringComparison.Ordinal);

        var ok = GeneratorHarness.RunGenerator(new ModelGenerator(), [package.Reference],
            SiteSource(name, "", "").Replace("[ContentModel(Include = typeof(IInput))]",
                "[ContentModel(Include = typeof(IInput), Except = [typeof(EmailInput), typeof(EmailInput)])]", StringComparison.Ordinal));
        AssertNoErrors(ok, "duplicate Except");
    }

    [Fact]
    public void Two_packages_one_whose_field_accepts_the_others_component_updates_the_list()
    {
        foreach (var (firstName, secondName) in new[] { ("Acme.Forms", "Acme.Extra"), ("Aronia.Forms", "Aronia.Extra") })
        {
            var firstSource = $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(firstName)}};
                public interface IInput : IComponent;
                [Component("formText")] public sealed record TextInput : IInput
                {
                    public required string Prompt { get; init; }
                }
                [Entry("formEntry")] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                    public Components<IInput> Inputs { get; init; } = [];
                }
                """;
            var secondSource = $$"""
                using Aronia;
                using {{NamespaceOf(firstName)}};
                [assembly: ContentPackage("extra")]
                namespace {{NamespaceOf(secondName)}};
                [Component("extraInput")] public sealed record ExtraInput : IInput
                {
                    public required string Extra { get; init; }
                }
                """;
            var first = GeneratorHarness.CompileAssemblyImage(firstName, firstSource);
            var second = GeneratorHarness.CompileAssemblyImage(secondName, [first.Reference], secondSource);
            foreach (var (firstKind, firstReference) in first.AllReferences())
            {
                foreach (var (secondKind, secondReference) in second.AllReferences())
                {
                    var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [firstReference, secondReference], $$"""
                        using Aronia;
                        using {{NamespaceOf(firstName)}};
                        using {{NamespaceOf(secondName)}};
                        namespace Sample.Model;
                        [ContentModel(Include = typeof(FormEntry))]
                        [ContentModel(Include = typeof(ExtraInput), Except = [typeof(ExtraInput)])]
                        public sealed partial class PackageModel : IContentModel;
                        [Site("main", "en")] public sealed partial class MainSite : ISite;
                        """);
                    AssertNoErrors(run, $"{firstName} ({firstKind}, {secondKind})");
                    var inputs = Manifest(run)["types"]!.AsArray().Single(t => (string?)t!["key"] == "formEntry")!["fields"]!.AsArray()
                        .Single(f => (string?)f!["key"] == "inputs")!;
                    Assert.Equal(["formText"], inputs["components"]!.AsArray().Select(c => (string?)c));
                }
            }
        }
    }

    [Fact]
    public void A_package_build_refuses_a_visibility_group()
    {
        var source = PackageSource(PackageNames[0]).Replace("using Aronia;", "using Aronia;\n[assembly: VisibilityGroup(\"members\")]", StringComparison.Ordinal);
        var run = GeneratorHarness.RunGeneratorInAssembly(PackageNames[0], new ModelGenerator(), source);
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
        var message = error.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("VisibilityGroup", message, StringComparison.Ordinal);
        Assert.Contains("can't declare visibility groups", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_package_build_refuses_a_label_for_a_key_the_package_does_not_have()
    {
        var files = new (string Path, string Text)[] { ("/package/Labels.nb.resx", """
            <root>
              <data name="formEntry.nope"><value>x</value></data>
            </root>
            """) };
        var run = GeneratorHarness.RunGeneratorInAssembly(PackageNames[0], new ModelGenerator(), files, PackageSource(PackageNames[0]));
        var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0031" && d.Severity == DiagnosticSeverity.Error);
        var message = error.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("formEntry.nope", message, StringComparison.Ordinal);
        Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
    }

    [Fact]
    public void The_site_merges_package_labels_and_its_own_win_key_by_key_and_language()
    {
        foreach (var name in PackageNames)
        {
            var package = BuildPackage(name);
            var files = new (string Path, string Text, string? Package)[]
            {
                ($"/package/{name}/Labels.en.resx", """
                    <root>
                      <data name="formEntry"><value>Form</value></data>
                      <data name="formEntry.name"><value>Name</value></data>
                    </root>
                    """, name),
                ($"/package/{name}/Labels.nb.resx", """
                    <root>
                      <data name="formEntry"><value>Søknad</value></data>
                      <data name="formEntry.name"><value>Navn</value></data>
                    </root>
                    """, name),
                ("/model/Labels.nb.resx", """
                    <root>
                      <data name="formEntry"><value>Skjema</value></data>
                    </root>
                    """, null),
            };
            foreach (var (kind, reference) in package.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), files, [reference], SiteSource(name, ""));
                AssertNoErrors(run, $"{name} ({kind})");
                var labels = Manifest(run)["labels"]!.AsObject();
                Assert.Equal("Form", (string?)labels["en"]!["formEntry"]);
                Assert.Equal("Name", (string?)labels["en"]!["formEntry.name"]);
                Assert.Equal("Skjema", (string?)labels["nb"]!["formEntry"]);
                Assert.Equal("Navn", (string?)labels["nb"]!["formEntry.name"]);
            }
        }
    }

    [Fact]
    public void Labels_of_a_package_the_model_does_not_include_are_ignored_and_a_language_the_package_lacks_falls_back()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), new (string Path, string Text, string? Package)[]
        {
            ("/package/Not.Included/Labels.nb.resx", """
                <root><data name="notIncluded"><value>x</value></data></root>
                """, "Not.Included"),
            ($"/package/{name}/Labels.en.resx", """
                <root><data name="formEntry"><value>Form</value></data></root>
                """, name),
        }, [package.Reference], SiteSource(name, ""));
        AssertNoErrors(run, name);
        var labels = Manifest(run)["labels"]!.AsObject();
        Assert.Equal("Form", (string?)labels["en"]!["formEntry"]);
        Assert.Null(labels["nb"]);
    }

    [Fact]
    public void Two_packages_translating_the_same_key_differently_are_an_error_unless_the_site_chooses()
    {
        foreach (var (firstName, secondName) in new[] { ("Acme.Forms", "Acme.Extra"), ("Aronia.Forms", "Aronia.Extra") })
        {
            var firstSource = $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(firstName)}};
                public interface IInput : IComponent;
                [Component("formText")] public sealed record TextInput : IInput
                {
                    [Display(Group = "Shared")]
                    public required string Prompt { get; init; }
                }
                [Entry("formEntry")] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                    public Components<IInput> Inputs { get; init; } = [];
                }
                """;
            var secondSource = $$"""
                using Aronia;
                using {{NamespaceOf(firstName)}};
                [assembly: ContentPackage("extra")]
                namespace {{NamespaceOf(secondName)}};
                [Component("extraInput")] public sealed record ExtraInput : IInput
                {
                    [Display(Group = "Shared")]
                    public required string Extra { get; init; }
                }
                """;
            var first = GeneratorHarness.CompileAssemblyImage(firstName, firstSource);
            var secondCompiled = GeneratorHarness.CompileAssemblyImage(secondName, [first.Reference], secondSource);
            var files = new (string Path, string Text, string? Package)[]
            {
                ($"/package/{firstName}/Labels.en.resx", """
                    <root>
                      <data name="formEntry"><value>Form</value></data>
                      <data name="formEntry.name"><value>Name</value></data>
                      <data name="formText.prompt"><value>Prompt</value></data>
                      <data name="group:Shared"><value>First</value></data>
                    </root>
                    """, firstName),
                ($"/package/{secondName}/Labels.en.resx", """
                    <root>
                      <data name="extraInput.extra"><value>Extra</value></data>
                      <data name="group:Shared"><value>Second</value></data>
                    </root>
                    """, secondName),
                ("/model/Labels.en.resx", """
                    <root><data name="formEntry"><value>Form</value></data></root>
                    """, null),
            };
            var site = $$"""
                using Aronia;
                using {{NamespaceOf(firstName)}};
                using {{NamespaceOf(secondName)}};
                namespace Sample.Model;
                [ContentModel(Include = typeof(FormEntry))]
                [ContentModel(Include = typeof(ExtraInput))]
                public sealed partial class PackageModel : IContentModel;
                [Site("main", "en")] public sealed partial class MainSite : ISite;
                """;
            var conflict = GeneratorHarness.RunGenerator(new ModelGenerator(), files.Where((_, i) => i != 2).ToArray(),
                [first.Reference, secondCompiled.Reference], site);
            var message = SingleError(conflict, "ARN0031");
            Assert.Contains("group:Shared", message, StringComparison.Ordinal);
            Assert.Contains("First", message, StringComparison.Ordinal);
            Assert.Contains("Second", message, StringComparison.Ordinal);

            var chosen = GeneratorHarness.RunGenerator(new ModelGenerator(), [files[0], files[1], ("/model/Labels.en.resx", """
                <root><data name="group:Shared"><value>Chosen</value></data></root>
                """, null)], [first.Reference, secondCompiled.Reference], site);
            AssertNoErrors(chosen, firstName + " chosen");
            Assert.Equal("Chosen", (string?)Manifest(chosen)["labels"]!["en"]!["group:Shared"]);
        }
    }


    [Fact]
    public void Except_refuses_direct_references_in_every_field_shape_and_in_plain_objects()
    {
        foreach (var name in PackageNames)
        {
            var packageSource = $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(name)}};
                [Component("formEmail")] public sealed record EmailInput : IComponent
                {
                    public required string Address { get; init; }
                }
                public sealed record FormInner
                {
                    public Component<EmailInput>? Picked { get; init; }
                }
                [Entry("formEntry")] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                    public Components<EmailInput> Inputs { get; init; } = [];
                    public Component<EmailInput>? Single { get; init; }
                    public RichText<EmailInput> Body { get; init; } = RichText<EmailInput>.Empty;
                    public FormInner? Inner { get; init; }
                }
                """;
            var built = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            AssertNoErrors(built, name + " package");
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], $$"""
                    using Aronia;
                    using {{NamespaceOf(name)}};
                    namespace Sample.Model;
                    [ContentModel(Include = typeof(FormEntry), Except = [typeof(EmailInput)])]
                    public sealed partial class PackageModel : IContentModel;
                    [Site("main", "en")] public sealed partial class MainSite : ISite;
                    """);
                var errors = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0048" && d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
                Assert.Contains(errors, m => m.Contains("FormEntry.Inputs", StringComparison.Ordinal) && m.Contains("EmailInput", StringComparison.Ordinal) && m.Contains("directly", StringComparison.Ordinal));
                Assert.Contains(errors, m => m.Contains("FormEntry.Single", StringComparison.Ordinal) && m.Contains("EmailInput", StringComparison.Ordinal) && m.Contains("directly", StringComparison.Ordinal));
                Assert.Contains(errors, m => m.Contains("FormEntry.Body", StringComparison.Ordinal) && m.Contains("EmailInput", StringComparison.Ordinal) && m.Contains("directly", StringComparison.Ordinal));
                Assert.Contains(errors, m => m.Contains("FormInner.Picked", StringComparison.Ordinal) && m.Contains("EmailInput", StringComparison.Ordinal) && m.Contains("directly", StringComparison.Ordinal));
                Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Id == "ARN0006");
                _ = kind;
            }
        }
    }

    [Fact]
    public void A_site_ignores_package_label_keys_for_left_out_and_unknown_types()
    {
        foreach (var name in PackageNames)
        {
            var package = BuildPackage(name);
            foreach (var (kind, reference) in package.AllReferences())
            {
                var files = new (string Path, string Text, string? Package)[]
                {
                    ($"/package/{name}/Labels.en.resx", """
                        <root>
                          <data name="formEntry"><value>Form</value></data>
                          <data name="formText"><value>Text</value></data>
                          <data name="formEmail"><value>Left out</value></data>
                          <data name="formEntry.nope"><value>Unknown</value></data>
                        </root>
                        """, name),
                };
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), files, [reference],
                    SiteSource(name, "").Replace("[ContentModel(Include = typeof(IInput))]", "[ContentModel(Include = typeof(IInput), Except = [typeof(EmailInput)])]", StringComparison.Ordinal));
                AssertNoErrors(run, $"{name} ({kind})");
                var en = Manifest(run)["labels"]!["en"]!;
                Assert.Equal("Form", (string?)en["formEntry"]);
                Assert.Equal("Text", (string?)en["formText"]);
                Assert.Null(en["formEmail"]);
                Assert.Null(en["formEntry.nope"]);
            }
        }
    }

    [Fact]
    public void A_site_ignores_what_is_wrong_in_a_package_label_file()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), new (string Path, string Text, string? Package)[]
        {
            ($"/package/{name}/Labels.en.resx", "<root>", name),
            ($"/package/{name}/Labels.nope.resx", "<root/>", name),
        }, [package.Reference], SiteSource(name, ""));
        AssertNoErrors(run, name);
        Assert.Null(Manifest(run)["labels"]);
    }

    [Fact]
    public void A_package_build_reads_only_its_own_label_files()
    {
        var files = new (string Path, string Text, string? Package)[]
        {
            ("/package/Labels.en.resx", """
                <root><data name="formEntry"><value>Form</value></data></root>
                """, null),
            ("/dependency/Labels.en.resx", """
                <root><data name="otherEntry"><value>Other</value></data></root>
                """, "Acme.Other"),
        };
        var run = GeneratorHarness.RunGeneratorInAssembly(PackageNames[0], new ModelGenerator(), files, PackageSource(PackageNames[0]));
        AssertNoErrors(run, PackageNames[0] + " package build");
    }

    [Fact]
    public void A_package_label_assembly_name_is_matched_case_sensitively()
    {
        var name = PackageNames[0];
        var package = BuildPackage(name);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), new (string Path, string Text, string? Package)[]
        {
            ($"/package/{name}/Labels.en.resx", """
                <root><data name="formEntry"><value>Form</value></data></root>
                """, name.ToLowerInvariant()),
        }, [package.Reference], SiteSource(name, ""));
        AssertNoErrors(run, name);
        Assert.Null(Manifest(run)["labels"]);
    }

    [Fact]
    public void A_package_build_refuses_a_site_and_generic_allowed_in()
    {
        var withSite = PackageSource(PackageNames[0]) +
            "\n[Site(\"package\", \"en\")] public sealed partial class PackageSite : ISite { public static SiteDefinition Definition => throw new System.NotSupportedException(); }";
        var siteRun = GeneratorHarness.RunGeneratorInAssembly(PackageNames[0], new ModelGenerator(), withSite);
        var siteMessage = SingleError(siteRun, "ARN0044");
        Assert.Contains("can't declare a site", siteMessage, StringComparison.Ordinal);
        Assert.Contains("model assembly", siteMessage, StringComparison.Ordinal);

        var withAllowed = (PackageSource(PackageNames[0])
            .Replace("[Entry(\"formEntry\")]", "[Entry(\"formEntry\"), AllowedIn<LocalSite>]", StringComparison.Ordinal)) +
            "\npublic sealed class LocalSite : ISite { public static SiteDefinition Definition => throw new System.NotSupportedException(); }";
        var allowedRun = GeneratorHarness.RunGeneratorInAssembly(PackageNames[0], new ModelGenerator(), withAllowed);
        var allowedMessage = SingleError(allowedRun, "ARN0044");
        Assert.Contains("can't declare [AllowedIn<T>]", allowedMessage, StringComparison.Ordinal);
        Assert.Contains("[AllowedIn(typeof", allowedMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void A_site_refuses_a_package_that_declares_a_site_or_a_type_allowed_in()
    {
        foreach (var name in PackageNames)
        {
            var sitePackage = $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(name)}};
                [Entry("formEntry")] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                }
                [Site("package", "en")] public sealed class PackageSite : ISite
                {
                    public static SiteDefinition Definition => throw new System.NotSupportedException();
                }
                """;
            var compiled = GeneratorHarness.CompileAssemblyImage(name, sitePackage);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], $$"""
                    using Aronia;
                    using {{NamespaceOf(name)}};
                    namespace Sample.Model;
                    [ContentModel(Include = typeof(FormEntry))]
                    public sealed partial class PackageModel : IContentModel;
                    [Site("main", "en")] public sealed partial class MainSite : ISite;
                    """);
                Assert.Contains("can't declare a site", SingleError(run, "ARN0044"), StringComparison.Ordinal);
                _ = kind;
            }

            var allowedPackage = $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(name)}};
                public sealed class LocalSite : ISite
                {
                    public static SiteDefinition Definition => throw new System.NotSupportedException();
                }
                [Entry("formEntry"), AllowedIn<LocalSite>] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                }
                """;
            var allowedCompiled = GeneratorHarness.CompileAssemblyImage(name, allowedPackage);
            foreach (var (kind, reference) in allowedCompiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], $$"""
                    using Aronia;
                    using {{NamespaceOf(name)}};
                    namespace Sample.Model;
                    [ContentModel(Include = typeof(FormEntry))]
                    public sealed partial class PackageModel : IContentModel;
                    [Site("main", "en")] public sealed partial class MainSite : ISite;
                    """);
                Assert.Contains("can't declare [AllowedIn<T>]", SingleError(run, "ARN0044"), StringComparison.Ordinal);
                _ = kind;
            }
        }
    }

    [Fact]
    public void A_site_type_cant_name_a_site_declared_in_a_package()
    {
        foreach (var name in PackageNames)
        {
            var compiled = GeneratorHarness.CompileAssemblyImage(name, $$"""
                using Aronia;
                [assembly: ContentPackage("form")]
                namespace {{NamespaceOf(name)}};
                public sealed class ForeignSite : ISite
                {
                    public static SiteDefinition Definition => throw new System.NotSupportedException();
                }
                [Entry("formEntry")] public sealed record FormEntry : IEntry
                {
                    [Title] public required string Name { get; init; }
                }
                """);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], $$"""
                    using Aronia;
                    using {{NamespaceOf(name)}};
                    namespace Sample.Model;
                    [ContentModel(Include = typeof(FormEntry))]
                    public sealed partial class PackageModel : IContentModel;
                    [Entry("ownEntry"), AllowedIn<ForeignSite>] public sealed record OwnEntry : IEntry
                    {
                        [Title] public required string Name { get; init; }
                    }
                    [Site("main", "en")] public sealed partial class MainSite : ISite;
                    """);
                var message = SingleError(run, "ARN0017");
                Assert.Contains("another assembly", message, StringComparison.Ordinal);
                Assert.Contains("declare sites in the site's model assembly", message, StringComparison.Ordinal);
                _ = kind;
            }
        }
    }


    [Fact]
    public void A_package_with_labels_and_no_content_package_property_warns_that_they_arent_packed()
    {
        var files = new (string Path, string Text)[]
        {
            ("/package/Labels.en.resx", """
                <root><data name="formEntry"><value>Form</value></data></root>
                """),
        };
        var without = GeneratorHarness.RunGeneratorInAssemblyWithProperties(PackageNames[0], new ModelGenerator(), files, new Dictionary<string, string>(), PackageSource(PackageNames[0]));
        var warning = Assert.Single(without.GeneratorDiagnostics, d => d.Id == "ARN0049" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(PackageNames[0], warning.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("AroniaContentPackage=true", warning.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        var with = GeneratorHarness.RunGeneratorInAssemblyWithProperties(PackageNames[0], new ModelGenerator(), files,
            new Dictionary<string, string> { ["build_property.AroniaContentPackage"] = "true" }, PackageSource(PackageNames[0]));
        Assert.DoesNotContain(with.GeneratorDiagnostics, d => d.Id == "ARN0049");
    }
}
