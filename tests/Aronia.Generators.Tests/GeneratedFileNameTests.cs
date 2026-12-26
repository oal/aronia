using System.Globalization;

namespace Aronia.Generators.Tests;

/// <summary>
/// Generated file names are compared without case, and two alike stop the whole generator (CS8785), so declarations whose names
/// differ only by case, or only by namespace, get files of different names (#728).
/// </summary>
public sealed class GeneratedFileNameTests
{
    private const string Header = """
        using Aronia;
        [assembly: VisibilityGroup("members")]
        namespace Sample.Model
        {
            public sealed partial class SampleModel : IContentModel;
        }

        """;

    private static GeneratorHarness.Run Generate(IReadOnlyList<string> expectedSuffixes, params string[] sources)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), sources);
        Assert.Null(Assert.Single(run.Result.Results).Exception);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal(run.HintNames.Count, run.HintNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var suffix in expectedSuffixes)
        {
            Assert.Equal(2, run.HintNames.Count(h => h.EndsWith(suffix, StringComparison.Ordinal)));
        }
        return run;
    }

    private static string Guarded(string type, string key) => $$"""
        [Entry("{{key}}")]
        public sealed partial record {{type}} : IEntry
        {
            [Title] public required string Heading { get; init; }
            [Computed, Visibility("members")] public partial string? Upper { get; }
            private string? ComputeUpper() => Heading.ToUpperInvariant();
        }
        """;

    [Theory]
    [InlineData("Foo", "foo")]
    [InlineData("Event", "@event")]
    public void Types_that_differ_only_by_case(string first, string second) =>
        Generate([".Computed.g.cs"], Header + $"namespace Sample.Model {{\n{Guarded(first, "first")}\n{Guarded(second, "second")}\n}}");

    [Fact]
    public void Namespaces_that_differ_only_by_case() =>
        Generate([".Computed.g.cs"], Header + $"namespace N.@class {{\n{Guarded("Page", "first")}\n}}\nnamespace N.Class {{\n{Guarded("Page", "second")}\n}}");

    [Theory]
    [InlineData("A", "MainSite", "B", "MainSite")]
    [InlineData("A", "MainSite", "A", "mainSite")]
    [InlineData("A", "MainSite", "B", "mainsite")]
    public void Site_classes_with_one_name(string ns, string name, string otherNs, string other) =>
        Generate([".Site.g.cs"], Header + $"namespace {ns} {{ [Site(\"main\", \"en\")] public sealed partial class {name} : ISite; }}\n" +
            $"namespace {otherNs} {{ [Site(\"docs\", \"en\")] public sealed partial class {other} : ISite; }}");

    [Fact]
    public void A_name_no_other_has_stays_and_a_shared_one_does_not_depend_on_the_others()
    {
        string Site(string ns, string id) => $"namespace {ns} {{ [Site(\"{id}\", \"en\")] public sealed partial class MainSite : ISite; }}\n";
        var alone = Generate([], Header + Site("A", "main"));
        Assert.Contains("MainSite.Site.g.cs", alone.HintNames);

        var two = Generate([], Header + Site("A", "main") + Site("B", "docs")).HintNames;
        var three = Generate([], Header + Site("C", "more") + Site("B", "docs") + Site("A", "main")).HintNames;
        Assert.DoesNotContain("MainSite.Site.g.cs", two);
        Assert.Subset(three.ToHashSet(), two.ToHashSet());
    }

    [Fact]
    public void Operation_catalogs_with_one_name()
    {
        var run = GeneratorHarness.RunGenerator(new OperationCatalogGenerator(), """
            using Aronia.Operations;
            namespace A { [OperationCatalog] public static partial class Operations; }
            namespace B { [OperationCatalog] public static partial class Operations; }
            namespace C { [OperationCatalog] public static partial class operations; }
            """);
        Assert.Null(Assert.Single(run.Result.Results).Exception);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal(3, run.HintNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Theory]
    [InlineData("True", "true")]
    [InlineData("False", "false")]
    [InlineData("Null", "null")]
    public void An_enum_member_GraphQL_cant_take_is_refused_on_the_member(string member, string key)
    {
        var source = Header + $$"""
            namespace Sample.Model
            {
                public enum Answer { Maybe, {{member}} }
                [Entry("sample")] public sealed partial record Sample : IEntry { public Answer Kind { get; init; } }
            }
            """;
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0027", diagnostic.Id);
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains($"a member of the enum 'Answer' is stored as '{key}'", message, StringComparison.Ordinal);
        Assert.Contains($"[RenamedFrom(\"{key}\")]", message, StringComparison.Ordinal);
        Assert.Equal(member, source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
    }

    [Fact]
    public void The_suggested_rename_builds()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Header + """
            namespace Sample.Model
            {
                public enum Answer { Maybe, [RenamedFrom("true")] Yes, [EnumKey("never"), RenamedFrom("false")] False }
                [Entry("sample")] public sealed partial record Sample : IEntry { public Answer Kind { get; init; } }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
    }

    [Theory]
    [InlineData("[Page(\"true\")] public sealed partial record Sample : IPage<Sample> { [Title] public required string Heading { get; init; } }", "true")]
    [InlineData("[Entry(\"false\")] public sealed partial record Sample : IEntry;", "false")]
    [InlineData("[Asset(\"null\")] public sealed partial record Sample : IFile { [Invariant] public AssetBlob? Blob { get; init; } }", "null")]
    public void A_type_keyed_as_no_enum_value_can_be_is_refused_on_the_type(string type, string key)
    {
        var source = Header + "namespace Sample.Model { " + type + " }";
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), source);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics);
        Assert.Equal("ARN0027", diagnostic.Id);
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains($"the content type '{key}' is keyed '{key}'", message, StringComparison.Ordinal);
        Assert.Contains($"[RenamedFrom(\"{key}\")]", message, StringComparison.Ordinal);
        Assert.Equal("Sample", source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
    }

    [Fact]
    public void A_renamed_type_and_a_standalone_component_so_keyed_build()
    {
        // A component's key is no value of EntryType, standalone or not.
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Header + """
            namespace Sample.Model
            {
                [Entry("truth"), RenamedFrom("true")] public sealed partial record Truth : IEntry;
                [Component("false", Standalone = true)] public sealed partial record Flag : IComponent { [Title] public required string Name { get; init; } }
                [Entry("sample")] public sealed partial record Sample : IEntry { public Component<Flag>? Other { get; init; } }
            }
            """);
        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
    }
}
