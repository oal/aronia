using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Cli.Host;
using Aronia.Cli.Json;
using Aronia.Cli.Output;

namespace Aronia.Cli.Mcp;

/// <summary>
/// <c>aronia mcp</c>: the MCP server for coding agents over stdio (docs/spec/08-agents.md#stdio-mcp-for-coding-agents).
/// JSON-RPC 2.0, one message per line, the small subset MCP needs (<c>initialize</c>, <c>ping</c>, <c>tools/list</c>,
/// <c>tools/call</c>, and <c>elicitation/create</c> sent to hosts that support it), written by hand with
/// source-generated JSON so the CLI stays trim-safe. The tools are the curated task-shaped ones (<see cref="McpTools"/>)
/// plus modules' <c>[McpTool]</c> operations; each calls the Authoring API over HTTP with the agent's token.
/// </summary>
internal sealed class McpServer(Connection connection, TextReader input, TextWriter output, CliContext context, Func<System.CommandLine.Command> root)
{
    public static readonly string[] ProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly List<string> _connectionWarnings = [.. connection.Output.Warnings.Select(CliOutput.WarningText).Distinct(StringComparer.Ordinal)];
    private readonly object _pendingGate = new();
    private bool _inputEnded;

    /// <summary>Whether standard input has ended, so no question can be asked any more.</summary>
    internal bool InputEnded
    {
        get
        {
            lock (_pendingGate)
            {
                return _inputEnded;
            }
        }
    }
    private readonly List<Task> _running = [];
    private long _nextId;
    private McpTools? _tools;

    /// <summary>Whether the host can ask its user (form elicitation): publishing then asks through it.</summary>
    public bool CanElicit { get; private set; }

    /// <summary>Whether the host can open a URL for its user (URL elicitation): an approval page is opened through it.</summary>
    public bool CanElicitUrl { get; private set; }

    public Connection Connection => connection;

    public CliContext Context => context;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            if (line is null)
            {
                break;
            }
            if (line.Trim().Length == 0)
            {
                continue;
            }
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(line);
            }
            catch (JsonException e)
            {
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = Error(-32700, $"Parse error: {e.Message}") }, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (parsed is not JsonObject message)
            {
                // Batches (removed from MCP in 2025-06-18) and bare values aren't requests.
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = Error(-32600, "Invalid Request: a message is one JSON object.") }, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (Malformed(message, out var id) is { } malformed)
            {
                if (id is not null && !message.ContainsKey("method") && (message.ContainsKey("result") || message.ContainsKey("error")))
                {
                    // An answer to the server's question: whoever waits for it hears that it can't be read, and the host gets no answer to its answer.
                    if (_pending.TryRemove(id.ToJsonString(), out var asked))
                    {
                        asked.TrySetException(new InvalidOperationException($"The host's answer can't be read: {malformed}"));
                    }
                    continue;
                }
                await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = Error(-32700, $"Parse error: {malformed}") }, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (message.ContainsKey("method"))
            {
                if (message["method"] is not JsonValue methodValue || methodValue.GetValueKind() != JsonValueKind.String)
                {
                    await SendInvalidAsync(id, "Invalid Request: 'method' must be a string.", cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (message.ContainsKey("params") && message["params"] is not JsonObject)
                {
                    if (id is not null)
                    {
                        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = Error(-32602, "Invalid params: 'params' must be an object.") }, cancellationToken).ConfigureAwait(false);
                    }
                    continue;
                }
                var method = methodValue.GetValue<string>();
                var parameters = message["params"] as JsonObject ?? [];
                if (method == Cancelled)
                {
                    // The client gave up on a request: stop its work, and send no response for it (MCP cancellation).
                    if (parameters["requestId"] is JsonValue requestId && _inflight.TryGetValue(requestId.ToJsonString(), out var cancel))
                    {
                        try
                        {
                            await cancel.CancelAsync().ConfigureAwait(false);
                        }
                        catch (ObjectDisposedException)
                        {
                            // The request ended just now.
                        }
                    }
                    continue;
                }
                var requestCancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (id is not null && !_inflight.TryAdd(id.ToJsonString(), requestCancel))
                {
                    requestCancel.Dispose();
                    await SendInvalidAsync(id, "Invalid Request: a request with this id is still running.", cancellationToken).ConfigureAwait(false);
                    continue;
                }
                var task = RunRequestAsync(method, parameters, id, requestCancel, cancellationToken);
                lock (_running)
                {
                    _running.RemoveAll(t => t.IsCompleted);
                    _running.Add(task);
                }
            }
            else if (id is not null && (message.ContainsKey("result") || message.ContainsKey("error")))
            {
                // A response to a request the server sent (elicitation); one for an unknown id is ignored.
                if (_pending.TryRemove(id.ToJsonString(), out var waiting))
                {
                    if (message["error"] is { } error)
                    {
                        waiting.TrySetException(new InvalidOperationException((error as JsonObject)?["message"] is JsonValue m && m.GetValueKind() == JsonValueKind.String ? m.GetValue<string>() : "The host returned an error."));
                    }
                    else
                    {
                        waiting.TrySetResult(message["result"]?.DeepClone());
                    }
                }
            }
            else if (!message.ContainsKey("result") && !message.ContainsKey("error"))
            {
                await SendInvalidAsync(id, "Invalid Request: a message without 'method' must be a response ('result' or 'error').", cancellationToken).ConfigureAwait(false);
            }
        }
        // Standard input closed: nobody will answer an elicitation any more, so those wait no longer, and none is asked later.
        TaskCompletionSource<JsonNode?>[] unanswered;
        lock (_pendingGate)
        {
            _inputEnded = true;
            unanswered = [.. _pending.Values];
            _pending.Clear();
        }
        foreach (var waiting in unanswered)
        {
            waiting.TrySetCanceled(CancellationToken.None);
        }
        Task[] running;
        lock (_running)
        {
            running = [.. _running];
        }
        await Task.WhenAll(running).ConfigureAwait(false);
        return ExitCodes.Ok;
    }

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inflight = new();

    private const string Cancelled = "notifications/cancelled";

    /// <summary>
    /// The message's id, and what can't be read in it: <see cref="JsonNode"/> takes a repeated property and half a surrogate pair, and throws when they are
    /// read. A tool call's arguments are left to <see cref="McpTools"/>, whose answer the agent sees, and a cancellation needs its request's id only.
    /// </summary>
    private static string? Malformed(JsonObject message, out JsonNode? id)
    {
        id = null;
        try
        {
            RequestJson.Check(message["id"], "id");
            id = message["id"] is JsonValue given && given.GetValueKind() is JsonValueKind.String or JsonValueKind.Number ? given.DeepClone() : null;
            RequestJson.Check(message["method"], "method");
            if (message["method"] is JsonValue method && method.GetValueKind() == JsonValueKind.String && method.GetValue<string>() == Cancelled && message["params"] is JsonObject cancelled)
            {
                RequestJson.Check(cancelled["requestId"], "params", "requestId");
                return null;
            }
            foreach (var (name, value) in message)
            {
                if (name != "params" || value is not JsonObject parameters)
                {
                    RequestJson.Check(value, name);
                    continue;
                }
                foreach (var (parameter, argument) in parameters)
                {
                    if (parameter != "arguments")
                    {
                        RequestJson.Check(argument, "params", parameter);
                    }
                }
            }
            return null;
        }
        catch (JsonException e)
        {
            return e.Message;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return "The message has a property given twice, or a property name with half of a surrogate pair.";
        }
    }

    private Task SendInvalidAsync(JsonNode? id, string message, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = Error(-32600, message) }, cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A request never takes the server down.")]
    private async Task RunRequestAsync(string method, JsonObject parameters, JsonNode? id, CancellationTokenSource requestCancel, CancellationToken serverToken)
    {
        try
        {
            await HandleAsync(method, parameters, id, requestCancel.Token, serverToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled, or the output closed: there is nobody to answer.
        }
        finally
        {
            if (id is not null)
            {
                _inflight.TryRemove(id.ToJsonString(), out _);
            }
            requestCancel.Dispose();
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "A failed request answers with a JSON-RPC error; the server keeps running.")]
    private async Task HandleAsync(string method, JsonObject parameters, JsonNode? id, CancellationToken cancellationToken, CancellationToken serverToken)
    {
        await Task.Yield();
        JsonNode? result = null;
        JsonObject? error = null;
        try
        {
            switch (method)
            {
                case "initialize":
                    result = await InitializeAsync(parameters, cancellationToken).ConfigureAwait(false);
                    break;
                case "ping":
                    result = new JsonObject();
                    break;
                case "tools/list":
                    var tools = await ToolsAsync(cancellationToken).ConfigureAwait(false);
                    result = new JsonObject { ["tools"] = new JsonArray([.. tools.Definitions()]) };
                    break;
                case "tools/call":
                    if (parameters["name"] is not JsonValue toolName || toolName.GetValueKind() != JsonValueKind.String)
                    {
                        error = Error(-32602, "Invalid params: 'name' must be a string.");
                        break;
                    }
                    var all = await ToolsAsync(cancellationToken).ConfigureAwait(false);
                    result = await all.CallAsync(toolName.GetValue<string>(), parameters["arguments"], cancellationToken).ConfigureAwait(false);
                    break;
                case "notifications/initialized":
                    return;
                default:
                    if (id is null)
                    {
                        return;
                    }
                    error = Error(-32601, $"Method not found: {method}");
                    break;
            }
        }
        catch (McpToolNotFoundException e)
        {
            error = Error(-32602, e.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled by the client (no response, per MCP) or the server is stopping.
            return;
        }
        catch (Exception e)
        {
            error = Error(-32603, e.Message);
        }
        if (id is null)
        {
            return;
        }
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is not null)
        {
            response["error"] = error;
        }
        else
        {
            response["result"] = result;
        }
        await SendAsync(response, serverToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> InitializeAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var requested = (string?)parameters["protocolVersion"];
        // A bare elicitation capability means forms (as before MCP had modes); one that names its modes has those only.
        var elicitation = parameters["capabilities"]?["elicitation"] as JsonObject;
        CanElicitUrl = elicitation?["url"] is JsonObject;
        CanElicit = elicitation is not null && (elicitation["form"] is JsonObject || !elicitation.ContainsKey("url"));
        string instructions;
        try
        {
            await connection.SignInAsync(cancellationToken).ConfigureAwait(false);
            var meta = await connection.MetaAsync(cancellationToken).ConfigureAwait(false);
            instructions = McpTools.Instructions(meta, connection.Name);
            var warnings = new List<string>();
            if (Connection.VersionWarning(meta.Version) is { } versionWarning)
            {
                warnings.Add(versionWarning);
            }
            warnings.AddRange(_connectionWarnings);
            if (warnings.Count > 0)
            {
                instructions += "\n\n" + string.Join("\n", warnings.Distinct(StringComparer.Ordinal).Select(warning => "warning: " + warning));
            }
        }
        catch (CliProblemException e)
        {
            instructions = McpTools.Instructions(null, connection.Name) + $"\n\nNot connected yet: {e.Problem.Message} {e.Problem.Hint}";
        }
        return new JsonObject
        {
            ["protocolVersion"] = requested is not null && ProtocolVersions.Contains(requested) ? requested : ProtocolVersions[0],
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "aronia", ["title"] = "Aronia", ["version"] = CliOutput.Version },
            ["instructions"] = instructions,
        };
    }

    private async Task<McpTools> ToolsAsync(CancellationToken cancellationToken)
    {
        if (_tools is not null)
        {
            return _tools;
        }
        await connection.SignInAsync(cancellationToken).ConfigureAwait(false);
        var catalog = await connection.CatalogAsync(cancellationToken).ConfigureAwait(false);
        return _tools = new McpTools(this, catalog, root);
    }

    /// <summary>Asks the host's user through form elicitation; null when the host can't.</summary>
    public Task<JsonObject?> ElicitAsync(string message, JsonObject schema, CancellationToken cancellationToken) =>
        CanElicit ? RequestElicitationAsync(new JsonObject { ["message"] = message, ["requestedSchema"] = schema }, cancellationToken) : Task.FromResult<JsonObject?>(null);

    /// <summary>Has the host open a URL for its user (URL elicitation, out of band); null when the host can't.</summary>
    public Task<JsonObject?> ElicitUrlAsync(string message, string url, CancellationToken cancellationToken) =>
        CanElicitUrl
            ? RequestElicitationAsync(new JsonObject { ["mode"] = "url", ["message"] = message, ["url"] = url, ["elicitationId"] = Guid.NewGuid().ToString("N") }, cancellationToken)
            : Task.FromResult<JsonObject?>(null);

    private async Task<JsonObject?> RequestElicitationAsync(JsonObject parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var key = JsonValue.Create($"aronia-{id}").ToJsonString();
        var waiting = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingGate)
        {
            if (_inputEnded)
            {
                return null;
            }
            _pending[key] = waiting;
        }
        await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = $"aronia-{id}",
            ["method"] = "elicitation/create",
            ["params"] = parameters,
        }, cancellationToken).ConfigureAwait(false);
        using var registration = cancellationToken.Register(() => waiting.TrySetCanceled(cancellationToken));
        try
        {
            return await waiting.Task.ConfigureAwait(false) as JsonObject;
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var text = message.ToJsonString();
        await _write.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await output.WriteLineAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private static JsonObject Error(int code, string message) => new() { ["code"] = code, ["message"] = message };
}

internal sealed class McpToolNotFoundException(string message) : Exception(message);
