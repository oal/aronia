using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;
using Aronia.Query;

namespace Aronia.Core.Tests;

/// <summary>JSON someone sent: half a surrogate pair and a property given twice are malformed, and everything else parses as it always did.</summary>
public sealed class RequestJsonTests
{
    [Theory]
    [InlineData("""{"a":"\ud800"}""", "The text at byte 5 holds half of a surrogate pair.")]
    [InlineData("""{"a":"x \udc00 y"}""", "half of a surrogate pair")]
    [InlineData("""{"a":"\ude00\ud83d"}""", "half of a surrogate pair")]
    [InlineData("""{"\ud800":1}""", "half of a surrogate pair")]
    [InlineData("""{"a":[{"b":{"\udc00":1}}]}""", "half of a surrogate pair")]
    [InlineData("""{"a":[{"b":"\n","c":["\u00e5","\ud800"]}]}""", "half of a surrogate pair")]
    [InlineData("""{"\ud800":1,"\ud800":2}""", "half of a surrogate pair")]
    [InlineData("\"\\ud800\"", "half of a surrogate pair")]
    [InlineData("""{"a":1,"a":1}""", "Duplicate property 'a'")]
    [InlineData("""{"a":1,"\u0061":2}""", "Duplicate property 'a'")]
    [InlineData("""{"😀":1,"\ud83d\ude00":2}""", "Duplicate property")]
    [InlineData("""{"a":[{"b":{"c":null,"c":null}}]}""", "Duplicate property 'c'")]
    public void Half_a_surrogate_pair_and_a_repeated_property_are_malformed(string json, string message)
    {
        Assert.Contains(message, Assert.ThrowsAny<JsonException>(() => RequestJson.Parse(json)).Message, StringComparison.Ordinal);
        Assert.ThrowsAny<JsonException>(() => RequestJson.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("{\"a\":\"x\u00ff\"}")]
    [InlineData("{\"\u00ff\":1}")]
    [InlineData("{\"a\":\"\\u0061\u00ff\"}")]
    public void Bytes_that_arent_UTF_8_are_malformed(string latin1) =>
        Assert.Equal("The text isn't valid UTF-8.", Assert.Throws<JsonException>(() => RequestJson.Parse(Encoding.Latin1.GetBytes(latin1))).Message);

    /// <summary>An MCP message is parsed by the library that receives it: the same rules, on what it parsed.</summary>
    [Theory]
    [InlineData("""{"a":"\ud800"}""", "The text at '/a' holds half of a surrogate pair.")]
    [InlineData("""{"a":[{"b/~":["\u00e5","\udc00"]}]}""", "The text at '/a/0/b~1~0/1' holds half of a surrogate pair.")]
    [InlineData("""{"\ud800":1}""", "A property name in the object at the top level holds half of a surrogate pair.")]
    [InlineData("""{"a":{"\ud800":1}}""", "A property name in the object at '/a' holds half of a surrogate pair.")]
    [InlineData("\"\\ud800\"", "The text at the top level holds half of a surrogate pair.")]
    [InlineData("""{"a":1,"a":1}""", "The object at the top level has a property given twice.")]
    [InlineData("""{"a":[{"b":1,"\u0062":2}]}""", "The object at '/a/0' has a property given twice.")]
    [InlineData("{\"a\":\"x\u00ff\"}", "The text at '/a' isn't valid UTF-8.")]
    [InlineData("{\"a\":{\"\u00ff\":1}}", "A property name in the object at '/a' isn't valid UTF-8.")]
    public void JSON_parsed_elsewhere_is_checked_by_the_same_rules(string latin1, string message) =>
        Assert.Equal(message, Assert.Throws<JsonException>(() => RequestJson.Check(JsonNode.Parse(Encoding.Latin1.GetBytes(latin1)))).Message);

    [Fact]
    public void Long_names_cost_a_check_nothing_and_are_cut_in_its_message()
    {
        var name = new string('a', 100_000);
        var items = string.Join(',', Enumerable.Repeat("1", 100_000));
        var node = JsonNode.Parse($$"""{"{{name}}":[{{items}},"\ud800"]}""");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var message = Assert.Throws<JsonException>(() => RequestJson.Check(node)).Message;
        // Naming each item's place on the way would take 20 GB.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100_000_000);
        Assert.Equal($"The text at '/{new string('a', 199)}…' holds half of a surrogate pair.", message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"a":[1,true,null,"\ud83d\ude00 \\ud800"],"b":{"a":1.5e3},"\u0063\ud83d\ude00":{"a":""}}""")]
    public void Well_formed_JSON_parsed_elsewhere_passes_unchanged(string json)
    {
        var node = JsonNode.Parse(json);
        RequestJson.Check(node);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), node));
    }

    [Theory]
    [InlineData("""{"a":"\ud83d\ude00 and 😀"}""", """{"a":"😀 and 😀"}""")]
    [InlineData("""{"\u0061\ud83d\ude00":1}""", """{"a😀":1}""")]
    [InlineData("""{"a":"\\ud800 \"\n\u00e5"}""", """{"a":"\\ud800 \"\nå"}""")]
    [InlineData("""{"a":{"b":1},"c":[{"b":1},{"b":1}],"A":{"\u0062":2}}""", """{"a":{"b":1},"c":[{"b":1},{"b":1}],"A":{"b":2}}""")]
    public void Whole_characters_and_a_property_of_other_objects_are_read(string json, string same) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(same), RequestJson.Parse(json)));

    [Theory]
    [InlineData("")]
    [InlineData("nope")]
    [InlineData("""{"\u0061":""")]
    [InlineData("""{"a":"\uzzzz"}""")]
    [InlineData("""{"a":"\u0061"} x""")]
    [InlineData("""{"a":"\u0061",}""")]
    public void Other_malformed_JSON_says_what_it_always_said(string json) =>
        Assert.Equal(Assert.ThrowsAny<JsonException>(() => JsonNode.Parse(json)).Message, Assert.ThrowsAny<JsonException>(() => RequestJson.Parse(json)).Message);

    [Theory]
    [InlineData("")]
    [InlineData("\\u0061")]
    public void The_depth_limit_is_the_parsers_own(string text)
    {
        static string Nested(int depth, string text) => new string('[', depth) + $"\"{text}\"" + new string(']', depth);
        Assert.NotNull(RequestJson.Parse(Nested(64, text)));
        Assert.Equal(Assert.ThrowsAny<JsonException>(() => JsonNode.Parse(Nested(65, text))).Message, Assert.ThrowsAny<JsonException>(() => RequestJson.Parse(Nested(65, text))).Message);
    }

    /// <summary>A cursor's body is looked at before its signature is checked.</summary>
    [Theory]
    [InlineData("""{"q":"\ud800"}""")]
    [InlineData("""{"q":"x","q":"x"}""")]
    public void A_cursor_made_of_malformed_JSON_names_no_query(string body) =>
        Assert.False(QueryCursor.Matches(Convert.ToBase64String(Encoding.UTF8.GetBytes(body)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".x", "x"));
}
