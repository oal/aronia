using System.Text.Json.Nodes;
using Aronia.Operations.Schema;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>What an older model reads of values a newer one stored (<see cref="ApplySchemaHandler.ReadNewerKeys"/>).</summary>
public sealed class OlderModelTests
{
    private const string Cover = "\"kind\": \"enum\", \"enum\": \"Cover\"";

    private const string Covers = "\"kind\": \"list\", \"item\": { " + Cover + " }";

    private const string Text = "\"kind\": \"text\", \"format\": null";

    private static string Field(string key, string rest, string? from = null) =>
        $$"""{ "key": "{{key}}", {{rest}}, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false{{(from is null ? "" : $", \"renamedFrom\": [\"{from}\"]")}} }""";

    /// <summary>The test manifest with an article's <paramref name="fields"/>, a component type's and the members of the enum <c>Cover</c>.</summary>
    private static ContentSchema Model(string hash, string[] fields, string component, string members) => TestSchemas.With(hash,
        ("""{ "key": "summary",""", $$"""{{string.Join(", ", fields)}}, { "key": "summary","""),
        ("""
              ]
            }
          ]
        """, $$"""
              ]
            },
            {{component}}
          ],
          "enums": [ { "name": "Cover", {{members}} } ]
        """));

    private static string Card(string field, string key = "card", string? from = null) =>
        $$"""{ "key": "{{key}}", "name": "Card", "kind": "component", "localized": false, "titleField": null, "route": null, "standalone": false{{(from is null ? "" : $", \"renamedFrom\": [\"{from}\"]")}}, "fields": [ {{field}} ] }""";

    private const string Members = "\"values\": [\"image\", \"video\"]";

    private const string RenamedMembers = "\"values\": [\"photo\", \"video\"], \"renamedFrom\": { \"photo\": [\"image\"] }";

    private static ContentSchema Older(params string[] fields) => Model("sha256:older", fields, Card(Field("strap", Text)), Members);

    private static ContentTypeSchema Read(ContentSchema older, ContentSchema newer)
    {
        older.AttachHistory(new SchemaHistory(SchemaHistory.Fold(new SchemaHistoryData(), older, newer, 2), new Dictionary<string, int>()));
        ApplySchemaHandler.ReadNewerKeys(older, SchemaPlanner.Plan(older, newer));
        return older.FindType("article")!;
    }

    [Theory]
    [InlineData(true, Cover, "\"photo\"")]
    [InlineData(false, Cover, "\"photo\"")]
    [InlineData(true, Covers, "[\"photo\"]")]
    [InlineData(false, Covers, "[\"photo\"]")]
    public void Each_field_reads_its_own_value_after_a_member_with_another_fields_key_is_renamed(bool keepsImage, string kind, string stored)
    {
        string[] newer = keepsImage ? [Field("cover", kind), Field("image", Text)] : [Field("cover", kind)];
        var article = Read(Older(Field("cover", kind), Field("image", Text)), Model("sha256:newer", newer, Card(Field("strap", Text)), RenamedMembers));

        Assert.All(article.Fields, f => Assert.Empty(f.NewerKeys));
        var fields = article.Upgrade(JsonNode.Parse($$"""{ "cover": {{stored}} }""")!.AsObject());
        Assert.Null(fields["image"]);
        Assert.Equal(stored, fields["cover"]!.ToJsonString());
    }

    [Theory]
    [InlineData(Cover, "\"video\"")]
    [InlineData(Covers, "[\"video\"]")]
    [InlineData(Text, "\"A jar\"")]
    public void A_field_of_any_kind_reads_from_the_key_it_was_renamed_to(string kind, string stored)
    {
        // A member is renamed in the same plan, to check that the two are told apart.
        var article = Read(Older(Field("cover", kind), Field("image", Text), Field("other", Cover)),
            Model("sha256:newer", [Field("lead", kind, "cover"), Field("image", Text), Field("other", Cover)], Card(Field("strap", Text)), RenamedMembers));

        Assert.Equal(["lead"], article.FindField("cover")!.NewerKeys);
        Assert.Empty(article.FindField("image")!.NewerKeys);
        var fields = article.Upgrade(JsonNode.Parse($$"""{ "lead": {{stored}} }""")!.AsObject());
        Assert.Equal(stored, fields["cover"]!.ToJsonString());
        Assert.Null(fields["image"]);
    }

    [Fact]
    public void A_components_field_reads_from_the_key_it_was_renamed_to()
    {
        var older = Older(Field("card", "\"kind\": \"component\", \"components\": [\"card\"]"));
        var article = Read(older, Model("sha256:newer", [Field("card", "\"kind\": \"component\", \"components\": [\"card\"]")], Card(Field("ribbon", Text, "strap")), Members));

        Assert.Equal("""{"key":"c","type":"card","fields":{"strap":"S"}}""",
            article.FindField("card")!.UpgradeValue(JsonNode.Parse("""{ "key": "c", "type": "card", "fields": { "ribbon": "S" } }"""))!.ToJsonString());
    }

    [Fact]
    public void A_type_renamed_in_the_same_plan_changes_nothing_for_the_others()
    {
        var card = Field("card", "\"kind\": \"component\", \"components\": [\"card\"]");
        var older = Older(Field("cover", Cover), card);
        var article = Read(older, Model("sha256:newer", [Field("lead", Cover, "cover"), card.Replace("[\"card\"]", "[\"strip\"]", StringComparison.Ordinal)],
            Card(Field("ribbon", Text, "strap"), "strip", "card"), Members));

        Assert.Equal("\"video\"", article.Upgrade(JsonNode.Parse("""{ "lead": "video" }""")!.AsObject())["cover"]!.ToJsonString());
        // This model has no type 'strip' to read values of.
        Assert.Empty(older.FindType("card")!.FindField("strap")!.NewerKeys);
    }

    [Fact]
    public void A_later_newer_model_replaces_what_an_earlier_one_renamed()
    {
        var older = Older(Field("cover", Cover), Field("image", Text));
        Read(older, Model("sha256:newer", [Field("lead", Cover, "cover"), Field("image", Text)], Card(Field("strap", Text)), Members));
        // 'lead' is another field now, and 'cover' is gone.
        var article = Read(older, Model("sha256:newest", [Field("lead", Text), Field("image", Text)], Card(Field("strap", Text)), Members));

        Assert.Null(article.Upgrade(JsonNode.Parse("""{ "lead": "Led" }""")!.AsObject())["cover"]);
    }
}
