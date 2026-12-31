using System.Text.Json.Nodes;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Manifest;

namespace Aronia.Cli.Plans;

/// <summary>
/// Reads the entries an export goes through, each in every locale it has: many at a time (<c>entries.getMany</c>), and one by one with
/// <c>entries.get</c> for what only that answers: a path or a URL, an entry that isn't there (its problem says so), and a host from
/// before <c>entries.getMany</c>.
/// </summary>
internal sealed class EntryReader(Connection connection)
{
    /// <summary>The most entries one <c>entries.getMany</c> takes.</summary>
    private const int Many = 100;

    private readonly Dictionary<string, List<JsonNode>> _ahead = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _absent = new(StringComparer.OrdinalIgnoreCase);
    private bool? _reads;

    /// <summary>The entry <paramref name="asked"/> names. The entries of <paramref name="next"/> are read with it while there is room, and kept until they are asked for.</summary>
    public async Task<Entry> ReadAsync(string asked, IEnumerable<string> next, CancellationToken ct)
    {
        if (IsId(asked) && !_ahead.ContainsKey(asked) && !_absent.Contains(asked) && await ReadsManyAsync(ct).ConfigureAwait(false))
        {
            string[] ids = [asked, .. next.Where(id => IsId(id) && !_ahead.ContainsKey(id) && !_absent.Contains(id)).Take(Many - 1)];
            var answer = (await Exec.RunAsync(connection, "entries.getMany", new JsonObject { ["entries"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]) }, new ExecOptions(), ct)
                .ConfigureAwait(false)).Data!;
            foreach (var item in answer["items"]!.AsArray())
            {
                _ahead[(string)item!["id"]!] = [.. item["locales"]!.AsArray().Select(l => l!)];
            }
            var rest = answer["rest"]!.AsArray().Select(id => (string)id!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _absent.UnionWith(ids.Where(id => !_ahead.ContainsKey(id) && !rest.Contains(id)));
        }
        return _ahead.Remove(asked, out var locales)
            ? new Entry(connection, locales)
            : new Entry(connection, [await GetAsync(connection, asked, null, ct).ConfigureAwait(false)]);
    }

    private static bool IsId(string value) => Guid.TryParseExact(value, "D", out _);

    private async Task<bool> ReadsManyAsync(CancellationToken ct)
    {
        if (_reads is null)
        {
            await connection.SignInAsync(ct).ConfigureAwait(false);
            _reads = (await connection.DispatchCatalogAsync(ct).ConfigureAwait(false)).Find("entries.getMany") is not null;
        }
        return _reads.Value;
    }

    private static async Task<JsonNode> GetAsync(Connection connection, string entry, string? locale, CancellationToken ct)
    {
        var input = new JsonObject { ["entry"] = entry };
        ContentCommands.Put(input, "locale", locale);
        return (await Exec.RunAsync(connection, "entries.get", input, new ExecOptions(), ct).ConfigureAwait(false)).Data!;
    }

    /// <summary>An entry in the locales it was read in; another is read when it is asked for.</summary>
    internal sealed class Entry(Connection connection, List<JsonNode> locales)
    {
        /// <summary>The read in the entry's default locale, else in the first locale it has, in its site's order.</summary>
        public JsonNode First(SchemaManifest schema)
        {
            var site = (string?)locales[0]["sys"]?["site"];
            return In(PlanRules.DefaultLocale(schema, site))
                ?? schema.Sites.FirstOrDefault(s => s.Id == site)?.Locales.Select(In).FirstOrDefault(l => l is not null)
                ?? locales[0];
        }

        private JsonNode? In(string locale) => locales.Find(l => (string?)l["locale"] == locale);

        public async Task<JsonNode> InAsync(string locale, CancellationToken ct) =>
            In(locale) ?? await GetAsync(connection, (string)locales[0]["id"]!, locale, ct).ConfigureAwait(false);
    }
}
