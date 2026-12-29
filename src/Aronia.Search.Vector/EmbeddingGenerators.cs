using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Aronia.Webhooks;

namespace Aronia.Search.Vector;

/// <summary>
/// The embedding providers built in, as Microsoft.Extensions.AI generators over plain HTTP (no vendor SDK): an
/// OpenAI-compatible <c>/embeddings</c> endpoint and Ollama's <c>/api/embed</c>. Connections go through
/// <see cref="SafeHttp"/>: a provider on a private network or loopback only when its endpoint says so (an IP literal or
/// <c>localhost</c>) or <see cref="VectorSearchOptions.AllowPrivateNetworks"/> is set. The API key goes in the
/// <c>Authorization</c> header only, never in an exception or a log.
/// </summary>
public static class EmbeddingProviders
{
    public static IEmbeddingGenerator<string, Embedding<float>> Create(VectorSearchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var ollama = string.Equals(options.Provider, "ollama", StringComparison.OrdinalIgnoreCase);
        if (!ollama && !string.Equals(options.Provider, "openai", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Aronia:Search:Vector:Provider is openai or ollama, not '{options.Provider}' (or register an IEmbeddingGenerator<string, Embedding<float>>).");
        }
        var endpoint = new Uri((options.Endpoint is { Length: > 0 } configured ? configured : ollama ? "http://localhost:11434" : "https://api.openai.com/v1").TrimEnd('/') + "/");
        var allowPrivate = options.AllowPrivateNetworks || endpoint.IsLoopback
            || (IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var address) && !SafeHttp.IsPublic(address));
        var http = new HttpClient(SafeHttp.CreateHandler(allowPrivate, TimeSpan.FromSeconds(10))) { Timeout = options.RequestTimeout };
        return ollama
            ? new OllamaEmbeddingGenerator(http, endpoint, options.Model!, options.Dimensions, options.ApiKey)
            : new OpenAICompatibleEmbeddingGenerator(http, endpoint, options.Model!, options.Dimensions, options.ApiKey);
    }
}

/// <summary>Shared HTTP plumbing of the built-in generators.</summary>
public abstract class HttpEmbeddingGenerator(HttpClient http, Uri endpoint, string model, int? dimensions, string? apiKey, string provider)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    private readonly EmbeddingGeneratorMetadata _metadata = new(provider, endpoint, model, dimensions);

    protected string Model => model;

    protected int? Dimensions => dimensions;

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values as IReadOnlyList<string> ?? values.ToList();
        var expected = inputs.Count;
        if (expected == 0)
        {
            return [];
        }
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteBody(writer, inputs);
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, Path))
        {
            Content = new ReadOnlyMemoryContent(buffer.WrittenMemory),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        if (apiKey is { Length: > 0 })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // The status and the start of the provider's message; never the request (it carries the key in a header only).
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException($"The embedding provider ({provider}) answered {(int)response.StatusCode}: {(text.Length > 200 ? text[..200] : text)}", null, response.StatusCode);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"The embedding provider ({provider}) didn't answer a JSON object.");
        }
        var vectors = Read(document.RootElement);
        if (vectors.Count != expected)
        {
            throw new InvalidOperationException($"The embedding provider ({provider}) answered {vectors.Count} embeddings for {expected} texts.");
        }
        return new GeneratedEmbeddings<Embedding<float>>(vectors.Select(v => new Embedding<float>(v) { ModelId = model }));
    }

    /// <summary>The request path, relative to the endpoint.</summary>
    protected abstract string Path { get; }

    protected abstract void WriteBody(Utf8JsonWriter writer, IReadOnlyList<string> inputs);

    protected abstract IReadOnlyList<float[]> Read(JsonElement response);

    protected static float[] Vector(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("An embedding isn't an array of numbers.");
        }
        var vector = new float[element.GetArrayLength()];
        var i = 0;
        foreach (var value in element.EnumerateArray())
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                throw new InvalidOperationException("An embedding holds a null.");
            }
            vector[i++] = value.GetSingle();
        }
        return vector;
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is not null ? null
            : serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata
            : serviceType.IsInstanceOfType(this) ? this
            : null;
    }

    public void Dispose()
    {
        http.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>An OpenAI-compatible <c>POST {endpoint}/embeddings</c>: <c>{ model, input, dimensions, encoding_format: float }</c> → <c>{ data: [{ index, embedding }] }</c>.</summary>
public sealed class OpenAICompatibleEmbeddingGenerator(HttpClient http, Uri endpoint, string model, int? dimensions, string? apiKey)
    : HttpEmbeddingGenerator(http, endpoint, model, dimensions, apiKey, "openai")
{
    protected override string Path => "embeddings";

    protected override void WriteBody(Utf8JsonWriter writer, IReadOnlyList<string> inputs)
    {
        writer.WriteStartObject();
        writer.WriteString("model", Model);
        writer.WriteStartArray("input");
        foreach (var input in inputs)
        {
            writer.WriteStringValue(input);
        }
        writer.WriteEndArray();
        writer.WriteString("encoding_format", "float");
        if (Dimensions is { } d)
        {
            writer.WriteNumber("dimensions", d);
        }
        writer.WriteEndObject();
    }

    protected override IReadOnlyList<float[]> Read(JsonElement response)
    {
        if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("The embedding provider's answer has no data.");
        }
        var items = new List<(int Index, JsonElement Embedding)>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var index = item.TryGetProperty("index", out var value) && value.ValueKind != JsonValueKind.Null ? value.GetInt32() : 0;
            items.Add((index, item.TryGetProperty("embedding", out var embedding) ? embedding : default));
        }
        return [.. items.OrderBy(i => i.Index).Select(i => Vector(i.Embedding))];
    }
}

/// <summary>Ollama's <c>POST {endpoint}/api/embed</c>: <c>{ model, input, dimensions }</c> → <c>{ embeddings: [[…]] }</c>.</summary>
public sealed class OllamaEmbeddingGenerator(HttpClient http, Uri endpoint, string model, int? dimensions, string? apiKey)
    : HttpEmbeddingGenerator(http, endpoint, model, dimensions, apiKey, "ollama")
{
    protected override string Path => "api/embed";

    protected override void WriteBody(Utf8JsonWriter writer, IReadOnlyList<string> inputs)
    {
        writer.WriteStartObject();
        writer.WriteString("model", Model);
        writer.WriteStartArray("input");
        foreach (var input in inputs)
        {
            writer.WriteStringValue(input);
        }
        writer.WriteEndArray();
        if (Dimensions is { } d)
        {
            writer.WriteNumber("dimensions", d);
        }
        writer.WriteEndObject();
    }

    protected override IReadOnlyList<float[]> Read(JsonElement response)
    {
        if (!response.TryGetProperty("embeddings", out var embeddings) || embeddings.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Ollama's answer has no embeddings.");
        }
        return [.. embeddings.EnumerateArray().Select(Vector)];
    }
}
