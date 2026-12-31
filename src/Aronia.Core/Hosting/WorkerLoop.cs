using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// A background loop's whole life: it runs a pass, then waits for the interval or a wake, whichever comes first, until the host stops.
/// It asks for the wake signal before each pass, so what commits during the pass isn't missed until the interval. After a failed pass
/// only the interval counts: a database that answers with errors and keeps signalling would be asked in a tight loop. Failures go to
/// <see cref="Log"/>, and never end the loop. An instance is one loop, run once.
/// </summary>
/// <param name="name">What the log calls the loop, at the start of a sentence ("The search indexer").</param>
public sealed class WorkerLoop(string name, IStorage storage, TimeProvider clock, ILogger logger)
{
    /// <summary>Whether the loop runs here (its role and its options); when false, <see cref="RunAsync"/> returns without a pass.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>How long to wait between two passes; asked before each wait.</summary>
    public required Func<TimeSpan> Interval { get; init; }

    /// <summary>The channels that end a wait early, each one of <see cref="WakeChannels"/>; empty to wait for the interval alone.</summary>
    public IReadOnlyList<(IWakeSignals Signals, string Channel)> Wakes { get; init; } = [];

    /// <summary>Tasks in this process that end a wait early too; asked after each pass that succeeds.</summary>
    public Func<IEnumerable<Task>>? LocalWakes { get; init; }

    /// <summary>The loop's log, for work that outlives its pass.</summary>
    public LoopLog Log { get; } = new(name, logger, storage, clock);

    /// <summary>Runs <paramref name="pass"/> until <paramref name="stoppingToken"/> is cancelled, then returns without throwing.</summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed pass is logged and tried again; the loop goes on.")]
    public async Task RunAsync(Func<CancellationToken, Task> pass, CancellationToken stoppingToken)
    {
        ArgumentNullException.ThrowIfNull(pass);
        if (!Enabled)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var wakes = new List<Task>();
            foreach (var (signals, channel) in Wakes)
            {
                wakes.Add(signals.WaitAsync(channel, wait.Token));
            }
            try
            {
                await pass(stoppingToken).ConfigureAwait(false);
                Log.Succeeded();
                wakes.AddRange(LocalWakes?.Invoke() ?? []);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Log.Failed(exception);
                wakes.Clear();
            }
            wakes.Add(Task.Delay(Interval(), clock, wait.Token));
            await Task.WhenAny(wakes).ConfigureAwait(false);
            await wait.CancelAsync().ConfigureAwait(false);
        }
    }
}
