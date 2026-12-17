using System.Text.Json.Nodes;
using Aronia.Query;
using Aronia.Schema;

namespace Aronia.Core.Tests;

/// <summary>What an older model reads of values a newer one stored (<see cref="ContentSchema.Follow"/>), and who reads them.</summary>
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

    private static ContentTypeSchema Read(ContentSchema older, ContentSchema newer) => Followed(older, newer).FindType("article")!;

    /// <summary>The older model as a host goes by it once the newer one is applied.</summary>
    private static ContentSchema Followed(ContentSchema older, ContentSchema newer)
    {
        var history = new SchemaHistory(SchemaHistory.Fold(new SchemaHistoryData(), older, newer, 2), new Dictionary<string, int>());
        var copy = older.With(history);
        newer.AttachHistory(history);
        copy.Follow(newer, SchemaPlanner.Plan(copy, newer));
        return copy;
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
        var followed = Followed(older, Model("sha256:newer", [Field("lead", Cover, "cover"), card.Replace("[\"card\"]", "[\"strip\"]", StringComparison.Ordinal)],
            Card(Field("ribbon", Text, "strap"), "strip", "card"), Members));

        Assert.Equal("\"video\"", followed.FindType("article")!.Upgrade(JsonNode.Parse("""{ "lead": "video" }""")!.AsObject())["cover"]!.ToJsonString());
        // This model has no type 'strip' to read values of.
        Assert.Empty(followed.FindType("card")!.FindField("strap")!.NewerKeys);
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

    private static string Admitting(string field, params string[] names) =>
        $"{field[..^1]}, \"visibility\": [{string.Join(", ", names.Select(n => $"\"{n}\""))}] }}";

    private static ContentSchema Newer(params string[] fields) => Model("sha256:newer", fields, Card(Field("strap", Text)), Members);

    private static string Admitted(FieldSchema field)
    {
        var readers = new (string Name, Reader Reader)[]
        {
            ("anyone", Reader.Anonymous), ("signedIn", Reader.WithGroups([])), ("members", Reader.WithGroups(["members"])), ("patrons", Reader.WithGroups(["patrons"])),
            ("both", Reader.WithGroups(["members", "patrons"])), ("preview", Reader.Preview),
        };
        return string.Join(" ", readers.Where(r => field.Admits(r.Reader)).Select(r => r.Name));
    }

    [Theory]
    [InlineData("", "", "anyone signedIn members patrons both preview")]
    [InlineData("", "signedIn", "signedIn members patrons both preview")]
    [InlineData("", "patrons", "patrons both preview")]
    [InlineData("", "nobody", "")]
    [InlineData("members", "", "members both preview")]
    [InlineData("members", "signedIn", "members both preview")]
    [InlineData("members", "members,patrons", "members both preview")]
    [InlineData("members", "patrons", "both preview")]
    [InlineData("members", "nobody", "")]
    [InlineData("nobody", "members", "")]
    public void A_field_admits_the_readers_both_models_admit(string own, string applied, string expected)
    {
        static string With(string field, string names) => names.Length == 0 ? field : Admitting(field, names.Split(','));
        foreach (var (key, from) in new[] { ("cover", (string?)null), ("lead", "cover") })
        {
            var article = Read(Older(With(Field("cover", Text), own), Field("image", Text)), Newer(With(Field(key, Text, from), applied), Field("image", Text)));
            Assert.Equal(expected, Admitted(article.FindField("cover")!));
            Assert.Null(article.FindField("image")!.Visibility);
        }
    }

    [Fact]
    public void A_field_follows_every_applied_field_whose_values_it_could_read()
    {
        // Renamed, with the attribute gone again in the model after it: only the key history says what it was.
        var older = Older(Field("cover", Text), Field("image", Text, "picture"));
        var between = Newer(Field("lead", Text, "cover"), Field("image", Text, "picture"));
        var newest = Model("sha256:newest", [Admitting(Field("lead", Text), "members"), Field("image", Text), Admitting(Field("picture", Text), "patrons")], Card(Field("strap", Text)), Members);
        var data = SchemaHistory.Fold(SchemaHistory.Fold(new SchemaHistoryData(), older, between, 2), between, newest, 3);
        var history = new SchemaHistory(data, new Dictionary<string, int>());
        older = older.With(history);
        newest.AttachHistory(history);
        older.Follow(newest, SchemaPlanner.Plan(older, newest));

        Assert.Equal("members both preview", Admitted(older.FindType("article")!.FindField("cover")!));
        // The key it was renamed from is another field's now.
        Assert.Equal("patrons both preview", Admitted(older.FindType("article")!.FindField("image")!));
    }

    [Fact]
    public void A_search_leaves_out_a_field_the_applied_model_narrows()
    {
        static string Searchable(string field) => field[..^1] + ", \"searchable\": \"A\" }";
        var older = Older(Searchable(Field("cover", Text)), Searchable(Field("image", Text)));
        Assert.Equal(["cover", "image"], QueryEngine.SearchFields(older)["article"].Select(f => f.Key).Take(2));
        var followed = Followed(older, Newer(Admitting(Searchable(Field("cover", Text)), "members"), Searchable(Field("image", Text))));
        Assert.DoesNotContain("cover", QueryEngine.SearchFields(followed)["article"].Select(f => f.Key));
    }

    [Fact]
    public void Only_the_model_followed_last_counts_and_the_host_keeps_its_own_unchanged()
    {
        var older = Older(Field("cover", Text), Field("image", Text));
        Assert.Equal("members both preview", Admitted(Read(older, Newer(Admitting(Field("lead", Text, "cover"), "members"), Field("image", Text))).FindField("cover")!));
        // 'lead' is a field of its own in the next.
        var article = Read(older, Model("sha256:newest", [Field("cover", Text), Admitting(Field("lead", Text), "patrons"), Admitting(Field("image", Text), "members")], Card(Field("strap", Text)), Members));
        Assert.Null(article.FindField("cover")!.Visibility);
        Assert.Equal("members both preview", Admitted(article.FindField("image")!));

        var own = older.FindType("article")!;
        Assert.All(own.Fields, f => Assert.Null(f.Visibility));
        Assert.All(own.Fields, f => Assert.Empty(f.NewerKeys));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_plan_compares_what_the_models_declare(bool untitled)
    {
        // Without [Title] the title comes from the text fields every reader gets, so those count in a plan too.
        ContentSchema Titled(ContentSchema model) => untitled
            ? ContentSchema.Parse(System.Text.RegularExpressions.Regex.Replace(model.Json, "\"titleField\":\\s*\"heading\"", "\"titleField\":null")) : model;
        var older = Titled(Older(Field("cover", Text)));
        var newer = Titled(Newer(Admitting(Field("cover", Text), "members")));
        Assert.Equal(untitled, newer.FindType("article")!.TitleField is null);
        var steps = SchemaPlanner.Plan(older, newer).Steps.Select(s => s.Description);
        var followed = Followed(older, newer);
        Assert.Equal(steps, SchemaPlanner.Plan(followed, newer).Steps.Select(s => s.Description));
    }
}
