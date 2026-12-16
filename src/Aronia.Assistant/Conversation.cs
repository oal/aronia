using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Aronia.Problems;

namespace Aronia.Assistant;

/// <summary>
/// A conversation as the host returns it and the admin sends it back (docs/spec/08-agents.md#a-turn): the same for every
/// protocol, so a model's own clients render it the same way each time (append only, byte for byte). Messages are
/// <c>{ role, content: [blocks] }</c>; an assistant message names its <c>model</c>.
/// <list type="bullet">
/// <item><c>user</c>: <c>text</c> blocks (the turn's context, then the person's message).</item>
/// <item><c>assistant</c>: <c>text</c>, <c>thinking</c> (<c>text</c>, <c>signature</c>), <c>redactedThinking</c> (<c>data</c>)
/// and <c>toolCall</c> (<c>id</c>, <c>name</c>, <c>input</c>) blocks, passed back unchanged.</item>
/// <item><c>tool</c>: <c>toolResult</c> blocks (<c>toolCall</c>, <c>content</c>), answering the assistant message before it.</item>
/// </list>
/// The host checks the shape and trusts nothing else in it: it is the model's context, never a grant.
/// </summary>
internal static class Conversation
{
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string Tool = "tool";

    /// <summary>The additional count key the built-in clients put cache writes under (<see cref="UsageDetails.AdditionalCounts"/>).</summary>
    public const string CacheWriteCount = "CacheCreationInputTokens";

    /// <summary>What a valid conversation leaves open: the tool calls of its last assistant message that have no result yet.</summary>
    public sealed record Pending(IReadOnlyList<JsonObject> Calls);

    /// <summary>
    /// Checks the shape (alternating turns, every tool call answered but the last message's, only the roles and blocks
    /// there are) and that every assistant message was made with <paramref name="model"/>. Returns the calls still to answer.
    /// </summary>
    public static Pending Check(JsonArray messages, string model)
    {
        string? previous = null;
        List<JsonObject> open = [];
        for (var i = 0; i < messages.Count; i++)
        {
            var pointer = $"/messages/{i}";
            if (messages[i] is not JsonObject message || message["content"] is not JsonArray content || content.Count == 0)
            {
                throw Bad(pointer, "A message is an object with a non-empty content array.");
            }
            var role = Text(message["role"]);
            if (open.Count > 0 && role != Tool)
            {
                throw Bad(pointer, "Every tool call is answered by a tool message right after its assistant message.");
            }
            switch (role)
            {
                case User:
                    if (previous is User)
                    {
                        throw Bad(pointer, "Two user messages follow each other.");
                    }
                    foreach (var (block, j) in content.Select((b, j) => (b, j)))
                    {
                        RequireText(block, $"{pointer}/content/{j}");
                    }
                    break;
                case Assistant:
                    if (previous is not (User or Tool))
                    {
                        throw Bad(pointer, "An assistant message follows a user or tool message.");
                    }
                    if (Text(message["model"]) is not { } made)
                    {
                        throw Bad($"{pointer}/model", "An assistant message names the model it was made with.");
                    }
                    if (made != model)
                    {
                        throw Fail.Usage(UsageReason.ModelChanged, $"The conversation was made with the model '{made}', not '{model}'.",
                            "Send the model the conversation started with, or start a new conversation.");
                    }
                    foreach (var (block, j) in content.Select((b, j) => (b, j)))
                    {
                        var at = $"{pointer}/content/{j}";
                        switch (block is JsonObject b ? Text(b["type"]) : null)
                        {
                            case "text":
                                RequireText(block, at);
                                break;
                            case "thinking":
                                if (Text(block!["text"]) is null || Text(block["signature"]) is not { Length: > 0 })
                                {
                                    throw Bad(at, "A thinking block has text and a signature.");
                                }
                                break;
                            case "redactedThinking":
                                if (Text(block!["data"]) is null)
                                {
                                    throw Bad(at, "A redactedThinking block has data.");
                                }
                                break;
                            case "toolCall":
                                if (Text(block!["id"]) is not { Length: > 0 } || Text(block["name"]) is not { Length: > 0 } || block["input"] is not JsonObject)
                                {
                                    throw Bad(at, "A toolCall block has an id, a name and an input object.");
                                }
                                if (open.Any(c => Text(c["id"]) == Text(block["id"])))
                                {
                                    throw Bad(at, "Two tool calls have the same id.");
                                }
                                open.Add(block.AsObject());
                                break;
                            default:
                                throw Bad(at, "An assistant message holds text, thinking, redactedThinking and toolCall blocks.");
                        }
                    }
                    break;
                case Tool:
                    if (previous is not Assistant || open.Count == 0)
                    {
                        throw Bad(pointer, "A tool message answers the tool calls of the assistant message before it.");
                    }
                    foreach (var (block, j) in content.Select((b, j) => (b, j)))
                    {
                        var at = $"{pointer}/content/{j}";
                        if (block is not JsonObject result || Text(result["type"]) != "toolResult" || Text(result["content"]) is null)
                        {
                            throw Bad(at, "A tool message holds toolResult blocks with string content.");
                        }
                        if (open.Count == 0 || Text(result["toolCall"]) != Text(open[0]["id"]))
                        {
                            throw Bad(at, "Tool results answer their calls in order.");
                        }
                        open.RemoveAt(0);
                    }
                    if (open.Count > 0 && i != messages.Count - 1)
                    {
                        throw Bad(pointer, "Every tool call is answered.");
                    }
                    break;
                default:
                    throw Bad($"{pointer}/role", "A message's role is user, assistant or tool.");
            }
            previous = role;
        }
        return new Pending(open);
    }

    private static void RequireText(JsonNode? block, string pointer)
    {
        if (block is not JsonObject b || Text(b["type"]) != "text" || Text(b["text"]) is null)
        {
            throw Bad(pointer, "Expected a text block with text.");
        }
    }

    private static ProblemException Bad(string pointer, string message) =>
        Fail.Usage(UsageReason.BadInput, $"The conversation isn't one the host returned: {message}", "Send the messages back as the host returned them.",
            [new ProblemError(pointer, "badInput", message)]);

    public static string? Text(JsonNode? node)
    {
        try
        {
            return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        }
        catch (InvalidOperationException)
        {
            // JSON may carry half a surrogate pair (\ud83d), which is no text.
            return null;
        }
    }

    /// <summary>Whether every string in it can be read: JSON may carry half a surrogate pair, which nothing after the host takes.</summary>
    public static bool IsReadable(JsonNode? node)
    {
        try
        {
            return node switch
            {
                JsonObject obj => obj.All(p => IsReadable(p.Value)),
                JsonArray array => array.All(IsReadable),
                JsonValue value when value.GetValueKind() == JsonValueKind.String => value.TryGetValue<string>(out _),
                _ => true,
            };
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// JSON for the model: text as it is (non-ASCII unescaped, so a word isn't six characters a letter). It is read by a
    /// model and carried as a string inside other JSON, never embedded in HTML; quotes and control characters are escaped.
    /// </summary>
    public static readonly JsonSerializerOptions ModelJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = AssistantJsonContext.Default };

    /// <summary>How many characters a token is taken for, where nobody counted.</summary>
    public const int CharactersPerToken = 4;

    /// <summary>A rough token count (four characters a token) of what a conversation sends.</summary>
    public static long EstimateTokens(JsonArray messages) => messages.ToJsonString(ModelJson).Length / CharactersPerToken;

    /// <summary>An id for a tool call the provider gave none (or one its answer used already): unlike any other, since answers are found by it.</summary>
    public static string NewCallId() => "call_" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// What a conversation says, hashed whatever the browser's JSON did to it (the order of keys, how a number is written):
    /// the same for the conversation as the host returned it and as it comes back.
    /// </summary>
    public static string Fingerprint(IEnumerable<JsonNode?> messages)
    {
        var text = new System.Text.StringBuilder();
        foreach (var message in messages)
        {
            Canonical(message, text);
            text.Append('\n');
        }
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>Whether two blocks say the same (<see cref="Fingerprint"/>'s rule).</summary>
    public static bool Same(JsonNode? one, JsonNode? other) => Fingerprint([one]) == Fingerprint([other]);

    private static void Canonical(JsonNode? node, System.Text.StringBuilder text)
    {
        switch (node)
        {
            case null:
                text.Append("null");
                break;
            case JsonObject obj:
                text.Append('{');
                foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    text.Append(JsonSerializer.Serialize(key, AssistantJsonContext.Default.String)).Append(':');
                    Canonical(value, text);
                    text.Append(',');
                }
                text.Append('}');
                break;
            case JsonArray array:
                text.Append('[');
                foreach (var item in array)
                {
                    Canonical(item, text);
                    text.Append(',');
                }
                text.Append(']');
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.Number:
                // As a browser reads it: a double.
                text.Append(double.Parse(value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)
                    .ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                break;
            case JsonValue value when value.TryGetValue<string>(out var s):
                text.Append(JsonSerializer.Serialize(s, AssistantJsonContext.Default.String));
                break;
            default:
                text.Append(node.ToJsonString());
                break;
        }
    }

    /// <summary>A text block.</summary>
    public static JsonObject TextBlock(string text) => new() { ["type"] = "text", ["text"] = text };

    /// <summary>A tool result block.</summary>
    public static JsonObject ResultBlock(string toolCall, string content) => new() { ["type"] = "toolResult", ["toolCall"] = toolCall, ["content"] = content };

    /// <summary>The conversation as Microsoft.Extensions.AI messages.</summary>
    public static List<ChatMessage> ToChat(JsonArray messages) => [.. messages.Select(m => ToChat(m!.AsObject()))];

    private static ChatMessage ToChat(JsonObject message)
    {
        var blocks = message["content"]!.AsArray().Select(b => b!.AsObject()).ToList();
        return Text(message["role"]) switch
        {
            User => new ChatMessage(ChatRole.User, [.. blocks.Select(b => (AIContent)new TextContent(Text(b["text"])))]),
            Tool => new ChatMessage(ChatRole.Tool, [.. blocks.Select(b => (AIContent)new FunctionResultContent(Text(b["toolCall"])!, Text(b["content"])))]),
            _ => new ChatMessage(ChatRole.Assistant, [.. blocks.Select(AssistantContent)]),
        };
    }

    private static AIContent AssistantContent(JsonObject block) => Text(block["type"]) switch
    {
        "thinking" => new TextReasoningContent(Text(block["text"])) { ProtectedData = Text(block["signature"]) },
        "redactedThinking" => new TextReasoningContent("") { ProtectedData = Text(block["data"]), AdditionalProperties = new() { [RedactedKey] = true } },
        "toolCall" => new FunctionCallContent(Text(block["id"])!, Text(block["name"])!, Arguments(block["input"]!.AsObject())),
        _ => new TextContent(Text(block["text"])),
    };

    /// <summary>Marks a reasoning content that stands for a redacted thinking block (its data in <see cref="TextReasoningContent.ProtectedData"/>).</summary>
    public const string RedactedKey = "aronia.redacted";

    /// <summary>On a toolCall block: why its input didn't parse (the loop answers it with that instead of running it).</summary>
    public const string InputError = "inputError";

    /// <summary>A tool call's input as arguments, in its order, each value a <see cref="JsonElement"/> (written back as it came).</summary>
    public static Dictionary<string, object?> Arguments(JsonObject input)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in input)
        {
            arguments[key] = value is null ? null : JsonSerializer.SerializeToElement(value, AssistantJsonContext.Default.JsonNode);
        }
        return arguments;
    }

    /// <summary>Arguments as a JSON object (a host's own client may give other values than <see cref="JsonElement"/>).</summary>
    public static JsonObject Input(IDictionary<string, object?>? arguments)
    {
        var input = new JsonObject();
        foreach (var (key, value) in arguments ?? new Dictionary<string, object?>())
        {
            input[key] = value switch
            {
                null => null,
                JsonElement element => JsonNode.Parse(element.GetRawText()),
                JsonNode node => node.DeepClone(),
                string text => text,
                bool flag => flag,
                long number => number,
                int number => number,
                double number => number,
                _ => JsonNode.Parse(JsonSerializer.Serialize(value.ToString(), AssistantJsonContext.Default.String)),
            };
        }
        return input;
    }

    /// <summary>
    /// A model's answer as an assistant message: consecutive text pieces joined into one block, the other contents one block
    /// each, in order. Null when the answer holds nothing to keep.
    /// </summary>
    public static JsonObject? FromAnswer(IEnumerable<AIContent> contents, string model)
    {
        var blocks = new JsonArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        System.Text.StringBuilder? text = null;
        void Flush()
        {
            if (text is { Length: > 0 })
            {
                blocks.Add((JsonNode)TextBlock(text.ToString()));
            }
            text = null;
        }
        foreach (var content in contents)
        {
            switch (content)
            {
                case TextContent piece:
                    (text ??= new()).Append(piece.Text);
                    break;
                case TextReasoningContent reasoning:
                    Flush();
                    if (reasoning.AdditionalProperties?.ContainsKey(RedactedKey) == true)
                    {
                        blocks.Add((JsonNode)new JsonObject { ["type"] = "redactedThinking", ["data"] = reasoning.ProtectedData ?? "" });
                    }
                    else if (reasoning.ProtectedData is { Length: > 0 } signature)
                    {
                        // Thinking without a signature can't be sent back (the provider would refuse it): it is left out.
                        blocks.Add((JsonNode)new JsonObject { ["type"] = "thinking", ["text"] = reasoning.Text, ["signature"] = signature });
                    }
                    break;
                case FunctionCallContent call:
                    Flush();
                    // A call without an id or a name, or with an id the answer used already, would make the conversation one
                    // the host itself refuses next time.
                    var id = call.CallId is { Length: > 0 } given && ids.Add(given) ? given : NewCallId();
                    var made = new JsonObject { ["type"] = "toolCall", ["id"] = id, ["name"] = call.Name is { Length: > 0 } name ? name : "unknown", ["input"] = Input(call.Arguments) };
                    if (call.Exception is { } bad)
                    {
                        // The model's input didn't parse: the call is kept (the provider needs it answered) and answered with the error.
                        made[InputError] = bad.Message;
                    }
                    blocks.Add((JsonNode)made);
                    break;
            }
        }
        Flush();
        return blocks.Count == 0 ? null : new JsonObject { ["role"] = Assistant, ["model"] = model, ["content"] = blocks };
    }
}
