using Aronia.Events;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>
/// The one place that decides a submission is passed on: the endpoint, a spam check that ends later and "not spam" all
/// reach it, and only the transaction that claims it writes the event and queues the email job. A submission that came in
/// while the database was restored is suppressed and is never passed on later.
/// </summary>
internal static class FormPassOn
{
    /// <summary>The code actor the submission endpoint passes events on as.</summary>
    public const string ActorName = "forms.submit";

    /// <summary>
    /// Passes a non-spam submission on in <paramref name="session"/>'s transaction: writes <c>form.submitted</c> and
    /// queues the email job. Returns true when this call passed it on and false when it was spam, suppressed or
    /// already passed on.
    /// </summary>
    public static async ValueTask<bool> PassOnAsync(IStorageSession session, EventCatalog catalog, IJobQueue jobs, Actor actor,
        FormSubmissionRow row, bool outboundAllowed, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(row);
        if (!outboundAllowed)
        {
            await session.Forms.SuppressPassOnAsync(row.Id, cancellationToken).ConfigureAwait(false);
            return false;
        }
        if (row.Spam)
        {
            return false;
        }
        if (!await session.Forms.TryClaimPassOnAsync(row.Id, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        await catalog.AppendAsync(session, FormsEvents.Submitted, null, null, actor,
            new FormSubmittedPayload(row.Id, row.FormId, row.Site, row.Locale),
            FormsJsonContext.Default.FormSubmittedPayload, at, cancellationToken: cancellationToken).ConfigureAwait(false);
        await jobs.QueueAsync<FormSubmissionEmailJob, FormSubmissionEmailInput>(
            new FormSubmissionEmailInput(row.Id),
            new JobQueueOptions { ConcurrencyKey = FormSubmissionEmailJob.ConcurrencyKey(row.Id) },
            cancellationToken).ConfigureAwait(false);
        return true;
    }
}
