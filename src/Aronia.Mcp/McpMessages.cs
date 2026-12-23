using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using Aronia.Problems;

namespace Aronia.Mcp;

/// <summary>
/// How large a message to <c>/mcp</c> may be, checked before the SDK reads it (docs/spec/08-agents.md#sessions). A session keeps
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
    /// names another, which is as good as gone. The body is read into memory only where its size doesn't already say it is
    /// small, and takes the memory of what has arrived, never of what was announced.
    /// </summary>
    public static async Task<bool> CheckAsync(HttpContext context, int most, bool own)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method) || request.ContentLength <= MaxEnvelopeBytes)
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
        var body = new MemoryStream();
        context.Response.RegisterForDispose(body);
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, context.RequestAborted).ConfigureAwait(false)) > 0)
        {
            body.Write(chunk, 0, read);
            if (body.Length > limit)
            {
                return gone ? false : throw TooLarge(limit);
            }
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

    private static ProblemException TooLarge(int most) => Fail.Usage(UsageReason.TooComplex, $"The request body is larger than {most} bytes.", "Send a smaller request.");
}
