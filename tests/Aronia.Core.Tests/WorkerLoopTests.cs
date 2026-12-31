using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>The worker loops' shared life: when a pass runs, what ends a wait, and how a loop stops. Time moves only when a test lets it.</summary>
public sealed class WorkerLoopTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly FakeClock _clock = new();
    private readonly FakeSignals _signals = new();
    private readonly LoopLogTests.Captured _logger = new();
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

    /// <summary>A clock whose timers fire when the test says so. A loop that waits has asked it for a timer.</summary>
    private sealed class FakeClock : TimeProvider
    {
        private readonly Channel<Timer> _waits = Channel.CreateUnbounded<Timer>();
        private long _ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref _ticks));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(callback, state, dueTime);
            _waits.Writer.TryWrite(timer);
            return timer;
        }

        /// <summary>The loop's next wait, once it has begun.</summary>
        public async Task<Timer> NextWaitAsync() => await _waits.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(Patience);

        /// <summary>Lets a wait run out.</summary>
        public void Elapse(Timer wait)
        {
            Interlocked.Add(ref _ticks, wait.Due.Ticks);
            wait.Fire();
        }

        public sealed class Timer(TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            public TimeSpan Due => due;
            public bool Disposed { get; private set; }
            public void Fire() => callback(state);
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
            public void Dispose() => Disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Signals as the storages do: whoever waits is woken, and a signal without a waiter is lost.</summary>
    private sealed class FakeSignals : IWakeSignals
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource _waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Every wait is over at once, as when something signals all the time.</summary>
        public bool Constant { get; init; }

        public List<string> Channels { get; } = [];

        public Task? Last { get; private set; }

        public Task WaitAsync(string channel, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Channels.Add(channel);
                return Last = Constant ? Task.CompletedTask : _waiter.Task.WaitAsync(cancellationToken);
            }
        }

        public void Signal()
        {
            TaskCompletionSource fired;
            lock (_gate)
            {
                fired = _waiter;
                _waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            fired.SetResult();
        }
    }

    private WorkerLoop Loop(FakeSignals? signals = null, bool enabled = true, Func<IEnumerable<Task>>? localWakes = null, Func<TimeSpan>? interval = null) =>
        new("The test loop", new LoopLogTests.FakeStorage(), _clock, _logger)
        {
            Enabled = enabled,
            Interval = interval ?? (() => Interval),
            Wakes = [(signals ?? _signals, WakeChannels.Events)],
            LocalWakes = localWakes,
        };

    [Fact]
    public async Task A_signal_during_a_pass_starts_the_next_one_without_the_interval()
    {
        var passes = 0;
        await Loop().RunAsync(_ =>
        {
            if (++passes == 1)
            {
                _signals.Signal();
            }
            else
            {
                _stop.Cancel();
            }
            return Task.CompletedTask;
        }, _stop.Token).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(2, passes);
        Assert.Equal(DateTimeOffset.UnixEpoch, _clock.GetUtcNow());
        Assert.Equal([WakeChannels.Events, WakeChannels.Events], _signals.Channels);
    }

    [Fact]
    public async Task A_wait_ends_with_a_signal_or_the_interval_which_is_asked_for_each_time()
    {
        var passes = 0;
        var running = Loop(interval: () => Interval * passes).RunAsync(_ =>
        {
            passes++;
            return Task.CompletedTask;
        }, _stop.Token);

        var first = await _clock.NextWaitAsync();
        Assert.Equal(Interval, first.Due);
        _signals.Signal();
        var second = await _clock.NextWaitAsync();
        Assert.True(first.Disposed);
        Assert.Equal(Interval * 2, second.Due);
        _clock.Elapse(second);
        var third = await _clock.NextWaitAsync();
        Assert.Equal(Interval * 3, third.Due);
        Assert.Equal(3, passes);
        await StopAsync(running);
    }

    [Fact]
    public async Task After_a_failure_only_the_interval_starts_the_next_pass()
    {
        var at = new List<DateTimeOffset>();
        var running = Loop(new FakeSignals { Constant = true }, localWakes: () => [Task.CompletedTask]).RunAsync(_ =>
        {
            at.Add(_clock.GetUtcNow());
            throw new InvalidOperationException("a bug");
        }, _stop.Token);

        for (var i = 0; i < 3; i++)
        {
            var wait = await _clock.NextWaitAsync();
            Assert.Equal(Interval, wait.Due);
            Assert.False(wait.Disposed);
            _clock.Elapse(wait);
        }
        await _clock.NextWaitAsync();
        await StopAsync(running);

        Assert.Equal([.. Enumerable.Range(0, 4).Select(i => DateTimeOffset.UnixEpoch + (Interval * i))], at);
        Assert.Equal(4, _logger.Lines.Count(l => l.Level == LogLevel.Error));
    }

    [Fact]
    public async Task A_local_wake_ends_the_wait()
    {
        var local = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var running = Loop(localWakes: () => passes == 1 ? [local.Task] : []).RunAsync(_ =>
        {
            passes++;
            return Task.CompletedTask;
        }, _stop.Token);

        await _clock.NextWaitAsync();
        local.SetResult();
        await _clock.NextWaitAsync();
        Assert.Equal(2, passes);
        await StopAsync(running);
    }

    [Fact]
    public async Task Stopping_during_a_pass_ends_the_loop_without_a_failure()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Loop().RunAsync(async ct =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, _stop.Token);

        await started.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        await StopAsync(running);
        Assert.Empty(_logger.Lines);
        Assert.Single(_signals.Channels);
        Assert.True(_signals.Last!.IsCanceled);
    }

    [Fact]
    public async Task Stopping_during_a_wait_ends_the_loop_and_what_it_waited_for()
    {
        var passes = 0;
        var running = Loop().RunAsync(_ =>
        {
            passes++;
            return Task.CompletedTask;
        }, _stop.Token);

        var wait = await _clock.NextWaitAsync();
        await StopAsync(running);
        Assert.Equal(1, passes);
        Assert.Empty(_logger.Lines);
        Assert.True(wait.Disposed);
        Assert.True(_signals.Last!.IsCanceled);
    }

    [Fact]
    public async Task A_disabled_loop_does_nothing()
    {
        var passes = 0;
        await Loop(enabled: false).RunAsync(_ =>
        {
            passes++;
            return Task.CompletedTask;
        }, _stop.Token).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.Equal(0, passes);
        Assert.Empty(_signals.Channels);
        Assert.Empty(_logger.Lines);
    }

    [Fact]
    public async Task An_outage_is_one_warning_and_one_recovery()
    {
        var passes = 0;
        var running = Loop().RunAsync(_ => ++passes <= 3 ? throw new LoopLogTests.Outage() : Task.CompletedTask, _stop.Token);

        for (var i = 0; i < 4; i++)
        {
            _clock.Elapse(await _clock.NextWaitAsync());
        }
        await _clock.NextWaitAsync();
        await StopAsync(running);

        Assert.Equal(5, passes);
        var loud = _logger.Lines.Where(l => l.Level >= LogLevel.Information).ToList();
        Assert.Equal([LogLevel.Warning, LogLevel.Information], loud.Select(l => l.Level));
        Assert.StartsWith("The test loop can't reach the database", loud[0].Message, StringComparison.Ordinal);
        Assert.Contains("reached the database again after 3 failed passes over 00:00:15", loud[1].Message, StringComparison.Ordinal);
    }

    /// <summary>Stops the loop, which must end by itself and without throwing.</summary>
    private async Task StopAsync(Task running)
    {
        await _stop.CancelAsync();
        await running.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }
}
