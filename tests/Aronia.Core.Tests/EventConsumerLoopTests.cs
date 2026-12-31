using System.Text.Json.Nodes;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>The discipline every internal event consumer shares, held once over a fake event log.</summary>
public sealed class EventConsumerLoopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static LoggedEvent Event(long position, ulong txId = 0, string type = "entry.published") =>
        new(position, txId, new EventRecord(Guid.NewGuid(), type, EventRetention.Audit, null, null, Actor.System.ToRef(), new JsonObject(), [], DateTimeOffset.UnixEpoch));

    private static SchemaRegistry Registry(ContentSchema schema, bool applied = true, bool acceptsWork = true)
    {
        var registry = new SchemaRegistry(new ContentModel(schema.Json, schema.Hash, [], []), []);
        if (applied)
        {
            registry.Set(new SchemaView(schema) { IsApplied = true, AppliedHash = schema.Hash, IsOutdated = !acceptsWork });
        }
        return registry;
    }

    private static IReadOnlyList<EventCursor> Acknowledged(FakeEventLog log, string consumer = "test") => log.AcknowledgedBy(consumer);

    [Fact]
    public async Task Batches_are_claimed_in_order_and_acknowledged_only_after_their_work_succeeds()
    {
        var log = new FakeEventLog([.. Enumerable.Range(1, 5).Select(i => Event(i))]);
        var schema = TestSchemas.Schema;
        var loop = new EventConsumerLoop(new FakeStorage(log, shared: false), "test", 2, Registry(schema), requireAppliedModel: true);
        var batches = new List<long[]>();
        var acknowledgedBeforeWork = new List<int>();
        var fail = true;
        ValueTask<EventBatchResult> Process(IEventBatch batch, CancellationToken cancellationToken)
        {
            batches.Add([.. batch.Events.Select(e => e.Position)]);
            acknowledgedBeforeWork.Add(log.AcknowledgedBy("test").Count);
            if (batches.Count == 2 && fail)
            {
                throw new InvalidOperationException("the work failed");
            }
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunAsync(Process, Ct));
        Assert.Equal([[1, 2], [3, 4]], batches);
        Assert.Equal([0, 1], acknowledgedBeforeWork);
        Assert.Equal([new EventCursor(0, 2)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 2), log.CursorOf("test"));
        Assert.False(log.IsClaimed("test"));
        Assert.Equal([("test", 2), ("test", 2)], log.Claims);

        batches.Clear();
        acknowledgedBeforeWork.Clear();
        fail = false;
        Assert.Equal(3, await loop.RunAsync(Process, Ct));
        Assert.Equal([[3, 4], [5]], batches);
        Assert.Equal([1, 2], acknowledgedBeforeWork);
        Assert.Equal([new EventCursor(0, 2), new EventCursor(0, 4), new EventCursor(0, 5)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 5), log.CursorOf("test"));
        Assert.Equal([("test", 2), ("test", 2), ("test", 2), ("test", 2), ("test", 2)], log.Claims);
    }

    [Fact]
    public async Task Consumers_keep_their_own_cursor_and_claim_and_an_unclaimed_consumer_cannot_acknowledge()
    {
        var log = new FakeEventLog([Event(1), Event(2), Event(3)]);
        var first = await log.ClaimAsync("test", 2, Ct);
        var other = await log.ClaimAsync("other", 1, Ct);
        Assert.NotNull(first);
        Assert.NotNull(other);
        Assert.Null(await log.ClaimAsync("test", 2, Ct));
        Assert.Equal([("test", 2), ("other", 1), ("test", 2)], log.Claims);

        await other!.AcknowledgeAsync(other.Events[^1].Cursor, Ct);
        Assert.Equal(new EventCursor(0, 1), log.CursorOf("other"));
        Assert.Equal(EventCursor.Start, log.CursorOf("test"));
        Assert.True(log.IsClaimed("test"));
        Assert.False(log.IsClaimed("other"));
        Assert.Equal([new EventCursor(0, 1)], Acknowledged(log, "other"));
        Assert.Empty(Acknowledged(log));

        Assert.Throws<InvalidOperationException>(() => log.Acknowledge("other", new EventCursor(0, 2)));
        Assert.Throws<InvalidOperationException>(() => log.Acknowledge("nobody", new EventCursor(0, 2)));
        Assert.Equal(EventCursor.Start, log.CursorOf("test"));

        await first!.AcknowledgeAsync(first.Events[^1].Cursor, Ct);
        Assert.Equal(new EventCursor(0, 2), log.CursorOf("test"));
        Assert.Equal(new EventCursor(0, 1), log.CursorOf("other"));
    }

    [Fact]
    public async Task A_claim_held_by_another_worker_stops_the_pass_without_working()
    {
        var log = new FakeEventLog([Event(1), Event(2)]);
        log.Blocked.Add("test");
        var loop = new EventConsumerLoop(new FakeStorage(log), "test", 2, Registry(TestSchemas.Schema));
        var worked = 0;
        Assert.Equal(0, await loop.RunAsync((batch, cancellationToken) =>
        {
            worked++;
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct));
        Assert.Equal(0, worked);
        Assert.Equal(1, log.ClaimCalls);
        Assert.Equal([("test", 2)], log.Claims);
        Assert.Empty(Acknowledged(log));
        Assert.Equal(EventCursor.Start, log.CursorOf("test"));

        // Another worker may also hold it between two batches: what was acknowledged stays acknowledged.
        log = new FakeEventLog([Event(1), Event(2), Event(3)]);
        loop = new EventConsumerLoop(new FakeStorage(log), "test", 2, Registry(TestSchemas.Schema));
        var seen = new List<long>();
        Assert.Equal(2, await loop.RunAsync((batch, cancellationToken) =>
        {
            seen.AddRange(batch.Events.Select(e => e.Position));
            log.Blocked.Add("test");
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct));
        Assert.Equal([1, 2], seen);
        Assert.Equal([("test", 2), ("test", 2)], log.Claims);
        Assert.Equal([new EventCursor(0, 2)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 2), log.CursorOf("test"));
    }

    [Fact]
    public async Task The_applied_model_is_followed_before_each_batch_and_work_stops_if_following_loses_it()
    {
        var schema = TestSchemas.Schema;
        var registry = Registry(schema);
        var log = new FakeEventLog([Event(1), Event(2), Event(3), Event(4)]);
        var actions = new List<string>();
        var follows = 0;
        var loop = new EventConsumerLoop(
            new FakeStorage(log, shared: true),
            "test",
            2,
            registry,
            follow: cancellationToken =>
            {
                follows++;
                actions.Add("follow");
                if (follows == 2)
                {
                    registry.Set(new SchemaView(schema) { IsApplied = true, AppliedHash = schema.Hash, IsOutdated = true });
                }
                return Task.FromResult(true);
            },
            requireAppliedModel: true);
        var processed = await loop.RunAsync((batch, cancellationToken) =>
        {
            actions.Add("process " + string.Join(',', batch.Events.Select(e => e.Position)));
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct);

        Assert.Equal(2, processed);
        Assert.Equal(["follow", "process 1,2", "follow"], actions);
        Assert.Equal([new EventCursor(0, 2)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 2), log.CursorOf("test"));
        Assert.False(log.IsClaimed("test"));

        // The events it didn't take are left for a host that can work beside the applied model.
        registry.Set(new SchemaView(schema) { IsApplied = true, AppliedHash = schema.Hash });
        var next = await loop.RunAsync((batch, cancellationToken) =>
        {
            actions.Add("process " + string.Join(',', batch.Events.Select(e => e.Position)));
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct);
        Assert.Equal(2, next);
        Assert.Equal(new EventCursor(0, 4), log.CursorOf("test"));
        Assert.Equal(["follow", "process 1,2", "follow", "follow", "process 3,4"], actions);
    }

    [Fact]
    public async Task An_unshared_host_does_not_look_for_another_applied_model()
    {
        var schema = TestSchemas.Schema;
        var log = new FakeEventLog([Event(1), Event(2)]);
        var follows = 0;
        var loop = new EventConsumerLoop(
            new FakeStorage(log, shared: false),
            "test",
            2,
            Registry(schema),
            follow: cancellationToken =>
            {
                follows++;
                return Task.FromResult(true);
            });
        Assert.Equal(2, await loop.RunAsync((batch, cancellationToken) => ValueTask.FromResult(EventBatchResult.Acknowledge()), Ct));
        Assert.Equal(0, follows);
        Assert.Equal(new EventCursor(0, 2), log.CursorOf("test"));
    }

    [Fact]
    public async Task A_host_that_cannot_take_work_claims_nothing_and_runs_no_before_hook()
    {
        var schema = TestSchemas.Schema;
        var log = new FakeEventLog([Event(1)]);
        var before = 0;
        var canStart = 0;
        var pending = new EventConsumerLoop(new FakeStorage(log), "test", 10, Registry(schema, applied: false),
            requireAppliedModel: true,
            canStart: cancellationToken =>
            {
                canStart++;
                return ValueTask.FromResult(true);
            },
            beforeLoop: cancellationToken =>
            {
                before++;
                return ValueTask.CompletedTask;
            });
        Assert.Equal(0, await pending.RunAsync((batch, cancellationToken) => ValueTask.FromResult(EventBatchResult.Acknowledge()), Ct));
        Assert.Equal((0, 0, 0), (log.ClaimCalls, canStart, before));

        var stopped = new EventConsumerLoop(new FakeStorage(log), "test", 10, Registry(schema),
            requireAppliedModel: true,
            canStart: cancellationToken =>
            {
                canStart++;
                return ValueTask.FromResult(false);
            },
            beforeLoop: cancellationToken =>
            {
                before++;
                return ValueTask.CompletedTask;
            });
        Assert.Equal(0, await stopped.RunAsync((batch, cancellationToken) => ValueTask.FromResult(EventBatchResult.Acknowledge()), Ct));
        Assert.Equal((0, 1, 0), (log.ClaimCalls, canStart, before));

        var ready = new EventConsumerLoop(new FakeStorage(log), "test", 10, Registry(schema),
            requireAppliedModel: true,
            canStart: cancellationToken =>
            {
                canStart++;
                return ValueTask.FromResult(true);
            },
            beforeLoop: cancellationToken =>
            {
                before++;
                return ValueTask.CompletedTask;
            });
        log.Blocked.Add("test");
        Assert.Equal(0, await ready.RunAsync((batch, cancellationToken) => ValueTask.FromResult(EventBatchResult.Acknowledge()), Ct));
        Assert.Equal((1, 2, 1), (log.ClaimCalls, canStart, before));

        // A model this host may not work beside means no claim at all.
        var outdated = new EventConsumerLoop(new FakeStorage(log), "test", 10, Registry(schema, acceptsWork: false), requireAppliedModel: true);
        Assert.Equal(0, await outdated.RunAsync((batch, cancellationToken) => ValueTask.FromResult(EventBatchResult.Acknowledge()), Ct));
        Assert.Equal(1, log.ClaimCalls);
    }

    [Fact]
    public async Task Retry_leaves_the_batch_unacknowledged_and_changes_the_next_claim_size_until_it_succeeds()
    {
        var log = new FakeEventLog([Event(1), Event(2), Event(3), Event(4)]);
        var loop = new EventConsumerLoop(new FakeStorage(log, shared: false), "test", 4, Registry(TestSchemas.Schema));
        var seen = new List<long[]>();
        var result = await loop.RunAsync((batch, limit, cancellationToken) =>
        {
            seen.Add([.. batch.Events.Select(e => e.Position)]);
            return ValueTask.FromResult(batch.Events.Count == 4
                ? EventBatchResult.Retry(2)
                : EventBatchResult.Acknowledge(limit == 2 ? 3 : 4));
        }, Ct);

        Assert.Equal(4, result);
        Assert.Equal([("test", 4), ("test", 2), ("test", 3), ("test", 4)], log.Claims);
        Assert.Equal([[1, 2, 3, 4], [1, 2], [3, 4]], seen);
        Assert.Equal([new EventCursor(0, 2), new EventCursor(0, 4)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 4), log.CursorOf("test"));
    }

    [Fact]
    public async Task The_last_event_in_transaction_order_is_acknowledged_not_the_highest_position()
    {
        var log = new FakeEventLog([Event(1, txId: 2), Event(2, txId: 1), Event(3, txId: 2)]);
        var loop = new EventConsumerLoop(new FakeStorage(log, shared: false), "test", 2, Registry(TestSchemas.Schema));
        var batches = new List<EventCursor[]>();
        var result = await loop.RunAsync((batch, cancellationToken) =>
        {
            batches.Add([.. batch.Events.Select(e => e.Cursor)]);
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct);

        Assert.Equal(3, result);
        Assert.Equal([[new EventCursor(1, 2), new EventCursor(2, 1)], [new EventCursor(2, 3)]], batches);
        Assert.Equal([new EventCursor(2, 1), new EventCursor(2, 3)], Acknowledged(log));
        Assert.Equal(new EventCursor(2, 3), log.CursorOf("test"));
    }

    [Fact]
    public async Task Stop_on_a_non_empty_batch_keeps_prior_acks_and_leaves_the_batch_unacknowledged()
    {
        var log = new FakeEventLog([Event(1), Event(2), Event(3), Event(4)]);
        var loop = new EventConsumerLoop(new FakeStorage(log, shared: false), "test", 2, Registry(TestSchemas.Schema));
        var batches = 0;
        var seen = new List<long>();
        Assert.Equal(2, await loop.RunAsync((batch, cancellationToken) =>
        {
            batches++;
            seen.AddRange(batch.Events.Select(e => e.Position));
            return ValueTask.FromResult(batches == 2 ? EventBatchResult.Stop : EventBatchResult.Acknowledge());
        }, Ct));
        Assert.Equal([1, 2, 3, 4], seen);
        Assert.Equal([("test", 2), ("test", 2)], log.Claims);
        Assert.Equal([new EventCursor(0, 2)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 2), log.CursorOf("test"));
        Assert.False(log.IsClaimed("test"));

        // The pass after it picks up the batch it left.
        seen.Clear();
        Assert.Equal(2, await loop.RunAsync((batch, cancellationToken) =>
        {
            seen.AddRange(batch.Events.Select(e => e.Position));
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct));
        Assert.Equal([3, 4], seen);
        Assert.Equal([new EventCursor(0, 2), new EventCursor(0, 4)], Acknowledged(log));
        Assert.Equal(new EventCursor(0, 4), log.CursorOf("test"));
    }

    [Fact]
    public void Next_batch_sizes_are_clamped_symmetrically_by_the_factories()
    {
        Assert.Equal(1, EventBatchResult.Retry(0).NextBatchSize);
        Assert.Equal(1, EventBatchResult.Retry(-3).NextBatchSize);
        Assert.Equal(7, EventBatchResult.Retry(7).NextBatchSize);
        Assert.Equal(1, EventBatchResult.Acknowledge(0).NextBatchSize);
        Assert.Equal(1, EventBatchResult.Acknowledge(-3).NextBatchSize);
        Assert.Equal(7, EventBatchResult.Acknowledge(7).NextBatchSize);
        Assert.Null(EventBatchResult.Acknowledge().NextBatchSize);
    }

    [Fact]
    public async Task Empty_batches_stop_by_default_and_an_empty_batch_can_be_prepared_for_work_that_does_not_acknowledge()
    {
        var log = new FakeEventLog([]);
        var loop = new EventConsumerLoop(new FakeStorage(log), "test", 10, Registry(TestSchemas.Schema));
        var worked = 0;
        Assert.Equal(0, await loop.RunAsync((batch, cancellationToken) =>
        {
            worked++;
            return ValueTask.FromResult(EventBatchResult.Acknowledge());
        }, Ct));
        Assert.Equal(0, worked);
        Assert.Equal(1, log.ClaimCalls);
        Assert.Empty(Acknowledged(log));

        log = new FakeEventLog([]);
        var prepared = 0;
        var follows = 0;
        var vector = new EventConsumerLoop(
            new FakeStorage(log, shared: true),
            "test",
            10,
            Registry(TestSchemas.Schema),
            follow: cancellationToken =>
            {
                follows++;
                return Task.FromResult(true);
            },
            stopOnEmptyBatch: false);
        var stateSeen = false;
        Assert.Equal(0, await vector.RunAsync(
            (batch, cancellationToken) =>
            {
                prepared++;
                return ValueTask.FromResult(new BatchPreparation<bool>(Follow: true, State: true));
            },
            (batch, state, cancellationToken) =>
            {
                stateSeen = state;
                return ValueTask.FromResult(EventBatchResult.Stop);
            },
            Ct));
        Assert.Equal(1, prepared);
        Assert.Equal(1, follows);
        Assert.True(stateSeen);
        Assert.Empty(Acknowledged(log));
        Assert.Equal(EventCursor.Start, log.CursorOf("test"));
    }

    [Fact]
    public async Task An_empty_batch_that_needs_no_follow_is_prepared_without_following()
    {
        var log = new FakeEventLog([]);
        var follows = 0;
        var prepared = 0;
        var stateSeen = false;
        var loop = new EventConsumerLoop(
            new FakeStorage(log, shared: true),
            "test",
            10,
            Registry(TestSchemas.Schema),
            follow: cancellationToken =>
            {
                follows++;
                return Task.FromResult(true);
            },
            stopOnEmptyBatch: false);
        Assert.Equal(0, await loop.RunAsync(
            (batch, cancellationToken) =>
            {
                prepared++;
                return ValueTask.FromResult(new BatchPreparation<bool>(Follow: false, State: true));
            },
            (batch, state, cancellationToken) =>
            {
                stateSeen = state;
                return ValueTask.FromResult(EventBatchResult.Acknowledge());
            },
            Ct));
        Assert.Equal(1, prepared);
        Assert.Equal(0, follows);
        Assert.True(stateSeen);
        Assert.Equal([("test", 10)], log.Claims);
        Assert.Empty(Acknowledged(log));
        Assert.Equal(EventCursor.Start, log.CursorOf("test"));
        Assert.False(log.IsClaimed("test"));
    }

    [Fact]
    public async Task An_empty_batch_stops_after_its_work_whether_it_acknowledges_or_retries()
    {
        foreach (var outcome in new[] { EventBatchResult.Acknowledge(), EventBatchResult.Retry(5) })
        {
            var log = new FakeEventLog([]);
            var loop = new EventConsumerLoop(new FakeStorage(log), "test", 10, Registry(TestSchemas.Schema), stopOnEmptyBatch: false);
            var calls = 0;
            Assert.Equal(0, await loop.RunAsync((batch, cancellationToken) =>
            {
                calls++;
                return ValueTask.FromResult(outcome);
            }, Ct));
            Assert.Equal(1, calls);
            Assert.Equal(1, log.ClaimCalls);
            Assert.Equal([("test", 10)], log.Claims);
            Assert.Empty(Acknowledged(log));
            Assert.Equal(EventCursor.Start, log.CursorOf("test"));
            Assert.False(log.IsClaimed("test"));
        }
    }

    private sealed class FakeStorage(IEventLog log, bool shared = true) : IStorage
    {
        public ValueTask MigrateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public IQueryStore Query => throw new NotSupportedException();
        public IEventLog EventLog => log;
        public bool IsShared => shared;
        public bool IsDataError(Exception exception) => false;
        public bool IsTransient(Exception exception) => false;
    }

    private sealed class FakeEventLog(IReadOnlyList<LoggedEvent> events) : IEventLog
    {
        private readonly Dictionary<string, EventCursor> _cursors = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _claims = new(StringComparer.Ordinal);

        public HashSet<string> Blocked { get; } = new(StringComparer.Ordinal);
        public List<(string Consumer, int Limit)> Claims { get; } = [];
        public List<(string Consumer, EventCursor Cursor)> Acknowledged { get; } = [];
        public int ClaimCalls => Claims.Count;

        public EventCursor CursorOf(string consumer) => _cursors.GetValueOrDefault(consumer, EventCursor.Start);

        public bool IsClaimed(string consumer) => _claims.GetValueOrDefault(consumer);

        public IReadOnlyList<EventCursor> AcknowledgedBy(string consumer) =>
            [.. Acknowledged.Where(a => a.Consumer == consumer).Select(a => a.Cursor)];

        public ValueTask<EventCursor> GetEndAsync(CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            var end = EventCursor.Start;
            foreach (var cursor in _cursors.Values)
            {
                if (cursor.IsAfter(end))
                {
                    end = cursor;
                }
            }
            return ValueTask.FromResult(end);
        }

        public ValueTask<IReadOnlyList<LoggedEvent>> ReadAsync(EventCursor after, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<EventTags>> ReadTagsAsync(EventCursor after, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<IReadOnlyList<EventHint>> ReadHintsAsync(EventCursor after, int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<bool> KnowsAsync(EventCursor cursor, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<EventCursor?> GetCursorAsync(string consumer, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return ValueTask.FromResult<EventCursor?>(_cursors.TryGetValue(consumer, out var cursor) ? cursor : null);
        }

        public ValueTask<IEventBatch?> ClaimAsync(string consumer, int limit, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            Claims.Add((consumer, limit));
            if (Blocked.Contains(consumer) || IsClaimed(consumer))
            {
                return ValueTask.FromResult<IEventBatch?>(null);
            }
            _claims[consumer] = true;
            var from = CursorOf(consumer);
            var batch = events.Where(e => e.Cursor.IsAfter(from)).OrderBy(e => e.TxId).ThenBy(e => e.Position).Take(limit).ToList();
            return ValueTask.FromResult<IEventBatch?>(new FakeBatch(this, consumer, from, batch));
        }

        public void Acknowledge(string consumer, EventCursor processed)
        {
            if (!IsClaimed(consumer))
            {
                throw new InvalidOperationException($"No claim is held for consumer '{consumer}'.");
            }
            Acknowledged.Add((consumer, processed));
            if (processed.IsAfter(CursorOf(consumer)))
            {
                _cursors[consumer] = processed;
            }
            _claims[consumer] = false;
        }

        public void Release(string consumer)
        {
            if (IsClaimed(consumer))
            {
                _claims[consumer] = false;
            }
        }
    }

    private sealed class FakeBatch(FakeEventLog log, string consumer, EventCursor from, IReadOnlyList<LoggedEvent> events) : IEventBatch
    {
        private bool _done;

        public string Consumer => consumer;

        public EventCursor From => from;

        public IReadOnlyList<LoggedEvent> Events => events;

        public ValueTask AcknowledgeAsync(EventCursor processed, CancellationToken cancellationToken)
        {
            if (_done)
            {
                throw new ObjectDisposedException(nameof(FakeBatch));
            }
            log.Acknowledge(consumer, processed);
            _done = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (!_done)
            {
                log.Release(consumer);
                _done = true;
            }
            return ValueTask.CompletedTask;
        }
    }
}
