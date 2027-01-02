using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aronia.Events;
using Aronia.Live;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Operations;

/// <summary>
/// Runs every operation the same way (docs/spec/06-api.md#the-operation-catalog): authorize through the policy,
/// validate the input, open a transaction, run the handler, append its events in the same transaction, then commit,
/// or roll back for a dry run. Around that: idempotency keys (a retry returns the stored result), confirm tokens (a
/// dry run hands one out, the real call claims it once and only if the state it read is unchanged), retries of
/// deadlocks and serialization failures, and spans and metrics named after the operation.
/// </summary>
public sealed partial class OperationExecutor(
    OperationCatalog catalog,
    IStorage storage,
    IOperationPolicy policy,
    IConfirmationPolicy confirmationPolicy,
    IChangesetPolicy changesetPolicy,
    SchemaRegistry registry,
    IServiceProvider services,
    TimeProvider clock,
    ILogger<OperationExecutor> logger)
{
    public static readonly ActivitySource ActivitySource = new("Aronia.Operations");

    public static readonly Meter Meter = new("Aronia.Operations");

    private static readonly Counter<long> Executions = Meter.CreateCounter<long>("aronia.operation.executions", description: "Operations run, by operation and outcome");

    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("aronia.operation.duration", "ms", "How long operations take, by operation and outcome");

    /// <summary>How long a confirm token from a dry run stays valid.</summary>
    public static readonly TimeSpan ConfirmTokenLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a result is kept under its idempotency key.</summary>
    public static readonly TimeSpan IdempotencyLifetime = TimeSpan.FromHours(24);

    public OperationCatalog Catalog => catalog;

    private Changesets.IApprovalPolicy Approvals =>
        services.GetService(typeof(Changesets.IApprovalPolicy)) as Changesets.IApprovalPolicy ?? new Changesets.ApprovalPolicy(new Changesets.ApprovalOptions());

    internal IStorage Storage => storage;

    /// <summary>Whether this host may work now (<see cref="SchemaView.AcceptsWork"/>).</summary>
    internal bool AcceptsWork => registry.AcceptsWork;

    /// <summary>
    /// Refuses what the host can't do beside the applied model (docs/spec/04-schema.md#applying-plans): writes while the code's
    /// schema waits to be applied, writes beside a newer model it can't safely run beside, and reads of content too while it
    /// can't read the applied manifest at all.
    /// </summary>
    private static void EnsureSchema(OperationDescriptor operation, SchemaView view)
    {
        var aboutSchema = operation.Name.StartsWith("schema.", StringComparison.Ordinal);
        if (operation.Metadata.Effect == Effect.Read)
        {
            if (operation.Metadata.Scope == Scopes.ContentRead && operation.Name is not ("schema.get" or "system.status" or "access.mine"))
            {
                view.EnsureReadable();
            }
            return;
        }
        if (!aboutSchema || !view.CanRead)
        {
            // An outdated host's schema.apply says itself what the newer model changed.
            view.EnsureAcceptsWork();
        }
        if (!view.IsApplied && !aboutSchema)
        {
            throw Fail.Unavailable(UnavailableReason.SchemaPending,
                "The content model's schema hasn't been applied to this database yet.",
                "Run 'schema.apply', or restart the host so it applies the schema plan at startup.");
        }
    }

    /// <summary>
    /// The executor's refusal of an agent or the assistant for an operation marked <see cref="OperationMetadata.NoAgents"/>:
    /// checked before the policy, so it holds whichever policy the host registered, for dry runs and stored results alike.
    /// </summary>
    internal static Problem? AgentRefusal(Actor actor, OperationDescriptor operation)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(operation);
        return operation.Metadata.NoAgents && (actor.Agent || actor.IsAssistant)
            ? Fail.Refused(RefusedReason.AgentNotAllowed,
                $"Only people and the site's own code can run '{operation.Name}': an agent or the assistant can't.",
                "Do it yourself in the admin, or don't try to reach the same result through another operation.").Problem
            : null;
    }

    /// <summary>
    /// Runs work as an operation's transaction outside a call (a chunk of a run): the same context, events and retries
    /// as a call. The run's call was authorized when it started; each transaction checks its actor again first
    /// (<see cref="Access.StoredActors"/>: the user's access lock shared, the user still there and enabled, the token not
    /// revoked, rights read again), so a run stops (failing as <c>unauthenticated</c>) once its user is deleted or disabled,
    /// and then authorizes the operation's input again with the rights read now (the policy, as for a call, with
    /// <see cref="IRequiresPermissions"/>), so a run stops (failing as <c>refused</c>, and audited) once its user lost the
    /// rights it needs: an editor demoted to viewer writes no further chunk and publishes nothing.
    /// </summary>
    internal async Task RunInTransactionAsync(OperationDescriptor operation, Actor actor, object input, Func<OperationContext, CancellationToken, ValueTask> work,
        CancellationToken cancellationToken)
    {
        var access = (Access.AccessOptions)services.GetService(typeof(Access.AccessOptions))!;
        // A run's chunk waits for an operation over very many entries as long as it takes, rather than failing the run: its
        // worker keeps the lease meanwhile, and a cancel or shutdown stops the wait.
        var busy = new EntriesBusy(logger, storage, Timeout.InfiniteTimeSpan);
        EntriesTurn? turn = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var given = turn;
                turn = null;
                await using var session = await storage.BeginAsync(given, cancellationToken).ConfigureAwait(false);
                var current = await Access.StoredActors.RecheckAsync(session, access, actor, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
                if (AgentRefusal(current, operation) is { } denied)
                {
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    throw new ProblemException(denied);
                }
                if (await policy.AuthorizeAsync(current, operation, input, cancellationToken).ConfigureAwait(false) is { } refusal)
                {
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    throw new ProblemException(refusal);
                }
                var view = registry.View;
                view.EnsureAcceptsWork();
                var context = new OperationContext(operation, current, false, clock, session, registry, changesetPolicy, services, confirmed: false, view)
                {
                    Policy = policy,
                    LimitPermissions = OperationContext.LimitPermissionsOf(operation, input),
                    Approvals = Approvals,
                    Access = access,
                };
                try
                {
                    await work(context, cancellationToken).ConfigureAwait(false);
                    await Changesets.ChangesetReviews.FlushWritesAsync(context, cancellationToken).ConfigureAwait(false);
                    if (context.Events.Count > 0)
                    {
                        await session.Events.AppendAsync(context.Events, cancellationToken).ConfigureAwait(false);
                    }
                    await AgentPresence.RecordAsync(context, cancellationToken).ConfigureAwait(false);
                    await session.CommitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    throw;
                }
                foreach (var callback in context.CommittedCallbacks)
                {
                    callback();
                }
                await RunCommittedAsync(operation.Name, context, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxAttempts && RunsAgain(ex))
            {
                LogRetrying(logger, operation.Name, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds((10 << attempt) + Random.Shared.Next(10)), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ProblemException && storage.IsEntriesBusy(ex))
            {
                // Not a deadlock, so not an attempt.
                attempt--;
                turn = await busy.WaitAsync(ex, operation.Name, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (storage.IsBusy(ex))
            {
                // As with every entry's lock above: a run's chunk waits as long as it takes. Not a deadlock, so not an attempt.
                LogWaitingAgain(logger, operation.Name);
                attempt--;
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.Refused)
            {
                await RecordRefusalAsync(operation, actor, ex.Problem, ex.Entry, () => InputJson(operation, input)).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is not ProblemException && storage.IsOutOfLocks(ex))
            {
                LogOutOfLocks(logger, ex, operation.Name);
                throw Fail.LockTableFull();
            }
        }
    }

    /// <summary>Runs an operation and returns its result.</summary>
    public async Task<TResult> ExecuteAsync<TResult>(IOperation<TResult> operation, ExecutionOptions options, CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(catalog.Get(operation.GetType()), operation, options, cancellationToken).ConfigureAwait(false);
        return (TResult)result!;
    }

    /// <summary>Runs an operation found by descriptor, for surfaces that bind input generically.</summary>
    public async Task<object?> ExecuteAsync(OperationDescriptor operation, object input, ExecutionOptions options, CancellationToken cancellationToken = default) =>
        (await RunAsync(operation, input, options, cancellationToken).ConfigureAwait(false)).Result;

    /// <summary>
    /// Binds JSON input as <see cref="BindInput"/> does, after replacing the paths and URLs it names entries by with their
    /// ids (<see cref="Content.EntryAliases"/>): what the HTTP and MCP surfaces call. An actor who may not run the operation at
    /// all is refused (and audited) before anything is looked up, and paths are looked up in the sites the actor reads.
    /// </summary>
    public async ValueTask<object> BindInputAsync(OperationDescriptor operation, JsonObject input, Actor actor, CancellationToken cancellationToken)
    {
        actor = await CurrentAsync(actor, cancellationToken).ConfigureAwait(false);
        await EnsureMayAsync(operation, input, actor, cancellationToken).ConfigureAwait(false);
        RefuseNul(operation, input); // before the aliases, which look paths up
        await Content.EntryAliases.ResolveAsync(storage, registry, actor, services.GetService(typeof(Content.IUrlSites)) as Content.IUrlSites,
            catalog.InputSchema(operation), input, cancellationToken).ConfigureAwait(false);
        return Bind(operation, input); // the aliases put only ids in
    }

    /// <summary>
    /// Binds JSON input as <see cref="BindInputAsync"/> does and runs it: what a surface that takes idempotency keys or
    /// confirm tokens calls. Where the input names an entry by path, a key or a used token is looked up before the path is,
    /// and compared with the input as sent, since the first call may have taken the path away, or another page may have taken it since.
    /// </summary>
    public async Task<OperationOutcome> BindAndRunAsync(OperationDescriptor operation, JsonObject input, ExecutionOptions options, CancellationToken cancellationToken = default)
    {
        var sent = AsSent(operation, input, options);
        if (sent is not null)
        {
            options = options with { SentHash = sent.Hash };
            var started = Stopwatch.GetTimestamp();
            if (await IsStoredAsync(options, cancellationToken).ConfigureAwait(false) &&
                await ProbeAsync(operation, sent, options, cancellationToken).ConfigureAwait(false) is { } replay)
            {
                return Answered(operation, options, replay, started);
            }
        }
        object bound;
        try
        {
            bound = await BindInputAsync(operation, input, options.Actor, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (sent is not null)
        {
            // Another call with the key or token may have committed since the lookup, and taken the path away.
            var caller = new Caller(options.Actor);
            var started = Stopwatch.GetTimestamp();
            if (await ReplayAfterFailureAsync(operation, sent.StandIn, options, caller, ex, cancellationToken).ConfigureAwait(false) is not { } first)
            {
                throw;
            }
            return Answered(operation, options, Withhold(caller, first), started);
        }
        return await RunAsync(operation, bound, options, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A write's input as it was sent, for one that names entries by path: <paramref name="Hash"/> is what its idempotency key
    /// or used confirm token is bound to. <paramref name="StandIn"/> has an id made from each path's text where the path was, so it names no entry
    /// there is: it is only for the checks of a replay lookup, and never goes to anything that runs, records, logs or answers.
    /// </summary>
    private sealed record SentInput(object StandIn, string Hash);

    /// <summary>
    /// The input as sent, of a real write with an idempotency key or confirm token that names entries by path: the same text gives the same
    /// hash, and another path, or the entry's id, another. Null for every other call, and for input that doesn't bind (which
    /// fails as it would without this).
    /// </summary>
    private SentInput? AsSent(OperationDescriptor operation, JsonObject input, ExecutionOptions options)
    {
        if (options.DryRun || (options.IdempotencyKey is null && options.ConfirmToken is null) || operation.Metadata.Effect == Effect.Read)
        {
            return null;
        }
        var schema = catalog.InputSchema(operation);
        // Looked for before the copy: most writes name no path, and an input can be large.
        if (!InputBinding.EntryRefs(schema, input).Any(r => Content.EntryAliases.IsAlias(r.Text)))
        {
            return null;
        }
        var copy = (JsonObject)input.DeepClone();
        foreach (var (text, replace) in InputBinding.EntryRefs(schema, copy).Where(r => Content.EntryAliases.IsAlias(r.Text)))
        {
            replace(new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16)).ToString());
        }
        try
        {
            var standIn = BindInput(operation, copy);
            return new SentInput(standIn, InputHash(operation, standIn));
        }
        catch (ProblemException)
        {
            return null;
        }
    }

    /// <summary>
    /// The stored result that answers a call before its paths are looked up, or null. Records nothing and refuses nothing: a
    /// call that isn't answered here goes on as written, and says what is wrong with it about what the caller named.
    /// </summary>
    private async Task<OperationOutcome?> ProbeAsync(OperationDescriptor operation, SentInput sent, ExecutionOptions options, CancellationToken cancellationToken)
    {
        var caller = new Caller(options.Actor);
        try
        {
            return await LookupReplayAsync(operation, sent.StandIn, options, caller, cancellationToken).ConfigureAwait(false) is { } found ? Withhold(caller, found) : null;
        }
        catch (ProblemException)
        {
            return null;
        }
    }

    /// <summary>Counts and traces a call that a stored result answered.</summary>
    private static OperationOutcome Answered(OperationDescriptor operation, ExecutionOptions options, OperationOutcome replay, long started)
    {
        using var activity = StartActivity(operation, options);
        activity?.SetTag("aronia.outcome", "ok");
        RecordExecution(operation, options, "ok", started);
        return replay;
    }

    /// <summary>Whether anything is stored for the call: under its idempotency key, or under a used confirm token's sent input.</summary>
    private async Task<bool> IsStoredAsync(ExecutionOptions options, CancellationToken cancellationToken)
    {
        if (options.IdempotencyKey is { } key)
        {
            ValidateKey(key);
        }
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        if (options.IdempotencyKey is { } idempotency &&
            await session.Operations.GetIdempotencyAsync(options.Actor.Id, idempotency, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false) is not null)
        {
            return true;
        }
        if (options.ConfirmToken is not { } token || options.SentHash is not { } sentHash)
        {
            return false;
        }
        return await session.Operations.GetConfirmTokenAsync(HashToken(token), cancellationToken).ConfigureAwait(false)
            is { UsedAt: not null, SentHash: { } sent } && sent == sentHash;
    }

    /// <summary>How large each operation's input may be here.</summary>
    public OperationLimits Limits { get; } = services.GetService(typeof(OperationLimits)) as OperationLimits ?? new();

    /// <summary>
    /// Refuses an actor who may not run the operation whatever its input: what a surface asks before it reads a body, whose size is then
    /// that of what the actor may do. <paramref name="known"/> is what the surface has of the input already (a route's values).
    /// </summary>
    public async Task EnsureMayAsync(OperationDescriptor operation, JsonObject known, Actor actor, CancellationToken cancellationToken)
    {
        if (AgentRefusal(actor, operation) is { } denied)
        {
            await RecordRefusalAsync(operation, actor, denied, null, () => known).ConfigureAwait(false);
            throw new ProblemException(denied);
        }
        if (await policy.AuthorizeAsync(actor, operation, IOperationPolicy.NoInput, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            await RecordRefusalAsync(operation, actor, refusal, null, () => known).ConfigureAwait(false);
            throw new ProblemException(refusal);
        }
    }

    /// <summary>
    /// Binds JSON input (from any surface) to an operation's input record: validated against the operation's input
    /// JSON Schema, its errors reported with pointers (<see cref="InputBinding.MaxErrors"/> at most), then deserialized.
    /// </summary>
    public object BindInput(OperationDescriptor operation, JsonObject input)
    {
        RefuseNul(operation, input);
        return Bind(operation, input);
    }

    private object Bind(OperationDescriptor operation, JsonObject input)
    {
        var errors = InputBinding.Validate(catalog.InputSchema(operation), input);
        if (errors.Count > 0)
        {
            var reason = errors.All(e => e.Code == "badRef") ? UsageReason.BadRef : UsageReason.BadInput;
            throw Fail.Usage(reason, $"The input for '{operation.Name}' is invalid: {errors[0].Pointer} {errors[0].Message}".Replace("  ", " ", StringComparison.Ordinal) + InputBinding.More(errors.Count),
                $"See GET /api/authoring/v1/operations/{operation.Name} for the input schema.", errors);
        }
        try
        {
            return input.Deserialize(catalog.InputInfo(operation)) ?? throw Fail.Usage(UsageReason.BadInput, "The request has no input.");
        }
        catch (JsonException ex)
        {
            var pointer = ex.Path is { Length: > 1 } path ? "/" + path.TrimStart('$', '.').Replace('.', '/') : "";
            throw Fail.Usage(UsageReason.BadInput, $"The input for '{operation.Name}' is invalid: {ex.Message}",
                $"See GET /api/authoring/v1/operations/{operation.Name} for the input schema.",
                [new ProblemError(pointer, "badInput", ex.Message)]);
        }
    }

    /// <summary>No input carries a NUL character: storage can't hold one, so it is a usage problem here, not a 500 later.</summary>
    private static void RefuseNul(OperationDescriptor operation, JsonObject input)
    {
        if (InputBinding.FindNul(input) is { } pointer)
        {
            throw Fail.Usage(UsageReason.BadInput, $"The input for '{operation.Name}' is invalid: {pointer} holds a NUL character.",
                "Remove the U+0000 character; no text Aronia stores can hold one.", [new ProblemError(pointer, "badInput", "holds a NUL character")]);
        }
    }

    /// <summary>Runs an operation and returns its outcome: the result, and whether it was replayed, repeated or needs confirming.</summary>
    public async Task<OperationOutcome> RunAsync(OperationDescriptor operation, object input, ExecutionOptions options, CancellationToken cancellationToken = default) =>
        (await RunAsync(operation, input, options, lookupOnly: false, cancellationToken).ConfigureAwait(false))!;

    /// <summary>
    /// Runs an operation and returns its result, confirming it when it needs confirming: a dry run first, then the call
    /// with the token that gave. A retry with an idempotency key whose first call stored a result returns that result
    /// without a dry run. An operation that needs no confirmation runs too. The dry run's result and token aren't
    /// returned; a change between the two calls fails as <c>conflict</c>/<c>approvalStale</c> and changes nothing.
    /// It refuses <see cref="ExecutionOptions.DryRun"/> and a caller's own <see cref="ExecutionOptions.ConfirmToken"/>
    /// with an <see cref="ArgumentException"/>: use
    /// <see cref="ExecuteAsync{TResult}(IOperation{TResult}, ExecutionOptions, CancellationToken)"/> for a dry run, and
    /// let this method obtain the confirm token.
    /// </summary>
    public async Task<TResult> ExecuteConfirmedAsync<TResult>(IOperation<TResult> operation, ExecutionOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(options);
        if (options.DryRun)
        {
            throw new ArgumentException("ExecuteConfirmedAsync runs the operation for real and makes its own dry run: DryRun must be false. Use ExecuteAsync for a dry run.", nameof(options));
        }
        if (options.ConfirmToken is not null)
        {
            throw new ArgumentException("ExecuteConfirmedAsync obtains its confirm token from its own dry run: ConfirmToken must be null.", nameof(options));
        }
        var descriptor = catalog.Get(operation.GetType());
        if (options.IdempotencyKey is { } key)
        {
            ValidateKey(key);
            // A retry with a key that already stored a result is answered before the dry run: the dry run of what is
            // already done would likely fail.
            if (await RunAsync(descriptor, operation, options, lookupOnly: true, cancellationToken).ConfigureAwait(false) is { } replay)
            {
                return (TResult)replay.Result!;
            }
        }
        OperationOutcome? dry;
        try
        {
            dry = await RunAsync(descriptor, operation, options with { DryRun = true }, lookupOnly: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (options.IdempotencyKey is not null && ex is not OperationCanceledException)
        {
            // Another call with the same key may have committed between our lookup and the dry run: answer as a replay
            // if it did, rather than the dry run failing on what is already done.
            if (await RunAsync(descriptor, operation, options, lookupOnly: true, cancellationToken).ConfigureAwait(false) is { } replay)
            {
                return (TResult)replay.Result!;
            }
            throw;
        }
        var done = await RunAsync(descriptor, operation, options with { DryRun = false, ConfirmToken = dry!.ConfirmToken }, lookupOnly: false, cancellationToken)
            .ConfigureAwait(false);
        return (TResult)done!.Result!;
    }

    private async Task<OperationOutcome?> RunAsync(OperationDescriptor operation, object input, ExecutionOptions options, bool lookupOnly, CancellationToken cancellationToken)
    {
        var caller = new Caller(options.Actor);
        if (lookupOnly)
        {
            var looked = Stopwatch.GetTimestamp();
            OperationOutcome? replay;
            try
            {
                replay = await LookupReplayAsync(operation, input, options, caller, cancellationToken).ConfigureAwait(false) is { } found ? Withhold(caller, found) : null;
            }
            catch (Exception ex)
            {
                using var failureActivity = StartActivity(operation, options);
                var replacement = await RecordFailureAsync(failureActivity, operation, input, options, caller, ex, looked).ConfigureAwait(false);
                if (replacement is not null)
                {
                    throw replacement;
                }
                throw;
            }
            if (replay is null)
            {
                return null;
            }
            using var replayActivity = StartActivity(operation, options);
            replayActivity?.SetTag("aronia.outcome", "ok");
            RecordExecution(operation, options, "ok", looked);
            return replay;
        }

        using var activity = StartActivity(operation, options);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var ran = Withhold(caller, await RunCheckedAsync(operation, input, options, caller, cancellationToken).ConfigureAwait(false));
            activity?.SetTag("aronia.outcome", "ok");
            RecordExecution(operation, options, "ok", started);
            return ran;
        }
        catch (Exception ex)
        {
            var failure = ex;
            try
            {
                if (await ReplayAfterFailureAsync(operation, input, options, caller, ex, cancellationToken).ConfigureAwait(false) is { } first)
                {
                    var replayed = Withhold(caller, first);
                    activity?.SetTag("aronia.outcome", "ok");
                    RecordExecution(operation, options, "ok", started);
                    return replayed;
                }
            }
            catch (ProblemException reused)
            {
                failure = reused;
            }
            var replacement = await RecordFailureAsync(activity, operation, input, options, caller, failure, started).ConfigureAwait(false);
            if (replacement is not null)
            {
                throw replacement;
            }
            if (!ReferenceEquals(failure, ex))
            {
                throw failure;
            }
            throw;
        }
    }

    /// <summary>
    /// Looks an idempotency key and a confirm token up again for a call that failed: another call with either may have
    /// committed since this one looked, and this one then failed on what that did (a changeset already abandoned, say). That
    /// call stored its result in the transaction that made the change, so a new read sees both or neither. Returns the stored
    /// result, with the checks a retry makes, and throws where the key was used for a different request. Otherwise null: the
    /// call's own failure stands.
    /// </summary>
    private async Task<OperationOutcome?> ReplayAfterFailureAsync(OperationDescriptor operation, object input, ExecutionOptions options, Caller caller,
        Exception failure, CancellationToken cancellationToken)
    {
        if (failure is OperationCanceledException || cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        try
        {
            // Null for a dry run, a read and a call without a key or token.
            return await LookupReplayAsync(operation, input, options, caller, cancellationToken).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Reason == ReasonRef.From(ConflictReason.IdempotencyKeyReused).Reason)
        {
            throw;
        }
        catch (ProblemException)
        {
            // The call may not be made as things are now, or the lookup waited too long: what already failed says more than
            // either.
            return null;
        }
        catch (OperationCanceledException)
        {
            // Whoever called went away: how the call itself ended still stands, and is recorded.
            return null;
        }
        catch (Exception ex)
        {
            LogReplayLookupFailed(logger, ex, operation.Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Operation} failed, and looking for an earlier call's result failed too")]
    private static partial void LogReplayLookupFailed(ILogger logger, Exception exception, string operation);

    private static Activity? StartActivity(OperationDescriptor operation, ExecutionOptions options)
    {
        var activity = ActivitySource.StartActivity($"aronia {operation.Name}");
        activity?.SetTag("aronia.operation", operation.Name);
        activity?.SetTag("aronia.effect", operation.Metadata.Effect.ToString());
        activity?.SetTag("aronia.dry_run", options.DryRun);
        activity?.SetTag("aronia.actor", options.Actor.Id);
        return activity;
    }

    private static void RecordExecution(OperationDescriptor operation, ExecutionOptions options, string outcome, long started)
    {
        var tags = new TagList { { "aronia.operation", operation.Name }, { "aronia.outcome", outcome }, { "aronia.dry_run", options.DryRun } };
        Executions.Add(1, tags);
        Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
    }

    private OperationOutcome Withhold(Caller caller, OperationOutcome outcome) =>
        Entries.EntryLoader.Withholds(caller.Actor)
            ? outcome with { Result = Entries.EntryLoader.Withhold(caller.Actor, registry.View.Schema, outcome.Result) }
            : outcome;

    private async Task<ProblemException?> RecordFailureAsync(Activity? activity, OperationDescriptor operation, object input, ExecutionOptions options, Caller caller,
        Exception failure, long started)
    {
        var outcome = failure is ProblemException problemException ? problemException.Problem.Code.WireName() : "internal";
        ProblemException? replacement = null;
        if (failure is ProblemException failed)
        {
            activity?.SetTag("aronia.reason", failed.Problem.Reason);
            var problem = caller.Actor.Explain(failed.Problem);
            if (failed.Problem.Code == ProblemCode.Refused)
            {
                // The policy's and a rule's in a handler alike, once the operation's transaction has ended.
                await RecordRefusalAsync(operation, caller.Actor, problem, failed.Entry, () => InputJson(operation, input)).ConfigureAwait(false);
            }
            if (Entries.EntryLoader.Withholds(caller.Actor))
            {
                replacement = new ProblemException(Entries.EntryLoader.Withhold(caller.Actor, registry.View.Schema, problem)) { Entry = failed.Entry };
            }
            else if (!ReferenceEquals(problem, failed.Problem))
            {
                replacement = new ProblemException(problem) { Entry = failed.Entry };
            }
        }
        activity?.SetTag("aronia.outcome", outcome);
        RecordExecution(operation, options, outcome, started);
        return replacement;
    }

    /// <summary>Signs the actor in now, checks it may run the operation and that the input is valid, and makes the call's record.</summary>
    private async Task<Call> PrepareCallAsync(OperationDescriptor operation, object input, ExecutionOptions options, Caller caller, CancellationToken cancellationToken)
    {
        caller.Actor = await CurrentAsync(caller.Actor, cancellationToken).ConfigureAwait(false);
        if (AgentRefusal(caller.Actor, operation) is { } denied)
        {
            throw new ProblemException(denied);
        }
        var refusal = await policy.AuthorizeAsync(caller.Actor, operation, input, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            throw new ProblemException(refusal);
        }

        if (input is IValidatableOperation validatable && validatable.Validate().Take(InputBinding.MaxErrors).ToList() is { Count: > 0 } errors)
        {
            throw Fail.Usage(UsageReason.BadInput, errors[0].Message + InputBinding.More(errors.Count), errors: errors);
        }

        EnsureSchema(operation, registry.View);
        // Only a confirm token (the call's own, or one its dry run may issue) and an idempotency key are bound to the input. Hashed here, not
        // where it is compared: the token is issued after the handler, which may have taken values out of the input.
        var bound = options.DryRun || options.ConfirmToken is not null || options.IdempotencyKey is not null;
        var inputHash = bound && operation.Metadata.Effect != Effect.Read ? InputHash(operation, input) : null;
        var keyHash = options.SentHash ?? inputHash;
        return new Call(operation, input, options, caller, inputHash, keyHash);
    }

    /// <summary>
    /// The stored result of an earlier call with this idempotency key or confirm token, or null. The same checks a call makes
    /// come first, so a caller who may no longer run the operation is refused rather than given the stored answer.
    /// </summary>
    private async Task<OperationOutcome?> LookupReplayAsync(OperationDescriptor operation, object input, ExecutionOptions options, Caller caller,
        CancellationToken cancellationToken)
    {
        var (key, token) = (options.IdempotencyKey, options.ConfirmToken);
        if (options.DryRun || operation.Metadata.Effect == Effect.Read || (key is null && token is null))
        {
            return null;
        }
        var call = await PrepareCallAsync(operation, input, options, caller, cancellationToken).ConfigureAwait(false);
        if (key is not null)
        {
            ValidateKey(key);
            if (await ReplayAsync(call, key, cancellationToken).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }
        }
        if (token is null)
        {
            return null;
        }
        var row = await CheckConfirmTokenAsync(call, token, cancellationToken).ConfigureAwait(false);
        return row.UsedAt is null ? null : await RepeatedAsync(call, row, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Who runs an operation, with the rights read last: what everything about the call goes by.</summary>
    private sealed class Caller(Actor actor)
    {
        public Actor Actor { get; set; } = actor;
    }

    private Tokens.TokenAuthenticator? _authenticator;

    private Tokens.TokenAuthenticator Authenticator =>
        _authenticator ??= (Tokens.TokenAuthenticator)(services.GetService(typeof(Tokens.TokenAuthenticator)) ?? throw new InvalidOperationException("No TokenAuthenticator is registered."));

    /// <summary>
    /// The actor as a request that arrived now would sign in, or an <c>unauthenticated</c> problem (docs/spec/09-security.md#identity).
    /// Every operation goes through it, so a surface needn't: one that waited after signing its caller in (for a body, for a person)
    /// and then does something other than run operations asks here itself.
    /// </summary>
    public ValueTask<Actor> CurrentAsync(Actor actor, CancellationToken cancellationToken = default) => Authenticator.CurrentAsync(actor, cancellationToken);

    /// <summary>
    /// The policy's check alone, for an endpoint that does expensive work before it can call <see cref="RunAsync"/> (an
    /// upload streams its file first): a caller the operation would refuse is refused (and audited) before any of it.
    /// </summary>
    public async Task AuthorizeAsync(OperationDescriptor operation, object input, Actor actor, CancellationToken cancellationToken = default)
    {
        actor = await CurrentAsync(actor, cancellationToken).ConfigureAwait(false);
        if (AgentRefusal(actor, operation) is { } denied)
        {
            await RecordRefusalAsync(operation, actor, denied, null, () => InputJson(operation, input)).ConfigureAwait(false);
            throw new ProblemException(denied);
        }
        var refusal = await policy.AuthorizeAsync(actor, operation, input, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            await RecordRefusalAsync(operation, actor, refusal, null, () => InputJson(operation, input)).ConfigureAwait(false);
            throw new ProblemException(refusal);
        }
        EnsureSchema(operation, registry.View);
    }

    private async Task<OperationOutcome> RunCheckedAsync(OperationDescriptor operation, object input, ExecutionOptions options, Caller caller,
        CancellationToken cancellationToken)
    {
        var call = await PrepareCallAsync(operation, input, options, caller, cancellationToken).ConfigureAwait(false);
        var isRead = operation.Metadata.Effect == Effect.Read;
        if (!isRead && !options.DryRun && options.IdempotencyKey is { } key)
        {
            ValidateKey(key);
            if (await ReplayAsync(call, key, cancellationToken).ConfigureAwait(false) is { } replay)
            {
                return replay;
            }
        }
        if (!isRead && !options.DryRun && options.ConfirmToken is { } token)
        {
            var row = await CheckConfirmTokenAsync(call, token, cancellationToken).ConfigureAwait(false);
            if (row.UsedAt is not null)
            {
                return await RepeatedAsync(call, row, cancellationToken).ConfigureAwait(false);
            }
            call.Confirm = row;
        }
        if (!options.DryRun && call.Confirm is null && ConfirmationRules.BeforeItRuns(operation.Metadata) && confirmationPolicy.RequiresConfirmation(caller.Actor, operation))
        {
            // Before the operation's preparation and handler: a rollback wouldn't take back what they send.
            throw Fail.NeedsConfirmation(NeedsConfirmationReason.ConfirmTokenRequired, "The operation needs confirming",
                $"'{operation.Name}' acts outside Aronia, and this client confirms that with the token from its dry run.",
                OperationContext.ConfirmHint(operation, caller.Actor));
        }
        if (!isRead && !options.DryRun && operation.Metadata.Effect == Effect.External && (call.Confirm is not null || options.IdempotencyKey is not null))
        {
            // What reaches outside can't be rolled back once it has acted: claim the key and the token durably in one
            // transaction, and check the state the token bound before the preparation or handler runs. A call that
            // fails after this needs a new key (and dry run, when it had a token).
            if (await ClaimExternalAsync(call, cancellationToken).ConfigureAwait(false) is { } repeat)
            {
                return repeat;
            }
            if (call.Confirm is not null)
            {
                try
                {
                    await CheckExternalStateAsync(call, cancellationToken).ConfigureAwait(false);
                }
                catch (ProblemException ex) when (call.KeyClaimed || call.ExternalClaimed)
                {
                    throw new ProblemException(WithSpentClaim(ex.Problem, call)) { Entry = ex.Entry };
                }
            }
        }

        var preparer = isRead ? null : Preparer(operation.Name);
        var preparations = 0;
        if (preparer is not null)
        {
            // Before the transaction, and once: a retry below runs the handler again on what it prepared, unless the handler says it is out of date.
            try
            {
                await PrepareAsync(preparer).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (operation.Metadata.Effect == Effect.External && (call.KeyClaimed || call.ExternalClaimed))
            {
                throw new ProblemException(WithSpentClaim(ex.Problem, call)) { Entry = ex.Entry };
            }
            if (!options.DryRun && operation.Metadata.Effect == Effect.External)
            {
                call.ExternalMayHaveActed = true;
            }
        }

        // Deadlocks and serialization failures roll the transaction back; the operation runs again from the start,
        // with a short randomised backoff (docs/spec/05-storage.md#transactions-and-concurrency).
        var busy = new EntriesBusy(logger, storage,
            call.Options.LockWait ?? (services.GetService(typeof(StorageOptions)) as StorageOptions)?.EntriesWait ?? TimeSpan.FromSeconds(30));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await BusyAsProblemAsync(operation.Name, () => RunOnceAsync(call, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts && RunsAgain(ex))
            {
                if (operation.Metadata.Effect == Effect.External && call.RealHandlerEntered && preparer is null && !call.HandlerOnlyWrites)
                {
                    // A handler that sends may already have acted: it is never run again under the same claim.
                    throw ExternalFailure(call, ex);
                }
                LogRetrying(logger, operation.Name, attempt);
                // Not on the TimeProvider: a test's fake clock would never let the retry run.
                await Task.Delay(TimeSpan.FromMilliseconds((10 << attempt) + Random.Shared.Next(10)), cancellationToken).ConfigureAwait(false);
            }
            catch (StalePreparationException ex)
            {
                if (preparer is null || preparations >= MaxAttempts || operation.Metadata.Effect == Effect.External)
                {
                    // A preparer already ran; preparing again could send outside a second time.
                    throw call.ExternalMayHaveActed ? ExternalFailure(call, ex.Problem) : ex.Problem;
                }
                // Rolled back, so nothing is held while it prepares again. Not a deadlock, so not an attempt.
                attempt--;
                await PrepareAsync(preparer).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ProblemException && storage.IsEntriesBusy(ex))
            {
                if (operation.Metadata.Effect == Effect.External && call.RealHandlerEntered && preparer is null && !call.HandlerOnlyWrites)
                {
                    throw ExternalFailure(call, ex);
                }
                // Not a deadlock, so not an attempt.
                attempt--;
                try
                {
                    call.Turn = await busy.WaitAsync(ex, operation.Name, cancellationToken).ConfigureAwait(false);
                }
                catch (ProblemException waited) when (call.ExternalMayHaveActed)
                {
                    throw ExternalFailure(call, waited);
                }
            }
            catch (Exception ex) when (ex is not ProblemException && storage.IsOutOfLocks(ex))
            {
                LogOutOfLocks(logger, ex, operation.Name);
                throw call.ExternalMayHaveActed ? ExternalFailure(call, ex) : Fail.LockTableFull();
            }
            catch (ProblemException ex) when (!call.ExternalMayHaveActed && (call.KeyClaimed || call.ExternalClaimed))
            {
                // The claim is spent, but nothing can have acted outside Aronia yet (a handler that only writes in its
                // transaction, or a failure before preparation or the handler ran).
                throw new ProblemException(WithSpentClaim(ex.Problem, call)) { Entry = ex.Entry };
            }
            catch (Exception ex) when (call.ExternalMayHaveActed && ex is not OperationCanceledException)
            {
                throw ExternalFailure(call, ex);
            }
        }

        async ValueTask PrepareAsync(IOperationPreparer by)
        {
            preparations++;
            call.Prepared = await by.PrepareAsync(input, new PreparationContext(caller.Actor, options.DryRun, storage, clock, call.Confirm?.StateHash), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A write's credential is asked about again as its transaction begins (docs/spec/09-security.md#identity): the request was
    /// authenticated before its body arrived, and by a cache that another host's revoke doesn't reach. The write then goes by the
    /// expiry and the rights read here, and is refused where they don't allow it any more. A user's write excludes the
    /// user's deletion and every change of their rights too: it takes the user's access lock shared before anything is read, and
    /// what changes a user's access (<see cref="IChangesAccess"/>) takes that user's exclusive, so it waits for writes in flight
    /// (a deletion then removes what they made), and a write that got the lock after it committed goes by the rights left: refused
    /// when its token is gone, so nothing is made for (or names) a deleted user, and unable to put back what was taken away.
    /// </summary>
    private async ValueTask EnsureStillSignedInAsync(IStorageSession session, Call call, CancellationToken cancellationToken)
    {
        var actor = call.Actor;
        var self = actor.Kind == ActorKind.User ? actor.Id : null;
        var changed = (call.Input as IChangesAccess)?.AccessOf;
        // In id order, and once for a user who changes their own access, so two calls never each hold what the other waits for.
        foreach (var user in new[] { self, changed }.OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            await session.Identity.LockUserAccessAsync(user, exclusive: user == changed, cancellationToken).ConfigureAwait(false);
        }
        var current = await Authenticator.CurrentAsync(session, actor, cancellationToken).ConfigureAwait(false);
        call.Actor = current;
        if (AgentRefusal(current, call.Operation) is { } denied)
        {
            throw new ProblemException(denied);
        }
        // The policy has said yes to the rights it was asked about: it is asked again only about others.
        var same = current.Permissions.SequenceEqual(actor.Permissions, StringComparer.Ordinal) &&
            (current.Grants is null ? actor.Grants is null : actor.Grants is not null && current.Grants.SequenceEqual(actor.Grants));
        if (!same && await policy.AuthorizeAsync(current, call.Operation, call.Input, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            throw new ProblemException(refusal);
        }
    }

    /// <summary>
    /// A wait for what another transaction holds that ran out (<see cref="IStorage.IsBusy"/>) is the call's answer, never a
    /// reason to run it again: that would only wait again.
    /// </summary>
    private async Task<T> BusyAsProblemAsync<T>(string operation, Func<Task<T>> run)
    {
        try
        {
            return await run().ConfigureAwait(false);
        }
        // Every entry's lock is waited for again by the caller, which queues for it.
        catch (Exception ex) when (storage.IsBusy(ex) && (ex is ProblemException || !storage.IsEntriesBusy(ex)))
        {
            LogBusy(logger, operation, ex.Message);
            if (ex is ProblemException)
            {
                throw;
            }
            throw Fail.WriteBusy("something this write needs");
        }
    }

    /// <summary>Attempts per operation when the database reports a deadlock or a serialization failure, or what the operation decided by changed (<see cref="ProblemException.RunAgain"/>).</summary>
    public const int MaxAttempts = 4;

    private bool RunsAgain(Exception ex) => ex is ProblemException problem ? problem.RunAgain : storage.IsTransient(ex);

    private sealed class Call(OperationDescriptor operation, object input, ExecutionOptions options, Caller caller, string? inputHash, string? keyHash)
    {
        public OperationDescriptor Operation { get; } = operation;

        public object Input { get; } = input;

        public ExecutionOptions Options { get; } = options;

        /// <summary>Who runs it, as last read; <see cref="ExecutionOptions.Actor"/> is who the surface signed in.</summary>
        public Actor Actor
        {
            get => caller.Actor;
            set => caller.Actor = value;
        }

        /// <summary>What a confirm token is bound to: the input as it runs. Null for a call that has no token or key and issues none.</summary>
        public string? InputHash { get; } = inputHash;

        /// <summary>What an idempotency key is bound to: the input as it was sent (<see cref="ExecutionOptions.SentHash"/>).</summary>
        public string? KeyHash { get; } = keyHash;

        public ConfirmTokenRow? Confirm { get; set; }

        /// <summary>This call claimed its confirm token durably before acting (an external operation).</summary>
        public bool ExternalClaimed { get; set; }

        /// <summary>This call claimed its idempotency key durably before acting (an external operation).</summary>
        public bool KeyClaimed { get; set; }

        /// <summary>The real handler of an external operation has been entered.</summary>
        public bool RealHandlerEntered { get; set; }

        /// <summary>An external operation has reached the point where it may have acted outside Aronia.</summary>
        public bool ExternalMayHaveActed { get; set; }

        /// <summary>The turn the next attempt waits for every entry's lock in (<see cref="IStorage.WaitForEntriesAsync"/>).</summary>
        public EntriesTurn? Turn { get; set; }

        /// <summary>What the operation's <see cref="IOperationPreparer"/> did before the transaction.</summary>
        public object? Prepared { get; set; }

        /// <summary>An external operation whose handler only writes in its transaction, so a failure in it hasn't acted outside Aronia.</summary>
        public bool HandlerOnlyWrites { get; } = input is IExternalHandlerWritesOnly;
    }

    private Dictionary<string, IOperationPreparer>? _preparers;

    private IOperationPreparer? Preparer(string operation) =>
        (_preparers ??= ((services.GetService(typeof(IEnumerable<IOperationPreparer>)) as IEnumerable<IOperationPreparer>) ?? [])
            .ToDictionary(p => p.Operation, StringComparer.Ordinal)).GetValueOrDefault(operation);

    private async Task<OperationOutcome> RunOnceAsync(Call call, CancellationToken cancellationToken)
    {
        var (operation, options) = (call.Operation, call.Options);
        var isRead = operation.Metadata.Effect == Effect.Read;
        using var turn = call.Turn;
        call.Turn = null;
        await using var session = isRead
            ? await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false)
            : await storage.BeginAsync(turn, cancellationToken).ConfigureAwait(false);
        session.LimitLockWaits(call.Options.LockWait);
        // Checked on the view the operation then goes by: another may have come since the call began (a lock it waited for, a retry).
        var view = registry.View;
        EnsureSchema(operation, view);
        try
        {
            if (!isRead)
            {
                await EnsureStillSignedInAsync(session, call, cancellationToken).ConfigureAwait(false);
            }
            var context = new OperationContext(operation, call.Actor, options.DryRun, clock, session, registry, changesetPolicy, services, call.Confirm is not null, view)
            {
                Policy = policy,
                LimitPermissions = OperationContext.LimitPermissionsOf(operation, call.Input),
                ConfirmsPublishedChanges = confirmationPolicy.RequiresConfirmation(call.Actor, operation),
                Approvals = Approvals,
                Access = services.GetService(typeof(Access.AccessOptions)) as Access.AccessOptions ?? new(),
                Prepared = call.Prepared,
            };
            if (!options.DryRun && operation.Metadata.Effect == Effect.External)
            {
                call.RealHandlerEntered = true;
                if ((call.ExternalClaimed || call.KeyClaimed) && !call.HandlerOnlyWrites)
                {
                    call.ExternalMayHaveActed = true;
                }
            }
            var result = await operation.Invoke(services, call.Input, context, cancellationToken).ConfigureAwait(false);
            result = Entries.WarningResults.Attach(result, context.Warnings);
            result = Entries.EntryLoader.Withhold(call.Actor, context.Schema, result);
            await Changesets.ChangesetReviews.FlushWritesAsync(context, cancellationToken).ConfigureAwait(false);
            if (context.ConfirmsPublishedChanges && ConfirmationRules.Always(operation.Metadata) && !context.ChangedPublishedState)
            {
                // A destructive operation (entries.delete) is confirmed by such a client whatever it changes: deleting a
                // draft-only entry, or recording a delete in a changeset, is still destructive (docs/spec/08-agents.md). One that
                // acts outside was refused before it ran, or carries its token.
                context.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired,
                    "The operation needs confirming",
                    $"'{operation.Name}' is destructive, and this client confirms that with the token from its dry run.");
            }
            if (context.ChangedPublishedState && context.ConfirmsPublishedChanges)
            {
                // Checked once the handler knows what it did: an agent's unpublish recorded in its changeset publishes
                // nothing, so it needs no confirming; one applied to published content does.
                context.RequireConfirmation(NeedsConfirmationReason.ConfirmTokenRequired,
                    "The operation needs confirming",
                    $"'{operation.Name}' changes published content, and this client confirms that with the token from its dry run.");
            }
            if (context.Events.Count > 0)
            {
                await session.Events.AppendAsync(context.Events, cancellationToken).ConfigureAwait(false);
            }

            if (options.DryRun || isRead)
            {
                await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                LogExecuted(logger, operation.Name, call.Actor.Id, options.DryRun);
                // A publishing operation's dry run issues a token only when it changed published state (or will, for a
                // schedule): a move or unpublish recorded in a changeset publishes nothing, so there is nothing to confirm.
                if (options.DryRun && (context.ConfirmationRequested || operation.Metadata.Effect is Effect.Destructive or Effect.External ||
                                       (operation.Metadata.Effect is Effect.Publish && context.ChangedPublishedState)))
                {
                    var (token, expires) = await IssueConfirmTokenAsync(call, context.StateHash, cancellationToken).ConfigureAwait(false);
                    return new OperationOutcome(result, true) { ConfirmToken = token, ConfirmTokenExpires = expires };
                }
                return new OperationOutcome(result, options.DryRun);
            }

            // An agent's successful write shows it as present on the entries it wrote to (never a dry run, read or replay).
            await AgentPresence.RecordAsync(context, cancellationToken).ConfigureAwait(false);

            // What is kept to answer a retry (a confirm token's concurrent claim, an idempotency key's replay): a result
            // carrying a secret meant to be shown once is kept without it, and one with words that can be deleted without them.
            // Nothing is kept of a call with neither.
            var resultJson = call.Confirm is null && options.IdempotencyKey is null ? null
                : JsonSerializer.Serialize(result switch
                {
                    IShownOnceResult once => once.WithoutSecret(),
                    IReadAgainResult words => words.WithoutWords(),
                    _ => result,
                }, catalog.ResultInfo(operation));
            if (call.Confirm is { } confirm)
            {
                if (call.ExternalClaimed)
                {
                    // The token was claimed and its state checked before acting; keep its result for repeats in this transaction.
                    await session.Operations.RecordConfirmTokenResultAsync(confirm.TokenHash, resultJson!, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (confirm.StateHash != context.StateHash)
                    {
                        throw Fail.Conflict(ConflictReason.ApprovalStale,
                            $"What the dry run of '{operation.Name}' showed has changed since it issued the confirm token.",
                            "Run the dry run again, review what it shows now, and confirm with its new token.");
                    }
                    if (!await session.Operations.ClaimConfirmTokenAsync(confirm.TokenHash, context.Now, resultJson!, call.Options.SentHash, cancellationToken).ConfigureAwait(false))
                    {
                        // Another call claimed it first (a retry against another replica): its result is the answer.
                        await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        var claimed = await ReadConfirmTokenAsync(confirm.TokenHash, cancellationToken).ConfigureAwait(false);
                        if (claimed?.UsedAt is not null)
                        {
                            return await RepeatedAsync(call, claimed, cancellationToken).ConfigureAwait(false);
                        }
                        throw Fail.Usage(UsageReason.BadConfirmToken, "The confirm token has expired.", "Run the dry run again and confirm with its new token.");
                    }
                }
            }
            if (options.IdempotencyKey is { } key)
            {
                if (call.KeyClaimed)
                {
                    // The key was claimed before the external operation acted; keep its result for repeats in this transaction.
                    await session.Operations.RecordIdempotencyResultAsync(options.Actor.Id, key, resultJson!, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var row = new IdempotencyRow(options.Actor.Id, key, operation.Name, call.KeyHash!, resultJson!, context.Now, context.Now + IdempotencyLifetime);
                    if (!await session.Operations.InsertIdempotencyAsync(row, cancellationToken).ConfigureAwait(false))
                    {
                        // A request with the same key committed first: this one changes nothing and answers with its result.
                        await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        return await ReplayAsync(call, key, cancellationToken).ConfigureAwait(false)
                            ?? throw Fail.Conflict(ConflictReason.ConcurrentChange, "Another request with the same idempotency key is running.", "Retry in a moment.");
                    }
                }
            }

            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var callback in context.CommittedCallbacks)
            {
                callback();
            }
            await RunCommittedAsync(operation.Name, context, cancellationToken).ConfigureAwait(false);
            LogExecuted(logger, operation.Name, call.Actor.Id, false);
            return new OperationOutcome(result, false);
        }
        catch
        {
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<OperationOutcome?> ReplayAsync(Call call, string key, CancellationToken cancellationToken)
    {
        IdempotencyRow? row;
        await using (var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            row = await session.Operations.GetIdempotencyAsync(call.Options.Actor.Id, key, clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        if (row is null)
        {
            return null;
        }
        if (row.Operation != call.Operation.Name || row.RequestHash != call.KeyHash)
        {
            throw Fail.Conflict(ConflictReason.IdempotencyKeyReused,
                $"The idempotency key '{key}' was used for a different request ({row.Operation}) in the last 24 hours.",
                "Use a new key for a new request; reuse a key only to retry the same request.");
        }
        if (row.ResultJson is not { } resultJson)
        {
            throw Fail.Conflict(ConflictReason.ConcurrentChange,
                $"A call with the idempotency key '{key}' for '{call.Operation.Name}' claimed it and hasn't stored a result: it is still running, or it failed after it may already have acted outside Aronia.",
                "If it is still running, retry with the same key when it is done. Otherwise it may already have acted outside Aronia (for a webhook, its message was sent or may have been); check there (for a webhook, at its receiver) before trying again with a new key.");
        }
        return new OperationOutcome(await StoredResultAsync(call, resultJson, cancellationToken).ConfigureAwait(false), false) { Replayed = true };
    }

    private static void ValidateKey(string key)
    {
        if (key.Length is 0 or > 255 || key.Any(char.IsControl))
        {
            throw Fail.Usage(UsageReason.BadInput, "The idempotency key must be 1 to 255 printable characters.", "Use a UUID per request.");
        }
    }

    private static Problem WithExternalWarning(Problem problem, Call call) =>
        problem with { Hint = problem.Hint is { Length: > 0 } hint ? hint + " " + ExternalActedWarning(call) : ExternalActedWarning(call) };

    private static Problem WithSpentClaim(Problem problem, Call call)
    {
        var spent = call.KeyClaimed && call.ExternalClaimed
            ? "The idempotency key is spent, and so is the confirm token; use a new key and run the dry run again."
            : call.KeyClaimed
                ? "The idempotency key is spent; use a new key for a new call."
                : call.ExternalClaimed
                    ? "The confirm token is spent; run the dry run again."
                    : "";
        return spent.Length == 0 ? problem
            : problem with { Hint = problem.Hint is { Length: > 0 } hint ? hint + " " + spent : spent };
    }

    private static string ExternalActedWarning(Call call) =>
        "It may already have acted outside Aronia (for a webhook, its message was sent or may have been); check there (for a webhook, at its receiver) before " +
        (call.Confirm is not null && call.KeyClaimed ? "confirming again with a new dry run and key."
            : call.Confirm is not null ? "confirming again with a new dry run."
            : call.KeyClaimed ? "retrying with a new key."
            : "trying again.");

    /// <summary>
    /// An external operation that may already have acted answers with a typed problem saying so; an error it threw keeps
    /// its code and reason with the warning added to its hint.
    /// </summary>
    private ProblemException ExternalFailure(Call call, Exception ex)
    {
        // A wait that ran out says to try again and that nothing was changed, which would send a second time: what may have acted
        // answers as any other failure after acting does.
        if (ex is ProblemException problem && !Fail.IsBusy(problem))
        {
            return new ProblemException(WithExternalWarning(problem.Problem, call)) { Entry = problem.Entry };
        }
        // The caller gets a typed problem instead of the error, so the log is the only place its cause is kept.
        LogExternalFailed(logger, ex, call.Operation.Name);
        var hint = call.Confirm is not null && call.KeyClaimed
            ? "Check outside Aronia (for a webhook, at its receiver) before confirming again; the confirm token and idempotency key are spent, and you need a new dry run and key."
            : call.Confirm is not null
                ? "Check outside Aronia (for a webhook, at its receiver) before confirming again; the confirm token is spent and needs a new dry run."
                : call.KeyClaimed
                    ? "Check outside Aronia (for a webhook, at its receiver) before retrying; the idempotency key is spent, so use a new key."
                    : "Check outside Aronia (for a webhook, at its receiver) before trying again.";
        return Fail.Conflict(ConflictReason.ConcurrentChange,
            $"The external operation '{call.Operation.Name}' failed before it finished, and it may already have acted outside Aronia (for a webhook, its message was sent or may have been).", hint);
    }

    /// <summary>What a stored result answers a retry with. The checks the call makes have been made.</summary>
    private async Task<object?> StoredResultAsync(Call call, string json, CancellationToken cancellationToken)
    {
        var result = Deserialize(call.Operation, json);
        if (result is not IReadAgainResult words)
        {
            // A row an earlier version stored can still have the secret in it.
            return result is IShownOnceResult once ? once.WithoutSecret() : result;
        }
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        var context = new OperationContext(call.Operation, call.Actor, false, clock, session, registry, changesetPolicy, services, confirmed: false, registry.View)
        {
            Policy = policy,
            LimitPermissions = OperationContext.LimitPermissionsOf(call.Operation, call.Input),
            Approvals = Approvals,
            Access = services.GetService(typeof(Access.AccessOptions)) as Access.AccessOptions ?? new(),
        };
        return await words.ReadAgainAsync(call.Input, context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OperationOutcome> RepeatedAsync(Call call, ConfirmTokenRow row, CancellationToken cancellationToken)
    {
        var operation = call.Operation;
        if (row.ResultJson is { } first)
        {
            return new OperationOutcome(await StoredResultAsync(call, first, cancellationToken).ConfigureAwait(false), false) { Repeated = true };
        }
        throw Fail.Conflict(ConflictReason.ConcurrentChange,
            $"A call with the confirm token for '{operation.Name}' claimed it and hasn't stored a result: it is still running, or it failed after it may already have acted outside Aronia.",
            "If it is still running, retry with the same token when it is done. Otherwise it may already have acted outside Aronia (for a webhook, its message was sent or may have been); check there (for a webhook, at its receiver) before confirming again with a new dry run.");
    }

    /// <summary>
    /// Takes an external operation's idempotency key and confirm token durably in one short transaction of its own, so a
    /// parallel call sees the claims before anything is sent outside and neither is spent without the other. Returns the
    /// first call's result if another completed the key or token meanwhile.
    /// </summary>
    private async Task<OperationOutcome?> ClaimExternalAsync(Call call, CancellationToken cancellationToken)
    {
        var key = call.Options.IdempotencyKey;
        var confirm = call.Confirm;
        var now = clock.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % 10));
        bool keyClaimed = false;
        bool tokenClaimed = false;
        await using (var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false))
        {
            session.LimitLockWaits();
            if (key is not null)
            {
                var row = new IdempotencyRow(call.Options.Actor.Id, key, call.Operation.Name, call.KeyHash!, null, now, now + IdempotencyLifetime);
                if (!await session.Operations.ClaimIdempotencyAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return await ReplayAsync(call, key, cancellationToken).ConfigureAwait(false)
                        ?? throw Fail.Conflict(ConflictReason.ConcurrentChange, "Another request with the same idempotency key is running.", "Retry in a moment.");
                }
                keyClaimed = true;
            }
            if (confirm is not null)
            {
                if (!await session.Operations.ClaimConfirmTokenAsync(confirm.TokenHash, now, null, call.Options.SentHash, cancellationToken).ConfigureAwait(false))
                {
                    await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    return await ResolveUnclaimedTokenAsync(call, cancellationToken).ConfigureAwait(false);
                }
                tokenClaimed = true;
            }
            await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        if (keyClaimed)
        {
            call.KeyClaimed = true;
        }
        if (tokenClaimed)
        {
            call.ExternalClaimed = true;
        }
        return null;
    }

    private async Task<OperationOutcome> ResolveUnclaimedTokenAsync(Call call, CancellationToken cancellationToken)
    {
        var confirm = call.Confirm!;
        var row = await ReadConfirmTokenAsync(confirm.TokenHash, cancellationToken).ConfigureAwait(false);
        if (row is null || !IsFor(row, call))
        {
            throw Fail.Usage(UsageReason.BadConfirmToken,
                $"The confirm token wasn't issued for this call of '{call.Operation.Name}' (by this actor, with this input).",
                "Run the same call with dryRun=true and confirm with the token it returns.");
        }
        if (row.UsedAt is not null)
        {
            return await RepeatedAsync(call, row, cancellationToken).ConfigureAwait(false);
        }
        if (row.ExpiresAt <= clock.GetUtcNow())
        {
            throw Fail.Usage(UsageReason.BadConfirmToken, "The confirm token has expired (they last 10 minutes).", "Run the dry run again and confirm with its new token.");
        }
        throw Fail.Conflict(ConflictReason.ConcurrentChange,
            $"Another call with the confirm token for '{call.Operation.Name}' is claiming it.",
            "Retry with the same token in a moment. If it fails, check outside Aronia (for a webhook, at its receiver) before confirming again with a new dry run.");
    }

    /// <summary>
    /// Checks that the state an external operation's dry run observed is still the state now, before its preparation or
    /// handler sends anything: the handler runs once in a rolled-back transaction, as a dry run does, and the hash is compared.
    /// </summary>
    private async Task CheckExternalStateAsync(Call call, CancellationToken cancellationToken)
    {
        var confirm = call.Confirm!;
        var state = await ObserveExternalStateAsync(call, cancellationToken).ConfigureAwait(false);
        if (confirm.StateHash != state)
        {
            throw Fail.Conflict(ConflictReason.ApprovalStale,
                $"What the dry run of '{call.Operation.Name}' showed has changed since it issued the confirm token.",
                "Run the dry run again, review what it shows now, and confirm with its new token.");
        }
    }

    private async Task<string> ObserveExternalStateAsync(Call call, CancellationToken cancellationToken)
    {
        var busy = new EntriesBusy(logger, storage, (services.GetService(typeof(StorageOptions)) as StorageOptions)?.EntriesWait ?? TimeSpan.FromSeconds(30));
        EntriesTurn? turn = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var given = turn;
                turn = null;
                return await BusyAsProblemAsync(call.Operation.Name, () => ObserveExternalOnceAsync(call, given, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxAttempts && RunsAgain(ex))
            {
                LogRetrying(logger, call.Operation.Name, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds((10 << attempt) + Random.Shared.Next(10)), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ProblemException && storage.IsEntriesBusy(ex))
            {
                attempt--;
                turn = await busy.WaitAsync(ex, call.Operation.Name, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ProblemException && storage.IsOutOfLocks(ex))
            {
                LogOutOfLocks(logger, ex, call.Operation.Name);
                throw Fail.LockTableFull();
            }
        }
    }

    private async Task<string> ObserveExternalOnceAsync(Call call, EntriesTurn? turn, CancellationToken cancellationToken)
    {
        var operation = call.Operation;
        await using var session = await storage.BeginAsync(turn, cancellationToken).ConfigureAwait(false);
        session.LimitLockWaits();
        var view = registry.View;
        EnsureSchema(operation, view);
        try
        {
            await EnsureStillSignedInAsync(session, call, cancellationToken).ConfigureAwait(false);
            var context = new OperationContext(operation, call.Actor, dryRun: true, clock, session, registry, changesetPolicy, services, confirmed: false, view)
            {
                Policy = policy,
                LimitPermissions = OperationContext.LimitPermissionsOf(operation, call.Input),
                ConfirmsPublishedChanges = confirmationPolicy.RequiresConfirmation(call.Actor, operation),
                Approvals = Approvals,
                Access = services.GetService(typeof(Access.AccessOptions)) as Access.AccessOptions ?? new(),
            };
            _ = await operation.Invoke(services, call.Input, context, cancellationToken).ConfigureAwait(false);
            var state = context.StateHash;
            await session.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return state;
        }
        catch
        {
            await session.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A token row that was issued for this call: by this actor and operation, for its resolved input, or for the input as sent once used.</summary>
    private static bool IsFor(ConfirmTokenRow row, Call call) =>
        row.Actor == call.Options.Actor.Id && row.Operation == call.Operation.Name &&
        (row.InputHash == call.InputHash ||
         (row.UsedAt is not null && row.SentHash is not null && row.SentHash == call.Options.SentHash));

    private async Task<ConfirmTokenRow> CheckConfirmTokenAsync(Call call, string token, CancellationToken cancellationToken)
    {
        var row = await ReadConfirmTokenAsync(HashToken(token), cancellationToken).ConfigureAwait(false);
        if (row is null || !IsFor(row, call))
        {
            throw Fail.Usage(UsageReason.BadConfirmToken,
                $"The confirm token wasn't issued for this call of '{call.Operation.Name}' (by this actor, with this input).",
                "Run the same call with dryRun=true and confirm with the token it returns.");
        }
        if (row.UsedAt is null && row.ExpiresAt <= clock.GetUtcNow())
        {
            throw Fail.Usage(UsageReason.BadConfirmToken, "The confirm token has expired (they last 10 minutes).", "Run the dry run again and confirm with its new token.");
        }
        return row;
    }

    private async Task<ConfirmTokenRow?> ReadConfirmTokenAsync(byte[] hash, CancellationToken cancellationToken)
    {
        await using var session = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        return await session.Operations.GetConfirmTokenAsync(hash, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs callbacks that must follow the commit, outside its transaction; one that fails is logged and the operation stays committed.</summary>
    private async Task RunCommittedAsync(string operation, OperationContext context, CancellationToken cancellationToken)
    {
        foreach (var callback in context.CommittedAsyncCallbacks)
        {
            try
            {
                await callback(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                LogCommittedFailed(logger, ex, operation);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Operation} committed, but a callback that follows its commit failed")]
    private static partial void LogCommittedFailed(ILogger logger, Exception exception, string operation);

    private async Task<(string Token, DateTimeOffset Expires)> IssueConfirmTokenAsync(Call call, string stateHash, CancellationToken cancellationToken)
    {
        var token = "arc_" + Base64Url(RandomNumberGenerator.GetBytes(24));
        var now = clock.GetUtcNow();
        var expires = now + ConfirmTokenLifetime;
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        session.LimitLockWaits();
        await session.Operations.InsertConfirmTokenAsync(
            new ConfirmTokenRow(HashToken(token), call.Options.Actor.Id, call.Operation.Name, call.InputHash!, stateHash, now, expires, null, null, null), cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        return (token, expires);
    }

    private object? Deserialize(OperationDescriptor operation, string json) => JsonSerializer.Deserialize(json, catalog.ResultInfo(operation));

    private string InputHash(OperationDescriptor operation, object input) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operation.Name + "\n" + JsonSerializer.Serialize(input, catalog.InputInfo(operation)))));

    /// <summary>The SHA-256 of a secret token: what storage keeps.</summary>
    public static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private readonly RefusalLimit _refusals = new(clock);

    private JsonObject? InputJson(OperationDescriptor operation, object input) =>
        ReferenceEquals(input, IOperationPolicy.NoInput) ? null : JsonSerializer.SerializeToNode(input, catalog.InputInfo(operation)) as JsonObject;

    /// <summary>
    /// Records a refusal in the event log, about the entry and changeset it or the input names, as often as <see cref="RefusalLimit"/> takes it.
    /// Called when no session is open: it takes one of its own, and what was refused rolled back.
    /// A caller who goes away before the answer is recorded all the same: the limit has counted it.
    /// </summary>
    private async Task RecordRefusalAsync(OperationDescriptor operation, Actor actor, Problem refusal, Guid? entry, Func<JsonObject?> input)
    {
        try
        {
            var named = input();
            entry ??= Named("entry");
            var changeset = Named("changeset");
            if (!_refusals.Takes(actor.Id, operation.Name, refusal.Reason, entry, changeset))
            {
                return;
            }
            await using var session = await storage.BeginAsync(CancellationToken.None).ConfigureAwait(false);
            var now = clock.GetUtcNow();
            await session.Events.AppendAsync(
                [new EventRecord(Guid.CreateVersion7(now), EventTypes.OperationRefused.Name, EventTypes.OperationRefused.Retention, entry, changeset, actor.ToRef(),
                    JsonSerializer.SerializeToNode(new OperationRefusedPayload(operation.Name, refusal.Reason), Json.AroniaJson.Context.OperationRefusedPayload)!.AsObject(),
                    [], now)],
                CancellationToken.None).ConfigureAwait(false);
            await session.CommitAsync(CancellationToken.None).ConfigureAwait(false);

            // An entry by id, or with a version or locale (id@version, id:locale); a path is left out.
            Guid? Named(string property) => named?[property] is JsonValue value && value.TryGetValue<string>(out var text) && Content.EntryRef.TryParse(text, out var reference) &&
                reference.Id != Guid.Empty ? reference.Id : null;
        }
        catch (Exception ex)
        {
            LogRefusalNotRecorded(logger, ex, operation.Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Operation} gave up waiting for another operation: {Error}")]
    private static partial void LogBusy(ILogger logger, string operation, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Operation} in a run waits again for another operation")]
    private static partial void LogWaitingAgain(ILogger logger, string operation);

    [LoggerMessage(Level = LogLevel.Information, Message = "Retrying {Operation} after a deadlock or serialization failure (attempt {Attempt})")]
    private static partial void LogRetrying(ILogger logger, string operation, int attempt);

    /// <summary>
    /// An operation's wait for another that holds every entry's lock (ADR 0022's <i>Many entries</i>): its transaction was
    /// rolled back, so it waits without a connection, for its turn (<see cref="IStorage.WaitForEntriesAsync"/>) or a little
    /// longer each time, and answers <c>entriesBusy</c> after <see cref="StorageOptions.EntriesWait"/> (a run's chunk never does).
    /// </summary>
    private sealed class EntriesBusy(ILogger logger, IStorage storage, TimeSpan limit)
    {
        private long? _since;
        private int _tries;

        public async Task<EntriesTurn?> WaitAsync(Exception busy, string operation, CancellationToken cancellationToken)
        {
            _since ??= Stopwatch.GetTimestamp();
            var left = limit == Timeout.InfiniteTimeSpan ? Timeout.InfiniteTimeSpan : limit - Stopwatch.GetElapsedTime(_since.Value);
            if (left != Timeout.InfiniteTimeSpan && left <= TimeSpan.Zero)
            {
                LogEntriesBusy(logger, operation);
                throw Fail.EntriesBusy();
            }
            if (await storage.WaitForEntriesAsync(busy, left, cancellationToken).ConfigureAwait(false) is { } turn)
            {
                return turn;
            }
            if (limit != Timeout.InfiniteTimeSpan && Stopwatch.GetElapsedTime(_since.Value) >= limit)
            {
                LogEntriesBusy(logger, operation);
                throw Fail.EntriesBusy();
            }
            // Not on the TimeProvider, as the retries above.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(20 << Math.Min(_tries++, 5), 500) + Random.Shared.Next(20)), cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Operation} gave up waiting for an operation over very many entries (entriesBusy)")]
    private static partial void LogEntriesBusy(ILogger logger, string operation);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Operation} was rolled back: the database has no room for more locks (max_locks_per_transaction on the Postgres server)")]
    private static partial void LogOutOfLocks(ILogger logger, Exception exception, string operation);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Operation} failed after it may have acted outside Aronia; it isn't run again")]
    private static partial void LogExternalFailed(ILogger logger, Exception exception, string operation);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Executed {Operation} for {Actor} (dry run: {DryRun})")]
    private static partial void LogExecuted(ILogger logger, string operation, string actor, bool dryRun);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record the refusal of {Operation} in the event log")]
    private static partial void LogRefusalNotRecorded(ILogger logger, Exception exception, string operation);
}
