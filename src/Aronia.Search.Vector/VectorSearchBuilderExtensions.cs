using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Aronia.Hosting;
using Aronia.Postgres;
using Aronia.Query;
using Aronia.Webhooks;

namespace Aronia.Search.Vector;

public static class VectorSearchBuilderExtensions
{
    /// <summary>
    /// Adds vector and hybrid search (docs/spec/10-platform.md#search): <c>mode=semantic</c> and <c>mode=hybrid</c> on the
    /// Query API's search (REST and GraphQL), over embeddings of the published documents kept by an indexer in the worker
    /// role. Configured by <c>Aronia:Search:Vector</c> (and <paramref name="configure"/>); needs <c>UsePostgres()</c> and the
    /// pgvector extension available on the server (it is created in the system schema at startup, which needs the right to
    /// create it). The embeddings come from the host's own <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c>
    /// (Microsoft.Extensions.AI) when it registers one, else from <see cref="VectorSearchOptions.Provider"/>.
    /// </summary>
    public static AroniaBuilder AddVectorSearch(this AroniaBuilder builder, Action<VectorSearchOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.AddOptions<VectorSearchOptions>().Configure<IServiceProvider>((options, sp) =>
        {
            sp.GetService<IConfiguration>()?.GetSection(VectorSearchOptions.Section).Bind(options);
            configure?.Invoke(options);
        });
        services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<VectorSearchOptions>>().Value);
        services.TryAddSingleton<VectorState>();
        services.TryAddSingleton(sp => new VectorStore(sp.GetService<PostgresStorageOptions>()
            ?? throw new InvalidOperationException("Aronia: vector search needs Postgres with pgvector, and this host's storage is another. Use UsePostgres(connectionString), or leave out AddVectorSearch: full-text search works on every storage.")));
        services.TryAddSingleton(sp =>
        {
            var options = sp.GetRequiredService<VectorSearchOptions>();
            options.Validate();
            return EmbeddingProviders.Create(options);
        });
        services.TryAddSingleton<VectorIndexer>();
        services.TryAddSingleton<IQueryEmbedder, QueryEmbedder>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAroniaStartupTask, VectorStartup>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUnencryptedConnections, EmbeddingConnections>());
        // A provider outage makes the indexer lag: readiness says degraded, the host stays in rotation.
        services.AddSingleton(new Aronia.Events.AdvisoryConsumer(VectorIndexer.Consumer));
        services.AddHostedService<VectorIndexService>();
        return builder;
    }
}

/// <summary>The embedding provider, which gets the content's text and a key; a host that serves the site alone asks it for its searches.</summary>
internal sealed class EmbeddingConnections(VectorSearchOptions options) : IUnencryptedConnections
{
    public IEnumerable<UnencryptedConnection> Find() => UnencryptedConnection.OfUrl($"{VectorSearchOptions.Section}:Endpoint", options.Endpoint, siteOnly: true);
}
