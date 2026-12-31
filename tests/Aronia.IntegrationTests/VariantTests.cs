using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// An entry has an invariant part and a variant per locale. Each part has its own shared draft, versions and publish
/// state; an entry is live in a locale when its invariant part and that locale's variant are published.
/// </summary>
public sealed class VariantTests
{
    private static async Task AddNbAsync(AroniaTestHost host, string id, JsonObject? fields = null)
    {
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["fields"] = fields ?? new JsonObject { ["heading"] = "Hjem", ["slug"] = "home" },
        })).Expect(HttpStatusCode.Created);
    }

    private static async Task<DateTimeOffset?> UntilAsync(AroniaTestHost host, string id, string locale = "")
    {
        var value = await Database.ScalarTextAsync(host, "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", Guid.Parse(id), locale);
        return value is null ? null : DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task Publishing_only_en_leaves_a_complete_nb_draft_unpublished()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Home, changed" } }))
            .Expect(HttpStatusCode.OK);

        var published = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("en") }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en"], published["published"]!["parts"]!.AsArray().Select(p => (string?)p!["locale"]).ToList());
        Assert.Equal("Home, changed", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Problem(HttpStatusCode.NotFound, "not_found", "route");
        Assert.Equal("unpublished", (string?)(await host.Authoring.GetJson($"entries/{root}?locale=nb")).Expect(HttpStatusCode.OK).Json["sys"]!["status"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(root)));
    }

    [Fact]
    public async Task Validating_chosen_locales_accepts_an_invalid_unticked_draft_and_reports_it_when_selected()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        // A draft write takes an incomplete variant; publishing it would refuse it.
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "home" });

        var enOnly = (await host.Authoring.PostJson($"entries/{root}/validate", new JsonObject { ["locales"] = new JsonArray("en") }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)enOnly["valid"]!, enOnly.ToJsonString());
        var nbOnly = (await host.Authoring.PostJson($"entries/{root}/validate", new JsonObject { ["locales"] = new JsonArray("nb") }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)nbOnly["valid"]!);
        Assert.Equal("requiredMissing", (string?)nbOnly["problem"]!["reason"]);
        var error = Assert.Single(nbOnly["problem"]!["errors"]!.AsArray());
        Assert.Equal("nb", (string?)error!["locale"]);
        Assert.Equal("/fields/heading", (string?)error["pointer"]);

        // With no locales chosen, every pending variant is validated, and the same nb problem is reported.
        var every = (await host.Authoring.PostJson($"entries/{root}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)every["valid"]!);
        Assert.Contains(every["problem"]!["errors"]!.AsArray(), e => (string?)e!["locale"] == "nb" && (string?)e["code"] == "requiredMissing");

        // The English-only publish still succeeds.
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        Assert.Equal("unpublished", (string?)(await host.Authoring.GetJson($"entries/{root}?locale=nb")).Expect(HttpStatusCode.OK).Json["sys"]!["status"]);
    }

    [Fact]
    public async Task Validating_and_publishing_choose_the_invariant_part_and_locales_as_publish_takes_them()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root, new JsonObject { ["slug"] = "home" });
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Home, changed" } }))
            .Expect(HttpStatusCode.OK);
        // An invalid invariant draft (a required field is unset).
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["unset"] = new JsonArray("publishedOn") }))
            .Expect(HttpStatusCode.OK);

        var withInvariant = (await host.Authoring.PostJson($"entries/{root}/validate",
            new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)withInvariant["valid"]!);
        var invariantError = Assert.Single(withInvariant["problem"]!["errors"]!.AsArray());
        Assert.Equal(("requiredMissing", (string?)null), ((string?)invariantError!["code"], (string?)invariantError["locale"]));

        var withoutInvariant = (await host.Authoring.PostJson($"entries/{root}/validate",
            new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = false })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)withoutInvariant["valid"]!, withoutInvariant.ToJsonString());

        // An empty locales list is the invariant part alone: it still reports the invariant draft, not nb's.
        var invariantOnly = (await host.Authoring.PostJson($"entries/{root}/validate",
            new JsonObject { ["locales"] = new JsonArray() })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)invariantOnly["valid"]!);
        Assert.All(invariantOnly["problem"]!["errors"]!.AsArray(), e => Assert.Null((string?)e!["locale"]));
        // Neither locales nor invariant: nothing is validated, and it is valid.
        var none = (await host.Authoring.PostJson($"entries/{root}/validate",
            new JsonObject { ["locales"] = new JsonArray(), ["invariant"] = false })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)none["valid"]!, none.ToJsonString());

        // Publishing with the same selection publishes only en and leaves the invariant draft and nb behind.
        var published = (await host.Authoring.PostJson($"entries/{root}/publish",
            new JsonObject { ["locales"] = new JsonArray("en"), ["invariant"] = false })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en"], published["published"]!["parts"]!.AsArray().Select(p => (string?)p!["locale"]).ToList());
        Assert.Equal("Home, changed", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
        Assert.Equal("2027-03-01", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["publishedOn"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(root)));
    }

    [Fact]
    public async Task Validating_with_keeps_all_pending_parts_of_another_entry()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var first = await Entries.CreateAndPublishAsync(host, Entries.Article("first", "First", author, parent: root));
        var second = await Entries.CreateAsync(host, Entries.Article("second", "Second", author, parent: root));
        await AddNbAsync(host, second, new JsonObject { ["slug"] = "second" });

        var valid = (await host.Authoring.PostJson($"entries/{first}/validate", new JsonObject { ["locales"] = new JsonArray("en") }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)valid["valid"]!, valid.ToJsonString());
        var together = (await host.Authoring.PostJson($"entries/{first}/validate",
            new JsonObject { ["locales"] = new JsonArray("en"), ["with"] = new JsonArray(second) })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)together["valid"]!);
        Assert.Contains(together["problem"]!["errors"]!.AsArray(),
            e => (string?)e!["entry"] == second && (string?)e!["locale"] == "nb" && (string?)e!["code"] == "requiredMissing");
    }

    [Fact]
    public async Task PublishUntilLocales_chooses_the_end_time_parts_beside_the_published_locales()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        async Task DraftEnAsync(string heading) =>
            (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = heading } }))
                .Expect(HttpStatusCode.OK);

        // [] sets the whole entry's time (the invariant part's) even beside named locales.
        var whole = host.Clock.GetUtcNow().AddHours(2).ToString("O");
        await DraftEnAsync("Home, changed");
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntil"] = whole,
            ["publishUntilLocales"] = new JsonArray(),
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(DateTimeOffset.Parse(whole, System.Globalization.CultureInfo.InvariantCulture), await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root, "nb"));
        var nbView = (await host.Authoring.GetJson($"entries/{root}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(DateTimeOffset.Parse(whole, System.Globalization.CultureInfo.InvariantCulture), (DateTimeOffset)nbView["sys"]!["publishUntil"]!);
        Assert.Null(nbView["sys"]!["publishUntilLocale"]);

        // A named locale sets that variant's own time only.
        var nbOnly = host.Clock.GetUtcNow().AddHours(3).ToString("O");
        await DraftEnAsync("Home, changed again");
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntil"] = nbOnly,
            ["publishUntilLocales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(DateTimeOffset.Parse(whole, System.Globalization.CultureInfo.InvariantCulture), await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));
        Assert.Equal(DateTimeOffset.Parse(nbOnly, System.Globalization.CultureInfo.InvariantCulture), await UntilAsync(host, root, "nb"));
        var enView = (await host.Authoring.GetJson($"entries/{root}?locale=en")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(enView["sys"]!["publishUntilLocale"]);
    }

    [Fact]
    public async Task Omitted_publishUntilLocales_keeps_the_published_locales_as_the_end_time_parts()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Home, changed" } }))
            .Expect(HttpStatusCode.OK);

        var until = host.Clock.GetUtcNow().AddHours(2).ToString("O");
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntil"] = until,
        })).Expect(HttpStatusCode.OK);
        Assert.Null(await UntilAsync(host, root));
        Assert.Equal(DateTimeOffset.Parse(until, System.Globalization.CultureInfo.InvariantCulture), await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root, "nb"));
    }

    [Fact]
    public async Task PublishUntilLocales_names_an_existing_variant_when_an_end_time_is_set_and_does_nothing_without_one()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        await AddNbAsync(host, root);
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Home, changed" } }))
            .Expect(HttpStatusCode.OK);

        var until = host.Clock.GetUtcNow().AddHours(2).ToString("O");
        var refused = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntil"] = until,
            ["publishUntilLocales"] = new JsonArray("de"),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("The locale 'de' isn't one of the entry's site locales.", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));

        // An empty locale is refused as setPublishUntil refuses it, not taken for the invariant part.
        var empty = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntil"] = until,
            ["publishUntilLocales"] = new JsonArray(""),
        })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("The locale '' isn't one of the entry's site locales.", (string?)empty["detail"], StringComparison.Ordinal);
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root, "nb"));

        // No publishUntil: publishUntilLocales has no effect, not even its locale check.
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("en"),
            ["publishUntilLocales"] = new JsonArray("de"),
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(2, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1 AND locale IN ('en', 'nb')", Guid.Parse(root)));
        Assert.Null(await UntilAsync(host, root));
        Assert.Null(await UntilAsync(host, root, "en"));
        Assert.Null(await UntilAsync(host, root, "nb"));
    }

    [Fact]
    public async Task A_new_entry_is_written_in_the_default_locale_and_live_only_there()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)en["entry"]!["locale"]);
        Assert.Equal("en", (string?)en["entry"]!["sys"]!["requestedLocale"]);
        JsonAssert.Empty(en["entry"]!["sys"]!["alternates"]);
        // Fallback locales don't get routes.
        (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Problem(HttpStatusCode.NotFound, "not_found", "route");

        var read = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("en", (string?)read["locale"]);
        Assert.Equal(["en"], JsonAssert.Strings(read["sys"]!["locales"]));
        var nb = (await host.Authoring.GetJson($"entries/{root}?locale=nb")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unpublished", (string?)nb["sys"]!["status"]);
        Assert.Null(nb["fields"]!["heading"]);
        Assert.Equal("2027-03-01", (string?)nb["fields"]!["publishedOn"]);
    }

    [Fact]
    public async Task Variants_publish_independently_and_report_each_others_urls()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var added = (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject
        {
            ["locale"] = "nb",
            ["from"] = "en",
            ["fields"] = new JsonObject { ["heading"] = "Hjem" },
        })).Expect(HttpStatusCode.Created).Json;
        Assert.Equal("Hjem", (string?)added["entry"]!["fields"]!["heading"]);
        Assert.Equal("home", (string?)added["entry"]!["fields"]!["slug"]);
        Assert.Equal("unpublished", (string?)added["entry"]!["sys"]!["status"]);

        // A draft change in en doesn't ride along when nb is published.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Home, changed" } })).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en", "nb"], JsonAssert.Strings(published["published"]!["locales"]));
        Assert.Equal("nb", (string?)Assert.Single(published["published"]!["parts"]!.AsArray())!["locale"]);

        var nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal("Hjem", (string?)nb["fields"]!["heading"]);
        Assert.Equal("nb", (string?)nb["locale"]);
        Assert.Equal("/en", (string?)nb["sys"]!["alternates"]!["en"]);
        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!;
        Assert.Equal("Home", (string?)en["fields"]!["heading"]);
        Assert.Equal("/nb", (string?)en["sys"]!["alternates"]!["nb"]);

        var authoring = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changed", (string?)authoring["sys"]!["status"]);
        Assert.Equal("/nb", (string?)authoring["sys"]!["alternates"]!["nb"]);
    }

    [Fact]
    public async Task Invariant_fields_are_shared_by_every_locale()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        // Written through the nb read, published as the invariant part alone.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["publishedOn"] = "2027-04-01" } })).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray() })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(Assert.Single(published["published"]!["parts"]!.AsArray())!["locale"]);

        foreach (var path in new[] { "/en", "/nb" })
        {
            var entry = (await host.Query.GetJson($"sites/docs/resolve?path={path}")).Expect(HttpStatusCode.OK).Json["entry"]!;
            Assert.Equal("2027-04-01", (string?)entry["fields"]!["publishedOn"]);
        }
    }

    [Fact]
    public async Task A_variant_cant_go_live_before_the_invariant_part()
    {
        await using var host = await Hosts.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var id = await Entries.CreateAsync(host, Entries.Article("home", "Home", author));

        var problem = (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["invariant"] = false }))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "invariantNotPublished");
        Assert.Equal("entries.publish", (string?)problem["fix"]!["operation"]);
        Assert.True((bool)problem["fix"]!["input"]!["invariant"]!);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1", Guid.Parse(id)));

        // Publishing the invariant part alone makes the entry live nowhere yet.
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["locales"] = new JsonArray() })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1", Guid.Parse(id)));
        (await host.Authoring.PostJson($"entries/{id}/publish", new JsonObject { ["invariant"] = false })).Expect(HttpStatusCode.OK);
        (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Writing_a_new_locale_creates_its_variant_and_adding_one_twice_conflicts()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);

        var written = (await host.Authoring.PatchJson($"entries/{root}", new JsonObject
        {
            ["locale"] = "nb",
            ["set"] = new JsonObject { ["heading"] = "Hjem", ["slug"] = "hjem" },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["en", "nb"], JsonAssert.Strings(written["entry"]!["sys"]!["locales"]));
        Assert.Equal("Hjem", (string?)written["entry"]!["fields"]!["heading"]);

        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb" })).Problem(HttpStatusCode.Conflict, "conflict", "variantExists");
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "de" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["locale"] = "de", ["set"] = new JsonObject { ["heading"] = "x" } })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_read_in_a_locale_combines_the_revisions_of_both_parts()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        var start = (long)(await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json["sys"]!["revision"]!;

        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = "2027-05-01" } })).Expect(HttpStatusCode.OK);
        var afterInvariant = (await host.Authoring.GetJson($"entries/{root}")).Expect(HttpStatusCode.OK).Json;
        // One revision sequence per entry: publishes take numbers too, so the read moves on past the start.
        Assert.True((long)afterInvariant["sys"]!["revision"]! > start);

        // A patch based on the revision before the invariant change still applies to a localized field ...
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "New" }, ["baseRevision"] = start })).Expect(HttpStatusCode.OK);
        // ... but not to the invariant field that changed since.
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = "2027-06-01" }, ["baseRevision"] = start }))
            .Problem(HttpStatusCode.Conflict, "conflict", "fieldConflict");
    }

    [Fact]
    public async Task Unpublishing_a_variant_keeps_the_other_locales_live_and_its_content_as_a_draft()
    {
        await using var host = await Hosts.StartAsync();
        var (_, root) = await Entries.DocsRootAsync(host);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["heading"] = "Hjem" } })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var unpublished = (await host.Authoring.PostJson($"entries/{root}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("unpublished", (string?)unpublished["entry"]!["sys"]!["status"]);
        Assert.Equal("Hjem", (string?)unpublished["entry"]!["fields"]!["heading"]);

        // The path was published once: route history reports it gone (a 404), rather than serving another locale.
        (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Problem(HttpStatusCode.NotFound, "not_found", "gone");
        var en = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json["entry"]!;
        JsonAssert.Empty(en["sys"]!["alternates"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));

        // Publishing again brings it back.
        (await host.Authoring.PostJson($"entries/{root}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Equal("Hjem", (string?)(await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["heading"]);
    }

    [Fact]
    public async Task References_fall_back_through_the_sites_locale_chain()
    {
        await using var host = await Hosts.StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        // The tag is live in en only; the article's nb variant shows it through the nb → en fallback.
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = "Guides" } });
        (await host.Authoring.PatchJson($"entries/{root}", new JsonObject { ["set"] = new JsonObject { ["tags"] = new JsonArray(tag) } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{root}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{root}/publish")).Expect(HttpStatusCode.OK);

        var nb = (await host.Query.GetJson("sites/docs/resolve?path=/nb")).Expect(HttpStatusCode.OK).Json["entry"]!;
        var stub = Assert.Single(nb["fields"]!["tags"]!.AsArray())!;
        Assert.Equal(tag, (string?)stub["id"]);
        Assert.Equal("tag", (string?)stub["type"]);
        Assert.Equal("Guides", (string?)stub["sys"]!["title"]);
        Assert.Equal("Kari", (string?)nb["fields"]!["author"]!["sys"]!["title"]);
        Assert.Equal(author, (string?)nb["fields"]!["author"]!["id"]);
    }
}
