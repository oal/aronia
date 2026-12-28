using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Operations.Changesets;

/// <summary>A thin name for the due-work worker's scheduled-changeset side; <see cref="DueWorkPublisher"/> is the one place that processes due work.</summary>
public sealed class ScheduledPublisher(DueWorkPublisher due)
{
    /// <summary>Attempts that fail for a reason that isn't the changeset's before it fails.</summary>
    public const int MaxAttempts = DueWorkPublisher.MaxAttempts;

    /// <summary>The wait before the next attempt after <paramref name="attempts"/> failed ones: 30 s, doubling, at most an hour.</summary>
    public static TimeSpan Backoff(int attempts) => DueWorkPublisher.Backoff(attempts);

    /// <summary>Publishes every changeset due now (and every end time due by now, by <see cref="DueWorkPublisher"/>).</summary>
    public Task<int> RunDueAsync(CancellationToken cancellationToken = default) => due.RunDueAsync(cancellationToken);
}
