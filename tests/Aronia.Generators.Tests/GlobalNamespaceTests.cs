using Aronia.Generators;
using Microsoft.CodeAnalysis;

namespace Aronia.Generators.Tests;

/// <summary>
/// Content types, plain records and enums in C#'s global namespace (a file without a namespace): the generator's
/// member names come from the C# type names, never from a leading <c>global::</c>.
/// </summary>
public sealed class GlobalNamespaceTests
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using Aronia;
        using Aronia.Assets;

        [assembly: VisibilityGroup("members", Label = "Members", Description = "Signed-in members")]

        """;

    private const string Declarations = """
        public sealed partial class GlobalModel : IContentModel;

        [Site("main", "en")]
        public sealed partial class MainSite : ISite;

        [Page("article")]
        public sealed partial record Article : IPage<Article>
        {
            [Title] public required string Heading { get; init; }
            public Seo Seo { get; init; } = new();
            public Kind Kind { get; init; } = Kind.Story;
            public Components<ISection> Sections { get; init; } = [];
            public Asset<Image>? Hero { get; init; }
            [Computed] public int Length => Heading.Length;
            [Computed, Visibility("members")] public partial string? Inside { get; }
            private string? ComputeInside() => Heading;
        }

        [Entry("author")]
        public sealed partial record Author : IEntry
        {
            [Title] public required string Name { get; init; }
            [Visibility("members")] public string? Bio { get; init; }
        }

        [Component("hero")]
        public sealed partial record Hero : ISection
        {
            public required string Headline { get; init; }
        }

        public interface ISection : IComponent;

        [Asset("photo")]
        public sealed partial record Photo : IImage
        {
            [Invariant] public AssetBlob? Blob { get; init; }
            [Title] public string? Alt { get; init; }
        }

        public sealed record Seo
        {
            public string? Title { get; init; }
        }

        public enum Kind
        {
            Story,
            Guide,
        }
        """;

    private static string GlobalSource => Usings + Declarations;

    private static string NamespacedSource => Usings + "namespace Sample.Model;\n\n" + Declarations;

    private static string ManifestJson(string source)
    {
        const string start = "public const string ManifestJson = \"\"\"\"\n";
        var at = source.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return source[at..source.IndexOf("\"\"\"\";", at, StringComparison.Ordinal)];
    }

    private static string GraphQlSdl(string source)
    {
        const string start = "public const string Sdl = \"\"\"\"\"\n";
        var at = source.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return source[at..source.IndexOf("\"\"\"\"\";", at, StringComparison.Ordinal)];
    }

    [Fact]
    public void A_model_wholly_in_the_global_namespace_compiles_with_every_kind_of_type()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), GlobalSource);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        Assert.Equal(["Article.Computed.g.cs", "GlobalModel.Model.g.cs", "MainSite.Site.g.cs", "aronia.graphql.g.cs", "aronia.schema.g.cs"], run.HintNames);

        var model = run.Source("GlobalModel.Model.g.cs");
        Assert.DoesNotContain("global::ArticleInfo", model, StringComparison.Ordinal);
        Assert.DoesNotContain("global::ArticleToFields", model, StringComparison.Ordinal);
        Assert.DoesNotContain("global::KindToKey", model, StringComparison.Ordinal);
        Assert.DoesNotContain("global::SeoToFields", model, StringComparison.Ordinal);
        Assert.Contains("public static global::Aronia.ContentTypeInfo<global::Article> ArticleInfo { get; }", model, StringComparison.Ordinal);
        Assert.Contains("public static global::Aronia.ContentTypeInfo<global::Author> AuthorInfo { get; }", model, StringComparison.Ordinal);
        Assert.Contains("public static global::Aronia.ContentTypeInfo<global::Hero> HeroInfo { get; }", model, StringComparison.Ordinal);
        Assert.Contains("public static global::Aronia.ContentTypeInfo<global::Photo> PhotoInfo { get; }", model, StringComparison.Ordinal);
        Assert.Contains("private static global::System.Text.Json.Nodes.JsonObject ArticleComputed(global::Article value)", model, StringComparison.Ordinal);
        Assert.Contains("private static string KindToKey(global::Kind value)", model, StringComparison.Ordinal);
        Assert.Contains("private static global::System.Text.Json.Nodes.JsonObject SeoToFields(global::Seo value)", model, StringComparison.Ordinal);

        var computed = run.Source("Article.Computed.g.cs");
        Assert.DoesNotContain("namespace ", computed, StringComparison.Ordinal);
        Assert.Contains("partial record Article : global::Aronia.Serialization.IComputedAccess", computed, StringComparison.Ordinal);
        var site = run.Source("MainSite.Site.g.cs");
        Assert.DoesNotContain("namespace ", site, StringComparison.Ordinal);
        Assert.StartsWith("// <auto-generated/>\n#nullable enable\n\npartial class MainSite\n", site, StringComparison.Ordinal);
    }

    [Fact]
    public void The_manifest_is_the_same_with_and_without_a_namespace()
    {
        var global = GeneratorHarness.RunGenerator(new ModelGenerator(), GlobalSource);
        var namespaced = GeneratorHarness.RunGenerator(new ModelGenerator(), NamespacedSource);

        Assert.Empty(global.GeneratorDiagnostics);
        Assert.Empty(namespaced.GeneratorDiagnostics);
        Assert.Empty(global.CompileErrors);
        Assert.Empty(namespaced.CompileErrors);
        Assert.Equal(ManifestJson(namespaced.Source("aronia.schema.g.cs")), ManifestJson(global.Source("aronia.schema.g.cs")));
        Assert.Equal(
            namespaced.Source("aronia.schema.g.cs").Split("ManifestHash = ")[1].Split(';')[0],
            global.Source("aronia.schema.g.cs").Split("ManifestHash = ")[1].Split(';')[0]);
        Assert.Equal(GraphQlSdl(namespaced.Source("aronia.graphql.g.cs")), GraphQlSdl(global.Source("aronia.graphql.g.cs")));
        Assert.Contains("type Article", GraphQlSdl(global.Source("aronia.graphql.g.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void Types_in_a_namespace_and_in_the_global_namespace_compile_together_even_with_the_same_name()
    {
        var global = """
            using System;
            using System.Collections.Generic;
            using Aronia;
            using Aronia.Assets;

            [assembly: VisibilityGroup("members")]

            [Site("main", "en")]
            public sealed partial class GlobalSite : ISite;

            public sealed record GlobalMeta
            {
                public string? Title { get; init; }
            }

            public enum GlobalKind
            {
                First,
                Second,
            }

            [Entry("article")]
            public sealed partial record Article : IEntry
            {
                [Title] public required string Name { get; init; }
                public GlobalMeta Meta { get; init; } = new();
                public GlobalKind Kind { get; init; } = GlobalKind.First;
            }
            """;
        var namespaced = """
            using System;
            using System.Collections.Generic;
            using Aronia;

            namespace Sample.Mixed;

            public sealed partial class MixedModel : IContentModel;

            [Site("docs", "en")]
            public sealed partial class DocsSite : ISite;

            [Page("localArticle")]
            public sealed partial record Article : IPage<Article>
            {
                [Title] public required string Heading { get; init; }
                public GlobalMeta Meta { get; init; } = new();
                public LocalMeta Local { get; init; } = new();
                public LocalKind Kind { get; init; } = LocalKind.Story;
                [Computed] public int Length => Heading.Length;
                [Computed, Visibility("members")] public partial string? Inside { get; }
                private string? ComputeInside() => Heading;
            }

            public enum LocalKind
            {
                Story,
                Guide,
            }

            public sealed record LocalMeta
            {
                public string? Title { get; init; }
            }
            """;

        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), global, namespaced);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var model = run.Source("MixedModel.Model.g.cs");
        Assert.Contains("public static global::Aronia.ContentTypeInfo<global::Article> ArticleInfo { get; }", model, StringComparison.Ordinal);
        Assert.Contains("public static global::Aronia.ContentTypeInfo<global::Sample.Mixed.Article> Article2Info { get; }", model, StringComparison.Ordinal);
        Assert.Contains("GlobalMetaToFields(global::GlobalMeta value)", model, StringComparison.Ordinal);
        Assert.Contains("LocalMetaToFields(global::Sample.Mixed.LocalMeta value)", model, StringComparison.Ordinal);
        Assert.Contains("GlobalKindToKey(global::GlobalKind value)", model, StringComparison.Ordinal);
        Assert.Contains("LocalKindToKey(global::Sample.Mixed.LocalKind value)", model, StringComparison.Ordinal);
        Assert.DoesNotContain("global::ArticleInfo", model, StringComparison.Ordinal);
        Assert.Contains("global::GlobalSite.Definition", model, StringComparison.Ordinal);
        Assert.Contains("global::Sample.Mixed.DocsSite.Definition", model, StringComparison.Ordinal);
        Assert.Contains("partial class GlobalSite", run.Source("GlobalSite.Site.g.cs"), StringComparison.Ordinal);
        Assert.Contains("namespace Sample.Mixed;", run.Source("DocsSite.Site.g.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void Nested_content_types_records_and_enums_compile_in_the_global_namespace()
    {
        var run = GeneratorHarness.RunGenerator(new ModelGenerator(), """
            using System;
            using Aronia;

            public sealed partial class NestedModel : IContentModel;

            [Site("main", "en")]
            public sealed partial class MainSite : ISite;

            public static class Outer
            {
                public sealed record Meta
                {
                    public string? Text { get; init; }
                }

                public enum Kind
                {
                    First,
                    Second,
                }

                [Entry("nested")]
                public sealed partial record Nested : IEntry
                {
                    [Title] public required string Heading { get; init; }
                    public Meta Meta { get; init; } = new();
                    public Kind Kind { get; init; } = Kind.First;
                }
            }
            """);

        Assert.Empty(run.GeneratorDiagnostics);
        Assert.Empty(run.CompileErrors);
        var model = run.Source("NestedModel.Model.g.cs");
        Assert.Contains("ContentTypeInfo<global::Outer.Nested> NestedInfo", model, StringComparison.Ordinal);
        Assert.Contains("MetaToFields(global::Outer.Meta value)", model, StringComparison.Ordinal);
        Assert.Contains("KindToKey(global::Outer.Kind value)", model, StringComparison.Ordinal);
    }
}
