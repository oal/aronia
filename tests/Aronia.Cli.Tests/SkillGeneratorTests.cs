using System.Text.RegularExpressions;
using Aronia.Cli;
using Aronia.Cli.Docs;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;
using Aronia.Cli.Output;
using Aronia.Cli.Skill;

namespace Aronia.Cli.Tests;

/// <summary>
/// The agent skill's field type table (docs/spec/08-agents.md#skills-and-agent-documentation): the accepted rows compile
/// without a diagnostic and the refused shapes it names are refused with the generator's own codes.
/// </summary>
public sealed class SkillGeneratorTests
{
    private const string Model = """
        using System;
        using System.Collections.Generic;
        using System.Text.Json;
        using Aronia;
        using Aronia.Assets;
        namespace Sample.Model;
        public sealed partial class SampleModel : IContentModel;
        public enum Mood { Calm, Loud }
        public sealed record LinkRecord { public Link? Target { get; init; } public string? Label { get; init; } }
        public sealed record Fact { public string? Text { get; init; } }
        [Entry("e")]
        public sealed partial record E : IEntry
        {
            [Title] public required string Name { get; init; }
            public string? Text { get; init; }
            public int? Count { get; init; }
            public long? Big { get; init; }
            public double? Ratio { get; init; }
            public decimal? Price { get; init; }
            public bool? Active { get; init; }
            public DateOnly? On { get; init; }
            public TimeOnly? At { get; init; }
            public DateTimeOffset? When { get; init; }
            public Mood? Mood { get; init; }
            public GeoPoint? Where { get; init; }
            public Slug? Handle { get; init; }
            public RichText Body { get; init; } = RichText.Empty;
            public Link? Target { get; init; }
            public Ref<E>? Self { get; init; }
            public Refs<E> Others { get; init; } = [];
            public Asset<Image>? Picture { get; init; }
            public Refs<Image> Pictures { get; init; } = [];
            public Component<C>? One { get; init; }
            public Components<C> Many { get; init; } = [];
            public Fact? Fact { get; init; }
            public IReadOnlyList<Fact> Facts { get; init; } = [];
            public IReadOnlyList<LinkRecord> Links { get; init; } = [];
            public IReadOnlyList<string> Words { get; init; } = [];
            public string? Placeholder { get; init; }
        }
        [Component("c")]
        public sealed partial record C : IComponent { [Title] public string? Text { get; init; } }
        [Asset("photo")]
        public sealed partial record Photo : IImage { [Invariant] public AssetBlob? Blob { get; init; } [Title] public string? Alt { get; init; } }
        """;


    [Fact]
    public void The_fixed_examples_match_their_committed_fixtures()
    {
        var manifest = ManifestLoader.Parse(File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json")), "sample");
        var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root };
        var root = AroniaCli.Build(context, () => null!);
        string Fixture(params string[] path) => File.ReadAllText(Repo.PathOf(path)).TrimEnd('\n');
        var examples = new Dictionary<SkillFrontEnd, (string Language, (string Name, string Fixture)[] Files)>
        {
            [SkillFrontEnd.TanStack] = ("tsx", [("", Fixture("samples", "web", "src", "components", "SkillExample.tsx"))]),
            [SkillFrontEnd.Astro] = ("astro", [
                ("HeroView.astro", Fixture("packages", "astro", "test", "skill-example", "src", "HeroView.astro")),
                ("ArticleTemplate.astro", Fixture("packages", "astro", "test", "skill-example", "src", "ArticleTemplate.astro")),
                ("Layout.astro", Fixture("packages", "astro", "test", "skill-example", "src", "Layout.astro")),
            ]),
            [SkillFrontEnd.Razor] = ("razor", [
                ("HeroView.razor", Fixture("tests", "Aronia.Razor.Tests", "SkillExamples", "HeroView.razor")),
                ("ArticleTemplate.razor", Fixture("tests", "Aronia.Razor.Tests", "SkillExamples", "ArticleTemplate.razor")),
                ("Layout.razor", Fixture("tests", "Aronia.Razor.Tests", "SkillExamples", "Layout.razor")),
            ]),
        };
        var blocks = new Regex("(?:`(?<name>[^`]+)`:\\n)?```(?<language>[a-z]+)\\n(?<code>.*?)\\n```", RegexOptions.Singleline);
        foreach (var (frontend, (language, files)) in examples)
        {
            var skill = SkillGenerator.Generate(root, [], manifest, hasModel: true, frontend).SkillMd;
            var blocksFound = blocks.Matches(skill);
            Assert.Equal(files.Length, blocksFound.Count);
            for (var i = 0; i < files.Length; i++)
            {
                Assert.Equal(language, blocksFound[i].Groups["language"].Value);
                Assert.Equal(files[i].Name, blocksFound[i].Groups["name"].Value);
                Assert.Equal(files[i].Fixture, blocksFound[i].Groups["code"].Value.TrimEnd('\n'));
            }
        }
    }

    [Fact]
    public void Every_docs_page_the_skill_names_exists_in_the_snapshot()
    {
        var manifest = ManifestLoader.Parse(File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json")), "sample");
        var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root };
        var root = AroniaCli.Build(context, () => null!);
        var library = DocLibrary.Embedded;
        var catalog = new[] { new CatalogOperation { Name = "entries.create", Effect = "write", Summary = "Create an entry." } };
        var names = 0;
        foreach (var frontend in new[] { SkillFrontEnd.TanStack, SkillFrontEnd.Astro, SkillFrontEnd.Razor, SkillFrontEnd.Unknown })
        {
            var skill = SkillGenerator.Generate(root, catalog, manifest, hasModel: true, frontend);
            foreach (var text in new[] { skill.SkillMd, skill.ReferenceMd })
            {
                foreach (Match mention in Regex.Matches(text, @"docs read ([a-z0-9][a-z0-9/.-]*)(?:#([a-z0-9-]+))?"))
                {
                    names++;
                    var page = library.Find(mention.Groups[1].Value.TrimEnd('.'));
                    Assert.True(page is not null, $"The skill names docs page '{mention.Groups[1].Value}', which isn't in the snapshot.");
                    if (mention.Groups[2].Success)
                    {
                        Assert.True(DocMarkdown.FindHeading(page!.Parsed, mention.Groups[2].Value) >= 0,
                            $"The skill names #{mention.Groups[2].Value}, which isn't a heading in {mention.Groups[1].Value}.");
                    }
                }
            }
        }
        Assert.True(names > 0);
        Assert.DoesNotContain("razor-sites", SkillGenerator.Generate(root, catalog, manifest, hasModel: true, SkillFrontEnd.TanStack).SkillMd, StringComparison.Ordinal);
    }

    [Fact]
    public void The_skill_uses_plain_aronia_commands_whatever_the_invocation_is()
    {
        var manifest = ManifestLoader.Parse(File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json")), "sample");
        var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root };
        var root = AroniaCli.Build(context, () => null!);
        Invocation.Use(new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root, ProcessPath = "/usr/bin/dotnet" });
        var dotnet = SkillGenerator.Generate(root, [], manifest, hasModel: true, SkillFrontEnd.Unknown);
        Invocation.Use(new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root, ProcessPath = "/usr/local/bin/aronia" });
        var native = SkillGenerator.Generate(root, [], manifest, hasModel: true, SkillFrontEnd.Unknown);

        Assert.Equal(dotnet.SkillMd, native.SkillMd);
        Assert.Equal(dotnet.ReferenceMd, native.ReferenceMd);
        Assert.Contains("The commands here use `aronia`: `dotnet aronia` for the .NET tool, `npx aronia-cms` for the npm package.", native.SkillMd, StringComparison.Ordinal);
        Assert.Contains("`aronia docs read topics/content-model --text`", native.SkillMd, StringComparison.Ordinal);
        Assert.Contains("`aronia docs read topics/plans --text`", native.ReferenceMd, StringComparison.Ordinal);
        Assert.DoesNotContain("npx aronia-cms docs", native.SkillMd, StringComparison.Ordinal);
    }

    [Fact]
    public void The_reference_marks_an_operation_agents_cannot_run()
    {
        var manifest = ManifestLoader.Parse(File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json")), "sample");
        var context = new CliContext { Out = TextWriter.Null, Error = TextWriter.Null, IsTerminal = false, WorkingDirectory = Repo.Root };
        var root = AroniaCli.Build(context, () => null!);
        var skill = SkillGenerator.Generate(root,
            [new CatalogOperation { Name = "sample.peopleOnly", Effect = "read", Summary = "Only people can run it.", NoAgents = true }], manifest);
        Assert.Contains("- `sample.peopleOnly` (read, no agents): Only people can run it.", skill.ReferenceMd, StringComparison.Ordinal);
    }

    [Fact]
    public void The_accepted_field_types_compile_to_every_kind_the_table_names()
    {
        var manifest = ModelCompiler.Manifest(Model);
        var kinds = Aronia.Cli.Skill.SkillGenerator.FieldTypeTable.Rows.SelectMany(r => r.Kinds).Where(k => k != "json").Distinct(StringComparer.Ordinal);
        foreach (var kind in kinds)
        {
            Assert.Contains($"\"kind\": \"{kind}\"", manifest, StringComparison.Ordinal);
        }
        var json = ModelCompiler.DiagnosticIds(Model + """
            [Entry("extra")] public sealed partial record Extra : IEntry { [Title] public required string Name { get; init; } public JsonElement? Any { get; init; } }
            """);
        Assert.Contains("ARN0023", json);
        Assert.All(json, id => Assert.Equal("ARN0023", id));
    }

    [Theory]
    [InlineData("ARN0001", "public IReadOnlyList<Link> BadLinks { get; init; } = [];")]
    [InlineData("ARN0001", "public IReadOnlyList<Ref<E>> BadRefs { get; init; } = [];")]
    [InlineData("ARN0001", "public IReadOnlyList<Asset<Image>> BadPictures { get; init; } = [];")]
    [InlineData("ARN0001", "public IReadOnlyList<Component<C>> BadComponents { get; init; } = [];")]
    [InlineData("ARN0001", "public DateTime BadWhen { get; init; }")]
    [InlineData("ARN0001", "public Refs<E>? BadOthers { get; init; }")]
    [InlineData("ARN0001", "public IReadOnlyList<int?> BadNumbers { get; init; } = [];")]
    [InlineData("ARN0001", "public IReadOnlyList<Fact>? BadFacts { get; init; }")]
    public void The_shapes_the_table_says_are_not_accepted_are_refused(string code, string field)
    {
        var source = Model.Replace("public string? Placeholder { get; init; }", field, StringComparison.Ordinal);
        Assert.Contains(code, ModelCompiler.DiagnosticIds(source));
    }

    [Fact]
    public void A_flags_enum_is_refused_and_a_list_of_an_enums_members_is_accepted()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            [Flags] public enum Options { None = 0, A = 1 }
            [Entry("e")] public sealed partial record E : IEntry { [Title] public required string Name { get; init; } public Options? Options { get; init; } }
            """;
        Assert.Contains("ARN0024", ModelCompiler.DiagnosticIds(source));
        const string plain = """
            using System.Collections.Generic;
            using Aronia;
            namespace Sample.Model;
            public sealed partial class SampleModel : IContentModel;
            public enum Options { None = 0, A = 1 }
            [Entry("e")] public sealed partial record E : IEntry { [Title] public required string Name { get; init; } public IReadOnlyList<Options> Options { get; init; } = []; }
            """;
        Assert.Empty(ModelCompiler.DiagnosticIds(plain));
    }
}
