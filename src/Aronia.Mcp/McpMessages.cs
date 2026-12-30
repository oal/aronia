using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Aronia.Json;
using Aronia.Problems;

namespace Aronia.Mcp;

/// <summary>
/// What is checked of a message to <c>/mcp</c> before the SDK reads it: that its JSON is well formed by the API's rules, and how large
/// it may be (docs/spec/08-agents.md#sessions). A session keeps
/// what its client says about itself for as long as it goes on (its name, its capabilities, the protocol version; a client may
/// say it again), so only a tool call's arguments, which no session keeps, may be large.
/// </summary>
internal static class McpMessages
{
    /// <summary>What a message may have beside a tool call's arguments: a client's icons as <c>data:</c> URLs fit in it.</summary>
    public const int MaxEnvelopeBytes = 64 * 1024;

    /// <summary>
    /// Refuses a message larger than <paramref name="most"/>, or one with more than <see cref="MaxEnvelopeBytes"/> beside a tool
    /// call's arguments. Only the caller's own session (<paramref name="own"/>) takes a larger one than that: false for one that
    /// names another, which is as good as gone. The whole message is read into memory (the SDK holds it too), and takes the memory
    /// of what has arrived, never of what was announced.
    /// </summary>
    public static async Task<bool> CheckAsync(HttpContext context, int most, bool own)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method))
        {
            return true;
        }
        var limit = own ? most : MaxEnvelopeBytes;
        // Without a session the message can only start one.
        var gone = !own && request.Headers["Mcp-Session-Id"].ToString().Length > 0;
        if (request.ContentLength > limit)
        {
            return gone ? false : throw TooLarge(limit);
        }
        // Never sized from Content-Length: the memory taken is what has arrived, whatever was announced.
        var body = new MemoryStream();
        context.Response.RegisterForDispose(body);
        var chunk = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk.AsMemory(0, 16 * 1024), context.RequestAborted).ConfigureAwait(false)) > 0)
            {
                body.Write(chunk, 0, read);
                if (body.Length > limit)
                {
                    return gone ? false : throw TooLarge(limit);
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(chunk);
        }
        if (body.Length > MaxEnvelopeBytes && body.Length - ArgumentBytes(body.GetBuffer().AsSpan(0, (int)body.Length)) > MaxEnvelopeBytes)
        {
            throw Fail.Usage(UsageReason.TooComplex, $"Only a tool call's arguments may be large: the rest of the message is over {MaxEnvelopeBytes} bytes.",
                "Send a smaller message (a shorter clientInfo, capabilities or _meta).");
        }
        body.Position = 0;
        request.Body = body;
        return true;
    }

    /// <summary>The bytes of a tool call's <c>params.arguments</c>; 0 for any other message, and for one that isn't well formed, which the SDK refuses.</summary>
    private static long ArgumentBytes(ReadOnlySpan<byte> message)
    {
        var reader = new Utf8JsonReader(message);
        var (call, bytes) = (false, 0L);
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return 0;
            }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("method"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.String || !reader.ValueTextEquals(RequestMethods.ToolsCall))
                    {
                        // Also where another method is named beside it.
                        return 0;
                    }
                    call = true;
                }
                else if (reader.ValueTextEquals("params"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartObject)
                    {
                        reader.Skip();
                        continue;
                    }
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var arguments = reader.ValueTextEquals("arguments"u8);
                        reader.Read();
                        var start = reader.TokenStartIndex;
                        reader.Skip();
                        bytes += arguments ? reader.BytesConsumed - start : 0;
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return 0;
        }
        return call ? bytes : 0;
    }

    /// <summary>
    /// What is wrong with a message that has a property twice, half a surrogate pair or bytes that aren't UTF-8 (<see cref="RequestJson"/>),
    /// which the SDK would throw on where it first reads them; null where nothing is. A tool call's arguments are left to the call,
    /// whose answer the model sees, what a client answers to the server's own requests, and what isn't a JSON object, to the SDK.
    /// </summary>
    public static MalformedMessage? Malformed(Stream body)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            body.Position = 0;
        }
        if (message is null)
        {
            return null;
        }
        JsonNode? id = null;
        var invalid = McpErrorCode.InvalidRequest;
        try
        {
            RequestJson.Check(message["id"], "id");
            id = message["id"];
            RequestJson.Check(message["method"], "method");
            if (message["method"] is not JsonValue method)
            {
                return null;
            }
            invalid = McpErrorCode.InvalidParams;
            if (message["params"] is not JsonObject parameters || !method.TryGetValue<string>(out var name) || name != RequestMethods.ToolsCall)
            {
                RequestJson.Check(message["params"], "params");
                return null;
            }
            foreach (var (parameter, value) in parameters)
            {
                if (parameter != "arguments")
                {
                    RequestJson.Check(value, "params", parameter);
                }
            }
            return null;
        }
        catch (JsonException ex)
        {
            return new MalformedMessage(id, invalid, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Of the message itself, or of a call's params: their names are read here, not in the check.
            return new MalformedMessage(id, invalid, $"The {(invalid == McpErrorCode.InvalidParams ? "object at '/params'" : "message")} has {(ex is ArgumentException ? "a property given twice" : "a property name that isn't well formed")}.");
        }
    }

    private static ProblemException TooLarge(int most) => Fail.Usage(UsageReason.TooComplex, $"The request body is larger than {most} bytes.", "Send a smaller request.");
}

/// <summary>The answer to a message that isn't well formed: a JSON-RPC error, as the SDK answers one that is refused.</summary>
internal sealed record MalformedMessage(JsonNode? Id, McpErrorCode Code, string Message)
{
    public async Task WriteAsync(HttpContext context)
    {
        // A notification has no answer: the transport's status says it wasn't taken.
        context.Response.StatusCode = Id is null ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = Id?.DeepClone(), ["error"] = new JsonObject { ["code"] = (int)Code, ["message"] = Message },
        }.ToJsonString(), context.RequestAborted).ConfigureAwait(false);
    }
}
