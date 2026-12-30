using System.Reflection;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Entries;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>One place decides a saved draft's carried-only mark: a draft left with no changed fields is not carried-only.</summary>
public sealed class EntryWritesCarriedOnlyTests
{
    private static readonly ContentSchema Schema = ContentSchema.Parse("""
        {
          "formatVersion": 1,
          "hash": "sha256:entry-writes-carried",
          "sites": [ { "id": "main", "locales": ["en"], "defaultLocale": "en", "urlStrategy": "localePrefix" } ],
          "types": [
            {
              "key": "form", "name": "Form", "kind": "entry", "localized": true, "titleField": "title", "route": null,
              "fields": [
                { "key": "title", "kind": "text", "format": null, "required": false, "nullable": true, "localized": true, "default": null, "constraints": {}, "builtIn": false }
              ]
            }
          ],
          "objects": []
        }
        """);

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static async Task<DraftRow?> SaveAsync(JsonObject view, bool carriedOnly)
    {
        var type = Schema.FindType("form")!;
        var entryId = Guid.NewGuid();
        var published = new VersionRow(Guid.NewGuid(), entryId, "en", 1, VersionRow.Published, new JsonObject { ["title"] = "Same" },
            null, Schema.Hash, [], null, Actor.System.ToRef(), Now);
        var part = new PartState(type.Variant,
            new PartRow(entryId, "en", published.Id, published.CreatedAt, published.CreatedAt, 1, new JsonObject(), Now, Now),
            null, published)
        {
            Layer = Guid.NewGuid(),
        };
        DraftRow? saved = null;
        var content = DispatchProxy.Create<IContentStore, RecordingStore>();
        ((RecordingStore)(object)content).OnSave = draft => saved = draft;
        var ctx = new OperationContext(CoreOperations.Descriptors[0], Actor.System, dryRun: false, TimeProvider.System,
            new TestSession(content), new SchemaRegistry(new ContentModel(Schema.Json, Schema.Hash, [], []), []),
            new DefaultChangesetPolicy(), new EmptyServices());
        await EntryWrites.SaveDraftAsync(ctx, part, view, null, 2, CancellationToken.None, autosave: false, carriedOnly: carriedOnly);
        return saved;
    }

    [Fact]
    public async Task A_saved_draft_with_no_changed_fields_clears_carried_only()
    {
        var saved = await SaveAsync(new JsonObject { ["title"] = "Same" }, carriedOnly: true);

        Assert.NotNull(saved);
        Assert.Empty(saved!.ChangedFields);
        Assert.False(saved.CarriedOnly);
    }

    [Fact]
    public async Task A_saved_draft_with_changes_keeps_carried_only_when_the_caller_sets_it()
    {
        var saved = await SaveAsync(new JsonObject { ["title"] = "Different" }, carriedOnly: true);

        Assert.NotNull(saved);
        Assert.Contains("title", saved!.ChangedFields);
        Assert.True(saved.CarriedOnly);
        var ordinary = await SaveAsync(new JsonObject { ["title"] = "Different" }, carriedOnly: false);
        Assert.False(ordinary!.CarriedOnly);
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

    private class RecordingStore : DispatchProxy
    {
        public Action<DraftRow>? OnSave { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IContentStore.SaveDraftAsync))
            {
                OnSave?.Invoke((DraftRow)args![0]!);
                return default(ValueTask);
            }
            if (targetMethod?.Name is nameof(IContentStore.ReplaceDraftReferencesAsync) or nameof(IContentStore.RecordBesideAsync))
            {
                return default(ValueTask);
            }
            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
