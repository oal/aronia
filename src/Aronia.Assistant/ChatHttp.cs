using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using Aronia.AspNetCore;
using Aronia.Json;
using Aronia.Webhooks;

namespace Aronia.Assistant;

[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(string))]
internal sealed partial class AssistantJsonContext : JsonSerializerContext;

/// <summary>One server-sent event: its name (<c>message</c> when it has none) and its data lines joined.</summary>
public readonly record struct ServerSentEvent(string Event, string Data);

/// <summary>Reads server-sent events (the WHATWG format): <c>event:</c> and <c>data:</c> lines, a blank line ending each.</summary>
public static class ServerSentEvents
{
    public static async IAsyncEnumerable<ServerSentEvent> ReadAsync(Stream stream, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? name = null;
        var data = new StringBuilder();
        var any = false;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (any)
                {
                    yield return new ServerSentEvent(name ?? "message", data.ToString());
                }
                name = null;
                data.Clear();
                any = false;
                continue;
            }
            if (line[0] == ':')
            {
                continue;
            }
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }
            switch (field)
            {
                case "event":
                    name = value;
                    break;
                case "data":
                    if (any)
                    {
                        data.Append('\n');
                    }
                    data.Append(value);
                    any = true;
                    break;
            }
        }
        if (any)
        {
            yield return new ServerSentEvent(name ?? "message", data.ToString());
        }
    }
}

/// <summary>What kind of failure a provider's was: what the person is told (the details go to the log only).</summary>
public enum ModelProviderFailure
{
    /// <summary>The key or the account: 401, 403, an authentication or permission error.</summary>
    Auth,

    /// <summary>Too many requests or tokens for the key: 429, a rate limit error.</summary>
    RateLimit,

    /// <summary>The provider is busy or down, or stopped sending: 5xx, 529, an overloaded error, an idle stream.</summary>
    Overloaded,

    /// <summary>Anything else (a request it refused, a stream cut short).</summary>
    Other,
}

/// <summary>
/// A model provider's failure: its status and the start of its message, never the request (the key is in a header). The
/// message is for the host's log; the browser gets a generic one by <see cref="Kind"/>.
/// </summary>
public sealed class ModelProviderException(string message, HttpStatusCode? status = null, ModelProviderFailure? kind = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;

    public ModelProviderFailure Kind { get; } = kind ?? Classify(status, message);

    /// <summary>The kind a status says, else what the provider's error type in the message says.</summary>
    public static ModelProviderFailure Classify(HttpStatusCode? status, string? message) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ModelProviderFailure.Auth,
        HttpStatusCode.TooManyRequests => ModelProviderFailure.RateLimit,
        { } code when (int)code >= 500 => ModelProviderFailure.Overloaded,
        { } => ModelProviderFailure.Other,
        null when message is null => ModelProviderFailure.Other,
        null when message.Contains("authentication", StringComparison.OrdinalIgnoreCase) || message.Contains("permission", StringComparison.OrdinalIgnoreCase) => ModelProviderFailure.Auth,
        null when message.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) => ModelProviderFailure.RateLimit,
        null when message.Contains("overloaded", StringComparison.OrdinalIgnoreCase) => ModelProviderFailure.Overloaded,
        _ => ModelProviderFailure.Other,
    };
}

/// <summary>
/// The plumbing the built-in protocol clients share: the request's bytes, written by hand in a fixed property order so the
/// same conversation always renders to the same bytes (docs/spec/08-agents.md#prompt-caching); the POST through
/// <see cref="SafeHttp"/>; the event stream back.
/// </summary>
public abstract class HttpChatClient : IChatClient
{
    private readonly HttpClient _http;
    private readonly ChatClientMetadata _metadata;

    protected HttpChatClient(HttpClient http, Uri endpoint, string model, string? apiKey, string provider)
    {
        _http = http;
        Endpoint = endpoint;
        Model = model;
        ApiKey = apiKey;
        Provider = provider;
        _metadata = new ChatClientMetadata(provider, endpoint, model);
    }

    protected Uri Endpoint { get; }

    protected string Model { get; }

    protected string? ApiKey { get; }

    protected string Provider { get; }

    /// <summary>Creates the client for a configured model: <see cref="AnthropicChatClient"/> or <see cref="OpenAIChatClient"/>.</summary>
    public static IChatClient Create(AssistantModelOptions model, AssistantOptions options, bool development)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);
        var anthropic = model.Protocol == AssistantProtocols.Anthropic;
        var endpoint = new Uri((model.Endpoint is { Length: > 0 } configured ? configured : anthropic ? "https://api.anthropic.com/v1" : "https://api.openai.com/v1").TrimEnd('/') + "/");
        var http = new HttpClient(SafeHttp.CreateHandler(model.AllowPrivateNetwork || development, TimeSpan.FromSeconds(10))) { Timeout = options.RequestTimeout };
        return anthropic
            ? new AnthropicChatClient(http, endpoint, model.Model!, model.ApiKey, model.MaxOutputTokens, model.Effort, options.CacheTtl) { IdleTimeout = options.StreamIdleTimeout }
            : new OpenAIChatClient(http, endpoint, model.Model!, model.ApiKey, model.MaxOutputTokens, model.Effort) { IdleTimeout = options.StreamIdleTimeout };
    }

    /// <summary>The request body for a conversation: the bytes tests pin.</summary>
    public byte[] Render(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, [.. messages], options);
        }
        return buffer.WrittenSpan.ToArray();
    }

    protected abstract void Write(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages, ChatOptions? options);

    protected abstract string Path { get; }

    protected abstract void Authorize(HttpRequestMessage request);

    /// <summary>Turns the provider's events into updates.</summary>
    protected abstract IAsyncEnumerable<ChatResponseUpdate> ReadAsync(IAsyncEnumerable<ServerSentEvent> events, CancellationToken cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Endpoint, Path)) { Content = new ByteArrayContent(Render(messages, options)) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        Authorize(request);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var text = await ErrorTextAsync(response, cancellationToken).ConfigureAwait(false);
            throw new ModelProviderException($"The model provider ({Provider}) answered {(int)response.StatusCode}: {text}", response.StatusCode);
        }
        // The provider took the request: from here the call may be charged, whether or not its usage arrives.
        yield return new ChatResponseUpdate(ChatRole.Assistant, []);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var update in ReadAsync(Watched(ServerSentEvents.ReadAsync(stream, idle.Token), idle, cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <summary>The most of an error's body that is read (bytes), and kept for the log (characters).</summary>
    private const int MaxErrorBytes = 4096, MaxErrorText = 300;

    /// <summary>The longest an error's body may take: its status is known, and is what matters.</summary>
    private static readonly TimeSpan ErrorTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The start of an error's body, or what came of it in time: <c>HttpClient.Timeout</c> covers only the headers.</summary>
    private async Task<string> ErrorTextAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(IdleTimeout < ErrorTimeout ? IdleTimeout : ErrorTimeout);
        var buffer = new byte[MaxErrorBytes];
        var length = 0;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            int read;
            while (length < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(length), limit.Token).ConfigureAwait(false)) > 0)
            {
                length += read;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Cut short: what arrived is enough beside the status.
        }
        return Said(Encoding.UTF8.GetString(buffer, 0, length));
    }

    /// <summary>What a provider said about a failure, as the host's log may hold it: its start only, and never the key, should it be echoed.</summary>
    protected string Said(string? text) =>
        AgentTools.Cut(ApiKey is { Length: > 0 } key ? (text ?? "").Replace(key, "[key]", StringComparison.Ordinal) : text ?? "", MaxErrorText);

    /// <summary>
    /// How long the stream may send nothing (not even a keep-alive) before the answer counts as failed:
    /// <c>HttpClient.Timeout</c> covers only the wait for the headers.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>The events, with <see cref="IdleTimeout"/> restarted before each: a stall becomes a provider failure.</summary>
    private async IAsyncEnumerable<ServerSentEvent> Watched(IAsyncEnumerable<ServerSentEvent> events, CancellationTokenSource idle, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var reader = events.GetAsyncEnumerator(idle.Token);
        while (true)
        {
            bool more;
            idle.CancelAfter(IdleTimeout);
            try
            {
                more = await reader.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ModelProviderException($"The model provider ({Provider}) sent nothing for {IdleTimeout.TotalSeconds:0} seconds.", kind: ModelProviderFailure.Overloaded);
            }
            catch (IOException) when (idle.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ModelProviderException($"The model provider ({Provider}) sent nothing for {IdleTimeout.TotalSeconds:0} seconds.", kind: ModelProviderFailure.Overloaded);
            }
            catch (IOException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ModelProviderException($"The connection to the model provider ({Provider}) broke off mid-answer: {ex.Message}", kind: ModelProviderFailure.Overloaded);
            }
            finally
            {
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            if (!more)
            {
                yield break;
            }
            yield return reader.Current;
        }
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        List<ChatResponseUpdate> updates = [];
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }
        return updates.ToChatResponse();
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is not null ? null
            : serviceType == typeof(ChatClientMetadata) ? _metadata
            : serviceType.IsInstanceOfType(this) ? this
            : null;
    }

    public void Dispose()
    {
        _http.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>The system text's blocks: every text of the system messages, in order.</summary>
    protected static List<string> SystemTexts(IReadOnlyList<ChatMessage> messages) =>
        [.. messages.Where(m => m.Role == ChatRole.System).SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text)];

    /// <summary>A tool's schema as it was declared (the catalog's, in its order).</summary>
    protected static void WriteSchema(Utf8JsonWriter writer, AITool tool)
    {
        if (tool is AIFunctionDeclaration declaration)
        {
            declaration.JsonSchema.WriteTo(writer);
        }
        else
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WriteEndObject();
        }
    }

    /// <summary>A tool call's arguments as a JSON object, in their order.</summary>
    protected static void WriteArguments(Utf8JsonWriter writer, IDictionary<string, object?>? arguments) =>
        Conversation.Input(arguments).WriteTo(writer);

    protected static string ArgumentsText(IDictionary<string, object?>? arguments) => Conversation.Input(arguments).ToJsonString(Conversation.ModelJson);

    /// <summary>An option the loop passes to the built-in clients (<see cref="ChatOptions.AdditionalProperties"/>).</summary>
    protected static string? Extra(ChatOptions? options, string key) => options?.AdditionalProperties?.TryGetValue(key, out var value) == true ? value?.ToString() : null;

    protected static JsonObject? Parse(string data)
    {
        try
        {
            return JsonNode.Parse(data) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A tool call from the input text the model streamed: arguments when it is a JSON object (or empty), otherwise no
    /// arguments and the parse failure in <see cref="FunctionCallContent.Exception"/>, which the loop answers instead of running it.
    /// </summary>
    protected static FunctionCallContent Call(string id, string name, string input)
    {
        if (input.Trim().Length == 0)
        {
            return new FunctionCallContent(id, name, new Dictionary<string, object?>());
        }
        try
        {
            if (RequestJson.Parse(input) is JsonObject arguments)
            {
                return new FunctionCallContent(id, name, Conversation.Arguments(arguments));
            }
        }
        catch (JsonException)
        {
            // Below.
        }
        return new FunctionCallContent(id, name, new Dictionary<string, object?>())
        {
            Exception = new InvalidDataException($"The input wasn't a JSON object: {(input.Length > 200 ? AgentTools.Cut(input, 200) + "…" : input)}"),
        };
    }

    protected static long Long(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}

/// <summary>The keys the loop sets in <see cref="ChatOptions.AdditionalProperties"/> for the built-in clients.</summary>
public static class AssistantChatOptions
{
    /// <summary>Who the conversation is for (an opaque hash of the person): <c>openai</c>'s <c>prompt_cache_key</c> includes it.</summary>
    public const string Person = "aronia.person";

    /// <summary>
    /// On an update (<see cref="ChatResponseUpdate.AdditionalProperties"/>): characters the model wrote that aren't in the
    /// updates' contents yet (a tool call's input as it streams) or ever (reasoning), for the estimate when a call ends
    /// without the provider's usage.
    /// </summary>
    internal const string OutputCharacters = "aronia.outputCharacters";
}
