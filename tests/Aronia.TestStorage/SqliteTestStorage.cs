using Aronia.Testing;

namespace Aronia.TestStorage;

/// <summary>With <c>ARONIA_TEST_STORAGE=sqlite</c> this repository's suites run on SQLite files (<see cref="AroniaSqlite"/>) instead of Postgres.</summary>
public static class SqliteTestStorage
{
    public const string EnvironmentVariable = "ARONIA_TEST_STORAGE";

    public static bool Selected => string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "sqlite", StringComparison.OrdinalIgnoreCase);

    /// <summary>Each test assembly calls it as it loads.</summary>
    public static void UseIfSelected()
    {
        if (Selected)
        {
            AroniaSqlite.UseInTests();
        }
    }
}
