using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Output;

namespace Aronia.Cli.Commands;

/// <summary>What a <c>dev --reset</c> would remove, counted from the database's own system tables.</summary>
internal sealed record ResetCounts(long Entries, long Drafts, long Users, long ApiTokens);

/// <summary>
/// What <c>aronia dev --reset</c> found in the database before changing or starting anything: where it is, what it holds
/// (when it could be read cheaply), and the state a confirm token binds to.
/// </summary>
internal sealed record ResetFacts(
    string Storage,
    string Database,
    string Target,
    string State,
    ResetCounts? Counts,
    string? Unreadable)
{
    public string StateHash => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(State)));

    public JsonObject ToJson()
    {
        var data = new JsonObject
        {
            ["reset"] = true,
            ["storage"] = Storage,
            ["database"] = Database,
            ["counted"] = Counts is not null,
            ["entries"] = Counts?.Entries,
            ["drafts"] = Counts?.Drafts,
            ["users"] = Counts?.Users,
            ["apiTokens"] = Counts?.ApiTokens,
            ["loses"] = new JsonArray("content", "users", "passkeys", "apiTokens"),
            ["blobsStay"] = true,
        };
        if (Unreadable is { } why)
        {
            data["countsUnavailable"] = why;
        }
        return data;
    }
}

/// <summary>A confirm token this CLI issued for a <c>dev --reset</c>: bound to the database and the state it read.</summary>
internal sealed record ResetConfirmTokenFile
{
    public required string Target { get; init; }

    public required string StateHash { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// The confirm tokens of <c>aronia dev --reset</c>: the same <c>--dry-run</c>/<c>--confirm &lt;token&gt;</c> flow and
/// binding as the server's confirm tokens, kept beside the CLI's credentials as one file per token hash. They last ten
/// minutes and are single use; the token is bound to the database it described and to the state it read.
/// </summary>
internal static class ResetConfirmTokens
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public static string Issue(CliContext context, ResetFacts facts, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var directory = context.EnsureConfigDirectory("confirm-tokens");
        CleanExpired(directory, at);
        var token = "arc_" + Base64Url(RandomNumberGenerator.GetBytes(24));
        var hash = Hash(token);
        var file = new ResetConfirmTokenFile { Target = facts.Target, StateHash = facts.StateHash, ExpiresAt = at + Lifetime };
        var path = Path.Combine(directory, hash + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(file, CliJsonContext.Default.ResetConfirmTokenFile));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return token;
    }

    public static ResetClaim ValidateAndClaim(CliContext context, string token, ResetFacts current, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        var path = Path.Combine(context.ConfigDirectory, "confirm-tokens", Hash(token) + ".json");
        ResetConfirmTokenFile stored;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stored = JsonSerializer.Deserialize(stream, CliJsonContext.Default.ResetConfirmTokenFile)
                ?? throw new JsonException("The token file is empty.");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw BadToken("The confirm token wasn't issued for this reset of this database, or it was already used.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            throw BadToken($"The confirm token couldn't be read: {e.Message}");
        }
        if (!string.Equals(stored.Target, current.Target, StringComparison.Ordinal))
        {
            throw BadToken("The confirm token wasn't issued for this database.");
        }
        if (stored.ExpiresAt <= at)
        {
            TryDelete(path);
            throw new CliProblemException(new CliProblem("usage", "badConfirmToken",
                "The confirm token has expired (they last 10 minutes).",
                Hint: $"Run {Invocation.Prefix} dev --reset again and confirm with its new token."));
        }
        if (!string.Equals(stored.StateHash, current.StateHash, StringComparison.Ordinal))
        {
            throw new CliProblemException(new CliProblem("conflict", "approvalStale",
                "What the last call showed has changed since it issued the confirm token.",
                Hint: $"Run {Invocation.Prefix} dev --reset again, review what it shows now, and confirm with its new token."));
        }
        var claimed = path + ".claimed";
        try
        {
            File.Move(path, claimed);
        }
        catch (Exception e) when (e is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            throw BadToken("The confirm token was already used (or its file is gone).");
        }
        return new ResetClaim(path, claimed);
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static CliProblemException BadToken(string message) => new(new CliProblem("usage", "badConfirmToken", message,
        Hint: $"Run {Invocation.Prefix} dev --reset again and confirm with the token it returns."));

    private static void CleanExpired(string directory, DateTimeOffset now)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (JsonSerializer.Deserialize(stream, CliJsonContext.Default.ResetConfirmTokenFile) is { } file && file.ExpiresAt <= now)
                {
                    TryDelete(path);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // Another process's token being written, or one already gone.
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Expired is expired even if the file stays; it will be cleaned up later.
        }
    }
}

/// <summary>A claimed confirm token file: consumed when the reset succeeds, given back if it fails before then.</summary>
internal sealed class ResetClaim(string path, string claimed)
{
    public void Accept()
    {
        try
        {
            File.Delete(claimed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The state changed by the reset rejects it anyway.
        }
    }

    public void Release()
    {
        try
        {
            if (File.Exists(claimed) && !File.Exists(path))
            {
                File.Move(claimed, path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A used-up token is safer than a failure to put it back.
        }
    }
}

/// <summary>What confirming <c>aronia dev --reset</c> led to.</summary>
internal sealed class ResetAuthorization(bool dryRun, string? confirmToken, ResetClaim? claim)
{
    public bool DryRun { get; } = dryRun;

    public string? ConfirmToken { get; } = confirmToken;

    private ResetClaim? _claim = claim;

    public void Complete()
    {
        _claim?.Accept();
        _claim = null;
    }

    public void Release()
    {
        _claim?.Release();
        _claim = null;
    }
}

/// <summary>Reading what a reset would lose and asking for confirmation (docs/spec/11-dx-testing.md#the-local-dev-loop).</summary>
internal static class DevReset
{
    private const string CountsQuery = """
        SELECT (SELECT count(*) FROM entries),
               (SELECT count(*) FROM drafts),
               (SELECT count(*) FROM users),
               (SELECT count(*) FROM passkeys),
               (SELECT count(*) FROM api_tokens),
               (SELECT coalesce(max(position), 0) FROM events),
               (SELECT count(*) FROM events)
        """;

    public static async Task<ResetFacts> ProbeAsync(string? runtime, string name, string? sqliteFile, CancellationToken cancellationToken)
    {
        if (sqliteFile is not null)
        {
            return ProbeSqlite(sqliteFile);
        }
        return await ProbePostgresAsync(runtime!, name, cancellationToken).ConfigureAwait(false);
    }

    public static string Note(ResetFacts facts)
    {
        string lost;
        if (facts.Counts is { } counts)
        {
            lost = $"all content ({Count(counts.Entries, "entry", "entries")}, {Count(counts.Drafts, "draft", "drafts")}), local users ({counts.Users}), passkeys and API tokens ({counts.ApiTokens})";
        }
        else
        {
            lost = "all content (entries and drafts), local users, passkeys and API tokens";
        }
        var reason = facts.Counts is null && facts.Unreadable is { } why ? $" (no counts: {why})" : "";
        return $"Reset: starting from an empty database loses {lost}{reason}; uploaded files stay (blobs.collect removes them later).";
    }

    public static async Task<ResetAuthorization> AuthorizeAsync(CliContext context, CliOutput output, CliOutput log, ResetFacts facts, bool dryRun, string? confirm,
        CancellationToken cancellationToken)
    {
        log.Note(Note(facts));
        if (dryRun)
        {
            return new ResetAuthorization(true, ResetConfirmTokens.Issue(context, facts), null);
        }
        if (confirm is not null)
        {
            return new ResetAuthorization(false, null, ResetConfirmTokens.ValidateAndClaim(context, confirm, facts));
        }
        if (context.IsInteractive && !context.IsAgent && !output.IsJson)
        {
            context.Error.Write("Reset the database? [y/N] ");
            var answer = (await context.In.ReadLineAsync(cancellationToken).ConfigureAwait(false))?.Trim().ToLowerInvariant();
            if (answer is not ("y" or "yes"))
            {
                throw new CliProblemException(new CliProblem("cancelled", "notConfirmed", "Not confirmed; nothing changed."));
            }
            return new ResetAuthorization(false, null, null);
        }
        var token = ResetConfirmTokens.Issue(context, facts);
        var commandLine = Invocation.Command(output.CommandLine);
        throw new CliProblemException(new CliProblem("needs_confirmation", "confirmTokenRequired",
            "aronia dev --reset empties the database, losing all content, local users, passkeys and API tokens, so it needs confirming. Nothing changed yet.",
            Hint: context.IsAgent
                ? "Show the user details.dryRun and ask. Only if they agree, run the fix command (the token is single use and lasts 10 minutes)."
                : "Review details.dryRun, then repeat the command with --confirm and the token.",
            Fix: CliProblem.Command($"{commandLine} --confirm {token}"),
            Details: new JsonObject { ["confirmToken"] = token, ["dryRun"] = facts.ToJson() }));
    }

    private static ResetFacts ProbeSqlite(string file)
    {
        var target = "sqlite:" + Resolve(file);
        if (!File.Exists(file))
        {
            return new ResetFacts("sqlite", file, target, "backend=sqlite\ndatabase=absent", new ResetCounts(0, 0, 0, 0), null);
        }
        try
        {
            using var database = SqliteProbe.Open(file);
            var (counts, maxEvent) = database.Count(["entries", "drafts", "users", "passkeys", "api_tokens", "events"], "events");
            var values = new long[7];
            values[0] = counts["entries"];
            values[1] = counts["drafts"];
            values[2] = counts["users"];
            values[3] = counts["passkeys"];
            values[4] = counts["api_tokens"];
            values[5] = maxEvent ?? 0;
            values[6] = counts["events"];
            return new ResetFacts("sqlite", file, target, Observed("sqlite", "database=present\n", values),
                new ResetCounts(values[0], values[1], values[2], values[4]), null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Not a SQLite database this CLI can read (or being rewritten mid-read): say what kinds are lost, without counts.
            var state = "backend=sqlite\ndatabase=unreadable";
            try
            {
                var info = new FileInfo(file);
                state += $"\nlength={info.Length}\nmtime={info.LastWriteTimeUtc.Ticks}";
            }
            catch (Exception stat) when (stat is IOException or UnauthorizedAccessException)
            {
                // No stat to add: the file is still the database the token names.
            }
            return new ResetFacts("sqlite", file, target, state, null, $"the SQLite file couldn't be read: {e.Message}");
        }
    }

    private static async Task<ResetFacts> ProbePostgresAsync(string runtime, string name, CancellationToken cancellationToken)
    {
        var target = $"postgres:{name}:{name}-pgdata:aronia";
        var database = $"{name} (volume {name}-pgdata, database aronia)";
        var (inspectExit, inspect) = await DevCommand.RunToEndAsync(runtime,
            ["container", "inspect", "-f", "{{.State.Running}} {{.HostConfig.NetworkMode}} {{json .HostConfig.PortBindings}} {{json .Config.Cmd}}", name], cancellationToken).ConfigureAwait(false);
        if (inspectExit != 0)
        {
            return new ResetFacts("postgres", database, target, "backend=postgres\ncontainer=missing", null, $"the Postgres container {name} doesn't exist yet");
        }
        if (!inspect.TrimStart().StartsWith("true", StringComparison.Ordinal))
        {
            return new ResetFacts("postgres", database, target, "backend=postgres\ncontainer=stopped", null, $"the Postgres container {name} is stopped");
        }
        var insidePort = InspectPort(inspect) ?? "5432";
        var (exit, output) = await DevCommand.RunToEndAsync(runtime,
            ["exec", "-e", "PGCONNECT_TIMEOUT=3", name, "psql", "-U", "postgres", "-d", "aronia", "-p", insidePort,
                "-Atw", "-v", "ON_ERROR_STOP=1", "-c", $"SET search_path TO aronia; {CountsQuery}"], cancellationToken).ConfigureAwait(false);
        var values = exit == 0 ? ParseCounts(output) : null;
        if (values is null)
        {
            return new ResetFacts("postgres", database, target, "backend=postgres\ncontainer=running\nquery=unavailable", null,
                $"the database in {name} couldn't be read");
        }
        return new ResetFacts("postgres", database, target, Observed("postgres", "container=running\n", values),
            new ResetCounts(values[0], values[1], values[2], values[4]), null);
    }

    private static string? InspectPort(string inspect)
    {
        // A host-network container is started with `-c port=<port>`; a published one always listens on 5432 inside.
        const string marker = "port=";
        var index = inspect.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }
        var start = index + marker.Length;
        var end = start;
        while (end < inspect.Length && char.IsAsciiDigit(inspect[end]))
        {
            end++;
        }
        return end > start ? inspect[start..end] : null;
    }

    private static long[]? ParseCounts(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            var parts = line.Split('|');
            if (parts.Length != 7)
            {
                continue;
            }
            var values = new long[7];
            var parsed = true;
            for (var i = 0; i < parts.Length; i++)
            {
                if (!long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
                {
                    parsed = false;
                    break;
                }
            }
            if (parsed)
            {
                return values;
            }
        }
        return null;
    }

    private static string Observed(string backend, string extra, long[] values) =>
        $"backend={backend}\n{extra}entries={values[0]}\ndrafts={values[1]}\nusers={values[2]}\npasskeys={values[3]}\n" +
        $"apiTokens={values[4]}\nevents={values[5]}:{values[6]}";

    private static string Resolve(string path)
    {
        try
        {
            return RealPath.Of(path);
        }
        catch (IOException)
        {
            return Path.GetFullPath(path);
        }
    }

    private static string Count(long count, string singular, string plural) => $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? singular : plural)}";
}
