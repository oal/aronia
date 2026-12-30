using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Aronia.Json;
using Aronia.Problems;

namespace Aronia.AspNetCore;

/// <summary>Writes a problem as RFC 9457 <c>application/problem+json</c>, extended with code, reason, hint and fix.</summary>
public static class ProblemWriter
{
    public const string TypeBase = "urn:aronia:problem:";

    public static async Task WriteAsync(HttpContext context, Problem problem)
    {
        var response = context.Response;
        response.StatusCode = problem.Status;
        response.ContentType = "application/problem+json; charset=utf-8";
        response.Headers.CacheControl = "no-store";
        if (problem.Code == ProblemCode.Unavailable && problem.Reason is "schemaAhead" or "schemaPending" && response.Headers.RetryAfter.Count == 0)
        {
            // Until a deploy or a schema plan is done; the host looks for another applied model this often.
            response.Headers.RetryAfter = "10";
        }
        else if (Fail.IsBusy(problem) && response.Headers.RetryAfter.Count == 0)
        {
            // What holds a write up this long (a plan, a large publish, an operation over very many entries) takes seconds to a minute.
            response.Headers.RetryAfter = "5";
        }

        await using var writer = new Utf8JsonWriter(response.BodyWriter, AroniaJson.WriterOptions);
        Write(writer, problem, Activity.Current?.Id ?? context.TraceIdentifier);
        writer.Flush();
        await response.BodyWriter.FlushAsync(context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>A problem as the JSON object a response carries; without <paramref name="traceId"/> (a batch's sub-query) it has none, so equal batches answer alike.</summary>
    public static System.Text.Json.Nodes.JsonObject ToJson(Problem problem, string? traceId = null)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, AroniaJson.WriterOptions))
        {
            Write(writer, problem, traceId);
        }
        return System.Text.Json.Nodes.JsonNode.Parse(buffer.WrittenSpan)!.AsObject();
    }

    private static void Write(Utf8JsonWriter writer, Problem problem, string? traceId)
    {
        writer.WriteStartObject();
        writer.WriteString("type", TypeBase + problem.Code.WireName());
        writer.WriteString("title", problem.Title);
        writer.WriteNumber("status", problem.Status);
        writer.WriteString("code", problem.Code.WireName());
        WriteNullableString(writer, "reason", problem.Reason);
        WriteNullableString(writer, "detail", problem.Detail);
        WriteNullableString(writer, "hint", problem.Hint);
        writer.WritePropertyName("fix");
        if (problem.Fix is { } fix)
        {
            writer.WriteStartObject();
            writer.WriteString("operation", fix.Operation);
            writer.WritePropertyName("input");
            JsonSerializer.Serialize(writer, fix.Input, AroniaJson.Context.JsonObject);
            writer.WriteEndObject();
        }
        else
        {
            writer.WriteNullValue();
        }
        writer.WriteStartArray("errors");
        foreach (var error in problem.Errors)
        {
            writer.WriteStartObject();
            writer.WriteString("pointer", error.Pointer);
            writer.WriteString("code", error.Code);
            writer.WriteString("message", error.Message);
            if (error.Detail is { } detail)
            {
                writer.WriteString("detail", detail);
            }
            if (error.Hint is { } hint)
            {
                writer.WriteString("hint", hint);
            }
            if (error.Title is { } title)
            {
                writer.WriteStartObject("title");
                writer.WriteString("en", title.En);
                writer.WriteString("nb", title.Nb);
                writer.WriteEndObject();
            }
            if (error.Entry is { } entry)
            {
                writer.WriteString("entry", entry);
            }
            if (error.Locale is { } locale)
            {
                writer.WriteString("locale", locale);
            }
            if (error.Target is { } target)
            {
                writer.WriteString("target", target);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        foreach (var (key, value) in problem.Extensions ?? [])
        {
            writer.WritePropertyName(key);
            JsonSerializer.Serialize(writer, value, AroniaJson.Context.JsonNode!);
        }
        if (traceId is not null)
        {
            writer.WriteString("traceId", traceId);
        }
        writer.WriteEndObject();
    }

    private static void WriteNullableString(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }
}
