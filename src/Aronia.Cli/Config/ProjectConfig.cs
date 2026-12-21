using System.Text.Json;

namespace Aronia.Cli.Config;

/// <summary>
/// <c>aronia.json</c>: the project's environments by URL, the model project and the codegen output. It holds no
/// secrets and is committed. Paths are relative to the file. Members the CLI doesn't know are ignored.
/// See docs/spec/11-dx-testing.md#aroniajson.
/// </summary>
internal sealed record ProjectConfigFile
{
    public Dictionary<string, EnvironmentEntry>? Environments { get; init; }

    /// <summary>The model project's directory; its manifest is <c>aronia.schema.json</c> in it.</summary>
    public string? Model { get; init; }

    public CodegenEntry? Codegen { get; init; }

    /// <summary>The seed plan, applied by <c>aronia seed</c> (default <c>seed/plan.yaml</c>).</summary>
    public string? Seed { get; init; }

    /// <summary>What <c>aronia dev</c> starts: the host project and the front end.</summary>
    public DevEntry? Dev { get; init; }

    /// <summary>The removed <c>preview</c> (<c>{ "url" }</c>): read only to say that the host gives preview links now.</summary>
    public JsonElement? Preview { get; init; }
}

internal sealed record DevEntry
{
    /// <summary>The host project's directory (<c>Example.Cms</c>).</summary>
    public string? Host { get; init; }

    /// <summary>The front end's directory (<c>web</c>).</summary>
    public string? Web { get; init; }

    /// <summary>The front end's port (default 5181).</summary>
    public int? WebPort { get; init; }

    /// <summary>Where the host keeps its content: <c>postgres</c> (the default), which <c>aronia dev</c> starts, or <c>sqlite</c>, a file of the host's own.</summary>
    public string? Storage { get; init; }

    /// <summary>The port Postgres listens on, on 127.0.0.1 (<c>--pg-port</c> wins; default 55432). Unused with SQLite storage.</summary>
    public int? PgPort { get; init; }
}

internal sealed record EnvironmentEntry
{
    /// <summary>The host's base URL, such as <c>http://localhost:5180</c>.</summary>
    public string? Url { get; init; }
}

internal sealed record CodegenEntry
{
    /// <summary>Where <c>aronia codegen</c> writes the TypeScript module.</summary>
    public string? Output { get; init; }

    /// <summary>GraphQL's outputs: the introspection module for gql.tada, and the trusted documents of <c>documents</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("graphql")]
    public GraphQLCodegenEntry? GraphQL { get; init; }
}

internal sealed record GraphQLCodegenEntry
{
    /// <summary>Globs of the front end's sources (relative to aronia.json) whose GraphQL documents become trusted documents.</summary>
    public string[]? Documents { get; init; }
}

/// <summary>A loaded <c>aronia.json</c> with its paths made absolute.</summary>
internal sealed record ProjectConfig(
    string Path,
    IReadOnlyDictionary<string, Uri> Environments,
    string? ModelDirectory,
    string? CodegenOutput)
{
    /// <summary>The seed plan's path (<c>seed</c>, default <c>seed/plan.yaml</c> beside aronia.json).</summary>
    public string SeedPlan { get; init; } = "";

    /// <summary>The host project's directory for <c>aronia dev</c> (<c>dev.host</c>); null when not configured.</summary>
    public string? DevHost { get; init; }

    /// <summary>The front end's directory for <c>aronia dev</c> (<c>dev.web</c>); null when not configured.</summary>
    public string? DevWeb { get; init; }

    /// <summary>The front end's port for <c>aronia dev</c> (<c>dev.webPort</c>, default 5181).</summary>
    public int DevWebPort { get; init; } = 5181;

    /// <summary>Whether the host keeps its content in a SQLite file (<c>dev.storage</c> is <c>sqlite</c>), so <c>aronia dev</c> starts no Postgres.</summary>
    public bool Sqlite { get; init; }

    /// <summary>The port Postgres listens on for <c>aronia dev</c> (<c>dev.pgPort</c>; null when not configured).</summary>
    public int? DevPgPort { get; init; }

    /// <summary>Whether codegen writes GraphQL's outputs (<c>codegen.graphql</c> is there).</summary>
    public bool GraphQL { get; init; }

    /// <summary>The globs of <c>codegen.graphql.documents</c>, made absolute.</summary>
    public IReadOnlyList<string> GraphQLDocuments { get; init; } = [];

    /// <summary>What is wrong with the file without stopping the command (a removed key): for <c>meta.warnings</c>.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public const string FileName = "aronia.json";

    public string Directory => System.IO.Path.GetDirectoryName(Path)!;

    /// <summary>The manifest of the configured model project, if there is one.</summary>
    public string? ManifestPath => ModelDirectory is null ? null : System.IO.Path.Combine(ModelDirectory, "aronia.schema.json");

    /// <summary>Finds <c>aronia.json</c> in the directory or its parents, like git finds its repository.</summary>
    public static ProjectConfig? Find(CliContext context)
    {
        for (var dir = new DirectoryInfo(context.WorkingDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = System.IO.Path.Combine(dir.FullName, FileName);
            if (File.Exists(candidate))
            {
                return Load(candidate, context);
            }
        }
        return null;
    }

    public static ProjectConfig Load(string path, CliContext context)
    {
        ProjectConfigFile file;
        try
        {
            using var stream = File.OpenRead(path);
            file = JsonSerializer.Deserialize(stream, CliJsonContext.Default.ProjectConfigFile)
                ?? throw new JsonException("The file is empty.");
        }
        catch (JsonException e)
        {
            throw Bad(path, context, $"isn't valid: {e.Message}");
        }

        var directory = System.IO.Path.GetDirectoryName(path)!;
        var environments = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var (name, entry) in file.Environments ?? [])
        {
            if (entry.Url is null || !Uri.TryCreate(entry.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            {
                throw Bad(path, context, $"has environment '{name}' without an absolute http(s) \"url\"");
            }
            environments[name] = url;
        }
        if (file.Dev?.Storage is not (null or "postgres" or "sqlite"))
        {
            throw Bad(path, context, $"has \"dev.storage\": \"{file.Dev.Storage}\", which is neither \"postgres\" nor \"sqlite\"");
        }
        if (file.Dev?.PgPort is { } pgPort && pgPort is < 1 or > 65535)
        {
            throw Bad(path, context, $"has \"dev.pgPort\": {pgPort}, which isn't a port (use one from 1 to 65535)");
        }
        return new ProjectConfig(
            path,
            environments,
            file.Model is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.Model)),
            file.Codegen?.Output is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.Codegen.Output)))
        {
            SeedPlan = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.Seed ?? "seed/plan.yaml")),
            DevHost = file.Dev?.Host is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.Dev.Host)),
            DevWeb = file.Dev?.Web is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, file.Dev.Web)),
            DevWebPort = file.Dev?.WebPort ?? 5181,
            Sqlite = file.Dev?.Storage == "sqlite",
            DevPgPort = file.Dev?.PgPort,
            GraphQL = file.Codegen?.GraphQL is not null,
            GraphQLDocuments = [.. (file.Codegen?.GraphQL?.Documents ?? []).Select(g => System.IO.Path.IsPathRooted(g) ? g : System.IO.Path.Combine(directory, g))],
            Warnings = file.Preview is null ? [] :
            [
                $"{context.Display(path)} has \"preview\", which was removed and is ignored: the host gives preview links now, from each site's preview address " +
                "(Aronia:Sites:{site}:PreviewUrl, else its Origin, in the host's configuration). Remove \"preview\" from aronia.json.",
            ],
        };
    }

    private static CliProblemException Bad(string path, CliContext context, string message) =>
        new(new CliProblem("usage", "badConfig", $"{context.Display(path)} {message}.",
            Hint: "aronia.json holds \"environments\" (name → { \"url\" }), \"model\" (the model project's directory) and \"codegen\" ({ \"output\" }). See docs/spec/11-dx-testing.md#aroniajson."));
}
