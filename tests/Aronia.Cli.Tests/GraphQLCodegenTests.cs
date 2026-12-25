using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aronia.Cli.Codegen;

namespace Aronia.Cli.Tests;

/// <summary>
/// Codegen's GraphQL outputs (M9-B2): the introspection module gql.tada takes, computed from the SDL the schema writer
/// gives for the manifest (the committed aronia.graphql), and trusted documents extracted from the front end's sources,
/// assembled with the fragments they use and named by the SHA-256 of their text.
/// </summary>
public sealed partial class GraphQLCodegenTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aronia-graphql-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Sdl(string manifest) => Aronia.GraphQL.Sdl.SdlWriter.Write(File.ReadAllText(Repo.PathOf(manifest.Split('/')))).Sdl;

    [Theory]
    [InlineData("samples/Example.Model/aronia.schema.json", "samples/Example.Model/aronia.graphql")]
    [InlineData("tests/Aronia.TestModel/aronia.schema.json", "tests/Aronia.TestModel/aronia.graphql")]
    public void The_CLIs_schema_writer_gives_the_committed_aronia_graphql(string manifest, string committed) =>
        Assert.Equal(File.ReadAllText(Repo.PathOf(committed.Split('/'))).Replace("\r\n", "\n", StringComparison.Ordinal), Sdl(manifest));

    [Fact]
    public void The_introspection_module_matches_the_snapshot_and_has_no_loose_types()
    {
        var module = GraphQLIntrospectionWriter.Module(Sdl("samples/Example.Model/aronia.schema.json"), "sha256:test");
        Snapshot.Match("GraphQL.Introspection.Sample", module);
        Assert.DoesNotMatch(LooseType(), module);
    }

    [Fact]
    public void The_introspection_has_the_schemas_types_unions_interfaces_inputs_and_arguments()
    {
        var schema = GraphQLIntrospectionWriter.Introspect(Sdl("tests/Aronia.TestModel/aronia.schema.json"))["__schema"]!;
        Assert.Equal("Query", (string?)schema["queryType"]!["name"]);
        var types = schema["types"]!.AsArray().ToDictionary(t => (string)t!["name"]!, t => t!);
        foreach (var scalar in new[] { "String", "Int", "Float", "Boolean", "ID", "Date", "DateTime", "JSON" })
        {
            Assert.Equal("SCALAR", (string?)types[scalar]["kind"]);
        }
        var article = types["Article"];
        Assert.Equal("OBJECT", (string?)article["kind"]);
        Assert.Equal(["Entry", "Page"], article["interfaces"]!.AsArray().Select(i => (string?)i!["name"]));
        var related = article["fields"]!.AsArray().Single(f => (string?)f!["name"] == "related")!["type"]!;
        Assert.Equal("INTERFACE", (string?)related["kind"]);
        Assert.Equal("Page", (string?)related["name"]);
        var tags = article["fields"]!.AsArray().Single(f => (string?)f!["name"] == "tags")!["type"]!;
        Assert.Equal("NON_NULL", (string?)tags["kind"]);
        Assert.Equal("LIST", (string?)tags["ofType"]!["kind"]);
        Assert.Equal("Tag", (string?)tags["ofType"]!["ofType"]!["ofType"]!["name"]);
        Assert.Contains("Article", types["Page"]["possibleTypes"]!.AsArray().Select(t => (string?)t!["name"]));
        Assert.Contains("Article", types["Entry"]["possibleTypes"]!.AsArray().Select(t => (string?)t!["name"]));
        Assert.Equal(["Faq", "Hero", "Quote"], types["Section"]["possibleTypes"]!.AsArray().Select(t => (string?)t!["name"]));
        Assert.Equal("ENUM", (string?)types["ArticleSort"]["kind"]);
        Assert.Contains("publishedOn_DESC", types["ArticleSort"]["enumValues"]!.AsArray().Select(v => (string?)v!["name"]));
        Assert.Equal("INPUT_OBJECT", (string?)types["ArticleWhere"]["kind"]);
        Assert.Contains("publishedOn", types["ArticleWhere"]["inputFields"]!.AsArray().Select(f => (string?)f!["name"]));
        // Counts by a field's values: the enum, the union and its members.
        Assert.Equal(["author", "tags", "memberPick"], types["ArticleCountBy"]["enumValues"]!.AsArray().Select(v => (string?)v!["name"]));
        Assert.Equal("UNION", (string?)types["CountedValue"]["kind"]);
        Assert.Equal(["CountedEntry", "CountedString", "CountedNumber", "CountedBoolean"], types["CountedValue"]["possibleTypes"]!.AsArray().Select(t => (string?)t!["name"]));
        var counts = types["Query"]["fields"]!.AsArray().Single(f => (string?)f!["name"] == "articleCounts")!;
        Assert.Equal(["site", "locale", "by", "where", "first"], counts["args"]!.AsArray().Select(a => (string?)a!["name"]));
        var entry = types["Query"]["fields"]!.AsArray().Single(f => (string?)f!["name"] == "entry")!;
        Assert.Equal(["id", "site", "locale"], entry["args"]!.AsArray().Select(a => (string?)a!["name"]));
        Assert.Equal("NON_NULL", (string?)entry["args"]![0]!["type"]!["kind"]);
        // A renamed field's earlier key is deprecated.
        var deprecated = types.Values.SelectMany(t => t["fields"]?.AsArray() ?? []).Where(f => (bool?)f!["isDeprecated"] == true).ToList();
        Assert.Contains(deprecated, f => (string?)f!["deprecationReason"] == "Renamed to 'heading'.");
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Documents_are_extracted_with_the_fragments_they_use_and_named_by_their_texts_hash()
    {
        Write("src/fragments.ts", """
            import { graphql } from "./graphql";
            export const AuthorFields = graphql(`
              fragment AuthorFields on Author { name ...Portrait }
            `);
            export const Portrait = graphql(`fragment Portrait on Author { portrait { url } }`);
            """);
        Write("src/routes/article.tsx", """
            const ArticleDetails = graphql(`
              query ArticleDetails($id: ID!, $where: ArticleWhere = { kind: { eq: guide } }) {
                entry(id: $id) { ... on Article { heading author { ...AuthorFields } } }
              }
            `, [AuthorFields]);
            const tagged = gql`query Tags { tags { nodes { label } } }`;
            const notGraphQL = mygraphql(`query Ignored { x }`);
            """);
        Write("src/queries/news.graphql", "query News { articles(first: 3) { nodes { heading } } }\n");
        Write("src/aronia.documents.gen.ts", "graphql(`query Generated { x }`)");
        Write("node_modules/lib/index.ts", "graphql(`query FromALibrary { x }`)");

        var files = GraphQLDocuments.Glob(_dir, "src/**/*.{ts,tsx,graphql}");
        Assert.Equal(3, files.Count);
        var documents = GraphQLDocuments.Extract(files, f => f);
        Assert.Equal(["ArticleDetails", "News", "Tags"], documents.Select(d => d.Operation));
        var article = documents[0];
        Assert.Equal("""
            query ArticleDetails($id: ID!, $where: ArticleWhere = { kind: { eq: guide } }) {
                entry(id: $id) { ... on Article { heading author { ...AuthorFields } } }
              }

            fragment AuthorFields on Author { name ...Portrait }

            fragment Portrait on Author { portrait { url } }
            """, article.Text);
        Assert.Equal(GraphQLDocuments.Id(article.Text), article.Id);
        Assert.Matches("^[0-9a-f]{64}$", article.Id);

        var manifest = JsonNode.Parse(GraphQLDocuments.Manifest(documents))!.AsObject();
        Assert.Equal(article.Text, (string?)manifest[article.Id]);
        var module = GraphQLDocuments.Module(documents, ["src/**/*.{ts,tsx,graphql}"]);
        Assert.Contains($"\"ArticleDetails\": {{\n    id: \"{article.Id}\",", module, StringComparison.Ordinal);
        Assert.Contains("satisfies TrustedDocuments", module, StringComparison.Ordinal);
        Assert.DoesNotMatch(LooseType(), module);
    }

    [Theory]
    [InlineData("missingFragment", "graphql(`query A { entry(id: \"1\") { ...Nope } }`)")]
    [InlineData("anonymousOperation", "graphql(`{ articles { nodes { heading } } }`)")]
    [InlineData("badDocument", "graphql(`mutation M { x }`)")]
    [InlineData("interpolatedDocument", "graphql(`query A { ${field} }`)")]
    [InlineData("duplicateOperation", "graphql(`query A { a }`); graphql(`query A { b }`)")]
    [InlineData("duplicateFragment", "graphql(`fragment F on X { a }`); graphql(`fragment F on X { b }`)")]
    [InlineData("badDocument", "graphql(`query A { \"unclosed }`)")]
    [InlineData("interpolatedDocument", "graphql(\"query A { \" + field + \" }\")")]
    [InlineData("badDocument", "graphql(\"query A { x }")]
    public void Documents_codegen_cant_assemble_are_refused_with_a_reason(string reason, string source)
    {
        var file = Write("bad.ts", source);
        var problem = Assert.Throws<CliProblemException>(() => GraphQLDocuments.Extract([file], f => f)).Problem;
        Assert.Equal(reason, problem.Reason);
    }

    /// <summary>graphql("…") and graphql('…') with one string literal are documents too (M10-A), unescaped as JavaScript does.</summary>
    [Fact]
    public void String_literal_documents_are_extracted()
    {
        var file = Write("strings.ts", """
            export const A = graphql("query A { entry(id: \"1\") { ...F } }", [F]);
            export const F = graphql('fragment F on Article { heading \u0023 ok\n}');
            const s = "graphql(\"query NotACall { x }\")";
            """);
        var documents = GraphQLDocuments.Extract([file], f => f);
        var a = Assert.Single(documents);
        Assert.Equal("A", a.Operation);
        Assert.Equal("query A { entry(id: \"1\") { ...F } }\n\nfragment F on Article { heading # ok\n}", a.Text);
    }

    [Fact]
    public void A_comment_naming_graphql_isnt_a_document()
    {
        var file = Write("comments.ts", """
            /** Runs the typed `graphql` call, see graphql`query X { y }` in the docs. */
            // const old = graphql(`query Old { x }`);
            const url = "http://example.com/graphql`"; const s = '/* not a comment';
            const template = `a ${ "}" } b // still a template`;
            export const Kept = graphql(`query Kept { articles { nodes { heading } } }`);
            """);
        Assert.Equal(["Kept"], GraphQLDocuments.Extract([file], f => f).Select(d => d.Operation));
    }

    /// <summary>
    /// The sample front end's committed GraphQL outputs are what codegen writes: the introspection from the committed
    /// manifest, and the trusted documents from its sources (aronia codegen in samples/ regenerates them).
    /// </summary>
    [Fact]
    public void The_sample_front_ends_graphql_modules_are_current()
    {
        static string Read(params string[] parts) => File.ReadAllText(Repo.PathOf(parts)).Replace("\r\n", "\n", StringComparison.Ordinal);
        var manifest = File.ReadAllText(Repo.PathOf("samples", "Example.Model", "aronia.schema.json"));
        var hash = Aronia.Cli.Manifest.ManifestLoader.Parse(manifest, "manifest").Hash!;
        Assert.True(Read("samples", "web", "src", "aronia.introspection.gen.ts") == GraphQLIntrospectionWriter.Module(Sdl("samples/Example.Model/aronia.schema.json"), hash),
            "samples/web/src/aronia.introspection.gen.ts is stale. Run: dotnet run --project src/Aronia.Cli -- codegen (in samples/).");
        var documents = GraphQLDocuments.Extract(GraphQLDocuments.Glob(Repo.PathOf("samples"), "web/src/**/*.{ts,tsx}"), f => f);
        Assert.Contains(documents, d => d.Operation == "ArticleDetails");
        Assert.True(Read("samples", "web", "src", "aronia.documents.gen.ts") == GraphQLDocuments.Module(documents, ["web/src/**/*.{ts,tsx}"]),
            "samples/web/src/aronia.documents.gen.ts is stale. Run: dotnet run --project src/Aronia.Cli -- codegen (in samples/).");
        Assert.True(Read("samples", "web", "src", "aronia.documents.json") == GraphQLDocuments.Manifest(documents),
            "samples/web/src/aronia.documents.json is stale. Run: dotnet run --project src/Aronia.Cli -- codegen (in samples/).");
    }

    [GeneratedRegex(@"\b(any|unknown)\b")]
    private static partial Regex LooseType();
}
