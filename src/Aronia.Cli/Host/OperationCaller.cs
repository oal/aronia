using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Aronia.Cli.Host;

/// <summary>How to call an operation: a dry run, a confirm token from one, an idempotency key, and whether to wait for a run.</summary>
internal sealed record CallOptions
{
    public bool DryRun { get; init; }

    public string? ConfirmToken { get; init; }

    public string? IdempotencyKey { get; init; }

    /// <summary>Follow a run (202) to its end. Without it, the run itself is the result.</summary>
    public bool Wait { get; init; } = true;

    /// <summary>Called with each state of a run being followed.</summary>
    public Action<JsonObject>? Progress { get; init; }

    /// <summary>
    /// Takes an operation's file response (for an operation the catalog marks <c>file: true</c>, not a dry run) and
    /// returns the result node for the envelope. Null: the caller can't take a file, and the call is refused before
    /// it is sent.
    /// </summary>
    public Func<HttpResponseMessage, CancellationToken, Task<JsonNode?>>? File { get; init; }
}

/// <summary>An operation's result: exactly the API's, with the confirm token a dry run returned.</summary>
internal sealed record CallResult(JsonNode? Data, bool DryRun, string? ConfirmToken, int Status);

/// <summary>
/// Calls catalog operations over HTTP, as <c>GET /operations</c> describes them: route values into the path, the rest
/// into the query string (reads) or the JSON body (writes), <c>Aronia-Dry-Run</c>, <c>Aronia-Confirm-Token</c> and
/// <c>Idempotency-Key</c> headers, and a run (202) followed to its end. No operation is known in advance.
/// </summary>
internal static class OperationCaller
{
    private static readonly HashSet<string> Finished = new(StringComparer.Ordinal) { "succeeded", "failed", "cancelled" };

    public static async Task<CallResult> CallAsync(Connection connection, CatalogOperation operation, JsonObject input, CallOptions options, CancellationToken cancellationToken)
    {
        if (operation.Http is not { } http)
        {
            throw new CliProblemException(new CliProblem("usage", "notSupported", $"'{operation.Name}' has no HTTP endpoint, so the CLI can't call it."));
        }
        CatalogPaths.Require(http.Path, $"'{operation.Name}'");
        var remaining = (JsonObject)input.DeepClone();
        var path = new StringBuilder();
        foreach (var segment in http.Path.Split('/'))
        {
            if (path.Length > 0)
            {
                path.Append('/');
            }
            if (segment.StartsWith('{') && segment.EndsWith('}'))
            {
                var name = segment[1..^1];
                if (!remaining.TryGetPropertyValue(name, out var value) || value is null)
                {
                    throw new CliProblemException(new CliProblem("usage", "badInput", $"'{operation.Name}' needs '{name}'.",
                        Hint: $"Pass it in the input: {{ \"{name}\": … }}.", Details: new JsonObject { ["missing"] = name }));
                }
                remaining.Remove(name);
                path.Append(Uri.EscapeDataString(value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value.ToJsonString()));
            }
            else
            {
                path.Append(segment);
            }
        }
        var method = new HttpMethod(http.Method);
        JsonNode? body = null;
        if (method == HttpMethod.Get || method == HttpMethod.Delete)
        {
            var query = Query(remaining);
            if (query.Length > 0)
            {
                path.Append('?').Append(query);
            }
        }
        else
        {
            body = remaining;
        }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (options.DryRun)
        {
            headers["Aronia-Dry-Run"] = "true";
        }
        if (options.ConfirmToken is { } token)
        {
            headers["Aronia-Confirm-Token"] = token;
        }
        if (options.IdempotencyKey is { } key)
        {
            headers["Idempotency-Key"] = key;
        }
        if (operation.Stream && !options.DryRun)
        {
            throw new CliProblemException(new CliProblem("usage", "notSupported",
                $"'{operation.Name}' answers with a live event stream (server-sent events), which the CLI doesn't read."));
        }
        if (operation.File && !options.DryRun)
        {
            if (options.File is null)
            {
                throw new CliProblemException(new CliProblem("usage", "notSupported", $"'{operation.Name}' answers with a file, which this caller can't take."));
            }
            using var fileResponse = await connection.Client.OpenFileAsync(method, path.ToString(), body, headers, cancellationToken).ConfigureAwait(false);
            var fileData = await options.File(fileResponse, cancellationToken).ConfigureAwait(false);
            var fileHeaders = fileResponse.Headers;
            return new CallResult(
                fileData,
                options.DryRun || (fileHeaders.TryGetValues("Aronia-Dry-Run", out var dry) && dry.FirstOrDefault() == "true"),
                fileHeaders.TryGetValues("Aronia-Confirm-Token", out var confirm) ? confirm.FirstOrDefault() : null,
                (int)fileResponse.StatusCode);
        }
        var response = await connection.Client.SendAsync(method, path.ToString(), body, headers, cancellationToken).ConfigureAwait(false);
        if (response.Status == 202 && options.Wait && response.Header("Location") is { } location)
        {
            var run = await FollowAsync(connection, location, options, cancellationToken).ConfigureAwait(false);
            return new CallResult(run, options.DryRun, null, 200);
        }
        return new CallResult(response.Json, options.DryRun || response.Header("Aronia-Dry-Run") == "true", response.Header("Aronia-Confirm-Token"), response.Status);
    }

    /// <summary>Polls a run until it finishes: its result when it succeeds, its problem when it fails or is cancelled.</summary>
    private static async Task<JsonNode?> FollowAsync(Connection connection, string location, CallOptions options, CancellationToken cancellationToken)
    {
        var path = Uri.TryCreate(location, UriKind.Absolute, out var absolute) ? absolute.PathAndQuery : location;
        var delay = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            var run = (await connection.Client.SendAsync(HttpMethod.Get, path, null, null, cancellationToken).ConfigureAwait(false)).Json as JsonObject
                ?? throw new CliProblemException(new CliProblem("internal", "badResponse", "The run's status is empty."));
            options.Progress?.Invoke(run);
            var state = (string?)run["state"] ?? "";
            if (Finished.Contains(state))
            {
                if (state == "succeeded")
                {
                    return run["result"]?.DeepClone();
                }
                var problem = run["problem"] as JsonObject;
                throw new CliProblemException(problem is not null
                    ? HostClient.FromServerProblem((int?)problem["status"] ?? 500, problem.ToJsonString(), HttpMethod.Get, new Uri(connection.BaseUrl, path.TrimStart('/')))
                    : new CliProblem("cancelled", "runCancelled", $"The run {(string?)run["id"]} was cancelled.", Hint: "Apply it again to resume it."));
            }
            await connection.Context.Delay(delay, cancellationToken).ConfigureAwait(false);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 2000));
        }
    }

    /// <summary>The input as a query string: scalars as themselves, arrays repeated, objects as JSON.</summary>
    private static string Query(JsonObject input)
    {
        var parts = new List<string>();
        foreach (var (name, value) in input)
        {
            if (value is null)
            {
                continue;
            }
            var values = value is JsonArray array ? array.Select(Scalar) : [Scalar(value)];
            parts.AddRange(values.Select(v => $"{Uri.EscapeDataString(name)}={Uri.EscapeDataString(v)}"));
        }
        return string.Join('&', parts);
    }

    private static string Scalar(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
        JsonValue v when v.TryGetValue<long>(out var l) => l.ToString(CultureInfo.InvariantCulture),
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString(CultureInfo.InvariantCulture),
        null => "",
        _ => node.ToJsonString(),
    };
}
