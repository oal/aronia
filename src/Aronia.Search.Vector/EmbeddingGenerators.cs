using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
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
        var inputs = values.ToList();
        if (inputs.Count == 0)
        {
            return [];
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, Path)) { Content = new StringContent(Body(inputs).ToJsonString(), Encoding.UTF8, "application/json") };
        if (apiKey is { Length: > 0 })
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            // The status and the start of the provider's message; never the request (it carries the key in a header only).
            throw new HttpRequestException($"The embedding provider ({provider}) answered {(int)response.StatusCode}: {(text.Length > 200 ? text[..200] : text)}", null, response.StatusCode);
        }
        var vectors = Read(JsonNode.Parse(text) as JsonObject ?? throw new InvalidOperationException($"The embedding provider ({provider}) didn't answer a JSON object."));
        if (vectors.Count != inputs.Count)
        {
            throw new InvalidOperationException($"The embedding provider ({provider}) answered {vectors.Count} embeddings for {inputs.Count} texts.");
        }
        return new GeneratedEmbeddings<Embedding<float>>(vectors.Select(v => new Embedding<float>(v) { ModelId = model }));
    }

    /// <summary>The request path, relative to the endpoint.</summary>
    protected abstract string Path { get; }

    protected abstract JsonObject Body(IReadOnlyList<string> inputs);

    protected abstract IReadOnlyList<float[]> Read(JsonObject response);

    protected static float[] Vector(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(v => v?.GetValue<float>() ?? throw new InvalidOperationException("An embedding holds a null."))]
            : throw new InvalidOperationException("An embedding isn't an array of numbers.");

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

    protected override JsonObject Body(IReadOnlyList<string> inputs)
    {
        var body = new JsonObject { ["model"] = Model, ["input"] = new JsonArray([.. inputs.Select(i => (JsonNode)i)]), ["encoding_format"] = "float" };
        if (Dimensions is { } d)
        {
            body["dimensions"] = d;
        }
        return body;
    }

    protected override IReadOnlyList<float[]> Read(JsonObject response) =>
        [.. (response["data"] as JsonArray ?? throw new InvalidOperationException("The embedding provider's answer has no data."))
            .OfType<JsonObject>().OrderBy(d => (int?)d["index"] ?? 0).Select(d => Vector(d["embedding"]))];
}

/// <summary>Ollama's <c>POST {endpoint}/api/embed</c>: <c>{ model, input, dimensions }</c> → <c>{ embeddings: [[…]] }</c>.</summary>
public sealed class OllamaEmbeddingGenerator(HttpClient http, Uri endpoint, string model, int? dimensions, string? apiKey)
    : HttpEmbeddingGenerator(http, endpoint, model, dimensions, apiKey, "ollama")
{
    protected override string Path => "api/embed";

    protected override JsonObject Body(IReadOnlyList<string> inputs)
    {
        var body = new JsonObject { ["model"] = Model, ["input"] = new JsonArray([.. inputs.Select(i => (JsonNode)i)]) };
        if (Dimensions is { } d)
        {
            body["dimensions"] = d;
        }
        return body;
    }

    protected override IReadOnlyList<float[]> Read(JsonObject response) =>
        [.. (response["embeddings"] as JsonArray ?? throw new InvalidOperationException("Ollama's answer has no embeddings.")).Select(Vector)];
}
