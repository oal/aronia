using System.Globalization;
using System.Text.Json;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>End times read alongside a row: <c>[[locale, time]]</c>, often an empty array.</summary>
public sealed class StoredPublishUntilTests
{
    [Fact]
    public void Empty_inputs_and_empty_arrays_read_as_no_times()
    {
        Assert.Empty(StoredPublishUntil.Parse(null));
        Assert.Empty(StoredPublishUntil.Parse(""));
        Assert.Empty(StoredPublishUntil.Parse("[]"));
        Assert.Empty(StoredPublishUntil.Parse(" \n[ \t ]\r\n "));
        Assert.Empty(StoredPublishUntil.Parse("{}"));
        Assert.Empty(StoredPublishUntil.Parse("[[]]"));
    }

    [Fact]
    public void Valid_pairs_keep_order_convert_offsets_and_skip_other_rows()
    {
        var parsed = StoredPublishUntil.Parse("""
            [["nb","2026-01-02T03:04:05+02:00"],["en","2026-06-01T00:00:00Z"],["fr","not a date"],
             ["de","2026-01-01T00:00:00+00:00",1],["es",123],"x",null,["it","2026-12-31T23:59:59-05:00"]]
            """);
        Assert.Equal(
            [
                ("nb", new DateTimeOffset(2026, 1, 2, 1, 4, 5, TimeSpan.Zero)),
                ("en", new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)),
                ("it", new DateTimeOffset(2027, 1, 1, 4, 59, 59, TimeSpan.Zero)),
            ],
            parsed);
        Assert.All(parsed, row => Assert.Equal(TimeSpan.Zero, row.Until.Offset));
    }

    [Fact]
    public void Malformed_json_throws_as_before()
    {
        Assert.ThrowsAny<JsonException>(() => StoredPublishUntil.Parse("["));
        Assert.ThrowsAny<JsonException>(() => StoredPublishUntil.Parse("not json"));
        Assert.ThrowsAny<JsonException>(() => StoredPublishUntil.Parse("[\v]"));
        Assert.ThrowsAny<JsonException>(() => StoredPublishUntil.Parse("[\f]"));
        Assert.ThrowsAny<JsonException>(() => StoredPublishUntil.Parse("[\u00A0]"));
        Assert.ThrowsAny<JsonException>(() => StoredPublishUntil.Parse("\v[]"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("123")]
    [InlineData("\"text\"")]
    [InlineData("true")]
    public void A_primitive_is_not_a_list_of_times(string json) => Assert.Empty(StoredPublishUntil.Parse(json));

    [Fact]
    public void An_empty_array_allocates_nothing()
    {
        for (var i = 0; i < 100; i++)
        {
            _ = StoredPublishUntil.Parse("[]");
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var notEmpty = 0;
        for (var i = 0; i < 1000; i++)
        {
            if (StoredPublishUntil.Parse("[]").Count != 0)
            {
                notEmpty++;
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, notEmpty);
        Assert.True(allocated == 0, $"StoredPublishUntil.Parse(\"[]\") allocated {allocated} bytes over 1000 calls");
    }
}
