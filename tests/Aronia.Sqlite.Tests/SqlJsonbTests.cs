using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Json;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// The keys of stored JSON are ordered as Postgres's jsonb orders them (shorter UTF-8 key first, then ordinal), and the
/// text is exactly what the JsonNode-based writer produced. The reference below is that writer.
/// </summary>
public sealed class SqlJsonbTests(ITestOutputHelper output)
{
    // The previous implementation, kept as the reference for every byte.
    private static string ReferenceJsonb(string json) => ReferenceOrdered(StoredJson.Parse(json));

    private static string ReferenceOrdered(JsonNode? node)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            ReferenceWrite(writer, node);
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void ReferenceWrite(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                writer.WriteStartObject();
                foreach (var (key, value) in o.OrderBy(p => Encoding.UTF8.GetByteCount(p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(key);
                    ReferenceWrite(writer, value);
                }
                writer.WriteEndObject();
                break;
            case JsonArray a:
                writer.WriteStartArray();
                foreach (var item in a)
                {
                    ReferenceWrite(writer, item);
                }
                writer.WriteEndArray();
                break;
            case null:
                writer.WriteNullValue();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }

    private static readonly string[] Cases =
    [
        "{}",
        "{\"only\":1}",
        "{\"bbb\":1,\"a\":2,\"cc\":3,\"aa\":4,\"b\":5,\"\":6}",
        "{\"outer\":{\"longer\":{\"z\":1,\"yy\":2,\"x\":3},\"k\":[1,2,3]},\"a\":true}",
        "{\"é\":\"café\",\"日\":\"日本語\",\"a\":\"😀\",\"ø\":\"naïve\",\"ab\":\"Å\"}",
        "{\"<tag>\":\"<b>&'\\\"</b>\",\"a\":\"x < y & z > w 'q' \\\"r\\\"\",\"slash\":\"a/b\"}",
        "{\"a\":\"line\\nbreak\\ttab\\u0001\\u001f\\\"quote\\\"\\\\slash\\u2028\\u2029\"}",
        "{\"n\":[0,-0,1,-1,42,12345678901234567890,1.5,-0.25,1e10,1.5E-3,0.0]}",
        "{\"z\":true,\"a\":false,\"m\":null,\"arr\":[1,\"x\",null,{\"b\":2,\"a\":1},[true,false]]}",
        "[{\"b\":1,\"a\":2},\"é\",null,3.5e2]",
        "\"top-level string with <&> and é\"",
        // More properties than are sorted in place.
        $"{{{string.Join(',', Enumerable.Range(0, 40).Select(n => $"\"{new string((char)('a' + n * 7 % 26), 1 + n * 5 % 4)}{n}\":{n}"))}}}",
        $"{{{string.Join(',', Enumerable.Range(0, 16).Select(n => $"\"k{n * 11 % 16}\":{n}"))}}}",
        "123.4500e+2",
        "true",
        "false",
        "null",
        "{\"\\u00e9\":\"escaped key\",\"a\":\"\\u003c\\u0026\\u003e\"}",
    ];

    private static string BuildLargeDocument(int minimumLength)
    {
        var builder = new StringBuilder(minimumLength + 512);
        builder.Append("{\"title\":\"A large <document> & its \\\"parts\\\"\",\"sections\":[");
        var i = 0;
        while (builder.Length < minimumLength)
        {
            if (i > 0)
            {
                builder.Append(',');
            }
            builder.Append("{\"id\":").Append(i)
                .Append(",\"heading\":\"Blåbær ").Append(i)
                .Append(" <em>norsk</em> & café\",\"order\":").Append(i * 3)
                .Append(",\"ratio\":").Append(i).Append(".5e-2")
                .Append(",\"visible\":").Append(i % 2 == 0 ? "true" : "false")
                .Append(",\"extra\":").Append(i % 7 == 0 ? "null" : $"\"{'é' + new string('x', i % 11)}\"")
                .Append(",\"nested\":{\"longKey\":\"line\\n").Append(i).Append("\",\"s\":[1,2,3],\"k\":\"日\"}}");
            i++;
        }
        builder.Append("]}");
        return builder.ToString();
    }

    [Fact]
    public void Jsonb_of_a_string_matches_the_json_node_reference()
    {
        foreach (var json in Cases)
        {
            var expected = ReferenceJsonb(json);
            var actual = (string)Sql.Jsonb(json).Value!;
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Jsonb_of_a_node_matches_the_json_node_reference()
    {
        foreach (var json in Cases)
        {
            var node = JsonNode.Parse(json, documentOptions: StoredJson.Options)!;
            var expected = ReferenceOrdered(node);
            var actual = (string)Sql.Jsonb(node).Value!;
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void Jsonb_of_a_large_document_matches_the_json_node_reference()
    {
        var json = BuildLargeDocument(100_000);
        Assert.True(json.Length >= 100_000);
        Assert.Equal(ReferenceJsonb(json), (string)Sql.Jsonb(json).Value!);
        var node = JsonNode.Parse(json, documentOptions: StoredJson.Options)!;
        Assert.Equal(ReferenceOrdered(node), (string)Sql.Jsonb(node).Value!);
    }

    [Fact]
    public void Jsonb_refuses_duplicate_keys_malformed_json_and_deep_nesting()
    {
        Assert.ThrowsAny<JsonException>(() => Sql.Jsonb("{\"a\":1,\"a\":2}"));
        Assert.ThrowsAny<JsonException>(() => Sql.Jsonb("{"));
        Assert.ThrowsAny<JsonException>(() => Sql.Jsonb(new string('[', 1002) + new string(']', 1002)));
        Assert.Equal("[]", (string)Sql.Jsonb("[]").Value!);
        Assert.Equal("{}", (string)Sql.Jsonb(" { } ").Value!);
    }

    [Fact]
    public void Jsonb_orders_by_utf8_byte_length_then_ordinal()
    {
        Assert.Equal("{\"\":4,\"a\":2,\"b\":3,\"aa\":1}", (string)Sql.Jsonb("{\"aa\":1,\"a\":2,\"b\":3,\"\":4}").Value!);
        // "é" is two UTF-8 bytes, like "ab"; ordinal compares the decoded UTF-16 text, where 'a' comes before 'é'.
        // The default writer encoder escapes non-ASCII as \uXXXX (uppercase hex).
        Assert.Equal("{\"a\":1,\"ab\":2,\"\\u00E9\":3,\"\\u65E5\":4}", (string)Sql.Jsonb("{\"日\":4,\"é\":3,\"ab\":2,\"a\":1}").Value!);
    }

    [Fact]
    public void TextArray_and_TextRows_keep_the_json_node_output()
    {
        string?[] values = ["plain", "", null, "café 😀", "<b>&'\"</b>", "line\nbreak\t\u0001", "a/b"];
        var expectedArray = new JsonArray([.. values.Select(v => (JsonNode?)v)]).ToJsonString();
        Assert.Equal(expectedArray, (string)Sql.TextArray(values).Value!);
        Assert.Equal(expectedArray, (string)Sql.NullableTextArray(values).Value!);

        string?[][] rows =
        [
            ["one", "two"],
            [null, "é<&>\""],
            [],
            ["line\nbreak", "\\"],
        ];
        var expectedRows = new JsonArray([.. rows.Select(row => (JsonNode?)new JsonArray([.. row.Select(v => (JsonNode?)v)]))]).ToJsonString();
        Assert.Equal(expectedRows, (string)Sql.TextRows(rows).Value!);
    }

    [Fact]
    public void Jsonb_of_a_100_kb_string_does_not_build_a_json_node_tree()
    {
        var json = BuildLargeDocument(100_000);
        var reference = ReferenceJsonb(json);
        const int Iterations = 10;

        // Warm up the code and the pools before measuring.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(reference, (string)Sql.Jsonb(json).Value!);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        long length = 0;
        for (var i = 0; i < Iterations; i++)
        {
            length += ((string)Sql.Jsonb(json).Value!).Length;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var perCall = allocated / Iterations;
        output.WriteLine($"Sql.Jsonb(string) of {json.Length} chars: {allocated} bytes over {Iterations} calls ({perCall} bytes/call)");
        Assert.Equal(reference.Length * Iterations, length);

        // The old implementation built a JsonNode tree and LINQ sorters per object (2.66 MB per call). This bound
        // leaves room for the parsed document, the writer's buffer and the result string, and no tree.
        Assert.True(perCall < 1_200_000, $"Sql.Jsonb(string) of {json.Length} chars allocated {perCall} bytes per call ({allocated} over {Iterations} calls)");
    }
}
