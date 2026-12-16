using System.Text.Json.Nodes;
using Aronia.Jobs;

namespace Aronia.Sqlite;

/// <summary>
/// <c>storage.backup</c>: copies the database while the site runs, beside it unless <see cref="SqliteBackupOptions.Folder"/> says otherwise, and
/// keeps the newest copies. Restoring one is copying it back over the database while the host is stopped.
/// </summary>
public sealed class StorageBackupJob(SqliteStorage storage) : IJob
{
    /// <summary>The declaration without a schedule, which the options and the environment give it.</summary>
    public static JobDefinition Definition => new("storage.backup", null)
    {
        Description = "Copy the SQLite database to the backup folder while the site runs, and keep the newest copies.",
        Timeout = TimeSpan.FromMinutes(30),
    };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var made = await storage.BackupAsync(context.Clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["path"] = made.Path, ["bytes"] = made.Bytes, ["milliseconds"] = made.Milliseconds, ["kept"] = made.Kept };
    }
}
