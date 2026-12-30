using System.Text.Json.Nodes;
using Aronia.Json;
using Microsoft.Data.Sqlite;

namespace Aronia.Sqlite.Tests;

/// <summary>The visibility rule in SQLite: the same answers as the Postgres function and the old JsonNode reader.</summary>
public sealed class VisibilityAdmitsTests
{
    // The previous implementation, kept as the reference.
    private static bool? ReferenceAdmits(string? visibility, string? seen)
    {
        if (visibility is null || seen is null)
        {
            return null;
        }
        return ReferenceAdmits(visibility, StoredJson.Parse(seen)!.AsArray().Select(n => (string)n!).ToHashSet(StringComparer.Ordinal));
    }

    private static bool ReferenceAdmits(string visibility, HashSet<string> names) =>
        names.Contains(visibility) || visibility.Split('&').All(requirement => requirement.Split('|').Any(names.Contains));

    private static readonly string?[] Visibilities =
    [
        null, "", "public", "signedIn", "members", "staff", "admin", "members&staff", "members&staff&vip",
        "members|staff", "admin|editor&signedIn|staff", "é", "日本|é", "ø&naïve", "a&&b", "a|", "&", "|", "a&b|c",
    ];

    private static readonly string?[] Seen =
    [
        null, "[]", """["public"]""", """["signedIn"]""", """["members"]""", """["members","staff"]""",
        """["members","staff","vip"]""", """["admin","editor","signedIn","staff"]""", """["é"]""",
        """["日本","é"]""", """["ø","naïve"]""", """["a","b","c"]""", """["a",""]""", """["members",null]""",
    ];

    [Fact]
    public void Admits_matches_the_old_json_node_reader_for_every_combination()
    {
        foreach (var visibility in Visibilities)
        {
            foreach (var seen in Seen)
            {
                Assert.Equal(ReferenceAdmits(visibility, seen), SqliteDb.Admits(visibility, seen));
            }
        }
    }

    [Fact]
    public void Both_register_visibility_overloads_give_the_same_true_false_and_null()
    {
        SQLitePCL.Batteries_V2.Init();
        using var managed = new SqliteConnection("Data Source=:memory:");
        managed.Open();
        SqliteDb.RegisterVisibility(managed);
        using var raw = new SqliteConnection("Data Source=:memory:");
        raw.Open();
        SqliteDb.RegisterVisibility(raw.Handle!);

        foreach (var visibility in Visibilities)
        {
            foreach (var seen in Seen)
            {
                var expected = ReferenceAdmits(visibility, seen);
                var expectedSql = expected is null ? (object)DBNull.Value : expected.Value ? 1L : 0L;
                Assert.Equal(expectedSql, Query(managed, visibility, seen));
                Assert.Equal(expectedSql, Query(raw, visibility, seen));
            }
        }
    }

    private static object Query(SqliteConnection connection, string? visibility, string? seen)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT visibility_admits($1, $2)";
        command.Parameters.AddWithValue("$1", (object?)visibility ?? DBNull.Value);
        command.Parameters.AddWithValue("$2", (object?)seen ?? DBNull.Value);
        return command.ExecuteScalar()!;
    }

    [Fact]
    public void Admits_works_with_any_hash_set_comparer()
    {
        Assert.True(SqliteDb.Admits("public", new HashSet<string> { "public" }));
        Assert.True(SqliteDb.Admits("members&staff", new HashSet<string> { "members", "staff" }));
        Assert.False(SqliteDb.Admits("members&staff", new HashSet<string> { "members" }));
        Assert.True(SqliteDb.Admits("Members", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "members" }));
    }

    [Fact]
    public void Admits_keeps_the_right_answers_after_the_cache_is_cleared()
    {
        for (var i = 0; i < SeenCacheLimitForTests + 10; i++)
        {
            Assert.True(SqliteDb.Admits("members", $$"""["members","group-{{i}}"]"""));
        }
        Assert.True(SqliteDb.Admits("public", """["public"]"""));
        Assert.True(SqliteDb.Admits("group-5|public&members", """["members","public"]"""));
        Assert.False(SqliteDb.Admits("admin", """["members"]"""));
    }

    private const int SeenCacheLimitForTests = 256;

    [Fact]
    public void Repeated_checks_with_the_same_seen_array_allocate_nothing()
    {
        const string SeenJson = """["members","staff","public","signedIn"]""";
        string[] visibilities = ["public", "members", "members&staff", "admin|members&staff", "admin"];
        var warm = 0;
        for (var i = 0; i < 100; i++)
        {
            if (SqliteDb.Admits(visibilities[i % visibilities.Length], SeenJson) is true)
            {
                warm++;
            }
        }
        Assert.True(warm > 0);

        const int Iterations = 10_000;
        var before = GC.GetAllocatedBytesForCurrentThread();
        var admitted = 0;
        for (var i = 0; i < Iterations; i++)
        {
            if (SqliteDb.Admits(visibilities[i % visibilities.Length], SeenJson) is true)
            {
                admitted++;
            }
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(admitted > 0);
        Assert.True(allocated == 0, $"{Iterations} visibility checks allocated {allocated} bytes");
    }
}
