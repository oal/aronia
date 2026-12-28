using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Every way a package's type can enter a site's model, and the check that guards it: attributed types, a field's type
/// (direct or nullable, a list's item and another type argument), bases (of a package content type, through a site's
/// own base, of a plain object), computed values and redeclared base fields. Every test runs under both an Acme.* and
/// an Aronia.* package name.
/// </summary>
public sealed class PackageEntryTests
{
    private const string PackageHeader = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        [assembly: ContentPackage("form")]
        namespace Sample.Package;
        """;

    private static readonly string[] PackageNames = ["Acme.Forms", "Aronia.Forms"];

    private static string SiteSource(string include, string declarations) => $$"""
        using System;
        using System.Collections.Generic;
        using Aronia;
        using Sample.Package;
        namespace Sample.Model;
        [ContentModel(Include = typeof({{include}}))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        {{declarations}}
        """;

    private static void AssertPackageBuildClean(string packageSource, string name)
    {
        var package = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
        Assert.True(package.GeneratorDiagnostics.All(d => d.Severity != DiagnosticSeverity.Error),
            $"{name}: the package build refused an out-of-scope type: {string.Join("; ", package.GeneratorDiagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)))}");
        Assert.Empty(package.CompileErrors);
    }

    [Fact]
    public void An_attributed_package_type_enters_the_model_and_its_checks_run()
    {
        var packageSource = PackageHeader + """
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public DateTime When { get; init; }
            }
            """;
        foreach (var name in PackageNames)
        {
            var built = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            Assert.Contains(built.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteSource("FormEntry", ""));
                var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
                var message = error.GetMessage(CultureInfo.InvariantCulture);
                Assert.Contains("FormEntry", message, StringComparison.Ordinal);
                Assert.Contains(name, message, StringComparison.Ordinal);
                _ = kind;
            }
        }
    }

    [Theory]
    [InlineData("nullable", "public FormSettings? Settings { get; init; }")]
    [InlineData("list item", "public IReadOnlyList<FormSettings> Settings { get; init; } = [];")]
    [InlineData("type argument", "public Dictionary<string, FormSettings> Settings { get; init; } = new();")]
    public void A_site_field_using_an_unchecked_package_type_is_refused(string label, string field)
    {
        _ = label;
        var packageSource = PackageHeader + """
            public sealed record FormMark;
            public sealed record FormSettings
            {
                public bool Anonymous { get; init; } = true;
            }
            """;
        var site = SiteSource("FormMark", $$"""
            [Entry("siteEntry")]
            public sealed record SiteEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                {{field}}
            }
            """);
        foreach (var name in PackageNames)
        {
            AssertPackageBuildClean(packageSource, name);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
                var message = error.GetMessage(CultureInfo.InvariantCulture);
                Assert.Contains("FormSettings", message, StringComparison.Ordinal);
                Assert.Contains(name, message, StringComparison.Ordinal);
                _ = kind;
            }
        }
    }

    [Fact]
    public void A_site_type_cant_use_an_unchecked_package_type_through_its_own_base()
    {
        var packageSource = PackageHeader + """
            public sealed record FormMark;
            public record FormSettings
            {
                public bool Anonymous { get; init; } = true;
            }
            """;
        var site = SiteSource("FormMark", """
            public abstract record SiteBase : FormSettings;
            [Entry("siteEntry")]
            public sealed record SiteEntry : SiteBase, IEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            """);
        foreach (var name in PackageNames)
        {
            AssertPackageBuildClean(packageSource, name);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error &&
                    d.GetMessage(CultureInfo.InvariantCulture) is var message &&
                    message.Contains("FormSettings", StringComparison.Ordinal) && message.Contains(name, StringComparison.Ordinal) &&
                    message.Contains("can't derive from it", StringComparison.Ordinal));
                _ = kind;
            }
        }
    }

    [Fact]
    public void A_base_of_a_package_content_type_is_checked()
    {
        var packageSource = PackageHeader + """
            public abstract record FormBase : IEntry
            {
                public bool On { get; init; } = false;
                public FormBase() { }
            }
            [Entry("formEntry")]
            public sealed record FormEntry : FormBase
            {
                [Title] public string Name { get; init; } = "";
            }
            """;
        foreach (var name in PackageNames)
        {
            var built = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            Assert.Contains(built.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error &&
                d.GetMessage(CultureInfo.InvariantCulture) is var message &&
                message.Contains("FormBase", StringComparison.Ordinal) && message.Contains(name, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_site_plain_object_cant_derive_from_an_unchecked_package_class_and_its_defaults_are_refused()
    {
        var cases = new (string Label, string Package, string SiteSettings)[]
        {
            ("defaults", "public record FormSettings { public bool Anonymous { get; init; } = true; public int Max { get; init; } = 10; }",
                "public sealed record SiteSettings : FormSettings;"),
            ("default attribute", "public record FormSettings { [Default(true)] public bool Anonymous { get; init; } = true; }",
                "public sealed record SiteSettings : FormSettings;"),
            ("constructor", "public record FormSettings { public FormSettings() { } public bool On { get; init; } = false; }",
                "public sealed record SiteSettings : FormSettings;"),
            ("generic base", "public record FormSettings<T> { public bool On { get; init; } = true; }",
                "public sealed record SiteSettings : FormSettings<string>;"),
            ("list and text defaults", "public record FormSettings { public IReadOnlyList<string> Tags { get; init; } = [\"a\"]; public string Label { get; init; } = \"x\"; }",
                "public sealed record SiteSettings : FormSettings;"),
            ("out of scope derives in scope", "public record FormBase { public bool On { get; init; } = false; } public record FormSettings : FormBase { public int Max { get; init; } = 10; } [Entry(\"formEntry\")] public sealed record FormEntry : IEntry { [Title] public string Name { get; init; } = \"\"; public FormBase Base { get; init; } = new(); }",
                "public sealed record SiteSettings : FormSettings;"),
        };
        foreach (var (label, packageBody, siteSettings) in cases)
        {
            var packageSource = PackageHeader + """
                public sealed record FormMark;
                """ + "\n" + packageBody;
            var site = SiteSource("FormMark", $$"""
                {{siteSettings}}
                [Entry("siteEntry")]
                public sealed record SiteEntry : IEntry
                {
                    [Title] public string Name { get; init; } = "";
                    public SiteSettings Settings { get; init; } = new();
                }
                """);
            foreach (var name in PackageNames)
            {
                AssertPackageBuildClean(packageSource, name);
                var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
                foreach (var (kind, reference) in compiled.AllReferences())
                {
                    var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                    var errors = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error)
                        .Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
                    Assert.Contains(errors, message => message.Contains("can't derive from it", StringComparison.Ordinal) &&
                        message.Contains("FormSettings", StringComparison.Ordinal) && message.Contains(name, StringComparison.Ordinal));
                    Assert.Contains(errors, message => message.Contains("declared on a type outside the package's model scope", StringComparison.Ordinal) &&
                        message.Contains("FormSettings", StringComparison.Ordinal) && message.Contains(name, StringComparison.Ordinal));
                    if (label == "defaults")
                    {
                        Assert.Contains(errors, message => message.Contains("Anonymous", StringComparison.Ordinal) &&
                            message.Contains("declared on a type outside the package's model scope", StringComparison.Ordinal));
                    }
                    Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
                    _ = kind;
                }
            }
        }
    }

    [Fact]
    public void An_unchecked_declaring_type_refuses_nullable_and_list_object_fields_once_each()
    {
        var packageSource = PackageHeader + """
            public sealed record FormMark;
            public sealed record FormMeta
            {
                public string? Label { get; init; }
            }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public FormMeta Meta { get; init; } = new();
            }
            public record FormSettings
            {
                public bool? On { get; init; } = true;
                public IReadOnlyList<FormMeta> Items { get; init; } = [];
            }
            """;
        var site = SiteSource("FormMark", """
            public sealed record SiteSettings : FormSettings;
            [Entry("siteEntry")]
            public sealed record SiteEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public SiteSettings Settings { get; init; } = new();
            }
            """);
        foreach (var name in PackageNames)
        {
            AssertPackageBuildClean(packageSource, name);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                var errors = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
                foreach (var field in new[] { "On", "Items" })
                {
                    Assert.Equal(1, errors.Count(message => message.Contains($"the field '{field}' is declared on a type outside the package's model scope", StringComparison.Ordinal)));
                }
                Assert.Contains(errors, message => message.Contains("FormSettings", StringComparison.Ordinal) && message.Contains(name, StringComparison.Ordinal));
                Assert.DoesNotContain("aronia.schema.g.cs", run.HintNames);
                _ = kind;
            }
        }
    }

    [Theory]
    [InlineData("new", "public new bool On { get; init; } = true;")]
    [InlineData("override", "public override bool On { get; init; } = true;")]
    [InlineData("new get-only", "public new bool On => true;")]
    [InlineData("override get-only", "public override bool On => true;")]
    public void A_site_type_cant_redeclare_a_field_of_a_package_base(string kind, string member)
    {
        _ = kind;
        var packageSource = PackageHeader + """
            public record FormBase
            {
                public virtual bool On { get; init; } = false;
            }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public FormBase Base { get; init; } = new();
            }
            """;
        var site = SiteSource("FormEntry", $$"""
            [Component("siteInput")]
            public sealed partial record SiteInput : FormBase, IComponent
            {
                {{member}}
            }
            public sealed record SiteSettings : FormBase
            {
                {{member}}
            }
            [Entry("siteEntry")]
            public sealed record SiteEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public SiteSettings Settings { get; init; } = new();
            }
            """);
        foreach (var name in PackageNames)
        {
            AssertPackageBuildClean(packageSource, name);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (referenceKind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                var errors = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error)
                    .Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
                Assert.Contains(errors, message => message.Contains("SiteInput.On", StringComparison.Ordinal) &&
                    message.Contains("redeclared from package base type 'FormBase'", StringComparison.Ordinal) &&
                    message.Contains(name, StringComparison.Ordinal));
                Assert.Contains(errors, message => message.Contains("SiteSettings.On", StringComparison.Ordinal) &&
                    message.Contains("redeclared from package base type 'FormBase'", StringComparison.Ordinal) &&
                    message.Contains(name, StringComparison.Ordinal));
                _ = referenceKind;
            }
        }
    }

    [Fact]
    public void Properties_that_may_share_a_package_base_name_still_build()
    {
        var packageSource = PackageHeader + """
            public interface IOtherForm
            {
                bool On { get; }
            }
            public abstract record FormBase
            {
                public virtual bool On { get; init; } = false;
            }
            public abstract record FormComputedBase : FormBase
            {
                [Computed] public virtual bool Owned => false;
                [Computed] public abstract bool More { get; }
            }
            [Entry("formEntry")]
            public sealed record FormEntry : FormComputedBase, IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Computed] public override bool More => false;
            }
            """;
        var site = SiteSource("FormEntry", """
            [Component("siteInterface")]
            public sealed partial record SiteInterface : FormBase, IComponent, IOtherForm
            {
                bool IOtherForm.On => true;
            }
            [Component("siteToString")]
            public sealed partial record SiteToString : FormBase, IComponent
            {
                public override string ToString() => "x";
            }
            [Component("siteStatic")]
            public sealed partial record SiteStatic : IComponent
            {
                public static new bool Flag => true;
            }
            [Entry("siteComputed")]
            public sealed record SiteComputed : FormComputedBase, IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Computed] public override bool Owned => true;
                [Computed] public override bool More => true;
            }
            [Entry("siteInherits")]
            public sealed record SiteInherits : FormComputedBase, IEntry
            {
                [Title] public string Name { get; init; } = "";
                public override bool Owned => true;
                public override bool More => true;
            }
            """);
        foreach (var name in PackageNames)
        {
            AssertPackageBuildClean(packageSource, name);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], site);
                Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
                Assert.Empty(run.CompileErrors);
                _ = kind;
            }
        }
    }

    [Fact]
    public void A_computed_value_follows_its_package_types_and_checks_them()
    {
        var packageSource = PackageHeader + """
            public enum FormTone { Plain = 0, Fancy = 1 }
            public enum FormKind { A = 0, B = 1 }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Computed] public FormTone Tone => FormTone.Plain;
                [Computed] public IReadOnlyList<FormKind> Kinds => [];
            }
            """;
        foreach (var name in PackageNames)
        {
            var built = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            Assert.Empty(built.GeneratorDiagnostics);
            Assert.Empty(built.CompileErrors);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteSource("FormEntry", ""));
                Assert.DoesNotContain(run.GeneratorDiagnostics, d => d.Severity == DiagnosticSeverity.Error);
                Assert.Empty(run.CompileErrors);
                Assert.Contains("FormTone", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
                Assert.Contains("FormKind", run.Source("aronia.schema.g.cs"), StringComparison.Ordinal);
                _ = kind;
            }
        }

        var hiddenPackage = PackageHeader + """
            public sealed record FormMark;
            public enum FormHidden { Plain = 0 }
            """;
        var hiddenSite = SiteSource("FormMark", """
            [Entry("siteEntry")]
            public sealed record SiteEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                [Computed] public FormHidden Hidden => FormHidden.Plain;
            }
            """);
        foreach (var name in PackageNames)
        {
            AssertPackageBuildClean(hiddenPackage, name);
            var compiled = GeneratorHarness.CompileAssemblyImage(name, hiddenPackage);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], hiddenSite);
                var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
                Assert.Contains("FormHidden", error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                Assert.Contains(name, error.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
                _ = kind;
            }
        }
    }

    [Fact]
    public void A_type_parameter_in_a_generic_base_names_the_reason()
    {
        var packageSource = PackageHeader + """
            public abstract record FormBase<T> : IComponent
            {
                public T Value { get; init; }
            }
            """;
        foreach (var name in PackageNames)
        {
            var run = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            Assert.Contains(run.GeneratorDiagnostics, d => d.Id == "ARN0001" &&
                d.GetMessage(CultureInfo.InvariantCulture).Contains("a type parameter can't be a field's type", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_struct_as_a_field_is_refused_as_unsupported()
    {
        var packageSource = PackageHeader + """
            public struct FormPoint
            {
                public int X { get; init; }
            }
            [Entry("formEntry")]
            public sealed record FormEntry : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public FormPoint Point { get; init; }
            }
            """;
        foreach (var name in PackageNames)
        {
            var built = GeneratorHarness.RunGeneratorInAssembly(name, new ModelGenerator(), packageSource);
            Assert.Contains(built.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error &&
                d.GetMessage(CultureInfo.InvariantCulture).Contains("structs aren't supported", StringComparison.Ordinal));
            var compiled = GeneratorHarness.CompileAssemblyImage(name, packageSource);
            foreach (var (kind, reference) in compiled.AllReferences())
            {
                var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [reference], SiteSource("FormEntry", ""));
                var error = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044" && d.Severity == DiagnosticSeverity.Error);
                var message = error.GetMessage(CultureInfo.InvariantCulture);
                Assert.Contains("structs aren't supported", message, StringComparison.Ordinal);
                Assert.Contains("FormPoint", message, StringComparison.Ordinal);
                Assert.Contains(name, message, StringComparison.Ordinal);
                _ = kind;
            }
        }
    }
}
