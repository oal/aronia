using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// A sort key compared as text is ordered the same by Postgres (<c>COLLATE "C"</c>) and SQLite
/// (<c>COLLATE BINARY</c>) as by C#'s ordinal comparison. Runs on each storage the suite is started with
/// (Postgres by default, SQLite with <c>ARONIA_TEST_STORAGE=sqlite</c>). The fixture lists are
/// tests/fixtures/sorting/words.json, the same ones the core suite checks.
/// </summary>
public sealed class SortingDatabaseTests
{
    private static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aronia.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("The repository root (Aronia.slnx) wasn't found.");
    }

    private static IReadOnlyList<(string Name, string Locale, string[] Words)> Lists()
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(Root(), "tests", "fixtures", "sorting", "words.json")))!;
        return [.. json["lists"]!.AsArray().Select(list => (
            (string)list!["name"]!,
            (string)list["locale"]!,
            list["words"]!.AsArray().Select(w => (string)w!).ToArray()))];
    }

    [Fact]
    public async Task Fixture_keys_read_back_in_order_on_this_database()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>());
        await using var db = await TestDb.OpenAsync(host);
        await db.ExecuteAsync(db.Of(
            """CREATE TEMP TABLE sort_keys (list int NOT NULL, position int NOT NULL, word text NOT NULL, key text COLLATE "C" NOT NULL)""",
            """CREATE TEMP TABLE sort_keys (list INTEGER NOT NULL, position INTEGER NOT NULL, word TEXT NOT NULL, key TEXT COLLATE BINARY NOT NULL)"""));
        var lists = Lists();
        for (var l = 0; l < lists.Count; l++)
        {
            var (_, locale, words) = lists[l];
            for (var p = 0; p < words.Length; p++)
            {
                await db.ExecuteAsync("INSERT INTO sort_keys (list, position, word, key) VALUES ($1, $2, $3, $4)",
                    l, p, words[p], SortKeys.Of(words[p], locale));
            }
        }
        var postgresSelect = """SELECT word FROM sort_keys WHERE list = $1 ORDER BY key COLLATE "C", position LIMIT 1 OFFSET $2""";
        var sqliteSelect = """SELECT word FROM sort_keys WHERE list = $1 ORDER BY key COLLATE BINARY, position LIMIT 1 OFFSET $2""";
        for (var l = 0; l < lists.Count; l++)
        {
            var (name, locale, words) = lists[l];
            for (var p = 0; p < words.Length; p++)
            {
                var got = (string)(await db.ScalarAsync(db.Of(postgresSelect, sqliteSelect), l, p))!;
                Assert.True(words[p] == got, $"{db.Of("Postgres", "SQLite")} {name} ({locale}) at {p}: expected '{words[p]}', got '{got}'.");
            }
        }
    }
}
