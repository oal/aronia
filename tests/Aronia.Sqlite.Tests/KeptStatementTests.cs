using System.Text.Json;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>A statement a connection keeps is compiled once, whatever values are bound to it.</summary>
public sealed class KeptStatementTests
{
    /// <summary>SQLite's SQLITE_STMTSTATUS_REPREPARE, which the driver's package has no name for.</summary>
    private const int Reprepared = 5;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A parameter compared with a column that partial indexes name makes SQLite plan by the parameter's value, and so compile the
    /// statement again each time one is bound. Finding a route runs on every page, and did.
    /// </summary>
    [Fact]
    public async Task Finding_a_route_compiles_its_statement_once()
    {
        await using var host = await SqliteHost.StartAsync();
        await host.PageAsync("kept");
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        foreach (var kind in new[] { RouteRow.Canonical, RouteRow.Fallback, RouteRow.Canonical, RouteRow.Canonical })
        {
            var routes = session.Db.List(SqliteContentStore.HoldersSql, SqliteContentStore.MapRoute, Sql.Text("main"), Sql.Text("en"), Sql.Text("/kept"), Sql.Text(kind), Sql.TextArray(["/", "/kept"]));
            Assert.Equal(kind == RouteRow.Canonical ? 1 : 0, routes.Count);
        }
        Assert.Equal(0, ManyPagesTests.Count(session.Db, Reprepared)[SqliteContentStore.HoldersSql]);
    }

    [Fact]
    public void Ids_are_bound_as_a_json_array()
    {
        foreach (var count in new[] { 0, 1, 2, 50 })
        {
            var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            Assert.Equal(JsonSerializer.Serialize(ids), Sql.UuidArray(ids).Value);
            Assert.Equal(JsonSerializer.Serialize(ids), Sql.UuidArray(ids.Select(id => id)).Value);
        }
    }
}
