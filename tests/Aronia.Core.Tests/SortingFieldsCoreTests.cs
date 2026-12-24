using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>The one rule for a sortable text field, the marker it puts in the startup rebuild and the index names it gets.</summary>
public sealed class SortingFieldsCoreTests
{
    private const string Manifest = """
        {
          "formatVersion": 1,
          "hash": "sha256:fields",
          "sites": [ { "id": "main", "locales": ["en", "nb"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "article", "name": "Article", "kind": "entry", "localized": false, "titleField": "heading",
              "fields": [
                { "key": "heading", "kind": "text", "required": true },
                { "key": "summary", "kind": "text", "required": false },
                { "key": "lede", "kind": "text", "required": false, "sortable": true },
                { "key": "subtitle", "kind": "text", "required": false, "filterable": true, "sortable": true },
                { "key": "deck", "kind": "text", "required": false, "sortable": true, "renamedFrom": ["blurb"] },
                { "key": "legacy", "kind": "text", "required": false, "sortable": true, "retired": true },
                { "key": "rank", "kind": "number", "format": "int32", "required": false, "sortable": true },
                { "key": "slug", "kind": "slug", "required": true, "sortable": true }
              ]
            },
            {
              "key": "holder", "name": "Holder", "kind": "entry", "localized": false, "titleField": "name",
              "fields": [
                { "key": "name", "kind": "text", "required": true },
                { "key": "slug", "kind": "slug", "required": true, "sortable": true }
              ]
            }
          ]
        }
        """;

    private static ContentSchema Schema => ContentSchema.Parse(Manifest);

    private static ContentSchema With(string hash, params (string From, string To)[] edits)
    {
        var json = Manifest.Replace("\"sha256:fields\"", $"\"{hash}\"", StringComparison.Ordinal);
        foreach (var (from, to) in edits)
        {
            Assert.Contains(from, json, StringComparison.Ordinal);
            json = json.Replace(from, to, StringComparison.Ordinal);
        }
        return ContentSchema.Parse(json);
    }

    [Fact]
    public void Only_sortable_text_fields_sort_by_key()
    {
        var article = Schema.FindType("article")!;
        Assert.True(article.FindField("lede")!.SortsByKey);
        Assert.True(article.FindField("subtitle")!.SortsByKey);
        Assert.True(article.FindField("deck")!.SortsByKey);
        Assert.True(article.FindField("legacy")!.SortsByKey);
        Assert.False(article.FindField("heading")!.SortsByKey);
        Assert.False(article.FindField("summary")!.SortsByKey);
        Assert.False(article.FindField("rank")!.SortsByKey);
        Assert.False(article.FindField("slug")!.SortsByKey);
    }

    /// <summary>A text field is filtered by its value's index and sorted by its key's, so the step names what the index it makes or drops was for.</summary>
    [Theory]
    [InlineData("", "f", "Index 'article.summary' for filtering (aronia_f_article_summary)")]
    [InlineData("", "s", "Index 'article.summary' for sorting (aronia_s_article_summary)")]
    [InlineData("", "fs", "Index 'article.summary' for filtering and sorting (aronia_f_article_summary, aronia_s_article_summary)")]
    [InlineData("s", "fs", "Index 'article.summary' for filtering (aronia_f_article_summary)")]
    [InlineData("f", "fs", "Index 'article.summary' for sorting (aronia_s_article_summary)")]
    [InlineData("fs", "s", "Drop the index of 'article.summary' (queries that filter on it stop being supported)")]
    [InlineData("fs", "f", "Drop the index of 'article.summary' (queries that sort on it stop being supported)")]
    [InlineData("fs", "", "Drop the index of 'article.summary' (queries that filter or sort on it stop being supported)")]
    [InlineData("f", "s", "Drop the index of 'article.summary' (queries that filter on it stop being supported)")]
    [InlineData("s", "f", "Drop the index of 'article.summary' (queries that sort on it stop being supported)")]
    public void A_plans_index_step_says_what_the_index_is_for(string before, string after, string description)
    {
        const string Plain = """{ "key": "summary", "kind": "text", "required": false }""";
        static string Field(string attributes) => Plain.Replace(" }", (attributes.Contains('f') ? ", \"filterable\": true" : "") + (attributes.Contains('s') ? ", \"sortable\": true" : "") + " }", StringComparison.Ordinal);

        var step = Assert.Single(SchemaPlanner.Plan(With("sha256:before", (Plain, Field(before))), With("sha256:after", (Plain, Field(after)))).Steps, s => s.Kind == SchemaStepKind.Index);
        Assert.Equal(description, step.Description);
        var creates = description.StartsWith("Index", StringComparison.Ordinal);
        Assert.Equal((creates, creates), (step.ConsumerSafe, step.ExpandCompatible));
    }

    [Fact]
    public void A_documents_keys_are_its_title_and_every_sortable_text_field_in_its_locale()
    {
        var article = Schema.FindType("article")!;
        var fields = new JsonObject
        {
            ["heading"] = "Hjem", ["summary"] = "Om", ["lede"] = "Ålesund", ["subtitle"] = "Ørsta",
            ["blurb"] = "Aasen", ["deck"] = null, ["rank"] = 7, ["slug"] = "hjem",
        };
        var keys = DocumentSortKeys.Of(article, fields, "Hjem", "nb");
        Assert.Equal(["deck", "lede", "legacy", "subtitle", "sys.title"], keys.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(SortKeys.Of("Hjem", "nb"), (string?)keys["sys.title"]);
        Assert.Equal(SortKeys.Of("Ålesund", "nb"), (string?)keys["lede"]);
        Assert.Equal(SortKeys.Of("Ørsta", "nb"), (string?)keys["subtitle"]);
        Assert.Equal("!!", (string?)keys["legacy"]);
        // The current key (a JSON null) wins over the earlier one; a missing current key reads the earlier key.
        Assert.Equal(SortKeys.Of(null, "nb"), (string?)keys["deck"]);
        fields.Remove("deck");
        Assert.Equal(SortKeys.Of("Aasen", "nb"), (string?)DocumentSortKeys.Of(article, fields, "Hjem", "nb")["deck"]);
        Assert.Equal("!!", (string?)DocumentSortKeys.Of(article, new JsonObject { ["lede"] = "" }, "Hjem", "nb")["lede"]);
    }

    [Fact]
    public void The_startup_marker_names_the_key_version_and_every_sortable_text_field_per_type()
    {
        var marker = DocumentSortKeys.MarkerFor(Schema);
        Assert.StartsWith($"v{SortKeys.Version}:sys.title|", marker, StringComparison.Ordinal);
        Assert.Contains("article:deck,lede,legacy,subtitle", marker, StringComparison.Ordinal);
        Assert.DoesNotContain("heading", marker, StringComparison.Ordinal);
        Assert.DoesNotContain("rank", marker, StringComparison.Ordinal);
        Assert.Equal(marker, DocumentSortKeys.MarkerFor(Schema));
        Assert.NotEqual(marker, DocumentSortKeys.MarkerFor(With("sha256:no-subtitle",
            ("\"filterable\": true, \"sortable\": true", "\"filterable\": true"))));
        Assert.NotEqual(marker, DocumentSortKeys.MarkerFor(With("sha256:renamed", ("\"key\": \"deck\"", "\"key\": \"caption\""))));
        // A type without sortable text fields (only a sortable slug) adds nothing to the marker.
        Assert.DoesNotContain("holder:", marker, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rebuild_extracts_every_sorter_field_key_its_value_may_be_stored_under()
    {
        Assert.Equal(["blurb", "deck", "lede", "legacy", "subtitle"], DocumentSortKeys.ExtractionKeys(Schema));
    }

    [Fact]
    public void Sort_key_index_names_stay_unique_and_within_postgres_63_bytes()
    {
        var type = new string('t', 40);
        var field = new string('f', 40);
        var value = SchemaPlanner.IndexName(type, field);
        var key = SchemaPlanner.SortKeyIndexName(type, field);
        Assert.Equal(63, value.Length);
        Assert.Equal(63, key.Length);
        Assert.NotEqual(value, key);
        Assert.NotEqual(SchemaPlanner.SortKeyIndexName(type, field), SchemaPlanner.SortKeyIndexName(type, field + "x"));
        Assert.Equal("aronia_f_article_subtitle", SchemaPlanner.IndexName("article", "subtitle"));
        Assert.Equal("aronia_s_article_subtitle", SchemaPlanner.SortKeyIndexName("article", "subtitle"));
    }

    [Fact]
    public void A_sortable_text_field_cursor_value_must_be_a_key_and_a_number_keeps_its_json()
    {
        var article = Schema.FindType("article")!;
        var text = new SortKey(new QueryField("lede", null, article.FindField("lede")), false);
        Assert.True(QueryParser.IsSortValue(text, null));
        Assert.True(QueryParser.IsSortValue(text, SortKeys.Of("Ålesund", "nb")));
        Assert.True(QueryParser.IsSortValue(text, "!!"));
        Assert.False(QueryParser.IsSortValue(text, "not a key"));
        Assert.False(QueryParser.IsSortValue(text, new string('x', SortKeys.MaxLength + 1)));
        var rank = new SortKey(new QueryField("rank", null, article.FindField("rank")), false);
        Assert.True(QueryParser.IsSortValue(rank, "7"));
        Assert.False(QueryParser.IsSortValue(rank, new string('x', SortKeys.MaxLength + 1)));
        Assert.True(QueryParser.UsesSortKeys(text));
        Assert.False(QueryParser.UsesSortKeys(rank));
        Assert.True(QueryParser.UsesSortKeys(new SortKey(new QueryField("title", SystemField.Title, null), false)));
    }
}
