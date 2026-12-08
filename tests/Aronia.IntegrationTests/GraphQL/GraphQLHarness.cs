using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.GraphQL;
using Aronia.Query;
using Aronia.Testing;

namespace Aronia.IntegrationTests.GraphQL;

/// <summary>Runs GraphQL in process on a test host's query engine, as the published (anonymous) reader.</summary>
internal sealed class GraphQLHarness(AroniaTestHost host)
{
    public QueryEngine Engine { get; } = host.Services.GetRequiredService<QueryEngine>();

    public GraphQLExecutor Executor => _executor ??= new GraphQLExecutor(Engine, host.Clock, new GraphQLOptions { Introspection = true });

    private GraphQLExecutor? _executor;

    public ReadScope Scope(string? site = null) => new(ReadSource.Published, Engine.Schema.FindSite(site ?? "main")!, Reader.Anonymous);

    public async Task<JsonObject> RunAsync(string query, JsonObject? variables = null, string? operation = null) =>
        (await Executor.ExecuteAsync(new GraphQLRequest(query, operation, variables), site => ValueTask.FromResult(Scope(site)), TestContext.Current.CancellationToken)).Body;
}
