using Microsoft.Extensions.Logging;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Assistant;

/// <summary>
/// A person's one running turn (docs/spec/08-agents.md#one-turn-at-a-time): a row in <c>assistant_turns</c> with a short
/// lease, renewed while the turn runs, so it holds across replicas and sessions, no transaction or connection stays open
/// through a model call, and a host that dies blocks the person for half a minute at most. Disposing it ends the turn.
/// </summary>
internal sealed partial class AssistantTurnLease : IAsyncDisposable
{
    private readonly IAssistantUsageStore _store;
    private readonly AssistantOptions _options;
    private readonly ILogger _logger;
    private readonly string _user;
    private readonly Guid _turn = Guid.NewGuid();
    private readonly CancellationTokenSource _ended = new();
    private Task _renewing = Task.CompletedTask;

    private AssistantTurnLease(IAssistantUsageStore store, AssistantOptions options, ILogger logger, string user)
    {
        _store = store;
        _options = options;
        _logger = logger;
        _user = user;
    }

    /// <summary>Takes the person's turn, waiting a moment for one that is just ending; refused with <c>turnRunning</c> while another runs.</summary>
    public static async Task<AssistantTurnLease> TakeAsync(IAssistantUsageStore store, AssistantOptions options, ILogger logger, string user, CancellationToken ct)
    {
        var lease = new AssistantTurnLease(store, options, logger, user);
        var taken = false;
        try
        {
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!(taken = await lease.HoldAsync(ct).ConfigureAwait(false)))
            {
                if (waited.Elapsed >= options.TurnWait)
                {
                    throw Fail.Conflict(ConflictReason.TurnRunning, "The assistant is already answering you, in this tab or another.",
                        "Wait until it is done, or stop it, then send this again.");
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!taken)
            {
                // A statement the browser broke off may have taken it all the same.
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
        lease._renewing = lease.RenewAsync();
        return lease;
    }

    /// <summary>Keeps the turn for another lease; false when another turn took it (this one's lease ran out: the database was out of reach).</summary>
    public Task<bool> HoldAsync(CancellationToken ct) => _store.HoldTurnAsync(_user, _turn, _options.TurnLease, ct);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A renewal that failed is tried again; the turn checks the lease itself before each step.")]
    private async Task RenewAsync()
    {
        while (true)
        {
            try
            {
                await Task.Delay(_options.TurnLease / 3, _ended.Token).ConfigureAwait(false);
                await HoldAsync(_ended.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_ended.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogNotRenewed(_logger, ex);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The lease runs out by itself; the turn's own end stands.")]
    public async ValueTask DisposeAsync()
    {
        await _ended.CancelAsync().ConfigureAwait(false);
        await _renewing.ConfigureAwait(false);
        _ended.Dispose();
        try
        {
            await _store.ReleaseTurnAsync(_user, _turn, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogNotReleased(_logger, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A running assistant turn's lease couldn't be renewed; trying again.")]
    private static partial void LogNotRenewed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A finished assistant turn's lease couldn't be released; it runs out by itself.")]
    private static partial void LogNotReleased(ILogger logger, Exception exception);
}
