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

    [Fact]
    public void A_type_name_the_module_declares_itself_is_refused()
    {
        var manifest = new SchemaManifest { FormatVersion = 1, Hash = "sha256:0", Types = [new ManifestType { Key = "schema", Name = "Schema", Kind = "entry" }] };
        var e = Assert.Throws<CliProblemException>(() => TypeScriptGenerator.Generate(manifest));
        Assert.Equal("nameCollision", e.Problem.Reason);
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
        Assert.Contains("export type LandingPage = Aronia.Entry<\"landing-page\", LandingPageFields>;", code, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_model_gives_never_unions()
    {
        var code = TypeScriptGenerator.Generate(new SchemaManifest { FormatVersion = 1, Hash = "sha256:0" });
        Assert.Contains("export type PageType = never;", code, StringComparison.Ordinal);
        Assert.Contains("  pageTypes: never;", code, StringComparison.Ordinal);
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
