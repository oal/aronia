using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Events;

/// <summary>What an internal event consumer does after a batch.</summary>
internal enum EventBatchAction
{
    /// <summary>Move the cursor past the batch and claim the next one.</summary>
    Acknowledge,

    /// <summary>Leave the cursor where it is and claim the same events again with a smaller batch.</summary>
    Retry,

    /// <summary>Stop this pass without moving the cursor; the events are left for another pass or host.</summary>
    Stop,
}

/// <summary>The outcome of one batch: acknowledge it (with an optional next batch size), retry it smaller, or stop.</summary>
internal readonly record struct EventBatchResult(EventBatchAction Action, int? NextBatchSize = null)
{
    /// <summary>Acknowledge the batch after the consumer's work succeeded.</summary>
    public static EventBatchResult Acknowledge(int? nextBatchSize = null) => new(EventBatchAction.Acknowledge, Normalize(nextBatchSize));

    /// <summary>Leave the batch unacknowledged and claim it again with at most <paramref name="nextBatchSize"/> events.</summary>
    public static EventBatchResult Retry(int nextBatchSize) => new(EventBatchAction.Retry, Normalize(nextBatchSize));

    /// <summary>Stop the pass without acknowledging the batch.</summary>
    public static EventBatchResult Stop { get; } = new(EventBatchAction.Stop);

    private static int? Normalize(int? nextBatchSize) => nextBatchSize is { } size ? Math.Max(1, size) : null;
}

/// <summary>What the loop must know before it follows the applied model; the state is handed to the consumer's work.</summary>
internal readonly record struct BatchPreparation<TState>(bool Follow, TState State);

/// <summary>
/// The batch loop of an internal event consumer (search, vector search, webhook dispatch): claims a batch, follows the
/// applied model before the batch is processed, stops when another worker holds the claim or the host can't take work,
/// and acknowledges only after the consumer's work succeeded. Consumers keep only their batch work and options; the
/// loop's rules are held by <c>EventConsumerLoopTests</c> over a fake log.
/// </summary>
internal sealed class EventConsumerLoop(
    IStorage storage,
    string consumer,
    int batchSize,
    SchemaRegistry? registry,
    Func<CancellationToken, Task<bool>>? follow = null,
    bool requireAppliedModel = false,
    bool stopOnEmptyBatch = true,
    Func<CancellationToken, ValueTask<bool>>? canStart = null,
    Func<CancellationToken, ValueTask>? beforeLoop = null)
{
    /// <summary>Runs a consumer with a fixed batch size. Returns how many events it acknowledged.</summary>
    public Task<int> RunAsync(Func<IEventBatch, CancellationToken, ValueTask<EventBatchResult>> process, CancellationToken cancellationToken) =>
        RunWithLimitAsync<object?>(DefaultPrepare, (batch, _, _, ct) => process(batch, ct), cancellationToken);

    /// <summary>Runs a consumer that adjusts its next claim size. Returns how many events it acknowledged.</summary>
    public Task<int> RunAsync(Func<IEventBatch, int, CancellationToken, ValueTask<EventBatchResult>> process, CancellationToken cancellationToken) =>
        RunWithLimitAsync<object?>(DefaultPrepare, (batch, limit, _, ct) => process(batch, limit, ct), cancellationToken);

    /// <summary>
    /// Runs a consumer with a fixed batch size, asking <paramref name="prepare"/> whether the batch follows the applied
    /// model (and keeping its state for <paramref name="process"/>). Returns how many events it acknowledged.
    /// </summary>
    public Task<int> RunAsync<TState>(
        Func<IEventBatch, CancellationToken, ValueTask<BatchPreparation<TState>>> prepare,
        Func<IEventBatch, TState, CancellationToken, ValueTask<EventBatchResult>> process,
        CancellationToken cancellationToken) =>
        RunWithLimitAsync(prepare, (batch, _, state, ct) => process(batch, state, ct), cancellationToken);

    private async Task<int> RunWithLimitAsync<TState>(
        Func<IEventBatch, CancellationToken, ValueTask<BatchPreparation<TState>>> prepare,
        Func<IEventBatch, int, TState, CancellationToken, ValueTask<EventBatchResult>> process,
        CancellationToken cancellationToken)
    {
        if (requireAppliedModel && registry?.View is not { IsApplied: true, AcceptsWork: true })
        {
            return 0;
        }
        if (canStart is not null && !await canStart(cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }
        if (beforeLoop is not null)
        {
            await beforeLoop(cancellationToken).ConfigureAwait(false);
        }
        var processed = 0;
        var limit = batchSize;
        while (!cancellationToken.IsCancellationRequested && registry?.AcceptsWork != false)
        {
            await using var batch = await storage.EventLog.ClaimAsync(consumer, limit, cancellationToken).ConfigureAwait(false);
            if (batch is null || (stopOnEmptyBatch && batch.Events.Count == 0))
            {
                return processed;
            }
            var prepared = await prepare(batch, cancellationToken).ConfigureAwait(false);
            if (storage.IsShared && follow is not null && prepared.Follow)
            {
                // Another host may have applied a plan this one hasn't seen yet: work goes by the applied model.
                await follow(cancellationToken).ConfigureAwait(false);
                if (registry?.AcceptsWork == false)
                {
                    return processed;
                }
            }
            var result = await process(batch, limit, prepared.State, cancellationToken).ConfigureAwait(false);
            if (batch.Events.Count == 0)
            {
                // An empty batch can prepare or build (vector search), but has no cursor to acknowledge and nothing to repeat.
                return processed;
            }
            if (result.Action == EventBatchAction.Retry)
            {
                limit = result.NextBatchSize ?? limit;
                continue;
            }
            if (result.Action == EventBatchAction.Stop)
            {
                return processed;
            }
            await batch.AcknowledgeAsync(batch.Events[^1].Cursor, cancellationToken).ConfigureAwait(false);
            processed += batch.Events.Count;
            if (result.NextBatchSize is { } next)
            {
                limit = next;
            }
        }
        return processed;
    }

    private static ValueTask<BatchPreparation<object?>> DefaultPrepare(IEventBatch batch, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        return ValueTask.FromResult(new BatchPreparation<object?>(batch.Events.Count > 0, null));
    }
}
