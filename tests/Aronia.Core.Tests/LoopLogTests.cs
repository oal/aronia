using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Storage;

namespace Aronia.Core.Tests;

/// <summary>v1 readiness #16: the background loops logged an error per loop per tick while Postgres was down.</summary>
public sealed class LoopLogTests
{
    internal sealed class Outage : Exception
    {
        public Outage() : base("connection refused") { }
    }

    internal sealed class FakeStorage : IStorage
    {
        public ValueTask MigrateAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public IQueryStore Query => throw new NotSupportedException();
        public IEventLog EventLog => throw new NotSupportedException();
        public bool IsDataError(Exception exception) => false;
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsUnavailable(Exception exception) => exception is Outage;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class Captured : ILogger
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void An_outage_is_one_warning_quiet_while_it_lasts_and_one_recovery()
    {
        var logger = new Captured();
        var clock = new Clock();
        var log = new LoopLog("The test loop", logger, new FakeStorage(), clock);
        log.Succeeded();
        for (var i = 0; i < 16; i++)
        {
            log.Failed(i % 4 == 3 ? new TimeoutException() : new Outage());
            clock.Now += TimeSpan.FromSeconds(0.75);
        }
        Assert.True(log.InOutage);
        log.Succeeded();
        log.Succeeded();
        Assert.False(log.InOutage);

        var loud = logger.Lines.Where(l => l.Level >= LogLevel.Information).ToList();
        Assert.Equal(2, loud.Count);
        Assert.Equal(LogLevel.Warning, loud[0].Level);
        Assert.Contains("The test loop can't reach the database (connection refused)", loud[0].Message, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Information, loud[1].Level);
        Assert.Contains("reached the database again after 16 failed passes over 00:00:12", loud[1].Message, StringComparison.Ordinal);

        // Anything else is an error each time, outage or not; a transient failure outside an outage is one too.
        log.Failed(new InvalidOperationException("a bug"));
        log.Failed(new TimeoutException());
        Assert.Equal(2, logger.Lines.Count(l => l.Level == LogLevel.Error));
    }
}
