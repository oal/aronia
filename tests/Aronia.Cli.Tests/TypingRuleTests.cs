using Aronia.Cli.Codegen;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Tests;

/// <summary>The typing rule: nullable ⇔ <c>T | null</c>, required never nullable, never optional.</summary>
public sealed class TypingRuleTests
{
    private static readonly ManifestType Page = new() { Key = "page", Name = "Page", Kind = "page" };

    [Theory]
    [InlineData("text", false, false, "string")]
    [InlineData("text", false, true, "string | null")]
    [InlineData("text", true, false, "string")]
    [InlineData("slug", true, false, "string")]
    [InlineData("number", false, false, "number")]
    [InlineData("number", false, true, "number | null")]
    [InlineData("boolean", false, false, "boolean")]
    [InlineData("date", true, false, "Aronia.IsoDate")]
    [InlineData("time", false, true, "Aronia.IsoTime | null")]
    [InlineData("instant", false, true, "Aronia.IsoInstant | null")]
    [InlineData("richText", false, false, "AroniaRichText.RichText")]
    public void Maps_each_kind(string kind, bool required, bool nullable, string expected) =>
        Assert.Equal(expected, TypeScriptGenerator.FieldType(Page, new ManifestField { Key = "f", Kind = kind, Required = required, Nullable = nullable }));

    [Fact]
    public void A_required_field_is_never_nullable_even_if_the_manifest_says_so() =>
        Assert.Equal("string", TypeScriptGenerator.FieldType(Page, new ManifestField { Key = "f", Kind = "text", Required = true, Nullable = true }));

    [Fact]
    public void Never_emits_optional_properties()
    {
        var code = Generate(new ManifestField { Key = "summary", Kind = "text", Nullable = true });
        Assert.Contains("  summary: string | null;\n", code, StringComparison.Ordinal);
        Assert.DoesNotContain("?:", code, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_field_kind_stops_codegen_instead_of_loosening_the_type()
    {
        var e = Assert.Throws<CliProblemException>(() => Generate(new ManifestField { Key = "where", Kind = "vector" }));
        Assert.Equal("unsupportedFieldKind", e.Problem.Reason);
        Assert.Contains("'page.where'", e.Problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Schema")]
    [InlineData("AnyComponent")]
    [InlineData("AnyStandaloneComponent")]
    [InlineData("AnyEmbeddedComponent")]
    public void A_type_name_the_module_declares_itself_is_refused(string name)
    {
        var manifest = new SchemaManifest { FormatVersion = 1, Hash = "sha256:0", Types = [new ManifestType { Key = "t", Name = name, Kind = "entry" }] };
        var e = Assert.Throws<CliProblemException>(() => TypeScriptGenerator.Generate(manifest));
        Assert.Equal("nameCollision", e.Problem.Reason);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("interface")]
    [InlineData("enum")]
    [InlineData("function")]
    [InlineData("return")]
    [InlineData("implements")]
    [InlineData("package")]
    [InlineData("private")]
    [InlineData("await")]
    [InlineData("yield")]
    [InlineData("string")]
    [InlineData("number")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("as")]
    [InlineData("intrinsic")]
    public void A_type_named_a_TypeScript_reserved_word_is_refused(string name)
    {
        var manifest = new SchemaManifest { FormatVersion = 1, Hash = "sha256:0", Types = [new ManifestType { Key = "t", Name = name, Kind = "entry" }] };
        var e = Assert.Throws<CliProblemException>(() => TypeScriptGenerator.Generate(manifest));
        Assert.Equal("nameCollision", e.Problem.Reason);
        Assert.Contains($"'{name}' is a TypeScript reserved word", e.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("its persistent key ('t') stays the same", e.Problem.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abstract")]
    [InlineData("accessor")]
    [InlineData("asserts")]
    [InlineData("constructor")]
    [InlineData("declare")]
    [InlineData("from")]
    [InlineData("get")]
    [InlineData("global")]
    [InlineData("is")]
    [InlineData("module")]
    [InlineData("namespace")]
    [InlineData("of")]
    [InlineData("out")]
    [InlineData("override")]
    [InlineData("require")]
    [InlineData("satisfies")]
    [InlineData("set")]
    [InlineData("type")]
    [InlineData("using")]
    public void A_type_named_a_contextual_word_TypeScript_allows_is_accepted(string name)
    {
        var entry = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Types = [new ManifestType { Key = "t", Name = name, Kind = "entry" }],
        });
        Assert.Contains($"export type {name} = Aronia.Entry<\"t\", {name}Fields, Locale>;", entry, StringComparison.Ordinal);

        var component = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Types = [new ManifestType { Key = "t", Name = name, Kind = "component", Standalone = true }],
        });
        Assert.Contains($"export type {name}Entry = Aronia.Entry<\"t\", {name}Fields, Locale>;", component, StringComparison.Ordinal);

        var enumType = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Enums = [new ManifestEnum { Name = name, Values = ["a"] }],
        });
        Assert.Contains($"export type {name} = \"a\";", enumType, StringComparison.Ordinal);

        var objectType = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Objects = [new ManifestObject { Name = name }],
        });
        Assert.Contains($"export interface {name} {{", objectType, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("class")]
    [InlineData("interface")]
    public void An_enum_or_plain_object_named_a_TypeScript_reserved_word_is_refused(string name)
    {
        var enumManifest = new SchemaManifest { FormatVersion = 1, Hash = "sha256:0", Enums = [new ManifestEnum { Name = name, Values = ["a"] }] };
        var enumError = Assert.Throws<CliProblemException>(() => TypeScriptGenerator.Generate(enumManifest));
        Assert.Equal("nameCollision", enumError.Problem.Reason);
        Assert.Contains($"'{name}' is a TypeScript reserved word", enumError.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("an enum or plain object's key is its name", enumError.Problem.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("stays the same", enumError.Problem.Hint, StringComparison.Ordinal);

        var objectManifest = new SchemaManifest { FormatVersion = 1, Hash = "sha256:0", Objects = [new ManifestObject { Name = name }] };
        var objectError = Assert.Throws<CliProblemException>(() => TypeScriptGenerator.Generate(objectManifest));
        Assert.Equal("nameCollision", objectError.Problem.Reason);
        Assert.Contains($"'{name}' is a TypeScript reserved word", objectError.Problem.Message, StringComparison.Ordinal);
        Assert.Contains("an enum or plain object's key is its name", objectError.Problem.Hint, StringComparison.Ordinal);
        Assert.DoesNotContain("stays the same", objectError.Problem.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void An_enum_named_class_in_a_model_is_refused_by_codegen()
    {
        var manifest = ModelCompiler.Manifest("""
            using Aronia;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public enum @class { A }
            [Entry("article")]
            public sealed partial record Article : IEntry
            {
                [Title] public required string Heading { get; init; }
                public @class Kind { get; init; } = @class.A;
            }
            """);
        var e = Assert.Throws<CliProblemException>(() =>
            TypeScriptGenerator.Generate(ManifestLoader.Parse(manifest, "test")));
        Assert.Equal("nameCollision", e.Problem.Reason);
        Assert.Contains("'class' is a TypeScript reserved word", e.Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Reserved_words_are_case_sensitive_and_property_and_enum_member_names_are_allowed()
    {
        var manifest = ModelCompiler.Manifest("""
            using Aronia;
            public sealed partial class SampleModel : IContentModel;
            [Site("main", "en")] public sealed partial class MainSite : ISite;
            public enum Mood { New, Delete, Function }
            public sealed record Class { public string? Text { get; init; } }
            [Entry("article")]
            public sealed partial record Article : IEntry
            {
                [Title] public required string Heading { get; init; }
                public string? @class { get; init; }
                public Mood Mood { get; init; } = Mood.New;
                public Class? Extra { get; init; }
            }
            """);
        var code = TypeScriptGenerator.Generate(ManifestLoader.Parse(manifest, "test"));
        Assert.Contains("export interface Class {", code, StringComparison.Ordinal);
        Assert.Contains("export type Mood = \"new\" | \"delete\" | \"function\";", code, StringComparison.Ordinal);
        Assert.Contains("class: string | null;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_named_after_a_component_union_is_refused()
    {
        var manifest = new SchemaManifest { FormatVersion = 1, Hash = "sha256:0", Types = [new ManifestType { Key = "any", Name = "AnyComponent", Kind = "entry" }] };
        var e = Assert.Throws<CliProblemException>(() => TypeScriptGenerator.Generate(manifest));
        Assert.Equal("nameCollision", e.Problem.Reason);
        Assert.Contains("AnyComponent", e.Problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Keys_that_arent_identifiers_are_quoted()
    {
        var manifest = new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Sites = [new ManifestSite { Id = "docs-site", Locales = ["en", "nb-NO"], DefaultLocale = "en" }],
            Types = [new ManifestType { Key = "landing-page", Name = "LandingPage", Kind = "page" }],
        };
        var code = TypeScriptGenerator.Generate(manifest);
        Assert.Contains("    \"landing-page\": LandingPage;\n", code, StringComparison.Ordinal);
        Assert.Contains("    \"docs-site\": { locales: \"en\" | \"nb-NO\" };\n", code, StringComparison.Ordinal);
        Assert.Contains("export type LandingPage = Aronia.Entry<\"landing-page\", LandingPageFields, Locale>;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_model_gives_never_unions()
    {
        var code = TypeScriptGenerator.Generate(new SchemaManifest { FormatVersion = 1, Hash = "sha256:0" });
        Assert.Contains("export type PageType = never;", code, StringComparison.Ordinal);
        Assert.Contains("  pageTypes: never;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyComponent = never;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyStandaloneComponent = never;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyEmbeddedComponent = never;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Component_unions_split_standalone_from_embedded_and_keep_retired_types()
    {
        var code = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Types =
            [
                new ManifestType { Key = "quote", Name = "Quote", Kind = "component" },
                new ManifestType { Key = "hero", Name = "Hero", Kind = "component", Standalone = true },
                new ManifestType { Key = "oldQuote", Name = "OldQuote", Kind = "component", Retired = true },
            ],
        });
        Assert.Contains("export type AnyComponent = Quote | Hero | OldQuote;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyStandaloneComponent = Hero;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyEmbeddedComponent = Quote | OldQuote;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_with_only_embedded_components_gives_a_never_standalone_union()
    {
        var code = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Types = [new ManifestType { Key = "quote", Name = "Quote", Kind = "component" }],
        });
        Assert.Contains("export type AnyComponent = Quote;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyStandaloneComponent = never;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyEmbeddedComponent = Quote;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_with_only_standalone_components_gives_a_never_embedded_union()
    {
        var code = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Types = [new ManifestType { Key = "hero", Name = "Hero", Kind = "component", Standalone = true }],
        });
        Assert.Contains("export type AnyComponent = Hero;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyStandaloneComponent = Hero;", code, StringComparison.Ordinal);
        Assert.Contains("export type AnyEmbeddedComponent = never;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Presets_always_carry_width_and_height()
    {
        var code = TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Presets =
            [
                new ManifestPreset { Name = "content", Width = 1076 },
                new ManifestPreset { Name = "banner", Height = 400 },
            ],
        });
        Assert.Contains("content: { width: 1076, height: null, fit: \"cover\", formats: [\"webp\", \"jpeg\"] },", code, StringComparison.Ordinal);
        Assert.Contains("banner: { width: null, height: 400, fit: \"cover\", formats: [\"webp\", \"jpeg\"] },", code, StringComparison.Ordinal);
    }

    [Fact]
    public void Ignores_manifest_members_it_doesnt_know_and_refuses_other_format_versions()
    {
        var manifest = ManifestLoader.Parse("""{ "formatVersion": 1, "hash": "sha256:0", "future": { "x": 1 }, "types": [] }""", "test");
        Assert.Empty(manifest.Types);

        var e = Assert.Throws<CliProblemException>(() => ManifestLoader.Parse("""{ "formatVersion": 2, "hash": "sha256:0" }""", "test"));
        Assert.Equal("unsupportedManifest", e.Problem.Reason);
    }

    private static string Generate(ManifestField field) =>
        TypeScriptGenerator.Generate(new SchemaManifest
        {
            FormatVersion = 1,
            Hash = "sha256:0",
            Types = [Page with { Fields = [field] }],
        });
}
