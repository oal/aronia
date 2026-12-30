using System.Reflection;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>
/// The seam between draft projection and storage: direct reads for one entry, one shared cache for a batch, and the
/// writes and locks that keep what the cache holds current.
/// </summary>
public sealed class DraftProjectionAccessTests
{
    private static readonly Guid First = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Second = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string NoteManifest = """
        {
          "formatVersion": 1,
          "hash": "sha256:notes",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "singleLocale" } ],
          "types": [
            {
              "key": "note", "name": "Note", "kind": "entry", "localized": false, "titleField": "heading",
              "fields": [
                { "key": "heading", "kind": "text", "format": null, "required": true, "nullable": false, "localized": false, "default": null, "constraints": {}, "builtIn": false }
              ]
            }
          ]
        }
        """;

    [Fact]
    public async Task A_single_entry_batch_reads_directly_without_deferring_or_caching()
    {
        var (ctx, store) = NewContext();
        store.Entry = Entry(First, revision: 1);

        var opened = await ctx.DraftProjection.OpenBatchAsync(ctx, [First], new Dictionary<Guid, EntryInputs>(), [], [], [], Ct);
        Assert.False(opened);
        Assert.Empty(store.DeferCalls);

        var first = await ctx.DraftProjection.GetEntryAsync(ctx, First, Ct);
        store.Entry = Entry(First, revision: 2);
        var second = await ctx.DraftProjection.GetEntryAsync(ctx, First, Ct);

        Assert.Equal(1, first!.Revision);
        Assert.Equal(2, second!.Revision);
        Assert.Equal(2, store.Counts[nameof(IContentStore.GetEntryAsync)]);
    }

    [Fact]
    public async Task A_batch_reads_once_and_its_writes_keep_the_cache_current()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        var other = Guid.NewGuid();
        store.Entry = Entry(First, revision: 1);
        store.DraftRows.Add(new DraftRouteRow(layer, "main", "en", "/old", First, RouteRow.Canonical, Now));
        store.DraftRows.Add(new DraftRouteRow(other, "main", "en", "/keep", First, RouteRow.Canonical, Now));
        var decided = new HashSet<Guid> { layer };

        Assert.True(await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], decided, Ct));
        Assert.Equal([true], store.DeferCalls);

        Assert.Equal(1, (await ctx.DraftProjection.GetEntryAsync(ctx, First, Ct))!.Revision);
        store.Entry = Entry(First, revision: 2);
        Assert.Equal(1, (await ctx.DraftProjection.GetEntryAsync(ctx, First, Ct))!.Revision);
        Assert.Equal(1, store.Counts[nameof(IContentStore.GetEntryAsync)]);

        Assert.Equal("/old", await ctx.DraftProjection.GetDraftRouteAsync(ctx, layer, "main", "en", First, Ct));
        Assert.Equal("/keep", await ctx.DraftProjection.GetDraftRouteAsync(ctx, other, "main", "en", First, Ct));
        store.DraftRows.RemoveAll(row => row.LayerId == layer);
        store.DraftRows.Add(new DraftRouteRow(layer, "main", "en", "/new", First, RouteRow.Canonical, Now));
        store.DraftRows.RemoveAll(row => row.LayerId == other);
        store.DraftRows.Add(new DraftRouteRow(other, "main", "en", "/changed", First, RouteRow.Canonical, Now));

        await ctx.DraftProjection.DeleteDraftDocumentsAsync(ctx, First, [other], Ct);

        Assert.Equal("/new", await ctx.DraftProjection.GetDraftRouteAsync(ctx, layer, "main", "en", First, Ct));
        Assert.Equal("/keep", await ctx.DraftProjection.GetDraftRouteAsync(ctx, other, "main", "en", First, Ct));
    }

    [Fact]
    public async Task Replacing_draft_documents_invalidates_the_entrys_cached_draft_routes()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        store.DraftRows.Add(new DraftRouteRow(layer, "main", "en", "/old", First, RouteRow.Canonical, Now));
        await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], [layer], Ct);
        Assert.Equal("/old", await ctx.DraftProjection.GetDraftRouteAsync(ctx, layer, "main", "en", First, Ct));

        store.DraftRows.Clear();
        store.DraftRows.Add(new DraftRouteRow(layer, "main", "en", "/new", First, RouteRow.Canonical, Now));
        var loaded = EntryLoader.Load(ctx, new EntryInputs(Entry(First, 1), [Part(First)], [], [], [], null, []), null);
        await ctx.DraftProjection.ReplaceDraftDocumentsAsync(ctx, layer, loaded, [], [], 1, Ct);

        Assert.Equal("/new", await ctx.DraftProjection.GetDraftRouteAsync(ctx, layer, "main", "en", First, Ct));
    }

    [Fact]
    public async Task Layer_mount_writes_update_the_batch_cache()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        var page = Guid.NewGuid();
        store.MountRows.Add(new DraftRouteRow(layer, "main", "en", "/a", page, RouteRow.Mount, Now) { AnchorKey = "mount:settings.page" });
        await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], [layer], Ct);
        Assert.Equal("/a", (await ctx.DraftProjection.GetLayerMountAsync(ctx, layer, "main", "en", "mount:settings.page", Ct))!.Path);
        var reads = store.Counts[nameof(IContentStore.GetLayerMountsAsync)];

        await ctx.DraftProjection.SetLayerMountAsync(ctx, layer, "main", "en", "mount:settings.page", page, "/b", Now, Ct);
        Assert.Equal("/b", (await ctx.DraftProjection.GetLayerMountAsync(ctx, layer, "main", "en", "mount:settings.page", Ct))!.Path);
        Assert.Equal(reads, store.Counts[nameof(IContentStore.GetLayerMountsAsync)]);

        await ctx.DraftProjection.SetLayerMountAsync(ctx, layer, "main", "en", "mount:settings.page", null, null, Now, Ct);
        Assert.Null(await ctx.DraftProjection.GetLayerMountAsync(ctx, layer, "main", "en", "mount:settings.page", Ct));
    }

    [Fact]
    public async Task Saving_derived_routes_updates_the_batch_cache()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        var old = new DraftRouteRow(layer, "main", "en", "/old", Second, RouteRow.Canonical, Now) { DerivedFrom = First };
        var written = old with { Path = "/new" };
        store.DerivedRows.Add(old);
        await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], [layer], Ct);
        Assert.Equal("/old", Assert.Single(await ctx.DraftProjection.GetDerivedDraftRoutesAsync(ctx, [layer], [First], Ct)).Path);

        await ctx.DraftProjection.SaveDerivedDraftRoutesAsync(ctx, [old], [written], Ct);

        Assert.Equal("/new", Assert.Single(await ctx.DraftProjection.GetDerivedDraftRoutesAsync(ctx, [layer], [First], Ct)).Path);
    }

    [Fact]
    public async Task Taking_a_new_draft_routes_lock_discards_cached_reads_that_may_be_stale()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        store.Entry = Entry(First, revision: 1);
        var decided = new HashSet<Guid> { layer };
        await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], decided, Ct);
        var seam = ctx.DraftProjection;
        Assert.False(seam.NeedsDraftRoutesLock(ctx, layer));
        Assert.True(seam.NeedsDraftRoutesLock(ctx, fresh));
        Assert.Equal(1, (await seam.GetEntryAsync(ctx, First, Ct))!.Revision);

        // Another transaction commits while this batch waits for the lock.
        store.Entry = Entry(First, revision: 2);
        await seam.TakeDraftRoutesLockAsync(ctx, fresh, exclusive: false, Ct);

        Assert.Same(seam, ctx.DraftProjection);
        Assert.Equal(2, (await seam.GetEntryAsync(ctx, First, Ct))!.Revision);
        Assert.Equal(2, store.Counts[nameof(IContentStore.GetEntryAsync)]);
        Assert.False(seam.NeedsDraftRoutesLock(ctx, layer));
        Assert.False(seam.NeedsDraftRoutesLock(ctx, fresh));

        // A lock already held was not newly taken: reads cached before it stay cached.
        store.LockTakenResult = false;
        store.Entry = Entry(First, revision: 3);
        await seam.TakeDraftRoutesLockAsync(ctx, Guid.NewGuid(), exclusive: false, Ct);
        Assert.Equal(2, (await seam.GetEntryAsync(ctx, First, Ct))!.Revision);
        Assert.Equal(2, store.Counts[nameof(IContentStore.GetEntryAsync)]);
    }

    [Fact]
    public async Task A_single_entry_batch_on_an_active_cache_keeps_that_cache()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        store.Entry = Entry(First, revision: 1);
        var decided = new HashSet<Guid> { layer };
        Assert.True(await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], decided, Ct));
        var seam = ctx.DraftProjection;
        Assert.Equal(1, (await seam.GetEntryAsync(ctx, First, Ct))!.Revision);
        store.Entry = Entry(First, revision: 2);

        Assert.False(await seam.OpenBatchAsync(ctx, [First], new Dictionary<Guid, EntryInputs>(), [], [], new HashSet<Guid>(), Ct));

        Assert.Same(seam, ctx.DraftProjection);
        Assert.Equal([true], store.DeferCalls);
        Assert.Equal(1, (await seam.GetEntryAsync(ctx, First, Ct))!.Revision);
    }

    [Fact]
    public async Task A_batch_caches_loaded_entries_anchors_and_singletons()
    {
        var (ctx, store) = NewContext(page: false);
        store.Entry = Entry(First, revision: 1, type: "note");
        store.Parts[First] = [Part(First)];
        store.AnchorRows.Add(new RouteRow("main", "en", "/a", First, RouteRow.Canonical, Now));
        store.Singleton = Second;
        Assert.True(await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [], [], Ct));
        var seam = ctx.DraftProjection;

        var loaded = await seam.LoadEntryAsync(ctx, First, null, Ct);
        var anchors = await seam.GetAnchorsAsync(ctx, "main", Ct);
        var singleton = await seam.FindSingletonAsync(ctx, "note", "main", "", Ct);
        store.Parts[First] = [Part(First, revision: 2)];
        store.AnchorRows.Add(new RouteRow("main", "en", "/b", Second, RouteRow.Canonical, Now));
        store.Singleton = Guid.NewGuid();

        Assert.Same(loaded, await seam.LoadEntryAsync(ctx, First, null, Ct));
        Assert.Single(await seam.GetAnchorsAsync(ctx, "main", Ct));
        Assert.Equal(Second, await seam.FindSingletonAsync(ctx, "note", "main", "", Ct));
        Assert.Equal(1, loaded.Invariant.Part.Revision);
        Assert.Equal("/a", Assert.Single(anchors).Path);
        Assert.Equal(Second, singleton);
        Assert.Equal(1, store.Counts[nameof(IContentStore.GetPartsAsync)]);
        Assert.Equal(1, store.Counts[nameof(IContentStore.GetAnchorsAsync)]);
        Assert.Equal(1, store.Counts[nameof(IContentStore.FindSingletonAsync)]);
    }

    [Fact]
    public async Task Bulk_published_routes_layered_draft_routes_and_mounts_are_cached_in_a_batch()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        var key = "mount:settings.page";
        store.PublishedRoutes[First] = [new RouteRow("main", "en", "/first", First, RouteRow.Canonical, Now)];
        store.PublishedRoutes[Second] = [new RouteRow("main", "en", "/second", Second, RouteRow.Canonical, Now)];
        store.DraftRows.Add(new DraftRouteRow(layer, "main", "en", "/draft-first", First, RouteRow.Canonical, Now));
        store.DraftRows.Add(new DraftRouteRow(layer, "main", "en", "/draft-second", Second, RouteRow.Canonical, Now));
        store.MountRows.Add(new DraftRouteRow(layer, "main", "en", "/mounted", Second, RouteRow.Mount, Now) { AnchorKey = key });
        // A route in another layer, outside the batch's layer list.
        var other = Guid.NewGuid();
        store.DraftRows.Add(new DraftRouteRow(other, "main", "en", "/other", First, RouteRow.Canonical, Now));
        Assert.True(await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [layer], [layer], Ct));
        var seam = ctx.DraftProjection;

        var published = await seam.GetPublishedRoutesAsync(ctx, [First, Second], Ct);
        var allRoutes = await seam.GetEntryDraftRoutesAsync(ctx, null, [First], Ct);
        var mounts = await seam.GetLayerMountsAsync(ctx, [key], Ct);
        Assert.Equal("/first", Assert.Single(published[First]).Path);
        store.PublishedRoutes[First].Add(new RouteRow("main", "en", "/extra", First, RouteRow.Canonical, Now));
        store.DraftRows.Add(new DraftRouteRow(Guid.NewGuid(), "main", "en", "/extra-layer", First, RouteRow.Canonical, Now));
        store.MountRows.Add(new DraftRouteRow(Guid.NewGuid(), "main", "en", "/extra-mount", First, RouteRow.Mount, Now) { AnchorKey = key });

        Assert.Equal("/first", Assert.Single((await seam.GetPublishedRoutesAsync(ctx, [First, Second], Ct))[First]).Path);
        Assert.Equal("/second", Assert.Single((await seam.GetPublishedRoutesAsync(ctx, [First, Second], Ct))[Second]).Path);
        Assert.Equal(2, (await seam.GetEntryDraftRoutesAsync(ctx, null, [First], Ct)).Count);
        Assert.Equal(["/draft-first", "/other"], allRoutes.Select(r => r.Path).OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal("/mounted", Assert.Single(await seam.GetLayerMountsAsync(ctx, [key], Ct)).Path);
        Assert.Equal("/mounted", Assert.Single(mounts).Path);
    }

    [Fact]
    public async Task Direct_lock_taking_marks_the_layer_decided()
    {
        var (ctx, store) = NewContext();
        var layer = Guid.NewGuid();
        var decided = new HashSet<Guid>();
        ctx.DraftRouteLocksDecided = decided;

        Assert.True(ctx.DraftProjection.NeedsDraftRoutesLock(ctx, layer));
        await ctx.DraftProjection.TakeDraftRoutesLockAsync(ctx, layer, exclusive: true, Ct);

        Assert.False(ctx.DraftProjection.NeedsDraftRoutesLock(ctx, layer));
        Assert.Contains(layer, decided);
        var call = Assert.Single(store.LockLayerCalls);
        Assert.Equal([layer], call.Exclusive);
        Assert.Empty(call.Shared);
    }

    [Fact]
    public async Task RefreshAsync_opens_a_batch_for_two_entries_and_restores_the_context_after()
    {
        var (ctx, store) = NewContext(page: false);
        store.Inputs[First] = Inputs(First);
        store.Inputs[Second] = Inputs(Second);
        var previousDecided = new HashSet<Guid> { Guid.NewGuid() };
        ctx.DraftRouteLocksDecided = previousDecided;
        var direct = ctx.DraftProjection;

        await DraftProjection.RefreshAsync(ctx, [First, Second], Ct);

        Assert.Same(direct, ctx.DraftProjection);
        Assert.Same(previousDecided, ctx.DraftRouteLocksDecided);
        Assert.Equal([true], store.DeferCalls);
        Assert.Equal(1, store.Counts[nameof(IContentStore.FlushWritesAsync)]);
        Assert.Equal(2, store.Counts[nameof(IContentStore.DeleteDraftDocumentsAsync)]);
        Assert.Equal(1, store.Counts[nameof(IContentStore.GetEntryRoutesAsync)]);
    }

    [Fact]
    public async Task RefreshAsync_for_one_entry_keeps_the_direct_path_without_deferring()
    {
        var (ctx, store) = NewContext(page: false);
        store.Inputs[First] = Inputs(First);
        var direct = ctx.DraftProjection;

        await DraftProjection.RefreshAsync(ctx, First, Ct);

        Assert.Same(direct, ctx.DraftProjection);
        Assert.Null(ctx.DraftRouteLocksDecided);
        Assert.Empty(store.DeferCalls);
        Assert.Equal(0, store.Counts.GetValueOrDefault(nameof(IContentStore.FlushWritesAsync)));
        Assert.Equal(0, store.Counts.GetValueOrDefault(nameof(IContentStore.GetEntryRoutesAsync)));
    }

    [Fact]
    public async Task RefreshAsync_restores_an_outer_batch_cache_after_a_single_entry_refresh()
    {
        var (ctx, store) = NewContext(page: false);
        store.Inputs[First] = Inputs(First);
        store.Entry = Entry(First, revision: 1, type: "note");
        Assert.True(await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [], [], Ct));
        var outer = ctx.DraftProjection;
        var outerDecided = ctx.DraftRouteLocksDecided;
        Assert.Equal(1, (await outer.GetEntryAsync(ctx, First, Ct))!.Revision);

        await DraftProjection.RefreshAsync(ctx, First, Ct);

        Assert.Same(outer, ctx.DraftProjection);
        Assert.Same(outerDecided, ctx.DraftRouteLocksDecided);
        store.Entry = Entry(First, revision: 2, type: "note");
        Assert.Equal(1, (await outer.GetEntryAsync(ctx, First, Ct))!.Revision);
    }

    [Fact]
    public async Task RefreshAsync_failure_while_opening_a_batch_restores_the_context()
    {
        var (ctx, store) = NewContext(page: false);
        store.Inputs[First] = Inputs(First);
        store.Inputs[Second] = Inputs(Second);
        store.ThrowOnRoutes = true;
        var previousDecided = new HashSet<Guid> { Guid.NewGuid() };
        ctx.DraftRouteLocksDecided = previousDecided;
        var direct = ctx.DraftProjection;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await DraftProjection.RefreshAsync(ctx, [First, Second], Ct));

        Assert.Same(direct, ctx.DraftProjection);
        Assert.Same(previousDecided, ctx.DraftRouteLocksDecided);
        Assert.Equal([true, false], store.DeferCalls);
        Assert.Equal(0, store.Counts.GetValueOrDefault(nameof(IContentStore.FlushWritesAsync)));
    }

    [Fact]
    public async Task RefreshAsync_failure_after_opening_a_batch_restores_the_context_and_stops_deferring()
    {
        var (ctx, store) = NewContext(page: false);
        store.Inputs[First] = Inputs(First);
        store.Inputs[Second] = Inputs(Second);
        store.ThrowOnDelete = true;
        var previousDecided = new HashSet<Guid> { Guid.NewGuid() };
        ctx.DraftRouteLocksDecided = previousDecided;
        var direct = ctx.DraftProjection;

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await DraftProjection.RefreshAsync(ctx, [First, Second], Ct));

        Assert.Same(direct, ctx.DraftProjection);
        Assert.Same(previousDecided, ctx.DraftRouteLocksDecided);
        Assert.Equal([true, false], store.DeferCalls);
        Assert.Equal(0, store.Counts.GetValueOrDefault(nameof(IContentStore.FlushWritesAsync)));
    }

    [Fact]
    public async Task A_batch_that_fails_to_initialize_restores_direct_reads_and_stops_deferring()
    {
        var (ctx, store) = NewContext();
        store.ThrowOnRoutes = true;
        store.Entry = Entry(First, revision: 1);
        var direct = ctx.DraftProjection;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ctx.DraftProjection.OpenBatchAsync(ctx, [First, Second], new Dictionary<Guid, EntryInputs>(), [], [], [], Ct));

        Assert.Same(direct, ctx.DraftProjection);
        Assert.Null(ctx.DraftRouteLocksDecided);
        Assert.Equal([true, false], store.DeferCalls);
        await ctx.DraftProjection.GetEntryAsync(ctx, First, Ct);
        store.Entry = Entry(First, revision: 2);
        Assert.Equal(2, (await ctx.DraftProjection.GetEntryAsync(ctx, First, Ct))!.Revision);
        Assert.Equal(2, store.Counts[nameof(IContentStore.GetEntryAsync)]);
    }

    private static (OperationContext Context, LocalStore Store) NewContext(bool page = true)
    {
        var content = DispatchProxy.Create<IContentStore, LocalStore>();
        var store = (LocalStore)(object)content;
        var manifest = page ? TestSchemas.Manifest : NoteManifest;
        var model = new ContentModel(manifest, "sha256:test", [], []);
        var context = new OperationContext(CoreOperations.Descriptors[0], Actor.System, dryRun: false, TimeProvider.System,
            new TestSession(content), new SchemaRegistry(model, []), new DefaultChangesetPolicy(), new EmptyServices());
        return (context, store);
    }

    private static EntryRow Entry(Guid id, long revision, string type = "article") => new(id, type, "main", "active", Now, Actor.System.ToRef(), revision);

    private static PartRow Part(Guid entry, long revision = 1) => new(entry, PartRow.Invariant, null, null, null, revision, new JsonObject(), Now, Now);

    private static EntryInputs Inputs(Guid id)
    {
        var entry = Entry(id, 1, "note");
        return new EntryInputs(entry, [Part(id)], [], [], [], null, []);
    }

    private sealed class TestSession(IContentStore content) : IStorageSession
    {
        public IContentStore Content => content;
        public ISchemaStore Schema => throw new NotSupportedException();
        public IEventStore Events => throw new NotSupportedException();
        public IOperationStore Operations => throw new NotSupportedException();
        public IPlatformStore Platform => throw new NotSupportedException();
        public IIdentityStore Identity => throw new NotSupportedException();
        public IStatisticsStore Statistics => throw new NotSupportedException();
        public ValueTask CommitAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask RollbackAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    /// <summary>A local content store adapter for the seam tests: the rows they seed and the calls they count.</summary>
    private class LocalStore : DispatchProxy
    {
        public EntryRow? Entry { get; set; }
        public Dictionary<Guid, List<PartRow>> Parts { get; } = [];
        public Dictionary<Guid, EntryInputs> Inputs { get; } = [];
        public Dictionary<Guid, List<RouteRow>> PublishedRoutes { get; } = [];
        public List<RouteRow> AnchorRows { get; } = [];
        public Guid? Singleton { get; set; }
        public List<DraftRouteRow> DraftRows { get; } = [];
        public List<DraftRouteRow> DerivedRows { get; } = [];
        public List<DraftRouteRow> MountRows { get; } = [];
        public Dictionary<string, int> Counts { get; } = [];
        public List<bool> DeferCalls { get; } = [];
        public List<(IReadOnlyCollection<Guid> Exclusive, IReadOnlyCollection<Guid> Shared)> LockLayerCalls { get; } = [];
        public bool LockTakenResult { get; set; } = true;
        public bool ThrowOnRoutes { get; set; }
        public bool ThrowOnDelete { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            Counts[name] = Counts.GetValueOrDefault(name) + 1;
            switch (name)
            {
                case nameof(IContentStore.DeferWrites):
                    DeferCalls.Add((bool)args![0]!);
                    return null;
                case nameof(IContentStore.GetEntryAsync):
                    return ValueTask.FromResult(Entry);
                case nameof(IContentStore.GetEntryInputsAsync):
                {
                    var ids = ((IEnumerable<Guid>)args![0]!).ToHashSet();
                    IReadOnlyDictionary<Guid, EntryInputs> inputs = ids.Where(Inputs.ContainsKey).ToDictionary(id => id, id => Inputs[id]);
                    return ValueTask.FromResult(inputs);
                }
                case nameof(IContentStore.GetPartsAsync):
                {
                    var id = (Guid)args![0]!;
                    IReadOnlyList<PartRow> parts = Parts.GetValueOrDefault(id) ?? [];
                    return ValueTask.FromResult(parts);
                }
                case nameof(IContentStore.GetSharedDraftsAsync):
                    return ValueTask.FromResult<IReadOnlyList<DraftRow>>([]);
                case nameof(IContentStore.GetVersionsAsync):
                    return ValueTask.FromResult<IReadOnlyList<VersionRow>>([]);
                case nameof(IContentStore.GetLastVersionsAsync):
                    return ValueTask.FromResult<IReadOnlyList<VersionRow>>([]);
                case nameof(IContentStore.GetEntryRoutesAsync) when args![0] is Guid id:
                {
                    IReadOnlyList<RouteRow> rows = PublishedRoutes.GetValueOrDefault(id) ?? [];
                    return ValueTask.FromResult(rows);
                }
                case nameof(IContentStore.GetEntryRoutesAsync):
                {
                    if (ThrowOnRoutes)
                    {
                        throw new InvalidOperationException("The batch failed to initialize.");
                    }
                    var ids = ((IEnumerable<Guid>)args![0]!).Distinct().ToList();
                    return ValueTask.FromResult(ids.SelectMany(id => (PublishedRoutes.GetValueOrDefault(id) ?? []).Select(row => (Id: id, Row: row)))
                        .ToLookup(p => p.Id, p => p.Row));
                }
                case nameof(IContentStore.GetCanonicalRouteAsync):
                {
                    var siteId = (string)args![0]!;
                    var locale = (string)args[1]!;
                    var id = (Guid)args[2]!;
                    return ValueTask.FromResult((PublishedRoutes.GetValueOrDefault(id) ?? [])
                        .FirstOrDefault(r => r.Kind == RouteRow.Canonical && r.SiteId == siteId && r.Locale == locale));
                }
                case nameof(IContentStore.GetDraftRouteAsync):
                {
                    var layerId = (Guid)args![0]!;
                    var siteId = (string)args[1]!;
                    var locale = (string)args[2]!;
                    var entryId = (Guid)args[3]!;
                    var path = DraftRows.Where(r => r.LayerId == layerId && r.SiteId == siteId && r.Locale == locale && r.EntryId == entryId
                            && r.Kind == RouteRow.Canonical)
                        .OrderBy(r => r.DerivedFrom is not null).Select(r => r.Path).FirstOrDefault();
                    return ValueTask.FromResult(path);
                }
                case nameof(IContentStore.GetEntryDraftRoutesAsync):
                {
                    var layerId = (Guid?)args![0];
                    var entryIds = ((IEnumerable<Guid>)args[1]!).ToHashSet();
                    IReadOnlyList<DraftRouteRow> rows = [.. DraftRows.Where(r => (layerId is null || r.LayerId == layerId) && entryIds.Contains(r.EntryId))];
                    return ValueTask.FromResult(rows);
                }
                case nameof(IContentStore.GetDerivedDraftRoutesAsync):
                {
                    var layerIds = ((IEnumerable<Guid>)args![0]!).ToHashSet();
                    var froms = ((IEnumerable<Guid>)args[1]!).ToHashSet();
                    IReadOnlyList<DraftRouteRow> rows = [.. DerivedRows.Where(r => layerIds.Contains(r.LayerId) && r.DerivedFrom is { } from && froms.Contains(from))];
                    return ValueTask.FromResult(rows);
                }
                case nameof(IContentStore.GetDraftedChildrenAsync):
                    return ValueTask.FromResult<IReadOnlyList<(Guid Layer, Guid Entry, Guid Parent)>>([]);
                case nameof(IContentStore.GetAnchorsAsync):
                    return ValueTask.FromResult<IReadOnlyList<RouteRow>>([.. AnchorRows]);
                case nameof(IContentStore.FindSingletonAsync):
                    return ValueTask.FromResult(Singleton);
                case nameof(IContentStore.GetLayerMountAsync):
                {
                    var layerId = (Guid)args![0]!;
                    var siteId = (string)args[1]!;
                    var locale = (string)args[2]!;
                    var key = (string)args[3]!;
                    return ValueTask.FromResult(MountRows.FirstOrDefault(r => r.LayerId == layerId && r.SiteId == siteId && r.Locale == locale
                        && r.AnchorKey == key));
                }
                case nameof(IContentStore.GetLayerMountsAsync):
                {
                    var keys = ((IEnumerable<string>)args![0]!).ToHashSet(StringComparer.Ordinal);
                    IReadOnlyList<DraftRouteRow> rows = [.. MountRows.Where(r => r.AnchorKey is { } key && keys.Contains(key))
                        .OrderBy(r => r.LayerId).ThenBy(r => r.SiteId, StringComparer.Ordinal).ThenBy(r => r.Locale, StringComparer.Ordinal)
                        .ThenBy(r => r.AnchorKey, StringComparer.Ordinal)];
                    return ValueTask.FromResult(rows);
                }
                case nameof(IContentStore.ReplaceDraftDocumentsAsync):
                    return ValueTask.CompletedTask;
                case nameof(IContentStore.DeleteDraftDocumentsAsync):
                    if (ThrowOnDelete)
                    {
                        throw new InvalidOperationException("A projection failed.");
                    }
                    return ValueTask.CompletedTask;
                case nameof(IContentStore.SaveDerivedDraftRoutesAsync):
                {
                    var removed = ((IEnumerable<DraftRouteRow>)args![0]!).ToHashSet();
                    var written = ((IEnumerable<DraftRouteRow>)args[1]!).ToList();
                    DerivedRows.RemoveAll(removed.Contains);
                    DerivedRows.AddRange(written);
                    return ValueTask.CompletedTask;
                }
                case nameof(IContentStore.SetLayerMountAsync):
                {
                    var layerId = (Guid)args![0]!;
                    var siteId = (string)args[1]!;
                    var locale = (string)args[2]!;
                    var key = (string)args[3]!;
                    var pageId = (Guid?)args[4];
                    var path = (string?)args[5];
                    var now = (DateTimeOffset)args[6]!;
                    MountRows.RemoveAll(r => r.LayerId == layerId && r.SiteId == siteId && r.Locale == locale && r.AnchorKey == key);
                    if (pageId is { } page && path is not null)
                    {
                        MountRows.Add(new DraftRouteRow(layerId, siteId, locale, path, page, RouteRow.Mount, now) { AnchorKey = key });
                    }
                    return ValueTask.CompletedTask;
                }
                case nameof(IContentStore.LockDraftRoutesLayersAsync):
                    LockLayerCalls.Add((((IEnumerable<Guid>)args![0]!).ToList(), ((IEnumerable<Guid>)args[1]!).ToList()));
                    return ValueTask.FromResult(LockTakenResult);
                case nameof(IContentStore.FlushWritesAsync):
                    return ValueTask.CompletedTask;
                default:
                    throw new NotSupportedException($"The test adapter does not support {name}.");
            }
        }
    }
}
