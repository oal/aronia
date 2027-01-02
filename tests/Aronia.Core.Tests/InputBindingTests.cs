using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations;

namespace Aronia.Core.Tests;

/// <summary>What a refusal of an input says: each error where it is, and never more than the input's sender can use.</summary>
public sealed class InputBindingTests
{
    private static readonly JsonElement Schema = JsonDocument.Parse(
        """
        {
          "type": "object", "additionalProperties": false, "required": ["name"],
          "properties": {
            "name": { "type": "string" },
            "steps": { "type": "array", "items": { "type": "object", "properties": { "a/b": { "type": "integer", "minimum": 1 } }, "additionalProperties": false } },
            "values": { "type": "object", "additionalProperties": { "type": "array", "items": { "type": "string" } } }
          }
        }
        """).RootElement;

    [Fact]
    public void Each_error_points_at_the_value_it_is_about()
    {
        var errors = InputBinding.Validate(Schema, JsonNode.Parse("""{ "steps": [{}, { "a/b": 0 }, { "c~d": 1 }], "values": { "x": ["a", 2] }, "other": 1 }"""));
        Assert.Equal(["/name", "/steps/1/a~1b", "/steps/2/c~0d", "/values/x/1", "/other"], errors.Select(e => e.Pointer));
        Assert.Equal("must be at least 1", errors[1].Message);
        Assert.Equal("", Assert.Single(InputBinding.Validate(Schema, 1)).Pointer);
    }

    [Fact]
    public void A_refusal_lists_the_first_errors_and_says_there_may_be_more()
    {
        var steps = new JsonArray();
        for (var i = 0; i < 300_000; i++)
        {
            steps.Add((JsonNode)1);
        }
        var input = new JsonObject { ["name"] = "n", ["steps"] = steps };
        var before = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var errors = InputBinding.Validate(Schema, input);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4 * 1024 * 1024);
        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(5));
        Assert.Equal(InputBinding.MaxErrors, errors.Count);
        Assert.Equal("/steps/49", errors[^1].Pointer);
        Assert.Contains("first 50", InputBinding.More(errors.Count), StringComparison.Ordinal);
        Assert.Equal("", InputBinding.More(49));
    }

    [Fact]
    public void An_error_doesnt_repeat_a_long_name()
    {
        var values = new JsonObject { ["x"] = 1 };
        for (var i = 0; i < 40; i++)
        {
            values = new JsonObject { [new string('n', 20_000)] = values };
        }
        var error = Assert.Single(InputBinding.Validate(Schema, new JsonObject { ["name"] = "n", [new string('p', 100_000)] = values }));
        Assert.InRange(error.Pointer.Length + error.Message.Length, 1, 1000);
    }

    [Fact]
    public void A_NUL_is_found_where_it_is()
    {
        Assert.Null(InputBinding.FindNul(JsonNode.Parse("""{ "a": ["b", 1, null] }""")));
        Assert.Equal("/a/1/b~1c", InputBinding.FindNul(JsonNode.Parse("""{ "a": ["b", { "b/c": "\u0000" }] }""")));
        Assert.Equal("", InputBinding.FindNul("\0"));
        Assert.Equal("/a", InputBinding.FindNul(new JsonObject { ["a"] = "b\0" }));
        Assert.Equal("/b", InputBinding.FindNul(JsonNode.Parse("""{ "a": "x", "b": "x\\\u0000y" }""")));
        // The escape written out, in a text: a backslash, not the character.
        Assert.Null(InputBinding.FindNul(JsonNode.Parse("""{ "a": "\\u0000", "\\u0000": "\u0001", "c": "\\\\u0000" }""")));
        Assert.Equal("/a\0", InputBinding.FindNul(JsonNode.Parse("""{ "a\u0000": 1 }""")));
    }
}
