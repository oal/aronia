using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Aronia.Assistant;

namespace Aronia.IntegrationTests.Assistant;

/// <summary>
/// The built-in protocol clients (docs/spec/08-agents.md#prompt-caching): the bytes they send (stable across people up to
/// the system breakpoint, and each request starting with the one before it) and how they read hand-written event streams.
/// No database and no network: a fake handler answers.
/// </summary>
public sealed class ChatClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeHandler(string stream) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, byte[] Body)> Sent { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent.Add((request, await request.Content!.ReadAsByteArrayAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(stream, Encoding.UTF8, "text/event-stream") };
        }
    }

    private static AnthropicChatClient Anthropic(FakeHandler? handler = null, string ttl = "5m") =>
        new(new HttpClient(handler ?? new FakeHandler("")), new Uri("https://models.example.com/v1/"), "model-a", "key-a", 4000, "medium", ttl);

    private static OpenAIChatClient OpenAI(FakeHandler? handler = null) =>
        new(new HttpClient(handler ?? new FakeHandler("")), new Uri("https://models.example.com/v1/"), "model-o", "key-o", 4000, "low");

    private static readonly IList<AITool> Tools =
    [
        AIFunctionFactory.CreateDeclaration("find_entries", "Find entries", JsonDocument.Parse("""{"type":"object","properties":{"type":{"type":"string"}}}""").RootElement),
        AIFunctionFactory.CreateDeclaration("update_entry", "Update an entry", JsonDocument.Parse("""{"type":"object","properties":{"entry":{"type":"string"},"set":{"type":"object"}},"required":["entry"]}""").RootElement),
    ];

    private static ChatOptions Options(string person) => new()
    {
        ModelId = "model",
        MaxOutputTokens = 4000,
        Tools = Tools,
        AdditionalProperties = new() { ["aronia.person"] = person },
    };

    private static ChatMessage System => new(ChatRole.System, [new TextContent("# Your rules\nBe careful."), new TextContent("# The content model\narticle: heading")]);

    private static JsonObject User(string text) => new() { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };

    /// <summary>A conversation as the host keeps it, step by step: a request, thinking and a write that needed confirming, its answer, more.</summary>
    private static List<JsonArray> Steps()
    {
        var conversation = new JsonArray(User("<context>\n{\"entry\":\"e1\"}\n</context>"));
        conversation[0]!["content"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = "Shorten the heading" });
        var steps = new List<JsonArray> { (JsonArray)conversation.DeepClone() };
        conversation.Add(new JsonObject
        {
            ["role"] = "assistant", ["model"] = "default",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "thinking", ["text"] = "", ["signature"] = "c2lnbmF0dXJl" },
                new JsonObject { ["type"] = "text", ["text"] = "Reading it." },
                new JsonObject { ["type"] = "toolCall", ["id"] = "t1", ["name"] = "find_entries", ["input"] = new JsonObject { ["type"] = "article" } }),
        });
        conversation.Add(new JsonObject { ["role"] = "tool", ["content"] = new JsonArray(new JsonObject { ["type"] = "toolResult", ["toolCall"] = "t1", ["content"] = "{\"items\":[]}" }) });
        steps.Add((JsonArray)conversation.DeepClone());
        // The write that needed confirming: the turn ended here, and the next request carries the person's answer as its result.
        conversation.Add(new JsonObject
        {
            ["role"] = "assistant", ["model"] = "default",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "redactedThinking", ["data"] = "ZW5jcnlwdGVk" },
                new JsonObject { ["type"] = "toolCall", ["id"] = "t2", ["name"] = "update_entry", ["input"] = new JsonObject { ["entry"] = "e1", ["set"] = new JsonObject { ["heading"] = "Short" } } }),
        });
        conversation.Add(new JsonObject { ["role"] = "tool", ["content"] = new JsonArray(new JsonObject { ["type"] = "toolResult", ["toolCall"] = "t2", ["content"] = "{\"declined\":true}" }) });
        steps.Add((JsonArray)conversation.DeepClone());
        conversation.Add(new JsonObject { ["role"] = "assistant", ["model"] = "default", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Left it." }) });
        conversation.Add(User("Then make it shorter still"));
        steps.Add((JsonArray)conversation.DeepClone());
        return steps;
    }

    private static string Render(HttpChatClient client, JsonArray conversation, string person) =>
        Encoding.UTF8.GetString(client.Render([System, .. Conversation.ToChat(conversation)], Options(person)));

    /// <summary>The request with every cache marker inside its messages left out (they move to the last block each time).</summary>
    private static (string Head, string Messages, string Tail) Split(string body)
    {
        var start = body.IndexOf("\"messages\":[", StringComparison.Ordinal);
        Assert.True(start > 0);
        var end = ArrayEnd(body, start + "\"messages\":".Length);
        var messages = body[(start + "\"messages\":[".Length)..end];
        foreach (var marker in new[] { ",\"cache_control\":{\"type\":\"ephemeral\"}", ",\"cache_control\":{\"type\":\"ephemeral\",\"ttl\":\"1h\"}" })
        {
            messages = messages.Replace(marker, "", StringComparison.Ordinal);
        }
        return (body[..start], messages, body[(end + 1)..]);
    }

    private static int ArrayEnd(string body, int open)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(body[open..]));
        reader.Read();
        reader.Skip();
        return open + Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(body[open..]).AsSpan(0, (int)reader.BytesConsumed)).Length - 1;
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public void Two_peoples_first_requests_are_the_same_bytes_up_to_their_own_messages(string protocol)
    {
        HttpChatClient client = protocol == "anthropic" ? Anthropic() : OpenAI();
        var kari = Render(client, new JsonArray(User("Shorten the heading")), "kari");
        var ola = Render(client, new JsonArray(User("Find the quay article")), "ola");
        var (kariHead, kariMessages, _) = Split(kari);
        var (olaHead, olaMessages, _) = Split(ola);
        Assert.Equal(kariHead, olaHead);
        if (protocol == "anthropic")
        {
            // The system breakpoint closes the shared part: the last system block carries it.
            Assert.EndsWith("\"text\":\"# The content model\\narticle: heading\",\"cache_control\":{\"type\":\"ephemeral\"}}],", kariHead, StringComparison.Ordinal);
            Assert.Contains("\"tools\":[{\"name\":\"find_entries\"", kariHead, StringComparison.Ordinal);
        }
        else
        {
            // The system message is the messages' first: the same for both.
            var system = kariMessages[..(kariMessages.IndexOf("},{", StringComparison.Ordinal) + 1)];
            Assert.StartsWith(system, olaMessages, StringComparison.Ordinal);
            Assert.Contains("\"role\":\"system\"", system, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public void Each_request_starts_with_the_one_before_it_confirmations_included(string protocol)
    {
        HttpChatClient client = protocol == "anthropic" ? Anthropic() : OpenAI();
        var steps = Steps();
        for (var i = 1; i < steps.Count; i++)
        {
            var before = Split(Render(client, steps[i - 1], "kari"));
            var after = Split(Render(client, steps[i], "kari"));
            Assert.Equal(before.Head, after.Head);
            Assert.StartsWith(before.Messages + ",", after.Messages, StringComparison.Ordinal);
            Assert.Equal(before.Tail, after.Tail);
        }
        // Rendering is deterministic.
        Assert.Equal(Render(client, steps[^1], "kari"), Render(client, steps[^1], "kari"));
    }

    [Fact]
    public void Anthropic_marks_the_last_system_block_and_the_last_block_and_passes_thinking_back_unchanged()
    {
        var body = JsonNode.Parse(Render(Anthropic(ttl: "1h"), Steps()[2], "kari"))!;
        Assert.Equal("model", (string?)body["model"]);
        Assert.True((bool)body["stream"]!);
        Assert.Equal("medium", (string?)body["output_config"]!["effort"]);
        Assert.Null(body["thinking"]);
        Assert.Equal("1h", (string?)body["system"]![1]!["cache_control"]!["ttl"]);
        Assert.Null(body["system"]![0]!["cache_control"]);
        var messages = body["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user", "assistant", "user"], messages.Select(m => (string?)m!["role"]));
        var last = messages[^1]!["content"]!.AsArray()[^1]!;
        Assert.Equal("tool_result", (string?)last["type"]);
        Assert.Equal("1h", (string?)last["cache_control"]!["ttl"]);
        Assert.Equal(1, Render(Anthropic(ttl: "1h"), Steps()[2], "kari").Split("\"cache_control\"").Length - 1 - 1);
        var thinking = messages[1]!["content"]![0]!;
        Assert.Equal("thinking", (string?)thinking["type"]);
        Assert.Equal("c2lnbmF0dXJl", (string?)thinking["signature"]);
        Assert.Equal("redacted_thinking", (string?)messages[3]!["content"]![0]!["type"]);
        Assert.Equal("ZW5jcnlwdGVk", (string?)messages[3]!["content"]![0]!["data"]);
        Assert.Equal("t2", (string?)messages[3]!["content"]![1]!["id"]);
        Assert.Equal("Short", (string?)messages[3]!["content"]![1]!["input"]!["set"]!["heading"]);
    }

    [Fact]
    public void OpenAI_keys_the_cache_by_the_prefix_and_the_person()
    {
        var client = OpenAI();
        var kari = JsonNode.Parse(Render(client, Steps()[0], "kari"))!;
        var later = JsonNode.Parse(Render(client, Steps()[3], "kari"))!;
        var ola = JsonNode.Parse(Render(client, Steps()[0], "ola"))!;
        Assert.Equal((string?)kari["prompt_cache_key"], (string?)later["prompt_cache_key"]);
        Assert.NotEqual((string?)kari["prompt_cache_key"], (string?)ola["prompt_cache_key"]);
        Assert.Equal("low", (string?)kari["reasoning_effort"]);
        Assert.True((bool)kari["stream_options"]!["include_usage"]!);
        Assert.Equal("function", (string?)kari["tools"]![0]!["type"]);
        var messages = later["messages"]!.AsArray();
        Assert.Equal("system", (string?)messages[0]!["role"]);
        Assert.Equal("tool", (string?)messages[3]!["role"]);
        Assert.Equal("t1", (string?)messages[3]!["tool_call_id"]);
        Assert.Equal("find_entries", (string?)messages[2]!["tool_calls"]![0]!["function"]!["name"]);
        Assert.Equal("{\"type\":\"article\"}", (string?)messages[2]!["tool_calls"]![0]!["function"]!["arguments"]);
    }

    private static async Task<List<ChatResponseUpdate>> ReadAsync(IChatClient client)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([System, new ChatMessage(ChatRole.User, "Hi")], Options("kari"), Ct))
        {
            updates.Add(update);
        }
        return updates;
    }

    [Fact]
    public async Task Anthropic_reads_text_thinking_tool_calls_and_usage_from_the_stream()
    {
        const string stream = """
            event: message_start
            data: {"type":"message_start","message":{"id":"msg_1","usage":{"input_tokens":12,"cache_creation_input_tokens":300,"cache_read_input_tokens":2000,"output_tokens":1}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Look it up."}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"c2ln"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: ping
            data: {"type":"ping"}

            event: content_block_start
            data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"Let me "}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"look."}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":1}

            event: content_block_start
            data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"toolu_1","name":"find_entries","input":{}}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"ty"}}

            event: content_block_delta
            data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"pe\": \"article\"}"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":2}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":42}}

            event: message_stop
            data: {"type":"message_stop"}


            """;
        var handler = new FakeHandler(stream.Replace("\r\n", "\n", StringComparison.Ordinal));
        var updates = await ReadAsync(Anthropic(handler));

        var request = handler.Sent.Single().Request;
        Assert.Equal("https://models.example.com/v1/messages", request.RequestUri!.ToString());
        Assert.Equal("key-a", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());

        var contents = updates.SelectMany(u => u.Contents).ToList();
        Assert.Equal(["Let me ", "look."], contents.OfType<TextContent>().Select(t => t.Text));
        var reasoning = contents.OfType<TextReasoningContent>().Single();
        Assert.Equal("Look it up.", reasoning.Text);
        Assert.Equal("c2ln", reasoning.ProtectedData);
        var call = contents.OfType<FunctionCallContent>().Single();
        Assert.Equal("toolu_1", call.CallId);
        Assert.Equal("find_entries", call.Name);
        Assert.Equal("article", ((JsonElement)call.Arguments!["type"]!).GetString());
        var usage = contents.OfType<UsageContent>().Single().Details;
        Assert.Equal(2312, usage.InputTokenCount);
        Assert.Equal(2000, usage.CachedInputTokenCount);
        Assert.Equal(300, usage.AdditionalCounts!["CacheCreationInputTokens"]);
        Assert.Equal(42, usage.OutputTokenCount);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
        // In order: thinking, text, the call.
        Assert.True(contents.IndexOf(reasoning) < contents.IndexOf(call));
    }

    [Fact]
    public async Task Anthropic_turns_an_error_event_into_a_provider_failure()
    {
        const string stream = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"usage\":{\"input_tokens\":1}}}\n\nevent: error\ndata: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n";
        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(Anthropic(new FakeHandler(stream))));
        Assert.Contains("overloaded_error", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAI_reads_text_tool_calls_in_pieces_and_usage_from_the_stream()
    {
        const string stream = """
            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"role":"assistant","content":""}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"content":"Let me "}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"content":"look."}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"find_entries","arguments":""}}]}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"type\":"}}]}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"call_2","type":"function","function":{"name":"get_entry","arguments":"{\"entry\":\"e1\"}"}}]}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"article\"}"}}]}}]}

            data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

            data: {"id":"chatcmpl-1","choices":[],"usage":{"prompt_tokens":2500,"completion_tokens":40,"prompt_tokens_details":{"cached_tokens":2048}}}

            data: [DONE]


            """;
        var handler = new FakeHandler(stream.Replace("\r\n", "\n", StringComparison.Ordinal));
        var updates = await ReadAsync(OpenAI(handler));

        var request = handler.Sent.Single().Request;
        Assert.Equal("https://models.example.com/v1/chat/completions", request.RequestUri!.ToString());
        Assert.Equal("Bearer key-o", request.Headers.Authorization!.ToString());

        var contents = updates.SelectMany(u => u.Contents).ToList();
        Assert.Equal("Let me look.", string.Concat(contents.OfType<TextContent>().Select(t => t.Text)));
        var calls = contents.OfType<FunctionCallContent>().ToList();
        Assert.Equal(["call_1", "call_2"], calls.Select(c => c.CallId));
        Assert.Equal("article", ((JsonElement)calls[0].Arguments!["type"]!).GetString());
        Assert.Equal("e1", ((JsonElement)calls[1].Arguments!["entry"]!).GetString());
        var usage = contents.OfType<UsageContent>().Single().Details;
        Assert.Equal(2500, usage.InputTokenCount);
        Assert.Equal(2048, usage.CachedInputTokenCount);
        Assert.Equal(40, usage.OutputTokenCount);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
    }

    [Fact]
    public async Task A_providers_refusal_carries_its_status_and_never_the_key()
    {
        var handler = new StatusHandler();
        using var client = new OpenAIChatClient(new HttpClient(handler), new Uri("https://models.example.com/v1/"), "model-o", "sk-secret-key", 4000, null);
        var failure = await Assert.ThrowsAsync<ModelProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "Hi")], null, Ct))
            {
            }
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, failure.Status);
        Assert.Contains("429", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret-key", failure.Message, StringComparison.Ordinal);
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"error\":{\"message\":\"Rate limited\"}}") });
    }
}
