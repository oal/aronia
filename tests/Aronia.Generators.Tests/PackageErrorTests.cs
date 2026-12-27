using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Errors a package's compiled metadata still shows in the site: dropped properties and constructors, and collisions
/// found while resolving or writing GraphQL names, named with the type and the assembly.
/// </summary>
public sealed class PackageErrorTests
{
    private const string SiteHeader = """
        using Aronia;
        namespace Sample.Model;
        [ContentModel(Include = typeof({0}))]
        public sealed partial class PackageModel : IContentModel;
        [Site("main", "en")] public sealed partial class MainSite : ISite;
        """;

    private static string Site(string typeName) => string.Format(System.Globalization.CultureInfo.InvariantCulture, SiteHeader, typeName);

    [Fact]
    public void A_package_built_without_the_checks_still_reports_properties_it_drops_and_bad_constructors()
    {
        var bad = GeneratorHarness.CompileAssemblyImage("Dropped.Package", """
            using Aronia;
            [assembly: ContentPackage("dropped")]
            namespace Dropped.Package;
            [Entry("droppedThing")]
            public sealed record DroppedThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public string? PrivateSetter { get; private set; }
                public string? InternalInit { get; internal init; }
                public string? GetOnly { get; } = "x";
            }
            [Entry("droppedOther")]
            public sealed record DroppedOther : IEntry
            {
                internal DroppedOther() { }
                [Title] public string Name { get; init; } = "";
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [bad.Reference], """
            using Aronia;
            using Dropped.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(DroppedThing))]
            [ContentModel(Include = typeof(DroppedOther))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            """);

        var messages = run.GeneratorDiagnostics.Where(d => d.Id == "ARN0044")
            .Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        foreach (var property in new[] { "PrivateSetter", "InternalInit", "GetOnly" })
        {
            Assert.Contains(messages, m => m.Contains($"DroppedThing.{property}", StringComparison.Ordinal) && m.Contains("Dropped.Package", StringComparison.Ordinal));
        }
        Assert.Contains(messages, m => m.Contains("DroppedOther", StringComparison.Ordinal) && m.Contains("Dropped.Package", StringComparison.Ordinal) &&
            m.Contains("parameterless constructor the compiler makes", StringComparison.Ordinal) &&
            m.Contains("static factory method", StringComparison.Ordinal));
    }

    [Fact]
    public void An_interface_name_collision_from_resolving_names_the_package_type_and_assembly()
    {
        var package = GeneratorHarness.CompileAssembly("Resolve.Package", """
            using Aronia;
            [assembly: ContentPackage("resolve")]
            namespace Resolve.Package;
            public interface IShared : IComponent;
            [Component("resolveInput")] public sealed record ResolveInput : IShared;
            [Entry("resolveThing")]
            public sealed record ResolveThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Components<IShared> Inputs { get; init; } = [];
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package], """
            using Aronia;
            using Resolve.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(ResolveThing))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public interface IShared : IComponent;
            [Component("siteInput")] public sealed record SiteInput : IShared;
            [Entry("siteThing")] public sealed record SiteThing : IEntry
            {
                [Title] public string Name { get; init; } = "";
                public Components<IShared> Inputs { get; init; } = [];
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("ResolveThing", message, StringComparison.Ordinal);
        Assert.Contains("Resolve.Package", message, StringComparison.Ordinal);
        Assert.Contains("ARN0027", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_graphql_name_collision_names_the_package_type_and_assembly()
    {
        var package = GeneratorHarness.CompileAssembly("Graph.Package", """
            using Aronia;
            [assembly: ContentPackage("survey")]
            namespace Graph.Package;
            [Entry("surveyForm")]
            public sealed record Form : IEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            """);

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), [package], """
            using Aronia;
            using Graph.Package;
            namespace Sample.Model;
            [ContentModel(Include = typeof(Form))]
            public sealed partial class PackageModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            [Entry("surveyFormWhere")]
            public sealed record Other : IEntry
            {
                [Title] public string Name { get; init; } = "";
            }
            """);

        var diagnostic = Assert.Single(run.GeneratorDiagnostics, d => d.Id == "ARN0044");
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("Form", message, StringComparison.Ordinal);
        Assert.Contains("Graph.Package", message, StringComparison.Ordinal);
        Assert.Contains("ARN0027", message, StringComparison.Ordinal);
    }
}
