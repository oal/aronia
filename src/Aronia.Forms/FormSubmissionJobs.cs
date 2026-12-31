using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Jobs;
using Aronia.Operations.Users;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Forms;

/// <summary>
/// Makes the forms package's tables at startup, as the statistics module makes its own. A host that serves a site
/// alone writes nothing.
/// </summary>
internal sealed class FormsStartup(IStorage storage) : IAroniaStartupTask
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Forms.EnsureAsync(cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task RunSiteOnlyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// <c>forms.prune</c> (destructive, daily): removes form submissions past their time, and the recipients of a deleted
/// form that has no submissions left. It runs on a restored database too, since removing what is past its time is
/// maintenance that sends nothing out. Its result holds only counts, never an answer or an address.
/// </summary>
internal sealed class FormsPruneJob : IJob
{
    private const int Batch = 1_000;

    public static JobDefinition Definition => new("forms.prune", "25 4 * * *")
    {
        Destructive = true,
        RunsWhenRestored = true,
        Description = "Remove form submissions past their time.",
        Timeout = TimeSpan.FromMinutes(10),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var now = context.Clock.GetUtcNow();
        var removed = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            int count;
            await using (var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
            {
                count = await session.Forms.PruneAsync(now, Batch, cancellationToken).ConfigureAwait(false);
                await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            removed += count;
            await context.HeartbeatAsync(cancellationToken).ConfigureAwait(false);
            if (count < Batch)
            {
                break;
            }
        }
        // Recipients of a form whose entry is gone for good go too, and so do those of a deleted form with no
        // submissions left; a form that was never deleted, and a deleted form with submissions, keep theirs.
        int recipients;
        await using (var session = await context.Storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            recipients = await session.Forms.DeleteRecipientsWithoutFormAsync(cancellationToken).ConfigureAwait(false);
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        // Only counts: a job run's result is readable by anyone who may read job runs.
        return new JsonObject { ["submissions"] = removed, ["recipients"] = recipients };
    }
}

/// <summary>Who handled a submission is removed when that user is deleted (<c>users.delete</c> asks every <see cref="IUserRecords"/>).</summary>
internal sealed class FormsUserRecords(IStorage storage) : IUserRecords
{
    public async Task DeleteUserAsync(string userId, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        await session.Forms.ClearHandledByAsync(userId, cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
