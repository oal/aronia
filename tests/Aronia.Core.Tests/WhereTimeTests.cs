using System.Text.Json.Nodes;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>Filters on time fields, which the test model has none of: a value storage can't hold never reaches it.</summary>
public sealed class WhereTimeTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:times",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "shop", "name": "Shop", "kind": "page", "localized": false, "titleField": "name",
              "route": { "tokens": ["parent", "slug"], "tree": true },
              "fields": [
                { "key": "slug", "kind": "slug", "required": true, "builtIn": true },
                { "key": "name", "kind": "text", "required": true },
                { "key": "opensAt", "kind": "time", "filterable": true },
                { "key": "departures", "kind": "list", "filterable": true, "item": { "kind": "time" } }
              ]
            }
          ]
        }
        """);

    [Theory]
    [InlineData("""{ "opensAt": 5 }""")]
    [InlineData("""{ "opensAt": 1e200000 }""")]
    [InlineData("""{ "opensAt": { "gt": true } }""")]
    [InlineData("""{ "opensAt": { "in": ["09:00:00", 1e200000] } }""")]
    [InlineData("""{ "opensAt": { "eq": { "x": "a\u0000" } } }""")]
    [InlineData("""{ "opensAt": "a\u0000" }""")]
    [InlineData("""{ "departures": { "contains": ["09:00:00", 5] } }""")]
    public void A_time_is_compared_with_strings_only(string where)
    {
        var problem = Assert.Throws<ProblemException>(() => Parse(where));
        Assert.Contains("badInput", problem.Problem.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "opensAt": "09:00:00" }""")]
    [InlineData("""{ "opensAt": { "in": ["09:00:00", null] } }""")]
    [InlineData("""{ "departures": { "contains": ["09:00:00"] } }""")]
    public void A_time_or_null_is_compared(string where) => Assert.NotNull(Parse(where));

    private static Predicate? Parse(string where) => QueryParser.ParseWhere(JsonNode.Parse(where)!.AsObject(), [Schema.FindType("shop")!]);
}
