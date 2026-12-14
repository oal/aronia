using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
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

/// <summary>A model provider's failure: its status and the start of its message, never the request (the key is in a header).</summary>
public sealed class ModelProviderException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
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
            ? new AnthropicChatClient(http, endpoint, model.Model!, model.ApiKey, model.MaxOutputTokens, model.Effort, options.CacheTtl)
            : new OpenAIChatClient(http, endpoint, model.Model!, model.ApiKey, model.MaxOutputTokens, model.Effort);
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
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new ModelProviderException($"The model provider ({Provider}) answered {(int)response.StatusCode}: {(text.Length > 300 ? text[..300] : text)}", response.StatusCode);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var update in ReadAsync(ServerSentEvents.ReadAsync(stream, cancellationToken), cancellationToken).ConfigureAwait(false))
        {
            yield return update;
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

    protected static string ArgumentsText(IDictionary<string, object?>? arguments) => Conversation.Input(arguments).ToJsonString();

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

    protected static long Long(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
}

/// <summary>The keys the loop sets in <see cref="ChatOptions.AdditionalProperties"/> for the built-in clients.</summary>
public static class AssistantChatOptions
{
    /// <summary>Who the conversation is for (an opaque hash of the person): <c>openai</c>'s <c>prompt_cache_key</c> includes it.</summary>
    public const string Person = "aronia.person";
}
