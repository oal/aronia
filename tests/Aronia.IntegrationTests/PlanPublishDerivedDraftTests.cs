using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.TestStorage;
using Aronia.Testing;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>
/// Draft routes a publish derives again in the layers whose draft it drops (round 3): the layer lock makes it take
/// turns with a rename there; fallback routes (kind) changing at the same path count as a path change for the
/// publish lock and for the drafts below a page.
/// </summary>
public sealed class PlanPublishDerivedDraftTests
{
    private const string Shared = "00000000-0000-0000-0000-000000000000";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<string?> PathsAsync(AroniaTestHost host, string entry, string layer) =>
        Database.ScalarTextAsync(host, "SELECT string_agg(locale || ':' || path || CASE WHEN derived_from IS NULL THEN ' own' ELSE ' derived' END, ', ' ORDER BY locale, path) FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical'", entry, layer);

    private static async Task<bool> AtOnceAsync(AroniaTestHost host, Func<Task> one, Func<Task> other)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Holds a transaction open with a table lock; SQLite has one writer at a time.");
        Task first, second;
        bool waits;
        await using (var blocker = new NpgsqlConnection(host.ConnectionString))
        {
            await blocker.OpenAsync(Ct);
            await using var tx = await blocker.BeginTransactionAsync(Ct);
            await using (var c = new NpgsqlCommand("LOCK TABLE aronia.idempotency_keys IN SHARE MODE", blocker, tx))
            {
                await c.ExecuteNonQueryAsync(Ct);
            }
            first = one();
            await WaitingAsync(host, 1);
            second = other();
            await WaitingAsync(host, 2);
            await Task.Delay(300, Ct);
            waits = await TestDb.WaitsForLockAsync(host);
            await tx.CommitAsync(Ct);
        }
        await first;
        await second;
        return waits;
    }

    private static async Task WaitingAsync(AroniaTestHost host, int n)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await Database.ScalarAsync(host, "SELECT count(DISTINCT pid) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") < n)
        {
            Assert.True(DateTime.UtcNow < deadline, "waiting");
            await Task.Delay(20, Ct);
        }
    }

    private static JsonObject Set(JsonObject set, string? cs = null, string? locale = null)
    {
        var b = new JsonObject { ["set"] = set };
        if (cs is not null)
        {
            b["changeset"] = cs;
        }
        if (locale is not null)
        {
            b["locale"] = locale;
        }
        return b;
    }

    private static async Task PatchAsync(AroniaTestHost host, string e, JsonObject b, string? key = null) =>
        (await host.Authoring.PatchJson($"entries/{e}", b, r =>
        {
            if (key is not null)
            {
                r.Headers.Add("Idempotency-Key", key);
            }
        })).Expect(HttpStatusCode.OK);

    [Theory]
    [InlineData("plain", false, "handbooks")]
    [InlineData("plain", true, "handbooks")]
    [InlineData("plain", false, "guides")]
    [InlineData("plain", true, "guides")]
    [InlineData("changeset", false, "handbooks")]
    [InlineData("changeset", true, "handbooks")]
    [InlineData("changeset", false, "guides")]
    [InlineData("changeset", true, "guides")]
    [InlineData("plan", false, "handbooks")]
    [InlineData("plan", true, "handbooks")]
    [InlineData("plan", false, "guides")]
    [InlineData("plan", true, "guides")]
    public async Task Heading_publish_dropping_a_draft_takes_turns_with_a_rename(string kind, bool publishFirst, string to)
    {
        await using var host = await Routes.StartAsync();
        var root = await Routes.PageAsync(host, "home");
        var section = await Routes.PageAsync(host, "guides", root);
        var page = await Routes.PageAsync(host, "setup", section);
        await PatchAsync(host, section, Set(new JsonObject { ["slug"] = "manuals", ["heading"] = "Changed" }));
        await PatchAsync(host, page, Set(new JsonObject { ["heading"] = "New heading" }));
        Assert.Equal("en:/manuals/setup own", await PathsAsync(host, page, Shared));
        var cs = kind == "changeset" ? await Cs.CreateAsync(host) : null;
        if (cs is not null)
        {
            // The changeset publishes the same heading the shared draft holds, so publishing it spends the shared draft.
            await PatchAsync(host, page, Set(new JsonObject { ["heading"] = "New heading" }, cs));
        }
        Task Rename() => PatchAsync(host, section, Set(new JsonObject { ["slug"] = to }), "rename");
        async Task Publish()
        {
            Reply reply;
            if (kind == "plain")
            {
                reply = await host.Authoring.PostJson($"entries/{page}/publish", null, r => r.Headers.Add("Idempotency-Key", "publish"));
            }
            else if (kind == "changeset")
            {
                reply = await host.Authoring.PostJson($"changesets/{cs}/publish", new JsonObject(), r => r.Headers.Add("Idempotency-Key", "publish"));
            }
            else
            {
                reply = await host.Authoring.PostJson("plans/apply", new JsonObject
                {
                    ["plan"] = new JsonObject
                    {
                        ["version"] = 1,
                        ["namespace"] = Guid.NewGuid().ToString(),
                        ["changeset"] = new JsonObject { ["title"] = "Plan" },
                        ["publish"] = true,
                        ["steps"] = new JsonArray(new JsonObject
                        {
                            ["set"] = new JsonObject { ["id"] = page },
                            ["fields"] = new JsonObject { ["heading"] = "New heading" },
                        }),
                    },
                }, r => r.Headers.Add("Idempotency-Key", "publish"));
            }
            reply.Expect(HttpStatusCode.OK);
        }
        await AtOnceAsync(host, publishFirst ? Publish : Rename, publishFirst ? Rename : Publish);
        Assert.Equal(to == "guides" ? null : $"en:/{to}/setup derived", await PathsAsync(host, page, Shared));
    }

    private static async Task<string> BothAsync(AroniaTestHost host, string slug, string? parent, string author)
    {
        var id = await Entries.CreateAndPublishAsync(host, Entries.Article(slug, slug, author, parent: parent).With("site", "canonical"));
        await PatchAsync(host, id, Set(new JsonObject { ["slug"] = slug, ["heading"] = "nb" }, locale: "nb"));
        await Routes.PublishAsync(host, id);
        return id;
    }

    [Fact]
    public async Task Drafted_child_in_nb_follows_its_parent_taken_down_to_a_fallback_without_a_save()
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("A"));
        var root = await BothAsync(host, "home", null, author);
        var section = await BothAsync(host, "guides", root, author);
        var cs = await Cs.CreateAsync(host);
        var child = await Entries.CreateAsync(host, Entries.Article("c", "c", author, parent: section).With("site", "canonical").With("changeset", cs));
        await PatchAsync(host, child, Set(new JsonObject { ["slug"] = "c", ["heading"] = "nb" }, cs, "nb"));
        var before = await PathsAsync(host, child, cs);
        (await host.Authoring.PostConfirmed($"entries/{section}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        var after = await PathsAsync(host, child, cs);
        await PatchAsync(host, child, Set(new JsonObject { ["heading"] = "again" }, cs, "nb"));
        var fresh = await PathsAsync(host, child, cs);
        Assert.True(after == fresh, $"before {before} | after {after} | fresh {fresh}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Taking_nb_down_while_the_section_is_renamed_leaves_no_stale_draft_route(bool publishFirst)
    {
        await using var host = await Routes.StartAsync();
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("A"));
        var root = await BothAsync(host, "home", null, author);
        var section = await BothAsync(host, "guides", root, author);
        var page = await BothAsync(host, "setup", section, author);
        var cs = await Cs.CreateAsync(host);
        await PatchAsync(host, section, Set(new JsonObject { ["slug"] = "manualer" }, cs, "nb"));
        var before = await PathsAsync(host, page, cs);
        Task Rename() => PatchAsync(host, section, Set(new JsonObject { ["slug"] = "boker" }, cs, "nb"), "rename");
        async Task Down() => (await host.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") }, r => r.Headers.Add("Idempotency-Key", "down"))).Expect(HttpStatusCode.OK);
        await AtOnceAsync(host, publishFirst ? Down : Rename, publishFirst ? Rename : Down);
        var after = await PathsAsync(host, page, cs);
        Assert.True(after is null, $"before {before} | after {after}");
    }

}
