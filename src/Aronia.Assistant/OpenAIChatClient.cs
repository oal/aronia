using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace Aronia.Assistant;

/// <summary>
/// The <c>openai</c> protocol: Chat Completions (<c>POST {endpoint}/chat/completions</c>, streamed) over plain HTTP, which
/// OpenAI, Azure OpenAI's v1 API, OpenRouter, Ollama and vLLM speak. Prefix caching is the provider's and automatic; the
/// request keeps the same order as <see cref="AnthropicChatClient"/>'s (tools, the system text, the conversation) and
/// carries <c>prompt_cache_key</c>: a hash of that prefix and of the person, so one conversation's steps meet the same
/// cache without every person on the host crowding one (docs/spec/08-agents.md#prompt-caching). Reasoning isn't sent back:
/// Chat Completions has no field for it.
/// </summary>
public sealed class OpenAIChatClient(HttpClient http, Uri endpoint, string model, string? apiKey, int maxOutputTokens, string? effort)
    : HttpChatClient(http, endpoint, model, apiKey, AssistantProtocols.OpenAI, maxOutputTokens)
{
    protected override string Path => "chat/completions";

    protected override void Authorize(HttpRequestMessage request)
    {
        if (ApiKey is { Length: > 0 } key)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        }
    }

    protected override void Write(Utf8JsonWriter writer, IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        writer.WriteStartObject();
        writer.WriteString("model", options?.ModelId ?? Model);
        writer.WriteBoolean("stream", true);
        writer.WriteStartObject("stream_options");
        writer.WriteBoolean("include_usage", true);
        writer.WriteEndObject();
        writer.WriteNumber("max_completion_tokens", options?.MaxOutputTokens ?? MaxOutputTokens);
        if (effort is { Length: > 0 })
        {
            writer.WriteString("reasoning_effort", effort);
        }
        var prefix = SHA256.Create();
        if (options?.Tools is { Count: > 0 } tools)
        {
            writer.WriteStartArray("tools");
            foreach (var tool in tools)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "function");
                writer.WriteStartObject("function");
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description);
                writer.WritePropertyName("parameters");
                WriteSchema(writer, tool);
                writer.WriteEndObject();
                writer.WriteEndObject();
                Hash(prefix, tool.Name);
                Hash(prefix, tool.Description);
                Hash(prefix, tool is AIFunctionDeclaration d ? d.JsonSchema.GetRawText() : "");
            }
            writer.WriteEndArray();
        }
        writer.WriteStartArray("messages");
        var system = SystemTexts(messages);
        if (system.Count > 0)
        {
            var text = string.Join("\n\n", system);
            writer.WriteStartObject();
            writer.WriteString("role", "system");
            writer.WriteString("content", text);
            writer.WriteEndObject();
            Hash(prefix, text);
        }
        foreach (var message in messages.Where(m => m.Role != ChatRole.System))
        {
            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", "tool");
                    writer.WriteString("tool_call_id", result.CallId);
                    writer.WriteString("content", result.Result?.ToString() ?? "");
                    writer.WriteEndObject();
                }
                continue;
            }
            var texts = string.Concat(message.Contents.OfType<TextContent>().Select(t => t.Text));
            if (message.Role == ChatRole.User)
            {
                writer.WriteStartObject();
                writer.WriteString("role", "user");
                writer.WriteString("content", string.Join("\n\n", message.Contents.OfType<TextContent>().Select(t => t.Text)));
                writer.WriteEndObject();
                continue;
            }
            var calls = message.Contents.OfType<FunctionCallContent>().ToList();
            writer.WriteStartObject();
            writer.WriteString("role", "assistant");
            if (texts.Length == 0 && calls.Count > 0)
            {
                writer.WriteNull("content");
            }
            else
            {
                writer.WriteString("content", texts);
            }
            if (calls.Count > 0)
            {
                writer.WriteStartArray("tool_calls");
                foreach (var call in calls)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", call.CallId);
                    writer.WriteString("type", "function");
                    writer.WriteStartObject("function");
                    writer.WriteString("name", call.Name);
                    writer.WriteString("arguments", ArgumentsText(call.Arguments));
                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        prefix.TransformFinalBlock([], 0, 0);
        var key = Convert.ToHexStringLower(prefix.Hash!)[..16];
        prefix.Dispose();
        if (Extra(options, AssistantChatOptions.Person) is { Length: > 0 } person)
        {
            key += "-" + person;
        }
        writer.WriteString("prompt_cache_key", key);
        writer.WriteEndObject();
    }

    private static void Hash(SHA256 hash, string? text)
    {
        var bytes = Encoding.UTF8.GetBytes((text ?? "") + "\u0000");
        hash.TransformBlock(bytes, 0, bytes.Length, null, 0);
    }

    private sealed class OpenCall
    {
        public string? Id { get; set; }

        public string? Name { get; set; }

        public StringBuilder Arguments { get; } = new();
    }

    protected override async IAsyncEnumerable<ChatResponseUpdate> ReadAsync(IAsyncEnumerable<ServerSentEvent> events, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var calls = new SortedDictionary<long, OpenCall>();
        string? finish = null;
        string? id = null;
        UsageDetails? usage = null;
        var complete = false;
        await foreach (var sse in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (sse.Data == "[DONE]")
            {
                complete = true;
                break;
            }
            if (Parse(sse.Data) is not { } chunk)
            {
                continue;
            }
            if (chunk["error"] is JsonObject error)
            {
                throw new ModelProviderException($"The model provider (openai) failed mid-answer: {Said((string?)error["message"])}");
            }
            id ??= (string?)chunk["id"];
            if (chunk["usage"] is JsonObject counts)
            {
                var prompt = Count(counts["prompt_tokens"]);
                var cached = Count(counts["prompt_tokens_details"]?["cached_tokens"]);
                var completion = Count(counts["completion_tokens"]);
                usage = new UsageDetails
                {
                    InputTokenCount = prompt,
                    CachedInputTokenCount = cached,
                    OutputTokenCount = completion,
                    TotalTokenCount = prompt + completion,
                };
            }
            if (chunk["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice)
            {
                continue;
            }
            finish = (string?)choice["finish_reason"] ?? finish;
            if (choice["delta"] is not JsonObject delta)
            {
                continue;
            }
            if ((string?)delta["content"] is { Length: > 0 } text)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new TextContent(text)]) { ResponseId = id };
            }
            // What the model wrote that the loop doesn't see as it comes (or at all): counted, for the estimate when no usage arrives.
            long unseen = (((string?)delta["reasoning_content"] ?? (string?)delta["reasoning"])?.Length ?? 0)
                + (delta["tool_calls"] as JsonArray ?? []).OfType<JsonObject>().Sum(c => (long)(((string?)c["function"]?["name"])?.Length ?? 0) + (((string?)c["function"]?["arguments"])?.Length ?? 0));
            if (unseen > 0)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, []) { ResponseId = id, AdditionalProperties = new() { [AssistantChatOptions.OutputCharacters] = unseen } };
            }
            foreach (var part in delta["tool_calls"] as JsonArray ?? [])
            {
                if (part is not JsonObject piece)
                {
                    continue;
                }
                var index = Long(piece["index"]);
                if (!calls.TryGetValue(index, out var call))
                {
                    calls[index] = call = new OpenCall();
                }
                call.Id ??= (string?)piece["id"];
                call.Name ??= (string?)piece["function"]?["name"];
                call.Arguments.Append((string?)piece["function"]?["arguments"]);
            }
        }
        if (usage is not null)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(usage)]) { ResponseId = id };
        }
        if (!complete && finish is null)
        {
            throw new ModelProviderException("The model provider (openai) ended the answer without a finish reason or [DONE]: the connection was cut.");
        }
        foreach (var call in calls.Values)
        {
            // A server that sends no id gets one of the host's, unlike any other: results and confirmations are found by it.
            yield return new ChatResponseUpdate(ChatRole.Assistant, [Call(call.Id is { Length: > 0 } given ? given : Conversation.NewCallId(), call.Name ?? "", call.Arguments.ToString())]) { ResponseId = id };
        }
        yield return new ChatResponseUpdate(ChatRole.Assistant, [])
        {
            ResponseId = id,
            FinishReason = finish switch
            {
                "tool_calls" or "function_call" => ChatFinishReason.ToolCalls,
                "length" => ChatFinishReason.Length,
                "content_filter" => ChatFinishReason.ContentFilter,
                _ => calls.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop,
            },
        };
    }
}
