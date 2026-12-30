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
    [InlineData("root")]
    [InlineData("without-place")]
    [InlineData("visibility-combined")]
    [InlineData("end-on-entry")]
    [InlineData("end-on-published-locale")]
    [InlineData("end-on-unpublished-locale")]
    [InlineData("deleted-after-unpublished")]
    [InlineData("second-site")]
    [InlineData("move-and-visibility")]
    [InlineData("move-and-visibility-and-unpublish")]
    [InlineData("move-and-visibility-and-delete")]
    [InlineData("move-delete-live")]
    [InlineData("move-delete-unpublished")]
    [InlineData("move-delete-invariant-only")]
    [InlineData("move-delete-invariant-only-root")]
    [InlineData("move-delete-root-drafted")]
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
        var until = host.Clock.GetUtcNow().AddHours(4);
        string? left = null;
        string? right = null;

        Guid Id(string entry) => Guid.Parse(entry);
        Task UnpublishAsync(string entry, Guid? changeset = null, params string[]? locales) =>
            host.ExecuteAsync(new UnpublishEntry
            {
                Entry = new EntryRef(Id(entry)),
                Changeset = changeset,
                Locales = locales is { Length: > 0 } ? locales : null,
            });
        Task DeleteAsync(string entry, Guid changeset) =>
            host.ExecuteAsync(new DeleteEntry { Entry = new EntryRef(Id(entry)), Changeset = changeset });
        Task MoveAsync(string entry, string parent, Guid? changeset = null) =>
            host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(Id(entry)), Parent = new EntryRef(Id(parent)), Changeset = changeset });
        Task VisibilityAsync(string entry, Guid? changeset = null) =>
            host.ExecuteAsync(new SetEntryVisibility { Entry = new EntryRef(Id(entry)), Visibility = ["members", "staff"], Changeset = changeset });
        Task UntilAsync(string entry, DateTimeOffset time, params string[]? locales) =>
            host.ExecuteAsync(new SetPublishUntil
            {
                Entry = new EntryRef(Id(entry)),
                PublishUntil = time,
                Locales = locales is { Length: > 0 } ? locales : null,
                Changeset = null,
            });
        Task ClearUntilAsync(string entry, Guid changeset) =>
            host.ExecuteAsync(new SetPublishUntil { Entry = new EntryRef(Id(entry)), Changeset = changeset });

        async Task<string> PageAsync(string slug, string? parent = null, string? site = "main")
        {
            var entry = await Entries.CreateAndPublishAsync(host, Entries.LandingPage(slug, "Heading " + slug, site: site, parent: parent));
            return entry;
        }
        var root = await PageAsync("home");
        async Task<string> LeftAsync() => left ??= await PageAsync("left", root);
        async Task<string> RightAsync() => right ??= await PageAsync("right", root);
        async Task<string> AuthorAsync(bool withNb = false)
        {
            var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari", "Bio"));
            if (withNb)
            {
                (await host.Authoring.PostJson($"entries/{author}/locales",
                    new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["bio"] = "Norsk" } })).Expect(HttpStatusCode.Created);
                (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
            }
            return author;
        }
        async Task<string> DocsArticleAsync(string slug, string author, string? parent = null) =>
            await Entries.CreateAndPublishAsync(host, Entries.Article(slug, "Heading " + slug, author, parent: parent));
        async Task<string> InvariantOnlyArticleAsync(bool atRoot)
        {
            var author = await AuthorAsync();
            var docsRoot = await DocsArticleAsync("home", author);
            var docsLeft = await DocsArticleAsync("left", author, docsRoot);
            right = await DocsArticleAsync("right", author, docsRoot);
            var page = await DocsArticleAsync("child", author, docsLeft);
            await UnpublishAsync(page, locales: ["en"]);
            if (atRoot)
            {
                await UnpublishAsync(right);
                await UnpublishAsync(docsLeft);
                await UnpublishAsync(docsRoot);
                await host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(Id(page)), Root = true });
            }
            return page;
        }
        async Task<string> RootDraftedAsync()
        {
            var under = await LeftAsync();
            right = await RightAsync();
            var page = await PageAsync("child", under);
            await UnpublishAsync(page);
            await UnpublishAsync(right);
            await UnpublishAsync(under);
            await UnpublishAsync(root);
            await host.ExecuteAsync(new MoveEntry { Entry = new EntryRef(Id(page)), Root = true });
            return page;
        }

        async Task<string> WithVisibilityAsync(string slug, bool parent)
        {
            var entry = await PageAsync(slug, parent ? root : null);
            await VisibilityAsync(entry);
            return entry;
        }
        async Task<string> WithUntilAsync(string slug, bool parent, bool nb = false)
        {
            var entry = nb ? await AuthorAsync(withNb: true) : await PageAsync(slug, parent ? root : null);
            await UntilAsync(entry, until);
            if (nb)
            {
                await UntilAsync(entry, until.AddHours(1), "nb");
            }
            return entry;
        }
        async Task<string> WithUnpublishedNbUntilAsync()
        {
            var author = await AuthorAsync(withNb: true);
            await UnpublishAsync(author, locales: ["nb"]);
            await UntilAsync(author, until.AddHours(1), "nb");
            return author;
        }
        async Task<string> ChildAsync()
        {
            var parent = await LeftAsync();
            _ = await RightAsync();
            return await PageAsync("child", parent);
        }
        async Task<string> UnpublishedChildAsync()
        {
            var entry = await ChildAsync();
            await UnpublishAsync(entry);
            return entry;
        }

        async Task MoveAndVisibilityAsync(string entry, Guid? changeset, bool move, bool visibility)
        {
            if (move)
            {
                await MoveAsync(entry, right!, changeset);
            }
            if (visibility)
            {
                await VisibilityAsync(entry, changeset);
            }
        }

        var cases = new Dictionary<string, (Func<Task<string>> SetUp, Func<string, Guid, Task> Change)>
        {
            ["root"] = (() => Task.FromResult(root), (e, cs) => UnpublishAsync(e, cs)),
            ["without-place"] = (() => AuthorAsync(), (e, cs) => UnpublishAsync(e, cs)),
            ["visibility-combined"] = (() => WithVisibilityAsync("both", true), (e, cs) => UnpublishAsync(e, cs)),
            ["end-on-entry"] = (() => WithUntilAsync("ending", true), (e, cs) => UnpublishAsync(e, cs)),
            ["end-on-published-locale"] = (() => WithUntilAsync("", false, nb: true), (e, cs) => UnpublishAsync(e, cs)),
            ["end-on-unpublished-locale"] = (WithUnpublishedNbUntilAsync, (e, cs) => UnpublishAsync(e, cs)),
            ["deleted-after-unpublished"] = (UnpublishedChildAsync, DeleteAsync),
            ["second-site"] = (() => PageAsync("docs", site: "docs"), (e, cs) => UnpublishAsync(e, cs)),
            ["move-and-visibility"] = (ChildAsync, (e, cs) => MoveAndVisibilityAsync(e, cs, move: true, visibility: true)),
            ["move-and-visibility-and-unpublish"] = (ChildAsync, async (e, cs) =>
            {
                await MoveAndVisibilityAsync(e, cs, move: true, visibility: true);
                await UnpublishAsync(e, cs);
            }),
            ["move-and-visibility-and-delete"] = (ChildAsync, async (e, cs) =>
            {
                await MoveAndVisibilityAsync(e, cs, move: true, visibility: true);
                await DeleteAsync(e, cs);
            }),
            ["move-delete-live"] = (ChildAsync, async (e, cs) =>
            {
                await MoveAsync(e, right!, cs);
                await DeleteAsync(e, cs);
            }),
            ["move-delete-unpublished"] = (UnpublishedChildAsync, async (e, cs) =>
            {
                await MoveAsync(e, right!, cs);
                await DeleteAsync(e, cs);
            }),
            ["move-delete-invariant-only"] = (() => InvariantOnlyArticleAsync(atRoot: false), async (e, cs) =>
            {
                await MoveAsync(e, right!, cs);
                await DeleteAsync(e, cs);
            }),
            ["move-delete-invariant-only-root"] = (() => InvariantOnlyArticleAsync(atRoot: true), async (e, cs) =>
            {
                await MoveAsync(e, right!, cs);
                await DeleteAsync(e, cs);
            }),
            ["move-delete-root-drafted"] = (RootDraftedAsync, async (e, cs) =>
            {
                await MoveAsync(e, right!, cs);
                await DeleteAsync(e, cs);
            }),
            ["end-delete-unpublished-locale"] = (WithUnpublishedNbUntilAsync, DeleteAsync),
            ["end-unpublish-unpublished-locale"] = (WithUnpublishedNbUntilAsync, (e, cs) => UnpublishAsync(e, cs)),
            ["visibility-and-delete"] = (() => PageAsync("visible", root), async (e, cs) =>
            {
                await VisibilityAsync(e, cs);
                await DeleteAsync(e, cs);
            }),
            ["visibility-and-unpublish"] = (() => PageAsync("visible", root), async (e, cs) =>
            {
                await VisibilityAsync(e, cs);
                await UnpublishAsync(e, cs);
            }),
            ["visibility-set-on-unpublished"] = (UnpublishedChildAsync, (e, cs) => VisibilityAsync(e, cs)),
            ["move-set-on-unpublished"] = (UnpublishedChildAsync, (e, cs) => MoveAsync(e, right!, cs)),
            ["end-delete-entry"] = (() => WithUntilAsync("ending", true), DeleteAsync),
            ["end-delete-published-locale"] = (() => WithUntilAsync("", false, nb: true), DeleteAsync),
            ["unpublish-locale"] = (() => AuthorAsync(withNb: true), (e, cs) => UnpublishAsync(e, cs, "nb")),
            ["end-unpublish-locale"] = (() => WithUntilAsync("", false, nb: true), (e, cs) => UnpublishAsync(e, cs, "nb")),
            ["end-clear-and-delete"] = (() => WithUntilAsync("ending", true), async (e, cs) =>
            {
                await ClearUntilAsync(e, cs);
                await DeleteAsync(e, cs);
            }),
            ["end-clear-and-unpublish"] = (() => WithUntilAsync("ending", true), async (e, cs) =>
            {
                await ClearUntilAsync(e, cs);
                await UnpublishAsync(e, cs);
            }),
        };

        var (setUp, change) = cases[shape];
        var entry = await setUp();
        var id = Guid.Parse(entry);
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = shape })).Id;
        await change(entry, changeset);

        var (prepared, published) = await CompareAsync(host, changeset, id);
        Assert.Equal(published.Hash, prepared.Hash);
        Assert.Equal(published.State, prepared.State);
    }
}
