using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Aronia.Testing;

/// <summary>
/// A model for tests of the admin assistant (<c>Aronia.Assistant</c>): it answers each request with the next of its
/// <see cref="ScriptedReply"/>s, streamed in small pieces, and keeps every request it was sent. Register it as the keyed
/// <c>IChatClient</c> under a configured model's name (<c>services.AddKeyedSingleton&lt;IChatClient&gt;("default", scripted)</c>).
/// </summary>
public sealed class ScriptedChatClient : IChatClient
{
    private readonly Queue<ScriptedReply> _replies;
    private readonly List<ScriptedRequest> _requests = [];
    private readonly Lock _lock = new();

    public ScriptedChatClient(params IEnumerable<ScriptedReply> replies) => _replies = new(replies);

    /// <summary>Every request so far, in order.</summary>
    public IReadOnlyList<ScriptedRequest> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>How many replies are left.</summary>
    public int Left
    {
        get
        {
            lock (_lock)
            {
                return _replies.Count;
            }
        }
    }

    /// <summary>Adds replies to the end of the script.</summary>
    public void Enqueue(params IEnumerable<ScriptedReply> replies)
    {
        lock (_lock)
        {
            foreach (var reply in replies)
            {
                _replies.Enqueue(reply);
            }
        }
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }
        return updates.ToChatResponse();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ScriptedReply reply;
        lock (_lock)
        {
            _requests.Add(new ScriptedRequest([.. messages.Select(m => m.Clone())], options?.Clone()));
            reply = _replies.Count > 0 ? _replies.Dequeue()
                : throw new InvalidOperationException($"The script has no reply left for request {_requests.Count}.");
        }
        if (reply.Before is { } before)
        {
            await before(cancellationToken).ConfigureAwait(false);
        }
        if (reply.Fail is { } failure)
        {
            throw failure;
        }
        // The input first, as a provider reports it when the answer starts; the output with the end.
        yield return new ChatResponseUpdate(ChatRole.Assistant, reply.NoUsage ? [] : [new UsageContent(new UsageDetails
        {
            InputTokenCount = reply.Input + reply.CacheRead + reply.CacheWrite,
            CachedInputTokenCount = reply.CacheRead,
            OutputTokenCount = 0,
            AdditionalCounts = new() { ["CacheCreationInputTokens"] = reply.CacheWrite },
        })]);
        if (reply.Text is { Length: > 0 } text)
        {
            // In pieces of up to eight characters, as a model streams.
            for (var i = 0; i < text.Length; i += 8)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new ChatResponseUpdate(ChatRole.Assistant, text.Substring(i, Math.Min(8, text.Length - i)));
            }
        }
        if (reply.Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        if (reply.FailAfterText is { } cut)
        {
            throw cut;
        }
        var calls = new List<AIContent>();
        foreach (var call in reply.ToolCalls)
        {
            calls.Add(Parse(call));
        }
        if (!reply.NoUsage)
        {
            calls.Add(new UsageContent(new UsageDetails { InputTokenCount = 0, OutputTokenCount = reply.Output }));
        }
        yield return new ChatResponseUpdate(ChatRole.Assistant, calls)
        {
            FinishReason = reply.Finish ?? (reply.ToolCalls.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop),
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    /// <summary>A call's input as the built-in clients read it: input that isn't a JSON object marks the call.</summary>
    private static FunctionCallContent Parse(ScriptedToolCall call)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(call.Input);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new FunctionCallContent(call.Id, call.Name, arguments) { Exception = new InvalidDataException("The tool call's input isn't a JSON object.") };
            }
            foreach (var property in document.RootElement.EnumerateObject())
            {
                arguments[property.Name] = property.Value.Clone();
            }
        }
        catch (JsonException ex)
        {
            return new FunctionCallContent(call.Id, call.Name, arguments) { Exception = new InvalidDataException("The tool call's input isn't valid JSON.", ex) };
        }
        return new FunctionCallContent(call.Id, call.Name, arguments);
    }
}

/// <summary>A request the scripted model was sent: its messages (the system message first) and options.</summary>
public sealed record ScriptedRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)
{
    /// <summary>The names of the tools it offered.</summary>
    public IReadOnlyList<string> Tools => [.. (Options?.Tools ?? []).Select(t => t.Name)];

    /// <summary>The results of tool calls in its last message (by call id), when that message is a tool message.</summary>
    public IReadOnlyDictionary<string, string> Results => Messages.Count > 0 && Messages[^1].Role == ChatRole.Tool
        ? Messages[^1].Contents.OfType<FunctionResultContent>().ToDictionary(r => r.CallId, r => r.Result?.ToString() ?? "", StringComparer.Ordinal)
        : new Dictionary<string, string>();

    /// <summary>The text of its last user message.</summary>
    public string LastUserText => Messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
}

/// <summary>A tool call in a scripted reply: its id, the tool's name and its input as JSON text.</summary>
public sealed record ScriptedToolCall(string Id, string Name, string Input);

/// <summary>
/// One answer of the scripted model: text, tool calls and the tokens it reports (the input when it starts, the output at
/// the end). <see cref="Before"/> runs before it answers (to sign out, say); <see cref="Fail"/> makes the request fail
/// instead, <see cref="FailAfterText"/> breaks it off after the text, and <see cref="Hang"/> leaves it waiting.
/// </summary>
public sealed record ScriptedReply
{
    public string? Text { get; init; }

    public IReadOnlyList<ScriptedToolCall> ToolCalls { get; init; } = [];

    public long Input { get; init; } = 100;

    public long CacheWrite { get; init; }

    public long CacheRead { get; init; }

    public long Output { get; init; } = 20;

    /// <summary>Reports no tokens at all, as some servers do (and every stream cut off before its usage): the host then charges an estimate.</summary>
    public bool NoUsage { get; init; }

    public ChatFinishReason? Finish { get; init; }

    public Func<CancellationToken, Task>? Before { get; init; }

    public Exception? Fail { get; init; }

    /// <summary>Thrown after the text (and after the input was reported): a stream that breaks off.</summary>
    public Exception? FailAfterText { get; init; }

    /// <summary>After the text, waits until the request is cancelled (the person stopping, or a stall).</summary>
    public bool Hang { get; init; }

    /// <summary>An answer in words.</summary>
    public static ScriptedReply Say(string text) => new() { Text = text };

    /// <summary>One tool call, with <paramref name="input"/> serialized as its input (an anonymous object, say).</summary>
    public static ScriptedReply Call(string id, string name, object input, string? text = null) =>
        new() { Text = text, ToolCalls = [new ScriptedToolCall(id, name, input as string ?? JsonSerializer.Serialize(input))] };
}
