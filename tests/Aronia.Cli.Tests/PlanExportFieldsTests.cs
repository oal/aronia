using System.Text.Json.Nodes;
using Aronia.Cli.Manifest;
using Aronia.Cli.Plans;

namespace Aronia.Cli.Tests;

/// <summary>An entry's fields as an export writes them: what the host computes left out, references as ids, and all else as it was read.</summary>
public sealed class PlanExportFieldsTests
{
    private const string Kari = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f90";
    private const string Shared = "0195f3a2-5b1c-7d2e-8f3a-4b5c6d7e8f91";

    /// <summary>JSON with the two entries' ids, and a reference to an author as the host answers it, written in.</summary>
    private static string With(string json) => json.Replace("STUB", """{"id":"KARI","type":"author","sys":{"status":"published"}}""", StringComparison.Ordinal)
        .Replace("KARI", Kari, StringComparison.Ordinal).Replace("SHARED", Shared, StringComparison.Ordinal);

    private static readonly SchemaManifest Schema = ManifestLoader.Parse("""
        {"formatVersion":1,"hash":"h","sites":[],"types":[
          {"key":"page","kind":"page","fields":[
            {"key":"title","kind":"text"},{"key":"author","kind":"ref"},{"key":"raw","kind":"json"},{"key":"raws","kind":"list","item":{"kind":"json"}},
            {"key":"link","kind":"link"},{"key":"body","kind":"richText"},{"key":"parts","kind":"components"}]},
          {"key":"box","kind":"component","fields":[{"key":"raw","kind":"json"},{"key":"author","kind":"ref"}]}]}
        """, "test");

    private static (JsonObject Written, HashSet<string> References, HashSet<JsonNode> Nodes) Write(string fields)
    {
        var read = JsonNode.Parse(With(fields))!.AsObject();
        var before = read.ToJsonString();
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = new HashSet<JsonNode>(ReferenceEqualityComparer.Instance);
        var written = PlanExport.Fields(read, new PlanRules(Schema), Schema.Types[0], new HashSet<string> { "words" }, null, references, nodes);
        // What was read is left as it was: an image's file and a merge are read from it afterwards.
        Assert.Equal(before, read.ToJsonString());
        return (written, references, nodes);
    }

    [Theory]
    [InlineData("""{"title":"A","words":3}""", """{"title":"A"}""")]
    [InlineData("""{"author":STUB}""", """{"author":"KARI"}""")]
    // A JSON field is the site's own, whatever it looks like.
    [InlineData("""{"raw":STUB,"raws":[STUB]}""", """{"raw":STUB,"raws":[STUB]}""")]
    [InlineData("""{"link":{"kind":"external","href":"https://example.com","url":"https://example.com"}}""", """{"link":{"kind":"external","href":"https://example.com"}}""")]
    [InlineData("""{"link":{"kind":"internal","ref":STUB,"anchor":null,"query":"a=1","url":"/kari","locale":"en"}}""", """{"link":{"kind":"internal","ref":"KARI","query":"a=1"}}""")]
    [InlineData("""{"parts":[{"type":"box","key":"a","fields":{"raw":STUB,"author":STUB}},null]}""", """{"parts":[{"type":"box","key":"a","fields":{"raw":STUB,"author":"KARI"}},null]}""")]
    [InlineData("""{"parts":[{"type":"box","key":"a","sys":{"ref":"SHARED","locale":"en"},"fields":{"author":STUB}}]}""", """{"parts":[{"type":"box","key":"a","sys":{"ref":"SHARED"}}]}""")]
    [InlineData("""{"body":{"type":"doc","content":[{"type":"component","attrs":{"componentType":"box","key":"b","fields":{"raw":STUB,"author":STUB}}},{"type":"text","text":"x","marks":[]}]}}""",
        """{"body":{"type":"doc","content":[{"type":"component","attrs":{"componentType":"box","key":"b","fields":{"raw":STUB,"author":"KARI"}}},{"type":"text","text":"x","marks":[]}]}}""")]
    // A component the manifest doesn't have: its fields are walked all the same, and aren't taken for a link themselves.
    [InlineData("""{"body":{"componentType":"gone","fields":{"kind":"external","href":"/a","url":"/a"}}}""", """{"body":{"componentType":"gone","fields":{"kind":"external","href":"/a","url":"/a"}}}""")]
    public void Writes_what_a_create_step_takes(string read, string written) => Assert.Equal(With(written), Write(read).Written.ToJsonString());

    [Fact]
    public void References_are_found_in_the_order_they_are_written_in()
    {
        var (_, references, _) = Write("""{"parts":[{"type":"box","before":{"type":"box","sys":{"ref":"SHARED"}},"fields":{"author":STUB}}]}""");
        Assert.Equal([Shared, Kari], references);
    }

    [Fact]
    public void The_nodes_it_names_references_with_are_the_ones_in_the_plan()
    {
        var (written, references, nodes) = Write("""{"author":STUB,"parts":[{"type":"box","key":"a","sys":{"ref":"SHARED"}}]}""");
        Assert.Equal([Kari, Shared], references.Order());
        Assert.Equal(2, nodes.Count);
        Assert.Contains(written["author"]!, nodes);
        Assert.Contains(written["parts"]![0]!["sys"]!["ref"]!, nodes);
    }
}
