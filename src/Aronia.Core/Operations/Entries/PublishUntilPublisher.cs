namespace Aronia.Operations.Entries;

/// <summary>A thin name for the due-work worker's end-time side; <see cref="DueWorkPublisher"/> is the one place that processes due work.</summary>
public sealed class PublishUntilPublisher(DueWorkPublisher due)
{
    /// <summary>Takes down every end time due now (and processes every changeset due by now, by <see cref="DueWorkPublisher"/>).</summary>
    public Task<int> RunDueAsync(CancellationToken cancellationToken = default) => due.RunDueAsync(cancellationToken);
}
