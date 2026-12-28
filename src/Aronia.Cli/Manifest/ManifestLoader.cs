using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;

namespace Aronia.Cli.Manifest;

/// <summary>Where a manifest came from: a file, or a host's Query API.</summary>
/// <param name="Kind"><c>file</c> or <c>url</c>.</param>
internal sealed record ManifestOrigin(string Kind, string Location);

internal sealed record LoadedManifest(SchemaManifest Manifest, string Text, ManifestOrigin Origin);

/// <summary>Reads the schema manifest from a file or from <c>GET /api/query/v1/schema</c> on a host.</summary>
internal static class ManifestLoader
{
    public const string SchemaPath = "api/query/v1/schema";
    public const string MetaPath = "api/authoring/v1/meta";

    private static readonly TimeSpan MetaWaitAfterSchema = TimeSpan.FromSeconds(2);

    public const int SupportedFormatVersion = 1;

    public static LoadedManifest FromFile(string path, CliContext context)
    {
        if (!File.Exists(path))
        {
            throw new CliProblemException(new CliProblem("not_found", "manifestNotFound",
                $"There is no schema manifest at {context.Display(path)}.",
                Hint: "Build the content-model project to write aronia.schema.json, pass --manifest <file>, or read it from a running host with --from <environment|url>.",
                Fix: CliProblem.Command("dotnet build")));
        }
        var text = File.ReadAllText(path);
        return new LoadedManifest(Parse(text, context.Display(path)), text, new ManifestOrigin("file", context.Display(path)));
    }

    /// <summary>Fetches the manifest from a host. <paramref name="baseUrl"/> is the host's base URL.</summary>
    public static async Task<LoadedManifest> FromHostAsync(Uri baseUrl, CliContext context, CancellationToken cancellationToken)
    {
        var url = SchemaUrl(baseUrl);
        using var client = new HttpClient(context.CreateHttpHandler(), disposeHandler: true) { Timeout = context.HttpTimeout };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("aronia-cli", Output.CliOutput.Version));

        using var metaCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var versionTask = HostVersionAsync(client, MetaUrl(baseUrl), metaCancel.Token);
        try
        {
            HttpResponseMessage response;
            try
            {
                response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                throw Unreachable(url, "unreachable", $"Can't reach the Aronia host at {baseUrl}: {e.Message}");
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw Unreachable(url, "timeout", $"The Aronia host at {baseUrl} didn't answer within {context.HttpTimeout.TotalSeconds:0} s.");
            }

            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new CliProblemException(FromServerProblem((int)response.StatusCode, text, url));
                }
                var loaded = new LoadedManifest(Parse(text, url.ToString()), text, new ManifestOrigin("url", url.ToString()));
                try
                {
                    var version = await versionTask.WaitAsync(MetaWaitAfterSchema, cancellationToken).ConfigureAwait(false);
                    if (Connection.VersionWarning(version ?? "") is { } warning)
                    {
                        context.Say("warning: " + warning);
                    }
                }
                catch (TimeoutException)
                {
                    // The host didn't answer about its version in time: codegen still has the schema.
                }
                return loaded;
            }
        }
        finally
        {
            await metaCancel.CancelAsync().ConfigureAwait(false);
        }
    }

    public static Uri SchemaUrl(Uri baseUrl) => Url(baseUrl, SchemaPath);

    public static Uri MetaUrl(Uri baseUrl) => Url(baseUrl, MetaPath);

    private static Uri Url(Uri baseUrl, string path)
    {
        var withSlash = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        return new Uri(withSlash, path);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A host that doesn't answer its version is silent; codegen still has the schema.")]
    private static async Task<string?> HostVersionAsync(HttpClient client, Uri metaUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.GetAsync(metaUrl, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return JsonNode.Parse(text) is JsonObject meta && meta["version"] is JsonValue value && value.TryGetValue<string>(out var version) ? version : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static SchemaManifest Parse(string text, string location)
    {
        SchemaManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(text, CliJsonContext.Default.SchemaManifest);
        }
        catch (JsonException e)
        {
            throw new CliProblemException(new CliProblem("usage", "badManifest", $"{location} isn't a valid schema manifest: {e.Message}",
                Hint: "Rebuild the content-model project to rewrite aronia.schema.json."));
        }
        if (manifest is null || manifest.Hash is null)
        {
            throw new CliProblemException(new CliProblem("usage", "badManifest", $"{location} isn't a schema manifest (it has no \"hash\").",
                Hint: "Point --manifest at the aronia.schema.json next to the content-model project."));
        }
        if (manifest.FormatVersion != SupportedFormatVersion)
        {
            throw new CliProblemException(new CliProblem("usage", "unsupportedManifest",
                $"{location} has manifest format version {manifest.FormatVersion}; this CLI reads version {SupportedFormatVersion}.",
                Hint: "Install the aronia CLI version that matches your Aronia packages.",
                Fix: CliProblem.Command(Invocation.UpdateCommand())));
        }
        return manifest;
    }

    private static CliProblemException Unreachable(Uri url, string reason, string message) =>
        new(new CliProblem("unavailable", reason, message,
            Hint: "Check that the host is running and that the URL (or the environment in aronia.json) points at it.",
            Details: new JsonObject { ["url"] = url.ToString() }));

    /// <summary>Turns a problem-details response into a CLI problem, keeping the server's code, reason, hint and fix.</summary>
    private static CliProblem FromServerProblem(int status, string body, Uri url)
    {
        JsonObject? problem = null;
        try
        {
            problem = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            // Not JSON: fall back to the status.
        }
        var code = Str(problem, "code") ?? status switch
        {
            401 => "unauthenticated",
            403 => "refused",
            404 => "not_found",
            503 => "unavailable",
            _ => "internal",
        };
        var message = Str(problem, "detail") ?? Str(problem, "title") ?? $"GET {url} failed with HTTP {status}.";
        var hint = Str(problem, "hint") ?? (status == 404 ? "Is this an Aronia host? The CLI reads the manifest from /api/query/v1/schema." : null);
        return new CliProblem(code, Str(problem, "reason") ?? $"http{status}", message, hint,
            problem?["fix"] as JsonObject is { } fix ? (JsonObject)fix.DeepClone() : null,
            new JsonObject { ["url"] = url.ToString(), ["status"] = status });
    }

    private static string? Str(JsonObject? obj, string name) =>
        obj?[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
