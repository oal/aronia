namespace Aronia.Search.Vector;

/// <summary>
/// Vector search settings (<c>Aronia:Search:Vector</c>, docs/spec/10-platform.md#search): the embedding provider, the
/// model and its dimensions (checked at startup; a change rebuilds the index), how text is chunked, and how fast the
/// indexer may call the provider.
/// </summary>
public sealed class VectorSearchOptions
{
    public const string Section = "Aronia:Search:Vector";

    /// <summary>
    /// <c>openai</c> (an OpenAI-compatible <c>/embeddings</c> endpoint: OpenAI, Azure OpenAI's v1 API, Ollama's <c>/v1</c>,
    /// vLLM, LM Studio and others) or <c>ollama</c> (Ollama's <c>/api/embed</c>). Ignored when the host registers its own
    /// <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c> (Microsoft.Extensions.AI).
    /// </summary>
    public string Provider { get; set; } = "openai";

    /// <summary>The provider's base URL (<c>https://api.openai.com/v1</c> for <c>openai</c>, <c>http://localhost:11434</c> for <c>ollama</c> when unset).</summary>
    public string? Endpoint { get; set; }

    /// <summary>The provider's API key, sent as a bearer token; never logged.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The embedding model (<c>text-embedding-3-small</c>, <c>nomic-embed-text</c>, …). Required.</summary>
    public string? Model { get; set; }

    /// <summary>The embeddings' dimensions (1 to 2000, the HNSW index's limit). Required; asked of providers that can shorten embeddings.</summary>
    public int? Dimensions { get; set; }

    /// <summary>Let the provider be on a private network or loopback even when its endpoint names a public host (a loopback or private IP literal, or <c>localhost</c>, always may).</summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>Texts per embedding request (default 64).</summary>
    public int BatchSize { get; set; } = 64;

    /// <summary>The most requests the indexer sends the provider a minute (default 300; 0 is no limit). Query embeddings have their own budget (<see cref="MaxQueryEmbeddingsPerMinute"/>).</summary>
    public int MaxRequestsPerMinute { get; set; } = 300;

    /// <summary>A chunk's length in characters (default 1500): long rich text is embedded in chunks, a document ranking by its nearest one.</summary>
    public int ChunkCharacters { get; set; } = 1500;

    /// <summary>How many characters of a chunk the next one repeats when a paragraph is cut (default 200).</summary>
    public int ChunkOverlap { get; set; } = 200;

    /// <summary>The most chunks one document is embedded in (default 64); text past them isn't embedded (full text still finds it).</summary>
    public int MaxChunksPerDocument { get; set; } = 64;

    /// <summary>The most documents a vector search ranks (default 200).</summary>
    public int Candidates { get; set; } = 200;

    /// <summary>How often the indexer looks for events when nothing wakes it (default 5 seconds).</summary>
    public TimeSpan IndexInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a provider request may take (default a minute).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The query embeddings kept in memory (default 1024, least recently used out first), so a repeated search doesn't ask the provider again.</summary>
    public int QueryCacheSize { get; set; } = 1024;

    /// <summary>
    /// The most provider calls this replica makes for search queries a minute (default 120; 0 is no limit), apart from the
    /// indexer's <see cref="MaxRequestsPerMinute"/>: past it a vector search ranks by full text. The two together are what
    /// the replica may ask of the provider (they share its key).
    /// </summary>
    public int MaxQueryEmbeddingsPerMinute { get; set; } = 120;

    /// <summary>The most provider calls for search queries at once on this replica (default 4); a search finding none free ranks by full text.</summary>
    public int MaxConcurrentQueryEmbeddings { get; set; } = 4;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Model))
        {
            throw new InvalidOperationException("Aronia:Search:Vector:Model is required: the embedding model (text-embedding-3-small, nomic-embed-text, …).");
        }
        if (Dimensions is not (>= 1 and <= 2000))
        {
            throw new InvalidOperationException("Aronia:Search:Vector:Dimensions is required: the model's embedding dimensions, 1 to 2000 (the HNSW index's limit).");
        }
        if (BatchSize < 1 || ChunkCharacters < 100 || ChunkOverlap < 0 || ChunkOverlap >= ChunkCharacters || MaxChunksPerDocument < 1 || Candidates < 1 || QueryCacheSize < 1
            || MaxQueryEmbeddingsPerMinute < 0 || MaxConcurrentQueryEmbeddings < 1)
        {
            throw new InvalidOperationException("Aronia:Search:Vector has an invalid BatchSize, ChunkCharacters (at least 100), ChunkOverlap (less than a chunk), MaxChunksPerDocument, Candidates, QueryCacheSize, MaxQueryEmbeddingsPerMinute or MaxConcurrentQueryEmbeddings.");
        }
    }
}
