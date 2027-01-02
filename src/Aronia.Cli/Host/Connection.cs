using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Aronia.Cli.Config;
using Aronia.Cli.Output;

namespace Aronia.Cli.Host;

/// <summary>
/// A command's connection to an environment: which one (<c>--env</c>, <c>ARONIA_ENV</c>, <c>local</c>, or the only one in
/// aronia.json), the token it signs in with (the person's, or the agent's when an agent runs the CLI), what the server
/// says about itself (<c>GET /meta</c>: the environment kind, the actor, the catalog's hash) and the catalog
/// (<c>GET /operations</c>, cached per catalog hash).
/// </summary>
internal sealed class Connection : IDisposable
{
    public const string CliClient = "aronia-cli";
    public const string AgentClient = "aronia-agent";

    private readonly CliContext _context;
    private readonly CliOutput _output;
    private MetaInfo? _meta;
    private Catalog? _catalog;
    private Catalog? _dispatchCatalog;
    private readonly Lazy<HttpClient> _files;

    private Connection(CliContext context, CliOutput output, ProjectConfig? config, string name, Uri baseUrl, bool agent)
    {
        _context = context;
        _output = output;
        Config = config;
        Name = name;
        BaseUrl = baseUrl;
        Agent = agent;
        Credentials = new CredentialStore(context);
        Client = new HostClient(context, baseUrl, null, agent ? AgentClient : CliClient, agent) { SignInAgain = SignInAgainAsync };
        _files = new(() => new HttpClient(context.CreateHttpHandler(), disposeHandler: true) { BaseAddress = baseUrl, Timeout = TimeSpan.FromMinutes(5) });
        output.Environment = new EnvironmentInfo(name, null);
        // The token and everything read and written go to the host as they are, so say so where others could read them.
        if (baseUrl.Scheme == "http" && !IsLoopback && !baseUrl.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            var warning = $"{name} ({baseUrl.GetLeftPart(UriPartial.Authority)}) is plain HTTP: anyone on the way can read the token sent to it. Use an https URL.";
            if (!output.Warnings.Any(o => o is JsonValue v && v.TryGetValue(out string? text) && text == warning))
            {
                output.Warnings.Add(warning);
            }
        }
    }

    public ProjectConfig? Config { get; }

    /// <summary>The environment's name in aronia.json (or its URL when given as one).</summary>
    public string Name { get; }

    public Uri BaseUrl { get; }

    /// <summary>Whether the agent's token is used (an agent runs the CLI, or <c>aronia mcp</c>).</summary>
    public bool Agent { get; }

    public CredentialStore Credentials { get; }

    public HostClient Client { get; }

    /// <summary>For published assets' files, which need no token: one client, so an export's downloads share a connection.</summary>
    public HttpClient Files => _files.Value;

    public CliContext Context => _context;

    public CliOutput Output => _output;

    public bool IsLoopback => BaseUrl.IsLoopback || (IPAddress.TryParse(BaseUrl.Host, out var address) && IPAddress.IsLoopback(address));

    /// <summary>Opens the environment a command names. Doesn't talk to it yet.</summary>
    public static Connection Open(CliContext context, CliOutput output, string? environment, bool? agent = null)
    {
        var config = ProjectConfig.Find(context);
        // Once, however many environments a command opens.
        foreach (var warning in (config?.Warnings ?? []).Where(w => !output.Warnings.Any(o => o is JsonValue v && v.TryGetValue(out string? text) && text == w)))
        {
            output.Warnings.Add(warning);
        }
        var name = environment ?? context.GetEnvironmentVariable("ARONIA_ENV");
        if (name is not null && Uri.TryCreate(name, UriKind.Absolute, out var direct) && direct.Scheme is "http" or "https")
        {
            return new Connection(context, output, config, name, direct, agent ?? context.IsAgent);
        }
        var environments = config?.Environments ?? new Dictionary<string, Uri>();
        if (name is null)
        {
            name = environments.ContainsKey("local") ? "local" : environments.Count == 1 ? environments.Keys.First() : null;
            if (name is null)
            {
                throw new CliProblemException(new CliProblem("usage", environments.Count == 0 ? "noEnvironment" : "ambiguousEnvironment",
                    environments.Count == 0 ? "No environment to talk to: aronia.json names none, or there is no aronia.json here or above."
                        : $"Pick an environment with --env: {string.Join(", ", environments.Keys)}.",
                    Hint: "aronia.json lists environments by URL: { \"environments\": { \"local\": { \"url\": \"http://localhost:5180\" } } }. --env also takes a URL.",
                    Details: new JsonObject { ["environments"] = new JsonArray([.. environments.Keys.Select(k => (JsonNode)k)]) }));
            }
        }
        if (!environments.TryGetValue(name, out var url))
        {
            var close = Suggestions.Closest(name, environments.Keys);
            throw new CliProblemException(new CliProblem("usage", "unknownEnvironment", $"aronia.json has no environment '{name}'.",
                Hint: close is not null ? $"Did you mean '{close}'?" : $"The environments are: {string.Join(", ", environments.Keys)}.",
                Fix: close is not null ? CliProblem.Command($"--env {close}") : null,
                Details: new JsonObject { ["suggestions"] = new JsonArray(close is null ? [] : [(JsonNode)close]) }));
        }
        return new Connection(context, output, config, name, url, agent ?? context.IsAgent);
    }

    /// <summary>
    /// Signs the connection in: <c>ARONIA_TOKEN</c>, else the stored token (the agent's when <see cref="Agent"/>). Without
    /// one, a development environment over loopback signs in with the local developer identity, for the person as for an
    /// agent (and says so on stderr for the person); elsewhere an agent's token is minted with the person's
    /// (<c>tokens.create</c> with <c>agent: true</c>), and a person is asked to sign in.
    /// </summary>
    public async Task SignInAsync(CancellationToken cancellationToken)
    {
        if (Client.Token is not null)
        {
            return;
        }
        // One sign-in at a time: the MCP server handles requests concurrently, and two of them minting an agent token
        // each would leave one orphaned on the server.
        await _signIn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Client.Token is not null)
            {
                return;
            }
            if (_context.GetEnvironmentVariable("ARONIA_TOKEN") is { Length: > 0 } fromEnvironment)
            {
                Client.Token = fromEnvironment;
                return;
            }
            if (Credentials.Get(BaseUrl, Agent) is { } stored && await FreshAsync(stored, Agent, cancellationToken).ConfigureAwait(false) is { } fresh)
            {
                Client.Token = _signedIn = fresh.Token;
                return;
            }
            if (Agent)
            {
                Client.Token = _signedIn = (await ObtainAgentTokenAsync(cancellationToken).ConfigureAwait(false)).Token;
                return;
            }
            if (await LocalSignInAsync(agent: false, cancellationToken).ConfigureAwait(false) is not { } local)
            {
                throw NotSignedIn();
            }
            await Credentials.SaveAsync(BaseUrl, agent: false, local, cancellationToken).ConfigureAwait(false);
            Client.Token = _signedIn = local.Token;
            _context.Say($"Signed in to {Name} as the local developer.");
        }
        finally
        {
            _signIn.Release();
        }
    }

    private readonly SemaphoreSlim _signIn = new(1, 1);

    /// <summary>The token <see cref="SignInAsync"/> took from the credential store or got itself: the only one signed in again for.</summary>
    private string? _signedIn;

    private bool _triedSignInAgain;

    /// <summary>Set when a stored token wasn't valid on the host and the connection signed in again (aronia doctor names it).</summary>
    public bool SignedInAgain { get; private set; }

    /// <summary>
    /// A stored token the host answers <c>invalidToken</c> to, on a development environment reached over loopback, is
    /// usually a token from an earlier project on the same URL (every project starts on http://localhost:5180), whose
    /// database is gone. The connection signs in again with the local developer identity, once, replaces the stored
    /// token (the person's, or the agent's), and the request goes again. Never elsewhere: a host that isn't on loopback
    /// isn't asked, and one that isn't a development environment refuses the local developer
    /// (<c>localIdentityNotAllowed</c>), so the stored token stays and the request fails as it did. A token from
    /// <c>ARONIA_TOKEN</c>, or one a command set (<c>aronia login --token</c>), is never replaced.
    /// </summary>
    private async Task<bool> SignInAgainAsync(string failed, CancellationToken cancellationToken)
    {
        if (!IsLoopback)
        {
            return false;
        }
        await _signIn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_triedSignInAgain)
            {
                // Once per connection; a concurrent request that failed with the old token goes again with the new one.
                return SignedInAgain && Client.Token is { } current && current != failed;
            }
            if (failed != _signedIn || Client.Token != failed)
            {
                return false;
            }
            _triedSignInAgain = true;
            if (await LocalSignInAsync(Agent, cancellationToken).ConfigureAwait(false) is not { } token)
            {
                return false;
            }
            await Credentials.SaveAsync(BaseUrl, Agent, token, cancellationToken).ConfigureAwait(false);
            Client.Token = _signedIn = token.Token;
            SignedInAgain = true;
            _context.Say($"The stored token isn't valid on {Name} (a token from an earlier project on the same URL): signed in again as the local developer.");
            return true;
        }
        finally
        {
            _signIn.Release();
        }
    }

    /// <summary>
    /// The local developer identity's token, from a development environment over loopback; null when the host isn't on
    /// loopback or refuses it (<c>localIdentityNotAllowed</c>: not a development environment).
    /// </summary>
    private async Task<StoredToken?> LocalSignInAsync(bool agent, CancellationToken cancellationToken)
    {
        if (!IsLoopback)
        {
            return null;
        }
        try
        {
            return await LocalLoginAsync(agent ? AgentClient : CliClient, agent, cancellationToken).ConfigureAwait(false);
        }
        catch (CliProblemException e) when (e.Problem.Reason == "localIdentityNotAllowed")
        {
            return null;
        }
    }

    private readonly SemaphoreSlim _metaLock = new(1, 1);
    private readonly SemaphoreSlim _catalogLock = new(1, 1);

    /// <summary>
    /// A stored token that is still good: as it is, or, for a browser sign-in whose access token has expired (or is about
    /// to), refreshed with its rotating refresh token and saved. Null when it has expired and can't be refreshed. The
    /// refresh runs under the credentials lock with the file read again first, so CLI processes refresh one at a time:
    /// one that finds another already refreshed (the stored refresh token changed) uses that one's tokens.
    /// </summary>
    private async Task<StoredToken?> FreshAsync(StoredToken stored, bool agent, CancellationToken cancellationToken)
    {
        if (stored.RefreshToken is null)
        {
            return stored.ExpiresAt is null || stored.ExpiresAt > DateTimeOffset.UtcNow ? stored : null;
        }
        if (IsFresh(stored))
        {
            return stored;
        }
        using var held = await Credentials.LockAsync(cancellationToken).ConfigureAwait(false);
        var current = held.Get(BaseUrl, agent);
        if (current is null)
        {
            // Signed out meanwhile.
            return null;
        }
        if (current.RefreshToken != stored.RefreshToken)
        {
            // Another process refreshed (or signed in again) meanwhile: its tokens are the ones to use.
            if (current.RefreshToken is null || IsFresh(current))
            {
                return current.ExpiresAt is null || current.ExpiresAt > DateTimeOffset.UtcNow ? current : null;
            }
            stored = current;
        }
        using var oauth = new BrowserSignIn(_context, BaseUrl);
        try
        {
            var refreshed = await oauth.RefreshAsync(stored, cancellationToken).ConfigureAwait(false) with { Actor = stored.Actor };
            held.Save(BaseUrl, agent, refreshed);
            return refreshed;
        }
        catch (CliProblemException e) when (e.Problem.Code == "unauthenticated")
        {
            _output.Warnings.Add($"The browser sign-in to {Name} couldn't be refreshed ({e.Problem.Message}): sign in again with {Invocation.Prefix} login.");
            return null;
        }
    }

    /// <summary>Whether a stored browser sign-in's access token is good for at least another minute.</summary>
    private static bool IsFresh(StoredToken stored) => stored.ExpiresAt is { } expires && expires > DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60);

    private async Task<StoredToken> ObtainAgentTokenAsync(CancellationToken cancellationToken)
    {
        // The local developer in development over loopback; elsewhere minted with the person's token.
        var token = await LocalSignInAsync(agent: true, cancellationToken).ConfigureAwait(false);
        if (token is null && Credentials.Get(BaseUrl, agent: false) is { } stored && await FreshAsync(stored, agent: false, cancellationToken).ConfigureAwait(false) is { } person)
        {
            token = await MintAgentTokenAsync(person, cancellationToken).ConfigureAwait(false);
        }
        if (token is null)
        {
            throw NotSignedIn();
        }
        await Credentials.SaveAsync(BaseUrl, agent: true, token, cancellationToken).ConfigureAwait(false);
        return token;
    }

    /// <summary>
    /// Mints the agent's token with the person's (<c>tokens.create</c> with <c>agent: true</c>): a personal access token, or
    /// a browser sign-in's access token, whose agent token then goes with its connection (docs/spec/08-agents.md).
    /// </summary>
    public async Task<StoredToken> MintAgentTokenAsync(StoredToken person, CancellationToken cancellationToken)
    {
        // Minted with a client of its own that carries the person's token for this one request: the shared client (whose
        // requests other tasks send concurrently, as the agent) never holds the person's token.
        using var minting = new HostClient(_context, BaseUrl, person.Token, CliClient, agent: false);
        var response = await minting.SendAsync(HttpMethod.Post, HostClient.AuthoringBase + "tokens",
            new JsonObject { ["name"] = $"aronia agent ({System.Environment.MachineName})", ["client"] = AgentClient, ["agent"] = true }, null, cancellationToken).ConfigureAwait(false);
        return ToStored(response.Json!, AgentClient, agent: true);
    }

    /// <summary><c>POST /auth/local</c>: the local developer identity (development, loopback), as a personal access token.</summary>
    public async Task<StoredToken> LocalLoginAsync(string client, bool agent, CancellationToken cancellationToken)
    {
        using var anonymous = new HostClient(_context, BaseUrl, null, agent ? AgentClient : CliClient, agent);
        var response = await anonymous.SendAsync(HttpMethod.Post, HostClient.AuthoringBase + "auth/local", new JsonObject { ["client"] = client, ["agent"] = agent }, null, cancellationToken)
            .ConfigureAwait(false);
        return ToStored(response.Json!, client, agent);
    }

    public static StoredToken ToStored(JsonNode created, string client, bool agent) => new()
    {
        Token = (string?)created["secret"] ?? throw new CliProblemException(new CliProblem("internal", "badResponse", "The host returned no token secret.")),
        TokenId = (string?)created["token"]?["id"],
        Actor = (string?)created["token"]?["user"],
        Client = client,
        Agent = agent,
        ExpiresAt = created["token"]?["expiresAt"] is JsonValue expires && DateTimeOffset.TryParse((string?)expires, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : null,
        SavedAt = DateTimeOffset.UtcNow,
    };

    private CliProblemException NotSignedIn() => new(new CliProblem("unauthenticated", "notSignedIn",
        $"Not signed in to {Name} ({BaseUrl.GetLeftPart(UriPartial.Authority)}).",
        Hint: Agent ? $"Ask the user to sign in ({Invocation.Prefix} login), or to give you an agent token ({Invocation.Prefix} login --agent --token aru_…)." : "Sign in first.",
        Fix: Invocation.Fix($"login --env {Name}")));

    /// <summary><c>GET /meta</c> (once): sets the envelope's environment kind and actor, and warns when the server's version differs from the CLI's.</summary>
    public async Task<MetaInfo> MetaAsync(CancellationToken cancellationToken)
    {
        if (_meta is not null)
        {
            return _meta;
        }
        await SignInAsync(cancellationToken).ConfigureAwait(false);
        await _metaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_meta is not null)
            {
                return _meta;
            }
            var response = await Client.SendAsync(HttpMethod.Get, HostClient.AuthoringBase + "meta", null, null, cancellationToken).ConfigureAwait(false);
            var meta = response.Json.Deserialize(CliJsonContext.Default.MetaInfo) ?? new MetaInfo();
            _output.Environment = new EnvironmentInfo(Name, meta.Environment);
            _output.Actor = meta.ActorLabel;
            if (VersionWarning(meta.Version) is { } warning)
            {
                _output.Warnings.Add(warning);
            }
            return _meta = meta;
        }
        finally
        {
            _metaLock.Release();
        }
    }

    /// <summary>A warning when the server's semantic version differs from the CLI's, build metadata aside (the catalog is read live, so calls still bind).</summary>
    public static string? VersionWarning(string serverVersion) =>
        VersionComparison.Compare(serverVersion, CliOutput.Version) switch
        {
            null or 0 => null,
            < 0 => $"The server runs Aronia {serverVersion} and this CLI is {CliOutput.Version}. The host is older, so update the host to match this CLI. Commands still work while the versions differ.",
            _ => $"The server runs Aronia {serverVersion} and this CLI is {CliOutput.Version}. This CLI is older, so update the CLI to match the host. Run {Invocation.Prefix} doctor for the update command. Commands still work while the versions differ.",
        };

    /// <summary>
    /// The catalog (<c>GET /operations</c>), cached in the user's config folder per host and catalog hash. A cached copy
    /// is used only when it names the same host and hash and its content still matches the SHA-256 recorded with it;
    /// either way every operation's path must be a path on the host (<see cref="CatalogPaths"/>), so a catalog can
    /// never send a request, or the token with it, elsewhere.
    /// </summary>
    public async Task<Catalog> CatalogAsync(CancellationToken cancellationToken)
    {
        if (_catalog is not null)
        {
            return _catalog;
        }
        var meta = await MetaAsync(cancellationToken).ConfigureAwait(false);
        await _catalogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _catalog ??= await ReadCatalogAsync(meta, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _catalogLock.Release();
        }
    }

    /// <summary>
    /// The catalog as calling an operation needs it: everything but the input and result schemas, examples, reasons
    /// and MCP tool that only <c>op</c>, <c>ops</c>, <c>mcp</c> and <c>skill</c> read. It is cached in a file of its
    /// own beside the whole catalog's, under the same checks.
    /// </summary>
    public async Task<Catalog> DispatchCatalogAsync(CancellationToken cancellationToken)
    {
        if (_catalog is not null)
        {
            return _catalog;
        }
        if (_dispatchCatalog is not null)
        {
            return _dispatchCatalog;
        }
        var meta = await MetaAsync(cancellationToken).ConfigureAwait(false);
        await _catalogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _catalog ?? (_dispatchCatalog ??= await ReadCatalogAsync(meta, cancellationToken, detailed: false).ConfigureAwait(false));
        }
        finally
        {
            _catalogLock.Release();
        }
    }

    private async Task<Catalog> ReadCatalogAsync(MetaInfo meta, CancellationToken cancellationToken, bool detailed = true)
    {
        var host = CredentialStore.Key(BaseUrl);
        var key = CachedCatalog.KeyOf(host, meta.CatalogHash);
        CatalogList list;
        if (detailed)
        {
            list = await ReadContentAsync(CliJsonContext.Default.CatalogList).ConfigureAwait(false) ?? new CatalogList();
        }
        else
        {
            // The whole catalog is megabytes and most commands need a few percent of it, so that part has a file of its own.
            var name = $"catalog-{key}-{CatalogSummaryList.Shape}.json";
            var summary = ReadCached(name, CliJsonContext.Default.CatalogSummaryList);
            if (summary is null)
            {
                summary = await ReadContentAsync(CliJsonContext.Default.CatalogSummaryList).ConfigureAwait(false) ?? new CatalogSummaryList();
                WriteCached(name, JsonSerializer.Serialize(summary, CliJsonContext.Default.CatalogSummaryList));
            }
            list = new CatalogList { Items = [.. summary.Items.Select(o => o.ToOperation())] };
        }
        foreach (var operation in list.Items.Where(o => o.Http is not null))
        {
            CatalogPaths.Require(operation.Http!.Path, $"'{operation.Name}'");
        }
        return new Catalog(list.Items, meta.CatalogHash);

        // The catalog from its cached copy, else from the host, which is then cached.
        async Task<T?> ReadContentAsync<T>(JsonTypeInfo<T> type) where T : class
        {
            var name = $"catalog-{key}.json";
            if (ReadCached(name, type) is { } cached)
            {
                return cached;
            }
            var response = await Client.SendAsync(HttpMethod.Get, HostClient.AuthoringBase + "operations", null, null, cancellationToken).ConfigureAwait(false);
            var read = response.Json is { } json ? json.Deserialize(type) : null;
            if (meta.CatalogHash.Length > 0)
            {
                WriteCached(name, response.Json!.ToJsonString());
            }
            return read;
        }

        T? ReadCached<T>(string name, JsonTypeInfo<T> type) where T : class
        {
            var path = Path.Combine(_context.ConfigDirectory, "cache", name);
            if (meta.CatalogHash.Length == 0 || !File.Exists(path))
            {
                return null;
            }
            try
            {
                var cached = JsonSerializer.Deserialize(File.ReadAllText(path), CliJsonContext.Default.CachedCatalog);
                return cached is not null && cached.Host == host && cached.CatalogHash == meta.CatalogHash && cached.Content is { } content
                    && CachedCatalog.Sha256(content) == cached.ContentSha256 ? JsonSerializer.Deserialize(content, type) : null;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // A cache that can't be read is only slower: the catalog is fetched again.
                return null;
            }
        }

        void WriteCached(string name, string content)
        {
            if (meta.CatalogHash.Length == 0)
            {
                return;
            }
            try
            {
                File.WriteAllText(Path.Combine(_context.EnsureConfigDirectory("cache"), name), JsonSerializer.Serialize(new CachedCatalog
                {
                    Host = host,
                    CatalogHash = meta.CatalogHash,
                    ContentSha256 = CachedCatalog.Sha256(content),
                    Content = content,
                }, CliJsonContext.Default.CachedCatalog));
            }
            catch (IOException)
            {
                // A cache that can't be written is only slower.
            }
        }
    }

    /// <summary>The project's write target in this environment (<c>aronia cs use</c>): a changeset id, <c>shared</c>, or null.</summary>
    public string? Target => Config is null ? null : Credentials.GetTarget(Config.Path, BaseUrl);

    public void Dispose()
    {
        Client.Dispose();
        if (_files.IsValueCreated)
        {
            _files.Value.Dispose();
        }
        _signIn.Dispose();
        _metaLock.Dispose();
        _catalogLock.Dispose();
    }
}
