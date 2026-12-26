using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Operations.Schema;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Webhooks;

namespace Aronia.Hosting;

/// <summary>
/// Startup: migrates the system schema, then applies the schema plan through the executor. A plan with a step
/// that can't be applied stops the host with a message naming the step; startup never guesses. A site-only host does none
/// of it (<see cref="SchemaFollower"/>).
/// </summary>
public sealed partial class AroniaInitializer(IStorage storage, OperationExecutor executor, ILogger<AroniaInitializer> logger,
    IEnumerable<Webhooks.IAroniaStartupTask>? tasks = null, HostInfo? host = null, SchemaFollower? siteOnly = null,
    Schema.SchemaRegistry? registry = null, Content.RichTextOptions? richText = null)
{
    private bool _completed;

    /// <summary>
    /// How long each attempt at the schema plan waits for another operation before startup says so and runs it again: the first
    /// is short, so the log names what is held soon; the others are under the command timeout, and are how often it is said.
    /// </summary>
    internal (TimeSpan First, TimeSpan Then) SchemaWaits { get; set; } = (TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(25));

    /// <summary>Whether startup finished (the readiness check waits for it).</summary>
    public bool Completed => _completed && siteOnly?.Ready != false;

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (registry is not null)
        {
            try
            {
                // Once, on this host's own compiled model: never on a stored or applied manifest, which another
                // version may have written with something this one doesn't support (it still runs and reads).
                Content.StartingContentCheck.Check(Schema.ContentSchema.From(registry.Model), richText);
            }
            catch (Schema.InvalidManifestException ex)
            {
                throw new AroniaStartupException($"Aronia can't start: {ex.Message}", ex);
            }
        }
        if (host?.SiteOnly == true && siteOnly is not null)
        {
            siteOnly.Begin();
            try
            {
                await siteOnly.FollowAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (storage.IsUnavailable(ex))
            {
                // Its loop goes on trying: the site comes up when the database does.
                LogUnreachable(logger, ex.Message);
            }
            _completed = true;
            return;
        }
        await storage.MigrateAsync(cancellationToken).ConfigureAwait(false);
        foreach (var key in SystemKeys.Shared.Append(SystemKeys.AuthoringCursor))
        {
            // Made here, as a site-only host on the same database can't make them, and an operation that had to would need a second connection.
            await storage.Query.GetSystemKeyAsync(key, cancellationToken).ConfigureAwait(false);
        }
        await using (var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await storage.GetConnectionBudgetAsync(read, cancellationToken).ConfigureAwait(false) is { Exceeds: true } budget)
            {
                LogConnections(logger, budget.Operations, budget.Reads, budget.Other, budget.ServerMax, budget.Reserved);
            }
        }
        foreach (var task in tasks?.Where(t => t is not SortKeysStartup and not IStartupAfterSchema) ?? [])
        {
            await task.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        await ApplySchemaAsync(cancellationToken).ConfigureAwait(false);
        if (tasks?.OfType<SortKeysStartup>().FirstOrDefault() is { } sortKeys)
        {
            await sortKeys.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        foreach (var task in tasks?.OfType<IStartupAfterSchema>() ?? [])
        {
            await task.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        _completed = true;
    }

    /// <summary>
    /// Runs <c>schema.apply</c> until another operation lets it (issue 779): unlike a request, startup has nobody waiting for an
    /// answer, so a long publish or another host's plan delays it and doesn't stop the host. Each attempt rolled back whole. It
    /// ends when the host is told to stop, and with any failure that isn't a wait, a database that doesn't answer included.
    /// </summary>
    private async Task<SchemaApplyResult> ExecuteApplyAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var wait = SchemaWaits.First;
        while (true)
        {
            try
            {
                return await executor.ExecuteAsync(new ApplySchema(), new ExecutionOptions(Actor.System) { LockWait = wait }, cancellationToken).ConfigureAwait(false);
            }
            catch (ProblemException ex) when (Fail.IsBusy(ex))
            {
                LogWaiting(logger, (int)Stopwatch.GetElapsedTime(started).TotalSeconds, ex.Problem.Detail ?? "");
                wait = SchemaWaits.Then;
                // A wait that ended at once (a short lock_timeout of the database's own) mustn't spin.
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal async Task ApplySchemaAsync(CancellationToken cancellationToken)
    {
        SchemaApplyResult result;
        try
        {
            result = await ExecuteApplyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation)
        {
            // Destructive steps wait for an explicit schema.apply with allowDestructive (and, outside development, the
            // confirm token of its dry run), which needs a running host. It starts with the schema pending, so reads work
            // and writes are refused until the apply.
            LogPending(logger, ex.Problem.Detail ?? "", ex.Problem.Hint ?? "");
            return;
        }
        catch (ProblemException ex)
        {
            var message = $"Aronia can't start: {ex.Problem.Detail} {ex.Problem.Hint}".TrimEnd();
            if (host is { Environment: "development" } && ex.Problem.Code == ProblemCode.Usage && ex.Problem.Reason == "notSupported")
            {
                message += " If `aronia dev` runs this database, `aronia dev --reset` starts over, losing all content, users, passkeys and tokens.";
            }
            throw new AroniaStartupException(message, ex);
        }

        if (result.Applied)
        {
            LogApplied(logger, result.Revision ?? 0, result.Hash, result.Plan.Steps.Count);
        }
        else
        {
            LogUpToDate(logger, result.Hash);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The database doesn't answer ({Error}); the site comes up when it does")]
    private static partial void LogUnreachable(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup has waited {Seconds} s to apply the schema plan, and goes on waiting: {Detail} Whatever limit the orchestrator has for a start still applies")]
    private static partial void LogWaiting(ILogger logger, int seconds, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Applied schema revision {Revision} ({Hash}) with {Steps} step(s)")]
    private static partial void LogApplied(ILogger logger, int revision, string hash, int steps);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The schema plan waits for approval, so writes are refused until it is applied: {Detail} {Hint}")]
    private static partial void LogPending(ILogger logger, string detail, string hint);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This process may open {Operations} + {Reads} + {Other} connections, more than the database's max_connections ({ServerMax}) less {Reserved} reserved: a burst can make it refuse connections. Lower Maximum Pool Size in the connection string (or MaxConnections in UsePostgres) or raise max_connections.")]
    private static partial void LogConnections(ILogger logger, int operations, int reads, int other, int serverMax, int reserved);

    [LoggerMessage(Level = LogLevel.Information, Message = "Schema {Hash} is already applied")]
    private static partial void LogUpToDate(ILogger logger, string hash);
}

public sealed class AroniaStartupException(string message, Exception? inner = null) : Exception(message, inner);
