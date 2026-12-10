using System.Text.Json;

namespace Aronia.Cli.Host;

/// <summary>A token the CLI keeps for a host: the secret, its id (for <c>logout</c>), who it signs in as, when it expires, and a browser sign-in's refresh token.</summary>
internal sealed record StoredToken
{
    public required string Token { get; init; }

    public string? TokenId { get; init; }

    public string? Actor { get; init; }

    public string? Client { get; init; }

    public bool Agent { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public DateTimeOffset SavedAt { get; init; }

    // A browser sign-in's OAuth tokens (docs/spec/08-agents.md#install-and-connect): the rotating refresh token, and where
    // to refresh and revoke it. Null for personal access tokens.

    public string? RefreshToken { get; init; }

    public string? Issuer { get; init; }

    public string? ClientId { get; init; }

    public string? Resource { get; init; }

    public string? TokenEndpoint { get; init; }

    public string? RevocationEndpoint { get; init; }

    /// <summary>
    /// The keychain account the secrets are kept under, when they are in the OS keychain: then <see cref="Token"/> is
    /// empty in the file, and <see cref="RefreshToken"/> empty when there is one (null when there is none).
    /// </summary>
    public string? Keychain { get; init; }

    /// <summary>Whether this sign-in just happened with the device flow (not stored).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Device { get; init; }
}

/// <summary>A host's tokens: the person's, and the one coding agents use (an agent token: writes go to its per-client changeset).</summary>
internal sealed record HostCredentials
{
    public StoredToken? User { get; init; }

    public StoredToken? Agent { get; init; }
}

internal sealed record CredentialFile
{
    public int Version { get; init; } = 1;

    public Dictionary<string, HostCredentials> Hosts { get; init; } = [];

    /// <summary>Each project's write target (<c>aronia cs use</c>): aronia.json's path → host URL → a changeset id or <c>shared</c>.</summary>
    public Dictionary<string, Dictionary<string, string>> Targets { get; init; } = [];
}

/// <summary>
/// The CLI's credential store: <c>credentials.json</c> in <see cref="CliContext.ConfigDirectory"/>, readable and writable
/// by the user only (mode 0600 on Unix), keyed by the host's URL. <c>ARONIA_TOKEN</c> overrides it for every host.
/// The secrets (access and refresh tokens) go to the OS keychain where <see cref="CliContext.Keychain"/> gives one (v1,
/// docs/spec/08-agents.md#install-and-connect), the rest stays in the file; without a keychain, or when it refuses a
/// secret, the secret stays in the file.
/// Every change is a read-modify-write under <c>credentials.json.lock</c> (<see cref="Lock"/>), so CLI processes running
/// at once never write back a rotated refresh token another one replaced.
/// </summary>
internal sealed class CredentialStore(CliContext context)
{
    /// <summary>How long a process waits for another to finish with the file (a refresh holds it for one token request).</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(2);

    public string Path => System.IO.Path.Combine(context.ConfigDirectory, "credentials.json");

    public string LockPath => Path + ".lock";

    /// <summary>
    /// Takes the credentials lock: an exclusively opened lock file (<see cref="FileShare.None"/>: an advisory
    /// <c>flock</c> on Unix, a sharing violation on Windows), so it holds between processes and between threads alike.
    /// The file stays (deleting it would let two processes lock two different files). Not re-entrant: what is done while
    /// holding it goes through the returned lock (<see cref="CredentialLock.Save"/>).
    /// </summary>
    public CredentialLock Lock(CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            if (TryLock(deadline, cancellationToken) is { } held)
            {
                return held;
            }
            // Another process (or thread) holds it.
            Thread.Sleep(Random.Shared.Next(10, 40));
        }
    }

    /// <summary><see cref="Lock"/> for async callers: it waits with <see cref="Task.Delay(int, CancellationToken)"/>, never blocking a thread.</summary>
    public async Task<CredentialLock> LockAsync(CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + LockTimeout;
        while (true)
        {
            if (TryLock(deadline, cancellationToken) is { } held)
            {
                return held;
            }
            await Task.Delay(Random.Shared.Next(10, 40), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One attempt at the lock: the lock, or null while another holds it (until the deadline, then a problem).</summary>
    private CredentialLock? TryLock(DateTime deadline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.EnsureConfigDirectory();
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            return new CredentialLock(this, new FileStream(LockPath, options));
        }
        catch (IOException) when (DateTime.UtcNow < deadline)
        {
            return null;
        }
        catch (IOException e)
        {
            // The lock is held by an open file, so it goes when its holder exits: there is nothing to delete by hand.
            throw new CliProblemException(new CliProblem("unavailable", "credentialsLocked",
                $"{Path} stayed locked by another aronia process for {LockTimeout.TotalMinutes:0} minutes ({e.Message}).",
                Hint: "Wait for the other aronia command to finish, or stop it."));
        }
    }

    /// <summary>The credentials lock, held until disposed: reads and saves made through it see and keep every other process's changes.</summary>
    internal sealed class CredentialLock(CredentialStore store, FileStream lockFile) : IDisposable
    {
        public StoredToken? Get(Uri baseUrl, bool agent) => store.Get(baseUrl, agent);

        public void Save(Uri baseUrl, bool agent, StoredToken? token) => store.Write(file => store.SetToken(file, baseUrl, agent, token));

        public void Dispose() => lockFile.Dispose();
    }

    public static string Key(Uri baseUrl) => baseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/";

    public CredentialFile Read()
    {
        if (!File.Exists(Path))
        {
            return new CredentialFile();
        }
        try
        {
            // Shared for writing and deleting: a reader never blocks the File.Move another process replaces the file with
            // (Windows refuses to replace a file opened without FileShare.Delete).
            using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(stream, CliJsonContext.Default.CredentialFile) ?? new CredentialFile();
        }
        catch (FileNotFoundException)
        {
            return new CredentialFile();
        }
        catch (JsonException e)
        {
            throw new CliProblemException(new CliProblem("internal", "badCredentials", $"{Path} isn't valid: {e.Message}",
                Hint: $"Delete it and sign in again with {Invocation.Prefix} login.", Fix: Invocation.Fix("login")));
        }
    }

    public StoredToken? Get(Uri baseUrl, bool agent)
    {
        var hosts = Read().Hosts;
        var stored = hosts.TryGetValue(Key(baseUrl), out var credentials) ? agent ? credentials.Agent : credentials.User : null;
        if (stored?.Keychain is not { } account)
        {
            return stored;
        }
        // In the keychain: read back from it (the platform's, whatever ARONIA_KEYCHAIN says now). Gone from it (the
        // person removed it, another machine's file) is signed out.
        var vault = context.OpenKeychain(context.GetEnvironmentVariable);
        if (vault?.Get(account + " token") is not { } token)
        {
            return null;
        }
        string? refresh = null;
        if (stored.RefreshToken is not null && (refresh = vault.Get(account + " refresh")) is null)
        {
            return null;
        }
        return stored with { Token = token, RefreshToken = refresh, Keychain = null };
    }

    /// <summary>The keychain account of a host's token: its URL, and whose it is.</summary>
    public static string Account(Uri baseUrl, bool agent) => $"{Key(baseUrl)} {(agent ? "agent" : "user")}";

    public void Save(Uri baseUrl, bool agent, StoredToken? token) => Update(file => SetToken(file, baseUrl, agent, token));

    /// <summary><see cref="Save"/> for async callers (the lock is waited for without blocking a thread).</summary>
    public async Task SaveAsync(Uri baseUrl, bool agent, StoredToken? token, CancellationToken cancellationToken)
    {
        using var held = await LockAsync(cancellationToken).ConfigureAwait(false);
        held.Save(baseUrl, agent, token);
    }

    private void SetToken(CredentialFile file, Uri baseUrl, bool agent, StoredToken? token)
    {
        var key = Key(baseUrl);
        var current = file.Hosts.GetValueOrDefault(key) ?? new HostCredentials();
        var account = Account(baseUrl, agent);
        if ((agent ? current.Agent : current.User)?.Keychain is not null)
        {
            // What the keychain held for this token goes before anything replaces it.
            var old = context.OpenKeychain(context.GetEnvironmentVariable);
            old?.Remove(account + " token");
            old?.Remove(account + " refresh");
        }
        if (token is not null && context.Keychain is { } vault && vault.Set(account + " token", token.Token)
            && (token.RefreshToken is not { } refresh || vault.Set(account + " refresh", refresh)))
        {
            token = token with { Token = "", RefreshToken = token.RefreshToken is null ? null : "", Keychain = account };
        }
        else if (token is not null && context.Keychain is { } refused)
        {
            // The keychain refused (locked, no keyring): the secret stays in the file, readable by the user only.
            refused.Remove(account + " token");
            refused.Remove(account + " refresh");
        }
        current = agent ? current with { Agent = token } : current with { User = token };
        if (current.User is null && current.Agent is null)
        {
            file.Hosts.Remove(key);
        }
        else
        {
            file.Hosts[key] = current;
        }
    }

    public string? GetTarget(string project, Uri baseUrl) =>
        Read().Targets.TryGetValue(project, out var hosts) && hosts.TryGetValue(Key(baseUrl), out var target) ? target : null;

    public void SetTarget(string project, Uri baseUrl, string? target) => Update(file =>
    {
        var hosts = file.Targets.GetValueOrDefault(project) ?? [];
        if (target is null)
        {
            hosts.Remove(Key(baseUrl));
        }
        else
        {
            hosts[Key(baseUrl)] = target;
        }
        if (hosts.Count == 0)
        {
            file.Targets.Remove(project);
        }
        else
        {
            file.Targets[project] = hosts;
        }
    });

    /// <summary>A read-modify-write of the file under the lock.</summary>
    private void Update(Action<CredentialFile> change)
    {
        using var held = Lock();
        Write(change);
    }

    /// <summary>A read-modify-write of the file; the caller holds the lock.</summary>
    private void Write(Action<CredentialFile> change)
    {
        var file = Read();
        change(file);
        context.EnsureConfigDirectory();
        var temp = Path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var stream = new FileStream(temp, options))
        {
            JsonSerializer.Serialize(stream, file, CliJsonContext.Default.CredentialFile);
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        MoveWithRetry(temp, Path);
    }

    /// <summary>
    /// Replaces the file. On Windows a reader that opened it without <see cref="FileShare.Delete"/> (an older aronia, an
    /// editor, an antivirus scan) makes the move fail for a moment, so it is tried again briefly before giving up.
    /// </summary>
    private static void MoveWithRetry(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 10)
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }
}
