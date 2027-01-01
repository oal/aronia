using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Query;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>Full-text search on FTS5: what a query means, who finds what, and that the index follows the search documents.</summary>
public sealed class SearchTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly SearchRules Fields = SearchRules.Of("landingPage", new SearchField("summary", "B", false));

    private static SearchQuery Query(string text, ReadSource? source = null, int limit = 50, IReadOnlyCollection<string>? seen = null) =>
        new(source ?? ReadSource.Published, "main", "en", null, text, seen, limit, Fields) { Snippet = true };

    private static async Task<List<Guid>> FindAsync(SqliteHost host, SearchQuery query) => [.. (await host.Storage.Query.SearchAsync(query, Ct)).Items.Select(h => h.EntryId)];

    private static async Task<List<Guid>> FindEntriesAsync(SqliteHost host, string text, Guid? layer = null) =>
        [.. (await ReadAsync(host, s => s.Content.SearchEntriesAsync(new EntrySearchQuery(text, layer ?? Guid.Empty, ["en", "nb"], 50) { Fields = Fields }, Ct).AsTask())).Select(r => r.EntryId)];

    private static async Task<T> ReadAsync<T>(SqliteHost host, Func<SqliteSession, Task<T>> read)
    {
        await using var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        return await read(session);
    }

    private static async Task WriteAsync(SqliteHost host, params string[] statements)
    {
        await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await session.BecomeWriterAsync(Ct);
        foreach (var statement in statements)
        {
            session.Db.Execute(statement);
        }
        await session.CommitAsync(Ct);
    }

    private static Task IndexAsync(SqliteHost host) => host.Storage.Query.IndexSearchDocumentsAsync(null, Fields, Now, Ct).AsTask();

    private static async Task InsertDocumentsAsync(SqliteHost host, IEnumerable<(string Id, string Locale, string Title, string Summary)> rows)
    {
        await using var session = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await session.BecomeWriterAsync(Ct);
        foreach (var (id, locale, title, summary) in rows)
        {
            session.Db.Execute("""INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by) VALUES ($1, 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}')""", Sql.Text(id));
            session.Db.Execute("""
                INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
                VALUES ('main', $1, $2, 'landingPage', json_object('sys', json_object('title', $3), 'fields', json_object('summary', $4)), 'seed', '2026-01-01T00:00:00.000000Z', $1)
                """, Sql.Text(id), Sql.Text(locale), Sql.Text(title), Sql.Text(summary));
        }
        await session.CommitAsync(Ct);
    }

    /// <summary>FTS5's comparison of its index with the rows it was made from: it fails when a word is missing or left over.</summary>
    private static Task CheckIndexAsync(SqliteHost host) => WriteAsync(host,
        "INSERT INTO search_index (search_index, rank) VALUES ('integrity-check', 1)", "INSERT INTO draft_search_index (draft_search_index, rank) VALUES ('integrity-check', 1)",
        "INSERT INTO search_title_index (search_title_index, rank) VALUES ('integrity-check', 1)", "INSERT INTO draft_search_title_index (draft_search_title_index, rank) VALUES ('integrity-check', 1)");

    // --- What a text means

    private static bool Matches(string config, string query, string text) =>
        new SearchTerms(config, query).Rank(SearchText.Vector(new JsonObject { ["sys"] = new JsonObject { ["title"] = text } }, [], config), null) is not null;

    [Theory]
    // All the words, in any order and form; stop words don't count.
    [InlineData("english", "the bikes riding", "She rides her bike", true)]
    [InlineData("english", "bike car", "She rides her bike", false)]
    [InlineData("english", "bike or car", "She rides her bike", true)]
    [InlineData("english", "bike -rides", "She rides her bike", false)]
    [InlineData("english", "-car", "She rides her bike", true)]
    [InlineData("english", "\"her bike\"", "She rides her bike", true)]
    [InlineData("english", "\"bike her\"", "She rides her bike", false)]
    [InlineData("english", "bike or", "She rides her bike", true)]
    // In another language the same, without stop words.
    [InlineData("norwegian", "sykkel", "Sykkelen min", true)]
    [InlineData("norwegian", "\"sykkel\"", "Sykkelen min", true)]
    [InlineData("norwegian", "-sykkel", "Sykkelen min", false)]
    [InlineData("norwegian", "syk", "Sykkelen min", false)]
    [InlineData("norwegian", "hus", "Husene og husets hage", true)]
    // A language without a configuration of its own: as written only, as on Postgres.
    [InlineData("simple", "sykkel", "Sykkelen min", false)]
    // A letter with a diacritic is another letter.
    [InlineData("norwegian", "bat", "Båt", false)]
    [InlineData("norwegian", "BÅT", "Båt", true)]
    [InlineData("english", "cafe", "Café", false)]
    public void A_search_means_what_it_does_on_Postgres(string config, string query, string text, bool matches) => Assert.Equal(matches, Matches(config, query, text));

    /// <summary>A query of only stop words can be read as written for a title, with phrases, or and exclusions.</summary>
    [Fact]
    public void A_search_of_stop_words_reads_them_as_written_when_asked()
    {
        static byte[] Title(string text) => Encoding.UTF8.GetBytes(SearchText.Vector(new JsonObject { ["sys"] = new JsonObject { ["title"] = text } }, [], "english"));
        bool Matches(string query, string title) => new SearchTerms("english", query, stopWords: true).Rank(Title(title), null) is not null;

        Assert.True(Matches("about", "About Halvard"));
        Assert.True(Matches("\"who we are\"", "Who we are"));
        Assert.True(Matches("about or the", "The garden"));
        Assert.True(Matches("the -about", "The garden"));
        Assert.False(Matches("the -about", "About the sea"));
        Assert.False(Matches("about", "The garden"));
        // A query with only words not to have has nothing to find.
        Assert.False(new SearchTerms("english", "-about", stopWords: true).HasWords);
        Assert.False(new SearchTerms("english", "the or -about", stopWords: true).HasWords);
        Assert.True(new SearchTerms("english", "about", stopWords: true).HasWords);
        Assert.True(new SearchTerms("english", "the", stopWords: true).HasWords);
        // Without the option a stop word alone is still nothing.
        Assert.True(new SearchTerms("english", "the").IsEmpty);
        Assert.False(new SearchTerms("english", "the", stopWords: true).IsEmpty);
    }

    /// <summary>A title search ranks shorter titles higher, as Postgres's normalization divides by the title's length.</summary>
    [Fact]
    public void A_title_of_stop_words_ranks_shorter_titles_higher()
    {
        static byte[] Title(string text) => Encoding.UTF8.GetBytes(SearchText.Vector(new JsonObject { ["sys"] = new JsonObject { ["title"] = text } }, [], "english"));
        float Rank(string title) => new SearchTerms("english", "about", stopWords: true).TitleRank(Title(title))!.Value;

        Assert.Equal(1f, Rank("About"));
        Assert.Equal(0.5f, Rank("About Halvard"));
        Assert.Equal(1f / 3f, Rank("About the draft"));
        Assert.Equal(1f / 6f, Rank("What we know about the sea"));
        Assert.Null(new SearchTerms("english", "about", stopWords: true).TitleRank(Title("Garden")));
    }

    /// <summary>The ranks are Postgres 18's for the same texts, a title weighted A and the other text D.</summary>
    [Theory]
    // Two words with one stem are each looked for.
    [InlineData("english", "house houses", "The house", "Houses by the lake, a house", 1.2)]
    [InlineData("simple", "house house", "house house", "house", 2.1)]
    // A phrase counts where its words do, one after another.
    [InlineData("english", "\"house houses\"", "The house", "Houses by the lake", 0.18181819)]
    [InlineData("english", "\"lake house\" or boat", "A lake house", "The boat at the lake house by the lake", 1.2)]
    [InlineData("english", "\"lake road\" -\"road lake\"", "Lake road", "A lake and a lake road", 1.1)]
    // What must not be there adds nothing, and alone gives nothing to rank by.
    [InlineData("english", "lake -boat", "The lake", "A lake and a road", 1.1)]
    [InlineData("english", "lake -boat or boat -lake", "The boat", "A road", 1.0)]
    [InlineData("english", "-boat or lake", "The lake", "A road by a lake", 1.1)]
    [InlineData("english", "-boat", "The lake", "A road", 0.0)]
    // Words count for less the further apart they are.
    [InlineData("english", "lake road house", "Lake", "A house far away from the road and another house by a road", 0.023809524)]
    // A number is one word with its points.
    [InlineData("english", "3.14 or 1.2.3", "Release 1.2.3", "Pi is 3.14, not 3 or 14", 1.1)]
    [InlineData("english", "14", "Pi is 3.14", "And 14 is 14", 0.2)]
    [InlineData("english", "3", "Pi is 3.14", "Release 1.2.3", null)]
    // Letters as UTF-8 outside ASCII and outside the basic plane, and a phrase with a stop word in it.
    [InlineData("norwegian", "håndbok", "Håndbok", "Ei håndbok i hagen", 1.1)]
    [InlineData("simple", "café", "Café", "Un café", 1.1)]
    [InlineData("simple", "𝒜", "𝒜", "A 𝒜", 1.1)]
    [InlineData("english", "\"house in the lake\"", "The house", "A house in the lake", 0.033333335)]
    public void A_rank_is_the_one_Postgres_gives(string config, string query, string title, string text, double? rank)
    {
        var document = new JsonObject { ["sys"] = new JsonObject { ["title"] = title }, ["fields"] = new JsonObject { ["body"] = text } };
        var given = new SearchTerms(config, query).Rank(SearchText.Vector(document, [new SearchField("body", "D", false)], config), null);
        Assert.Equal((float?)rank, (float?)given);
    }

    /// <summary>The longest search there may be, over a long text: what either costs doesn't grow with the two multiplied.</summary>
    [Fact]
    public void A_long_search_of_repeated_words_is_read_once_and_quickly()
    {
        var vector = SearchText.Vector(new JsonObject { ["sys"] = new JsonObject { ["title"] = string.Concat(Enumerable.Repeat("a b c d e ", 5_000)) } }, [], "simple");
        var watch = Stopwatch.StartNew();
        foreach (var query in new[] { string.Concat(Enumerable.Repeat("a ", 128)), string.Concat(Enumerable.Repeat("a or ", 51)) + "b", string.Concat(Enumerable.Repeat("a b c d e ", 25)), string.Concat(Enumerable.Repeat("\"a b\" ", 42)) })
        {
            var terms = new SearchTerms("simple", query);
            Assert.True(terms.Rank(vector, null) > 0);
        }
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
    }

    /// <summary>A prefix search over a long text reads it once, not from each word to the end of its line.</summary>
    [Fact]
    public void A_long_prefix_search_is_read_once_and_quickly()
    {
        var vector = SearchText.Vector(new JsonObject { ["sys"] = new JsonObject { ["title"] = string.Concat(Enumerable.Repeat("a b c d e ", 30_000)) } }, [], "simple");
        var watch = Stopwatch.StartNew();
        var rank = new SearchTerms("simple", "", "a").Rank(vector, null);
        Assert.Equal(256f, rank);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
    }

    /// <summary>A prefix search ranks each matching word by its weight, with marks, stop marks, newlines, non-ASCII text and prefixes inside other words.</summary>
    [Fact]
    public void A_prefix_search_ranks_words_by_weight_and_ignores_prefixes_inside_words()
    {
        var vector = Encoding.UTF8.GetBytes("*alpha beta \n+alpha alpine \n-the xalpha \n.åäö alpha· \n");
        Assert.Equal(1.9f, new SearchTerms("simple", "", "alp").Rank(vector));
        Assert.Equal(0.2f, new SearchTerms("simple", "", "x").Rank(vector));
        Assert.Equal(3.4f, new SearchTerms("simple", "", "").Rank(vector));
        Assert.Equal(0.1f, new SearchTerms("simple", "", "å").Rank(vector));
        Assert.Null(new SearchTerms("simple", "", "ph").Rank(vector));
        Assert.Null(new SearchTerms("simple", "", "alp ").Rank(vector));
    }

    /// <summary>One search's scratch is reused from document to document, and ranks them as fresh searches do.</summary>
    [Fact]
    public void Ranking_reuses_its_scratch_between_documents()
    {
        SearchField[] fields = [new("body", "D", false)];
        (string Title, string Body)[] documents =
        [
            ("The lake house", "A boat at the lake"),
            ("Lake house", "A boat by the road"),
            ("Houses", "Nothing to look for here"),
            ("Håndbok", "Café 𝒜 lake house"),
            ("Road", "A lake road by the road"),
            ("Harbour", "The harbour and houses"),
            ("Boat", "The boat on the lake, not a house"),
            ("Hus ved båten", "Ei hytte og en båt"),
        ];
        (string Config, string Query, string? Beginning)[] searches =
        [
            ("english", "\"lake house\" or boat -road", null),
            ("english", "lake -boat", null),
            ("english", "", "har"),
            ("norwegian", "hus or båt", null),
            ("simple", "café or lake", null),
        ];
        var (matched, notMatched) = (0, 0);
        foreach (var (config, query, beginning) in searches)
        {
            var shared = new SearchTerms(config, query, beginning);
            for (var pass = 0; pass < 2; pass++)
            {
                foreach (var (title, body) in documents)
                {
                    var document = new JsonObject { ["sys"] = new JsonObject { ["title"] = title }, ["fields"] = new JsonObject { ["body"] = body } };
                    var vector = SearchText.Vector(document, fields, config);
                    var written = beginning is null ? null : WordForms.Has(config) ? SearchText.Vector(document, fields, SearchText.Simple) : null;
                    var expected = new SearchTerms(config, query, beginning).Rank(vector, written);
                    var actual = shared.Rank(vector, written);
                    Assert.Equal(expected, actual);
                    if (expected is null)
                    {
                        notMatched++;
                    }
                    else
                    {
                        matched++;
                    }
                }
            }
        }
        Assert.True(matched > 0 && notMatched > 0);
    }

    [Theory]
    [InlineData(null, "-car", 1)]
    [InlineData(null, "car", 0)]
    [InlineData("Two cars", "car", 1)]
    [InlineData("Two cars", "", 0)]
    public async Task The_match_operator_reads_a_field_without_a_value_as_empty(string? text, string query, int matches)
    {
        await using var host = await SqliteHost.StartAsync();
        Assert.Equal(matches, await ReadAsync(host, s => Task.FromResult(s.Db.List("SELECT text_matches($1, 'english', $2)", r => r.GetInt32(0), Sql.Text(text), Sql.Text(query))[0])));
    }

    [Theory]
    [InlineData("english", "riding", "ride")]
    [InlineData("english", "generously", "generous")]
    [InlineData("english", "skies", "sky")]
    [InlineData("norwegian", "husene", "hus")]
    [InlineData("norwegian", "biler", "bil")]
    [InlineData("norwegian", "nyhetene", "nyhet")]
    [InlineData("german", "häuser", "haus")]
    [InlineData("simple", "husene", "husene")]
    [InlineData("klingon", "husene", "husene")]
    public void A_word_has_the_stem_Postgres_gives_it(string config, string word, string stem) => Assert.Equal(stem, WordForms.Stem(config, word));

    /// <summary>A stemmer keeps the word it works on: threads sharing one would index each other's.</summary>
    [Fact]
    public void Threads_stem_side_by_side()
    {
        (string Config, string Word, string Stem)[] words = [("norwegian", "husene", "hus"), ("english", "riding", "ride"), ("norwegian", "biler", "bil"), ("german", "häuser", "haus")];

        Parallel.For(0, 100_000, i =>
        {
            var (config, word, stem) = words[i % words.Length];
            Assert.Equal(stem, WordForms.Stem(config, word));
        });
    }

    /// <summary>Some stemmers take long over a word nobody wrote; the cap keeps that out of indexing and searching.</summary>
    [Fact]
    public void An_endless_word_stays_as_written()
    {
        var word = new string('a', 100_000) + "ing";

        Assert.Equal(word, WordForms.Stem("english", word));
    }

    public static TheoryData<string> Hostile() =>
    [
        "\"", "\"\"", "\"unclosed", "it's", "a\"b\"c", "NEAR(one two)", "one NEAR two", "one AND two", "one NOT two", "NOT", "AND", "or", "or or or", "-", "--one", "- -", "*", "one*", "*one", "^one",
        "tsv:one", "words : one", "{tsv words}: one", "-tsv:one", "(one", "one)", "((((", "one + two", "one\0two", "\0", "\\", "one;--", "'); DROP TABLE entries;--", "$1", "😀", "one 😀", "\ud83d", "!!!", "…", " \t\n",
        "́", "·", "the·", "one_two", "<b>one</b>", "%", "one & two | three", "!one", ":*", "one:*", string.Concat(Enumerable.Repeat("(", 256)), new string('x', 256), string.Concat(Enumerable.Repeat("a ", 128)),
        string.Join(" or ", Enumerable.Range(0, 40).Select(i => "-w" + i)), string.Join(' ', Enumerable.Range(0, 64).Select(i => "b" + i)), string.Concat(Enumerable.Repeat("\"one\" ", 40)),
    ];

    [Theory]
    [MemberData(nameof(Hostile))]
    public async Task No_text_is_syntax_to_the_index(string text)
    {
        await using var host = await SqliteHost.StartAsync();
        await host.PageAsync("one-page");
        await IndexAsync(host);

        await FindAsync(host, Query(text));
        await FindAsync(host, Query(text, new StackSource([Guid.Empty])));
        await FindAsync(host, Query(text) with { Prefix = new SearchPrefix.Split(text, "on") });
        await FindEntriesAsync(host, text);
        foreach (var config in new[] { "english", "norwegian", "simple" })
        {
            Matches(config, text, "One page");
            new SearchTerms(config, text).Excerpt("One page", 30, 12);
        }
        // Nothing it says reached the statement either.
        Assert.Equal(2, await host.CountAsync("entries"));
    }

    // --- Who finds what

    /// <summary>A page of entries.search is read in as many statements whatever number of hits it has, with kept texts and without.</summary>
    [Fact]
    public async Task Entries_search_runs_a_fixed_number_of_statements()
    {
        await using var host = await SqliteHost.StartAsync();
        await InsertDocumentsAsync(host, Enumerable.Range(0, 25).Select(i =>
            (string.Create(CultureInfo.InvariantCulture, $"01990000-0000-7000-8000-{i:x12}"), "en", "Boat " + i, $"A harbour with {i} boats")));
        await IndexAsync(host);
        var sqlite = (SqliteStorage)host.Storage;

        async Task<(long Statements, IReadOnlyList<EntrySearchRow> Rows)> SearchAsync(int limit) => await ReadAsync(host, async s =>
        {
            var before = sqlite.StatementCount;
            var rows = await s.Content.SearchEntriesAsync(new EntrySearchQuery("harbour", Guid.Empty, ["en", "nb"], limit) { Fields = Fields }, Ct);
            return (sqlite.StatementCount - before, rows);
        });

        var one = await SearchAsync(1);
        var many = await SearchAsync(20);
        Assert.Equal(2, one.Rows.Count);
        Assert.Equal(21, many.Rows.Count);
        Assert.Equal(one.Statements, many.Statements);
        Assert.True(many.Statements <= 8, $"entries.search ran {many.Statements} statements for 20 hits");
        Assert.All(many.Rows.Take(20), r => Assert.Contains("harbour", r.Snippet, StringComparison.OrdinalIgnoreCase));
        // The row past the page only says there is another.
        Assert.Equal("", many.Rows[20].Snippet);

        // Without kept texts the documents are read, in one statement more, and say the same.
        await WriteAsync(host, "UPDATE search_documents SET snippet_etag = 'old'");
        var (statements, rows) = await SearchAsync(20);
        Assert.Equal(many.Statements + 1, statements);
        Assert.Equal(many.Rows, rows);
    }

    /// <summary>Equal ranks are ordered by id in C#, which has to be the order SQLite and Postgres have the ids in.</summary>
    [Fact]
    public void Ids_compare_as_their_text_does()
    {
        var random = new Random(5);
        var bytes = new byte[16];
        var ids = Enumerable.Range(0, 2000).Select(_ =>
        {
            random.NextBytes(bytes);
            return new Guid(bytes);
        }).ToList();
        Assert.Equal(ids.OrderBy(Sql.Id, StringComparer.Ordinal), ids.Order());
    }

    /// <summary>Hits that aren't live any more leave no hole: the page is filled with those after them.</summary>
    [Fact]
    public async Task Entries_search_fills_its_page_past_hits_that_are_gone()
    {
        await using var host = await SqliteHost.StartAsync();
        string Id(int i) => string.Create(CultureInfo.InvariantCulture, $"01990000-0000-7000-8000-{i:x12}");
        await InsertDocumentsAsync(host, Enumerable.Range(0, 12).Select(i => (Id(i), "en", "Boat", "A harbour with boats")));
        await IndexAsync(host);
        // Equal ranks go by id. The index trails: one entry is deleted, one unpublished.
        await WriteAsync(host, $"UPDATE entries SET lifecycle = 'deleted' WHERE id IN ('{Id(0)}', '{Id(2)}', '{Id(4)}')", $"DELETE FROM published_documents WHERE entry_id = '{Id(5)}'");
        async Task<List<Guid>> SearchAsync(int limit) => [.. (await ReadAsync(host, s =>
            s.Content.SearchEntriesAsync(new EntrySearchQuery("harbour", Guid.Empty, ["en"], limit) { Fields = Fields }, Ct).AsTask())).Select(r => r.EntryId)];
        Guid[] left = [.. new[] { 1, 3, 6, 7, 8, 9, 10, 11 }.Select(i => Guid.Parse(Id(i)))];
        for (var limit = 1; limit <= 9; limit++)
        {
            Assert.Equal(left.Take(limit + 1), await SearchAsync(limit));
        }
    }

    /// <summary>Ranking long documents reads the stored vectors as spans and reuses its scratch: a prefix search stays under 1 MB.</summary>
    [Fact]
    public async Task Ranking_long_documents_allocates_little()
    {
        await using var host = await SqliteHost.StartAsync();
        var random = new Random(3);
        var vocabulary = "harbour copper window river forest summer paper winter garden the and is of bicycle language market silver station morning evening letter bridge island mountain silent quick walking houses reading".Split(' ');
        var rows = new List<(string Id, string Locale, string Title, string Summary)>();
        for (var i = 0; i < 40; i++)
        {
            var text = new StringBuilder();
            var size = 10_000 + 90_000 * (i % 10) / 9;
            while (text.Length < size)
            {
                text.Append(vocabulary[random.Next(vocabulary.Length)]).Append(random.Next(12) == 0 ? ".\n" : " ");
            }
            rows.Add((string.Create(CultureInfo.InvariantCulture, $"01990000-0000-7000-8000-{i:x12}"), "en", "Manual " + i, text.ToString()));
        }
        await InsertDocumentsAsync(host, rows);
        await IndexAsync(host);
        var query = new SearchQuery(ReadSource.Published, "main", "en", null, "", null, 8, Fields)
        {
            Snippet = false,
            Prefix = new SearchPrefix.Split("", "har"),
            Cut = new DocumentFieldCut(new Dictionary<string, IReadOnlyList<string>?> { ["landingPage"] = [] }),
        };
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        Assert.NotEmpty(SearchSql.Page(read.Db, query).Items);
        for (var i = 0; i < 40; i++)
        {
            _ = SearchSql.Page(read.Db, query);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        const int calls = 20;
        for (var i = 0; i < calls; i++)
        {
            _ = SearchSql.Page(read.Db, query);
        }
        var allocated = (GC.GetAllocatedBytesForCurrentThread() - before) / calls;
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"a prefix search over 40 long documents allocated {allocated / 1000} kB"));
        Assert.True(allocated < 1_000_000, string.Create(CultureInfo.InvariantCulture, $"the prefix search allocated {allocated} bytes"));
    }

    /// <summary>A search document made in a locale without word forms keeps no <c>words</c>; a typed word ranks from <c>tsv</c>.</summary>
    [Fact]
    public async Task A_prefix_word_with_null_words_ranks_from_its_vector()
    {
        await using var host = await SqliteHost.StartAsync();
        await InsertDocumentsAsync(host, [("01990000-0000-7000-8000-000000000964", "xx", "Harbour", "A harbour in the bay")]);
        await IndexAsync(host);
        Assert.Equal(1, await host.CountAsync("search_documents WHERE locale = 'xx' AND words IS NULL"));
        var query = new SearchQuery(ReadSource.Published, "main", "xx", null, "", null, 8, Fields)
        {
            Snippet = false,
            Prefix = new SearchPrefix.Split("", "har"),
        };
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var hit = Assert.Single(SearchSql.Page(read.Db, query).Items);
        Assert.True(float.Parse(hit.SortValues[0]!, CultureInfo.InvariantCulture) > 0);
    }

    [Fact]
    public async Task Titles_rank_above_other_text_and_equal_pages_by_id_over_pages_of_hits()
    {
        await using var host = await SqliteHost.StartAsync();
        var inSummary = await host.PageAsync("other");
        await host.RunAsync(new UpdateEntry { Entry = inSummary, Set = new JsonObject { ["summary"] = "All about giraffes" } });
        await host.RunAsync(new PublishEntry { Entry = inSummary });
        var titled = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            titled.Add(await host.PageAsync("giraffe-" + i));
        }
        await IndexAsync(host);
        List<Guid> expected = [.. titled.Order(), inSummary];
        Assert.Equal(expected, await FindAsync(host, Query("giraffe")));

        var paged = new List<Guid>();
        for (KeysetPosition? after = null; ;)
        {
            var hits = (await host.Storage.Query.SearchAsync(Query("giraffe", limit: 2) with { After = after }, Ct)).Items;
            paged.AddRange(hits.Take(2).Select(h => h.EntryId));
            if (hits.Count <= 2)
            {
                break;
            }
            after = new(hits[1].SortValues, hits[1].EntryId);
        }
        Assert.Equal(expected, paged);
        Assert.Contains($"{SearchSnippets.Start}giraffes{SearchSnippets.Stop}", (await host.Storage.Query.SearchAsync(Query("giraffe"), Ct)).Items[^1].Snippet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rank_says_nothing_of_the_documents_a_reader_isnt_admitted_to()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("giraffe");
        await IndexAsync(host);
        var query = Query("giraffe", seen: ["public"]);
        var before = Assert.Single((await host.Storage.Query.SearchAsync(query, Ct)).Items);
        for (var i = 0; i < 3; i++)
        {
            var hidden = await host.PageAsync("giraffe-" + i);
            await WriteAsync(host, $"UPDATE entries SET effective_visibility = 'members' WHERE id = '{hidden}'", $"UPDATE published_documents SET visibility = 'members' WHERE entry_id = '{hidden}'");
        }
        await IndexAsync(host);

        var after = Assert.Single((await host.Storage.Query.SearchAsync(query, Ct)).Items);
        Assert.Equal((page, before.SortValues[0], before.Snippet), (after.EntryId, after.SortValues[0], after.Snippet));
        Assert.Equal(4, (await FindAsync(host, Query("giraffe", seen: ["public", "members"]))).Count);
    }

    [Fact]
    public async Task A_preview_stack_document_too_deep_to_parse_is_still_found_by_its_title()
    {
        await using var host = await SqliteHost.StartAsync();
        var entry = Guid.Parse("00000000-0000-7000-8000-000000000123");
        var deep = """{"type":"doc","content":[""" + string.Concat(Enumerable.Repeat("""{"type":"blockquote","content":[""", 1100))
            + string.Concat(Enumerable.Repeat("]}", 1100)) + "]}";
        var document = "{\"id\":\"" + entry + "\",\"type\":\"article\",\"locale\":\"en\",\"sys\":{\"title\":\"Zebradeeptitle\"},\"fields\":{\"body\":" + deep + "}}";
        var rules = SearchRules.Of("article", new SearchField("summary", "B", false));
        var stack = new StackSource([StackSource.SharedLayer]);
        var query = new SearchQuery(stack, "docs", "en", ["article"], "Zebradeeptitle", null, 10, rules);
        List<Guid> found;
        await using (var session = (SqliteSession)await host.Storage.BeginReadAsync(Ct))
        {
            PreviewStack.Open(session.Db, stack);
            try
            {
                // The stack's own document view is replaced by one real deep document: a too-deep document
                // can't be stored through draft_documents' generated head, but the preview read must keep it.
                session.Db.Execute("DROP VIEW temp.stack_own_documents");
                var stored = document.Replace("'", "''", StringComparison.Ordinal);
                session.Db.Execute(
                    "CREATE TEMP VIEW stack_own_documents AS " +
                    "SELECT 'docs' AS site_id, '" + entry + "' AS entry_id, 'en' AS locale, 'article' AS type, 'public' AS visibility, " +
                    "NULL AS sort_keys, '" + stored + "' AS doc, NULL AS published_at, '{\"sys\":{\"title\":\"Zebradeeptitle\"}}' AS head, 1 AS priority");
                found = [.. SearchSql.Page(session.Db, query).Items.Select(h => h.EntryId)];
            }
            finally
            {
                PreviewStack.Close(session.Db);
            }
        }
        Assert.Equal([entry], found);
    }

    [Fact]
    public async Task A_preview_stack_finds_its_drafts_as_they_are_and_not_what_they_replace()
    {
        await using var host = await SqliteHost.StartAsync();
        var page = await host.PageAsync("giraffe");
        var other = await host.PageAsync("zebra");
        await IndexAsync(host);
        await host.RunAsync(new UpdateEntry { Entry = page, Set = new JsonObject { ["heading"] = "Elephant" } });
        await host.RunAsync(new UpdateEntry { Entry = other, Set = new JsonObject { ["summary"] = "Met a giraffe" } });

        // The stack reads its drafts themselves; the authoring search waits for the indexer.
        var stack = new StackSource([Guid.Empty]);
        Assert.Equal([other], await FindAsync(host, Query("giraffe", stack)));
        Assert.Equal([page], await FindAsync(host, Query("elephant", stack)));
        Assert.Equal([page], await FindAsync(host, Query("giraffe")));
        await IndexAsync(host);
        Assert.Equal([other], await FindEntriesAsync(host, "giraffe"));
        Assert.Equal([page], await FindEntriesAsync(host, "elephant"));
        Assert.Equal([page], await FindAsync(host, Query("giraffe")));
    }

    // --- Counting matches and offset paging against SearchSql.Page

    [Fact]
    public async Task Page_counts_matches_around_the_cap_and_skips_ranked_hits()
    {
        await using var host = await SqliteHost.StartAsync();
        await WriteAsync(host,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01990000-0000-7000-8000-%012x', i), 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}' FROM n
            """,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1001)
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'main', printf('01990000-0000-7000-8000-%012x', i), 'en', 'landingPage',
                json_object('sys', json_object('title', 'Page ' || i), 'fields', json_object('summary',
                    (CASE WHEN i <= 999 THEN 'nineword ' ELSE '' END) || (CASE WHEN i <= 1000 THEN 'exactword ' ELSE '' END) || 'moreword')),
                'seed', '2026-01-01T00:00:00.000000Z', printf('01990000-0000-7000-8000-%012x', i) FROM n
            """);
        await IndexAsync(host);
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        SearchQuery For(string word, int limit = 20) => Query(word, limit: limit) with { Snippet = false };
        DocumentPage Page(SearchQuery query, int offset = 0) => SearchSql.Page(read.Db, query with { Offset = offset });

        Assert.Equal((999L, false), ((long?)Page(For("nineword") with { Count = true }).Total, Page(For("nineword") with { Count = true }).MoreThanTotal));
        var exact = Page(For("exactword") with { Count = true });
        Assert.Equal((1000L, false), ((long?)exact.Total, exact.MoreThanTotal));
        Assert.Equal(21, exact.Items.Count);
        var more = Page(For("moreword") with { Count = true });
        Assert.Equal((1000L, true), ((long?)more.Total, more.MoreThanTotal));
        Assert.Equal(21, more.Items.Count);

        // Few matches are looked up by the ids the index gave, asked once; past the cap a locale's documents are walked from the newest.
        foreach (var (word, asked, walked) in new[] { ("nineword", 1, false), ("exactword", 1, false), ("moreword", 2, true) })
        {
            ManyPagesTests.Steps(read.Db);
            Page(For(word));
            var run = ManyPagesTests.Steps(read.Db).Where(s => s.Value > 0 && s.Key.Contains("search_documents s", StringComparison.Ordinal)).Select(s => s.Key).ToList();
            Assert.Equal((word, asked), (word, run.Count(sql => sql.Contains("search_index MATCH", StringComparison.Ordinal))));
            var ranked = Assert.Single(run, sql => sql.Contains("s.tsv", StringComparison.Ordinal));
            var plan = read.Db.List("EXPLAIN QUERY PLAN " + ranked, r => r.GetString(3), [.. Enumerable.Range(0, 64).Select(_ => Sql.Text("[]"))]);
            Assert.Contains(plan, step => step.Contains(walked ? "s USING COVERING INDEX search_documents_newest (locale=?)" : "s USING INTEGER PRIMARY KEY (rowid=?)", StringComparison.Ordinal));
            Assert.Equal(walked, !plan.Exists(step => step.Contains("USE TEMP B-TREE FOR ORDER BY", StringComparison.Ordinal)));
        }

        // Counting changes neither the hits nor their order, and offset pages slide over the ranked hits.
        var without = Page(For("moreword"));
        var counted = Page(For("moreword") with { Count = true });
        Assert.Equal(without.Items.Select(h => h.EntryId), counted.Items.Select(h => h.EntryId));
        var all = Page(For("moreword", limit: 10) with { Count = true });
        var middle = Page(For("moreword", limit: 5) with { Count = true }, offset: 5);
        Assert.Equal(all.Items.Select(h => h.EntryId).Skip(5), middle.Items.Select(h => h.EntryId));
        var past = Page(For("moreword") with { Count = true }, offset: 1000);
        Assert.Empty(past.Items);
        Assert.Equal((1000L, true), ((long?)past.Total, past.MoreThanTotal));

        // A query with only stop words has no matches, exact, and an offset page still excerpts its hits.
        var stopWords = Page(Query("the") with { Count = true, Snippet = false });
        Assert.Empty(stopWords.Items);
        Assert.Equal((0L, false), ((long?)stopWords.Total, stopWords.MoreThanTotal));
        var snippet = Page(Query("moreword", limit: 2) with { Count = true }, offset: 3);
        Assert.Equal(3, snippet.Items.Count);
        Assert.All(snippet.Items.Take(2), hit => Assert.NotEmpty(hit.Snippet ?? ""));
        Assert.Null(snippet.Items[2].Snippet);
        // The hit past the page only says there is another: no document is read for it.
        var place = new SearchQuery(ReadSource.Published, "main", "en", null, "moreword", null, 10, Fields) { Count = true };
        foreach (var excerpts in new[] { true, false })
        {
            var shown = Page(place with { Snippet = excerpts });
            foreach (var offset in new[] { 0, 3 })
            {
                var page = Page(place with { Snippet = excerpts, Limit = 2 }, offset).Items;
                Assert.Equal(shown.Items.Skip(offset).Take(3).Select(h => h.EntryId), page.Select(h => h.EntryId));
                Assert.Equal(shown.Items.Skip(offset).Take(2).Select(h => h.DocumentJson), page.Take(2).Select(h => h.DocumentJson));
                Assert.All(page.Take(2), h => Assert.StartsWith("{", h.DocumentJson, StringComparison.Ordinal));
                Assert.Equal("", page[2].DocumentJson);
            }
        }
    }

    [Fact]
    public async Task Page_counts_a_preview_stacks_published_and_draft_matches_around_the_cap()
    {
        await using var host = await SqliteHost.StartAsync();
        await WriteAsync(host,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01990000-0000-7000-8000-%012x', i), 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}' FROM n
            """,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'main', printf('01990000-0000-7000-8000-%012x', i), 'en', 'landingPage', 'public',
                json_object('id', printf('01990000-0000-7000-8000-%012x', i), 'type', 'landingPage', 'locale', 'en',
                    'sys', json_object('title', 'Draft ' || i || CASE WHEN i <= 1000 THEN ' exactdraft' ELSE '' END),
                    'fields', json_object('summary', 'manydraft' || CASE WHEN i <= 1000 THEN ' exactdraft' ELSE '' END)),
                'seed', printf('etag-%012x', i) FROM n
            """);
        var stack = new StackSource([StackSource.SharedLayer]);
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        PreviewStack.Open(read.Db, stack);
        try
        {
            DocumentPage Page(string text) => SearchSql.Page(read.Db, Query(text, stack) with { Snippet = false, Count = true });
            var many = Page("manydraft");
            Assert.Equal((1000L, true), ((long?)many.Total, many.MoreThanTotal));
            var exact = Page("exactdraft");
            Assert.Equal((1000L, false), ((long?)exact.Total, exact.MoreThanTotal));
        }
        finally
        {
            PreviewStack.Close(read.Db);
        }
    }

    [Fact]
    public async Task A_preview_stack_search_reads_drafted_documents_in_bounded_batches_up_to_the_candidate_cap()
    {
        await using var host = await SqliteHost.StartAsync();
        await WriteAsync(host,
            """
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            VALUES ('00000000-0000-7000-8000-000000000001', 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}')
            """,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01990000-0000-7000-8000-%012x', i), 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}' FROM n
            """,
            """
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            VALUES ('00000000-0000-0000-0000-000000000000', 'main', '00000000-0000-7000-8000-000000000001', 'en', 'landingPage', 'public',
                json_object('id', '00000000-0000-7000-8000-000000000001', 'type', 'landingPage', 'locale', 'en',
                    'sys', json_object('title', 'Rare'),
                    'fields', json_object('summary', 'rarew')), 'seed', 'etag-rare')
            """,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1005)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'main', printf('01990000-0000-7000-8000-%012x', i), 'en', 'landingPage', 'public',
                json_object('id', printf('01990000-0000-7000-8000-%012x', i), 'type', 'landingPage', 'locale', 'en',
                    'sys', json_object('title', 'Draft ' || i),
                    'fields', json_object('summary', 'boundedword')), 'seed', printf('etag-%012x', i) FROM n
            """);
        var stack = new StackSource([StackSource.SharedLayer]);
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        PreviewStack.Open(read.Db, stack);
        var batches = 0;
        SearchSql.AfterDraftBatch = () => batches++;
        try
        {
            // One batch already holds the newest 1,000 matching drafts, and the page stops there.
            var page = SearchSql.Page(read.Db, Query("boundedword", stack, limit: 1000) with { Snippet = false });
            Assert.Equal(1, batches);
            Assert.Equal(1000, page.Items.Count);
            Assert.Equal(
                Enumerable.Range(6, 1000).Select(i => Guid.Parse($"01990000-0000-7000-8000-{i:x12}")).Order(),
                page.Items.Select(h => h.EntryId).Order());

            // A counted search reads one match past the cap to tell exactly 1,000 from more.
            batches = 0;
            var counted = SearchSql.Page(read.Db, Query("boundedword", stack, limit: 50) with { Snippet = false, Count = true });
            Assert.Equal(2, batches);
            Assert.Equal((1000L, true), ((long?)counted.Total, counted.MoreThanTotal));

            // Newer drafts that don't match don't hide the oldest one that does.
            batches = 0;
            var rare = SearchSql.Page(read.Db, Query("rarew", stack, limit: 50) with { Snippet = false });
            Assert.Equal(2, batches);
            Assert.Equal([Guid.Parse("00000000-0000-7000-8000-000000000001")], rare.Items.Select(h => h.EntryId));
        }
        finally
        {
            SearchSql.AfterDraftBatch = null;
            PreviewStack.Close(read.Db);
        }
    }

    [Fact]
    public async Task A_matching_search_keeps_reading_full_batches_after_999_matches()
    {
        await using var host = await SqliteHost.StartAsync();
        await WriteAsync(host,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 2499)
            INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by)
            SELECT printf('01990000-0000-7000-8000-%012x', i), 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed"}' FROM n
            """);
        await WriteAsync(host,
            """
            WITH RECURSIVE n(i) AS (SELECT 1501 UNION ALL SELECT i + 1 FROM n WHERE i < 2499)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'main', printf('01990000-0000-7000-8000-%012x', i), 'en', 'landingPage', 'public',
                json_object('id', printf('01990000-0000-7000-8000-%012x', i), 'type', 'landingPage', 'locale', 'en',
                    'sys', json_object('title', 'Match ' || i),
                    'fields', json_object('summary', 'matchword')), 'seed', printf('etag-%012x', i) FROM n
            """);
        await WriteAsync(host,
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 1500)
            INSERT INTO draft_documents (layer_id, site_id, entry_id, locale, type, visibility, doc, schema_hash, etag)
            SELECT '00000000-0000-0000-0000-000000000000', 'main', printf('01990000-0000-7000-8000-%012x', i), 'en', 'landingPage', 'public',
                json_object('id', printf('01990000-0000-7000-8000-%012x', i), 'type', 'landingPage', 'locale', 'en',
                    'sys', json_object('title', 'Other ' || i),
                    'fields', json_object('summary', 'otherword')), 'seed', printf('etag-%012x', i) FROM n
            """);
        var stack = new StackSource([StackSource.SharedLayer]);
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        PreviewStack.Open(read.Db, stack);
        var batches = 0;
        SearchSql.AfterDraftBatch = () => batches++;
        try
        {
            // 999 newest drafts match and 1,500 older ones don't: every batch stays full, instead of one row per
            // query after the 999th match.
            var page = SearchSql.Page(read.Db, Query("matchword", stack, limit: 1000) with { Snippet = false });
            Assert.Equal(999, page.Items.Count);
            Assert.Equal([.. Enumerable.Range(1501, 999).Select(i => Guid.Parse($"01990000-0000-7000-8000-{i:x12}")).Order()], page.Items.Select(h => h.EntryId).Order());
            Assert.Equal((int)Math.Ceiling((999 + 1500) / (double)SearchSql.DraftBatch), batches);
        }
        finally
        {
            SearchSql.AfterDraftBatch = null;
            PreviewStack.Close(read.Db);
        }
    }

    // --- The index

    private static async Task ConfirmedAsync<T>(SqliteHost host, IOperation<T> operation)
    {
        var by = new ExecutionOptions(Actor.LocalDeveloper("tests"));
        var descriptor = host.Services.GetRequiredService<OperationCatalog>().Get(operation.GetType());
        var shown = await host.Executor.RunAsync(descriptor, operation, by with { DryRun = true });
        await host.Executor.RunAsync(descriptor, operation, by with { ConfirmToken = shown.ConfirmToken });
    }

    [Fact]
    public async Task The_index_follows_the_search_documents_and_a_difference_is_noticed()
    {
        await using var host = await SqliteHost.StartAsync();
        var changeset = (await host.RunAsync(new CreateChangeset { Title = "Later" })).Id;
        var pages = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            pages.Add(await host.PageAsync("giraffe-" + i));
            await host.RunAsync(new UpdateEntry { Entry = pages[i], Set = new JsonObject { ["summary"] = "Drafted " + i } });
            await host.RunAsync(new UpdateEntry { Entry = pages[i], Changeset = changeset, Set = new JsonObject { ["summary"] = "Set aside " + i } });
        }
        await IndexAsync(host);
        await CheckIndexAsync(host);
        Assert.Equal(6, (await FindEntriesAsync(host, "aside", changeset)).Count);

        await host.RunAsync(new PublishEntry { Entry = pages[0] });
        await host.RunAsync(new UnpublishEntry { Entry = pages[1] });
        await ConfirmedAsync(host, new DeleteEntry { Entry = pages[2] });
        await ConfirmedAsync(host, new AbandonChangeset { Changeset = changeset });
        await CheckIndexAsync(host);
        // Again with nothing changed writes the same words: that isn't a change to the index.
        await IndexAsync(host);
        await IndexAsync(host);
        await CheckIndexAsync(host);
        Assert.Equal(await host.CountAsync("published_documents"), await host.CountAsync("search_documents"));
        Assert.Equal(await host.CountAsync("draft_documents WHERE NOT tombstone"), await host.CountAsync("draft_search_documents"));
        Assert.Equal(await host.CountAsync("search_documents"), await host.CountAsync("search_index_docsize"));
        Assert.Equal(await host.CountAsync("draft_search_documents"), await host.CountAsync("draft_search_index_docsize"));

        // The check does see a row that went past the triggers.
        await WriteAsync(host, $"INSERT INTO search_index (search_index, rowid, tsv, words) SELECT 'delete', id, tsv, words FROM search_documents WHERE entry_id = '{pages[0]}'");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => CheckIndexAsync(host));
    }

    [Fact]
    public async Task A_change_of_a_locales_configuration_or_of_the_analysis_builds_the_search_documents_again_once()
    {
        await using var host = await SqliteHost.StartAsync();
        await IndexAsync(host);
        Task<bool> Rebuilt() => host.Storage.Query.RebuildSearchIfConfigurationChangedAsync(Fields, Now, Ct).AsTask();
        Assert.True(await Rebuilt());
        Assert.False(await Rebuilt());
        // The search rules' stamp is part of the fingerprint too: adding or changing a searchable field rebuilds.
        var changed = SearchRules.Of("landingPage", new SearchField("heading", "B", false));
        Assert.True(await host.Storage.Query.RebuildSearchIfConfigurationChangedAsync(changed, Now, Ct));
        Assert.False(await host.Storage.Query.RebuildSearchIfConfigurationChangedAsync(changed, Now, Ct));
        // A fingerprint an older host recorded without the rules' stamp rebuilds as well.
        var configs = await ReadAsync(host, s => Task.FromResult(s.Db.List("SELECT code || '=' || fts_config FROM locales ORDER BY code", r => r.GetString(0))));
        var old = System.Text.Encoding.UTF8.GetBytes(SearchText.Version + ":" + string.Join(',', configs));
        await using (var session = (SqliteSession)await host.Storage.BeginAsync(Ct))
        {
            await session.BecomeWriterAsync(Ct);
            session.Db.Execute("UPDATE system_keys SET value = $1 WHERE name = 'search.fts'", Sql.Bytes(old));
            await session.CommitAsync(Ct);
        }
        Assert.True(await Rebuilt());
        Assert.False(await Rebuilt());
        await WriteAsync(host, "UPDATE system_keys SET value = x'00' WHERE name = 'search.fts'");
        Assert.True(await Rebuilt());
        Assert.False(await Rebuilt());
    }

    /// <summary>
    /// Measures search over <c>ARONIA_PERF_ENTRIES</c> pages (default 50 000, docs/perf/sqlite.md#search): <c>ARONIA_PERF=1</c>
    /// runs it. Every page has a word they all have, one in a hundred a word of its tenth, and one page a word of its own;
    /// each search runs counted and uncounted.
    /// </summary>
    [Fact]
    public async Task Search_benchmark()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ARONIA_PERF") == "1", "Set ARONIA_PERF=1 to measure.");
        var pages = int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PERF_ENTRIES"), out var configured) && configured > 0 ? configured : 50_000;
        await using var host = await SqliteHost.StartAsync();
        await WriteAsync(host,
            $"CREATE TEMP TABLE seed AS WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < {pages}) SELECT n, printf('01990000-0000-7000-8000-%012x', n) AS id FROM s",
            """INSERT INTO entries (id, type, site_id, lifecycle, created_at, created_by) SELECT id, 'landingPage', 'main', 'active', '2026-01-01T00:00:00.000000Z', '{"kind":"system","id":"seed","client":null}' FROM seed""",
            """
            INSERT INTO published_documents (site_id, entry_id, locale, type, doc, schema_hash, published_at, etag)
            SELECT 'main', id, 'en', 'landingPage', json_object('sys', json_object('title', 'Page ' || n || CASE WHEN n % 100 = 0 THEN ' hundredth' ELSE '' END || CASE WHEN n = 12345 THEN ' giraffe' ELSE '' END || CASE WHEN n <= 5 THEN ' common' ELSE '' END),
                   'fields', json_object('summary', (WITH RECURSIVE w(i, t) AS (SELECT 0, 'common' UNION ALL SELECT i + 1, t || ' word' || ((n * 31 + i * i * 7) % 5000) FROM w WHERE i < 200) SELECT t FROM w WHERE i = 200))),
                   'seed', '2026-01-01T00:00:00.000000Z', id FROM seed
            """,
            "DROP TABLE seed");
        var watch = Stopwatch.StartNew();
        await IndexAsync(host);
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"indexed {pages} pages of 200 words in {watch.Elapsed.TotalSeconds:F1} s"));
        async Task MeasureAsync(string name, Func<Task<int>> search)
        {
            var found = await search();
            var times = new List<double>();
            for (var i = 0; i < 60; i++)
            {
                var one = Stopwatch.StartNew();
                await search();
                times.Add(one.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}: {found} hits, p50 {times[30]:F2} ms, p95 {times[57]:F2} ms"));
        }
        foreach (var (name, text) in new[] { ("a rare word", "giraffe"), ("1 in 100", "hundredth"), ("in every page", "common"), ("in every title", "page"), ("two words in every page", "page common"), ("an or of both", "giraffe or common"), ("all but one", "-giraffe"), ("a phrase", "\"common word7\"") })
        {
            await MeasureAsync("search, " + name, async () => (await FindAsync(host, Query(text, limit: 20, seen: ["public"]))).Count);
            await MeasureAsync("search, counted, " + name, async () => (await FindAsync(host, Query(text, limit: 20, seen: ["public"]) with { Count = true })).Count);
            await MeasureAsync("entries.search, " + name, async () => (await FindEntriesAsync(host, text)).Count);
        }
        await MeasureAsync("search, as you type, com", async () => (await FindAsync(host, Query("com", limit: 20) with { Prefix = new SearchPrefix.Split("", "com") })).Count);
        await MeasureAsync("search, as you type, gir", async () => (await FindAsync(host, Query("gir", limit: 20) with { Prefix = new SearchPrefix.Split("", "gir") })).Count);
    }
}
