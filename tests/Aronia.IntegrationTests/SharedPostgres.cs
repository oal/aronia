using Aronia.Testing;

[assembly: AssemblyFixture(typeof(Aronia.IntegrationTests.SharedPostgres))]

namespace Aronia.IntegrationTests;

/// <summary>Stops the shared Postgres container when the test run ends.</summary>
public sealed class SharedPostgres : IAsyncDisposable
{
    public async ValueTask DisposeAsync() => await AroniaPostgres.DisposeSharedAsync();
}
