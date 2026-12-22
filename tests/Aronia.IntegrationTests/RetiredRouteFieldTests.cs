using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Retired fields and types that new content can't do without (#338): a field the route pattern uses, one it takes from a referenced entry, the
/// reference a collection is mounted by, and a singleton's key. What has a value goes on as it was, so such a model isn't refused;
/// the plan's steps and the problems say what to do. (The build's warning, ARN0040, is in the generator tests.)
/// </summary>
public sealed class RetiredRouteFieldTests
{
    private static JsonObject Create(string type, JsonObject fields, string? site = "main")
    {
        var create = new JsonObject { ["type"] = type, ["fields"] = fields };
        if (site is not null)
        {
            create["site"] = site;
        }
        return create;
    }

    private static JsonObject Category(string slug) => Create("category", new() { ["name"] = slug, ["slug"] = slug }, site: null);

    private static JsonObject Product(string slug, string? category) =>
        Create("product", category is null ? new() { ["slug"] = slug, ["name"] = slug } : new() { ["slug"] = slug, ["name"] = slug, ["category"] = category });

    private static Action<JsonObject> Retired(string type, string field) => m => EditedModel.Field(m, type, field)["retired"] = true;

    private static async Task<string> DescriptionAsync(AroniaTestHost host, string kind, string type) =>
        (string)Assert.Single(JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray(),
            s => (string?)s!["kind"] == kind && (string?)s["type"] == type)!["description"]!;

    /// <summary>Creates an entry, which publishing refuses with a hint about the retired field.</summary>
    private static async Task RefusedAsync(AroniaTestHost host, JsonObject create, string reason, string hint)
    {
        var entry = await Entries.CreateAsync(host, create);
        var refused = (await host.Authoring.PostJson($"entries/{entry}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", reason);
        Assert.Contains(hint, (string)refused["hint"]!, StringComparison.Ordinal);
        Assert.Contains("remove [Retired]", (string)refused["hint"]!, StringComparison.Ordinal);
    }

    /// <summary>Changes a field of an entry that has the retired value, and publishes it.</summary>
    private static async Task PublishesAsync(AroniaTestHost host, string entry, string field, string value, string? locale = null)
    {
        (await Cs.PatchAsync(host, entry, null, new JsonObject { [field] = value }, locale)).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_retired_segment_holds_back_pages_without_a_value_and_the_plan_says_so()
    {
        EditedModel.Use(_ => { });
        await using var before = await EditedModel.StartAsync();
        var news = await Routes.PageAsync(before, "news", await Routes.PageAsync(before, "home"));
        await Entries.CreateAndPublishAsync(before, Create("settings", new() { ["newsPage"] = news }));
        var story = await Entries.CreateAndPublishAsync(before, Routes.Story("old"));

        EditedModel.Use(Retired("story", "publishedOn"));
        await using var host = await before.RestartAsync();
        Assert.EndsWith("until it is pruned). 'story.publishedOn' is retired, so nobody can set it: the route pattern of 'story' uses it, so its pages without a value, " +
            "new ones included, can't be published", await DescriptionAsync(host, "retire", "story"), StringComparison.Ordinal);

        await PublishesAsync(host, story, "slug", "renamed", "en");
        var page = Routes.Story("new");
        page["fields"]!.AsObject().Remove("publishedOn");
        await RefusedAsync(host, page, "requiredMissing", "'publishedOn' is retired, so nobody can set it: take it out of the route pattern");

        // As the hint says: without the field in the pattern, new pages publish, and the old one moves.
        EditedModel.Use(m =>
        {
            Retired("story", "publishedOn")(m);
            SchemaPlanTests.Type(m, "story")["route"] = new JsonObject { ["tokens"] = new JsonArray("mount:settings:newsPage", "slug"), ["tree"] = false };
        });
        await using var mended = await host.RestartAsync();
        Assert.DoesNotContain("is retired", await DescriptionAsync(mended, "route", "story"), StringComparison.Ordinal);
        page["fields"]!["slug"] = "newer";
        await Entries.CreateAndPublishAsync(mended, page);
    }

    [Fact]
    public async Task A_retired_reference_or_a_retired_field_of_its_target_holds_back_the_pages_that_need_it()
    {
        EditedModel.Use(_ => { });
        await using var before = await EditedModel.StartAsync();
        var bikes = await Entries.CreateAndPublishAsync(before, Category("bikes"));
        var product = await Entries.CreateAndPublishAsync(before, Product("old", bikes));

        EditedModel.Use(Retired("category", "slug"));
        await using var target = await before.RestartAsync();
        Assert.Contains("'category.slug' is retired, so nobody can set it: the route pattern of 'product' takes a segment from it", await DescriptionAsync(target, "retire", "category"), StringComparison.Ordinal);
        await Entries.CreateAndPublishAsync(target, Product("another", bikes));
        var boats = await Entries.CreateAndPublishAsync(target, Create("category", new() { ["name"] = "boats" }, site: null));
        var inBoats = await Entries.CreateAsync(target, Product("boat", boats));
        var refused = (await target.Authoring.PostJson($"entries/{inBoats}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Equal("Set 'category' to a published entry with a 'slug'. 'category.slug' is retired, so an entry without one can't get it: " +
            "take it out of the route pattern in the model, or remove [Retired].", (string)refused["hint"]!);

        EditedModel.Use(m =>
        {
            Retired("category", "slug")(m);
            Retired("product", "category")(m);
        });
        await using var both = await target.RestartAsync();
        Assert.Contains("'product.category' is retired, so nobody can set it: the route pattern of 'product' uses it", await DescriptionAsync(both, "retire", "product"), StringComparison.Ordinal);
        refused = (await both.Authoring.PostJson($"entries/{inBoats}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive");
        Assert.Equal("Publish the entry 'category' points to with a 'slug'. 'product.category' is retired, so if it is empty nobody can set it, and 'category.slug' is retired, " +
            "so an entry without one can't get it: take it out of the route pattern in the model, or remove [Retired].", (string)refused["hint"]!);

        EditedModel.Use(Retired("product", "category"));
        await using var host = await both.RestartAsync();
        await PublishesAsync(host, product, "slug", "renamed");
        await RefusedAsync(host, Product("new", null), "requiredRefNotLive", "if it is empty nobody can set it");
    }

    [Fact]
    public async Task The_hint_names_every_target_type_whose_field_is_retired()
    {
        // A brand is as a category, and a product's reference can point to either.
        static void Brands(JsonObject m)
        {
            var brand = SchemaPlanTests.Type(m, "category").DeepClone().AsObject();
            brand["key"] = "brand";
            m["types"]!.AsArray().Add(brand);
            EditedModel.Field(m, "product", "category")["targets"] = new JsonArray("brand", "category");
        }
        static async Task<string> HintAsync(AroniaTestHost host, string slug)
        {
            var category = await Entries.CreateAndPublishAsync(host, Create("category", new() { ["name"] = "boats" }, site: null));
            var product = await Entries.CreateAsync(host, Product(slug, category));
            return (string)(await host.Authoring.PostJson($"entries/{product}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredRefNotLive")["hint"]!;
        }
        EditedModel.Use(m =>
        {
            Brands(m);
            Retired("category", "slug")(m);
        });
        await using var one = await EditedModel.StartAsync();
        Assert.Contains(". 'category.slug' is retired, so an entry without one can't get it: ", await HintAsync(one, "first"), StringComparison.Ordinal);

        EditedModel.Use(m =>
        {
            Retired("category", "slug")(m);
            Brands(m);
        });
        await using var both = await one.RestartAsync();
        Assert.Contains(". 'brand.slug' and 'category.slug' are retired, so an entry without one can't get it: ", await HintAsync(both, "second"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retired_mount_holds_back_the_sites_where_it_is_empty()
    {
        EditedModel.Use(_ => { });
        await using var before = await EditedModel.StartAsync();
        var news = await Routes.PageAsync(before, "news", await Routes.PageAsync(before, "home"));
        await Entries.CreateAndPublishAsync(before, Create("settings", new() { ["newsPage"] = news }));
        await Entries.CreateAndPublishAsync(before, Create("settings", [], site: "docs"));

        EditedModel.Use(Retired("settings", "newsPage"));
        await using var host = await before.RestartAsync();
        Assert.Contains("'settings.newsPage' is retired, so nobody can set it: the pages of 'story' are mounted under the page it points to", await DescriptionAsync(host, "retire", "settings"), StringComparison.Ordinal);
        await Entries.CreateAndPublishAsync(host, Routes.Story("new"));
        await RefusedAsync(host, Routes.Story("new", site: "docs"), "mountNotLive", "if it is empty nobody can set it");
    }

    [Fact]
    public async Task A_singletons_retired_key_lets_no_new_one_be_created()
    {
        EditedModel.Use(_ => { });
        await using var before = await EditedModel.StartAsync();
        var panel = await Entries.CreateAndPublishAsync(before, Create("panel", new() { ["key"] = "old", ["heading"] = "Old" }));

        EditedModel.Use(Retired("panel", "key"));
        await using var host = await before.RestartAsync();
        Assert.Contains("it is the key of the singleton 'panel', so no new one can be created", await DescriptionAsync(host, "retire", "panel"), StringComparison.Ordinal);
        await PublishesAsync(host, panel, "heading", "Again");
        (await host.Authoring.PostJson("entries", Create("panel", new() { ["key"] = "new", ["heading"] = "New" }))).Problem(HttpStatusCode.BadRequest, "usage", "readOnlyField");
        var refused = (await host.Authoring.PostJson("entries", Create("panel", new() { ["heading"] = "New" }))).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("'key' is retired, so no new panel can be created", (string)refused["hint"]!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_retired_settings_type_holds_back_the_pages_mounted_by_it()
    {
        EditedModel.Use(_ => { });
        await using var before = await EditedModel.StartAsync();
        await Routes.PageAsync(before, "news", await Routes.PageAsync(before, "home"));

        EditedModel.Use(m => SchemaPlanTests.Type(m, "settings")["retired"] = true);
        await using var host = await before.RestartAsync();
        Assert.Contains("'settings' is retired, so nobody can create one: the pages of 'story' are mounted under the page its 'newsPage' points to",
            await DescriptionAsync(host, "retire", "settings"), StringComparison.Ordinal);
        (await host.Authoring.PostJson("entries", Create("settings", []))).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        await RefusedAsync(host, Routes.Story("new"), "mountNotLive", "'settings' is retired, so if there is none nobody can create one: take it out of the route pattern");
    }

    [Fact]
    public async Task A_retired_type_that_is_every_page_a_mount_can_point_to_holds_back_the_pages_mounted_by_it()
    {
        // The setting points to legal pages only, which none of are live when they are retired.
        static void OnlyLegal(JsonObject m) => EditedModel.Field(m, "settings", "newsPage")["targets"] = new JsonArray("legalPage");
        EditedModel.Use(OnlyLegal);
        await using var before = await EditedModel.StartAsync();
        await Entries.CreateAndPublishAsync(before, Create("settings", []));

        EditedModel.Use(m =>
        {
            OnlyLegal(m);
            SchemaPlanTests.Type(m, "legalPage")["retired"] = true;
        });
        await using var host = await before.RestartAsync();
        Assert.Contains("'legalPage' is retired, so nobody can create one: the pages of 'story' are mounted under the page 'settings.newsPage' points to",
            await DescriptionAsync(host, "retire", "legalPage"), StringComparison.Ordinal);
        await RefusedAsync(host, Routes.Story("new"), "mountNotLive", "'legalPage' is retired, so if there is none nobody can create one: take it out of the route pattern");
    }

    [Fact]
    public async Task A_retired_type_that_is_every_target_of_a_segment_holds_back_the_pages_that_need_it()
    {
        EditedModel.Use(_ => { });
        await using var before = await EditedModel.StartAsync();

        EditedModel.Use(m => SchemaPlanTests.Type(m, "category")["retired"] = true);
        await using var host = await before.RestartAsync();
        Assert.Contains("'category' is retired, so nobody can create one: the route pattern of 'product' takes a segment from the entry 'category' points to",
            await DescriptionAsync(host, "retire", "category"), StringComparison.Ordinal);
        (await host.Authoring.PostJson("entries", Category("bikes"))).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        var product = await Entries.CreateAsync(host, Product("new", null));
        (await host.Authoring.PostJson($"entries/{product}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
    }

    [Fact]
    public async Task Bringing_a_type_back_says_what_its_retired_fields_hold_back()
    {
        EditedModel.Use(m =>
        {
            Retired("product", "category")(m);
            SchemaPlanTests.Type(m, "product")["retired"] = true;
        });
        await using var retired = await EditedModel.StartAsync();

        EditedModel.Use(Retired("product", "category"));
        await using var back = await retired.RestartAsync();
        Assert.StartsWith("Bring the retired type 'product' back. 'product.category' is retired, so nobody can set it: the route pattern of 'product' uses it",
            await DescriptionAsync(back, "alterType", "product"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_first_plan_and_a_new_route_pattern_say_it_too_but_not_of_a_retired_type()
    {
        EditedModel.Use(Retired("story", "publishedOn"));
        await using var first = await EditedModel.StartAsync();
        Assert.Contains("'story.publishedOn' is retired", await DescriptionAsync(first, "addType", "story"), StringComparison.Ordinal);

        EditedModel.Use(m =>
        {
            Retired("story", "publishedOn")(m);
            SchemaPlanTests.Type(m, "story")["route"] = new JsonObject { ["tokens"] = new JsonArray("field:publishedOn:yyyy", "field:publishedOn:MM", "slug"), ["tree"] = false };
        });
        await using var routed = await first.RestartAsync();
        Assert.Equal(2, (await DescriptionAsync(routed, "route", "story")).Split("'story.publishedOn' is retired").Length);

        EditedModel.Use(m =>
        {
            Retired("product", "category")(m);
            SchemaPlanTests.Type(m, "product")["retired"] = true;
        });
        await using var retired = await routed.RestartAsync();
        var steps = JsonNode.Parse((await Database.ScalarTextAsync(retired, "SELECT plan::text FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1"))!)!["steps"]!.AsArray();
        Assert.DoesNotContain(steps, s => ((string)s!["description"]!).Contains("nobody can set it", StringComparison.Ordinal));
    }
}
