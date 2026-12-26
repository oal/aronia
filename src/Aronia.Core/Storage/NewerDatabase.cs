using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Aronia.Hosting;

namespace Aronia.Storage;

/// <summary>What holds for every storage provider (<c>Aronia:Storage</c> in configuration).</summary>
public sealed class StorageOptions
{
    /// <summary>The configuration section the options bind from.</summary>
    public const string Section = "Aronia:Storage";

    /// <summary>
    /// Starts on a database that a newer version of Aronia has upgraded, with a warning, where startup refuses it otherwise
    /// (default false). For a rollback: this version then runs its statements on a schema it wasn't written for.
    /// </summary>
    public bool AllowNewerDatabase { get; set; }

    /// <summary>
    /// How long a write waits for what another transaction holds before it answers <c>unavailable</c> (default 30 seconds):
    /// without a connection for an operation that holds every entry's lock (<c>entriesBusy</c>, ADR 0022's <i>Many
    /// entries</i>), and on its connection for any other lock (<c>changesetBusy</c>, <c>writeBusy</c>, ADR 0022's <i>Waiting</i>).
    /// On Postgres a wait on a connection is also held under nine tenths of the connection string's <c>Command Timeout</c>.
    /// </summary>
    public TimeSpan EntriesWait { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The rule on a database whose system schema a newer version of Aronia has upgraded (docs/spec/02-architecture.md#rolling-back-aronia),
/// for every storage provider: startup is refused unless <see cref="StorageOptions.AllowNewerDatabase"/> is set. A provider asks
/// where it reads the schema's version at startup, before it writes anything; a host that runs already isn't asked again.
/// </summary>
public sealed partial class NewerDatabase(StorageOptions? options = null, ILogger<NewerDatabase>? logger = null)
{
    private const string Setting = StorageOptions.Section + ":" + nameof(StorageOptions.AllowNewerDatabase);

    private readonly ILogger _logger = logger ?? NullLogger<NewerDatabase>.Instance;
    private int _warned;

    /// <summary>Refuses the database, or warns (once) where the setting allows it.</summary>
    /// <param name="database">Which database, as the provider names it.</param>
    /// <param name="unknown">The schema's versions in it that this build doesn't know, at least one.</param>
    /// <param name="latest">The last one this build knows.</param>
    /// <param name="wayBack">What to put back to run this version without the setting.</param>
    public void Check(string database, IReadOnlyList<string> unknown, string latest, string wayBack = "a backup from before the upgrade")
    {
        ArgumentNullException.ThrowIfNull(unknown);
        if (options?.AllowNewerDatabase != true)
        {
            throw new AroniaStartupException(
                $"Aronia: the database '{database}' was upgraded by a newer version of Aronia: its schema has {string.Join(", ", unknown)}, and this version knows up to {latest}. "
                + $"Start that version again, or stop the host and put back {wayBack}. To start this version on it anyway, set {Setting} to true "
                + $"({Setting.Replace(":", "__", StringComparison.Ordinal)}=true in the environment): it may then fail, or write what the newer version doesn't expect.");
        }
        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            LogAllowed(_logger, database, string.Join(", ", unknown), latest, Setting);
        }
    }

    /// <summary>
    /// Refuses a database from before the system schema's migrations were squashed into a baseline, which only makes a new one: the last
    /// release before that has the migrations it lacks.
    /// </summary>
    /// <param name="database">Which database, as the provider names it.</param>
    /// <param name="version">The last of the schema's versions in it.</param>
    /// <param name="baseline">The first one this build knows.</param>
    public static AroniaStartupException TooOld(string database, string version, string baseline) => new(
        $"Aronia: the database '{database}' is from an older version of Aronia than this one can upgrade: its schema has {version}, and this version upgrades from {baseline}. "
        + $"Start Aronia {BeforeSquash} on it first, which upgrades it that far, and then this version. Nothing was changed.");

    /// <summary>The last release with every migration that the baselines replaced.</summary>
    private const string BeforeSquash = "0.1.0-preview.19";

    /// <summary>The same for <c>aronia doctor</c>, of a host that runs: it was started with the setting, or before the upgrade.</summary>
    public static StorageFinding Finding(IReadOnlyList<string> unknown, string latest) => new("systemSchema", "warning",
        string.Create(CultureInfo.InvariantCulture, $"A newer version of Aronia has upgraded the database: its schema has {string.Join(", ", unknown)}, and this host knows up to {latest}. Its statements weren't written for that schema."),
        "deploy the newer version of Aronia here too");

    [LoggerMessage(LogLevel.Warning, "The database '{Database}' was upgraded by a newer version of Aronia: its schema has {Unknown}, and this version knows up to {Latest}. It starts anyway, as {Setting} is true. Its statements weren't written for that schema; deploy the newer version again, and then remove the setting.")]
    private static partial void LogAllowed(ILogger logger, string database, string unknown, string latest, string setting);
}
