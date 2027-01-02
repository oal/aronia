using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// For each write operation, a call whose dry run and real run can be compared: each case sets up fresh content and
/// returns the request. A new write operation needs a case here (the dry-run consistency test checks every write has one).
/// </summary>
internal sealed class WriteFixtures(AroniaTestHost host) : IAsyncDisposable
{
    private AroniaTestHost? _syncSource;

    public async ValueTask DisposeAsync()
    {
        if (_syncSource is not null)
        {
            await _syncSource.DisposeAsync();
        }
    }

    /// <summary>
    /// Another host with a published author, configured on this one as the sync source <c>prod</c>, its change feed showing
    /// the author: what sync.pull's dry run and real call both read.
    /// </summary>
    private async Task<string> SyncSourceAsync()
    {
        _syncSource = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>(), listen: true);
        // The token first: its event commits before the author's, so once the feed shows the author nothing the source
        // wrote can still turn up between the dry run and the real call (the feed reads in transaction order).
        var token = (await _syncSource.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
        var author = await Entries.CreateAndPublishAsync(_syncSource, Entries.Author(Next("Synced")));
        host.Services.GetRequiredService<Sync.SyncOptions>().Sources["prod"] = new Sync.SyncSourceOptions { Url = _syncSource.Address!.ToString(), Token = token };
        await _syncSource.WaitForEventsAsync(TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!(await _syncSource.ExecuteAsync(new Sync.GetSyncChanges { Limit = 500 })).Items.Any(i => i.Entry == Guid.Parse(author) && i.Live))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the author");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        return author;
    }

    /// <summary>
    /// An event handler this host doesn't declare (one removed from its code), with a cursor and a failure in
    /// <paramref name="state"/>: what handlers.replay, skip and forget act on.
    /// </summary>
    private async Task<string> HandlerAsync(string state)
    {
        var name = Next("handler");
        await Database.ExecuteAsync(host, "INSERT INTO aronia.consumers (name, updated_at) VALUES ($1, now())", "handler:" + name);
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.handler_failures (handler, event_id, tx_id, position, event_type, state, attempts, error, first_failed_at, last_failed_at, next_attempt_at)
            VALUES ($1, $2, '1', 1, 'entry.published', $3, 2, 'InvalidOperationException: it failed', now(), now(), CASE WHEN $3 = 'retrying' THEN now() END)
            """, name, Guid.CreateVersion7(), state);
        return name;
    }

    public static async Task<WriteFixtures> CreateAsync(AroniaTestHost host)
    {
        var fixtures = new WriteFixtures(host);
        // The main site's root page: every page below hangs off it.
        fixtures._root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        return fixtures;
    }

    private string _root = "";

    private (string Author, string Root)? _docs;

    private async Task<(string Author, string Root)> DocsAsync() => _docs ??= await Entries.DocsRootAsync(host);

    private int _n;

    private string Next(string prefix) => $"{prefix}-{++_n}";

    private Task<string> PageAsync(bool publish = true, string? parent = null) =>
        publish
            ? Entries.CreateAndPublishAsync(host, Entries.LandingPage(Next("page"), site: "main", parent: parent ?? _root))
            : Entries.CreateAsync(host, Entries.LandingPage(Next("page"), site: "main", parent: parent ?? _root));

    private async Task<string> ChangesetAsync(string? withPage = null)
    {
        var id = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = Next("Changeset") })).Expect(HttpStatusCode.Created).Json["id"]!;
        if (withPage is not null)
        {
            (await host.Authoring.PatchJson($"entries/{withPage}", new JsonObject { ["changeset"] = id, ["set"] = new JsonObject { ["heading"] = "In a changeset" } }))
                .Expect(HttpStatusCode.OK);
        }
        return id;
    }

    private async Task<string> CommentAsync() =>
        (string)(await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = await PageAsync(), ["body"] = "Shorter, please." })).Expect(HttpStatusCode.Created).Json["id"]!;

    private async Task<string> WebhookAsync(string kind = "revalidate") =>
        (string)(await host.Authoring.PostJson("webhooks", new JsonObject
        {
            ["name"] = Next("hook"), ["url"] = "https://hooks.example.com/aronia", ["kind"] = kind, ["events"] = kind == "events" ? new JsonArray("entry.*") : null,
        }))
            .Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;

    private async Task<string> InviteeAsync()
    {
        var email = Next("invitee") + "@example.com";
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = email, ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.Created);
        return email;
    }

    private async Task<string> ServiceClientAsync() =>
        (string)(await host.Authoring.PostJson("clients", new JsonObject { ["name"] = Next("Pipeline"), ["roles"] = new JsonArray("viewer") }))
            .Expect(HttpStatusCode.Created).Json["client"]!["id"]!;

    /// <summary>A connection of the local developer's (as the consent page records one) to revoke.</summary>
    private async Task<Guid> ConnectionAsync()
    {
        var storage = host.Services.GetRequiredService<Storage.IStorage>();
        var now = host.Clock.GetUtcNow();
        var id = Guid.CreateVersion7(now);
        await using var session = await storage.BeginAsync(default);
        await session.Identity.InsertUserAsync(new Storage.UserRow(Operations.Actor.LocalDeveloperId, null, "Local developer", now, now), default);
        await session.Identity.InsertAuthorizationAsync(new Storage.AuthorizationRow(id, Operations.Actor.LocalDeveloperId, "https://assistant.example.com/client.json",
            "Example Assistant (assistant.example.com)", ["content:read"], "mcp", now, now.AddDays(90), null, "http://localhost", false), default);
        await session.CommitAsync(default);
        return id;
    }

    public IEnumerable<(string Operation, Func<Task<(string Path, JsonObject? Body)>> Setup)> Cases =>
    [
        ("users.invite", () => Task.FromResult(("users", (JsonObject?)new JsonObject { ["email"] = Next("new") + "@example.com", ["name"] = "Ola", ["roles"] = new JsonArray("author") }))),
        // The fixtures' actor is the local developer, which has no stored user until it signs in on the host's pages:
        // refused alike, dry or real (AdminFoundationTests'
        // A_person_sets_their_language_an_invitation_sets_the_invitees_and_actors_without_a_user_are_refused covers a person setting theirs).
        ("users.setPreferences", () => Task.FromResult(("users/me/preferences", (JsonObject?)new JsonObject { ["language"] = "nb" }))),
        ("statistics.dismiss", async () =>
        {
            var term = Next("term");
            await Database.ExecuteAsync(host, "INSERT INTO aronia.statistics_searches (site_id, day, locale, term, searches, without_results) VALUES ('main', $1, 'en', $2, 5, 5)",
                DateOnly.FromDateTime(host.Clock.GetUtcNow().UtcDateTime), term);
            return ("statistics/findings/dismiss", new JsonObject { ["site"] = "main", ["finding"] = $"searchWithoutResults:en:{term}" });
        }),
        ("users.setRoles", async () => ($"users/{await InviteeAsync()}/roles", new JsonObject { ["roles"] = new JsonArray("author") })),
        ("users.disable", async () => ($"users/{await InviteeAsync()}/disable", null)),
        ("users.enable", async () =>
        {
            var email = await InviteeAsync();
            (await host.Authoring.PostJson($"users/{email}/disable")).Expect(HttpStatusCode.OK);
            return ($"users/{email}/enable", null);
        }),
        ("users.delete", async () => ($"users/{await InviteeAsync()}/delete", null)),
        ("users.revokeInvitation", async () => ($"users/{await InviteeAsync()}/invitation/revoke", null)),
        ("users.recover", async () => ($"users/{await InviteeAsync()}/recover", null)),
        ("entries.create", () => Task.FromResult(("entries", (JsonObject?)Entries.LandingPage(Next("new"), site: "main", parent: _root)))),
        // A type with starting content: its plain values, rich text and component list are written as the create's own input.
        ("entries.create", () => Task.FromResult(("entries", (JsonObject?)new JsonObject
        {
            ["type"] = "starter", ["locale"] = "en", ["target"] = "shared", ["fields"] = new JsonObject { ["heading"] = Next("Starter") },
        }))),
        ("entries.update", async () => ($"entries/{await PageAsync()}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed", ["promos"] = new JsonArray(new JsonObject { ["key"] = "p1", ["type"] = "promo", ["fields"] = new JsonObject { ["text"] = "Hi" } }) } })),
        // A matched list's change carried to another language: the result names it in otherLocales, on the dry run too.
        ("entries.update", async () =>
        {
            static JsonObject Input(string key, string label) => new()
            {
                ["key"] = key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv" },
            };
            var created = (await host.Authoring.PostJson("entries", new JsonObject
            {
                ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject { ["title"] = "Form", ["inputs"] = new JsonArray(Input("a", "A en")) },
            })).Expect(HttpStatusCode.Created).Json;
            var id = (string)created["entry"]!["id"]!;
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
            {
                ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject { ["title"] = "Skjema", ["inputs"] = new JsonArray(Input("a", "A nb")) },
            })).Expect(HttpStatusCode.Created);
            return ($"entries/{id}", new JsonObject
            {
                ["locale"] = "en", ["target"] = "shared",
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("b", "B en") }),
            });
        }),
        // Aligning a list that differs between two languages (an ordinary one, since no write leaves a matched list
        // that way): the chosen language's items stay first, items only the other language has go after them.
        ("entries.alignList", async () =>
        {
            static JsonObject Input(string key, string label) => new()
            {
                ["key"] = key, ["type"] = "formInput", ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv" },
            };
            var created = (await host.Authoring.PostJson("entries", new JsonObject
            {
                ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject { ["title"] = "Form", ["ordinary"] = new JsonArray(Input("a", "A en")) },
            })).Expect(HttpStatusCode.Created).Json;
            var id = (string)created["entry"]!["id"]!;
            (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
            {
                ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
                ["fields"] = new JsonObject { ["title"] = "Skjema", ["ordinary"] = new JsonArray(Input("a", "A nb"), Input("b", "B nb")) },
            })).Expect(HttpStatusCode.Created);
            return ($"entries/{id}/align-list", new JsonObject { ["field"] = "ordinary", ["from"] = "en", ["target"] = "shared" });
        }),
        ("entries.replacePart", async () =>
        {
            var id = await PageAsync();
            var read = (await host.Authoring.GetJson($"entries/{id}")).Json;
            return ($"entries/{id}/parts/invariant", new JsonObject { ["fields"] = new JsonObject { ["slug"] = Next("replaced"), ["heading"] = "Replaced", ["publishedOn"] = "2027-03-02" }, ["baseRevision"] = read["sys"]!["revision"]!.DeepClone() });
        }),
        ("entries.publish", async () => ($"entries/{await PageAsync(publish: false)}/publish", null)),
        // Together: a new page, its new parent, and one with nothing to publish.
        ("entries.publish", async () =>
        {
            var parent = await PageAsync(publish: false);
            var child = await Entries.CreateAsync(host, Entries.LandingPage(Next("child"), site: "main", parent: parent));
            return ($"entries/{child}/publish", new JsonObject { ["with"] = new JsonArray(parent, await PageAsync()) });
        }),
        ("entries.addLocale", async () =>
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author(Next("Author"), "Bio"));
            return ($"entries/{author}/locales", new JsonObject { ["locale"] = "nb", ["from"] = "en", ["fields"] = new JsonObject { ["bio"] = "Biografi" } });
        }),
        ("entries.unpublish", async () => ($"entries/{await PageAsync()}/unpublish", null)),
        ("entries.delete", async () => ($"entries/{await PageAsync()}/delete", null)),
        ("entries.restore", async () =>
        {
            var id = await PageAsync();
            (await host.Authoring.PostJson($"entries/{id}/delete")).Expect(HttpStatusCode.OK);
            return ($"entries/{id}/restore", null);
        }),
        ("entries.move", async () =>
        {
            var parent = await PageAsync();
            var child = await PageAsync();
            return ($"entries/{child}/move", new JsonObject { ["parent"] = parent });
        }),
        ("entries.setPublishUntil", async () => ($"entries/{await PageAsync()}/publish-until", new JsonObject { ["publishUntil"] = host.Clock.GetUtcNow().AddDays(1).ToString("O"), ["target"] = "shared" })),
        ("entries.setVisibility", async () => ($"entries/{await PageAsync()}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })),
        ("drafts.checkpoint", async () =>
        {
            var page = await PageAsync();
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Draft" } })).Expect(HttpStatusCode.OK);
            return ($"entries/{page}/checkpoints", new JsonObject { ["note"] = "Saved" });
        }),
        // The shared draft's value into a changeset that drafts another part of an entry never published: the part is forked.
        ("entries.update", async () =>
        {
            var author = await Entries.CreateAsync(host, Entries.Author(Next("Author"), "Shared draft"));
            var changeset = await ChangesetAsync();
            (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["handle"] = "changed" } })).Expect(HttpStatusCode.OK);
            return ($"entries/{author}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["bio"] = "Shared draft" } });
        }),
        ("entries.restoreVersion", async () =>
        {
            var page = await PageAsync();
            var version = (string)(await host.Authoring.GetJson($"entries/{page}/versions")).Expect(HttpStatusCode.OK).Json["items"]![0]!["id"]!;
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Changed" } })).Expect(HttpStatusCode.OK);
            return ($"entries/{page}/versions/{version}/restore", new JsonObject { ["target"] = "shared" });
        }),
        ("drafts.resolveConflicts", async () =>
            ($"entries/{await PageAsync()}/conflicts", new JsonObject { ["resolutions"] = new JsonArray(new JsonObject { ["field"] = "heading", ["take"] = "mine" }) })),
        ("changesets.create", () => Task.FromResult(("changesets", (JsonObject?)new JsonObject { ["title"] = Next("New changeset") }))),
        ("changesets.update", async () => ($"changesets/{await ChangesetAsync()}", new JsonObject { ["title"] = "Renamed" })),
        ("changesets.addEntry", async () => ($"changesets/{await ChangesetAsync()}/entries", new JsonObject { ["entry"] = await PageAsync(), ["from"] = "published" })),
        // move: the shared draft goes into the changeset (a checkpoint keeps it first).
        ("changesets.addEntry", async () =>
        {
            var page = await PageAsync();
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Shared draft" } })).Expect(HttpStatusCode.OK);
            return ($"changesets/{await ChangesetAsync()}/entries", new JsonObject { ["entry"] = page, ["move"] = true });
        }),
        ("entries.duplicate", async () => ($"entries/{await PageAsync()}/duplicate", null)),
        ("drafts.discard", async () =>
        {
            var page = await PageAsync();
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "To discard" } })).Expect(HttpStatusCode.OK);
            return ($"entries/{page}/drafts/discard", null);
        }),
        ("drafts.lease", async () => ($"entries/{await PageAsync()}/leases", new JsonObject { ["takeOver"] = true })),
        ("presence.report", async () => ($"entries/{await PageAsync()}/presence", new JsonObject { ["locale"] = "en" })),
        ("presence.leave", async () => ($"entries/{await PageAsync()}/presence/leave", new JsonObject { ["locale"] = "en" })),
        ("drafts.releaseLease", async () =>
        {
            var page = await PageAsync();
            (await host.Authoring.PostJson($"entries/{page}/leases")).Expect(HttpStatusCode.OK);
            return ($"entries/{page}/leases/release", null);
        }),
        ("changesets.removeEntry", async () =>
        {
            var page = await PageAsync();
            return ($"changesets/{await ChangesetAsync(page)}/entries/{page}/remove", null);
        }),
        ("changesets.publish", async () => ($"changesets/{await ChangesetAsync(await PageAsync())}/publish", null)),
        ("changesets.schedule", async () =>
            ($"changesets/{await ChangesetAsync(await PageAsync())}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })),
        ("changesets.updateScheduled", async () =>
        {
            var page = await PageAsync();
            var changeset = await ChangesetAsync(page);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(1).ToString("O") })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["summary"] = "Newer shared draft" } })).Expect(HttpStatusCode.OK);
            return ($"changesets/{changeset}/update-scheduled", new JsonObject { ["entries"] = new JsonArray(page) });
        }),
        ("changesets.unschedule", async () =>
        {
            var changeset = await ChangesetAsync(await PageAsync());
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(2).ToString("O") }))
                .Expect(HttpStatusCode.OK);
            return ($"changesets/{changeset}/unschedule", null);
        }),
        ("comments.create", async () => ("comments", new JsonObject { ["entry"] = await PageAsync(), ["path"] = "heading", ["quote"] = "page", ["body"] = "Shorter, please." })),
        ("comments.reply", async () => ($"comments/{await CommentAsync()}/replies", new JsonObject { ["body"] = "Which word?" })),
        ("comments.markFixed", async () => ($"comments/{await CommentAsync()}/fixed", new JsonObject { ["changeset"] = await ChangesetAsync(), ["reply"] = "Done." })),
        ("comments.resolve", async () => ($"comments/{await CommentAsync()}/resolve", null)),
        ("comments.reopen", async () =>
        {
            var comment = await CommentAsync();
            (await host.Authoring.PostJson($"comments/{comment}/resolve")).Expect(HttpStatusCode.OK);
            return ($"comments/{comment}/reopen", null);
        }),
        ("comments.delete", async () => ($"comments/{await CommentAsync()}/delete", null)),
        ("changesets.abandon", async () => ($"changesets/{await ChangesetAsync(await PageAsync())}/abandon", null)),
        ("changesets.requestReview", async () => ($"changesets/{await ChangesetAsync(await PageAsync())}/request-review", new JsonObject { ["comment"] = "Ready" })),
        // The development token is no person in a session: both answer refused/personRequired (ApprovalTests covers approving).
        ("changesets.approve", async () => ($"changesets/{await ChangesetAsync(await PageAsync())}/approve", new JsonObject { ["contentHash"] = "sha256:reviewed" })),
        ("changesets.reject", async () =>
        {
            var changeset = await ChangesetAsync(await PageAsync());
            (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
            return ($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Not yet" });
        }),
        ("schema.approve", () => Task.FromResult(("schema/plan/approve", (JsonObject?)new JsonObject { ["planHash"] = "sha256:reviewed" }))),
        ("schema.apply", () => Task.FromResult(("schema/apply", (JsonObject?)new JsonObject()))),
        ("plans.apply", () => Task.FromResult(("plans/apply", (JsonObject?)new JsonObject
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = Guid.NewGuid().ToString(), ["changeset"] = new JsonObject { ["title"] = "Seed" }, ["publish"] = true,
                ["steps"] = new JsonArray(new JsonObject { ["create"] = "author", ["key"] = "kari", ["fields"] = new JsonObject { ["name"] = Next("Kari") } }),
            },
        }))),
        ("migrations.run", () => Task.FromResult(("migrations/2027-unknown/run", (JsonObject?)new JsonObject()))),
        ("tokens.create", () => Task.FromResult(("tokens", (JsonObject?)new JsonObject { ["name"] = Next("Token"), ["scopes"] = new JsonArray("content:read") }))),
        ("tokens.revoke", async () =>
        {
            var created = (await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = Next("Token") })).Expect(HttpStatusCode.Created).Json;
            return ($"tokens/{created["token"]!["id"]}/revoke", null);
        }),
        ("connections.revoke", async () => ($"connections/{await ConnectionAsync()}/revoke", null)),
        // A person's own passkeys change only from a session on the host's pages: these calls are refused alike, dry or real.
        ("passkeys.beginRegistration", () => Task.FromResult(("passkeys/options", (JsonObject?)null))),
        ("passkeys.register", () => Task.FromResult(("passkeys", (JsonObject?)new JsonObject { ["credential"] = "{}" }))),
        ("passkeys.delete", () => Task.FromResult(("passkeys/q83vEjRWeJA/delete", (JsonObject?)null))),
        ("clients.create", () => Task.FromResult(("clients", (JsonObject?)new JsonObject { ["name"] = Next("Pipeline"), ["roles"] = new JsonArray("author"), ["scopes"] = new JsonArray("content:read") }))),
        ("graphql.registerDocuments", () => Task.FromResult(("graphql/documents", (JsonObject?)new JsonObject
        {
            ["documents"] = new JsonArray($"query {Next("Page").Replace("-", "", StringComparison.Ordinal)}($path: String!) {{ resolve(path: $path) {{ __typename }} }}"),
        }))),
        ("clients.rotateSecret", async () => ($"clients/{await ServiceClientAsync()}/rotate-secret", null)),
        ("clients.delete", async () => ($"clients/{await ServiceClientAsync()}/delete", null)),
        ("preview.createToken", async () => ("preview-tokens", new JsonObject { ["site"] = "main", ["changesets"] = new JsonArray(await ChangesetAsync()), ["shared"] = true })),
        // A published changeset's version overlay (M24-B): the dry run builds it in its rolled-back transaction, as the real call does in its own.
        ("preview.createToken", async () =>
        {
            var changeset = await ChangesetAsync(withPage: await PageAsync());
            (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
            return ("preview-tokens", new JsonObject { ["site"] = "main", ["versions"] = new JsonObject { ["changeset"] = changeset, ["side"] = "before" } });
        }),
        ("runs.cancel", () => Task.FromResult(($"runs/{Guid.NewGuid()}/cancel", (JsonObject?)null))),
        ("components.extract", async () =>
        {
            var (author, root) = await DocsAsync();
            var article = await Entries.CreateAndPublishAsync(host, Entries.Article(Next("article"), "Article", author, parent: root,
                extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["key"] = "h1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "H" } }) }));
            return ($"entries/{article}/components/h1/extract", new JsonObject { ["locale"] = "en" });
        }),
        ("components.inline", async () =>
        {
            var (author, root) = await DocsAsync();
            var hero = await Entries.CreateAndPublishAsync(host, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Shared" } });
            var article = await Entries.CreateAndPublishAsync(host, Entries.Article(Next("article"), "Article", author, parent: root,
                extra: new JsonObject { ["sections"] = new JsonArray(new JsonObject { ["key"] = "s1", ["type"] = "hero", ["ref"] = hero }) }));
            return ($"entries/{article}/components/s1/inline", new JsonObject { ["locale"] = "en" });
        }),
        // JSON has no file: both answer usage/badUpload (MediaTests covers real uploads).
        ("uploads.create", () => Task.FromResult(("uploads", (JsonObject?)new JsonObject()))),
        ("jobs.run", () => Task.FromResult(("jobs/retention.expired/run", (JsonObject?)null))),
        ("webhooks.create", () => Task.FromResult(("webhooks", (JsonObject?)new JsonObject
        {
            ["name"] = Next("hook"), ["url"] = "https://hooks.example.com/aronia", ["events"] = new JsonArray("entry.*"),
            ["secret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["types"] = new JsonArray("article"), ["include"] = "document", ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-01-01" } },
            ["select"] = "heading",
        }))),
        ("webhooks.update", async () => ($"webhooks/{await WebhookAsync("events")}", new JsonObject
        {
            ["events"] = new JsonArray("entry.published"), ["enabled"] = false, ["types"] = new JsonArray("article"), ["include"] = "document",
            ["where"] = new JsonObject { ["publishedOn"] = new JsonObject { ["gte"] = "2027-01-01" } }, ["select"] = "heading",
        })),
        ("webhooks.delete", async () => ($"webhooks/{await WebhookAsync()}/delete", null)),
        ("webhooks.test", () => Task.FromResult(($"webhooks/{Guid.NewGuid()}/test", (JsonObject?)null))),
        ("webhooks.redeliver", () => Task.FromResult(($"webhooks/deliveries/{Guid.NewGuid()}/redeliver", (JsonObject?)null))),
        ("handlers.replay", async () => ($"handlers/{await HandlerAsync("parked")}/replay", null)),
        ("handlers.skip", async () => ($"handlers/{await HandlerAsync("retrying")}/skip", null)),
        ("handlers.forget", async () => ($"handlers/{await HandlerAsync("parked")}/forget", null)),
        ("testModule.echo", () => Task.FromResult(("test-module/echo", (JsonObject?)new JsonObject { ["message"] = "Hello" }))),
        ("testModule.remember", () => Task.FromResult(("test-module/remember", (JsonObject?)new JsonObject { ["word"] = "hello" }))),
        ("testModule.announce", () => Task.FromResult(("test-module/announce", (JsonObject?)new JsonObject { ["word"] = "hello" }))),
        ("testModule.onlyPeople", () => Task.FromResult(("test-module/only-people", (JsonObject?)new JsonObject { ["word"] = "hello" }))),
        // Last: it deletes the content the cases above made (and the fixtures they share).
        ("system.reset", () => Task.FromResult(("system/reset", (JsonObject?)null))),
        ("environment.adopt", () => Task.FromResult(("environment/adopt", (JsonObject?)null))),
        ("sync.pull", async () =>
        {
            await SyncSourceAsync();
            return ("sync/pull", new JsonObject { ["source"] = "prod" });
        }),
        // A file an asset here uses that falls through to prod with its bytes here already: both calls find it present (the
        // real one forgets where it falls through to, the dry run rolls that back), and none left.
        ("sync.fetchFiles", async () =>
        {
            var pdf = System.Text.Encoding.ASCII.GetBytes($"%PDF-1.4\n% {Next("falls")}\ntrailer << >>\n%%EOF\n");
            var sha = (string)(await MediaTests.UploadAsync(host, pdf, "falls.pdf", "application/pdf")).Expect(HttpStatusCode.Created).Json["blob"]!["sha256"]!;
            var asset = await Entries.CreateAndPublishAsync(host, new JsonObject
            {
                ["type"] = "file", ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["title"] = "Falls" },
            });
            await Database.ExecuteAsync(host, "UPDATE aronia.blobs SET metadata = jsonb_set(metadata, '{fallthrough}', $1::jsonb) WHERE sha256 = $2",
                new JsonObject { ["source"] = "prod", ["asset"] = asset, ["name"] = "falls.pdf" }.ToJsonString(), sha);
            return ("sync/files", new JsonObject { ["source"] = "prod" });
        }),
        ("sync.push", async () => ("sync/push", new JsonObject { ["changes"] = (await host.Authoring.GetJson("sync/changes")).Expect(HttpStatusCode.OK).Json.DeepClone() })),
    ];
}
