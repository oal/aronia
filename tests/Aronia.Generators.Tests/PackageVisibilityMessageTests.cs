using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// ARN0036 messages keep main's wording for a site's own types: a field error names the property, not its type.
/// A package's own error names the type and assembly only in its wrapper.
/// </summary>
public sealed class PackageVisibilityMessageTests
{
    private const string Header = """
        using Aronia;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private static Diagnostic OnlyVisibility(string declarations)
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Header + "\n" + declarations);
        return Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0036");
    }

    private static void AssertMessage(string declarations, string expected)
    {
        var diagnostic = OnlyVisibility(declarations);
        Assert.Equal(expected, diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_component_fields_visibility_message_names_the_property()
    {
        AssertMessage("""
            [Component("c")] public sealed partial record C : IComponent
            {
                [Visibility("signedIn")] public string? Text { get; init; }
            }
            """,
            "Text: [Visibility] goes on an entry type's own fields, not on a component's or a plain object's (they are read with the entry that holds them)");
    }

    [Fact]
    public void A_title_fields_visibility_message_names_the_property()
    {
        AssertMessage("""
            [Entry("e")] public sealed partial record E : IEntry
            {
                [Title, Visibility("signedIn")] public string? Title { get; init; }
            }
            """,
            "Title: the title can't have a visibility (every listing, reference and tree reads it)");
    }

    [Fact]
    public void A_route_fields_visibility_message_names_the_property()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), Header + """
            [Page("p")] public sealed partial record P : IPage<P>
            {
                public static RoutePattern<P> Route { get; } = RoutePattern.For<P>().Segment(p => p.Year).Slug();
                [Title] public string? Title { get; init; }
                [Visibility("signedIn")] public string? Year { get; init; }
            }
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0036");
        Assert.Equal("Year: a field the route pattern uses can't have a visibility (the page's URL shows it)", diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void An_undeclared_group_message_names_the_property()
    {
        AssertMessage("""
            [Entry("e")] public sealed partial record E : IEntry
            {
                [Title] public string? Title { get; init; }
                [Visibility("missing")] public string? Secret { get; init; }
            }
            """,
            "Secret: [Visibility] names 'missing', which isn't a declared visibility group (declare it with [assembly: VisibilityGroup(\"missing\")])");
    }

    [Fact]
    public void A_package_types_visibility_error_names_its_type_and_assembly()
    {
        var package = GeneratorHarness.CompileAssembly("Vis.Package", """
            using Aronia;
            [assembly: ContentPackage("vis")]
            namespace Vis.Package;
            [Entry("visThing")]
            public sealed record VisThing : IEntry
            {
                [Title, Visibility(Visibility.SignedIn)] public string? Title { get; init; }
            }
            """);
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package], """
            using Aronia;
            using Vis.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(VisThing))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);
        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains("VisThing", message, StringComparison.Ordinal);
        Assert.Contains("Vis.Package", message, StringComparison.Ordinal);
        Assert.Contains("Title: the title can't have a visibility (every listing, reference and tree reads it) (ARN0036)", message, StringComparison.Ordinal);
    }
}
