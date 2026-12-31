using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>What <c>aronia dev --reset</c> found before changing or starting anything: where the database is, its state, and counts when cheap.</summary>
internal sealed record ResetFacts(string Storage, string Database, string Target, string State, long[]? Counts, long? Bytes, string? Reason)
{
    public JsonObject ToJson() => new()
    {
        ["storage"] = Storage, ["database"] = Database, ["counted"] = Counts is not null,
        ["entries"] = Counts?[0], ["drafts"] = Counts?[1], ["users"] = Counts?[2], ["apiTokens"] = Counts?[3],
        ["bytes"] = Bytes, ["countsUnavailable"] = Counts is null && Storage == "postgres" ? Reason : null,
    };
}

/// <summary>
/// Reading what a reset would lose and asking for confirmation (docs/spec/11-dx-testing.md#the-local-dev-loop). The
/// confirm token is a confirmation, not a security boundary: it is stateless and visible on the command line, need not
/// be unforgeable, and single use follows because the reset changes the state it binds to.
/// </summary>
internal static class DevReset
{
    public const long LifetimeSeconds = 600;
    private const string CountsQuery = """
        SELECT (SELECT count(*) FROM aronia.entries), (SELECT count(*) FROM aronia.drafts), (SELECT count(*) FROM aronia.users), (SELECT count(*) FROM aronia.api_tokens),
               (SELECT coalesce(max(position), 0) FROM aronia.events), (SELECT oid FROM pg_database WHERE datname = current_database())
        """;

    public static async Task<ResetFacts> ProbeAsync(string? runtime, string name, string? sqliteFile, CancellationToken cancellationToken) =>
        sqliteFile is not null ? ProbeSqlite(sqliteFile) : await ProbePostgresAsync(runtime!, name, cancellationToken).ConfigureAwait(false);

    public static string Note(ResetFacts f)
    {
        var lost = f.Counts is { } c
            ? $"all content ({c[0]} entries, {c[1]} drafts), local users ({c[2]}), passkeys and API tokens ({c[3]})"
            : f.Storage == "sqlite"
                ? $"all content, local users, passkeys and API tokens; the SQLite database is {f.Database} ({f.Bytes ?? 0} bytes{(f.Reason is { } why ? $"; {why}" : "")})"
                : $"all content, local users, passkeys and API tokens (no counts: {f.Reason}); the database is {f.Database}";
        return $"Reset: starting from an empty database loses {lost}; uploaded files stay (blobs.collect removes them later).";
    }

    /// <summary>Asks or checks the confirmation; returns a token for <c>--dry-run</c>, or null when the reset may go ahead.</summary>
    public static async Task<string?> AuthorizeAsync(CliContext context, CliOutput output, CliOutput log, ResetFacts facts, bool dryRun, string? confirm,
        CancellationToken cancellationToken)
    {
        log.Note(Note(facts));
        if (dryRun) return IssueToken(facts, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (confirm is not null)
        {
            ValidateToken(confirm, facts, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return null;
        }
        if (context.IsInteractive && !context.IsAgent && !output.IsJson && !DevTermination.WatchesInput.Value)
        {
            context.Error.Write("Reset the database? [y/N] ");
            if ((await context.ReadAnswerAsync(cancellationToken).ConfigureAwait(false))?.Trim().ToLowerInvariant() is not ("y" or "yes"))
                throw new CliProblemException(new CliProblem("cancelled", "notConfirmed", "Not confirmed; nothing changed."));
            return null;
        }
        var token = IssueToken(facts, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        throw new CliProblemException(new CliProblem("needs_confirmation", "confirmTokenRequired",
            "aronia dev --reset empties the database, losing all content, local users, passkeys and API tokens, so it needs confirming. Nothing changed yet.",
            Hint: context.IsAgent
                ? "Show the user details.dryRun and ask. Only if they agree, run the fix command (the token is single use and lasts 10 minutes)."
                : "Review details.dryRun, then repeat the command with --confirm and the token.",
            Fix: CliProblem.Command($"{Invocation.Command(output.CommandLine)} --confirm {token}"),
            Details: new JsonObject { ["confirmToken"] = token, ["dryRun"] = facts.ToJson() }));
    }

    public static string IssueToken(ResetFacts facts, long unixSeconds) =>
        $"arc_{unixSeconds.ToString(CultureInfo.InvariantCulture)}_{TargetHash(facts.Target)}_{TokenHash(facts, unixSeconds)}";

    public static void ValidateToken(string token, ResetFacts current, long nowSeconds)
    {
        var parts = token.Split('_');
        if (parts.Length != 4 || parts[0] != "arc" || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var issued)
            || parts[2].Length != 16 || parts[3].Length != 32)
            throw BadToken("isn't valid for this reset");
        if (!string.Equals(parts[2], TargetHash(current.Target), StringComparison.Ordinal))
            throw BadToken("wasn't issued for this database");
        if (nowSeconds - issued >= LifetimeSeconds)
            throw new CliProblemException(new CliProblem("usage", "badConfirmToken", "The confirm token has expired (they last 10 minutes).",
                Hint: $"Run {Invocation.Prefix} dev --reset again and confirm with its new token."));
        if (!string.Equals(parts[3], TokenHash(current, issued), StringComparison.Ordinal))
            throw new CliProblemException(new CliProblem("conflict", "approvalStale",
                "What the last call showed has changed since it issued the confirm token.",
                Hint: $"Run {Invocation.Prefix} dev --reset again, review what it shows now, and confirm with its new token."));
    }

    private static CliProblemException BadToken(string why) =>
        new(new CliProblem("usage", "badConfirmToken", $"The confirm token {why}. Run {Invocation.Prefix} dev --reset again and confirm with the token it returns."));

    private static string TargetHash(string target) => Hash("target\n" + target)[..16];
    private static string TokenHash(ResetFacts f, long unix) => Hash($"reset\n{f.Target}\n{f.State}\n{unix.ToString(CultureInfo.InvariantCulture)}")[..32];
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static ResetFacts ProbeSqlite(string file)
    {
        var info = new FileInfo(file);
        var exists = info.Exists;
        var bytes = exists ? info.Length : 0;
        var wal = new FileInfo(file + "-wal");
        var walExists = wal.Exists;
        var state = $"db={exists}:{bytes}:{(exists ? info.LastWriteTimeUtc.Ticks : 0)}\nwal={walExists}:{(walExists ? wal.Length : 0)}:{(walExists ? wal.LastWriteTimeUtc.Ticks : 0)}";
        string targetPath;
        try { targetPath = RealPath.Of(file); } catch (IOException) { targetPath = Path.GetFullPath(file); }
        return new ResetFacts("sqlite", file, "sqlite:" + targetPath, state, null, bytes, exists ? null : "the file doesn't exist yet");
    }

    private static async Task<ResetFacts> ProbePostgresAsync(string runtime, string name, CancellationToken cancellationToken)
    {
        var target = $"postgres:{name}:{name}-pgdata:aronia";
        var database = $"{name} (volume {name}-pgdata, database aronia)";
        var (inspectExit, inspect) = await DevCommand.RunToEndAsync(runtime,
            ["container", "inspect", "-f", "{{.State.Running}}|{{.Id}}|{{.State.StartedAt}}|{{.Config.Cmd}}", name], cancellationToken).ConfigureAwait(false);
        if (inspectExit != 0)
        {
            if (inspect.Contains("no such container", StringComparison.OrdinalIgnoreCase) || inspect.Contains("no such object", StringComparison.OrdinalIgnoreCase))
                return new ResetFacts("postgres", database, target, "missing", null, null,
                    $"there is no container {name} to count in; its volume {name}-pgdata may still hold content");
            return new ResetFacts("postgres", database, target, "inspect-failed", null, null,
                $"couldn't inspect the Postgres container {name}: {inspect.Trim()}");
        }
        var parts = inspect.Trim().Split('|', 4);
        if (parts.Length < 4 || parts[0] != "true")
            return new ResetFacts("postgres", database, target, parts.Length < 4 ? "unreadable" : $"not-running:{parts[1]}:{parts[2]}", null, null,
                $"the Postgres container {name} {(parts.Length < 4 ? "couldn't be inspected" : "isn't running")}");
        var (exit, output) = await DevCommand.RunToEndAsync(runtime,
            ["exec", "-e", "PGCONNECT_TIMEOUT=3", "-e", "PGOPTIONS=-c statement_timeout=5000", name, "psql", "-U", "postgres", "-d", "aronia",
                "-p", InspectPort(parts[3]) ?? "5432", "-Atw", "-v", "ON_ERROR_STOP=1", "-c", CountsQuery], cancellationToken).ConfigureAwait(false);
        if ((exit == 0 ? ParseCounts(output) : null) is not { } v)
            return new ResetFacts("postgres", database, target, $"unreadable:{parts[1]}:{parts[2]}", null, null, $"the database in {name} couldn't be read");
        var state = $"oid={v[5]};entries={v[0]};drafts={v[1]};users={v[2]};apiTokens={v[3]};events={v[4]}";
        return new ResetFacts("postgres", database, target, state, [v[0], v[1], v[2], v[3]], null, null);
    }

    private static string? InspectPort(string cmd)
    {
        var start = cmd.IndexOf("port=", StringComparison.Ordinal);
        if (start < 0) return null;
        var digits = cmd[(start + 5)..].TakeWhile(char.IsAsciiDigit).ToArray();
        return digits.Length == 0 ? null : new string(digits);
    }

    private static long[]? ParseCounts(string output) =>
        output.Trim().Split('|') is { Length: 6 } parts && parts.All(x => long.TryParse(x, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            ? [.. parts.Select(x => long.Parse(x, CultureInfo.InvariantCulture))] : null;
}
