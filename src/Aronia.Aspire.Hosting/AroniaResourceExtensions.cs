using System.Text.Json;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>Options for <see cref="AroniaResourceExtensions.AddAronia{TProject}"/>.</summary>
public sealed class AroniaResourceOptions
{
    /// <summary>The project root, where aronia.json, seed/plan.yaml and the local tool manifest are. Default: the AppHost's parent folder.</summary>
    public string? ProjectRoot { get; set; }

    /// <summary>The Postgres image tag. Aronia needs PostgreSQL 18 or later. Default <c>18</c>.</summary>
    public string PostgresTag { get; set; } = "18";

    /// <summary>Apply the seed plan (<c>aronia seed --if-empty</c>) once the host is ready when the database is empty. Default true; after the first start, <c>aronia seed</c> applies it again.</summary>
    public bool Seed { get; set; } = true;

    /// <summary>Run <c>aronia codegen --watch</c>, so a change to the model reaches the front end's types. Default true.</summary>
    public bool Codegen { get; set; } = true;

    /// <summary>
    /// The aronia CLI the seed and codegen run with. Default (null): the project's local tool (<c>dotnet tool restore</c>,
    /// then <c>dotnet aronia</c>). Otherwise an executable, relative to the project root or absolute: a CLI built from
    /// source, for example.
    /// </summary>
    public string? Cli { get; set; }
}

/// <summary>An Aronia project in an Aspire app model: the host and what it runs with.</summary>
public sealed class AroniaResources
{
    internal AroniaResources(IResourceBuilder<ProjectResource> host, IResourceBuilder<PostgresDatabaseResource>? database,
        IResourceBuilder<ParameterResource> developmentToken, IResourceBuilder<ParameterResource> revalidateSecret, string projectRoot, int webPort)
    {
        Host = host;
        _database = database;
        DevelopmentToken = developmentToken;
        RevalidateSecret = revalidateSecret;
        ProjectRoot = projectRoot;
        WebPort = webPort;
    }

    private readonly IResourceBuilder<PostgresDatabaseResource>? _database;

    /// <summary>The CMS host (the project).</summary>
    public IResourceBuilder<ProjectResource> Host { get; }

    /// <summary>Its database (<c>ConnectionStrings:aronia</c>). A host with SQLite storage has none here: its database is a file it opens itself.</summary>
    public IResourceBuilder<PostgresDatabaseResource> Database => _database
        ?? throw new InvalidOperationException("The host keeps its content in a SQLite file (dev.storage in aronia.json), so there is no Postgres resource.");

    /// <summary>The development token's secret part (the token is <c>aru_dev_{value}</c>): the local developer identity, for the seed and the CLI.</summary>
    public IResourceBuilder<ParameterResource> DevelopmentToken { get; }

    /// <summary>The revalidate webhook's secret part (the secret is <c>whsec_{value}</c>).</summary>
    public IResourceBuilder<ParameterResource> RevalidateSecret { get; }

    /// <summary>The project root.</summary>
    public string ProjectRoot { get; }

    /// <summary>
    /// The front end's port: <c>dev.webPort</c> in aronia.json (default 5181), the port <c>aronia dev</c> uses. Give it to the
    /// front end's endpoint, so the ports live in aronia.json only.
    /// </summary>
    public int WebPort { get; }

    /// <summary>The host's HTTP endpoint.</summary>
    public EndpointReference Endpoint => Host.GetEndpoint("http");

    /// <summary>The development token, as the host and the CLI (<c>ARONIA_TOKEN</c>) take it.</summary>
    public ReferenceExpression DevelopmentTokenValue => ReferenceExpression.Create($"aru_dev_{DevelopmentToken}");

    /// <summary>The revalidate webhook's secret, as the host and the front end (<c>ARONIA_REVALIDATE_SECRET</c>) take it.</summary>
    public ReferenceExpression RevalidateSecretValue => ReferenceExpression.Create($"whsec_{RevalidateSecret}");
}

/// <summary>
/// Aspire resources for Aronia (docs/spec/11-dx-testing.md#the-local-dev-loop): <c>aspire run</c> starts Postgres with a
/// persistent volume, the host, the seed and codegen, and the front end, wired together.
/// </summary>
public static class AroniaResourceExtensions
{
    /// <summary>
    /// Adds an Aronia host: Postgres 18 with a persistent volume and its database (<c>ConnectionStrings:aronia</c>; neither when
    /// aronia.json's <c>dev.storage</c> is <c>sqlite</c>, as the host opens its file itself), the
    /// project with a generated development token (<c>Aronia:Authoring:DevelopmentToken</c>) and asset URLs on its own
    /// endpoint (<c>Aronia:Media:BaseUrl</c>), ready when <c>/health/ready</c> answers; then <c>dotnet tool restore</c>,
    /// <c>aronia seed --if-empty</c> once the host is ready (only an empty database is seeded; <c>aronia seed</c> applies
    /// the plan again when asked) and <c>aronia codegen --watch</c>, from the project root. The host listens on the port of aronia.json's
    /// <c>environments.local.url</c>, as under <c>aronia dev</c>, whatever its launch profile says.
    /// </summary>
    public static AroniaResources AddAronia<TProject>(this IDistributedApplicationBuilder builder, string name = "cms", AroniaResourceOptions? options = null)
        where TProject : IProjectMetadata, new()
    {
        ArgumentNullException.ThrowIfNull(builder);
        options ??= new AroniaResourceOptions();
        var root = Path.GetFullPath(options.ProjectRoot ?? Path.Combine(builder.AppHostDirectory, ".."));
        var (cmsPort, webPort, sqlite) = ReadSettings(root);
        IResourceBuilder<PostgresDatabaseResource>? database = null;
        if (!sqlite)
        {
            var volume = $"{Sanitize(builder.Environment.ApplicationName)}-{name}-pgdata";
            // PostgreSQL 18 images keep their data under /var/lib/postgresql/18, so the volume mounts one level up.
            database = builder.AddPostgres($"{name}-postgres")
                .WithImageTag(options.PostgresTag)
                .WithVolume(volume, "/var/lib/postgresql")
                .AddDatabase($"{name}-db", "aronia");
        }
        var token = builder.AddParameter($"{name}-dev-token", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: false);
        var revalidate = builder.AddParameter($"{name}-revalidate-secret", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: false);

        var host = builder.AddProject<TProject>(name)
            .WithHttpHealthCheck("/health/ready");
        if (database is not null)
        {
            host.WithReference(database, "aronia").WaitFor(database);
        }
        if (cmsPort is { } port)
        {
            host.WithEndpoint("http", endpoint => endpoint.Port = port);
        }
        var resources = new AroniaResources(host, database, token, revalidate, root, webPort ?? 5181);
        host.WithEnvironment("Aronia__Authoring__DevelopmentToken", resources.DevelopmentTokenValue)
            .WithEnvironment("Aronia__Media__BaseUrl", resources.Endpoint);

        if (options.Seed || options.Codegen)
        {
            // The local tool needs restoring first; a CLI given by path runs as it is.
            var tools = options.Cli is null ? builder.AddExecutable($"{name}-tools", "dotnet", root, "tool", "restore") : null;
            var command = options.Cli is { } cli ? Path.GetFullPath(cli, root) : "dotnet";
            string[] prefix = options.Cli is null ? ["aronia"] : [];
            if (options.Seed)
            {
                // Aspire reads the output through a pipe, where the CLI writes JSON. The text names the command to run after a skip.
                var seed = builder.AddExecutable($"{name}-seed", command, root, [.. prefix, "seed", "--if-empty", "--text"])
                    .WithEnvironment("ARONIA_ENV", resources.Endpoint)
                    .WithEnvironment("ARONIA_TOKEN", resources.DevelopmentTokenValue)
                    .WithEnvironment("ARONIA_AGENT", "0")
                    .WaitFor(host);
                if (tools is not null)
                {
                    seed.WaitForCompletion(tools);
                }
            }
            if (options.Codegen)
            {
                var codegen = builder.AddExecutable($"{name}-codegen", command, root, [.. prefix, "codegen", "--watch"]);
                if (tools is not null)
                {
                    codegen.WaitForCompletion(tools);
                }
            }
        }
        return resources;
    }

    /// <summary>
    /// The host's and the front end's ports from aronia.json in the project root (<c>environments.local.url</c> and
    /// <c>dev.webPort</c>; null where it doesn't say) and whether the host has SQLite storage (<c>dev.storage</c>), which the CLI and
    /// <c>aronia dev</c> read too.
    /// </summary>
    internal static (int? Cms, int? Web, bool Sqlite) ReadSettings(string root)
    {
        var file = Path.Combine(root, "aronia.json");
        if (!File.Exists(file))
        {
            return (null, null, false);
        }
        using var document = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var json = document.RootElement;
        int? cms = json.TryGetProperty("environments", out var environments) && environments.ValueKind == JsonValueKind.Object
            && environments.TryGetProperty("local", out var local) && local.ValueKind == JsonValueKind.Object
            && local.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
            && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) && uri.IsLoopback
                ? uri.Port : null;
        int? web = json.TryGetProperty("dev", out var dev) && dev.ValueKind == JsonValueKind.Object
            && dev.TryGetProperty("webPort", out var webPort) && webPort.TryGetInt32(out var value)
                ? value : null;
        var storage = dev.ValueKind == JsonValueKind.Object && dev.TryGetProperty("storage", out var named) && named.ValueKind != JsonValueKind.Null ? named.ToString() : "postgres";
        // As aronia dev does: a misspelt sqlite would otherwise start a database the host never opens.
        if (storage is not ("postgres" or "sqlite"))
        {
            throw new InvalidOperationException($"'{file}' has \"dev.storage\": \"{storage}\", which is neither \"postgres\" nor \"sqlite\".");
        }
        return (cms, web, storage == "sqlite");
    }

    /// <summary>
    /// Wires a front end to the Aronia host: <c>ARONIA_URL</c> (and <c>ARONIA_READ_TOKEN</c> when a read token is given)
    /// for its server-side reads, and the revalidate webhook from the host to the front end's endpoint
    /// (<c>Aronia:Webhooks:Endpoints:{name}</c> with <c>Kind=revalidate</c>, posting to <c>/__aronia/revalidate</c>,
    /// signed with the secret the front end gets as <c>ARONIA_REVALIDATE_SECRET</c>). It starts once the host is ready, with
    /// <c>ASTRO_TELEMETRY_DISABLED=1</c> (Astro's anonymous telemetry off).
    /// With <paramref name="site"/>, the front end serves that site: its origin and preview address (<c>Aronia:Sites:{site}:Origin</c>
    /// and <c>:PreviewUrl</c>) are the front end's endpoint, so <c>GET /sites</c> gives the front end its absolute URLs and
    /// previews open there. For a site with a host per locale, name the <paramref name="locale"/> the endpoint serves too
    /// (<c>Aronia:Sites:{site}:Locales:{locale}:Origin</c> and <c>:PreviewUrl</c>). Without a site, nothing previews at this front end.
    /// These variables are set when the AppHost starts: after renaming a model's site, restart the AppHost and update the site
    /// name here (<c>aronia dev</c> follows the manifest instead).
    /// </summary>
    public static IResourceBuilder<T> WithAronia<T>(this IResourceBuilder<T> frontEnd, AroniaResources aronia, string endpointName = "http",
        IResourceBuilder<ParameterResource>? readToken = null, string revalidatePath = "/__aronia/revalidate", string? site = null, string? locale = null)
        where T : IResourceWithEnvironment, IResourceWithEndpoints, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(frontEnd);
        ArgumentNullException.ThrowIfNull(aronia);
        var endpoint = frontEnd.GetEndpoint(endpointName);
        var key = Sanitize(frontEnd.Resource.Name);
        aronia.Host
            .WithEnvironment($"Aronia__Webhooks__Endpoints__{key}__Url", ReferenceExpression.Create($"{endpoint}{revalidatePath}"))
            .WithEnvironment($"Aronia__Webhooks__Endpoints__{key}__Secret", aronia.RevalidateSecretValue)
            .WithEnvironment($"Aronia__Webhooks__Endpoints__{key}__Kind", "revalidate");
        if (site is not null)
        {
            // The site is public at this front end, and previewed there (the admin's preview pane, preview links, the assistant).
            var prefix = locale is null ? $"Aronia__Sites__{site}__" : $"Aronia__Sites__{site}__Locales__{locale}__";
            aronia.Host
                .WithEnvironment(prefix + "Origin", ReferenceExpression.Create($"{endpoint}"))
                .WithEnvironment(prefix + "PreviewUrl", ReferenceExpression.Create($"{endpoint}"));
        }
        frontEnd
            .WithEnvironment("ARONIA_URL", aronia.Endpoint)
            .WithEnvironment("ARONIA_REVALIDATE_SECRET", aronia.RevalidateSecretValue)
            // Astro's anonymous telemetry stays off wherever this front end runs (other front ends ignore the variable).
            .WithEnvironment("ASTRO_TELEMETRY_DISABLED", "1")
            .WaitFor(aronia.Host);
        if (readToken is not null)
        {
            frontEnd.WithEnvironment("ARONIA_READ_TOKEN", readToken);
        }
        return frontEnd;
    }

    /// <summary>
    /// Signs people in to the remote MCP server's OAuth flow through an OIDC provider (<c>Aronia:Identity:Oidc</c>): its
    /// issuer URL, the client id the host is registered with, and the client secret as a secret parameter. Without one,
    /// a development host signs in the local developer.
    /// </summary>
    public static AroniaResources WithOidc(this AroniaResources aronia, string authority, string clientId, IResourceBuilder<ParameterResource>? clientSecret = null)
    {
        ArgumentNullException.ThrowIfNull(aronia);
        aronia.Host
            .WithEnvironment("Aronia__Identity__Oidc__Authority", authority)
            .WithEnvironment("Aronia__Identity__Oidc__ClientId", clientId);
        if (clientSecret is not null)
        {
            aronia.Host.WithEnvironment("Aronia__Identity__Oidc__ClientSecret", clientSecret);
        }
        return aronia;
    }

    private static string Sanitize(string value) =>
        new([.. value.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]);
}
