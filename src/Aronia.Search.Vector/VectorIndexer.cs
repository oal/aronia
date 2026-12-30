using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Query;
using Aronia.Schema;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Search.Vector;

/// <summary>
/// Keeps <c>vector_chunks</c> in line with the published documents (docs/spec/10-platform.md#search), as the full-text
/// indexer keeps <c>search_documents</c>: an event consumer (<see cref="Consumer"/>) in the worker role that claims the
/// events after its cursor (in transaction order), embeds every entry they name (a changeset's publish names its
/// entries) and acknowledges. After <c>schema.applied</c> or <c>content.reset</c>, and when the index was made for another model or dimensions
/// (or never built), it builds everything. A chunk's embedding is looked up by its text's hash first, so text that didn't
/// change (a republish, a rebuild) costs no provider call; the provider gets batches of
/// <see cref="VectorSearchOptions.BatchSize"/> texts, at most <see cref="VectorSearchOptions.MaxRequestsPerMinute"/> a
/// minute. A failing provider fails the pass before the batch is acknowledged, so it is tried again on the next. Indexing
/// is idempotent. The provider never gets <c>[PersonalData]</c> (<see cref="EmbeddedFields"/>).
/// </summary>
public sealed partial class VectorIndexer
{
    /// <summary>The consumer's name in <c>consumers</c>.</summary>
    public const string Consumer = "search.vector";

    private const int EventBatch = 500;
    private const int DocumentPage = 100;
    private readonly SchemaRegistry _registry;
    private readonly VectorStore _store;
    private readonly VectorState _state;
    private readonly IEmbeddingGenerator<string, Embedding<float>> _generator;
    private readonly VectorSearchOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<VectorIndexer> _logger;
    private readonly EventConsumerLoop _loop;
    private readonly Queue<DateTimeOffset> _requests = new();
    private readonly byte[] _hashPrefix;

    public VectorIndexer(IStorage storage, SchemaRegistry registry, VectorStore store, VectorState state,
        IEmbeddingGenerator<string, Embedding<float>> generator, VectorSearchOptions options, TimeProvider clock, ILogger<VectorIndexer> logger,
        Hosting.EnvironmentState? environment = null, Hosting.SchemaFollower? follower = null)
    {
        _registry = registry;
        _store = store;
        _state = state;
        _generator = generator;
        _options = options;
        _clock = clock;
        _logger = logger;
        _hashPrefix = Encoding.UTF8.GetBytes(options.Model + "\n" + DocumentText.Version + "\n");
        // Everything, the first build included, happens under the consumer's claim: two workers never build at once,
        // so an older build can't overwrite chunks a fresher pass wrote.
        _loop = new EventConsumerLoop(
            storage,
            Consumer,
            EventBatch,
            registry,
            follow: follower is null ? null : follower.FollowAsync,
            requireAppliedModel: true,
            stopOnEmptyBatch: false,
            // A restored database calls no provider until it is adopted (the search falls back to full text meanwhile).
            canStart: async cancellationToken =>
                state.Ready && (environment is null || await environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false)));
    }

    /// <summary>Indexes what the log has after the consumer's cursor (building everything first when needed). Returns the events it processed.</summary>
    public Task<int> RunAsync(CancellationToken cancellationToken = default) =>
        _loop.RunAsync(PrepareBatchAsync, ProcessBatchAsync, cancellationToken);

    private async ValueTask<BatchPreparation<bool>> PrepareBatchAsync(IEventBatch batch, CancellationToken cancellationToken)
    {
        var built = await _store.IsBuiltAsync(cancellationToken).ConfigureAwait(false);
        var current = await _store.FieldsAsync(cancellationToken).ConfigureAwait(false) == EmbeddedFields.Of(_registry.View.StoredSchema);
        return new BatchPreparation<bool>(!built || !current || batch.Events.Count > 0, built);
    }

    private async ValueTask<EventBatchResult> ProcessBatchAsync(IEventBatch batch, bool built, CancellationToken cancellationToken)
    {
        // What may no longer be in the index goes before the provider is asked for anything.
        built &= !await AdoptAsync(cancellationToken).ConfigureAwait(false);
        if (!built)
        {
            // The build reads every published document after the claimed events committed: they are covered.
            await RebuildAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (batch.Events.Count == 0)
        {
            return EventBatchResult.Stop;
        }
        else if (batch.Events.Any(e => e.Event.Type == EventTypes.SchemaApplied.Name || e.Event.Type == EventTypes.ContentReset.Name))
        {
            // A schema change reshapes documents; a reset (system.reset) deleted every entry, whose chunks the rebuild's
            // sweep removes (their embeddings serve a reseeded document with the same text until then).
            await RebuildAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var ids = new HashSet<Guid>();
            foreach (var logged in batch.Events)
            {
                if (logged.Event.EntryId is { } id)
                {
                    ids.Add(id);
                }
                foreach (var entry in EventPayloads.Items(logged.Event.Payload["entries"]).OfType<JsonObject>())
                {
                    if (EventPayloads.Id(entry["entry"]) is { } named)
                    {
                        ids.Add(named);
                    }
                }
            }
            foreach (var page in ids.Chunk(DocumentPage))
            {
                await IndexAsync(page, await _store.ReadPublishedAsync(page, null, 0, cancellationToken).ConfigureAwait(false), sweep: false, cancellationToken).ConfigureAwait(false);
            }
        }
        return batch.Events.Count == 0 ? EventBatchResult.Stop : EventBatchResult.Acknowledge();
    }

    /// <summary>
    /// Embeds every published document again (unchanged text from the stored embeddings), removes what isn't published, and
    /// marks the index built. <see cref="RunAsync"/> calls it under the consumer's claim; a caller outside it (a test, an
    /// operator's tool) must not race a running indexer.
    /// </summary>
    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        await AdoptAsync(cancellationToken).ConfigureAwait(false);
        LogRebuilding(_logger, _options.Model!);
        Guid? after = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var rows = await _store.ReadPublishedAsync(null, after, DocumentPage, cancellationToken).ConfigureAwait(false);
            if (rows.Count == 0)
            {
                break;
            }
            await IndexAsync([.. rows.Select(r => r.EntryId).Distinct()], rows, sweep: false, cancellationToken).ConfigureAwait(false);
            after = rows[^1].EntryId;
        }
        await _store.ReplaceAsync(_state.ExtensionSchema, [], [], sweep: true, cancellationToken).ConfigureAwait(false);
        await _store.MarkBuiltAsync(_clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Has the index hold what the applied model lets a provider have: when that changed since the index was built (a field became personal data,
    /// or the index is from before it left those out), chunks that may hold the text are removed at once, and the index is to be built again.
    /// Returns whether it is.
    /// </summary>
    private async Task<bool> AdoptAsync(CancellationToken cancellationToken)
    {
        var schema = _registry.View.StoredSchema;
        var fields = EmbeddedFields.Of(schema);
        var stored = await _store.FieldsAsync(cancellationToken).ConfigureAwait(false);
        if (stored == fields)
        {
            return false;
        }
        var outdated = EmbeddedFields.Outdated(stored, schema);
        // An index that only starts to remember its fields, with nothing in it that it shouldn't have, is as it should be.
        var rebuild = stored is not null || outdated.Count > 0;
        await _store.SetFieldsAsync(fields, outdated, rebuild, cancellationToken).ConfigureAwait(false);
        return rebuild;
    }

    private async Task IndexAsync(IReadOnlyCollection<Guid> entries, IReadOnlyList<PublishedText> rows, bool sweep, CancellationToken cancellationToken)
    {
        var schema = _registry.View.StoredSchema;
        var fields = QueryEngine.SearchFields(schema, personal: false);
        var pending = new List<(PublishedText Row, int Chunk, string Text, byte[] Hash, string Hex)>();
        foreach (var row in rows)
        {
            using var parsed = JsonDocument.Parse(row.Document, SearchSections.Stored);
            var document = parsed.RootElement;
            var paragraphs = DocumentText.Paragraphs(document, EmbeddedFields.Title(schema.FindTypeOrAlias(row.Type), document), fields, row.Type);
            var chunks = DocumentText.Chunks(paragraphs, _options.ChunkCharacters, _options.ChunkOverlap, _options.MaxChunksPerDocument);
            for (var i = 0; i < chunks.Count; i++)
            {
                var hash = Hash(chunks[i]);
                pending.Add((row, i, chunks[i], hash, Convert.ToHexString(hash)));
            }
        }
        var known = await _store.EmbeddingsAsync([.. pending.DistinctBy(p => p.Hex).Select(p => p.Hash)], cancellationToken).ConfigureAwait(false);
        var missing = pending.Where(p => !known.ContainsKey(p.Hex)).DistinctBy(p => p.Hex).ToList();
        foreach (var batch in missing.Chunk(_options.BatchSize))
        {
            await PaceAsync(cancellationToken).ConfigureAwait(false);
            var embeddings = await _generator.GenerateAsync(batch.Select(b => b.Text), new EmbeddingGenerationOptions { Dimensions = _options.Dimensions }, cancellationToken)
                .ConfigureAwait(false);
            for (var i = 0; i < batch.Length; i++)
            {
                known[batch[i].Hex] = Checked(embeddings[i].Vector.ToArray(), _options.Dimensions!.Value);
            }
        }
        var chunksToStore = pending.Select(p => new VectorChunk(p.Row.SiteId, p.Row.EntryId, p.Row.Locale, p.Chunk, p.Row.Type, p.Row.Visibility, p.Hash, known[p.Hex]))
            .ToList();
        await _store.ReplaceAsync(_state.ExtensionSchema, entries, chunksToStore, sweep, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A chunk's text hash: the model, the text rule's version and the text, so another model's or an earlier rule's embedding is never taken for this one's.</summary>
    private byte[] Hash(string text)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(_hashPrefix);
        hash.AppendData(Encoding.UTF8.GetBytes(text));
        return hash.GetHashAndReset();
    }

    internal static float[] Checked(float[] embedding, int dimensions) =>
        embedding.Length == dimensions && embedding.All(float.IsFinite) ? embedding
            : throw new InvalidOperationException($"The embedding provider answered an embedding of {embedding.Length} dimensions (or with values that aren't finite); Aronia:Search:Vector:Dimensions is {dimensions}.");

    /// <summary>Waits until a request fits in the provider's budget (at most MaxRequestsPerMinute in any minute).</summary>
    private async Task PaceAsync(CancellationToken cancellationToken)
    {
        if (_options.MaxRequestsPerMinute <= 0)
        {
            return;
        }
        var now = _clock.GetUtcNow();
        while (_requests.Count > 0 && _requests.Peek() <= now - TimeSpan.FromMinutes(1))
        {
            _requests.Dequeue();
        }
        if (_requests.Count >= _options.MaxRequestsPerMinute)
        {
            var wait = _requests.Peek() + TimeSpan.FromMinutes(1) - now;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _clock, cancellationToken).ConfigureAwait(false);
            }
            _requests.Dequeue();
        }
        _requests.Enqueue(_clock.GetUtcNow());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Building the vector index for {Model} from the published documents")]
    private static partial void LogRebuilding(ILogger logger, string model);
}

/// <summary>
/// Embeds search text for the Query API (<see cref="IQueryEmbedder"/>), keeping the last
/// <see cref="VectorSearchOptions.QueryCacheSize"/> embeddings in memory (least recently used out first). Provider calls
/// for queries have their own budget per replica, apart from the indexer's: at most
/// <see cref="VectorSearchOptions.MaxQueryEmbeddingsPerMinute"/> a minute and
/// <see cref="VectorSearchOptions.MaxConcurrentQueryEmbeddings"/> at once; a call that finds no room doesn't wait (null:
/// the search ranks by full text). A provider that fails or answers the wrong dimensions is
/// <c>unavailable</c>/<c>embeddingsUnavailable</c> (503).
/// </summary>
public sealed partial class QueryEmbedder(IEmbeddingGenerator<string, Embedding<float>> generator, VectorSearchOptions options, VectorState state, TimeProvider clock,
    ILogger<QueryEmbedder> logger, Hosting.EnvironmentState? environment = null) : IQueryEmbedder
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Text, float[] Embedding)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Text, float[] Embedding)> _recent = new();
    private readonly Queue<DateTimeOffset> _calls = new();
    private int _inFlight;

    public bool Ready => state.Ready;

    public string ExtensionSchema => state.ExtensionSchema;

    public int Candidates => options.Candidates;

    public bool TryGetCached(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out float[]? embedding)
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(text, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                embedding = node.Value.Embedding;
                return true;
            }
        }
        embedding = null;
        return false;
    }

    public async ValueTask<float[]?> EmbedQueryAsync(string text, CancellationToken cancellationToken)
    {
        if (TryGetCached(text, out var cached))
        {
            return cached;
        }
        if (environment is not null && !await environment.AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            // A restored database: no provider calls until it is adopted; the search ranks by full text.
            return null;
        }
        if (!TryTakeSlot())
        {
            LogBudgetFull(logger);
            return null;
        }
        float[] embedding;
        try
        {
            var generated = await generator.GenerateAsync([text], new EmbeddingGenerationOptions { Dimensions = options.Dimensions }, cancellationToken).ConfigureAwait(false);
            embedding = VectorIndexer.Checked(generated[0].Vector.ToArray(), options.Dimensions!.Value);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException && !cancellationToken.IsCancellationRequested)
        {
            LogProviderFailed(logger, ex);
            throw Fail.Unavailable(UnavailableReason.EmbeddingsUnavailable, "The embedding provider didn't answer, so this search can't rank by meaning.",
                "Try again, or search with mode=fts.");
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
        lock (_gate)
        {
            if (!_cache.ContainsKey(text))
            {
                _cache[text] = _recent.AddFirst((text, embedding));
                while (_cache.Count > options.QueryCacheSize && _recent.Last is { } oldest)
                {
                    _recent.RemoveLast();
                    _cache.Remove(oldest.Value.Text);
                }
            }
        }
        return embedding;
    }

    /// <summary>A place in the query budget: one of the concurrent calls, and one of the minute's calls; none when either is full.</summary>
    private bool TryTakeSlot()
    {
        if (Interlocked.Increment(ref _inFlight) > options.MaxConcurrentQueryEmbeddings)
        {
            Interlocked.Decrement(ref _inFlight);
            return false;
        }
        if (options.MaxQueryEmbeddingsPerMinute <= 0)
        {
            return true;
        }
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            while (_calls.Count > 0 && _calls.Peek() <= now - TimeSpan.FromMinutes(1))
            {
                _calls.Dequeue();
            }
            if (_calls.Count < options.MaxQueryEmbeddingsPerMinute)
            {
                _calls.Enqueue(now);
                return true;
            }
        }
        Interlocked.Decrement(ref _inFlight);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The embedding provider failed to embed a search")]
    private static partial void LogProviderFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "The query-embedding budget is full: a vector search ranks by full text")]
    private static partial void LogBudgetFull(ILogger logger);
}

/// <summary>Makes (or checks) the vector index at startup, after the system migrations.</summary>
public sealed partial class VectorStartup(VectorStore store, VectorState state, VectorSearchOptions options, ILogger<VectorStartup> logger) : IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        options.Validate();
        var (extension, rebuilt) = await store.EnsureAsync(options.Model!, options.Dimensions!.Value, cancellationToken).ConfigureAwait(false);
        state.ExtensionSchema = extension;
        state.Ready = true;
        if (rebuilt)
        {
            LogMade(logger, options.Model!, options.Dimensions.Value);
        }
    }

    /// <summary>A site-only host searches the index the host with the CMS keeps, if it is there.</summary>
    public async Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        options.Validate();
        if (await store.FindAsync(options.Model!, options.Dimensions!.Value, cancellationToken).ConfigureAwait(false) is { } extension)
        {
            state.ExtensionSchema = extension;
            state.Ready = true;
        }
        else
        {
            LogMissing(logger, options.Model!);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "There is no vector index for {Model}: the host with the CMS makes it. Semantic search is off here until this host restarts")]
    private static partial void LogMissing(ILogger logger, string model);

    [LoggerMessage(Level = LogLevel.Information, Message = "Made the vector index for {Model} ({Dimensions} dimensions); the indexer builds it from the published documents")]
    private static partial void LogMade(ILogger logger, string model, int dimensions);
}

/// <summary>The vector indexer's loop (the <c>worker</c> role): every <see cref="VectorSearchOptions.IndexInterval"/>, or when events are committed.</summary>
public sealed class VectorIndexService(VectorIndexer indexer, VectorSearchOptions options, TimeProvider clock, IWakeSignals signals, IStorage storage,
    ILogger<VectorIndexService> logger, HostInfo? host = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (host is not null && !host.Roles.Contains("worker"))
        {
            return;
        }
        var log = new Aronia.Hosting.LoopLog("The vector indexer", logger, storage, clock);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await indexer.RunAsync(stoppingToken).ConfigureAwait(false);
                log.Succeeded();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.Failed(ex);
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            try
            {
                await Task.WhenAny(Task.Delay(options.IndexInterval, clock, wait.Token), signals.WaitAsync(WakeChannels.Events, wait.Token)).ConfigureAwait(false);
            }
            finally
            {
                await wait.CancelAsync().ConfigureAwait(false);
            }
        }
    }
}
