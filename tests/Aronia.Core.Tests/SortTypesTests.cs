using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Sorting over several types: a shared sortable field doesn't have to be filterable in each of them.</summary>
public sealed class SortTypesTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:sort",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "walk", "name": "Walk", "kind": "entry", "localized": false, "titleField": "name",
              "fields": [
                { "key": "name", "kind": "text", "required": true },
                { "key": "summary", "kind": "text", "sortable": true }
              ]
            },
            {
              "key": "ride", "name": "Ride", "kind": "entry", "localized": false, "titleField": "name",
              "fields": [
                { "key": "name", "kind": "text", "required": true },
                { "key": "summary", "kind": "text", "sortable": true, "filterable": true }
              ]
            }
          ]
        }
        """);

    [Fact]
    public void A_sortable_field_different_filterability_in_the_queried_types_still_sorts_as_the_content_field()
    {
        ContentTypeSchema[] types = [Schema.FindType("walk")!, Schema.FindType("ride")!];
        var ascending = Assert.Single(QueryParser.ParseSort("summary", types));
        Assert.Equal("summary", ascending.Field.Content?.Key);
        Assert.Null(ascending.Field.System);
        var descending = Assert.Single(QueryParser.ParseSort("-summary", types));
        Assert.Equal("summary", descending.Field.Content?.Key);
        Assert.True(descending.Descending);
    }
}
