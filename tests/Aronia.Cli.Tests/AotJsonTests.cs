using System.Text.Json.Nodes;
using Aronia.Tests;

namespace Aronia.Cli.Tests;

/// <summary>The CLI ships as native AOT; what its analyzers miss about <c>JsonArray</c> is found here (<see cref="JsonArrayAdds"/>).</summary>
public sealed class AotJsonTests
{
    [Fact]
    public void The_cli_never_calls_the_generic_JsonArray_Add()
    {
        JsonArrayAdds.AssertNone(["aronia"]);
    }

    [Fact]
    public void A_collection_expression_of_another_type_is_found()
    {
        JsonArray array = [new JsonObject()];
        JsonArray nodes = [(JsonNode)new JsonObject()];
        Assert.Equal(array.Count, nodes.Count);
        var found = Assert.Single(JsonArrayAdds.In(typeof(AotJsonTests).Assembly.GetName().Name!), m => m.Contains(nameof(AotJsonTests), StringComparison.Ordinal));
        Assert.EndsWith(nameof(A_collection_expression_of_another_type_is_found), found, StringComparison.Ordinal);
    }
}
