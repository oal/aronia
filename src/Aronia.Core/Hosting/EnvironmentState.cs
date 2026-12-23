using Microsoft.Extensions.Logging;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.Hosting;

/// <summary>
/// The environment this database belongs to, and whether this host may do outbound work with it
/// (docs/spec/11-dx-testing.md#environment-sync). At startup (after the migrations) the first host to start against a
/// database stamps it with its configured name and kind (<see cref="HostInfo"/>) and an id of its own. A host configured as
/// another environment (a <c>pg_dump</c> of production restored on a laptop) finds the database <see cref="Restored"/>:
/// the jobs scheduler, webhooks and outbound integrations (email, the embedding provider, sync's blob fall-through) stay
/// off until an operator adopts it (<c>environment.adopt</c>), except in a production environment, whose policy runs them
/// (a restore there is a recovery). Nothing is adopted silently. Without a <see cref="HostInfo"/> (a database prepared
/// outside a host, as test templates are) nothing is stamped or checked.
/// </summary>
public sealed partial class EnvironmentState(IStorage storage, TimeProvider clock, ILogger<EnvironmentState> logger, HostInfo? host = null) : Webhooks.IAroniaStartupTask
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(5);
    private DateTimeOffset _checkedAt = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    /// <summary>The database's identity as last read; null until startup stamped or read it (or without a host).</summary>
    public EnvironmentRow? Stored { get; private set; }

    /// <summary>Whether the database was stamped by another environment and not adopted here.</summary>
    public bool Restored { get; private set; }

    /// <summary>Whether this host checked the database's identity (it has a configured environment).</summary>
    public bool Checked => host is not null && Stored is not null;

    /// <summary>The configured name and kind this host compares the database's identity with.</summary>
    public string? ConfiguredName => host?.Name;

    public string? ConfiguredKind => host?.Environment;

    /// <summary>Whether outbound work runs: the database isn't restored, or this is a production environment (whose policy runs it).</summary>
    public bool OutboundAllowed => !Restored || host?.Environment == "production";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (host is null)
        {
            return;
        }
        await using var session = await storage.BeginAsync(cancellationToken).ConfigureAwait(false);
        var stamped = await session.Platform.StampEnvironmentAsync(new EnvironmentRow(Guid.CreateVersion7(clock.GetUtcNow()), host.Name, host.Environment, clock.GetUtcNow()),
            cancellationToken).ConfigureAwait(false);
        await session.CommitAsync(cancellationToken).ConfigureAwait(false);
        Set(stamped);
        if (Restored)
        {
            LogRestored(logger, stamped.Name, stamped.Kind, stamped.EnvironmentId, host.Name, host.Environment,
                OutboundAllowed ? "this production environment's policy keeps them on" : "jobs, webhooks, email and other outbound work stay off until aronia env adopt");
        }
    }

    /// <summary>A site-only host doesn't stamp the database: it reads whose it is.</summary>
    public async Task RunSiteOnlyAsync(CancellationToken cancellationToken)
    {
        await using var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        await RefreshAsync(read, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether outbound work may run now. While the database is restored the identity is read again (at most every few
    /// seconds), so an adoption on another replica is seen.
    /// </summary>
    public async ValueTask<bool> AllowsOutboundAsync(CancellationToken cancellationToken)
    {
        if (OutboundAllowed)
        {
            return true;
        }
        var now = clock.GetUtcNow();
        if (now - _checkedAt >= RefreshEvery && await _refresh.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await using var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
                if (await read.Platform.GetEnvironmentAsync(cancellationToken).ConfigureAwait(false) is { } stored)
                {
                    Set(stored);
                }
                _checkedAt = now;
            }
            finally
            {
                _refresh.Release();
            }
        }
        return OutboundAllowed;
    }

    /// <summary>
    /// The same inside an operation, read with its session: another one would wait for a second connection of the pool the operation holds one of.
    /// What it reads isn't kept, since the session may show what was there before an adoption this process already knows of.
    /// </summary>
    public async ValueTask<bool> AllowsOutboundAsync(IStorageSession session, CancellationToken cancellationToken) =>
        OutboundAllowed || (await session.Platform.GetEnvironmentAsync(cancellationToken).ConfigureAwait(false) is { } stored && !IsAnother(stored));

    /// <summary>Reads the database's identity again (what <c>system.status</c> and <c>GET /meta</c> report: another replica may have adopted it).</summary>
    public async ValueTask RefreshAsync(IStorageSession read, CancellationToken cancellationToken)
    {
        if (host is null)
        {
            return;
        }
        if (await read.Platform.GetEnvironmentAsync(cancellationToken).ConfigureAwait(false) is { } stored)
        {
            Set(stored);
        }
        _checkedAt = clock.GetUtcNow();
    }

    /// <summary>Refuses outbound work a request asked for while the database is restored (<c>unavailable</c>/<c>restoredDatabase</c>).</summary>
    public async ValueTask EnsureOutboundAsync(string what, CancellationToken cancellationToken)
    {
        if (!await AllowsOutboundAsync(cancellationToken).ConfigureAwait(false))
        {
            throw Fail.Unavailable(UnavailableReason.RestoredDatabase,
                $"This database was restored from another environment ({Stored?.Name}, {Stored?.Kind}), so {what} is off here until it is adopted.",
                "Check that nothing in it points at the other environment, then run aronia env adopt.");
        }
    }

    /// <summary>The identity after an adoption (this process at once; other replicas when they read it again).</summary>
    internal void Set(EnvironmentRow stored)
    {
        Stored = stored;
        Restored = IsAnother(stored);
    }

    private bool IsAnother(EnvironmentRow stored) => host is not null && (stored.Name != host.Name || stored.Kind != host.Environment);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This database belongs to another environment ({StoredName}, {StoredKind}, {StoredId}); this host is {Name} ({Kind}). It runs in restored mode: {Consequence}.")]
    private static partial void LogRestored(ILogger logger, string storedName, string storedKind, Guid storedId, string name, string kind, string consequence);
}
