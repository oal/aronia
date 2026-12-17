using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;
using Aronia.TestStorage;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry not written in its site's default locale (English here) is summarised in the first locale it has: listings,
/// the tree and changesets show its title, status and URL there, and sorting by title sorts by what they show.
/// </summary>
public sealed class SummaryLocaleTests
{
    [Fact]
    public async Task An_entry_without_the_default_locale_is_summarised_in_one_it_has()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var english = await Entries.CreateAndPublishAsync(host, Entries.Article("middle", "Middle", author, parent: root));
        var live = await Entries.CreateAndPublishAsync(host, Norwegian("aapent", "Aapent", author, root));
        var draft = await Entries.CreateAsync(host, Norwegian("zoologi", "Zoologi", author, root));

        var found = (await host.Authoring.GetJson("entries?type=article&sort=title")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal([live, english, draft], found.Select(i => (string)i!["id"]!).Where(id => id != root));
        AssertSummary(found, live, "nb", "Aapent", "published");
        AssertSummary(found, draft, "nb", "Zoologi", "unpublished");
        AssertSummary(found, english, "en", "Middle", "published");
        Assert.EndsWith("aapent", (string?)found.Single(i => (string?)i!["id"] == live)!["url"]);

        // The tree, read in the default locale and in one only some pages have.
        var tree = (await host.Authoring.GetJson("sites/docs/tree")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        AssertSummary(tree, live, "nb", "Aapent", "published");
        var norwegian = (await host.Authoring.GetJson("sites/docs/tree?locale=nb")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        AssertSummary(norwegian, root, "nb", "Hjem", "published");
        AssertSummary(norwegian, english, "en", "Middle", "published");

        // A changeset names it too.
        var changeset = await Cs.CreateAsync(host, "Winter");
        (await Cs.PatchAsync(host, live, changeset, new JsonObject { ["heading"] = "Stengt" }, "nb")).Expect(HttpStatusCode.OK);
        var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Stengt", (string?)diff["entries"]![0]!["title"]);
        var view = (await host.Authoring.GetJson($"entries?type=article&changeset={changeset}&sort=title")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal([english, live, draft], view.Select(i => (string)i!["id"]!).Where(id => id != root));
        AssertSummary(view, live, "nb", "Stengt", "changed");

        // Unpublished, and not drafted in a changeset: still named there, by where it was last published.
        var gone = await Entries.CreateAndPublishAsync(host, Norwegian("borte", "Borte", author, root));
        (await host.Authoring.PostConfirmed($"entries/{gone}/unpublish")).Expect(HttpStatusCode.OK);
        var empty = await Cs.CreateAsync(host, "Empty");
        view = (await host.Authoring.GetJson($"entries?type=article&changeset={empty}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        AssertSummary(view, gone, "nb", "Borte", "unpublished");
        (await host.Authoring.PostJson($"entries/{gone}/delete")).Expect(HttpStatusCode.OK);

        // Given the default locale, it is summarised there again.
        (await host.Authoring.PostJson($"entries/{live}/locales", new JsonObject { ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = "Open", ["slug"] = "open" } })).Expect(HttpStatusCode.Created);
        found = (await host.Authoring.GetJson("entries?type=article&sort=title")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        AssertSummary(found, live, "en", "Open", "unpublished");
        Assert.Equal([english, live, draft], found.Select(i => (string)i!["id"]!).Where(id => id != root));
    }

    [Fact]
    public async Task The_migration_derives_the_title_keys_of_entries_without_the_default_locale_again()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "A Postgres migration from before SQLite storage.");
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);
        var live = await Entries.CreateAndPublishAsync(host, Norwegian("fjell", "Fjell", author, root));
        // As a database from before has them.
        await Database.ExecuteAsync(host, "UPDATE aronia.entry_find_keys SET default_title_key = NULL WHERE entry_id = $1::uuid", Guid.Parse(live));

        var assembly = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Aronia.Postgres");
        await using var stream = assembly.GetManifestResourceStream("Aronia.Postgres.Migrations.0012_summary_locale.sql")!;
        using var reader = new StreamReader(stream);
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("SET search_path = aronia; " + await reader.ReadToEndAsync(TestContext.Current.CancellationToken), connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entry_find_keys WHERE entry_id = $1::uuid AND default_title_key IS DISTINCT FROM 'fjell'", Guid.Parse(live)));
    }

    private static JsonObject Norwegian(string slug, string heading, string author, string parent)
    {
        var article = Entries.Article(slug, heading, author, parent: parent);
        article["locale"] = "nb";
        return article;
    }

    private static void AssertSummary(JsonArray items, string id, string locale, string title, string status)
    {
        var item = items.Single(i => (string?)i!["id"] == id)!;
        Assert.Equal((locale, title, status), ((string?)item["locale"], (string?)item["title"], (string?)item["status"]));
    }
}
