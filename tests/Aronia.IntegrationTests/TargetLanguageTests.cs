using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Sqlite;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// [RequiresTargetLanguage] on a reference field (issue 837): publishing an entry requires every target of a marked
/// field to have a variant in each language the entry will be live in. The variant needn't be live, a fallback language
/// doesn't count, and existence is judged in the published layer (published state, shared drafts, and the variants a
/// changeset adds).
/// </summary>
public sealed class TargetLanguageTests
{
    private static JsonObject Mark(JsonObject field)
    {
        field["requiresTargetLanguage"] = true;
        return field;
    }

    private static void Mark(JsonObject manifest, string type, string field) =>
        Mark(EditedModel.Field(manifest, type, field));

    private static JsonObject RefField(string key) => JsonNode.Parse($$"""
        { "key": "{{key}}", "kind": "ref", "format": null, "required": false, "nullable": true, "localized": false,
          "default": null, "constraints": {}, "builtIn": false, "targets": ["tag"], "requiresTargetLanguage": true }
        """)!.AsObject();

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string entry, string locale, JsonObject? fields = null, string? changeset = null)
    {
        var body = new JsonObject { ["locale"] = locale };
        if (fields is not null)
        {
            body["fields"] = fields;
        }
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PostJson($"entries/{entry}/locales", body);
    }

    private static Task<Reply> PublishAsync(AroniaTestHost host, string entry) =>
        host.Authoring.PostJson($"entries/{entry}/publish");

    private static async Task<string> TagAsync(AroniaTestHost host, string label = "Guides")
    {
        var tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } });
        return tag;
    }

    private static async Task<string> PublishedTagAsync(AroniaTestHost host, string label = "Guides")
    {
        var tag = await TagAsync(host, label);
        (await PublishAsync(host, tag)).Expect(HttpStatusCode.OK);
        return tag;
    }

    private static JsonObject Problem(Reply reply, params (string Pointer, string Locale, string Target)[] expected)
    {
        var problem = reply.Problem(HttpStatusCode.UnprocessableEntity, "validation", "targetLanguageMissing");
        var errors = problem["errors"]!.AsArray();
        Assert.Equal(expected.Length, errors.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var (pointer, locale, target) = expected[i];
            var error = errors[i]!;
            Assert.Equal(pointer, (string?)error["pointer"]);
            Assert.Equal("targetLanguageMissing", (string?)error["code"]);
            Assert.Equal(locale, (string?)error["locale"]);
            Assert.Equal(target, (string?)error["target"]);
            Assert.Contains(target, (string?)error["message"], StringComparison.Ordinal);
            Assert.Contains(locale, (string?)error["message"], StringComparison.Ordinal);
        }
        Assert.Contains("entries.addLocale", (string?)problem["hint"], StringComparison.Ordinal);
        Assert.Equal("entries.addLocale", (string?)problem["fix"]!["operation"]);
        Assert.Equal(expected[0].Target, (string?)problem["fix"]!["input"]!["entry"]);
        return problem;
    }

    [Fact]
    public async Task A_marked_reference_requires_the_targets_variant_in_each_language_the_entry_will_be_live_in()
    {
        EditedModel.Use(m => Mark(m, "article", "author"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        // The author is live in en only: its en document is still the ordinary fallback for nb, which the required
        // reference accepts, but [RequiresTargetLanguage] does not.
        var problem = Problem(await PublishAsync(host, article), ("/fields/author", "nb", author));
        Assert.Contains("nb", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains(author, (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Contains("'author'", (string?)problem["detail"], StringComparison.Ordinal);

        // Its fix adds the variant to the target; the variant is a draft, and doesn't need to be live.
        var input = problem["fix"]!["input"]!;
        (await AddLocaleAsync(host, (string)input["entry"]!, (string)input["locale"]!)).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'nb' AND published_version_id IS NOT NULL", author));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'nb'", author));
    }

    [Fact]
    public async Task A_target_without_localized_fields_and_an_empty_reference_pass_while_a_missing_list_item_fails()
    {
        EditedModel.Use(m =>
        {
            Mark(m, "article", "related");
            Mark(m, "article", "tags");
        });
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var landing = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "docs"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("child", "Child", author, parent: landing));
        // An empty optional reference and an empty list pass.
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["related"] = landing } })).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "barn", ["heading"] = "Barn" })).Expect(HttpStatusCode.Created);
        // A target whose type has no localized fields always passes; an empty reference too.
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);

        var empty = await Entries.CreateAndPublishAsync(host, Entries.Article("empty", "Empty", author, parent: article));
        (await AddLocaleAsync(host, empty, "nb", new JsonObject { ["slug"] = "tom", ["heading"] = "Tom" })).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, empty)).Expect(HttpStatusCode.OK);

        // A marked list requires every target: the item's pointer names it, and the mark is separate from required.
        var tag = await PublishedTagAsync(host);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["tags"] = new JsonArray(tag) } })).Expect(HttpStatusCode.OK);
        Problem(await PublishAsync(host, article), ("/fields/tags/0", "nb", tag));
    }

    [Fact]
    public async Task References_in_components_lists_nested_components_and_matched_lists_count()
    {
        EditedModel.Use(m =>
        {
            Mark(m, "formInput", "tag");
            SchemaPlanTests.Type(m, "faqItem")["fields"]!.AsArray().Add(RefField("badge"));
        });
        await using var host = await EditedModel.StartAsync();
        var tag = await PublishedTagAsync(host);
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));

        // A matched list and an ordinary component list both hold a marked reference in a formInput.
        JsonObject Inputs(string label) => new()
        {
            ["title"] = label == "Form" ? "Form" : "Skjema",
            ["inputs"] = new JsonArray(new JsonObject
            {
                ["type"] = "formInput", ["key"] = "a",
                ["fields"] = new JsonObject { ["label"] = label, ["tag"] = tag },
            }),
            ["ordinary"] = new JsonArray(new JsonObject
            {
                ["type"] = "formInput", ["key"] = "b",
                ["fields"] = new JsonObject { ["label"] = label, ["tag"] = tag },
            }),
        };
        var form = await Entries.CreateAsync(host, new JsonObject { ["type"] = "form", ["fields"] = Inputs("Form") });
        (await PublishAsync(host, form)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, form, "nb", Inputs("Skjema"))).Expect(HttpStatusCode.Created);
        // The tag is live in en only: the en publish passed, the nb publish names both lists.
        Problem(await PublishAsync(host, form), ("/fields/inputs/0/fields/tag", "nb", tag), ("/fields/ordinary/0/fields/tag", "nb", tag));

        // A nested component inside a component list.
        JsonObject FaqSection() => new()
        {
            ["type"] = "faq", ["key"] = "f",
            ["fields"] = new JsonObject
            {
                ["items"] = new JsonArray(new JsonObject
                {
                    ["type"] = "faqItem", ["key"] = "i",
                    ["fields"] = new JsonObject { ["question"] = "Why?", ["answer"] = new JsonObject { ["$markdown"] = "Because." }, ["badge"] = tag },
                }),
            },
        };
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject
        {
            ["sections"] = new JsonArray(FaqSection()),
        }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject
        {
            ["slug"] = "hjem", ["heading"] = "Hjem", ["sections"] = new JsonArray(FaqSection()),
        })).Expect(HttpStatusCode.Created);
        Problem(await PublishAsync(host, article), ("/fields/sections/0/fields/items/0/fields/badge", "nb", tag));
    }

    [Fact]
    public async Task References_inside_shared_components_count()
    {
        EditedModel.Use(m => SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(RefField("badge")));
        await using var host = await EditedModel.StartAsync();
        var tag = await PublishedTagAsync(host);
        var hero = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "hero",
            ["fields"] = new JsonObject { ["headline"] = "Hero", ["badge"] = tag },
        });
        (await PublishAsync(host, hero)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, hero, "nb", new JsonObject { ["headline"] = "Helten" })).Expect(HttpStatusCode.Created);
        Problem(await PublishAsync(host, hero), ("/fields/badge", "nb", tag));
    }

    [Fact]
    public async Task Existing_variants_are_judged_in_the_shared_drafts_and_published_state_not_another_changeset()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        // A variant that exists only in another open changeset doesn't count.
        var other = await Cs.CreateAsync(host, "Elsewhere");
        (await AddLocaleAsync(host, tag, "nb", changeset: other)).Expect(HttpStatusCode.Created);
        Problem(await PublishAsync(host, article), ("/fields/tags/0", "nb", tag));

        // A variant in the shared draft counts for a direct publish, though it isn't published.
        (await AddLocaleAsync(host, tag, "nb")).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'nb' AND published_version_id IS NOT NULL", tag));
    }

    [Fact]
    public async Task A_changeset_adds_its_own_variants_and_validation_scheduling_and_publishing_agree()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var shared = await TagAsync(host, "Shared draft");
        (await AddLocaleAsync(host, shared, "nb", new JsonObject { ["label"] = "Utkast" })).Expect(HttpStatusCode.Created);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject
        {
            ["tags"] = new JsonArray(tag, shared),
        }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        var changeset = await Cs.CreateAsync(host, "Publish in nb");
        (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = article, ["from"] = "shared" })).Expect(HttpStatusCode.OK);

        // The shared draft's variant counts; the first target's missing one fails validation, scheduling and publishing alike.
        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal("targetLanguageMissing", (string?)validation["problem"]!["reason"]);
        Assert.Equal("/fields/tags/0", (string?)validation["problem"]!["errors"]![0]!["pointer"]);
        var scheduleAt = host.Clock.GetUtcNow().AddHours(1).ToString("O");
        Problem(await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = scheduleAt }), ("/fields/tags/0", "nb", tag));
        Problem(await host.Authoring.PostJson($"changesets/{changeset}/publish"), ("/fields/tags/0", "nb", tag));

        // A variant only in another changeset doesn't count.
        var other = await Cs.CreateAsync(host, "Another");
        (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = "Stikkord" }, changeset: other)).Expect(HttpStatusCode.Created);
        validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        Assert.Equal("/fields/tags/0", (string?)validation["problem"]!["errors"]![0]!["pointer"]);

        // The changeset's own variant counts, though it isn't published or in the shared draft.
        (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = "Stikkord" }, changeset: changeset)).Expect(HttpStatusCode.Created);
        validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)validation["valid"]!, validation.ToJsonString());
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_scheduled_changeset_judges_the_future_state_of_earlier_scheduled_changesets()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        var first = await Cs.CreateAsync(host, "Add the tag's nb variant");
        (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = "Stikkord" }, changeset: first)).Expect(HttpStatusCode.Created);
        var second = await Cs.CreateAsync(host, "Publish the page in nb");
        (await host.Authoring.PostJson($"changesets/{second}/entries", new JsonObject { ["entry"] = article, ["from"] = "shared" })).Expect(HttpStatusCode.OK);

        var schedule = (TimeSpan after) => host.Clock.GetUtcNow().Add(after).ToString("O");
        var alone = await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = schedule(TimeSpan.FromHours(2)) });
        Problem(alone, ("/fields/tags/0", "nb", tag));

        // Once the earlier changeset is scheduled before it, its target variant is in the future state.
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = schedule(TimeSpan.FromHours(1)) })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = schedule(TimeSpan.FromHours(2)) })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken));
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, second))["state"]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'nb'", article));
    }

    [Fact]
    public async Task Adding_the_mark_refuses_nothing_until_the_next_publish_and_then_checks_languages_already_live()
    {
        var tag = "";
        var article = "";
        await using (var host = await EditedModel.StartAsync())
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
            // The tag has only an nb variant; an optional reference is allowed to point to it.
            tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["locale"] = "nb", ["fields"] = new JsonObject { ["label"] = "Stikkord" } });
            (await PublishAsync(host, tag)).Expect(HttpStatusCode.OK);
            article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
            // The published page still resolves after the mark is added: nothing stored changed.
            EditedModel.Use(m => Mark(m, "article", "tags"));
            await using var newer = await host.RestartAsync();
            (await newer.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK);

            // A publish of en, which was live before and stays live, checks en too.
            (await newer.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Again" } })).Expect(HttpStatusCode.OK);
            Problem(await PublishAsync(newer, article), ("/fields/tags/0", "en", tag));
            (await AddLocaleAsync(newer, tag, "en")).Expect(HttpStatusCode.Created);
            (await PublishAsync(newer, article)).Expect(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_mark_refuses_no_change_that_publishes_no_content()
    {
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        // The tag has only nb, and the articles are live in en and nb before the mark is added.
        var tag = await Entries.CreateAsync(host, new JsonObject { ["type"] = "tag", ["locale"] = "nb", ["fields"] = new JsonObject { ["label"] = "Stikkord" } });
        (await PublishAsync(host, tag)).Expect(HttpStatusCode.OK);
        var articles = new List<string>();
        foreach (var name in new[] { "one", "two", "three", "four" })
        {
            var article = await Entries.CreateAsync(host, Entries.Article(name, name, author, parent: articles.FirstOrDefault(), extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
            (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = name, ["heading"] = name })).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);
            articles.Add(article);
        }
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var newer = await host.RestartAsync();
        Task<long> LiveAsync(string article) => Database.ScalarAsync(newer,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'nb'", article);

        // An unpublish, directly and in a changeset.
        (await newer.Authoring.PostJson($"entries/{articles[1]}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await LiveAsync(articles[1]));
        var changeset = await Cs.CreateAsync(newer, "Take the page down in nb");
        (await newer.Authoring.PostJson($"entries/{articles[2]}/unpublish", new JsonObject { ["changeset"] = changeset, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        (await newer.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await LiveAsync(articles[2]));

        // An end time, which the worker keeps when it comes.
        (await newer.Authoring.PostJson($"entries/{articles[3]}/publish-until", new JsonObject
        {
            ["publishUntil"] = newer.Clock.GetUtcNow().AddMinutes(1).ToString("O"),
            ["locales"] = new JsonArray("nb"),
        })).Expect(HttpStatusCode.OK);
        newer.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await newer.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken) > 0);
        Assert.Equal(0, await LiveAsync(articles[3]));

        // Publishing the content again is what the mark refuses.
        (await newer.Authoring.PatchJson($"entries/{articles[0]}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Again" } })).Expect(HttpStatusCode.OK);
        Problem(await PublishAsync(newer, articles[0]), ("/fields/tags/0", "en", tag));
    }

    [Fact]
    public async Task A_variant_taken_down_by_its_time_still_counts()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = "Stikkord" })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{tag}/publish", new JsonObject
        {
            ["locales"] = new JsonArray("nb"),
            ["publishUntil"] = host.Clock.GetUtcNow().AddMinutes(1).ToString("O"),
        })).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(TestContext.Current.CancellationToken) > 0);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'nb' AND published_version_id IS NOT NULL", tag));

        // The target's nb variant was taken down by its time; it still exists for the language rule.
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_unpublished_or_deleted_target_is_never_refused_by_the_mark_and_passes_as_absent()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));

        // Unpublishing the target isn't refused because of the mark; its variant stays.
        (await host.Authoring.PostJson($"entries/{tag}/unpublish")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Changed" } })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);

        // Deleting it isn't refused either, and the reference reads as absent.
        (await host.Authoring.PostJson($"entries/{tag}/delete")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "After delete" } })).Expect(HttpStatusCode.OK);
        (await PublishAsync(host, article)).Expect(HttpStatusCode.OK);
        var page = (await host.Query.GetJson("sites/docs/resolve?path=/en")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(page["entry"]!["fields"]!["tags"]!.AsArray());
    }

    [Fact]
    public async Task A_writer_that_reads_no_content_gets_target_details_withheld_as_a_required_reference_does()
    {
        EditedModel.Use(m =>
        {
            Mark(m, "article", "author");
            Mark(m, "article", "tags");
        });
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);
        var draftAuthor = await Entries.CreateAsync(host, Entries.Author("Unpublished"));
        var missingRequired = await Entries.CreateAsync(host, Entries.Article("required", "Required", draftAuthor));

        var options = new ExecutionOptions(Actor.LocalDeveloper("test") with
        {
            Permissions = [.. Permissions.BuiltIn.Where(p => p != Permissions.ContentRead)],
        });
        var targetLanguage = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(article)) }, options, TestContext.Current.CancellationToken));
        var required = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(Guid.Parse(missingRequired)) }, options, TestContext.Current.CancellationToken));
        Assert.Equal("targetLanguageMissing", targetLanguage.Problem.Reason);
        Assert.Equal("requiredRefNotLive", required.Problem.Reason);
        foreach (var problem in new[] { targetLanguage.Problem, required.Problem })
        {
            var json = JsonSerializer.Serialize(problem, Aronia.Json.AroniaJsonContext.Default.Problem);
            Assert.Contains("withheld", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(author, json, StringComparison.Ordinal);
            Assert.Null(problem.Fix);
            Assert.All(problem.Errors, e => Assert.Null(e.Target));
        }
    }

    [Fact]
    public async Task A_plan_that_publishes_a_marked_reference_is_judged_too()
    {
        EditedModel.Use(m => Mark(m, "article", "author"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var plan = new JsonObject
        {
            ["version"] = 1,
            ["namespace"] = Guid.NewGuid().ToString(),
            ["changeset"] = new JsonObject { ["title"] = "Plan" },
            ["publish"] = true,
            ["steps"] = new JsonArray(new JsonObject
            {
                ["create"] = "article", ["key"] = "page", ["site"] = "docs", ["locale"] = "nb",
                ["fields"] = new JsonObject
                {
                    ["slug"] = "hjem", ["heading"] = "Hjem", ["publishedOn"] = "2027-03-01",
                    ["author"] = new JsonObject { ["id"] = author },
                },
            }),
        };
        Problem(await host.Authoring.PostJson("plans/apply?dryRun=true", new JsonObject { ["plan"] = plan.DeepClone() }), ("/fields/author", "nb", author));
        Problem(await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan }), ("/fields/author", "nb", author));
    }

    [Fact]
    public async Task Adding_and_removing_the_mark_is_an_alter_field_that_stores_nothing()
    {
        static JsonNode AddedStep(JsonNode plan) =>
            Assert.Single(plan["steps"]!.AsArray(), s => (string?)s!["field"] == "author" && (string?)s["type"] == "article")!;

        EditedModel.Use(m => Mark(m, "article", "author"));
        await using (var newer = await EditedModel.StartAsync())
        {
            await SchemaPlanTests.PretendAppliedAsync(newer, m => EditedModel.Field(m, "article", "author").Remove("requiresTargetLanguage"));
            var plan = (await newer.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
            var added = AddedStep(plan);
            Assert.Equal("alterField", (string?)added["kind"]);
            Assert.Contains("RequiresTargetLanguage", (string?)added["description"], StringComparison.Ordinal);
            Assert.True((bool)added["consumerSafe"]!);
            Assert.Empty(added["actions"]!.AsArray());
            Assert.Null(added["affectedCount"]);
            await SchemaPlanTests.ApplyAsync(newer);
        }

        EditedModel.Use(_ => { });
        await using (var older = await EditedModel.StartAsync())
        {
            await SchemaPlanTests.PretendAppliedAsync(older, m => Mark(m, "article", "author"));
            var plan = (await older.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
            var gone = AddedStep(plan);
            Assert.Equal("alterField", (string?)gone["kind"]);
            Assert.Contains("RequiresTargetLanguage", (string?)gone["description"], StringComparison.Ordinal);
            Assert.True((bool)gone["consumerSafe"]!);
            Assert.Empty(gone["actions"]!.AsArray());
            Assert.Null(gone["affectedCount"]);
            await SchemaPlanTests.ApplyAsync(older);
        }
    }

    private static async Task<long> StatementsAsync(AroniaTestHost host, Func<Task> act)
    {
        if (host.Services.GetRequiredService<IStorage>() is SqliteStorage sqlite)
        {
            var before = sqlite.StatementCount;
            await act();
            var ran = sqlite.StatementCount - before;
            Assert.True(ran > 0, "SQLite ran statements");
            return ran;
        }
        var database = new NpgsqlConnectionStringBuilder(host.ConnectionString).Database;
        long count = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) is string name && name.Split('|')[0] == database)
                {
                    Interlocked.Increment(ref count);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        await act();
        Assert.True(count > 0, "Npgsql names its database in its activities");
        return Interlocked.Read(ref count);
    }

    [Fact]
    public async Task Publishing_reads_the_targets_together_whatever_the_languages_or_references()
    {
        EditedModel.Use(m => SchemaPlanTests.Type(m, "note")["fields"]!.AsArray().Add(JsonNode.Parse("""
            { "key": "tags", "kind": "refs", "format": null, "required": false, "nullable": false, "localized": false,
              "default": [], "constraints": {}, "builtIn": false, "targets": ["tag"], "requiresTargetLanguage": true }
            """)!));
        await using var host = await EditedModel.StartAsync();
        var tags = new List<string>();
        foreach (var (label, nbLabel) in new[] { ("Tag A", "Stikkord A"), ("Tag B", "Stikkord B"), ("Tag C", "Stikkord C") })
        {
            var tag = await TagAsync(host, label);
            (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = nbLabel })).Expect(HttpStatusCode.Created);
            (await PublishAsync(host, tag)).Expect(HttpStatusCode.OK);
            tags.Add(tag);
        }

        async Task<string> NoteAsync(string heading, int tagCount, params string[] locales)
        {
            var note = await Entries.CreateAsync(host, new JsonObject
            {
                ["type"] = "note", ["locale"] = "en",
                ["fields"] = new JsonObject
                {
                    ["heading"] = heading,
                    ["tags"] = new JsonArray([.. tags.Take(tagCount).Select(t => (JsonNode)t)]),
                },
            });
            (await PublishAsync(host, note)).Expect(HttpStatusCode.OK);
            if (locales.Contains("nb"))
            {
                (await AddLocaleAsync(host, note, "nb", new JsonObject { ["heading"] = heading + " nb" })).Expect(HttpStatusCode.Created);
                (await PublishAsync(host, note)).Expect(HttpStatusCode.OK);
            }
            return note;
        }

        async Task<string> PendingAsync(string note)
        {
            var changeset = await Cs.CreateAsync(host, "Validate");
            (await Cs.PatchAsync(host, note, changeset, new JsonObject { ["summary"] = "Pending" }, "en")).Expect(HttpStatusCode.OK);
            return changeset;
        }

        async Task<long> ValidateAsync(string note)
        {
            var changeset = await PendingAsync(note);
            return await StatementsAsync(host, async () =>
            {
                var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
                Assert.True((bool)validation["valid"]!, validation.ToJsonString());
            });
        }

        // Same languages, different numbers of references: the targets are read in one statement, whatever their count.
        var oneRef = await NoteAsync("One", 1, "en");
        var threeRefs = await NoteAsync("Three", 3, "en");
        Assert.Equal(await ValidateAsync(oneRef), await ValidateAsync(threeRefs));

        // Different numbers of live languages, same references: the targets are read in one statement too.
        var oneLanguage = await NoteAsync("One language", 1, "en");
        var twoLanguages = await NoteAsync("Two languages", 1, "en", "nb");
        Assert.Equal(await ValidateAsync(oneLanguage), await ValidateAsync(twoLanguages));
    }

    [Fact]
    public async Task A_marked_reference_in_a_retired_field_does_not_block_publishing()
    {
        EditedModel.Use(m => Mark(m, "article", "author"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        EditedModel.Use(m =>
        {
            Mark(m, "article", "author");
            EditedModel.Field(m, "article", "author")["retired"] = true;
        });
        await using var newer = await host.RestartAsync();
        (await PublishAsync(newer, article)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_marked_reference_in_a_component_under_a_retired_field_does_not_block_publishing()
    {
        EditedModel.Use(_ => { });
        await using var host = await EditedModel.StartAsync();
        var tag = await PublishedTagAsync(host);
        JsonObject Inputs(string label) => new()
        {
            ["title"] = label,
            ["inputs"] = new JsonArray(new JsonObject
            {
                ["type"] = "formInput", ["key"] = "a",
                ["fields"] = new JsonObject { ["label"] = label, ["tag"] = tag },
            }),
        };
        var form = await Entries.CreateAsync(host, new JsonObject { ["type"] = "form", ["fields"] = Inputs("Form") });
        (await PublishAsync(host, form)).Expect(HttpStatusCode.OK);
        (await AddLocaleAsync(host, form, "nb", Inputs("Skjema"))).Expect(HttpStatusCode.Created);
        (await PublishAsync(host, form)).Expect(HttpStatusCode.OK);

        EditedModel.Use(m =>
        {
            Mark(m, "formInput", "tag");
            EditedModel.Field(m, "form", "inputs")["retired"] = true;
        });
        await using var newer = await host.RestartAsync();
        (await Cs.PatchAsync(newer, form, null, new JsonObject { ["summary"] = "Changed" }, "nb")).Expect(HttpStatusCode.OK);
        (await PublishAsync(newer, form)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_scheduled_changesets_variant_that_ends_before_a_later_changeset_still_counts()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        var first = await Cs.CreateAsync(host, "Add the tag's nb variant");
        (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = "Stikkord" }, changeset: first)).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{tag}/publish-until", new JsonObject
        {
            ["publishUntil"] = host.Clock.GetUtcNow().AddMinutes(90).ToString("O"),
            ["locales"] = new JsonArray("nb"),
            ["changeset"] = first,
        })).Expect(HttpStatusCode.OK);
        var second = await Cs.CreateAsync(host, "Publish the page in nb and edit the tag");
        (await host.Authoring.PostJson($"changesets/{second}/entries", new JsonObject { ["entry"] = article, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, tag, second, new JsonObject { ["label"] = "Stikkord Ny" }, "en")).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(2).ToString("O") })).Expect(HttpStatusCode.OK);

        var due = host.Services.GetRequiredService<DueWorkPublisher>();
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await due.RunDueAsync(TestContext.Current.CancellationToken) > 0);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await due.RunDueAsync(TestContext.Current.CancellationToken) > 0);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, second))["state"]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'nb'", article));
    }

    [Fact]
    public async Task A_later_changeset_that_unpublishes_the_targets_variant_still_counts()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var tag = await PublishedTagAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("home", "Home", author, extra: new JsonObject { ["tags"] = new JsonArray(tag) }));
        (await AddLocaleAsync(host, article, "nb", new JsonObject { ["slug"] = "hjem", ["heading"] = "Hjem" })).Expect(HttpStatusCode.Created);

        var first = await Cs.CreateAsync(host, "Add the tag's nb variant");
        (await AddLocaleAsync(host, tag, "nb", new JsonObject { ["label"] = "Stikkord" }, changeset: first)).Expect(HttpStatusCode.Created);
        var second = await Cs.CreateAsync(host, "Publish the page in nb and unpublish the tag's nb");
        (await host.Authoring.PostJson($"changesets/{second}/entries", new JsonObject { ["entry"] = article, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{tag}/unpublish", new JsonObject { ["changeset"] = second, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(2).ToString("O") })).Expect(HttpStatusCode.OK);

        var due = host.Services.GetRequiredService<DueWorkPublisher>();
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await due.RunDueAsync(TestContext.Current.CancellationToken) > 0);
        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await due.RunDueAsync(TestContext.Current.CancellationToken) > 0);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, second))["state"]);
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1::uuid AND locale = 'nb' AND published_version_id IS NOT NULL", tag));
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.published_documents WHERE entry_id = $1::uuid AND locale = 'nb'", article));
    }

    [Fact]
    public async Task A_target_in_a_site_without_the_language_has_no_add_locale_fix()
    {
        EditedModel.Use(m =>
        {
            var badge = RefField("badge");
            SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(badge);
        });
        await using var host = await EditedModel.StartAsync();
        var tag = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "tag", ["site"] = "main",
            ["fields"] = new JsonObject { ["label"] = "Guides" },
        });
        var hero = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "hero", ["locale"] = "nb",
            ["fields"] = new JsonObject { ["headline"] = "Helten", ["badge"] = tag },
        });
        var problem = (await PublishAsync(host, hero)).Problem(HttpStatusCode.UnprocessableEntity, "validation", "targetLanguageMissing");
        Assert.Null(problem["fix"]);
        var hint = (string?)problem["hint"];
        Assert.DoesNotContain("main", hint, StringComparison.Ordinal);
        Assert.Contains("nb", hint, StringComparison.Ordinal);
        Assert.Contains("another entry", hint, StringComparison.Ordinal);
        Assert.DoesNotContain("entries.addLocale", hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fix_for_a_target_created_in_the_changeset_adds_the_locale_in_that_changeset()
    {
        EditedModel.Use(m => Mark(m, "article", "tags"));
        await using var host = await EditedModel.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var changeset = await Cs.CreateAsync(host, "Create the target and the page");
        var tag = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "tag", ["changeset"] = changeset,
            ["fields"] = new JsonObject { ["label"] = "Guides" },
        });
        await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "article", ["site"] = "docs", ["locale"] = "nb", ["changeset"] = changeset,
            ["fields"] = new JsonObject
            {
                ["slug"] = "hjem", ["heading"] = "Hjem", ["publishedOn"] = "2027-03-01",
                ["author"] = author, ["tags"] = new JsonArray(tag),
            },
        });

        var problem = Problem(await host.Authoring.PostJson($"changesets/{changeset}/publish"), ("/fields/tags/0", "nb", tag));
        var fix = problem["fix"]!.AsObject();
        var input = fix["input"]!.AsObject();
        Assert.Equal("entries.addLocale", (string?)fix["operation"]);
        Assert.Equal(changeset, (string?)input["changeset"]);
        (await host.Authoring.PostJson($"entries/{input["entry"]}/locales", input.DeepClone())).Expect(HttpStatusCode.Created);
        (await Cs.PatchAsync(host, tag, changeset, new JsonObject { ["label"] = "Stikkord" }, "nb")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public void An_older_manifest_without_the_member_is_still_read()
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        foreach (var field in manifest["types"]!.AsArray().SelectMany(t => t!["fields"]!.AsArray()))
        {
            field!.AsObject().Remove("requiresTargetLanguage");
        }
        var schema = Aronia.Schema.ContentSchema.Parse(manifest.ToJsonString());
        Assert.All(schema.Types.SelectMany(t => t.Fields), f => Assert.False(f.RequiresTargetLanguage));
        Mark(manifest, "article", "author");
        schema = Aronia.Schema.ContentSchema.Parse(manifest.ToJsonString());
        Assert.True(schema.FindType("article")!.FindField("author")!.RequiresTargetLanguage);
    }
}
