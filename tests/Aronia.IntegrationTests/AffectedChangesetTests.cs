using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Storage;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// Which approved changesets a change to shared publishing state can stale, and so which approvals are looked at again
/// (<see cref="IContentStore.GetApprovedChangesetIdsAffectedByEntriesAsync"/>). Each storage walks the edges its own way: both must answer
/// as the plain walk here does, over random content with every kind of edge, cycles, several sites and locales, and changesets in every state.
/// <c>ARONIA_PROPERTY_ITERATIONS</c> runs more of it, <c>ARONIA_AFFECTED_SEED</c> starts elsewhere.
/// </summary>
public sealed class AffectedChangesetTests(ITestOutputHelper output)
{
    private const int Questions = 8;

    private const string Now = "'2027-03-01T10:00:00.000000Z'", Someone = """'{"kind":"system","id":"tests"}'""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private enum Edge
    {
        Placement, DraftPlace, DraftParent, ChangeParent, Anchor, DraftAnchor, DraftMount, Mount,
    }

    [Fact]
    public async Task The_changesets_a_change_can_stale_are_those_the_edges_lead_to()
    {
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) ? Math.Max(60, n) : 60;
        var first = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_AFFECTED_SEED"), out var s) ? s : 1;
        await using var host = await Routes.StartAsync();
        await using var connection = await TestDb.OpenAsync(host);
        var decided = Enum.GetValues<Edge>().ToDictionary(e => e, _ => 0);
        var (asked, affected) = (0, 0);
        for (var seed = first; seed < first + rounds; seed++)
        {
            var content = new Content(new Random(seed));
            await using (var command = connection.Command(content.Sql))
            {
                await command.ExecuteNonQueryAsync(Ct);
            }
            await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
            for (var i = 0; i < Questions; i++)
            {
                var ids = content.Some();
                var expected = content.Affected(ids, null);
                var actual = await session.Content.GetApprovedChangesetIdsAffectedByEntriesAsync(ids, Ct);
                Assert.True(expected.SequenceEqual(actual), $"Seed {seed}, from {string.Join(", ", ids)}: expected {string.Join(", ", expected)}, was {string.Join(", ", actual)}\n{content.Sql}");
                asked++;
                affected += expected.Count > 0 ? 1 : 0;
                foreach (var edge in decided.Keys)
                {
                    decided[edge] += expected.SequenceEqual(content.Affected(ids, edge)) ? 0 : 1;
                }
            }
        }
        output.WriteLine($"{asked} questions, {affected} with changesets; answers each kind of edge decided: {string.Join(", ", decided.Select(d => $"{d.Key} {d.Value}"))}");
        Assert.All(decided, d => Assert.True(d.Value > 0, $"No answer depended on {d.Key}."));
        Assert.InRange(affected, 1, asked - 1);
    }

    /// <summary>Random rows, straight into the tables (operations would make no cycles), and the edges they mean.</summary>
    private sealed class Content
    {
        private static readonly string[] Sites = ["main", "docs"], Locales = ["en", "nb"];

        // One is the start of another; "settings" and "options" have mounts.
        private static readonly string[] Types = ["landingPage", "landing", "story", "settings", "options"];

        private static readonly string[] States = ["approved", "approved", "approved", "open", "in_review", "abandoned"];

        private readonly Random _random;
        private readonly List<(Guid Id, string Type)> _entries;
        private readonly List<(Guid Id, string State)> _changesets;
        private readonly List<(Edge Kind, Guid Child, Guid Parent)> _edges = [];
        private readonly HashSet<(Guid Changeset, Guid Entry)> _holds = [];

        public Content(Random random)
        {
            _random = random;
            _entries = [.. Enumerable.Range(0, random.Next(6, 40)).Select(_ => (Id(), Pick(Types)))];
            _changesets = [.. Enumerable.Range(0, random.Next(2, 8)).Select(_ => (Id(), Pick(States)))];
            // How much of each kind there is differs from round to round, so that no kind always leads where another does.
            Sql = Write();
        }

        public string Sql { get; }

        public Guid[] Some() => [.. Enumerable.Range(0, _random.Next(1, 4)).Select(_ => Entry()).Distinct()];

        /// <summary>The answer, or what it would be without one kind of edge.</summary>
        public List<Guid> Affected(Guid[] from, Edge? without)
        {
            var seen = from.ToHashSet();
            var next = new Queue<Guid>(from);
            while (next.TryDequeue(out var parent))
            {
                foreach (var edge in _edges.Where(e => e.Kind != without && e.Parent == parent && seen.Add(e.Child)))
                {
                    next.Enqueue(edge.Child);
                }
            }
            return [.. _changesets.Where(c => c.State == "approved" && _holds.Any(h => h.Changeset == c.Id && seen.Contains(h.Entry)))
                .Select(c => c.Id).OrderBy(id => id.ToString(), StringComparer.Ordinal)];
        }

        private Guid Id()
        {
            var bytes = new byte[16];
            _random.NextBytes(bytes);
            return new Guid(bytes);
        }

        private T Pick<T>(IReadOnlyList<T> of) => of[_random.Next(of.Count)];

        private Guid Entry() => Pick(_entries).Id;

        private bool Approved(Guid changeset) => _changesets.First(c => c.Id == changeset).State == "approved";

        private int Share() => _random.Next(0, 1 + (_entries.Count / Pick([1, 2, 4])));

        private string Write()
        {
            var sql = new StringBuilder();
            foreach (var table in (string[])["draft_routes", "routes", "draft_places", "placements", "changes", "drafts", "parts", "entries", "changesets"])
            {
                sql.Append(CultureInfo.InvariantCulture, $"DELETE FROM aronia.{table};\n");
            }
            Insert("changesets (id, title, kind, owner, state, created_at, updated_at)", _changesets.Select(c => $"'{c.Id}', 'Some', 'named', {Someone}, '{c.State}', {Now}, {Now}"));
            Insert("entries (id, type, site_id, lifecycle, created_at, created_by, revision)",
                _entries.Select(e => $"'{e.Id}', '{e.Type}', {(_random.Next(8) == 0 ? "NULL" : $"'{Pick(Sites)}'")}, 'active', {Now}, {Someone}, 1"));
            Insert("parts (entry_id, locale, created_at, updated_at)", _entries.SelectMany(e => Locales.Select(l => $"'{e.Id}', '{l}', {Now}, {Now}")));

            var key = 0;
            Insert("placements (entry_id, parent_id, sort_key, site_id, tree_path)", Chosen().Select(e =>
                $"'{e}', {Parent(Edge.Placement, e)}, 'V{key++:D4}', '{Pick(Sites)}', '{e}'"));
            Insert("draft_places (entry_id, parent_id, sort_key)", Chosen().Select(e => $"'{e}', {Parent(Edge.DraftPlace, e)}, 'V{key++:D4}'"));
            Insert("drafts (entry_id, locale, changeset_id, revision, data, parent_id, changed_fields, bases, updated_by, updated_at)",
                Enumerable.Range(0, Share()).Select(_ => (Entry: Entry(), Locale: Pick(Locales), Changeset: _random.Next(6) == 0 ? (Guid?)null : Pick(_changesets).Id)).Distinct().Select(d =>
                {
                    if (d.Changeset is { } changeset)
                    {
                        _holds.Add((changeset, d.Entry));
                    }
                    return $"'{d.Entry}', '{d.Locale}', {(d.Changeset is { } id ? $"'{id}'" : "NULL")}, 1, '{{}}', " +
                        $"{Parent(Edge.DraftParent, d.Entry, d.Changeset is { } c && Approved(c))}, {(SqliteTestStorage.Selected ? "'[]'" : "'{}'")}, '{{}}', {Someone}, {Now}";
                }));
            Insert("changes (changeset_id, entry_id, locale, kind, payload, created_at, created_by)",
                Enumerable.Range(0, Share()).Select(_ => (Changeset: Pick(_changesets).Id, Entry: Entry(), Kind: Pick(["create", "move", "unpublish", "delete"]))).Distinct().Select(c =>
                {
                    _holds.Add((c.Changeset, c.Entry));
                    var parent = Parent(Edge.ChangeParent, c.Entry, Approved(c.Changeset) && c.Kind is "create" or "move").Trim('\'');
                    var payload = parent != "NULL" ? $$"""{"parent":"{{parent}}"}""" : Pick(["{}", """{"parent":null}"""]);
                    return $"'{c.Changeset}', '{c.Entry}', NULL, '{c.Kind}', '{payload}', {Now}, {Someone}";
                }));

            // Mounts and anchors first; anything may be anchored at any of them, itself included.
            var routes = new List<(Guid Id, Guid Entry, string Kind, string? Key)>();
            foreach (var mount in (string[])["settings.newsPage", "options.page", "gone.page", "landing.page"])
            {
                if (_random.Next(2) == 0)
                {
                    routes.Add((Id(), Entry(), "mount", "mount:" + mount));
                }
            }
            routes.AddRange(Enumerable.Range(0, Share()).Select(_ => (Id(), Entry(), Pick(["anchor", "redirect", "fallback"]), (string?)null)));
            var (site, locale) = (Pick(Sites), Pick(Locales));
            Insert("routes (id, site_id, locale, path, entry_id, kind, anchor_route_id, created_at, anchor_key)", routes.Select(r =>
            {
                var anchor = _random.Next(3) == 0 ? ((Guid Id, Guid Entry, string Kind, string? Key)?)null : Pick(routes);
                if (anchor is { } a)
                {
                    _edges.Add((Edge.Anchor, r.Entry, a.Entry));
                    if (a.Kind == "mount")
                    {
                        Mounted(Edge.Mount, r.Entry, a.Key!);
                    }
                }
                return $"'{r.Id}', '{site}', '{locale}', 'p-{key++}', '{r.Entry}', '{r.Kind}', {(anchor is { } at ? $"'{at.Id}'" : "NULL")}, {Now}, {(r.Key is null ? "NULL" : $"'{r.Key}'")}";
            }));
            Insert("draft_routes (layer_id, site_id, locale, path, entry_id, kind, created_at, anchor_key, anchor_entry_id)", Enumerable.Range(0, Share()).Select(_ =>
            {
                // The shared draft is a layer too, which no changeset has.
                var (layer, entry, mount) = (_random.Next(6) == 0 ? Guid.Empty : Pick(_changesets).Id, Entry(), _random.Next(3) == 0);
                var approved = layer != Guid.Empty && Approved(layer);
                var anchorKey = "mount:" + Pick(["settings.newsPage", "options.page", "gone.page"]);
                if (mount && approved)
                {
                    Mounted(Edge.DraftMount, entry, anchorKey);
                }
                var anchor = Parent(Edge.DraftAnchor, entry, approved);
                return $"'{layer}', '{Pick(Sites)}', '{Pick(Locales)}', 'p-{key++}', '{entry}', '{(mount ? "mount" : "canonical")}', {Now}, '{anchorKey}', {anchor}";
            }));
            return sql.ToString();

            void Insert(string into, IEnumerable<string> rows)
            {
                var values = rows.ToList();
                if (values.Count > 0)
                {
                    sql.Append(CultureInfo.InvariantCulture, $"INSERT INTO aronia.{into} VALUES\n({string.Join("),\n(", values)});\n");
                }
            }

            IEnumerable<Guid> Chosen() => Enumerable.Range(0, Share()).Select(_ => Entry()).Distinct().ToList();

            // A parent among all the entries, the entry itself and those below it included.
            string Parent(Edge kind, Guid child, bool counts = true)
            {
                if (_random.Next(4) == 0)
                {
                    return "NULL";
                }
                var parent = Entry();
                if (counts)
                {
                    _edges.Add((kind, child, parent));
                }
                return $"'{parent}'";
            }

            void Mounted(Edge kind, Guid child, string anchorKey) =>
                _edges.AddRange(_entries.Where(e => anchorKey.StartsWith($"mount:{e.Type}.", StringComparison.Ordinal)).Select(e => (kind, child, e.Id)));
        }
    }
}
