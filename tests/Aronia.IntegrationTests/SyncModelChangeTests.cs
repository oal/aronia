using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Sync after the content model changes: an entry nobody edited here isn't a conflict when the plan creates no published
/// version, and real edits here still are (docs/spec/11-dx-testing.md#environment-sync).
/// </summary>
public sealed class SyncModelChangeTests : IDisposable
{
    private readonly string _sourceBlobs = Directory.CreateTempSubdirectory("aronia-sync-model-source-").FullName;
    private readonly string _targetBlobs = Directory.CreateTempSubdirectory("aronia-sync-model-target-").FullName;

    public void Dispose()
    {
        foreach (var folder in new[] { _sourceBlobs, _targetBlobs })
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, bool> NonVersionEdits => new()
    {
        { "parent", false }, { "parent", true },
        { "visibility", false }, { "visibility", true },
        { "schedule", false }, { "schedule", true },
        { "draft", false }, { "draft", true },
        { "unpublish", false }, { "unpublish", true },
        { "delete", false }, { "delete", true },
        { "restore", false }, { "restore", true },
    };

    public static TheoryData<string, bool, bool> MissingBaseEdits => new()
    {
        { "unpublish", false, false }, { "unpublish", false, true },
        { "unpublish", true, false }, { "unpublish", true, true },
        { "delete", false, false }, { "delete", false, true },
        { "delete", true, false }, { "delete", true, true },
        { "none", false, false }, { "none", false, true },
        { "none", true, false }, { "none", true, true },
    };

    public static TheoryData<string, bool, bool> UnpublishedEdits => new()
    {
        { "move", false, false }, { "move", false, true },
        { "move", true, false }, { "move", true, true },
        { "visibility", false, false }, { "visibility", false, true },
        { "visibility", true, false }, { "visibility", true, true },
        { "end", false, false }, { "end", false, true },
        { "end", true, false }, { "end", true, true },
    };

    private sealed class Pair : IAsyncDisposable
    {
        private readonly bool _push;
        private Pair(AroniaTestHost source, AroniaTestHost target, bool push)
        {
            Source = source;
            Target = target;
            _push = push;
        }

        public AroniaTestHost Source { get; private set; }

        public AroniaTestHost Target { get; private set; }

        public static async Task<Pair> StartAsync(bool push, string sourceBlobs, string targetBlobs, bool review = false, int pageSize = 0,
            IReadOnlyDictionary<string, string?>? targetExtra = null)
        {
            var source = await EditedModel.StartAsync(
                new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" },
                cms => cms.UseFileSystemBlobs(sourceBlobs).UseNetVips(), listen: true);
            var configuration = new Dictionary<string, string?>();
            if (push)
            {
                configuration["Aronia:Environment"] = review ? "staging" : "development";
                configuration["Aronia:Sync:PushFrom:0"] = "prod";
                if (review)
                {
                    configuration["Aronia:Authoring:DevelopmentToken"] = null;
                }
            }
            else
            {
                var token = (await source.ExecuteAsync(new CreateToken { Name = "Sync", Scopes = ["content:read"] })).Secret;
                configuration["Aronia:Sync:Sources:prod:Url"] = source.Address!.ToString();
                configuration["Aronia:Sync:Sources:prod:Token"] = token;
                if (review)
                {
                    configuration["Aronia:Approvals:Required"] = "true";
                }
                if (pageSize > 0)
                {
                    configuration["Aronia:Sync:PageSize"] = pageSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            foreach (var (key, value) in targetExtra ?? new Dictionary<string, string?>())
            {
                configuration[key] = value;
            }
            var target = await EditedModel.StartAsync(configuration, cms => cms.UseFileSystemBlobs(targetBlobs).UseNetVips());
            return new Pair(source, target, push);
        }

        /// <summary>Switches the target to waiting for review on the next sync changeset.</summary>
        public async Task EnableReviewAsync()
        {
            var oldTarget = Target;
            Target = _push
                ? await oldTarget.RestartAsync(new Dictionary<string, string?>
                {
                    ["Aronia:Environment"] = "staging",
                    ["Aronia:Authoring:DevelopmentToken"] = null,
                    ["Aronia:Sync:PushFrom:0"] = "prod",
                })
                : await oldTarget.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        }

        public async Task EnableApprovalReviewAsync()
        {
            var oldTarget = Target;
            Target = await oldTarget.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "true" });
        }

        public async Task DisableReviewAsync()
        {
            var oldTarget = Target;
            Target = _push
                ? await oldTarget.RestartAsync(new Dictionary<string, string?>
                {
                    ["Aronia:Environment"] = "development",
                    ["Aronia:Sync:PushFrom:0"] = "prod",
                })
                : await oldTarget.RestartAsync(new Dictionary<string, string?> { ["Aronia:Approvals:Required"] = "false" });
        }

        /// <summary>Gets the source's change into a sync changeset waiting for a person's review, and returns it.</summary>
        public async Task<Guid> WaitingChangesetAsync()
        {
            if (_push)
            {
                var since = await CursorAsync(Target);
                var changes = await Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
                Assert.Equal("pushed", (await Target.ExecuteAsync(new SyncPush { Changes = changes })).Step);
                var finish = await Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
                Assert.Equal("awaitingApproval", finish.Step);
                return finish.Changeset!.Value;
            }
            for (var i = 0; i < 50; i++)
            {
                var step = (await Target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
                if ((string?)step["step"] == "awaitingApproval")
                {
                    return Guid.Parse((string)step["changeset"]!);
                }
            }
            throw new InvalidOperationException("sync.pull didn't wait for review");
        }

        public async Task<Guid> PendingChangesetAsync() =>
            (await Target.ExecuteAsync(new ListSyncSources())).Items.Single().PendingChangeset!.Value;

        private async Task<Actor> PersonActorAsync()
        {
            var now = Target.Clock.GetUtcNow();
            var session = Guid.CreateVersion7(now);
            await Database.ExecuteAsync(Target, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
            await Database.ExecuteAsync(Target, """
                INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
                VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, $3, 'passkey')
                """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
            return Actor.LocalDeveloper("aronia-admin") with { SessionId = session };
        }

        public async Task ApproveChangesetAsync(Guid changeset)
        {
            var actor = await PersonActorAsync();
            var hash = (await Target.ExecuteAsync(new GetChangeset { Changeset = changeset })).ContentHash!;
            await Target.Executor.ExecuteAsync(new ApproveChangeset { Changeset = changeset, ContentHash = hash }, new ExecutionOptions(actor), Ct);
        }

        public async Task RejectChangesetAsync(Guid changeset)
        {
            var actor = await PersonActorAsync();
            await Target.Executor.ExecuteAsync(new RejectChangeset { Changeset = changeset, Comment = "Please change it" }, new ExecutionOptions(actor), Ct);
        }

        public async Task PublishChangesetAsync(Guid changeset)
        {
            await ApproveChangesetAsync(changeset);
            await Target.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        }

        public async Task PublishScheduledChangesetAsync(Guid changeset)
        {
            await ApproveChangesetAsync(changeset);
            await Target.ExecuteAsync(new ScheduleChangeset { Changeset = changeset, PublishAt = Target.Clock.GetUtcNow().AddMinutes(1) });
            Target.Clock.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(1, await Target.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        }

        public async Task PublishAsAsync(Guid changeset, Actor actor)
        {
            await ApproveChangesetAsync(changeset);
            await Target.Executor.ExecuteAsync(new PublishChangeset { Changeset = changeset }, new ExecutionOptions(actor), Ct);
        }

        /// <summary>Restarts both hosts on the model the edit makes of the test model.</summary>
        public async Task RestartAsync(Action<JsonObject> edit)
        {
            EditedModel.Use(edit);
            var oldSource = Source;
            var oldTarget = Target;
            Source = await oldSource.RestartAsync();
            Target = _push
                ? await oldTarget.RestartAsync()
                : await oldTarget.RestartAsync(new Dictionary<string, string?> { ["Aronia:Sync:Sources:prod:Url"] = Source.Address!.ToString() });
        }

        public async Task<IReadOnlyList<Guid>> SyncAsync(bool theirs = false)
        {
            if (!_push)
            {
                var steps = new List<JsonObject>();
                for (var i = 0; i < 50; i++)
                {
                    var request = new JsonObject { ["source"] = "prod" };
                    if (theirs)
                    {
                        request["theirs"] = true;
                    }
                    var step = (await Target.Authoring.PostJson("sync/pull", request)).Expect(HttpStatusCode.OK).Json;
                    steps.Add(step);
                    if ((bool?)step["more"] != true)
                    {
                        return [.. steps.SelectMany(s => s["conflicts"]!.AsArray()).Select(c => Guid.Parse((string)c!["entry"]!))];
                    }
                }
                throw new InvalidOperationException("sync.pull didn't finish");
            }
            var since = await CursorAsync(Target);
            var changes = await Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
            var results = new List<SyncResult> { await Target.ExecuteAsync(new SyncPush { Changes = changes, Theirs = theirs }) };
            while (results[^1].More)
            {
                results.Add(await Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true, Theirs = theirs }));
            }
            return [.. results.SelectMany(r => r.Conflicts).Select(c => c.Entry)];
        }

        /// <summary>Approves a waiting sync changeset and lets the next sync step publish it.</summary>
        public async Task PublishWaitingByNextSyncStepAsync(Guid changeset)
        {
            await ApproveChangesetAsync(changeset);
            await DisableReviewAsync();
            Assert.Empty(await FinishSyncAsync());
        }

        /// <summary>The next sync step after a sync changeset was approved: it publishes that changeset instead of a person.</summary>
        public async Task<IReadOnlyList<Guid>> FinishSyncAsync()
        {
            if (!_push)
            {
                return await SyncAsync();
            }
            var since = await CursorAsync(Target);
            var changes = await Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
            var results = new List<SyncResult> { await Target.ExecuteAsync(new SyncPush { Changes = changes, Finish = true }) };
            while (results[^1].More)
            {
                results.Add(await Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true }));
            }
            return [.. results.SelectMany(r => r.Conflicts).Select(c => c.Entry)];
        }

        public async ValueTask DisposeAsync()
        {
            await Target.DisposeAsync();
            await Source.DisposeAsync();
        }
    }

    private static async Task<string?> CursorAsync(AroniaTestHost target) =>
        (await target.ExecuteAsync(new ListSyncSources())).Items.FirstOrDefault()?.Cursor;

    private static string? Text(JsonObject? values, string key) =>
        values?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? ItemField(SyncItem item, string key) =>
        Text(item.Invariant, key) ?? item.Variants?.Values.Select(v => Text(v, key)).FirstOrDefault(v => v is not null);

    private static bool Shows(IReadOnlyList<SyncItem> items, string entry, Func<SyncItem, bool> predicate) =>
        items.Any(i => i.Entry == Guid.Parse(entry) && predicate(i));

    private static async Task WaitForChangeAsync(AroniaTestHost source, string entry, Func<SyncItem, bool> predicate, AroniaTestHost target)
    {
        var since = await CursorAsync(target);
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!Shows((await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since })).Items, entry, predicate))
        {
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }

    private static async Task<string?> FieldAsync(AroniaTestHost host, string entry, string field, string site = "main", string locale = "en")
    {
        var reply = await host.Query.GetJson($"entries/{entry}?site={site}&locale={locale}");
        if (reply.Status != HttpStatusCode.OK)
        {
            return null;
        }
        var fields = reply.Json["entry"]?["fields"] ?? reply.Json["fields"];
        return Text(fields as JsonObject, field);
    }

    private static async Task EditAsync(AroniaTestHost host, string entry, string field, string value, string? locale = null, bool publish = true)
    {
        var body = new JsonObject { ["set"] = new JsonObject { [field] = value } };
        if (locale is not null)
        {
            body["locale"] = locale;
        }
        (await host.Authoring.PatchJson($"entries/{entry}", body)).Expect(HttpStatusCode.OK);
        if (publish)
        {
            (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
        }
    }

    private static Task<string> PublishPageAsync(AroniaTestHost host, string slug, string? parent = null, string summary = "Summary") =>
        Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, "Heading " + slug, site: "main", parent: parent,
            extra: new JsonObject { ["summary"] = summary }));

    private static async Task<(Pair Pair, string Page)> SeededPageAsync(bool push, string sourceBlobs, string targetBlobs)
    {
        var pair = await Pair.StartAsync(push, sourceBlobs, targetBlobs);
        var page = await PublishPageAsync(pair.Source, "home");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        return (pair, page);
    }

    private static async Task<(Pair Pair, string Page)> ReviewSeededPageAsync(bool push, string sourceBlobs, string targetBlobs)
    {
        var pair = await Pair.StartAsync(push, sourceBlobs, targetBlobs, review: true);
        var page = await PublishPageAsync(pair.Source, "home");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());
        return (pair, page);
    }

    private static async Task<IReadOnlyList<Guid>> ConflictsAsync(Pair pair) =>
        [.. (await pair.SyncAsync()).Concat(await pair.SyncAsync()).Distinct()];

    private static Task<string?> StoredSummaryAsync(AroniaTestHost host, string entry) =>
        Database.ScalarTextAsync(host,
            "SELECT v.data ->> 'summary' FROM aronia.versions v JOIN aronia.parts p ON p.published_version_id = v.id WHERE p.entry_id = $1 AND p.locale = ''",
            Guid.Parse(entry));

    private static async Task AdoptWithoutBasesAsync(AroniaTestHost target)
    {
        target.Clock.Advance(TimeSpan.FromHours(1));
        await Database.ExecuteAsync(target, "UPDATE aronia.environment SET adopted_at = $1", target.Clock.GetUtcNow());
        await Database.ExecuteAsync(target, "DELETE FROM aronia.sync_entries");
    }

    private static async Task PublishLocalAsync(Pair pair, bool push, Guid entry, string field, string value)
    {
        if (push)
        {
            await pair.Target.ExecuteAsync(new UpdateEntry { Entry = entry, Set = new JsonObject { [field] = value } });
            await pair.Target.ExecuteAsync(new PublishEntry { Entry = entry });
            return;
        }
        var local = await pair.Target.ExecuteAsync(new CreateChangeset { Title = "Local edit" });
        await pair.Target.ExecuteAsync(new UpdateEntry { Entry = entry, Changeset = local.Id, Set = new JsonObject { [field] = value } });
        await pair.Target.ExecuteAsync(new RequestChangesetReview { Changeset = local.Id });
        await pair.PublishChangesetAsync(local.Id);
    }

    private static async Task<string> AuthorWithNbAsync(AroniaTestHost host, string name, string enBio, string nbBio)
    {
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author(name, enBio));
        (await host.Authoring.PostJson($"entries/{author}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = nbBio } }))
            .Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        return author;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renamed_field_does_not_make_an_unedited_entry_a_conflict(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;

        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        await EditAsync(pair.Source, page, "abstract", "New summary");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "abstract") == "New summary", pair.Target);

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("New summary", await FieldAsync(pair.Target, page, "abstract"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_added_nullable_field_does_not_make_an_unedited_entry_a_conflict(bool push)
    {
        EditedModel.Use(m =>
        {
            var fields = SchemaPlanTests.Type(m, "author")["fields"]!.AsArray();
            fields.Remove(fields.Single(f => (string?)f!["key"] == "handle"));
        });
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(_ => { });
        await EditAsync(pair.Source, author, "handle", "kari");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "handle") == "kari", pair.Target);

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("kari", await FieldAsync(pair.Target, author, "handle", site: "docs"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_real_edit_on_the_target_after_a_model_change_is_still_a_conflict(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;

        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        await EditAsync(pair.Target, page, "abstract", "Target edit");
        await EditAsync(pair.Source, page, "abstract", "Source edit");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "abstract") == "Source edit", pair.Target);

        Assert.Equal([Guid.Parse(page)], await pair.SyncAsync());
        Assert.Equal("Target edit", await FieldAsync(pair.Target, page, "abstract"));
    }

    [Theory]
    [MemberData(nameof(NonVersionEdits))]
    public async Task A_real_edit_with_not_a_new_published_version_is_still_a_conflict_after_a_model_change(string edit, bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        Guid? movedTo = null;
        if (edit == "parent")
        {
            var left = await PublishPageAsync(pair.Source, "left", page, "Left summary");
            var right = await PublishPageAsync(pair.Source, "right", page, "Right summary");
            await WaitForChangeAsync(pair.Source, right, i => ItemField(i, "summary") == "Right summary", pair.Target);
            Assert.Empty(await pair.SyncAsync());
            movedTo = Guid.Parse(right);
            Assert.NotNull(left);
            page = await PublishPageAsync(pair.Source, "child", left, "Child summary");
            await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Child summary", pair.Target);
            Assert.Empty(await pair.SyncAsync());
        }
        if (edit == "restore")
        {
            (await pair.Source.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
            await WaitForChangeAsync(pair.Source, page, i => i.Deleted, pair.Target);
            Assert.Empty(await pair.SyncAsync());
        }

        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        switch (edit)
        {
            case "parent":
                (await Routes.MoveAsync(pair.Target, page, new JsonObject { ["parent"] = movedTo!.Value.ToString() })).Expect(HttpStatusCode.OK);
                Assert.Equal(movedTo.Value.ToString(), await Database.ScalarTextAsync(pair.Target,
                    "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", Guid.Parse(page)));
                break;
            case "visibility":
                (await pair.Target.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", Guid.Parse(page)));
                break;
            case "schedule":
            {
                var until = pair.Target.Clock.GetUtcNow().AddHours(1);
                (await pair.Target.Authoring.PostJson($"entries/{page}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") }))
                    .Expect(HttpStatusCode.OK);
                Assert.NotNull(await Database.ScalarTextAsync(pair.Target,
                    "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(page)));
                break;
            }
            case "draft":
                await EditAsync(pair.Target, page, "abstract", "Draft only", publish: false);
                Assert.Equal("Draft only", await Database.ScalarTextAsync(pair.Target,
                    "SELECT data ->> 'abstract' FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND locale = ''", Guid.Parse(page)));
                break;
            case "unpublish":
                (await pair.Target.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
                Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                    "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
                break;
            case "delete":
                (await pair.Target.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
                Assert.Equal("deleted", await Database.ScalarTextAsync(pair.Target, "SELECT lifecycle FROM aronia.entries WHERE id = $1", Guid.Parse(page)));
                break;
            case "restore":
                (await pair.Target.Authoring.PostJson($"entries/{page}/restore")).Expect(HttpStatusCode.OK);
                Assert.Equal("active", await Database.ScalarTextAsync(pair.Target, "SELECT lifecycle FROM aronia.entries WHERE id = $1", Guid.Parse(page)));
                break;
        }

        if (edit == "restore")
        {
            (await pair.Source.Authoring.PostJson($"entries/{page}/restore")).Expect(HttpStatusCode.OK);
        }
        await EditAsync(pair.Source, page, "abstract", "Source edit");
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "abstract") == "Source edit", pair.Target);

        Assert.Equal([Guid.Parse(page)], await pair.SyncAsync());
        switch (edit)
        {
            case "parent":
                Assert.Equal(movedTo!.Value.ToString(), await Database.ScalarTextAsync(pair.Target,
                    "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", Guid.Parse(page)));
                break;
            case "visibility":
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", Guid.Parse(page)));
                break;
            case "schedule":
                Assert.NotNull(await Database.ScalarTextAsync(pair.Target,
                    "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", Guid.Parse(page)));
                break;
            case "draft":
                Assert.Equal("Draft only", await Database.ScalarTextAsync(pair.Target,
                    "SELECT data ->> 'abstract' FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND locale = ''", Guid.Parse(page)));
                Assert.Equal("Summary", await FieldAsync(pair.Target, page, "abstract"));
                break;
            case "unpublish":
            case "delete":
                Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                    "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
                break;
            case "restore":
                Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                    "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_published_locale_on_the_target_is_still_a_conflict_after_a_model_change(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(m => EditedModel.RenameField(m, "author", "bio", "biography"));
        (await pair.Target.Authoring.PostJson($"entries/{author}/locales", new JsonObject
        {
            ["locale"] = "nb", ["fields"] = new JsonObject { ["biography"] = "Target nb" },
        })).Expect(HttpStatusCode.Created);
        (await pair.Target.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await EditAsync(pair.Source, author, "biography", "Source en", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "biography") == "Source en", pair.Target);

        Assert.Equal([Guid.Parse(author)], await pair.SyncAsync());
        Assert.Equal("Target nb", await FieldAsync(pair.Target, author, "biography", site: "docs", locale: "nb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_changeset_a_person_published_keeps_the_versions_it_published_as_the_base_after_a_model_change(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, review: true);
        var page = await PublishPageAsync(pair.Source, "home");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        await EditAsync(pair.Source, page, "abstract", "New summary");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "abstract") == "New summary", pair.Target);

        Assert.Empty(await pair.SyncAsync());
        Assert.Empty(await pair.SyncAsync());
        await pair.PublishChangesetAsync(await pair.PendingChangesetAsync());
        Assert.Equal("New summary", await FieldAsync(pair.Target, page, "abstract"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_published_on_the_target_while_a_sync_changeset_waits_for_review_is_a_conflict(bool push)
    {
        var (pair, page) = await ReviewSeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var id = Guid.Parse(page);

        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        if (push)
        {
            await pair.Target.ExecuteAsync(new UpdateEntry { Entry = id, Set = new JsonObject { ["heading"] = "Local heading" } });
            await pair.Target.ExecuteAsync(new PublishEntry { Entry = id });
        }
        else
        {
            var local = await pair.Target.ExecuteAsync(new CreateChangeset { Title = "Local heading" });
            await pair.Target.ExecuteAsync(new UpdateEntry { Entry = id, Changeset = local.Id, Set = new JsonObject { ["heading"] = "Local heading" } });
            await pair.Target.ExecuteAsync(new RequestChangesetReview { Changeset = local.Id });
            await pair.PublishChangesetAsync(local.Id);
        }
        await pair.PublishChangesetAsync(waiting);
        Assert.Equal("Local heading", await FieldAsync(pair.Target, page, "heading"));
        Assert.Equal("Source one", await FieldAsync(pair.Target, page, "summary"));

        await EditAsync(pair.Source, page, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Local heading", await FieldAsync(pair.Target, page, "heading"));
        Assert.Equal("Source one", await FieldAsync(pair.Target, page, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_edit_of_a_waiting_sync_draft_is_a_conflict_on_the_next_sync(bool push)
    {
        var (pair, page) = await ReviewSeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var id = Guid.Parse(page);

        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.Target.ExecuteAsync(new UpdateEntry { Entry = id, Changeset = waiting, Set = new JsonObject { ["summary"] = "Reviewed summary" } });
        await pair.PublishChangesetAsync(waiting);
        Assert.Equal("Reviewed summary", await FieldAsync(pair.Target, page, "summary"));

        await EditAsync(pair.Source, page, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Reviewed summary", await FieldAsync(pair.Target, page, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_draft_that_adds_a_locale_with_no_values_in_another_changeset_is_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Old bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var id = Guid.Parse(author);
        var changeset = await pair.Target.ExecuteAsync(new CreateChangeset { Title = "Norwegian" });
        await pair.Target.ExecuteAsync(new AddLocale { Entry = id, Locale = "nb", Changeset = changeset.Id });
        await EditAsync(pair.Source, author, "bio", "New bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "bio") == "New bio", pair.Target);

        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Old bio", await FieldAsync(pair.Target, author, "bio", site: "docs"));
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'nb'", id, changeset.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shared_draft_that_adds_a_locale_with_no_values_is_a_conflict_after_a_model_change(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Old bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(m => EditedModel.RenameField(m, "author", "bio", "biography"));
        var id = Guid.Parse(author);
        await pair.Target.ExecuteAsync(new AddLocale { Entry = id, Locale = "nb" });
        await EditAsync(pair.Source, author, "biography", "New bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "biography") == "New bio", pair.Target);

        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Old bio", await FieldAsync(pair.Target, author, "biography", site: "docs"));
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NULL AND locale = 'nb'", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_planned_in_the_targets_changeset_survives_sync_and_publishes_after(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var id = Guid.Parse(page);
        var changeset = await pair.Target.ExecuteAsync(new CreateChangeset { Title = "Hide page" });
        await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = id, Visibility = ["members"], Changeset = changeset.Id });
        await EditAsync(pair.Source, page, "summary", "New summary");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "New summary", pair.Target);

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(1, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.changes WHERE changeset_id = $1 AND kind = 'visibility'", changeset.Id));
        Assert.Equal("open", await Database.ScalarTextAsync(pair.Target, "SELECT state FROM aronia.changesets WHERE id = $1", changeset.Id));
        Assert.Equal("New summary", await StoredSummaryAsync(pair.Target, page));

        await pair.Target.ExecuteAsync(new PublishChangeset { Changeset = changeset.Id });
        Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
        Assert.Equal("New summary", await StoredSummaryAsync(pair.Target, page));
    }

    private static async Task ReviewPublishAsync(Pair pair)
    {
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());
    }

    private static async Task<(string Root, string Left, string Right, string Page)> UnpublishedPageAsync(Pair pair)
    {
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        return (root, left, right, page);
    }

    private static async Task<IReadOnlyList<Guid>> PushPendingPagesAsync(Pair pair)
    {
        var cursor = await CursorAsync(pair.Target);
        var firstPage = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = cursor, Limit = 1 });
        var first = await pair.Target.ExecuteAsync(new SyncPush { Changes = firstPage });
        Assert.Equal("pushed", first.Step);
        Assert.True(first.More);
        var secondPage = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = firstPage.Next, Limit = 1 });
        var second = await pair.Target.ExecuteAsync(new SyncPush { Changes = secondPage });
        var done = await pair.Target.ExecuteAsync(new SyncPush { Changes = secondPage with { Items = [], Since = secondPage.Next }, Finish = true });
        return [.. second.Conflicts.Concat(done.Conflicts).Select(c => c.Entry).Distinct()];
    }

    [Theory]
    [MemberData(nameof(MissingBaseEdits))]
    public async Task An_edit_on_an_adopted_target_without_a_base_is_a_conflict(string edit, bool pending, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: pending ? 1 : 0);
        var root = await PublishPageAsync(pair.Source, "home");
        var page = await PublishPageAsync(pair.Source, "other", root);
        var other = pending ? root : null;
        await WaitForChangeAsync(pair.Source, root, i => ItemField(i, "summary") == "Summary", pair.Target);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await AdoptWithoutBasesAsync(pair.Target);
        var id = Guid.Parse(page);
        if (edit == "unpublish")
        {
            (await pair.Target.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        }
        else if (edit == "delete")
        {
            (await pair.Target.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
        }

        if (pending)
        {
            await EditAsync(pair.Source, other!, "summary", "Other source");
            await WaitForChangeAsync(pair.Source, other!, i => ItemField(i, "summary") == "Other source", pair.Target);
        }
        await EditAsync(pair.Source, page, "summary", "Source edit");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source edit", pair.Target);

        IReadOnlyList<Guid> conflicts;
        if (pending && push)
        {
            var cursor = await CursorAsync(pair.Target);
            var firstPage = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = cursor, Limit = 1 });
            var first = await pair.Target.ExecuteAsync(new SyncPush { Changes = firstPage });
            Assert.Equal("pushed", first.Step);
            Assert.True(first.More);
            var secondPage = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = firstPage.Next, Limit = 1 });
            var second = await pair.Target.ExecuteAsync(new SyncPush { Changes = secondPage });
            var done = await pair.Target.ExecuteAsync(new SyncPush { Changes = secondPage with { Items = [], Since = secondPage.Next }, Finish = true });
            conflicts = [.. second.Conflicts.Concat(done.Conflicts).Select(c => c.Entry).Distinct()];
        }
        else
        {
            conflicts = await ConflictsAsync(pair);
        }

        if (edit == "none")
        {
            Assert.Empty(conflicts);
            Assert.Equal("Source edit", await FieldAsync(pair.Target, page, "summary"));
        }
        else
        {
            Assert.Equal([id], conflicts);
            Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
            if (edit == "delete")
            {
                Assert.Equal("deleted", await Database.ScalarTextAsync(pair.Target, "SELECT lifecycle FROM aronia.entries WHERE id = $1", id));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewed_sync_that_removes_a_locale_records_its_base_for_a_later_model_change(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, review: true);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("nb") == true, pair.Target);
        await ReviewPublishAsync(pair);
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        await ReviewPublishAsync(pair);

        await pair.RestartAsync(m => EditedModel.RenameField(m, "author", "bio", "biography"));
        await EditAsync(pair.Source, author, "biography", "New bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "biography") == "New bio", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        await pair.PublishChangesetAsync(await pair.PendingChangesetAsync());
        Assert.Equal("New bio", await FieldAsync(pair.Target, author, "biography", site: "docs"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewed_sync_after_a_locale_was_unpublished_records_its_base_for_a_later_model_change(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, review: true);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("nb") == true, pair.Target);
        await ReviewPublishAsync(pair);
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        await ReviewPublishAsync(pair);
        await EditAsync(pair.Source, author, "bio", "Second bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "bio") == "Second bio", pair.Target);
        await ReviewPublishAsync(pair);

        await pair.RestartAsync(m => EditedModel.RenameField(m, "author", "bio", "biography"));
        await EditAsync(pair.Source, author, "biography", "New bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "biography") == "New bio", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        await pair.PublishChangesetAsync(await pair.PendingChangesetAsync());
        Assert.Equal("New bio", await FieldAsync(pair.Target, author, "biography", site: "docs"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_published_between_a_changesets_publish_and_settlement_is_a_conflict(bool push)
    {
        var (pair, page) = await ReviewSeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var id = Guid.Parse(page);

        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        await PublishLocalAsync(pair, push, id, "heading", "Late heading");
        Assert.Equal("Late heading", await FieldAsync(pair.Target, page, "heading"));
        Assert.Equal("Source one", await FieldAsync(pair.Target, page, "summary"));

        await EditAsync(pair.Source, page, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Late heading", await FieldAsync(pair.Target, page, "heading"));
        Assert.Equal("Source one", await FieldAsync(pair.Target, page, "summary"));
    }

    public static TheoryData<string, bool> ReviewedUnpublishedEdits => new()
    {
        { "move", false }, { "move", true },
        { "visibility", false }, { "visibility", true },
        { "end", false }, { "end", true },
    };

    public static TheoryData<string, bool, string> ReviewedUnpublishedEditRuns
    {
        get
        {
            var data = new TheoryData<string, bool, string>();
            foreach (var (edit, push) in new[] { ("move", false), ("move", true), ("visibility", false), ("visibility", true), ("end", false), ("end", true) })
            {
                foreach (var via in new[] { "settled", "beforeSettlement", "syncStep" })
                {
                    data.Add(edit, push, via);
                }
                if (!push)
                {
                    data.Add(edit, false, "scheduled");
                }
            }
            return data;
        }
    }

    private static async Task EditUnpublishedAsync(Pair pair, string edit, Guid id, Guid right)
    {
        switch (edit)
        {
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(right) });
                break;
            case "visibility":
                await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members"] });
                break;
            case "end":
                await pair.Target.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(id), PublishUntil = pair.Target.Clock.GetUtcNow().AddHours(1) });
                break;
        }
    }

    private static async Task AssertUnpublishedEditKeptAsync(Pair pair, string edit, Guid id, Guid right)
    {
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
        switch (edit)
        {
            case "move":
                Assert.Equal(right.ToString(), await Database.ScalarTextAsync(pair.Target,
                    "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
                break;
            case "visibility":
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
                break;
            case "end":
                Assert.NotNull(await Database.ScalarTextAsync(pair.Target,
                    "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", id));
                break;
        }
    }

    private static async Task<(string Root, string Left, string Right, string Page, Guid Waiting)> ReviewedUnpublishedWaitingAsync(Pair pair, bool endTime = false)
    {
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        if (endTime)
        {
            var until = pair.Source.Clock.GetUtcNow().AddHours(2);
            (await pair.Source.Authoring.PostJson($"entries/{page}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
            await WaitForChangeAsync(pair.Source, page, i => i.PublishUntil == until, pair.Target);
            Assert.Empty(await pair.SyncAsync());
        }
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        return (root, left, right, page, await pair.WaitingChangesetAsync());
    }

    private static async Task<(string Root, string Left, string Right, string Page)> ReviewedUnpublishedPageAsync(Pair pair, string via = "settled", bool endTime = false)
    {
        var (root, left, right, page, waiting) = await ReviewedUnpublishedWaitingAsync(pair, endTime);
        switch (via)
        {
            case "settled":
                await pair.PublishChangesetAsync(waiting);
                Assert.Empty(await pair.SyncAsync());
                await pair.DisableReviewAsync();
                break;
            case "beforeSettlement":
                await pair.PublishChangesetAsync(waiting);
                await pair.DisableReviewAsync();
                break;
            case "syncStep":
                await pair.PublishWaitingByNextSyncStepAsync(waiting);
                break;
            case "scheduled":
                await pair.PublishScheduledChangesetAsync(waiting);
                Assert.Empty(await pair.SyncAsync());
                await pair.DisableReviewAsync();
                break;
            default:
                throw new InvalidOperationException(via);
        }
        return (root, left, right, page);
    }

    [Theory]
    [MemberData(nameof(ReviewedUnpublishedEditRuns))]
    public async Task An_edit_on_an_unpublished_entry_after_a_reviewed_unpublish_is_a_conflict(string edit, bool push, string via)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, right, page) = await ReviewedUnpublishedPageAsync(pair, via);
        var id = Guid.Parse(page);
        await EditUnpublishedAsync(pair, edit, id, Guid.Parse(right));

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Equal([id], await ConflictsAsync(pair));
        await AssertUnpublishedEditKeptAsync(pair, edit, id, Guid.Parse(right));
    }

    [Theory]
    [MemberData(nameof(ReviewedUnpublishedEdits))]
    public async Task An_edit_on_an_unpublished_entry_while_a_republish_changeset_waits_for_review_is_a_conflict(string edit, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, right, page) = await ReviewedUnpublishedPageAsync(pair);
        var id = Guid.Parse(page);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        await pair.EnableReviewAsync();
        var waiting = await pair.WaitingChangesetAsync();
        await pair.DisableReviewAsync();
        await EditUnpublishedAsync(pair, edit, id, Guid.Parse(right));
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));

        await EditAsync(pair.Source, page, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        switch (edit)
        {
            case "move":
                Assert.Equal(right, await Database.ScalarTextAsync(pair.Target,
                    "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
                break;
            case "visibility":
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
                break;
            case "end":
                Assert.NotNull(await Database.ScalarTextAsync(pair.Target,
                    "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", id));
                break;
        }
    }

    [Theory]
    [InlineData("move", false, false)]
    [InlineData("move", true, false)]
    [InlineData("move", false, true)]
    [InlineData("move", true, true)]
    [InlineData("visibility", false, false)]
    [InlineData("visibility", true, false)]
    [InlineData("visibility", false, true)]
    [InlineData("visibility", true, true)]
    public async Task An_edit_on_an_unpublished_entry_while_its_unpublish_changeset_waits_is_a_conflict(string edit, bool push, bool bySync)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (root, _, right, page, waiting) = await ReviewedUnpublishedWaitingAsync(pair);
        var id = Guid.Parse(page);
        await pair.DisableReviewAsync();
        if (edit == "move")
        {
            await pair.Target.ExecuteConfirmedAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });
        }
        else
        {
            await EditUnpublishedAsync(pair, edit, id, Guid.Parse(right));
        }
        // The next sync step finds the changeset waiting and records its pending bases again: the earlier state stays.
        await EditAsync(pair.Source, root, "summary", "Other source");
        await WaitForChangeAsync(pair.Source, root, i => ItemField(i, "summary") == "Other source", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        if (bySync)
        {
            await pair.ApproveChangesetAsync(waiting);
            Assert.Empty(await pair.FinishSyncAsync());
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        await AssertUnpublishedEditKeptAsync(pair, edit, id, Guid.Parse(right));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_untouched_unpublished_entry_with_a_locale_unpublished_before_after_a_reviewed_unpublish_is_published_again_without_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
        var nbUntil = pair.Source.Clock.GetUtcNow().AddHours(3);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = nbUntil.ToString("O"), ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author,
            i => i.PublishUntil == until && i.VariantPublishUntil?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var id = Guid.Parse(author);

        // The source unpublishes one locale, which takes its end time with it, and the target records that base.
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND publish_until IS NOT NULL", id));

        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => !i.Live && !i.Deleted, pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());
        await pair.DisableReviewAsync();
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND publish_until IS NOT NULL", id));

        (await pair.Source.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && ItemField(i, "bio") == "Old bio", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = '' AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_untouched_deleted_entry_after_a_reviewed_delete_is_restored_and_published_again_without_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var page = await PublishPageAsync(pair.Source, "child", root);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.PublishUntil == until, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Deleted, pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());
        await pair.DisableReviewAsync();
        var id = Guid.Parse(page);
        Assert.Equal("deleted", await Database.ScalarTextAsync(pair.Target, "SELECT lifecycle FROM aronia.entries WHERE id = $1", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND publish_until IS NOT NULL", id));

        (await pair.Source.Authoring.PostJson($"entries/{page}/restore")).Expect(HttpStatusCode.OK);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData("waiting", false)]
    [InlineData("waiting", true)]
    [InlineData("settled", false)]
    [InlineData("settled", true)]
    public async Task An_untouched_unpublished_entry_after_a_reviewed_unpublish_survives_a_renamed_visibility_group(string when, bool push)
    {
        var (pair, page) = await VisibilityGroupPageAsync(push, _sourceBlobs, _targetBlobs, review: true);
        await using var _ = pair;
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        if (when == "waiting")
        {
            await pair.RestartAsync(_ => { });
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.RestartAsync(_ => { });
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        await pair.PublishChangesetAsync(await pair.PendingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());

        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_untouched_unpublished_entry_after_a_reviewed_unpublish_is_published_again_without_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, _, page) = await ReviewedUnpublishedPageAsync(pair);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
    }

    [Theory]
    [MemberData(nameof(ReviewedUnpublishedEdits))]
    public async Task An_edit_made_and_undone_on_an_unpublished_entry_after_a_reviewed_unpublish_is_not_a_conflict(string edit, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, left, right, page) = await ReviewedUnpublishedPageAsync(pair);
        var id = Guid.Parse(page);
        await EditUnpublishedAsync(pair, edit, id, Guid.Parse(right));
        await UndoUnpublishedEditAsync(pair, edit, id, Guid.Parse(left));

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
    }

    private static async Task UndoUnpublishedEditAsync(Pair pair, string edit, Guid id, Guid left)
    {
        switch (edit)
        {
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(left) });
                break;
            case "visibility":
                await pair.Target.ExecuteConfirmedAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["public"] });
                break;
            case "end":
                await pair.Target.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(id), PublishUntil = null });
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_untouched_unpublished_entry_after_a_reviewed_unpublish_survives_a_model_change(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, _, page) = await ReviewedUnpublishedPageAsync(pair);
        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "abstract") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_entry_published_again_here_before_settlement_is_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, _, page, waiting) = await ReviewedUnpublishedWaitingAsync(pair);
        await pair.PublishChangesetAsync(waiting);
        var id = Guid.Parse(page);
        if (push)
        {
            await pair.Target.ExecuteAsync(new UpdateEntry { Entry = id, Set = new JsonObject { ["heading"] = "Published here" } });
            await pair.Target.ExecuteAsync(new PublishEntry { Entry = id });
        }
        else
        {
            var local = await pair.Target.ExecuteAsync(new CreateChangeset { Title = "Publish here" });
            await pair.Target.ExecuteAsync(new UpdateEntry { Entry = id, Changeset = local.Id, Set = new JsonObject { ["heading"] = "Published here" } });
            await pair.Target.ExecuteAsync(new RequestChangesetReview { Changeset = local.Id });
            await pair.PublishChangesetAsync(local.Id);
        }
        Assert.Empty(await pair.SyncAsync());

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Equal([id], await ConflictsAsync(pair));
    }

    [Theory]
    [InlineData("move", false, false)]
    [InlineData("move", true, false)]
    [InlineData("move", false, true)]
    [InlineData("move", true, true)]
    [InlineData("visibility", false, false)]
    [InlineData("visibility", true, false)]
    [InlineData("visibility", false, true)]
    [InlineData("visibility", true, true)]
    [InlineData("end", false, false)]
    [InlineData("end", true, false)]
    [InlineData("end", false, true)]
    [InlineData("end", true, true)]
    public async Task A_reviewers_move_or_visibility_in_a_reviewed_unpublish_is_a_conflict_and_an_end_time_is_not(string edit, bool push, bool bySync)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, right, page, waiting) = await ReviewedUnpublishedWaitingAsync(pair, endTime: edit == "end");
        var id = Guid.Parse(page);
        switch (edit)
        {
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)), Changeset = waiting });
                break;
            case "visibility":
                await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members"], Changeset = waiting });
                break;
            case "end":
                await pair.Target.ExecuteAsync(new SetPublishUntil
                {
                    Entry = new EntryRef(id),
                    PublishUntil = pair.Target.Clock.GetUtcNow().AddHours(3),
                    Changeset = waiting,
                });
                break;
        }
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        var conflicts = await ConflictsAsync(pair);
        switch (edit)
        {
            case "move":
                Assert.Equal([id], conflicts);
                Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
                break;
            case "visibility":
                Assert.Equal([id], conflicts);
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
                break;
            case "end":
                Assert.Empty(conflicts);
                Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                    "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND publish_until IS NOT NULL", id));
                Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
                    "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
                break;
        }
    }

    [Fact]
    public async Task A_push_step_by_a_limited_actor_records_pending_bases_for_sites_it_cannot_read()
    {
        var extra = new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:limPublisher:0"] = "content.write",
            ["Aronia:Access:Roles:limPublisher:1"] = "content.publish",
            ["Aronia:Access:Grants:lim:User"] = "limited@example.com",
            ["Aronia:Access:Grants:lim:Roles:0"] = "limPublisher",
            ["Aronia:Access:Grants:lim-reader:User"] = "limited@example.com",
            ["Aronia:Access:Grants:lim-reader:Roles:0"] = "viewer",
            ["Aronia:Access:Grants:lim-reader:Site"] = "main",
        };
        await using var pair = await Pair.StartAsync(true, _sourceBlobs, _targetBlobs, targetExtra: extra);
        var mainPage = await PublishPageAsync(pair.Source, "home");
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari"));
        var docsRoot = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var docsLeft = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("left", "Left", author, parent: docsRoot));
        var docsRight = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("right", "Right", author, parent: docsRoot));
        var docsPage = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("child", "Child", author, parent: docsLeft));
        await WaitForChangeAsync(pair.Source, mainPage, i => ItemField(i, "summary") == "Summary", pair.Target);
        await WaitForChangeAsync(pair.Source, docsPage, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{docsPage}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, docsPage, i => !i.Live && !i.Deleted, pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());

        await EditAsync(pair.Source, mainPage, "summary", "Main edit");
        await WaitForChangeAsync(pair.Source, mainPage, i => ItemField(i, "summary") == "Main edit", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var docsId = Guid.Parse(docsPage);
        await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(docsId), Parent = new EntryRef(Guid.Parse(docsRight)), Changeset = waiting });
        await pair.Target.ExecuteAsync(new DeleteEntry { Entry = new EntryRef(docsId), Changeset = waiting });

        var since = await CursorAsync(pair.Target);
        var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
        var access = pair.Target.Services.GetRequiredService<AccessOptions>();
        var actor = Actor.ForUser("limited@example.com", access, ["*"]);
        Assert.Equal(["main"], actor.ReadableSites);
        var result = await pair.Target.Executor.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next } },
            new ExecutionOptions(actor), Ct);
        Assert.Equal("awaitingApproval", result.Step);
    }

    [Fact]
    public async Task A_changeset_with_an_entry_in_a_site_its_publisher_cannot_read_records_its_base()
    {
        var extra = new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:limPublisher:0"] = "content.write",
            ["Aronia:Access:Roles:limPublisher:1"] = "content.publish",
            ["Aronia:Access:Grants:lim:User"] = "limited@example.com",
            ["Aronia:Access:Grants:lim:Roles:0"] = "limPublisher",
            ["Aronia:Access:Grants:lim-reader:User"] = "limited@example.com",
            ["Aronia:Access:Grants:lim-reader:Roles:0"] = "viewer",
            ["Aronia:Access:Grants:lim-reader:Site"] = "main",
        };
        await using var pair = await Pair.StartAsync(false, _sourceBlobs, _targetBlobs, review: true, targetExtra: extra);
        var mainPage = await PublishPageAsync(pair.Source, "home");
        var docsPage = await Entries.CreateAndPublishAsync(pair.Source,
            Entries.LandingPage("help", "Heading help", site: "docs", extra: new JsonObject { ["summary"] = "Summary" }));
        await WaitForChangeAsync(pair.Source, mainPage, i => ItemField(i, "summary") == "Summary", pair.Target);
        await WaitForChangeAsync(pair.Source, docsPage, i => ItemField(i, "summary") == "Summary", pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        Assert.Empty(await pair.SyncAsync());

        (await pair.Source.Authoring.PostJson($"entries/{mainPage}/unpublish")).Expect(HttpStatusCode.OK);
        (await pair.Source.Authoring.PostJson($"entries/{docsPage}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, mainPage, i => !i.Live && !i.Deleted, pair.Target);
        await WaitForChangeAsync(pair.Source, docsPage, i => !i.Live && !i.Deleted, pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var access = pair.Target.Services.GetRequiredService<AccessOptions>();
        var publisher = Actor.ForUser("limited@example.com", access, ["*"]);
        Assert.Equal(["main"], publisher.ReadableSites);
        await pair.PublishAsAsync(waiting, publisher);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(2, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.sync_entries WHERE entry_id IN ($1, $2) AND state IS NOT NULL", Guid.Parse(mainPage), Guid.Parse(docsPage)));

        await pair.DisableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{mainPage}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, mainPage, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(mainPage)));

        await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(Guid.Parse(docsPage)), Visibility = ["members"] });
        (await pair.Source.Authoring.PostJson($"entries/{docsPage}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, docsPage, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Equal([Guid.Parse(docsPage)], await ConflictsAsync(pair));
    }

    [Fact]
    public async Task A_limited_sync_actor_settles_both_sites_with_their_state()
    {
        var extra = new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:limPublisher:0"] = "content.write",
            ["Aronia:Access:Roles:limPublisher:1"] = "content.publish",
            ["Aronia:Access:Grants:lim:User"] = "limited@example.com",
            ["Aronia:Access:Grants:lim:Roles:0"] = "limPublisher",
            ["Aronia:Access:Grants:lim-reader:User"] = "limited@example.com",
            ["Aronia:Access:Grants:lim-reader:Roles:0"] = "viewer",
            ["Aronia:Access:Grants:lim-reader:Site"] = "main",
        };
        await using var pair = await Pair.StartAsync(true, _sourceBlobs, _targetBlobs, targetExtra: extra);
        var mainPage = await PublishPageAsync(pair.Source, "home");
        var docsPage = await Entries.CreateAndPublishAsync(pair.Source,
            Entries.LandingPage("help", "Heading help", site: "docs", extra: new JsonObject { ["summary"] = "Summary" }));
        await WaitForChangeAsync(pair.Source, mainPage, i => ItemField(i, "summary") == "Summary", pair.Target);
        await WaitForChangeAsync(pair.Source, docsPage, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableApprovalReviewAsync();
        await EditAsync(pair.Source, mainPage, "summary", "Main edit");
        await WaitForChangeAsync(pair.Source, mainPage, i => ItemField(i, "summary") == "Main edit", pair.Target);
        await EditAsync(pair.Source, docsPage, "summary", "Docs edit");
        await WaitForChangeAsync(pair.Source, docsPage, i => ItemField(i, "summary") == "Docs edit", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.ApproveChangesetAsync(waiting);

        var actor = Actor.ForUser("limited@example.com", pair.Target.Services.GetRequiredService<AccessOptions>(), ["*"]);
        Assert.Equal(["main"], actor.ReadableSites);
        var since = await CursorAsync(pair.Target);
        var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 });
        var result = await pair.Target.Executor.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true },
            new ExecutionOptions(actor), Ct);
        Assert.Equal("published", result.Step);
        Assert.Equal(2, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.sync_entries WHERE entry_id IN ($1, $2) AND state IS NOT NULL", Guid.Parse(mainPage), Guid.Parse(docsPage)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_page_under_a_parent_is_not_a_conflict_when_the_source_edits_it_after_the_next_sync_step_publishes_it(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        await WaitForChangeAsync(pair.Source, root, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        var page = await PublishPageAsync(pair.Source, "child", root);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.PublishWaitingByNextSyncStepAsync(waiting);
        Assert.Equal("Summary", await FieldAsync(pair.Target, page, "summary"));

        await EditAsync(pair.Source, page, "summary", "Source edit");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source edit", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        Assert.Equal("Source edit", await FieldAsync(pair.Target, page, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_model_change_while_a_changeset_waits_does_not_make_the_next_sync_publish_a_conflict(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.DisableReviewAsync();
        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        await pair.ApproveChangesetAsync(waiting);
        Assert.Empty(await pair.FinishSyncAsync());
        Assert.Equal("Source one", await FieldAsync(pair.Target, page, "abstract"));

        await EditAsync(pair.Source, page, "abstract", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "abstract") == "Source two", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        Assert.Equal("Source two", await FieldAsync(pair.Target, page, "abstract"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task An_unpublished_entry_on_an_adopted_target_without_a_base_conflicts_when_moved_here(bool push, bool bySync)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await AdoptWithoutBasesAsync(pair.Target);
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }
        var id = Guid.Parse(page);
        await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_move_visibility_and_unpublish_in_one_changeset_does_not_conflict_when_it_republishes(bool bySync)
    {
        await using var pair = await Pair.StartAsync(true, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await Routes.MoveAsync(pair.Source, page, new JsonObject { ["parent"] = right });
        (await pair.Source.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page,
            i => i.Live && i.Parent == Guid.Parse(right) && i.Visibility is { Count: > 0 }, pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.RejectChangesetAsync(waiting);

        // The source unpublishes the page while the rejected changeset is still open: the second page joins it.
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var republish = await pair.PendingChangesetAsync();
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(republish);
        }
        else
        {
            await pair.PublishChangesetAsync(republish);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        var id = Guid.Parse(page);
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
        Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
    }

    [Theory]
    [InlineData("other", false)]
    [InlineData("other", true)]
    [InlineData("conflict", false)]
    [InlineData("conflict", true)]
    [InlineData("unchanged", false)]
    [InlineData("unchanged", true)]
    public async Task A_move_here_is_a_conflict_after_a_rejected_changeset_takes_another_page(string next, bool bySync)
    {
        await using var pair = await Pair.StartAsync(true, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        var other = await PublishPageAsync(pair.Source, "other", root);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var id = Guid.Parse(page);
        if (next == "unchanged")
        {
            await pair.Target.ExecuteConfirmedAsync(new UnpublishEntry { Entry = new EntryRef(id) });
        }
        await pair.Target.ExecuteConfirmedAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });
        await pair.RejectChangesetAsync(waiting);
        if (next != "other")
        {
            // The next page has the entry in it, as unpublished as before, and doesn't write it.
            (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
            (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        }
        await EditAsync(pair.Source, other, "summary", "Other source");
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Other source", pair.Target);
        Assert.Equal(next == "conflict" ? [id] : [], await pair.SyncAsync());
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_move_visibility_and_unpublish_in_two_pages_does_not_conflict_when_it_republishes_by_pull(bool bySync)
    {
        await using var pair = await Pair.StartAsync(false, _sourceBlobs, _targetBlobs, pageSize: 1);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var other = await PublishPageAsync(pair.Source, "other", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await Routes.MoveAsync(pair.Source, page, new JsonObject { ["parent"] = right });
        (await pair.Source.Authoring.PostJson($"entries/{page}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page,
            i => i.Live && i.Parent == Guid.Parse(right) && i.Visibility is { Count: > 0 }, pair.Target);
        await EditAsync(pair.Source, other, "summary", "Other source");
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Other source", pair.Target);
        var first = (await pair.Target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("pulled", (string?)first["step"]);
        Assert.True((bool?)first["more"]);

        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var waiting = await pair.PendingChangesetAsync();
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        var id = Guid.Parse(page);
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
        Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_move_here_then_the_source_unpublishes_with_theirs_and_republishes_does_not_conflict(bool push, bool bySync)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var id = Guid.Parse(page);
        await pair.Target.ExecuteConfirmedAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync(theirs: true));
        var waiting = await pair.PendingChangesetAsync();
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [MemberData(nameof(UnpublishedEdits))]
    public async Task An_edit_on_an_unpublished_entry_is_a_conflict(string edit, bool pending, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: pending ? 1 : 0);
        var (root, _, right, page) = await UnpublishedPageAsync(pair);
        var id = Guid.Parse(page);
        switch (edit)
        {
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });
                break;
            case "visibility":
                await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members"] });
                break;
            case "end":
                await pair.Target.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(id), PublishUntil = pair.Target.Clock.GetUtcNow().AddHours(1) });
                break;
        }

        if (pending)
        {
            await EditAsync(pair.Source, root, "summary", "Other source");
            await WaitForChangeAsync(pair.Source, root, i => ItemField(i, "summary") == "Other source", pair.Target);
        }
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Equal([id], pending && push ? await PushPendingPagesAsync(pair) : await ConflictsAsync(pair));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
        switch (edit)
        {
            case "move":
                Assert.Equal(right, await Database.ScalarTextAsync(pair.Target,
                    "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
                break;
            case "visibility":
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
                break;
            case "end":
                Assert.NotNull(await Database.ScalarTextAsync(pair.Target,
                    "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = ''", id));
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_untouched_unpublished_entry_is_published_again_without_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, _, page) = await UnpublishedPageAsync(pair);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_move_of_an_unpublished_entry_between_review_and_settlement_conflicts_while_a_changeset_is_pending(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: 1);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
        await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(Guid.Parse(page)), Parent = new EntryRef(Guid.Parse(right)) });
        Assert.Empty(await pair.SyncAsync());

        await EditAsync(pair.Source, root, "summary", "Other source");
        await WaitForChangeAsync(pair.Source, root, i => ItemField(i, "summary") == "Other source", pair.Target);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Equal([Guid.Parse(page)], push ? await PushPendingPagesAsync(pair) : await ConflictsAsync(pair));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", Guid.Parse(page)));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_entry_unpublished_on_both_sides_then_moved_here_then_published_by_the_source_is_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (_, _, right, page) = await UnpublishedPageAsync(pair);
        var id = Guid.Parse(page);
        await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unpublished_entry_survives_an_abandoned_reviewed_sync_changeset_that_added_a_locale(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Old bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{author}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } }))
            .Expect(HttpStatusCode.Created);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == true, pair.Target);
        await pair.Target.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = await pair.WaitingChangesetAsync() });
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND published_version_id IS NULL", Guid.Parse(author)));
        await EditAsync(pair.Source, author, "bio", "Final bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "bio") == "Final bio", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        await pair.PublishChangesetAsync(await pair.PendingChangesetAsync());
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(author)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unpublished_entry_survives_an_abandoned_local_changeset_that_added_a_locale(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Old bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var local = await pair.Target.ExecuteAsync(new CreateChangeset { Title = "Norwegian" });
        await pair.Target.ExecuteAsync(new AddLocale { Entry = new EntryRef(Guid.Parse(author)), Locale = "nb", Changeset = local.Id });
        await pair.Target.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = local.Id });
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND published_version_id IS NULL", Guid.Parse(author)));
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && ItemField(i, "bio") == "Old bio", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(author)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_type_getting_its_first_localized_field_does_not_make_an_unpublished_entry_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var page = await PublishPageAsync(pair.Source, "home");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(m =>
        {
            var fields = SchemaPlanTests.Type(m, "landingPage")["fields"]!.AsArray();
            var field = fields.Single(f => (string?)f!["key"] == "summary")!.DeepClone().AsObject();
            field["key"] = "localSummary";
            field["localized"] = true;
            fields.Add(field);
        });
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
    }

    private static async Task<(Pair Pair, string Page)> VisibilityGroupPageAsync(bool push, string sourceBlobs, string targetBlobs, bool review = false)
    {
        EditedModel.Use(m =>
        {
            var group = (JsonObject)m["visibilityGroups"]!.AsArray().Single(g => (string?)g!["key"] == "members")!;
            group["key"] = "subscribers";
            group.Remove("renamedFrom");
        });
        var pair = await Pair.StartAsync(push, sourceBlobs, targetBlobs, review: review);
        var body = Entries.LandingPage("home", "Heading home", site: "main", extra: new JsonObject { ["summary"] = "Summary" });
        body["visibility"] = new JsonArray("subscribers", "staff");
        var page = await Entries.CreateAndPublishAsync(pair.Source, body);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        if (review)
        {
            await pair.PublishChangesetAsync(await pair.PendingChangesetAsync());
            Assert.Empty(await pair.SyncAsync());
        }
        return (pair, page);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renamed_visibility_group_does_not_make_an_unpublished_entry_conflict(bool push)
    {
        var (pair, page) = await VisibilityGroupPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(_ => { });
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", Guid.Parse(page)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_renamed_visibility_group_in_a_combined_rule_does_not_make_a_live_entry_conflict(bool push)
    {
        var (pair, page) = await VisibilityGroupPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await pair.RestartAsync(_ => { });
        await EditAsync(pair.Source, page, "summary", "New summary");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "New summary", pair.Target);

        Assert.Empty(await ConflictsAsync(pair));
        Assert.Equal("New summary", await StoredSummaryAsync(pair.Target, page));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_move_of_an_unpublished_entry_is_kept_when_the_source_changes_it_and_then_publishes(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var middle = await PublishPageAsync(pair.Source, "middle", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var id = Guid.Parse(page);
        await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)) });
        (await Routes.MoveAsync(pair.Source, page, new JsonObject { ["parent"] = middle })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live && !i.Deleted, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));

        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_type_getting_its_first_localized_field_still_makes_its_entries_conflict_and_overwrites_nothing(bool push)
    {
        EditedModel.Use(m => EditedModel.Field(m, "author", "bio")["localized"] = false);
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Old bio"));
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await pair.RestartAsync(_ => { });
        await EditAsync(pair.Source, author, "bio", "New bio", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "bio") == "New bio", pair.Target);

        Assert.Equal([Guid.Parse(author)], await pair.SyncAsync());
        Assert.Equal("Old bio", await FieldAsync(pair.Target, author, "bio", site: "docs"));
    }

    private static async Task<DateTimeOffset?> StoredUntilAsync(AroniaTestHost host, Guid entry, string locale)
    {
        var value = await Database.ScalarTextAsync(host, "SELECT publish_until::text FROM aronia.parts WHERE entry_id = $1 AND locale = $2", entry, locale);
        return value is null ? null : DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_new_page_under_a_parent_is_not_a_conflict_after_a_reviewed_publish(bool push, bool bySync)
    {
        var (pair, root) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await pair.EnableReviewAsync();
        var child = await PublishPageAsync(pair.Source, "child", root);
        await WaitForChangeAsync(pair.Source, child, i => ItemField(i, "summary") == "Summary", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
            await pair.DisableReviewAsync();
        }
        Assert.Equal("Summary", await FieldAsync(pair.Target, child, "summary"));

        await EditAsync(pair.Source, child, "summary", "Source edit");
        await WaitForChangeAsync(pair.Source, child, i => ItemField(i, "summary") == "Source edit", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        Assert.Equal("Source edit", await FieldAsync(pair.Target, child, "summary"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_reviewers_edit_of_another_entry_in_a_sync_changeset_is_not_adopted_as_its_base(bool push, bool bySync)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var second = await PublishPageAsync(pair.Source, "second", page);
        await WaitForChangeAsync(pair.Source, second, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();

        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var secondId = Guid.Parse(second);
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = secondId,
            Changeset = waiting,
            Set = new JsonObject { ["summary"] = "Reviewed second" },
        });
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
        }
        Assert.Equal("Reviewed second", await FieldAsync(pair.Target, second, "summary"));

        await EditAsync(pair.Source, second, "summary", "Source second");
        await WaitForChangeAsync(pair.Source, second, i => ItemField(i, "summary") == "Source second", pair.Target);
        Assert.Equal([secondId], await ConflictsAsync(pair));
        Assert.Equal("Reviewed second", await FieldAsync(pair.Target, second, "summary"));
        Assert.Equal("Source one", await FieldAsync(pair.Target, page, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_further_edit_of_a_sync_written_entry_is_a_conflict_when_the_next_sync_step_publishes(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var id = Guid.Parse(page);
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = id,
            Changeset = waiting,
            Set = new JsonObject { ["summary"] = "Reviewed summary" },
        });
        await pair.PublishWaitingByNextSyncStepAsync(waiting);
        Assert.Equal("Reviewed summary", await FieldAsync(pair.Target, page, "summary"));

        await EditAsync(pair.Source, page, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Reviewed summary", await FieldAsync(pair.Target, page, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_edit_of_an_entry_with_no_base_is_a_conflict_not_a_base(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var second = await PublishPageAsync(pair.Source, "second", page);
        await WaitForChangeAsync(pair.Source, second, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var secondId = Guid.Parse(second);
        await Database.ExecuteAsync(pair.Target, "DELETE FROM aronia.sync_entries WHERE entry_id = $1", secondId);
        await pair.EnableReviewAsync();

        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = secondId,
            Changeset = waiting,
            Set = new JsonObject { ["summary"] = "Reviewed second" },
        });
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("Reviewed second", await FieldAsync(pair.Target, second, "summary"));

        await EditAsync(pair.Source, second, "summary", "Source second");
        await WaitForChangeAsync(pair.Source, second, i => ItemField(i, "summary") == "Source second", pair.Target);
        Assert.Equal([secondId], await ConflictsAsync(pair));
        Assert.Equal("Reviewed second", await FieldAsync(pair.Target, second, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unpublishing_a_pages_last_language_keeps_its_place_in_the_target(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var root = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var left = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("left", "Left", author, parent: root));
        var child = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("child", "Child", author, parent: left));
        await WaitForChangeAsync(pair.Source, child, i => i.Live && i.Parent == Guid.Parse(left), pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var childId = Guid.Parse(child);
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", childId));

        (await pair.Source.Authoring.PostJson($"entries/{child}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, child, i => i.Variants?.ContainsKey("en") != true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", childId));
    }

    private static async Task UnpublishLanguageAsync(Pair pair, string entry, string locale = "en")
    {
        (await pair.Source.Authoring.PostJson($"entries/{entry}/unpublish", new JsonObject { ["locales"] = new JsonArray(locale) })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, entry, i => i.Live && i.Variants?.ContainsKey(locale) != true, pair.Target);
    }

    private static async Task<(Pair Pair, string Author, string Home, string Guide)> NewPageWithoutLanguageAsync(bool push, string sourceBlobs, string targetBlobs, bool review = false)
    {
        var pair = await Pair.StartAsync(push, sourceBlobs, targetBlobs, review: review);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var home = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var guide = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("guide", "Guide", author, parent: home));
        await UnpublishLanguageAsync(pair, guide);
        return (pair, author, home, guide);
    }

    private static async Task AssertInvariantOnlyAsync(Pair pair, string entry)
    {
        var id = Guid.Parse(entry);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = '' AND published_version_id IS NOT NULL", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale <> ''", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND locale <> ''", id));
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.draft_places WHERE entry_id = $1", id));
        Assert.Null(await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.placements WHERE entry_id = $1", id));
    }

    private static async Task<string> HashAsync(AroniaTestHost host, string entry) =>
        SyncItems.Hash((await host.ExecuteAsync(new GetSyncChanges { Entries = entry })).Items.Single());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_page_with_no_published_language_is_synced_without_a_conflict(bool push)
    {
        var (pair, _, _, guide) = await NewPageWithoutLanguageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;

        Assert.Empty(await pair.SyncAsync());
        Assert.Empty(await pair.SyncAsync());
        await AssertInvariantOnlyAsync(pair, guide);
        Assert.Equal(await HashAsync(pair.Source, guide), await HashAsync(pair.Target, guide));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_page_with_no_published_language_is_placed_when_a_language_is_published_later(bool push)
    {
        var (pair, _, home, guide) = await NewPageWithoutLanguageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        Assert.Empty(await pair.SyncAsync());
        await AssertInvariantOnlyAsync(pair, guide);

        (await pair.Source.Authoring.PostJson($"entries/{guide}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, guide, i => i.Variants?.ContainsKey("en") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        Assert.Equal(home, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", Guid.Parse(guide)));
        Assert.Equal("Guide", await FieldAsync(pair.Target, guide, "heading", site: "docs", locale: "en"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unpublishing_the_last_language_of_an_existing_page_keeps_its_drafted_place(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var home = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var guide = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("guide", "Guide", author, parent: home));
        await WaitForChangeAsync(pair.Source, guide, i => i.Live && i.Variants?.ContainsKey("en") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var id = Guid.Parse(guide);
        Assert.Equal(home, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));

        await UnpublishLanguageAsync(pair, guide);
        Assert.Empty(await pair.SyncAsync());

        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = '' AND published_version_id IS NOT NULL", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'en' AND published_version_id IS NOT NULL", id));
        Assert.Equal(author, await Database.ScalarTextAsync(pair.Target,
            "SELECT v.data -> 'author' ->> 'id' FROM aronia.versions v JOIN aronia.parts p ON p.published_version_id = v.id WHERE p.entry_id = $1 AND p.locale = ''", id));
        Assert.Equal(home, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_entry_without_a_required_localized_field_is_synced_without_a_variant(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("en") == true, pair.Target);
        await UnpublishLanguageAsync(pair, author);
        Assert.Empty(await pair.SyncAsync());

        var id = Guid.Parse(author);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = '' AND published_version_id IS NOT NULL", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale <> ''", id));
        Assert.Equal(await HashAsync(pair.Source, author), await HashAsync(pair.Target, author));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_page_whose_type_needs_a_parent_is_synced_without_one_and_placed_when_a_language_is_published(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        await pair.RestartAsync(m => SchemaPlanTests.Type(m, "article")["parentTypes"] = new JsonArray("landingPage"));
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var parent = await Entries.CreateAndPublishAsync(pair.Source, Entries.LandingPage("help", "Help", site: "docs"));
        var guide = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("guide", "Guide", author, parent: parent));
        await WaitForChangeAsync(pair.Source, guide, i => i.Live && i.Variants?.ContainsKey("en") == true, pair.Target);
        await UnpublishLanguageAsync(pair, guide);

        Assert.Empty(await pair.SyncAsync());
        await AssertInvariantOnlyAsync(pair, guide);

        (await pair.Source.Authoring.PostJson($"entries/{guide}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, guide, i => i.Variants?.ContainsKey("en") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        Assert.Equal(parent, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", Guid.Parse(guide)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_page_with_no_published_language_carries_its_referrer(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var home = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var guide = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("guide", "Guide", author, parent: home));
        var referrer = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("referrer", "Referrer", author, parent: home,
            extra: new JsonObject { ["related"] = guide }));
        await UnpublishLanguageAsync(pair, guide);

        Assert.Empty(await pair.SyncAsync());
        await AssertInvariantOnlyAsync(pair, guide);
        Assert.Equal("Referrer", await FieldAsync(pair.Target, referrer, "heading", site: "docs", locale: "en"));
        Assert.Equal(guide, await Database.ScalarTextAsync(pair.Target,
            "SELECT v.data -> 'related' ->> 'id' FROM aronia.versions v JOIN aronia.parts p ON p.published_version_id = v.id WHERE p.entry_id = $1 AND p.locale = ''", Guid.Parse(referrer)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_page_with_no_published_language_published_by_a_person_before_a_language_keeps_working(bool push)
    {
        var (pair, _, home, guide) = await NewPageWithoutLanguageAsync(push, _sourceBlobs, _targetBlobs, review: true);
        await using var _ = pair;
        var waiting = await pair.WaitingChangesetAsync();
        await pair.PublishChangesetAsync(waiting);
        await AssertInvariantOnlyAsync(pair, guide);
        Assert.Empty(await pair.SyncAsync());

        await pair.DisableReviewAsync();
        (await pair.Source.Authoring.PostJson($"entries/{guide}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, guide, i => i.Variants?.ContainsKey("en") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        Assert.Equal(home, await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", Guid.Parse(guide)));
        Assert.Equal("Guide", await FieldAsync(pair.Target, guide, "heading", site: "docs", locale: "en"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_created_with_a_language_then_unpublished_in_the_open_changeset_publishes_without_one(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var home = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        await WaitForChangeAsync(pair.Source, home, i => i.Live && i.Variants?.ContainsKey("en") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var guide = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("guide", "Guide", author, parent: home));
        await WaitForChangeAsync(pair.Source, guide, i => i.Live && i.Variants?.ContainsKey("en") == true, pair.Target);
        if (!push)
        {
            await KeepPullOpenAsync(pair, 0);
        }
        var waiting = await ApplyFirstPageAsync(pair, push);
        var id = Guid.Parse(guide);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'en'", id, waiting));

        await UnpublishLanguageAsync(pair, guide);
        await ApplyOpenAsync(pair, push, 1);
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'en'", id, waiting));

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = '' AND published_version_id IS NOT NULL", id));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale <> '' AND published_version_id IS NOT NULL", id));
        Assert.Equal(await HashAsync(pair.Source, guide), await HashAsync(pair.Target, guide));
    }

    [Theory]
    [InlineData(false, "direct")]
    [InlineData(true, "direct")]
    [InlineData(false, "person")]
    [InlineData(true, "person")]
    [InlineData(false, "syncStep")]
    [InlineData(true, "syncStep")]
    public async Task An_end_time_on_an_unpublished_language_is_carried(bool push, string via)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        var id = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        if (via != "direct")
        {
            await pair.EnableReviewAsync();
        }
        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = until.ToString("O"), ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.VariantPublishUntil?.ContainsKey("nb") == true, pair.Target);
        if (via == "direct")
        {
            Assert.Empty(await pair.SyncAsync());
        }
        else if (via == "person")
        {
            await pair.PublishChangesetAsync(await pair.WaitingChangesetAsync());
            Assert.Empty(await pair.SyncAsync());
        }
        else
        {
            await pair.PublishWaitingByNextSyncStepAsync(await pair.WaitingChangesetAsync());
        }
        Assert.Equal(until, await StoredUntilAsync(pair.Target, id, "nb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_time_on_an_unpublished_language_is_changed_and_cleared(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        var id = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = until.ToString("O"), ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.VariantPublishUntil?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(until, await StoredUntilAsync(pair.Target, id, "nb"));

        var later = until.AddHours(1);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = later.ToString("O"), ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.VariantPublishUntil?.TryGetValue("nb", out var time) == true && time == later, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(later, await StoredUntilAsync(pair.Target, id, "nb"));

        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = null, ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.VariantPublishUntil?.ContainsKey("nb") != true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Null(await StoredUntilAsync(pair.Target, id, "nb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_time_set_on_an_unpublished_language_here_is_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        var id = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var sourceUntil = pair.Source.Clock.GetUtcNow().AddHours(2);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = sourceUntil.ToString("O"), ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.VariantPublishUntil?.ContainsKey("nb") == true, pair.Target);
        var targetUntil = pair.Target.Clock.GetUtcNow().AddHours(5);
        await pair.Target.ExecuteAsync(new SetPublishUntil
        {
            Entry = new EntryRef(id),
            PublishUntil = targetUntil,
            Locales = ["nb"],
        });
        Assert.Equal([id], await pair.SyncAsync());
        Assert.Equal(targetUntil, await StoredUntilAsync(pair.Target, id, "nb"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_model_change_while_a_changeset_waits_for_a_person_to_publish_does_not_make_a_conflict(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.DisableReviewAsync();
        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());

        await EditAsync(pair.Source, page, "abstract", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "abstract") == "Source two", pair.Target);
        Assert.Empty(await ConflictsAsync(pair));
        Assert.Equal("Source two", await FieldAsync(pair.Target, page, "abstract"));
    }

    [Theory]
    [InlineData("move", false)]
    [InlineData("visibility", false)]
    [InlineData("delete", false)]
    [InlineData("move", true)]
    [InlineData("visibility", true)]
    [InlineData("delete", true)]
    public async Task A_reviewers_move_visibility_or_delete_of_another_entry_in_a_sync_changeset_is_a_conflict(string edit, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        var other = await PublishPageAsync(pair.Source, "other", left);
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var otherId = Guid.Parse(other);
        switch (edit)
        {
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(otherId), Parent = new EntryRef(Guid.Parse(right)), Changeset = waiting });
                break;
            case "visibility":
                await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(otherId), Visibility = ["members"], Changeset = waiting });
                break;
            case "delete":
                await pair.Target.ExecuteAsync(new DeleteEntry { Entry = new EntryRef(otherId), Changeset = waiting });
                break;
        }
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());

        await EditAsync(pair.Source, other, "summary", "Source other");
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Source other", pair.Target);
        Assert.Equal([otherId], await ConflictsAsync(pair));
        switch (edit)
        {
            case "move":
                Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", otherId));
                break;
            case "visibility":
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", otherId));
                break;
            case "delete":
                Assert.Equal("deleted", await Database.ScalarTextAsync(pair.Target, "SELECT lifecycle FROM aronia.entries WHERE id = $1", otherId));
                break;
        }
    }

    [Theory]
    [InlineData("move", false, false)]
    [InlineData("move", true, false)]
    [InlineData("move", false, true)]
    [InlineData("move", true, true)]
    [InlineData("visibility", false, false)]
    [InlineData("visibility", true, false)]
    [InlineData("visibility", false, true)]
    [InlineData("visibility", true, true)]
    public async Task A_reviewers_move_or_visibility_of_a_sync_written_entry_is_a_conflict(string edit, bool push, bool bySync)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "home");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var page = await PublishPageAsync(pair.Source, "child", left);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var id = Guid.Parse(page);
        if (edit == "move")
        {
            await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right)), Changeset = waiting });
        }
        else
        {
            await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members"], Changeset = waiting });
        }
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
        }

        await EditAsync(pair.Source, page, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        if (edit == "move")
        {
            Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
        }
        else
        {
            Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_edit_of_another_entry_in_a_second_site_is_not_adopted_as_its_base(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var main = await PublishPageAsync(pair.Source, "home");
        var docs = await Entries.CreateAndPublishAsync(pair.Source, Entries.LandingPage("help", "Heading help", site: "docs",
            extra: new JsonObject { ["summary"] = "Summary" }));
        await WaitForChangeAsync(pair.Source, docs, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, main, "summary", "Source main");
        await WaitForChangeAsync(pair.Source, main, i => ItemField(i, "summary") == "Source main", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var docsId = Guid.Parse(docs);
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = docsId,
            Changeset = waiting,
            Set = new JsonObject { ["summary"] = "Reviewed docs" },
        });
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("Reviewed docs", await FieldAsync(pair.Target, docs, "summary", site: "docs"));

        await EditAsync(pair.Source, docs, "summary", "Source docs");
        await WaitForChangeAsync(pair.Source, docs, i => ItemField(i, "summary") == "Source docs", pair.Target);
        Assert.Equal([docsId], await ConflictsAsync(pair));
        Assert.Equal("Reviewed docs", await FieldAsync(pair.Target, docs, "summary", site: "docs"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_edit_of_another_entry_is_overwritten_only_with_theirs(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var page = await PublishPageAsync(pair.Source, "home");
        var other = await PublishPageAsync(pair.Source, "other", page);
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source page");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source page", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var otherId = Guid.Parse(other);
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = otherId,
            Changeset = waiting,
            Set = new JsonObject { ["summary"] = "Reviewed other" },
        });
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());
        await pair.DisableReviewAsync();
        await EditAsync(pair.Source, other, "summary", "Source other");
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Source other", pair.Target);
        Assert.Equal([otherId], await pair.SyncAsync());

        if (push)
        {
            var since = await CursorAsync(pair.Target);
            var item = await pair.Source.ExecuteAsync(new GetSyncChanges { Entries = other });
            var feed = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 1 });
            var changes = feed with { Items = item.Items, Next = feed.Next, More = false };
            var applied = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes, Theirs = true });
            Assert.Empty(applied.Conflicts);
            var finished = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
            Assert.Equal("published", finished.Step);
        }
        else
        {
            Assert.Empty(await pair.SyncAsync(theirs: true));
        }
        Assert.Equal("Source other", await FieldAsync(pair.Target, other, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_edit_of_another_entry_in_a_changeset_published_without_review_is_a_conflict(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var other = await PublishPageAsync(pair.Source, "other", page);
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await EditAsync(pair.Source, page, "summary", "Source page");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source page", pair.Target);
        var otherId = Guid.Parse(other);
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var applied = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
            Assert.Equal("pushed", applied.Step);
            await pair.Target.ExecuteAsync(new UpdateEntry
            {
                Entry = otherId,
                Changeset = applied.Changeset!.Value,
                Set = new JsonObject { ["summary"] = "Reviewed other" },
            });
            var finished = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
            Assert.Equal("published", finished.Step);
        }
        else
        {
            var applied = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("pulled", applied.Step);
            await pair.Target.ExecuteAsync(new UpdateEntry
            {
                Entry = otherId,
                Changeset = applied.Changeset!.Value,
                Set = new JsonObject { ["summary"] = "Reviewed other" },
            });
            var finished = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("published", finished.Step);
        }
        Assert.Equal("Reviewed other", await FieldAsync(pair.Target, other, "summary"));

        await EditAsync(pair.Source, other, "summary", "Source other");
        await WaitForChangeAsync(pair.Source, other, i => ItemField(i, "summary") == "Source other", pair.Target);
        Assert.Equal([otherId], await ConflictsAsync(pair));
        Assert.Equal("Reviewed other", await FieldAsync(pair.Target, other, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reviewers_edit_of_a_sync_written_entry_after_a_model_change_is_a_conflict(bool push)
    {
        var (pair, page) = await SeededPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, page, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Source one", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        await pair.DisableReviewAsync();
        await pair.RestartAsync(m => EditedModel.RenameField(m, "landingPage", "summary", "abstract"));
        var id = Guid.Parse(page);
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = id,
            Changeset = waiting,
            Set = new JsonObject { ["abstract"] = "Reviewed summary" },
        });
        await pair.PublishChangesetAsync(waiting);
        Assert.Empty(await pair.SyncAsync());

        await EditAsync(pair.Source, page, "abstract", "Source two");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "abstract") == "Source two", pair.Target);
        Assert.Equal([id], await ConflictsAsync(pair));
        Assert.Equal("Reviewed summary", await FieldAsync(pair.Target, page, "abstract"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unpublishing_a_page_with_several_languages_keeps_its_place_and_a_live_move_still_moves(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var root = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var left = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("left", "Left", author, parent: root));
        var right = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("right", "Right", author, parent: root));
        var page = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("child", "Child", author, parent: left));
        async Task PublishNbAsync(string entry, string heading, string slug)
        {
            (await pair.Source.Authoring.PostJson($"entries/{entry}/locales",
                new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["heading"] = heading, ["slug"] = slug } })).Expect(HttpStatusCode.Created);
            (await pair.Source.Authoring.PostJson($"entries/{entry}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        }
        await PublishNbAsync(root, "Hjem", "hjem");
        await PublishNbAsync(left, "Venstre", "venstre");
        await PublishNbAsync(page, "Barn", "barn");
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Variants?.ContainsKey("nb") == true && i.Parent == Guid.Parse(left), pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var id = Guid.Parse(page);
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));

        // One language left: still live, still under left.
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Variants?.ContainsKey("nb") == false, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));

        // No language left: keeps its drafted place under left.
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Variants?.ContainsKey("en") == false, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));

        // Published again under left, then moved under right while live: a real move still moves.
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Variants?.ContainsKey("en") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
        (await Routes.MoveAsync(pair.Source, page, new JsonObject { ["parent"] = right })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Parent == Guid.Parse(right), pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
    }

    private static async Task<(Pair Pair, string Home, string Left, Guid Changeset)> FirstReviewPageAsync(bool push, string sourceBlobs, string targetBlobs)
    {
        var pair = await Pair.StartAsync(push, sourceBlobs, targetBlobs, pageSize: 1);
        var root = await PublishPageAsync(pair.Source, "root");
        var left = await PublishPageAsync(pair.Source, "left", root);
        await PublishPageAsync(pair.Source, "right", root);
        var home = await PublishPageAsync(pair.Source, "home", root);
        var extra = await PublishPageAsync(pair.Source, "extra", root);
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await EditAsync(pair.Source, home, "summary", "Source one");
        await EditAsync(pair.Source, extra, "summary", "Extra one");
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Source one", pair.Target);
        await WaitForChangeAsync(pair.Source, extra, i => ItemField(i, "summary") == "Extra one", pair.Target);
        Guid changeset;
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var applied = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
            Assert.Equal("pushed", applied.Step);
            changeset = applied.Changeset!.Value;
        }
        else
        {
            var applied = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("pulled", applied.Step);
            changeset = applied.Changeset!.Value;
        }
        return (pair, home, left, changeset);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_time_on_an_unpublished_language_the_target_lacks_is_left_out_then_carried_when_published(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var id = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/locales",
            new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } })).Expect(HttpStatusCode.Created);
        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until",
            new JsonObject { ["publishUntil"] = until.ToString("O"), ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.VariantPublishUntil?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", id));
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", id));

        (await pair.Source.Authoring.PostJson($"entries/{author}/publish",
            new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == true && i.VariantPublishUntil?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND published_version_id IS NOT NULL", id));
        Assert.Equal(until, await StoredUntilAsync(pair.Target, id, "nb"));
    }

    [Theory]
    [InlineData("text", false)]
    [InlineData("move", false)]
    [InlineData("visibility", false)]
    [InlineData("end", false)]
    [InlineData("text", true)]
    [InlineData("move", true)]
    [InlineData("visibility", true)]
    [InlineData("end", true)]
    public async Task A_reviewers_edit_of_an_entry_sync_writes_again_in_the_same_changeset_is_a_conflict(string edit, bool push)
    {
        var (pair, home, left, changeset) = await FirstReviewPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var homeId = Guid.Parse(home);
        var until = pair.Target.Clock.GetUtcNow().AddHours(3);
        switch (edit)
        {
            case "text":
                await pair.Target.ExecuteAsync(new UpdateEntry
                {
                    Entry = homeId,
                    Changeset = changeset,
                    Set = new JsonObject { ["summary"] = "Reviewed home" },
                });
                break;
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(homeId), Parent = new EntryRef(Guid.Parse(left)), Changeset = changeset });
                break;
            case "visibility":
                await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(homeId), Visibility = ["members"], Changeset = changeset });
                break;
            case "end":
                await pair.Target.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(homeId), PublishUntil = until, Changeset = changeset });
                break;
        }

        await EditAsync(pair.Source, home, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Source two", pair.Target);
        var conflicts = new List<Guid>();
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var result = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
            conflicts.AddRange(result.Conflicts.Select(c => c.Entry));
        }
        else
        {
            for (var i = 0; i < 2; i++)
            {
                var step = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
                conflicts.AddRange(step.Conflicts.Select(c => c.Entry));
            }
        }
        Assert.Contains(homeId, conflicts);

        await pair.Target.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        switch (edit)
        {
            case "text":
                Assert.Equal("Reviewed home", await FieldAsync(pair.Target, home, "summary"));
                break;
            case "move":
                Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", homeId));
                break;
            case "visibility":
                Assert.Equal("members", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", homeId));
                break;
            case "end":
                Assert.Equal(until, await StoredUntilAsync(pair.Target, homeId, ""));
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_writing_the_same_entry_again_without_a_reviewers_edit_does_not_conflict(bool push)
    {
        var (pair, home, _, changeset) = await FirstReviewPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        await EditAsync(pair.Source, home, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Source two", pair.Target);
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var result = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
            Assert.Empty(result.Conflicts);
        }
        else
        {
            for (var i = 0; i < 2; i++)
            {
                var step = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
                Assert.Empty(step.Conflicts);
            }
        }
        await pair.Target.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        Assert.Equal("Source two", await FieldAsync(pair.Target, home, "summary"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_page_moved_and_unpublished_in_one_sync_is_placed_at_the_source_when_published_again(bool push, bool movedHere)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Bio"));
        var root = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        var left = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("left", "Left", author, parent: root));
        var right = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("right", "Right", author, parent: root));
        var other = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("other", "Other", author, parent: root));
        var page = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("child", "Child", author, parent: left));
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Parent == Guid.Parse(left), pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var id = Guid.Parse(page);
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));

        (await Routes.MoveAsync(pair.Source, page, new JsonObject { ["parent"] = right })).Expect(HttpStatusCode.OK);
        (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => !i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));

        if (movedHere)
        {
            await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(other)) });
            Assert.Equal(other, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
        }
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && i.Parent == Guid.Parse(right), pair.Target);
        var conflicts = await pair.SyncAsync();
        if (movedHere)
        {
            Assert.Equal([id], conflicts);
            Assert.Equal(other, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.draft_places WHERE entry_id = $1", id));
            Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
        }
        else
        {
            Assert.Empty(conflicts);
            Assert.Equal(right, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_page_does_not_rewrite_earlier_pending_bases(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var root = await PublishPageAsync(pair.Source, "root");
        var home = await PublishPageAsync(pair.Source, "home", root);
        var extra = await PublishPageAsync(pair.Source, "extra", root);
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        await EditAsync(pair.Source, home, "summary", "Source one");
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Source one", pair.Target);
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
        }
        else
        {
            await EditAsync(pair.Source, extra, "summary", "Extra one");
            await WaitForChangeAsync(pair.Source, extra, i => ItemField(i, "summary") == "Extra one", pair.Target);
            var first = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("pulled", first.Step);
        }
        var source = await Database.ScalarTextAsync(pair.Target, "SELECT source FROM aronia.sync_pending_bases LIMIT 1");
        var changeset = Guid.Parse((await Database.ScalarTextAsync(pair.Target, "SELECT changeset_id::text FROM aronia.sync_pending_bases LIMIT 1"))!);
        var sentinel = Guid.NewGuid();
        await Database.ExecuteAsync(pair.Target,
            "INSERT INTO aronia.sync_pending_bases (source, changeset_id, entry_id, hash, state, content) VALUES ($1, $2, $3, 'sentinel', NULL, NULL)",
            source!, changeset, sentinel);

        if (push)
        {
            await EditAsync(pair.Source, extra, "summary", "Extra one");
            await WaitForChangeAsync(pair.Source, extra, i => ItemField(i, "summary") == "Extra one", pair.Target);
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
        }
        else
        {
            var second = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("pulled", second.Step);
        }
        Assert.Equal(1, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.sync_pending_bases WHERE entry_id = $1", sentinel));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Abandoning_a_sync_changeset_removes_its_pending_bases(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, review: true);
        var author = await Entries.CreateAndPublishAsync(pair.Source,
            new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Kari", ["email"] = "kari@example.com" } });
        await WaitForChangeAsync(pair.Source, author, i => Text(i.Invariant, "name") == "Kari", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        Assert.Contains("kari@example.com", await Database.ScalarTextAsync(pair.Target, "SELECT content FROM aronia.sync_pending_bases LIMIT 1"), StringComparison.Ordinal);
        await pair.Target.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = waiting });
        Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.sync_pending_bases"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Taking_an_entry_out_of_a_sync_changeset_removes_its_pending_base_and_a_later_edit_comes_again(bool push, bool created)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, review: created);
        JsonObject Author(string name) => new() { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = name, ["email"] = "kari@example.com" } };
        var author = await Entries.CreateAndPublishAsync(pair.Source, Author("Kari"));
        var other = await Entries.CreateAndPublishAsync(pair.Source, Author("Ola"));
        async Task RenameAsync(string id, string name)
        {
            (await pair.Source.Authoring.PatchJson($"entries/{id}", new JsonObject { ["set"] = new JsonObject { ["name"] = name } })).Expect(HttpStatusCode.OK);
            (await pair.Source.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            await WaitForChangeAsync(pair.Source, id, i => Text(i.Invariant, "name") == name, pair.Target);
        }
        await WaitForChangeAsync(pair.Source, other, i => Text(i.Invariant, "name") == "Ola", pair.Target);
        if (!created)
        {
            await pair.EnableReviewAsync();
            await RenameAsync(author, "Kari two");
            await RenameAsync(other, "Ola two");
        }
        var waiting = await pair.WaitingChangesetAsync();
        Assert.Equal(2, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.sync_pending_bases"));

        await pair.Target.ExecuteConfirmedAsync(new RemoveChangesetEntry { Changeset = waiting, Entry = new(Guid.Parse(author)) });

        Assert.Equal(other, await Database.ScalarTextAsync(pair.Target, "SELECT CAST(entry_id AS text) FROM aronia.sync_pending_bases"));
        Assert.Equal(1, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.sync_pending_bases"));
        await pair.PublishChangesetAsync(waiting);
        await RenameAsync(author, "Kari three");
        var next = await pair.WaitingChangesetAsync();
        await pair.PublishChangesetAsync(next);
        Assert.Contains("Kari three", await Database.ScalarTextAsync(pair.Target, "SELECT CAST(doc AS text) FROM aronia.published_documents WHERE entry_id = $1", Guid.Parse(author)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pending_base_does_not_store_blob_metadata_or_access(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var upload = (await MediaTests.UploadAsync(pair.Source, MediaTests.Jpeg(320, 200), "lake-320.jpg", "image/jpeg")).Expect(HttpStatusCode.Created).Json;
        var sha = (string)upload["blob"]!["sha256"]!;
        if (push)
        {
            (await MediaTests.UploadAsync(pair.Target, MediaTests.Jpeg(320, 200), "lake-320.jpg", "image/jpeg")).Expect(HttpStatusCode.Created);
        }
        var asset = await Entries.CreateAndPublishAsync(pair.Source, new JsonObject
        {
            ["type"] = "image",
            ["fields"] = new JsonObject { ["blob"] = new JsonObject { ["sha256"] = sha }, ["alt"] = "A lake" },
        });
        (await pair.Source.Authoring.PostJson($"entries/{asset}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, asset, i => i.Visibility is not null, pair.Target);
        var access = (await pair.Source.ExecuteAsync(new GetSyncChanges { Entries = asset })).Items.Single().Blobs!.Single().Access;
        Assert.NotNull(access);
        await pair.EnableReviewAsync();
        await pair.WaitingChangesetAsync();
        var content = await Database.ScalarTextAsync(pair.Target, "SELECT content FROM aronia.sync_pending_bases LIMIT 1");
        Assert.NotNull(content);
        Assert.DoesNotContain("\"blobs\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\"access\"", content, StringComparison.Ordinal);
        Assert.DoesNotContain(access!, content, StringComparison.Ordinal);
    }

    private static async Task<(Pair Pair, string Root, string Left, string Right, string Home, string Extra)> SyncedTreeAsync(bool push, string sourceBlobs, string targetBlobs)
    {
        var pair = await Pair.StartAsync(push, sourceBlobs, targetBlobs, pageSize: push ? 0 : 1);
        var root = await PublishPageAsync(pair.Source, "root");
        var left = await PublishPageAsync(pair.Source, "left", root);
        var right = await PublishPageAsync(pair.Source, "right", root);
        var home = await PublishPageAsync(pair.Source, "home", left);
        var extra = await PublishPageAsync(pair.Source, "extra", left);
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        return (pair, root, left, right, home, extra);
    }

    private static async Task<SyncResult> ApplyOneAsync(Pair pair, bool push, bool theirs = false)
    {
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var applied = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes, Theirs = theirs });
            Assert.Equal("pushed", applied.Step);
            return applied;
        }
        var pulled = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod", Theirs = theirs });
        Assert.Equal("pulled", pulled.Step);
        return pulled;
    }

    private static async Task<Guid> ApplyFirstPageAsync(Pair pair, bool push, bool theirs = false) =>
        (await ApplyOneAsync(pair, push, theirs)).Changeset!.Value;

    /// <summary>Runs the sync to its end, confirming the operation when a visibility change needs it, and returns its conflicts.</summary>
    private static async Task<List<Guid>> SyncConfirmedAsync(Pair pair, bool push, bool theirs = false)
    {
        var conflicts = new List<Guid>();
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var result = await pair.Target.Executor.ExecuteConfirmedAsync(new SyncPush { Changes = changes, Theirs = theirs },
                new ExecutionOptions(pair.Target.Actor), Ct);
            conflicts.AddRange(result.Conflicts.Select(c => c.Entry));
            var more = result.More;
            while (more)
            {
                var finished = await pair.Target.Executor.ExecuteConfirmedAsync(new SyncPush
                {
                    Changes = changes with { Items = [], Since = changes.Next },
                    Finish = true,
                    Theirs = theirs,
                }, new ExecutionOptions(pair.Target.Actor), Ct);
                conflicts.AddRange(finished.Conflicts.Select(c => c.Entry));
                more = finished.More;
            }
            return conflicts;
        }
        for (var i = 0; i < 50; i++)
        {
            var body = new JsonObject { ["source"] = "prod" };
            if (theirs)
            {
                body["theirs"] = true;
            }
            var step = (await pair.Target.Authoring.PostConfirmed("sync/pull", body)).Expect(HttpStatusCode.OK).Json;
            conflicts.AddRange(step["conflicts"]!.AsArray().Select(c => Guid.Parse((string)c!["entry"]!)));
            if ((bool?)step["more"] != true)
            {
                return conflicts;
            }
        }
        throw new InvalidOperationException("sync.pull didn't finish");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_entry_taken_out_of_a_sync_changeset_does_not_make_a_reviewers_edit_its_base(bool push, bool bySync)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var root = await PublishPageAsync(pair.Source, "root");
        var a = await PublishPageAsync(pair.Source, "a", root);
        var b = await PublishPageAsync(pair.Source, "b", root);
        await WaitForChangeAsync(pair.Source, b, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await pair.EnableReviewAsync();
        await EditAsync(pair.Source, a, "summary", "Source a");
        await WaitForChangeAsync(pair.Source, a, i => ItemField(i, "summary") == "Source a", pair.Target);
        var waiting = await pair.WaitingChangesetAsync();
        var bId = Guid.Parse(b);
        await pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = bId,
            Changeset = waiting,
            Set = new JsonObject { ["summary"] = "Reviewed b" },
        });
        await pair.Target.ExecuteConfirmedAsync(new RemoveChangesetEntry { Changeset = waiting, Entry = new EntryRef(Guid.Parse(a)) });
        Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.sync_pending_bases"));
        if (bySync)
        {
            await pair.PublishWaitingByNextSyncStepAsync(waiting);
        }
        else
        {
            await pair.PublishChangesetAsync(waiting);
            Assert.Empty(await pair.SyncAsync());
        }
        Assert.Equal("Reviewed b", await FieldAsync(pair.Target, b, "summary"));

        await EditAsync(pair.Source, b, "summary", "Source b");
        await WaitForChangeAsync(pair.Source, b, i => ItemField(i, "summary") == "Source b", pair.Target);
        Assert.Equal([bId], await ConflictsAsync(pair));
        Assert.Equal("Reviewed b", await FieldAsync(pair.Target, b, "summary"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_empty_pending_set_after_set_aside_does_not_adopt_a_reviewers_edit(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var b = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("B", "B bio"));
        await WaitForChangeAsync(pair.Source, b, i => Text(i.Invariant, "name") == "B", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var taken = await Entries.CreateAndPublishAsync(pair.Target, Entries.Author("Taken"));
        Assert.NotNull(taken);
        await pair.EnableReviewAsync();
        var a = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Taken"));
        var bId = Guid.Parse(b);
        await WaitForChangeAsync(pair.Source, a, i => Text(i.Invariant, "name") == "Taken", pair.Target);
        Guid changeset;
        if (push)
        {
            var changes = await pair.Source.ExecuteAsync(new GetSyncChanges { Since = await CursorAsync(pair.Target), Limit = 500 });
            var applied = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes });
            changeset = applied.Changeset!.Value;
            await pair.Target.ExecuteAsync(new UpdateEntry
            {
                Entry = bId,
                Changeset = changeset,
                Locale = "en",
                Set = new JsonObject { ["bio"] = "B reviewed" },
            });
            var first = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
            Assert.Equal("pushed", first.Step);
            var second = await pair.Target.ExecuteAsync(new SyncPush { Changes = changes with { Items = [], Since = changes.Next }, Finish = true });
            Assert.Equal("awaitingApproval", second.Step);
        }
        else
        {
            var applied = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            changeset = applied.Changeset!.Value;
            await pair.Target.ExecuteAsync(new UpdateEntry
            {
                Entry = bId,
                Changeset = changeset,
                Locale = "en",
                Set = new JsonObject { ["bio"] = "B reviewed" },
            });
            var first = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("pulled", first.Step);
            var second = await pair.Target.ExecuteAsync(new SyncPull { Source = "prod" });
            Assert.Equal("awaitingApproval", second.Step);
        }
        Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.sync_pending_bases"));
        await pair.PublishChangesetAsync(changeset);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("B reviewed", await FieldAsync(pair.Target, b, "bio", site: "docs", locale: "en"));

        await EditAsync(pair.Source, b, "name", "B source");
        await WaitForChangeAsync(pair.Source, b, i => Text(i.Invariant, "name") == "B source", pair.Target);
        Assert.Equal([bId], await ConflictsAsync(pair));
        Assert.Equal("B reviewed", await FieldAsync(pair.Target, b, "bio", site: "docs", locale: "en"));
    }

    [Theory]
    [InlineData("text", false)]
    [InlineData("move", false)]
    [InlineData("visibility", false)]
    [InlineData("end", false)]
    [InlineData("text", true)]
    [InlineData("move", true)]
    [InlineData("visibility", true)]
    [InlineData("end", true)]
    public async Task A_source_undoing_a_change_while_its_sync_changeset_is_open_leaves_nothing_in_it(string edit, bool push)
    {
        var (pair, _, left, right, home, extra) = await SyncedTreeAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var homeId = Guid.Parse(home);
        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        switch (edit)
        {
            case "text":
                await EditAsync(pair.Source, home, "summary", "Source one");
                break;
            case "move":
                (await Routes.MoveAsync(pair.Source, home, new JsonObject { ["parent"] = right })).Expect(HttpStatusCode.OK);
                break;
            case "visibility":
                (await pair.Source.Authoring.PostJson($"entries/{home}/visibility", new JsonObject { ["visibility"] = new JsonArray("members") })).Expect(HttpStatusCode.OK);
                break;
            case "end":
                (await pair.Source.Authoring.PostJson($"entries/{home}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
                break;
        }
        await EditAsync(pair.Source, extra, "summary", "Extra one");
        await WaitForChangeAsync(pair.Source, home, i => edit switch
        {
            "text" => ItemField(i, "summary") == "Source one",
            "move" => i.Parent == Guid.Parse(right),
            "visibility" => i.Visibility is not null,
            "end" => i.PublishUntil == until,
            _ => false,
        }, pair.Target);
        await WaitForChangeAsync(pair.Source, extra, i => ItemField(i, "summary") == "Extra one", pair.Target);
        await ApplyFirstPageAsync(pair, push);

        switch (edit)
        {
            case "text":
                await EditAsync(pair.Source, home, "summary", "Summary");
                break;
            case "move":
                (await Routes.MoveAsync(pair.Source, home, new JsonObject { ["parent"] = left })).Expect(HttpStatusCode.OK);
                break;
            case "visibility":
                await pair.Source.ExecuteConfirmedAsync(new SetEntryVisibility { Entry = new EntryRef(homeId), Visibility = ["public"] });
                break;
            case "end":
                await pair.Source.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(homeId), PublishUntil = null });
                break;
        }
        await WaitForChangeAsync(pair.Source, home, i => edit switch
        {
            "text" => ItemField(i, "summary") == "Summary",
            "move" => i.Parent == Guid.Parse(left),
            "visibility" => i.Visibility is null,
            "end" => i.PublishUntil is null,
            _ => false,
        }, pair.Target);

        Assert.Empty(await SyncConfirmedAsync(pair, push));
        switch (edit)
        {
            case "text":
                Assert.Equal("Summary", await FieldAsync(pair.Target, home, "summary"));
                break;
            case "move":
                Assert.Equal(left, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", homeId));
                break;
            case "visibility":
                Assert.Equal("public", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", homeId));
                break;
            case "end":
                Assert.Null(await StoredUntilAsync(pair.Target, homeId, ""));
                break;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_language_unpublished_and_published_again_in_the_same_sync_changeset_is_live_again(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "English"));
        var extra = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Ola", "English Ola"));
        await WaitForChangeAsync(pair.Source, extra, i => Text(i.Invariant, "name") == "Ola", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") })).Expect(HttpStatusCode.OK);
        await EditAsync(pair.Source, extra, "bio", "Ola two", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => i.Variants?.ContainsKey("en") != true, pair.Target);
        await WaitForChangeAsync(pair.Source, extra, i => ItemField(i, "bio") == "Ola two", pair.Target);
        await ApplyFirstPageAsync(pair, push);

        await EditAsync(pair.Source, author, "bio", "English two", locale: "en");
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("en") == true && ItemField(i, "bio") == "English two", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("English two", await FieldAsync(pair.Target, author, "bio", site: "docs", locale: "en"));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'en' AND published_version_id IS NOT NULL", Guid.Parse(author)));
    }

    public static TheoryData<string, bool> CreatedPageReversals => new()
    {
        { "delete", false }, { "delete", true },
        { "unpublish", false }, { "unpublish", true },
        { "language", false }, { "language", true },
    };

    /// <summary>
    /// Writes the source's pending changes into the open sync changeset, one page at a time, until the target's
    /// cursor reaches where the source was before a companion change. On a pull, the companion keeps the feed from
    /// being caught up, so the next step reads the next change instead of publishing the changeset.
    /// </summary>
    private static async Task<List<SyncConflict>> ApplyOpenAsync(Pair pair, bool push, int companion, bool theirs = false)
    {
        var conflicts = new List<SyncConflict>();
        var since = await CursorAsync(pair.Target);
        var targetNext = (await pair.Source.ExecuteAsync(new GetSyncChanges { Since = since, Limit = 500 })).Next;
        if (!push)
        {
            var keep = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author($"Companion {companion}"));
            await WaitForChangeAsync(pair.Source, keep, i => i.Live, pair.Target);
        }
        for (var i = 0; i < 20; i++)
        {
            var now = SyncCursor.Parse(await CursorAsync(pair.Target));
            var goal = SyncCursor.Parse(targetNext);
            if (now.TxId > goal.TxId || (now.TxId == goal.TxId && now.Position >= goal.Position))
            {
                return conflicts;
            }
            conflicts.AddRange((await ApplyOneAsync(pair, push, theirs)).Conflicts);
        }
        Assert.Fail("the change was applied into the open sync changeset");
        return conflicts;
    }

    private static async Task<List<SyncConflict>> ApplyAllIntoOpenAsync(Pair pair, bool push)
    {
        if (!push)
        {
            await Database.ExecuteAsync(pair.Target, "UPDATE aronia.sync_sources SET caught_up = false");
        }
        return [.. (await ApplyOneAsync(pair, push)).Conflicts];
    }

    private static async Task KeepPullOpenAsync(Pair pair, int companion)
    {
        var keep = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author($"Companion {companion}"));
        await WaitForChangeAsync(pair.Source, keep, i => i.Live, pair.Target);
    }

    private static Task<long> PendingTombstonesAsync(Pair pair, Guid entry) =>
        Database.ScalarAsync(pair.Target, """
            SELECT count(*) FROM aronia.draft_documents d
            JOIN aronia.sync_sources s ON s.pending_changeset = d.layer_id
            WHERE d.entry_id = $1 AND d.tombstone
            """, entry);

    [Theory]
    [MemberData(nameof(CreatedPageReversals))]
    public async Task A_page_created_in_a_sync_changeset_that_the_source_changes_again_is_not_stuck(string change, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        var id = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == true, pair.Target);
        if (!push)
        {
            await KeepPullOpenAsync(pair, 0);
        }
        var waiting = await ApplyFirstPageAsync(pair, push);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id = $1 AND created_in = $2", id, waiting));

        switch (change)
        {
            case "delete":
                (await pair.Source.Authoring.PostJson($"entries/{author}/delete")).Expect(HttpStatusCode.OK);
                await WaitForChangeAsync(pair.Source, author, i => i.Deleted, pair.Target);
                await ApplyOpenAsync(pair, push, 1);
                break;
            case "unpublish":
                (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
                await WaitForChangeAsync(pair.Source, author, i => !i.Live && !i.Deleted, pair.Target);
                await ApplyOpenAsync(pair, push, 1);
                break;
            default:
                (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
                await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") != true, pair.Target);
                await ApplyOpenAsync(pair, push, 1);
                break;
        }

        Assert.Empty(await pair.SyncAsync());
        var pending = (await pair.Target.ExecuteAsync(new ListSyncSources())).Items.Single().PendingChangeset;
        if (change == "language")
        {
            Assert.Null(pending);
            Assert.Equal("Old bio", await FieldAsync(pair.Target, author, "bio", site: "docs", locale: "en"));
            Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb' AND published_version_id IS NOT NULL", id));
        }
        else
        {
            Assert.Null(pending);
            Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.entries WHERE id = $1", id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reversed_unpublish_takes_down_the_language_the_source_no_longer_publishes(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var author = await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        var id = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => i.Live && i.Variants?.ContainsKey("nb") == true, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        (await pair.Source.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author, i => !i.Live && !i.Deleted, pair.Target);
        await ApplyOpenAsync(pair, push, 1);

        (await pair.Source.Authoring.PostJson($"entries/{author}/publish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, author,
            i => i.Live && i.Variants?.ContainsKey("nb") == true && i.Variants?.ContainsKey("en") != true, pair.Target);
        await ApplyOpenAsync(pair, push, 2);
        Assert.Empty(await pair.SyncAsync());

        Assert.Equal("Norsk bio", await FieldAsync(pair.Target, author, "bio", site: "docs", locale: "nb"));
        Assert.Null(await FieldAsync(pair.Target, author, "bio", site: "docs", locale: "en"));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'en' AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData("entry", false)]
    [InlineData("entry", true)]
    [InlineData("language", false)]
    [InlineData("language", true)]
    public async Task An_end_time_cleared_by_an_unpublish_that_is_reversed_is_cleared_in_the_target(string part, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var entry = part == "entry"
            ? await PublishPageAsync(pair.Source, "home")
            : await AuthorWithNbAsync(pair.Source, "Kari", "Old bio", "Norsk bio");
        var id = Guid.Parse(entry);
        await WaitForChangeAsync(pair.Source, entry, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var until = pair.Source.Clock.GetUtcNow().AddHours(2);
        var timeBody = part == "entry"
            ? new JsonObject { ["publishUntil"] = until.ToString("O") }
            : new JsonObject { ["publishUntil"] = until.ToString("O"), ["locales"] = new JsonArray("nb") };
        (await pair.Source.Authoring.PostJson($"entries/{entry}/publish-until", timeBody)).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, entry, i => part == "entry" ? i.PublishUntil == until : i.VariantPublishUntil?.TryGetValue("nb", out var t) == true && t == until, pair.Target);
        await ApplyOpenAsync(pair, push, 1);

        (await pair.Source.Authoring.PostJson($"entries/{entry}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, entry, i => !i.Live && !i.Deleted, pair.Target);
        await ApplyOpenAsync(pair, push, 2);

        (await pair.Source.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, entry, i => i.Live && i.PublishUntil is null && (part == "entry" || i.VariantPublishUntil?.ContainsKey("nb") != true), pair.Target);
        await ApplyOpenAsync(pair, push, 3);

        Assert.Empty(await pair.SyncAsync());
        if (part == "entry")
        {
            Assert.Equal("Summary", await FieldAsync(pair.Target, entry, "summary"));
            Assert.Null(await StoredUntilAsync(pair.Target, id, ""));
        }
        else
        {
            Assert.Equal("Norsk bio", await FieldAsync(pair.Target, entry, "bio", site: "docs", locale: "nb"));
            Assert.Null(await StoredUntilAsync(pair.Target, id, "nb"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delete_that_is_reversed_while_the_sync_changeset_is_open_restores_it_again(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var page = await PublishPageAsync(pair.Source, "home");
        var id = Guid.Parse(page);
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Summary", pair.Target);
        Assert.Empty(await pair.SyncAsync());

        (await pair.Source.Authoring.PostJson($"entries/{page}/delete")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Deleted, pair.Target);
        await ApplyOpenAsync(pair, push, 1);

        (await pair.Source.Authoring.PostJson($"entries/{page}/restore")).Expect(HttpStatusCode.OK);
        (await pair.Source.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, page, i => i.Live && ItemField(i, "summary") == "Summary", pair.Target);
        await ApplyOpenAsync(pair, push, 2);

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("Summary", await FieldAsync(pair.Target, page, "summary"));
        Assert.NotEqual(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND published_version_id IS NOT NULL", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reversed_unpublish_refreshes_the_changesets_draft_document(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var first = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("First"));
        var second = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Second"));
        await WaitForChangeAsync(pair.Source, second, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var firstId = Guid.Parse(first);

        (await pair.Source.Authoring.PostJson($"entries/{first}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, first, i => !i.Live && !i.Deleted, pair.Target);
        await EditAsync(pair.Source, second, "bio", "Second edit", locale: "en");
        await WaitForChangeAsync(pair.Source, second, i => ItemField(i, "bio") == "Second edit", pair.Target);
        await ApplyOpenAsync(pair, push, 1);
        Assert.True(await PendingTombstonesAsync(pair, firstId) > 0);

        (await pair.Source.Authoring.PostJson($"entries/{first}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, first, i => i.Live, pair.Target);
        await ApplyOpenAsync(pair, push, 2);
        Assert.Equal(0, await PendingTombstonesAsync(pair, firstId));

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("Second edit", await FieldAsync(pair.Target, second, "bio", site: "docs", locale: "en"));
    }

    [Theory]
    [InlineData("text", false)]
    [InlineData("move", false)]
    [InlineData("visibility", false)]
    [InlineData("end", false)]
    [InlineData("text", true)]
    [InlineData("move", true)]
    [InlineData("visibility", true)]
    [InlineData("end", true)]
    public async Task A_reviewers_edit_of_an_entry_sync_writes_again_is_overwritten_with_theirs(string edit, bool push)
    {
        var (pair, home, left, changeset) = await FirstReviewPageAsync(push, _sourceBlobs, _targetBlobs);
        await using var _ = pair;
        var homeId = Guid.Parse(home);
        var root = await Database.ScalarTextAsync(pair.Target,
            "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", homeId);
        var until = pair.Target.Clock.GetUtcNow().AddHours(3);
        switch (edit)
        {
            case "text":
                await pair.Target.ExecuteAsync(new UpdateEntry
                {
                    Entry = homeId,
                    Changeset = changeset,
                    Set = new JsonObject { ["summary"] = "Reviewed home" },
                });
                break;
            case "move":
                await pair.Target.ExecuteAsync(new MoveEntry { Entry = new EntryRef(homeId), Parent = new EntryRef(Guid.Parse(left)), Changeset = changeset });
                break;
            case "visibility":
                await pair.Target.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(homeId), Visibility = ["members"], Changeset = changeset });
                break;
            case "end":
                await pair.Target.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(homeId), PublishUntil = until, Changeset = changeset });
                break;
        }

        await EditAsync(pair.Source, home, "summary", "Source two");
        await WaitForChangeAsync(pair.Source, home, i => ItemField(i, "summary") == "Source two", pair.Target);
        Assert.Empty(await SyncConfirmedAsync(pair, push, theirs: true));
        Assert.Equal("Source two", await FieldAsync(pair.Target, home, "summary"));
        switch (edit)
        {
            case "move":
                Assert.Equal(root, await Database.ScalarTextAsync(pair.Target, "SELECT parent_id::text FROM aronia.placements WHERE entry_id = $1", homeId));
                break;
            case "visibility":
                Assert.Equal("public", await Database.ScalarTextAsync(pair.Target, "SELECT visibility FROM aronia.entries WHERE id = $1", homeId));
                break;
            case "end":
                Assert.Null(await StoredUntilAsync(pair.Target, homeId, ""));
                break;
        }
    }
    private static async Task<(string Author, string Root)> DocsBaseAsync(Pair pair)
    {
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Docs author"));
        var root = await Entries.CreateAndPublishAsync(pair.Source, Entries.Article("home", "Home", author));
        await WaitForChangeAsync(pair.Source, root, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        return (author, root);
    }

    private static Task<string> PublishArticleAsync(Pair pair, string slug, string author, string? parent, string? related = null, string heading = "Heading")
    {
        var extra = related is null ? null : new JsonObject { ["related"] = related };
        return Entries.CreateAndPublishAsync(pair.Source, Entries.Article(slug, heading, author, parent: parent, extra: extra));
    }

    public static TheoryData<string, bool, bool> OpenChangesetReviewerCases
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var scenario in new[] { "reviewerOnly", "syncWritten", "ended" })
            {
                foreach (var push in new[] { false, true })
                {
                    foreach (var theirs in new[] { false, true })
                    {
                        data.Add(scenario, push, theirs);
                    }
                }
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(OpenChangesetReviewerCases))]
    public async Task A_reviewers_edit_in_an_open_sync_changeset_is_a_conflict_before_reversals(string scenario, bool push, bool theirs)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var author = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Kari", "Old bio"));
        var authorId = Guid.Parse(author);
        await WaitForChangeAsync(pair.Source, author, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var other = await Entries.CreateAndPublishAsync(pair.Source, Entries.Author("Ola", "Ola bio"));
        await WaitForChangeAsync(pair.Source, other, i => i.Live, pair.Target);
        await ApplyOpenAsync(pair, push, 100);
        var pending = await pair.PendingChangesetAsync();

        Task ReviewerEditAsync() => pair.Target.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(authorId),
            Changeset = pending,
            Locale = "en",
            Set = new JsonObject { ["bio"] = "Reviewed bio" },
        });
        if (scenario == "reviewerOnly")
        {
            await ReviewerEditAsync();
            await EditAsync(pair.Source, author, "bio", "Temporary", locale: "en");
            await EditAsync(pair.Source, author, "bio", "Old bio", locale: "en");
        }
        else if (scenario == "syncWritten")
        {
            await EditAsync(pair.Source, author, "bio", "Source one", locale: "en");
            await WaitForChangeAsync(pair.Source, author, i => ItemField(i, "bio") == "Source one", pair.Target);
            await ApplyOpenAsync(pair, push, 101);
            await ReviewerEditAsync();
            await EditAsync(pair.Source, author, "bio", "Old bio", locale: "en");
        }
        else
        {
            await pair.Target.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(authorId) });
            pair.Target.Clock.Advance(TimeSpan.FromHours(2));
            await ReviewerEditAsync();
            var until = pair.Source.Clock.GetUtcNow().AddHours(1);
            (await pair.Source.Authoring.PostJson($"entries/{author}/publish-until", new JsonObject { ["publishUntil"] = until.ToString("O") })).Expect(HttpStatusCode.OK);
            await EditAsync(pair.Source, author, "bio", "Source ended", locale: "en");
        }
        await WaitForChangeAsync(pair.Source, author, i => i.Live && (scenario != "ended" || i.PublishUntil is not null), pair.Target);

        var conflicts = await ApplyOpenAsync(pair, push, 102, theirs);
        var draftCount = await Database.ScalarAsync(pair.Target, """
            SELECT count(*) FROM aronia.drafts d
            JOIN aronia.sync_sources s ON s.pending_changeset = d.changeset_id
            WHERE d.entry_id = $1 AND d.locale = 'en' AND d.data ->> 'bio' = 'Reviewed bio'
            """, authorId);
        if (theirs)
        {
            Assert.DoesNotContain(conflicts, c => c.Entry == authorId);
            Assert.Equal(0, draftCount);
        }
        else
        {
            var conflict = Assert.Single(conflicts, c => c.Entry == authorId);
            Assert.Equal("changedHere", conflict.Reason);
            Assert.Equal(1, draftCount);
        }
    }

    public static TheoryData<string, bool> CreatedDependencyDepartures => new()
    {
        { "reference-unpublish", false }, { "reference-unpublish", true },
        { "reference-delete", false }, { "reference-delete", true },
        { "mutual-unpublish", false }, { "mutual-unpublish", true },
        { "mutual-delete", false }, { "mutual-delete", true },
    };

    [Theory]
    [MemberData(nameof(CreatedDependencyDepartures))]
    public async Task Created_entries_depending_on_a_removed_one_are_set_aside_and_come_again(string scenario, bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (author, root) = await DocsBaseAsync(pair);
        var b = await PublishArticleAsync(pair, "b", author, root);
        var a = await PublishArticleAsync(pair, "a", author, root, related: b);
        if (scenario.StartsWith("mutual", StringComparison.Ordinal))
        {
            await EditAsync(pair.Source, b, "related", a);
            await WaitForChangeAsync(pair.Source, b, i => i.Invariant?["related"] is not null, pair.Target);
        }
        await WaitForChangeAsync(pair.Source, a, i => i.Live, pair.Target);
        await ApplyAllIntoOpenAsync(pair, push);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id = $1 AND created_in IS NOT NULL", Guid.Parse(b)));
        await EditAsync(pair.Source, a, "summary", "A edited", locale: "en");
        await WaitForChangeAsync(pair.Source, a, i => ItemField(i, "summary") == "A edited", pair.Target);

        if (scenario.EndsWith("-delete", StringComparison.Ordinal))
        {
            (await pair.Source.Authoring.PostJson($"entries/{b}/delete")).Expect(HttpStatusCode.OK);
            await WaitForChangeAsync(pair.Source, b, i => i.Deleted, pair.Target);
        }
        else
        {
            (await pair.Source.Authoring.PostJson($"entries/{b}/unpublish")).Expect(HttpStatusCode.OK);
            await WaitForChangeAsync(pair.Source, b, i => !i.Live && !i.Deleted, pair.Target);
        }
        var conflicts = await ApplyAllIntoOpenAsync(pair, push);
        Assert.Contains(conflicts, c => c.Entry == Guid.Parse(a) && c.Reason == "invalid");
        Assert.Equal(0, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id IN ($1, $2)", Guid.Parse(a), Guid.Parse(b)));

        if (scenario.EndsWith("-delete", StringComparison.Ordinal))
        {
            (await pair.Source.Authoring.PostJson($"entries/{b}/restore")).Expect(HttpStatusCode.OK);
        }
        (await pair.Source.Authoring.PostJson($"entries/{b}/publish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, b, i => i.Live, pair.Target);
        await EditAsync(pair.Source, a, "summary", "A again", locale: "en");
        await WaitForChangeAsync(pair.Source, a, i => i.Live && ItemField(i, "summary") == "A again", pair.Target);
        if (!push)
        {
            await Database.ExecuteAsync(pair.Target, "UPDATE aronia.sync_sources SET caught_up = false");
        }
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id = $1 AND lifecycle = 'active'", Guid.Parse(a)));
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id = $1 AND lifecycle = 'active'", Guid.Parse(b)));
        Assert.Equal("A again", await FieldAsync(pair.Target, a, "summary", site: "docs", locale: "en"));
    }

    public static TheoryData<string, bool, bool> ReviewerWorkBesideCreatedEntry
    {
        get
        {
            var data = new TheoryData<string, bool, bool>();
            foreach (var variant in new[] { "child", "reference" })
            {
                foreach (var push in new[] { false, true })
                {
                    foreach (var theirs in new[] { false, true })
                    {
                        data.Add(variant, push, theirs);
                    }
                }
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(ReviewerWorkBesideCreatedEntry))]
    public async Task Reviewer_work_keeps_a_created_entry_that_the_source_takes_down(string variant, bool push, bool theirs)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var (author, root) = await DocsBaseAsync(pair);
        var existing = await PublishArticleAsync(pair, "existing", author, root);
        await WaitForChangeAsync(pair.Source, existing, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        var parent = await PublishArticleAsync(pair, "parent", author, root);
        await WaitForChangeAsync(pair.Source, parent, i => i.Live, pair.Target);
        await ApplyOpenAsync(pair, push, 300);
        var pending = await pair.PendingChangesetAsync();
        var parentId = Guid.Parse(parent);
        var reviewed = variant == "child"
            ? (await pair.Target.ExecuteAsync(new CreateEntry
            {
                Type = "article",
                Site = "docs",
                Parent = new EntryRef(parentId),
                Changeset = pending,
                Locale = "en",
                Fields = new JsonObject
                {
                    ["slug"] = "reviewed",
                    ["heading"] = "Reviewed",
                    ["publishedOn"] = "2027-03-01",
                    ["author"] = author,
                },
            })).Entry.Id.ToString()
            : existing;
        if (variant == "reference")
        {
            await pair.Target.ExecuteAsync(new UpdateEntry
            {
                Entry = new EntryRef(Guid.Parse(existing)),
                Changeset = pending,
                Locale = "en",
                Set = new JsonObject { ["related"] = parent },
            });
        }

        (await pair.Source.Authoring.PostJson($"entries/{parent}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, parent, i => !i.Live && !i.Deleted, pair.Target);
        var conflicts = await ApplyOpenAsync(pair, push, 301, theirs);

        if (theirs)
        {
            Assert.DoesNotContain(conflicts, c => c.Entry == parentId);
            Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.entries WHERE id = $1", parentId));
            if (variant == "child")
            {
                Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(reviewed)));
            }
            else
            {
                Assert.Equal(0, await Database.ScalarAsync(pair.Target,
                    "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2", Guid.Parse(existing), pending));
            }
            return;
        }
        var conflict = Assert.Single(conflicts, c => c.Entry == parentId);
        Assert.Equal("changedHere", conflict.Reason);
        Assert.Contains(reviewed, conflict.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id = $1 AND created_in = $2", parentId, pending));
        if (variant == "child")
        {
            Assert.Equal(1, await Database.ScalarAsync(pair.Target,
                "SELECT count(*) FROM aronia.entries WHERE id = $1 AND created_in = $2", Guid.Parse(reviewed), pending));
        }
        else
        {
            Assert.Equal(1, await Database.ScalarAsync(pair.Target,
                "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2", Guid.Parse(existing), pending));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewer_work_keeps_only_the_created_entries_it_depends_on(bool theirs)
    {
        await using var pair = await Pair.StartAsync(push: true, _sourceBlobs, _targetBlobs);
        var (author, root) = await DocsBaseAsync(pair);
        // Under the first page sits the reviewer's page. Nothing depends on the second.
        var kept = await PublishArticleAsync(pair, "kept", author, root);
        var gone = await PublishArticleAsync(pair, "gone", author, root);
        await WaitForChangeAsync(pair.Source, gone, i => i.Live, pair.Target);
        await ApplyOpenAsync(pair, push: true, 310);
        var pending = await pair.PendingChangesetAsync();
        var reviewed = (await pair.Target.ExecuteAsync(new CreateEntry
        {
            Type = "article",
            Site = "docs",
            Parent = new EntryRef(Guid.Parse(kept)),
            Changeset = pending,
            Locale = "en",
            Fields = new JsonObject { ["slug"] = "reviewed", ["heading"] = "Reviewed", ["publishedOn"] = "2027-03-01", ["author"] = author },
        })).Entry.Id;

        foreach (var page in new[] { kept, gone })
        {
            (await pair.Source.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);
            await WaitForChangeAsync(pair.Source, page, i => !i.Live, pair.Target);
        }
        var conflicts = await ApplyOpenAsync(pair, push: true, 311, theirs);

        Task<long> InChangesetAsync(Guid entry) =>
            Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.entries WHERE id = $1 AND created_in = $2", entry, pending);
        Assert.Equal(theirs ? [] : [Guid.Parse(kept)], conflicts.Select(c => c.Entry));
        Assert.Equal(theirs ? 0 : 1, await InChangesetAsync(Guid.Parse(kept)));
        Assert.Equal(theirs ? 0 : 1, await InChangesetAsync(reviewed));
        Assert.Equal(0, await InChangesetAsync(Guid.Parse(gone)));
    }

    [Fact]
    public async Task A_draft_left_as_it_was_leaves_with_the_created_entry_it_still_refers_to()
    {
        await using var pair = await Pair.StartAsync(push: true, _sourceBlobs, _targetBlobs);
        var (author, root) = await DocsBaseAsync(pair);
        var entry = await PublishArticleAsync(pair, "entry", author, root);
        await WaitForChangeAsync(pair.Source, entry, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var gone = await PublishArticleAsync(pair, "gone", author, root);
        await EditAsync(pair.Source, entry, "related", gone, "en");
        await WaitForChangeAsync(pair.Source, entry, i => SyncItemRefersTo(i, gone), pair.Target);
        await ApplyOpenAsync(pair, push: true, 330);

        // A new page refers to the entry that goes, and the changed one to that new page instead: neither can be brought.
        var added = await PublishArticleAsync(pair, "added", author, root, related: gone);
        await EditAsync(pair.Source, entry, "related", added, "en");
        (await pair.Source.Authoring.PostJson($"entries/{gone}/delete")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, gone, i => !i.Live, pair.Target);
        await WaitForChangeAsync(pair.Source, entry, i => SyncItemRefersTo(i, added), pair.Target);
        Assert.Equal([.. new[] { Guid.Parse(entry), Guid.Parse(added) }.Order()], (await pair.SyncAsync()).Order());

        Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(gone)));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1", Guid.Parse(entry)));

        // Nothing is stuck: the entry comes once it can be brought.
        await EditAsync(pair.Source, entry, "related", root, "en");
        await WaitForChangeAsync(pair.Source, entry, i => SyncItemRefersTo(i, root), pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.reference_index WHERE from_entry_id = $1 AND to_entry_id = $2", Guid.Parse(entry), Guid.Parse(root)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_the_source_has_cleared_leaves_with_the_page_it_referred_to_without_a_conflict(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs);
        var (author, root) = await DocsBaseAsync(pair);
        var entry = await PublishArticleAsync(pair, "entry", author, root);
        await WaitForChangeAsync(pair.Source, entry, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());

        // The source publishes a page the entry refers to, and the sync leaves the changeset open with both.
        var gone = await PublishArticleAsync(pair, "gone", author, root);
        await EditAsync(pair.Source, entry, "related", gone, "en");
        await WaitForChangeAsync(pair.Source, entry, i => SyncItemRefersTo(i, gone), pair.Target);
        Assert.NotNull((await ApplyOneAsync(pair, push)).Changeset);
        var pending = await pair.PendingChangesetAsync();
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1 AND entry_id = $2", pending, Guid.Parse(entry)));
        Assert.Equal(1, await Database.ScalarAsync(pair.Target,
            "SELECT count(*) FROM aronia.entries WHERE id = $1 AND created_in = $2", Guid.Parse(gone), pending));

        // The source clears the entry's reference and deletes the page: the entry is as published here already.
        (await pair.Source.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { ["related"] = null } })).Expect(HttpStatusCode.OK);
        (await pair.Source.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
        (await pair.Source.Authoring.PostJson($"entries/{gone}/delete")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, entry, i => !SyncItemRefersTo(i, gone), pair.Target);
        await WaitForChangeAsync(pair.Source, gone, i => !i.Live, pair.Target);

        // Both leave the open changeset without the entry being reported as a conflict.
        Assert.Empty(await ApplyAllIntoOpenAsync(pair, push));
        Assert.Empty(await pair.SyncAsync());
        Assert.Null((await pair.Target.ExecuteAsync(new ListSyncSources())).Items.Single().PendingChangeset);
        Assert.Null(await FieldAsync(pair.Target, entry, "related", site: "docs", locale: "en"));
        Assert.Equal("Heading", await FieldAsync(pair.Target, entry, "heading", site: "docs", locale: "en"));
        Assert.Equal(0, await Database.ScalarAsync(pair.Target, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse(gone)));

        // The entry's next change arrives as usual.
        await EditAsync(pair.Source, entry, "summary", "After", "en");
        await WaitForChangeAsync(pair.Source, entry, i => ItemField(i, "summary") == "After", pair.Target);
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("After", await FieldAsync(pair.Target, entry, "summary", site: "docs", locale: "en"));
    }

    private static bool SyncItemRefersTo(SyncItem item, string entry) =>
        System.Text.Json.JsonSerializer.Serialize(item).Contains(entry, StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_that_waited_while_its_changeset_was_published_settles_it_and_goes_on(bool push)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has one writer at a time, so a sync never waits after it has read the changeset.");
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var page = await PublishPageAsync(pair.Source, "home");
        await WaitForChangeAsync(pair.Source, page, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        await EditAsync(pair.Source, page, "summary", "First");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "First", pair.Target);
        await ApplyOpenAsync(pair, push, 320);
        var pending = await pair.PendingChangesetAsync();
        await EditAsync(pair.Source, page, "summary", "Second");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "Second", pair.Target);

        // The publish waits for the changeset's lock first and the sync after it, so the sync gets it once it is published.
        Task<ChangesetPublishResult> publish;
        Task<SyncResult> sync;
        await using (var held = await pair.Target.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await held.Content.LockChangesetAsync(pending, exclusive: true, Ct);
            publish = Task.Run(() => pair.Target.ExecuteAsync(new PublishChangeset { Changeset = pending }), Ct);
            await WaitForLockWaitersAsync(pair.Target, 1);
            sync = Task.Run(() => push ? ApplyOneAsync(pair, push) : pair.Target.ExecuteAsync(new SyncPull { Source = "prod" }), Ct);
            await WaitForLockWaitersAsync(pair.Target, 2);
        }
        await publish;
        var applied = await sync;
        // A pull settles the published changeset as a step of its own, a push settles it and writes its page.
        Assert.Equal(push ? "pushed" : "published", applied.Step);
        Assert.Empty(applied.Conflicts);
        Assert.Equal("First", await StoredSummaryAsync(pair.Target, page));

        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("Second", await StoredSummaryAsync(pair.Target, page));
    }

    private static async Task WaitForLockWaitersAsync(AroniaTestHost host, int count)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await Database.ScalarAsync(host,
                "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())") >= count)
            {
                return;
            }
            await Task.Delay(10, Ct);
        }
        Assert.Fail($"{count} transactions waited for a lock");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_reference_keeps_what_sync_wrote_before_in_the_changeset(bool push)
    {
        await using var pair = await Pair.StartAsync(push, _sourceBlobs, _targetBlobs, pageSize: push ? 0 : 1);
        var (author, root) = await DocsBaseAsync(pair);
        var page = await PublishArticleAsync(pair, "existing", author, root);
        await WaitForChangeAsync(pair.Source, page, i => i.Live, pair.Target);
        Assert.Empty(await pair.SyncAsync());
        var pageId = Guid.Parse(page);

        await EditAsync(pair.Source, page, "summary", "S1", locale: "en");
        await WaitForChangeAsync(pair.Source, page, i => ItemField(i, "summary") == "S1", pair.Target);
        await ApplyOpenAsync(pair, push, 400);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target, """
            SELECT count(*) FROM aronia.drafts d
            JOIN aronia.sync_sources s ON s.pending_changeset = d.changeset_id
            WHERE d.entry_id = $1 AND d.locale = 'en' AND d.data ->> 'summary' = 'S1'
            """, pageId));

        var missing = await PublishArticleAsync(pair, "missing", author, root);
        (await pair.Source.Authoring.PostJson($"entries/{missing}/unpublish")).Expect(HttpStatusCode.OK);
        await WaitForChangeAsync(pair.Source, missing, i => !i.Live && !i.Deleted, pair.Target);
        await EditAsync(pair.Source, page, "related", missing);
        await WaitForChangeAsync(pair.Source, page, i => i.Invariant?["related"] is not null, pair.Target);

        var conflicts = await ApplyOpenAsync(pair, push, 401);
        var conflict = Assert.Single(conflicts, c => c.Entry == pageId);
        Assert.Equal("missingReference", conflict.Reason);
        Assert.Equal(1, await Database.ScalarAsync(pair.Target, """
            SELECT count(*) FROM aronia.drafts d
            JOIN aronia.sync_sources s ON s.pending_changeset = d.changeset_id
            WHERE d.entry_id = $1 AND d.locale = 'en' AND d.data ->> 'summary' = 'S1'
            """, pageId));
        Assert.Empty(await pair.SyncAsync());
        Assert.Equal("S1", await FieldAsync(pair.Target, page, "summary", site: "docs", locale: "en"));
    }

}
