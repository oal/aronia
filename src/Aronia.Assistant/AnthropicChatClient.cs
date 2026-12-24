using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Aronia.Assistant;

/// <summary>
/// The <c>anthropic</c> protocol: the Messages API (<c>POST {endpoint}/messages</c>, streamed) over plain HTTP. The request
/// is the tools (as declared, in order), the system text with a cache breakpoint on its last block (the prefix every person
/// shares), then the conversation with a breakpoint on the last block, so each step of a turn reads the step before it
/// from the cache (docs/spec/08-agents.md#prompt-caching). Thinking blocks go back as they came, signature included.
/// </summary>
public sealed class AnthropicChatClient(HttpClient http, Uri endpoint, string model, string? apiKey, int maxOutputTokens, string? effort, string cacheTtl)
    : HttpChatClient(http, endpoint, model, apiKey, AssistantProtocols.Anthropic, maxOutputTokens)
{
    /// <summary>The Messages API version the client speaks.</summary>
    public const string ApiVersion = "2023-06-01";

    protected override string Path => "messages";

    protected override void Authorize(HttpRequestMessage request)
    {
        if (ApiKey is { Length: > 0 } key)
        {
            request.Headers.Add("x-api-key", key);
        }
        request.Headers.Add("anthropic-version", ApiVersion);
    }

    protected override void Write(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        writer.WriteStartObject();
        writer.WriteString("model", options?.ModelId ?? Model);
        writer.WriteNumber("max_tokens", options?.MaxOutputTokens ?? MaxOutputTokens);
        writer.WriteBoolean("stream", true);
        if (effort is { Length: > 0 })
        {
            writer.WriteStartObject("output_config");
            writer.WriteString("effort", effort);
            writer.WriteEndObject();
        }
        if (options?.Tools is { Count: > 0 } tools)
        {
            writer.WriteStartArray("tools");
            foreach (var tool in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description);
                writer.WritePropertyName("input_schema");
                WriteSchema(writer, tool);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        var system = SystemTexts(messages);
        if (system.Count > 0)
        {
            writer.WriteStartArray("system");
            for (var i = 0; i < system.Count; i++)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "text");
                writer.WriteString("text", system[i]);
                if (i == system.Count - 1)
                {
                    CacheControl(writer);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        var conversation = messages.Where(m => m.Role != ChatRole.System).ToList();
        writer.WriteStartArray("messages");
        for (var i = 0; i < conversation.Count; i++)
        {
            var message = conversation[i];
            var blocks = message.Contents.Where(Renders).ToList();
            writer.WriteStartObject();
            writer.WriteString("role", message.Role == ChatRole.Assistant ? "assistant" : "user");
            writer.WriteStartArray("content");
            for (var j = 0; j < blocks.Count; j++)
            {
                WriteBlock(writer, blocks[j], last: i == conversation.Count - 1 && j == blocks.Count - 1);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>What goes into a request: never thinking without a signature (the API refuses it), nor any other content.</summary>
    private static bool Renders(AIContent content) => content switch
    {
        TextReasoningContent reasoning => reasoning.AdditionalProperties?.ContainsKey(Conversation.RedactedKey) == true || reasoning.ProtectedData is { Length: > 0 },
        _ => content is TextContent or FunctionCallContent or FunctionResultContent,
    };

    private void CacheControl(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("cache_control");
        writer.WriteString("type", "ephemeral");
        if (cacheTtl == "1h")
        {
            writer.WriteString("ttl", "1h");
        }
        writer.WriteEndObject();
    }

    private void WriteBlock(Utf8JsonWriter writer, AIContent content, bool last)
    {
        writer.WriteStartObject();
        switch (content)
        {
            case TextContent text:
                writer.WriteString("type", "text");
                writer.WriteString("text", text.Text);
                break;
            case TextReasoningContent reasoning when reasoning.AdditionalProperties?.ContainsKey(Conversation.RedactedKey) == true:
                writer.WriteString("type", "redacted_thinking");
                writer.WriteString("data", reasoning.ProtectedData);
                break;
            case TextReasoningContent reasoning:
                writer.WriteString("type", "thinking");
                writer.WriteString("thinking", reasoning.Text);
                writer.WriteString("signature", reasoning.ProtectedData);
                break;
            case FunctionCallContent call:
                writer.WriteString("type", "tool_use");
                writer.WriteString("id", call.CallId);
                writer.WriteString("name", call.Name);
                writer.WritePropertyName("input");
                WriteArguments(writer, call.Arguments);
                break;
            case FunctionResultContent result:
                writer.WriteString("type", "tool_result");
                writer.WriteString("tool_use_id", result.CallId);
                writer.WriteString("content", result.Result?.ToString() ?? "");
                break;
        }
        // Thinking blocks can't carry a breakpoint; a turn never ends on one (the conversation's last block is the person's or a tool's).
        if (last && content is not TextReasoningContent)
        {
            CacheControl(writer);
        }
        writer.WriteEndObject();
    }

    private sealed class Block
    {
        public required string Type { get; init; }

        public string? Id { get; init; }

        public string? Name { get; init; }

        public StringBuilder Text { get; } = new();

        public string? Signature { get; set; }

        public string? Data { get; init; }
    }

    protected override async IAsyncEnumerable<ChatResponseUpdate> ReadAsync(IAsyncEnumerable<ServerSentEvent> events, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var blocks = new Dictionary<long, Block>();
        long input = 0, cacheWrite = 0, cacheRead = 0, output = 0;
        // What message_start reported, sent at once (so a turn stopped or failed later is still charged), and the rest at the end.
        (long Input, long CacheWrite, long CacheRead, long Output) sent = default;
        string? stop = null;
        string? id = null;
        var complete = false;
        await foreach (var sse in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (Parse(sse.Data) is not { } data)
            {
                continue;
            }
            switch ((string?)data["type"] ?? sse.Event)
            {
                case "message_start":
                    id = (string?)data["message"]?["id"];
                    if (data["message"]?["usage"] is JsonObject started)
                    {
                        input = Count(started["input_tokens"]);
                        cacheWrite = Count(started["cache_creation_input_tokens"]);
                        cacheRead = Count(started["cache_read_input_tokens"]);
                        output = Count(started["output_tokens"]);
                        sent = (input, cacheWrite, cacheRead, output);
                        yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(Usage(input, cacheWrite, cacheRead, output))]) { ResponseId = id };
                    }
                    break;
                case "content_block_start":
                    if (data["content_block"] is JsonObject start)
                    {
                        var index = Long(data["index"]);
                        blocks[index] = new Block
                        {
                            Type = (string?)start["type"] ?? "",
                            Id = (string?)start["id"],
                            Name = (string?)start["name"],
                            Data = (string?)start["data"],
                        };
                        if ((string?)start["text"] is { Length: > 0 } opening)
                        {
                            yield return Update(id, new TextContent(opening));
                        }
                    }
                    break;
                case "content_block_delta":
                    if (blocks.TryGetValue(Long(data["index"]), out var open) && data["delta"] is JsonObject delta)
                    {
                        switch ((string?)delta["type"])
                        {
                            case "text_delta":
                                yield return Update(id, new TextContent((string?)delta["text"]));
                                break;
                            case "input_json_delta":
                                open.Text.Append((string?)delta["partial_json"]);
                                break;
                            case "thinking_delta":
                                open.Text.Append((string?)delta["thinking"]);
                                break;
                            case "signature_delta":
                                open.Signature = (string?)delta["signature"];
                                break;
                        }
                    }
                    break;
                case "content_block_stop":
                    if (blocks.Remove(Long(data["index"]), out var done))
                    {
                        switch (done.Type)
                        {
                            case "tool_use":
                                yield return Update(id, Call(done.Id ?? "", done.Name ?? "", done.Text.ToString()));
                                break;
                            case "thinking":
                                yield return Update(id, new TextReasoningContent(done.Text.ToString()) { ProtectedData = done.Signature });
                                break;
                            case "redacted_thinking":
                                yield return Update(id, new TextReasoningContent("") { ProtectedData = done.Data, AdditionalProperties = new() { [Conversation.RedactedKey] = true } });
                                break;
                        }
                    }
                    break;
                case "message_delta":
                    stop = (string?)data["delta"]?["stop_reason"] ?? stop;
                    if (data["usage"] is JsonObject usage)
                    {
                        output = usage["output_tokens"] is null ? output : Count(usage["output_tokens"]);
                        input = usage["input_tokens"] is null ? input : Count(usage["input_tokens"]);
                        cacheWrite = usage["cache_creation_input_tokens"] is null ? cacheWrite : Count(usage["cache_creation_input_tokens"]);
                        cacheRead = usage["cache_read_input_tokens"] is null ? cacheRead : Count(usage["cache_read_input_tokens"]);
                    }
                    break;
                case "message_stop":
                    complete = true;
                    break;
                case "error":
                    throw new ModelProviderException($"The model provider (anthropic) failed mid-answer: {Said((string?)data["error"]?["type"])}: {Said((string?)data["error"]?["message"])}");
            }
            if (complete)
            {
                break;
            }
        }
        yield return new ChatResponseUpdate(ChatRole.Assistant,
            [new UsageContent(Usage(input - sent.Input, cacheWrite - sent.CacheWrite, cacheRead - sent.CacheRead, output - sent.Output))]) { ResponseId = id };
        if (!complete)
        {
            throw new ModelProviderException("The model provider (anthropic) ended the answer before message_stop: the connection was cut.");
        }
        yield return new ChatResponseUpdate(ChatRole.Assistant, [])
        {
            ResponseId = id,
            FinishReason = stop switch
            {
                "tool_use" => ChatFinishReason.ToolCalls,
                "max_tokens" => ChatFinishReason.Length,
                "refusal" => ChatFinishReason.ContentFilter,
                _ => ChatFinishReason.Stop,
            },
        };
    }

    private static ChatResponseUpdate Update(string? id, AIContent content) => new(ChatRole.Assistant, [content]) { ResponseId = id };

    /// <summary>Usage as Microsoft.Extensions.AI counts it: input is every input token, cached ones included.</summary>
    internal static UsageDetails Usage(long input, long cacheWrite, long cacheRead, long output) => new()
    {
        InputTokenCount = input + cacheWrite + cacheRead,
        CachedInputTokenCount = cacheRead,
        OutputTokenCount = output,
        TotalTokenCount = input + cacheWrite + cacheRead + output,
        AdditionalCounts = new() { [Conversation.CacheWriteCount] = cacheWrite },
    };
}
