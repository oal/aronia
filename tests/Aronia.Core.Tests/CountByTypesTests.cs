using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Counting over several types at once: their lists by one name have to hold the same kind of item, which the test model's do.</summary>
public sealed class CountByTypesTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:lists",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "walk", "name": "Walk", "kind": "entry", "localized": false, "titleField": "name",
              "fields": [
                { "key": "name", "kind": "text", "required": true },
                { "key": "stops", "kind": "list", "filterable": true, "item": { "kind": "text" } },
                { "key": "labels", "kind": "list", "filterable": true, "item": { "kind": "text" } }
              ]
            },
            {
              "key": "ride", "name": "Ride", "kind": "entry", "localized": false, "titleField": "name",
              "fields": [
                { "key": "name", "kind": "text", "required": true },
                { "key": "stops", "kind": "list", "filterable": true, "item": { "kind": "geo" } },
                { "key": "labels", "kind": "list", "filterable": true, "item": { "kind": "text" } }
              ]
            }
          ]
        }
        """);

    [Theory]
    [InlineData("walk", "ride")]
    [InlineData("ride", "walk")]
    public void Lists_of_different_items_are_refused_whichever_type_comes_first(string first, string second)
    {
        ContentTypeSchema[] types = [Schema.FindType(first)!, Schema.FindType(second)!];
        var problem = Assert.Throws<ProblemException>(() => QueryParser.ParseCountBy("stops", types)).Problem;
        Assert.Contains("notFilterable", problem.Reason, StringComparison.Ordinal);
        Assert.Equal("Fields to count by here: labels.", problem.Hint);
        Assert.Equal("labels", QueryParser.ParseCountBy("labels", types).Content!.Key);
    }

    [Fact]
    public void Text_lists_of_one_type_are_counted() => Assert.Equal("stops", QueryParser.ParseCountBy("stops", [Schema.FindType("walk")!]).Content!.Key);
}
