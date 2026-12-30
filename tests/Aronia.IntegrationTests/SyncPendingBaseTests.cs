using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Media.NetVips;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// The pending base of a sync changeset is computed from what publishing will leave (<see cref="Publisher.Prepare"/>):
/// it must be the base reading the entry right after the publish gives, for an entry that won't be live included.
/// </summary>
public sealed class SyncPendingBaseTests : IDisposable
{
    private readonly string _blobs = Directory.CreateTempSubdirectory("aronia-sync-base-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_blobs, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task InContextAsync(AroniaTestHost host, Func<OperationContext, Task> work)
    {
        var input = new PublishChangeset { Changeset = Guid.NewGuid() };
        return host.Services.GetRequiredService<OperationExecutor>().RunInTransactionAsync(
            host.Services.GetRequiredService<OperationCatalog>().Get(input.GetType()), host.Actor, input, async (ctx, _) => await work(ctx), Ct);
    }

    private Task<AroniaTestHost> StartAsync() =>
        EditedModel.StartAsync(configure: cms => cms.UseFileSystemBlobs(_blobs).UseNetVips());

    private static Task SetVisibilityAsync(AroniaTestHost host, string entry, params string[] groups) =>
        host.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(Guid.Parse(entry)), Visibility = groups });

    private static Task SetUntilAsync(AroniaTestHost host, string entry, DateTimeOffset until, params string[] locales) =>
        host.ExecuteAsync(new SetPublishUntil
        {
            Entry = new EntryRef(Guid.Parse(entry)),
            PublishUntil = until,
            Locales = locales.Length == 0 ? null : locales,
        });

    private static async Task<(SyncBaseRow Prepared, SyncBaseRow Published)> CompareAsync(AroniaTestHost host, Guid changeset, Guid entry)
    {
        SyncBaseRow? prepared = null;
        await InContextAsync(host, async ctx =>
        {
            var row = await ctx.Session.Content.GetChangesetAsync(changeset, Ct);
            var plans = await ChangesetPublishing.LoadPlansAsync(ctx, row!, null, lockEntries: false, Ct);
            var outcome = Publisher.Prepare(ctx, plans, changeset).Single(o => o.After.Entry.Id == entry);
            prepared = await SyncApplier.PendingBaseAsync(ctx, outcome, Ct);
        });
        await host.ExecuteAsync(new PublishChangeset { Changeset = changeset });
        SyncBaseRow? published = null;
        await InContextAsync(host, async ctx =>
        {
            var loaded = await EntryLoader.LoadAsync(ctx, new EntryRef(entry), lockEntry: false, Ct, includeDeleted: true);
            published = SyncItems.Base(loaded);
        });
        return (prepared!, published!);
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("root")]
    [InlineData("without-place")]
    [InlineData("visibility-single")]
    [InlineData("visibility-combined")]
    [InlineData("end-on-entry")]
    [InlineData("end-on-published-locale")]
    [InlineData("end-on-unpublished-locale")]
    [InlineData("deleted")]
    [InlineData("deleted-after-unpublished")]
    [InlineData("second-site")]
    [InlineData("move-and-visibility")]
    [InlineData("move-and-visibility-and-unpublish")]
    [InlineData("move-and-visibility-and-delete")]
    [InlineData("move-delete-unpublished")]
    [InlineData("end-delete-unpublished-locale")]
    [InlineData("end-unpublish-unpublished-locale")]
    [InlineData("visibility-and-delete")]
    [InlineData("visibility-and-unpublish")]
    [InlineData("visibility-set-on-unpublished")]
    [InlineData("move-set-on-unpublished")]
    [InlineData("end-delete-entry")]
    [InlineData("end-delete-published-locale")]
    [InlineData("unpublish-locale")]
    [InlineData("end-unpublish-locale")]
    [InlineData("end-clear-and-delete")]
    [InlineData("end-clear-and-unpublish")]
    public async Task The_pending_base_is_the_base_read_after_publish(string shape)
    {
        await using var host = await StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        string entry;
        string? right = null;
        string? left = null;
        var until = host.Clock.GetUtcNow().AddHours(4);
        switch (shape)
        {
            case "nested":
                left = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("left", "Left", parent: root, site: "main"));
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", parent: left, site: "main"));
                break;
            case "root":
                entry = root;
                break;
            case "without-place":
                entry = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
                break;
            case "visibility-single":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("members", "Members", parent: root, site: "main"));
                await SetVisibilityAsync(host, entry, "members");
                break;
            case "visibility-combined":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("both", "Both", parent: root, site: "main"));
                await SetVisibilityAsync(host, entry, "members", "staff");
                break;
            case "end-on-entry":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("ending", "Ending", parent: root, site: "main"));
                await SetUntilAsync(host, entry, until);
                break;
            case "end-on-published-locale":
                entry = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
                (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } }))
                    .Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
                await SetUntilAsync(host, entry, until);
                await SetUntilAsync(host, entry, until.AddHours(1), "nb");
                break;
            case "end-on-unpublished-locale":
                entry = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
                (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } }))
                    .Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
                (await host.Authoring.PostJson($"entries/{entry}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
                await SetUntilAsync(host, entry, until.AddHours(1), "nb");
                break;
            case "deleted":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("doomed", "Doomed", parent: root, site: "main"));
                break;
            case "deleted-after-unpublished":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("doomed", "Doomed", parent: root, site: "main"));
                (await host.Authoring.PostJson($"entries/{entry}/unpublish")).Expect(HttpStatusCode.OK);
                break;
            case "second-site":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("docs", "Docs", site: "docs"));
                break;
            case "move-and-visibility":
            case "move-and-visibility-and-unpublish":
            case "move-and-visibility-and-delete":
            case "move-delete-unpublished":
                left = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("left", "Left", parent: root, site: "main"));
                right = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("right", "Right", parent: root, site: "main"));
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", parent: left, site: "main"));
                if (shape == "move-delete-unpublished")
                {
                    (await host.Authoring.PostJson($"entries/{entry}/unpublish")).Expect(HttpStatusCode.OK);
                }
                break;
            case "end-delete-unpublished-locale":
            case "end-unpublish-unpublished-locale":
                entry = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
                (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } }))
                    .Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
                (await host.Authoring.PostJson($"entries/{entry}/unpublish", new JsonObject { ["locales"] = new JsonArray("nb") })).Expect(HttpStatusCode.OK);
                await SetUntilAsync(host, entry, until.AddHours(1), "nb");
                break;
            case "visibility-and-delete":
            case "visibility-and-unpublish":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("visible", "Visible", parent: root, site: "main"));
                break;
            case "visibility-set-on-unpublished":
            case "move-set-on-unpublished":
                left = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("left", "Left", parent: root, site: "main"));
                right = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("right", "Right", parent: root, site: "main"));
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("child", "Child", parent: left, site: "main"));
                (await host.Authoring.PostJson($"entries/{entry}/unpublish")).Expect(HttpStatusCode.OK);
                break;
            case "end-delete-entry":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("ending", "Ending", parent: root, site: "main"));
                await SetUntilAsync(host, entry, until);
                break;
            case "end-delete-published-locale":
                entry = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
                (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } }))
                    .Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
                await SetUntilAsync(host, entry, until);
                await SetUntilAsync(host, entry, until.AddHours(1), "nb");
                break;
            case "unpublish-locale":
            case "end-unpublish-locale":
                entry = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
                (await host.Authoring.PostJson($"entries/{entry}/locales", new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } }))
                    .Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{entry}/publish")).Expect(HttpStatusCode.OK);
                if (shape == "end-unpublish-locale")
                {
                    await SetUntilAsync(host, entry, until);
                    await SetUntilAsync(host, entry, until.AddHours(1), "nb");
                }
                break;
            case "end-clear-and-delete":
            case "end-clear-and-unpublish":
                entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("ending", "Ending", parent: root, site: "main"));
                await SetUntilAsync(host, entry, until);
                break;
            default:
                throw new InvalidOperationException(shape);
        }

        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = shape })).Id;
        var id = Guid.Parse(entry);
        if (shape is "deleted" or "deleted-after-unpublished" or "move-and-visibility-and-delete" or "move-delete-unpublished"
            or "end-delete-unpublished-locale" or "visibility-and-delete" or "end-delete-entry" or "end-delete-published-locale"
            or "end-clear-and-delete")
        {
            if (shape == "move-and-visibility-and-delete")
            {
                await host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right!)), Changeset = changeset });
                await host.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members", "staff"], Changeset = changeset });
            }
            else if (shape == "move-delete-unpublished")
            {
                await host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right!)), Changeset = changeset });
            }
            else if (shape == "visibility-and-delete")
            {
                await host.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members", "staff"], Changeset = changeset });
            }
            else if (shape == "end-clear-and-delete")
            {
                await host.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(id), Changeset = changeset });
            }
            await host.ExecuteAsync(new DeleteEntry { Entry = new EntryRef(id), Changeset = changeset });
        }
        else if (shape is "move-and-visibility" or "move-and-visibility-and-unpublish" or "visibility-and-unpublish" or "end-unpublish-unpublished-locale"
            or "visibility-set-on-unpublished" or "move-set-on-unpublished" or "unpublish-locale" or "end-unpublish-locale" or "end-clear-and-unpublish")
        {
            if (shape is "move-and-visibility" or "move-and-visibility-and-unpublish" or "move-set-on-unpublished")
            {
                await host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(id), Parent = new EntryRef(Guid.Parse(right!)), Changeset = changeset });
            }
            if (shape is "move-and-visibility" or "move-and-visibility-and-unpublish" or "visibility-and-unpublish" or "visibility-set-on-unpublished")
            {
                await host.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(id), Visibility = ["members", "staff"], Changeset = changeset });
            }
            if (shape == "end-clear-and-unpublish")
            {
                await host.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(id), Changeset = changeset });
            }
            if (shape == "unpublish-locale" || shape == "end-unpublish-locale")
            {
                await host.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(id), Locales = ["nb"], Changeset = changeset });
            }
            else if (shape is not ("move-and-visibility" or "visibility-set-on-unpublished" or "move-set-on-unpublished"))
            {
                await host.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(id), Changeset = changeset });
            }
        }
        else
        {
            await host.ExecuteAsync(new UnpublishEntry { Entry = new EntryRef(id), Changeset = changeset });
        }

        var (prepared, published) = await CompareAsync(host, changeset, id);
        Assert.Equal(published.Hash, prepared.Hash);
        Assert.Equal(published.State, prepared.State);
    }
}
