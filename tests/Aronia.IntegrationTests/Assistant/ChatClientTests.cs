using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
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
        // The input as the answer starts (so a stopped answer is charged for it), the output with the end.
        Assert.Equal(2312, contents.OfType<UsageContent>().First().Details.InputTokenCount);
        var usage = Usage(contents);
        Assert.Equal(2312, usage.InputTokenCount);
        Assert.Equal(2000, usage.CachedInputTokenCount);
        Assert.Equal(300, usage.AdditionalCounts!["CacheCreationInputTokens"]);
        Assert.Equal(42, usage.OutputTokenCount);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
        // In order: thinking, text, the call.
        Assert.True(contents.IndexOf(reasoning) < contents.IndexOf(call));
    }

    private static UsageDetails Usage(List<AIContent> contents)
    {
        var usage = new UsageDetails();
        foreach (var part in contents.OfType<UsageContent>())
        {
            usage.Add(part.Details);
        }
        return usage;
    }

    private const string AnthropicStart = "event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"m\",\"usage\":{\"input_tokens\":7}}}\n\n";

    private static string AnthropicTool(string id, string partialJson) =>
        "event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"" + id + "\",\"name\":\"find_entries\",\"input\":{}}}\n\n" +
        "event: content_block_delta\ndata: " + new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = partialJson } }.ToJsonString() + "\n\n" +
        "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n";

    private const string AnthropicEnd = "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":3}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";

    [Fact]
    public async Task A_stream_cut_off_before_its_end_is_a_provider_failure()
    {
        // Anthropic without message_stop: a whole block, then nothing.
        var anthropic = AnthropicStart + AnthropicTool("toolu_1", "{\"type\":\"article\"}");
        await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(Anthropic(new FakeHandler(anthropic))));
        // OpenAI without [DONE] or a finish reason.
        const string openai = "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Let me \"}}]}\n\n";
        await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(OpenAI(new FakeHandler(openai))));
        // A finish reason without [DONE] is a whole answer.
        const string finished = "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Done.\"},\"finish_reason\":\"stop\"}]}\n\n";
        Assert.Equal(ChatFinishReason.Stop, (await ReadAsync(OpenAI(new FakeHandler(finished))))[^1].FinishReason);
    }

    [Fact]
    public async Task A_tool_calls_input_that_isnt_a_json_object_is_marked_not_made_empty()
    {
        var anthropic = AnthropicStart + AnthropicTool("toolu_1", "{\"type\":\"art") + AnthropicEnd;
        var call = (await ReadAsync(Anthropic(new FakeHandler(anthropic)))).SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single();
        Assert.NotNull(call.Exception);
        // The conversation keeps the call with its error, which the loop answers as a tool error.
        var made = Conversation.FromAnswer([call], "default")!;
        Assert.NotNull(made["content"]![0]![Conversation.InputError]);

        // Nor are a property given twice and half a surrogate pair, which would otherwise end the turn.
        foreach (var input in new[] { """{"type":"a","type":"b"}""", """{"\ud800":1}""" })
        {
            var malformed = AnthropicStart + AnthropicTool("toolu_1", input) + AnthropicEnd;
            Assert.NotNull((await ReadAsync(Anthropic(new FakeHandler(malformed)))).SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single().Exception);
        }

        const string openai = "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_9\",\"function\":{\"name\":\"find_entries\",\"arguments\":\"[1,2]\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";
        Assert.NotNull((await ReadAsync(OpenAI(new FakeHandler(openai)))).SelectMany(u => u.Contents).OfType<FunctionCallContent>().Single().Exception);
    }

    [Fact]
    public async Task OpenAI_gives_a_tool_call_without_an_id_one_of_its_own()
    {
        const string stream = """
            data: {"id":"c","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"name":"find_entries","arguments":"{}"}},{"index":1,"function":{"name":"find_entries","arguments":"{\"type\":\"article\"}"}}]}}]}

            data: {"id":"c","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

            data: [DONE]


            """;
        var calls = (await ReadAsync(OpenAI(new FakeHandler(stream.Replace("\r\n", "\n", StringComparison.Ordinal))))).SelectMany(u => u.Contents).OfType<FunctionCallContent>().ToList();
        var again = (await ReadAsync(OpenAI(new FakeHandler(stream.Replace("\r\n", "\n", StringComparison.Ordinal))))).SelectMany(u => u.Contents).OfType<FunctionCallContent>();
        // Unlike any other, in this answer or the next: results and confirmations are found by them.
        Assert.Equal(4, calls.Concat(again).Select(c => c.CallId).Distinct(StringComparer.Ordinal).Count());
        Assert.All(calls, c => Assert.StartsWith("call_", c.CallId, StringComparison.Ordinal));
        Assert.All(calls, c => Assert.Null(c.Exception));
    }

    [Fact]
    public void A_call_without_an_id_or_with_one_its_answer_used_gets_its_own_so_the_conversation_stays_valid()
    {
        var made = Conversation.FromAnswer(
        [
            new FunctionCallContent("call_0", "search", new Dictionary<string, object?>()), new FunctionCallContent("call_0", "search", new Dictionary<string, object?>()),
            new FunctionCallContent("", "", new Dictionary<string, object?>()),
        ], "default")!;
        Assert.Equal(3, made["content"]!.AsArray().Select(b => (string?)b!["id"]).Distinct().Count());
        var messages = new JsonArray(
            new JsonObject { ["role"] = "user", ["content"] = new JsonArray(Conversation.TextBlock("Hi")) }, made);
        Assert.Equal(3, Conversation.Check(messages, "default").Calls.Count);
    }

    [Fact]
    public void A_conversation_has_one_fingerprint_whatever_the_browsers_json_did_to_it()
    {
        static JsonNode? Json(string text) => JsonNode.Parse(text);
        Assert.True(Conversation.Same(Json("""{"b":1.0,"a":["bl\u00e5",1e2]}"""), Json("""{"a":["blå",100],"b":1}""")));
        Assert.False(Conversation.Same(Json("""{"a":"1"}"""), Json("""{"a":1}""")));
        Assert.False(Conversation.Same(Json("""{"a":[1,2]}"""), Json("""{"a":[2,1]}""")));
    }

    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public long Sent { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            Sent += read;
            return read;
        }
    }

    private sealed class FailingHandler(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StreamContent(body) });
    }

    [Fact]
    public async Task An_errors_body_is_read_for_a_moment_and_only_its_start()
    {
        // One that never ends: the status is told all the same, after the idle timeout (ten seconds at most).
        var stalledBody = new StallingStream("upstream busy"u8.ToArray());
        var clock = new FakeTimeProvider();
        var stalled = new OpenAIChatClient(new HttpClient(new FailingHandler(stalledBody)), new Uri("https://models.example.com/v1/"), "model-a", null, 4000, null)
        {
            IdleTimeout = TimeSpan.FromMilliseconds(300),
            Clock = clock,
        };
        var reading = ReadAsync(stalled);
        await stalledBody.Stalled.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMilliseconds(300));
        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => reading.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.Status);
        Assert.Contains("upstream busy", failure.Message, StringComparison.Ordinal);

        // A huge one: only its start is read, and no character is split.
        using var body = new CountingStream(Encoding.UTF8.GetBytes(new string('x', 299) + string.Concat(Enumerable.Repeat("🙂", 1_000_000))));
        failure = await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(new OpenAIChatClient(new HttpClient(new FailingHandler(body)), new Uri("https://models.example.com/v1/"), "model-a", null, 4000, null)));
        Assert.True(body.Sent < 100_000, $"Read {body.Sent} bytes.");
        Assert.EndsWith("x", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task An_error_in_a_stream_is_cut_and_holds_no_key(string protocol)
    {
        var error = "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"secret-key " + new string('x', 5000) + "\"}}\n\n";
        var http = new HttpClient(new FakeHandler(error));
        var endpoint = new Uri("https://models.example.com/v1/");
        IChatClient client = protocol == "anthropic"
            ? new AnthropicChatClient(http, endpoint, "model-a", "secret-key", 4000, null, "5m")
            : new OpenAIChatClient(http, endpoint, "model-a", "secret-key", 4000, null);
        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(client));
        Assert.DoesNotContain("secret-key", failure.Message, StringComparison.Ordinal);
        Assert.Contains("[key]", failure.Message, StringComparison.Ordinal);
        Assert.True(failure.Message.Length < 500);
    }

    private sealed class ResetStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
    }

    private sealed class ResetHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ResetStream()) });
    }

    [Fact]
    public async Task A_connection_that_breaks_off_is_the_providers_failure()
    {
        var failure = await Assert.ThrowsAsync<ModelProviderException>(() =>
            ReadAsync(new OpenAIChatClient(new HttpClient(new ResetHandler()), new Uri("https://models.example.com/v1/"), "model-a", null, 4000, null)));
        Assert.Equal(ModelProviderFailure.Overloaded, failure.Kind);
        Assert.Contains("broke off", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_for_the_model_is_written_as_it_is()
    {
        var call = new FunctionCallContent("c1", "update_entry", new Dictionary<string, object?> { ["heading"] = "Blåbær \"på\" 日本" });
        var body = Encoding.UTF8.GetString(((HttpChatClient)OpenAI(new FakeHandler(""))).Render([new ChatMessage(ChatRole.Assistant, [call])], null));
        var arguments = (string)JsonNode.Parse(body)!["messages"]![0]!["tool_calls"]![0]!["function"]!["arguments"]!;
        Assert.Equal("""{"heading":"Blåbær \"på\" 日本"}""", arguments);
    }

    /// <summary>A body that sends its first bytes and then nothing, until the request is cancelled.</summary>
    private sealed class StallingHandler(string first) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(Encoding.UTF8.GetBytes(first))) });
    }

    private sealed class StallingStream(byte[] first) : Stream
    {
        private readonly TaskCompletionSource _stalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int sent;
        public Task Stalled => _stalled.Task;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent < first.Length)
            {
                var n = Math.Min(buffer.Length, first.Length - sent);
                first.AsMemory(sent, n).CopyTo(buffer);
                sent += n;
                return n;
            }
            _stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task A_stream_that_stalls_fails_after_the_idle_timeout(string protocol)
    {
        var started = DateTime.UtcNow;
        HttpChatClient client = protocol == "anthropic"
            ? new AnthropicChatClient(new HttpClient(new StallingHandler(AnthropicStart)), new Uri("https://models.example.com/v1/"), "model-a", "key-a", 4000, null, "5m") { IdleTimeout = TimeSpan.FromMilliseconds(300) }
            : new OpenAIChatClient(new HttpClient(new StallingHandler("data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hi\"}}]}\n\n")), new Uri("https://models.example.com/v1/"), "model-o", "key-o", 4000, null) { IdleTimeout = TimeSpan.FromMilliseconds(300) };
        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(client));
        Assert.Contains("sent nothing", failure.Message, StringComparison.Ordinal);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(20));
    }

    /// <summary>A body that sends <paramref name="first"/>, then whatever the test sends, and waits otherwise.</summary>
    private sealed class DrippingStream(byte[] first) : MemoryStream
    {
        private readonly object _lock = new();
        private byte[] _next = first;
        private TaskCompletionSource _waiting = NewSignal();
        private TaskCompletionSource<byte[]>? _more;

        public Task WaitForRead()
        {
            lock (_lock)
            {
                return _waiting.Task;
            }
        }

        public void Send(string next)
        {
            TaskCompletionSource<byte[]> more;
            lock (_lock)
            {
                more = _more ?? throw new InvalidOperationException("The stream isn't asking for more bytes.");
                _more = null;
                _waiting = NewSignal();
            }
            more.TrySetResult(Encoding.UTF8.GetBytes(next));
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_next.Length == 0)
            {
                var more = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource waiting;
                lock (_lock)
                {
                    _more = more;
                    waiting = _waiting;
                }
                waiting.TrySetResult();
                _next = await more.Task.WaitAsync(cancellationToken);
            }
            var n = Math.Min(buffer.Length, _next.Length);
            _next.AsMemory(0, n).CopyTo(buffer);
            _next = _next[n..];
            return n;
        }
    }

    private sealed class StreamHandler(Stream body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });
    }

    private const string OpenAIText = "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hi\"}}]}\n\n";

    private static HttpChatClient Client(string protocol, Stream body, int idle, int whole, int tokens = 4000, TimeProvider? clock = null)
    {
        var http = new HttpClient(new StreamHandler(body));
        var endpoint = new Uri("https://models.example.com/v1/");
        return protocol == "anthropic"
            ? new AnthropicChatClient(http, endpoint, "model-a", "key-a", tokens, null, "5m") { IdleTimeout = TimeSpan.FromMilliseconds(idle), StreamTimeout = TimeSpan.FromMilliseconds(whole), Clock = clock ?? TimeProvider.System }
            : new OpenAIChatClient(http, endpoint, "model-o", "key-o", tokens, null) { IdleTimeout = TimeSpan.FromMilliseconds(idle), StreamTimeout = TimeSpan.FromMilliseconds(whole), Clock = clock ?? TimeProvider.System };
    }

    /// <summary>Waits until the client is reading the body, failing if it ends first or doesn't read within five seconds.</summary>
    private static async Task WaitForReadAsync(DrippingStream body, Task reading)
    {
        var waiting = body.WaitForRead();
        var done = await Task.WhenAny(waiting, reading, Task.Delay(TimeSpan.FromSeconds(5), Ct));
        if (done == reading)
        {
            var ended = await Assert.ThrowsAsync<ModelProviderException>(() => reading);
            Assert.Fail($"The stream ended before its whole limit, with {ended.Kind}.");
        }
        if (done != waiting)
        {
            Ct.ThrowIfCancellationRequested();
            Assert.Fail("The client didn't read the stream within 5 seconds.");
        }
        await waiting;
    }

    [Theory]
    [InlineData("anthropic", ": keep-alive\n\n")]
    [InlineData("openai", ": keep-alive\n\n")]
    [InlineData("openai", OpenAIText)]
    public async Task Comments_keep_a_stream_alive_but_no_answer_goes_on_for_ever(string protocol, string again)
    {
        // Five keep-alives, half a second apart on a fake clock: past the idle limit by far, then the whole limit ends the answer.
        var clock = new FakeTimeProvider();
        var start = clock.GetUtcNow();
        var body = new DrippingStream(Encoding.UTF8.GetBytes(protocol == "anthropic" ? AnthropicStart : OpenAIText));
        var client = Client(protocol, body, idle: 1000, whole: 3000, clock: clock);
        var reading = ReadAsync(client);
        for (var i = 0; i < 5; i++)
        {
            await WaitForReadAsync(body, reading);
            clock.Advance(TimeSpan.FromMilliseconds(500));
            body.Send(again);
        }
        await WaitForReadAsync(body, reading);
        Assert.True(clock.GetUtcNow() - start > TimeSpan.FromMilliseconds(1000));
        clock.Advance(TimeSpan.FromMilliseconds(600));
        var failure = await Assert.ThrowsAsync<ModelProviderException>(() => reading).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(ModelProviderFailure.TooSlow, failure.Kind);
        Assert.True(clock.GetUtcNow() - start >= TimeSpan.FromMilliseconds(3000));
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("openai")]
    public async Task A_line_an_event_and_an_answer_have_a_most_they_can_be(string protocol)
    {
        var limits = HttpChatClient.LimitsFor(4000);
        // A line without an end, an event of many lines, and small ones without end: each stops soon after its limit.
        foreach (var (again, most) in new[] { (new string('x', 4000), limits.Event), ("data: " + new string('x', 4000) + "\n", limits.Event), (": " + new string('x', 4000) + "\n\n", limits.Total) })
        {
            using var body = new CountingStream(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(again, (int)(2 * limits.Total / again.Length)))));
            var failure = await Assert.ThrowsAsync<ModelProviderException>(() => ReadAsync(Client(protocol, body, 30_000, 60_000, tokens: 256)));
            Assert.Contains("more than an answer can be", failure.Message, StringComparison.Ordinal);
            Assert.InRange(body.Sent, most, most + 100_000);
        }
    }

    [Fact]
    public async Task Events_are_read_whatever_ends_their_lines_and_wherever_the_reads_fall()
    {
        const string text = "event: a\ndata: 1\ndata: 2\n\n: note\ndata:3\n\ndata\n\n\ndata: æ🙂";
        foreach (var end in new[] { "\n", "\r\n", "\r" })
        {
            foreach (var size in new[] { 1, 2, 7, 4096 })
            {
                List<ServerSentEvent> events = [];
                await foreach (var e in ServerSentEvents.ReadAsync(new PiecesStream(Encoding.UTF8.GetBytes(text.Replace("\n", end, StringComparison.Ordinal)), size), cancellationToken: TestContext.Current.CancellationToken))
                {
                    events.Add(e);
                }
                Assert.Equal([new("a", "1\n2"), new("message", "3"), new("message", ""), new("message", "æ🙂")], events);
            }
        }
    }

    private sealed class PiecesStream(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }

    [Fact]
    public async Task Counts_below_none_or_past_all_reason_are_none_and_never_overflow()
    {
        const string openai = "data: {\"id\":\"c\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Hi\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":-50000,\"completion_tokens\":-9,\"prompt_tokens_details\":{\"cached_tokens\":-1}}}\n\ndata: [DONE]\n\n";
        var usage = Usage([.. (await ReadAsync(OpenAI(new FakeHandler(openai)))).SelectMany(u => u.Contents)]);
        Assert.Equal((0, 0, 0), (usage.InputTokenCount, usage.CachedInputTokenCount, usage.OutputTokenCount));

        var anthropic = AnthropicStart + "event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"input_tokens\":-5,\"output_tokens\":-7,\"cache_read_input_tokens\":9223372036854775807,\"cache_creation_input_tokens\":9223372036854775807}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n";
        usage = Usage([.. (await ReadAsync(Anthropic(new FakeHandler(anthropic)))).SelectMany(u => u.Contents)]);
        Assert.Equal(0, usage.OutputTokenCount);
        Assert.Equal(2L * int.MaxValue, usage.InputTokenCount);
    }

    [Fact]
    public void Thinking_without_a_signature_is_never_sent_and_never_accepted_back()
    {
        var unsigned = Steps()[1];
        unsigned[1]!["content"]![0]!.AsObject().Remove("signature");
        // The conversation's check refuses it...
        Assert.ThrowsAny<Exception>(() => Conversation.Check(unsigned, "default"));
        // ...and the client leaves it out rather than send an empty signature.
        var rendered = Render(Anthropic(), unsigned, "kari");
        Assert.DoesNotContain("\"signature\"", rendered, StringComparison.Ordinal);
        Assert.Equal("text", (string?)JsonNode.Parse(rendered)!["messages"]![1]!["content"]![0]!["type"]);
        // An answer's thinking without a signature isn't kept.
        var answer = Conversation.FromAnswer([new TextReasoningContent("Hmm."), new TextContent("Done.")], "default")!;
        Assert.Equal(["text"], answer["content"]!.AsArray().Select(b => (string?)b!["type"]));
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
        var usage = Usage(contents);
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
