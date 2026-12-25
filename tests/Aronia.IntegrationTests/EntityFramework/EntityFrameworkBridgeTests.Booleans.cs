using System.Linq.Expressions;
using System.Text.Json.Nodes;
using Aronia;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Aronia.Schema;
using Aronia.Testing;
using Aronia.TestStorage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Model = Aronia.TestModel;

namespace Aronia.IntegrationTests.EntityFramework;

public sealed class BooleanRow
{
    public int Id { get; set; }
    public Ref<Model.Article> Art { get; set; } = null!;
    public Ref<Model.LandingPage> Pg { get; set; } = null!;
    public bool? A { get; set; }
    public bool? B { get; set; }
    public bool? C { get; set; }
    public bool G { get; set; }
    public int N { get; set; }
    public List<BooleanKid> Kids { get; set; } = [];
}

public sealed class BooleanKid
{
    public int Id { get; set; }
    public int BooleanRowId { get; set; }
    public bool? K { get; set; }
}

public sealed class BooleanDb(DbContextOptions<BooleanDb> options) : DbContext(options)
{
    public DbSet<BooleanRow> Rows => Set<BooleanRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        if (Database.IsNpgsql())
        {
            modelBuilder.HasDefaultSchema("probe");
        }
    }
}

public sealed class BooleanTrio
{
    public BooleanRow R { get; set; } = null!;
    public PublishedDocument<Model.Article> D { get; set; } = null!;
    public PublishedDocument<Model.LandingPage> L { get; set; } = null!;
}

public sealed partial class EntityFrameworkBridgeTests
{
    private static readonly ParameterExpression BooleanParameter = Expression.Parameter(typeof(BooleanTrio), "x");
    private static readonly BooleanVars Variables = new();

    private sealed class BooleanVars
    {
        public bool T = true, F = false;
        public bool? NT = true, NF = false, NN = null;
    }

    private sealed record BooleanNode(Expression Content, Expression Twin, Func<BooleanRow, bool?> Eval, string Text);

    private sealed class SwapParameter(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }

    private static Expression Bind<T>(Expression<Func<BooleanTrio, T>> expression) =>
        new SwapParameter(expression.Parameters[0], BooleanParameter).Visit(expression.Body);

    private static BooleanNode BooleanLeaf(Random random, bool nullable)
    {
        if (nullable)
        {
            switch (random.Next(6))
            {
                case 0: case 1: case 2:
                    return new(Bind<bool?>(x => x.D.Field(a => a.MemberPick)), Bind<bool?>(x => x.R.A), x => x.A, "p");
                case 3:
                    return new(Bind<bool?>(x => (bool?)x.L.Field(a => a.Featured)), Bind<bool?>(x => x.R.B), x => x.B, "(bool?)f");
                case 4:
                    return new(Bind<bool?>(x => x.R.C), Bind<bool?>(x => x.R.C), x => x.C, "r.C");
                default:
                    var i = random.Next(3);
                    return i == 0
                        ? new(Bind<bool?>(x => Variables.NT), Bind<bool?>(x => Variables.NT), _ => true, "vTrue")
                        : i == 1
                            ? new(Bind<bool?>(x => Variables.NF), Bind<bool?>(x => Variables.NF), _ => false, "vFalse")
                            : new(Bind<bool?>(x => Variables.NN), Bind<bool?>(x => Variables.NN), _ => null, "vNull");
            }
        }
        switch (random.Next(7))
        {
            case 0: case 1: case 2:
                return new(Bind<bool>(x => x.L.Field(a => a.Featured)), Bind<bool>(x => x.R.B!.Value), x => x.B, "f");
            case 3:
                return new(Bind<bool>(x => x.D.Field(a => a.MemberPick)!.Value), Bind<bool>(x => x.R.A!.Value), x => x.A, "p.Value");
            case 4:
                return new(Bind<bool>(x => x.R.N == 1), Bind<bool>(x => x.R.N == 1), x => x.N == 1, "(n==1)");
            case 5:
                return new(Bind<bool>(x => x.R.G), Bind<bool>(x => x.R.G), x => x.G, "r.G");
            default:
                return random.Next(2) == 0
                    ? new(Bind<bool>(x => Variables.T), Bind<bool>(x => Variables.T), _ => true, "vT")
                    : new(Bind<bool>(x => Variables.F), Bind<bool>(x => Variables.F), _ => false, "vF");
        }
    }

    private static BooleanNode BooleanTwo(BooleanNode a, BooleanNode b, Func<Expression, Expression, Expression> make,
        Func<bool?, bool?, bool?> eval, string op) =>
        new(make(a.Content, b.Content), make(a.Twin, b.Twin), x => eval(a.Eval(x), b.Eval(x)), $"({a.Text} {op} {b.Text})");

    private static BooleanNode BooleanGen(Random random, bool nullable, int depth)
    {
        if (depth == 0)
        {
            return BooleanLeaf(random, nullable);
        }
        BooleanNode N(bool n) => BooleanGen(random, n, random.Next(depth));
        if (nullable)
        {
            switch (random.Next(6))
            {
                case 0:
                    {
                        var a = N(true);
                        return new(Expression.Not(a.Content), Expression.Not(a.Twin), x => !a.Eval(x), $"!{a.Text}");
                    }
                case 1: return BooleanTwo(N(true), N(true), Expression.And, (a, b) => a & b, "&");
                case 2: return BooleanTwo(N(true), N(true), Expression.Or, (a, b) => a | b, "|");
                case 3: return BooleanTwo(N(true), N(true), Expression.Coalesce, (a, b) => a ?? b, "??");
                case 4:
                    {
                        var c = N(false);
                        var a = N(true);
                        var b = N(true);
                        return new(Expression.Condition(c.Content, a.Content, b.Content), Expression.Condition(c.Twin, a.Twin, b.Twin),
                            x => c.Eval(x) == true ? a.Eval(x) : b.Eval(x), $"({c.Text} ? {a.Text} : {b.Text})");
                    }
                default:
                    {
                        var a = N(false);
                        return new(Expression.Convert(a.Content, typeof(bool?)), Expression.Convert(a.Twin, typeof(bool?)), a.Eval, $"(bool?){a.Text}");
                    }
            }
        }
        switch (random.Next(9))
        {
            case 0:
                {
                    var a = N(false);
                    return new(Expression.Not(a.Content), Expression.Not(a.Twin), x => !a.Eval(x), $"!{a.Text}");
                }
            case 1: return BooleanTwo(N(false), N(false), Expression.AndAlso, (a, b) => a & b, "&&");
            case 2: return BooleanTwo(N(false), N(false), Expression.OrElse, (a, b) => a | b, "||");
            case 3:
                {
                    var n = random.Next(2) == 0;
                    return BooleanTwo(N(n), N(n), (a, b) => Expression.Equal(a, b), (a, b) => a == b, "==");
                }
            case 4:
                {
                    var n = random.Next(2) == 0;
                    return BooleanTwo(N(n), N(n), (a, b) => Expression.NotEqual(a, b), (a, b) => a != b, "!=");
                }
            case 5: return BooleanTwo(N(true), N(false), Expression.Coalesce, (a, b) => a ?? b, "??");
            case 6:
                {
                    var c = N(false);
                    var a = N(false);
                    var b = N(false);
                    return new(Expression.Condition(c.Content, a.Content, b.Content), Expression.Condition(c.Twin, a.Twin, b.Twin),
                        x => c.Eval(x) == true ? a.Eval(x) : b.Eval(x), $"({c.Text} ? {a.Text} : {b.Text})");
                }
            case 7:
                {
                    var a = N(true);
                    return new(Expression.Equal(a.Content, Expression.Constant(null, typeof(bool?))),
                        Expression.Equal(a.Twin, Expression.Constant(null, typeof(bool?))), x => a.Eval(x) == null, $"({a.Text} == null)");
                }
            default:
                {
                    var a = N(true);
                    return new(Expression.Property(a.Content, "HasValue"), Expression.Property(a.Twin, "HasValue"), x => a.Eval(x) != null, $"{a.Text}.HasValue");
                }
        }
    }

    private static async Task<(BooleanDb Db, IQueryable<BooleanTrio> Query, List<BooleanRow> Rows)> BooleanSetupAsync(AroniaTestHost host)
    {
        var db = new BooleanDb(EntityFrameworkTestOptions.For<BooleanDb>(host));
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), Ct);
        var landing = ContentSchema.From(Model.TestModel.Model).FindType("landingPage")!;
        var article = ContentSchema.From(Model.TestModel.Model).FindType("article")!;
        var states = new (bool? Value, bool Missing)[] { (true, false), (false, false), (null, false), (null, true) };
        var rows = new List<BooleanRow>();
        var id = 0;
        await using (var content = await TestDb.OpenAsync(host))
        {
            await using var transaction = await content.BeginAsync();
            foreach (var a in states)
            {
                foreach (var b in states)
                {
                    id++;
                    var articleId = Guid.NewGuid();
                    var pageId = Guid.NewGuid();
                    var articleFields = new JsonObject
                    {
                        ["slug"] = "a" + id, ["heading"] = "h" + id, ["publishedOn"] = "2027-03-01",
                        ["author"] = "00000000-0000-0000-0000-000000000001", ["readingMinutes"] = id % 3,
                    };
                    if (!a.Missing)
                    {
                        articleFields["memberPick"] = a.Value is null ? null : JsonValue.Create(a.Value.Value);
                    }
                    await InsertPublishedAsync(content, articleId, "article", "main", "en", articleFields, "h" + id, article);
                    var pageFields = new JsonObject
                    {
                        ["slug"] = "p" + id, ["heading"] = "h" + id, ["publishedOn"] = "2027-03-01", ["readingMinutes"] = id % 3,
                    };
                    if (!b.Missing)
                    {
                        pageFields["featured"] = b.Value is null ? null : JsonValue.Create(b.Value.Value);
                    }
                    await InsertPublishedAsync(content, pageId, "landingPage", "main", "en", pageFields, "h" + id, landing);
                    for (var k = 0; k < 6; k++)
                    {
                        rows.Add(new BooleanRow
                        {
                            Art = articleId, Pg = pageId, A = a.Value, B = b.Value,
                            C = (k % 3) switch { 0 => true, 1 => false, _ => null },
                            G = k < 3,
                            N = (k + id) % 2,
                            Kids = [new BooleanKid { K = true }, new BooleanKid { K = null }],
                        });
                    }
                }
            }
            await transaction.CommitAsync(Ct);
        }
        db.AddRange(rows);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var query = from r in db.Rows
                    join d in db.Published<Model.Article>(Model.MainSite.Definition, "en") on r.Art equals d.Id
                    join l in db.Published<Model.LandingPage>(Model.MainSite.Definition, "en") on r.Pg equals l.Id
                    select new BooleanTrio { R = r, D = d, L = l };
        return (db, query, rows);
    }

    private static int BooleanIterations =>
        int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_ITERATIONS"), out var n) && n > 0 ? n : 120;

    private static int BooleanSeed =>
        int.TryParse(Environment.GetEnvironmentVariable("ARONIA_PROPERTY_SEED"), out var n) ? n : 1;

    private sealed class BooleanQueryHolder
    {
        public IQueryable<BooleanTrio> Query { get; set; } = null!;
    }

    private static Expression<Func<BooleanRow, bool>> DeletePredicate(IQueryable<BooleanTrio> query, Expression body)
    {
        var row = Expression.Parameter(typeof(BooleanRow), "row");
        var trio = Expression.Parameter(typeof(BooleanTrio), "x");
        var predicate = new SwapParameter(BooleanParameter, trio).Visit(body);
        var sameRow = Expression.Equal(
            Expression.Property(Expression.Property(trio, nameof(BooleanTrio.R)), nameof(BooleanRow.Id)),
            Expression.Property(row, nameof(BooleanRow.Id)));
        var holder = new BooleanQueryHolder { Query = query };
        var any = Expression.Call(typeof(Queryable), nameof(Queryable.Any), [typeof(BooleanTrio)],
            Expression.Property(Expression.Constant(holder), nameof(BooleanQueryHolder.Query)),
            Expression.Lambda<Func<BooleanTrio, bool>>(Expression.AndAlso(sameRow, predicate), trio));
        return Expression.Lambda<Func<BooleanRow, bool>>(Expression.Not(any), row);
    }

    private static async Task<List<int>> DeletedIdsAsync(BooleanDb db, List<BooleanRow> rows, Expression<Func<BooleanRow, bool>> predicate)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.Rows.Where(predicate).ExecuteDeleteAsync(Ct);
        var left = await db.Rows.Select(r => r.Id).ToListAsync(Ct);
        await transaction.RollbackAsync(Ct);
        return [.. rows.Select(r => r.Id).Except(left).Order()];
    }

    [Fact]
    public async Task Generated_boolean_predicates_read_the_same_rows_as_ordinary_columns_in_where_select_and_delete()
    {
        await using var host = await Hosts.StartAsync();
        var (db, query, rows) = await BooleanSetupAsync(host);
        await using var _ = db;
        var iterations = BooleanIterations;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<string>();
        int tested = 0, wrong = 0, thrown = 0, refused = 0;
        for (var seed = BooleanSeed; tested < iterations; seed++)
        {
            var node = BooleanGen(new Random(seed), false, 1 + seed / 400 % 3);
            if ((!node.Text.Contains('f') && !node.Text.Contains('p')) || !seen.Add(node.Text))
            {
                continue;
            }
            tested++;
            var content = Expression.Lambda<Func<BooleanTrio, bool>>(node.Content, BooleanParameter);
            var twin = Expression.Lambda<Func<BooleanTrio, bool>>(node.Twin, BooleanParameter);
            var expected = rows.Where(r => node.Eval(r) == true).Select(r => r.Id).Order().ToList();
            try
            {
                var contentWhere = await query.Where(content).Select(x => x.R.Id).ToListAsync(Ct);
                contentWhere.Sort();
                var twinWhere = await query.Where(twin).Select(x => x.R.Id).ToListAsync(Ct);
                twinWhere.Sort();
                if (!contentWhere.SequenceEqual(expected) || !twinWhere.SequenceEqual(expected))
                {
                    wrong++;
                    failures.Add($"{node.Text}: where content={contentWhere.Count} twin={twinWhere.Count} want={expected.Count}");
                    continue;
                }

                var contentSelectExpression = Expression.Lambda<Func<BooleanTrio, bool?>>(Expression.Convert(node.Content, typeof(bool?)), BooleanParameter);
                var twinSelectExpression = Expression.Lambda<Func<BooleanTrio, bool?>>(Expression.Convert(node.Twin, typeof(bool?)), BooleanParameter);
                var contentSelect = await query.OrderBy(x => x.R.Id).Select(contentSelectExpression).ToListAsync(Ct);
                var twinSelect = await query.OrderBy(x => x.R.Id).Select(twinSelectExpression).ToListAsync(Ct);
                var expectedSelect = rows.OrderBy(r => r.Id).Select(r => node.Eval(r)).ToList();
                if (!contentSelect.SequenceEqual(expectedSelect) || !twinSelect.SequenceEqual(expectedSelect))
                {
                    wrong++;
                    failures.Add($"{node.Text}: select");
                    continue;
                }

                var expectedDeleted = rows.Where(r => node.Eval(r) != true).Select(r => r.Id).Order().ToList();
                var contentDeleted = await DeletedIdsAsync(db, rows, DeletePredicate(query, node.Content));
                var twinDeleted = await DeletedIdsAsync(db, rows, DeletePredicate(query, node.Twin));
                if (!contentDeleted.SequenceEqual(expectedDeleted) || !twinDeleted.SequenceEqual(expectedDeleted))
                {
                    wrong++;
                    failures.Add($"{node.Text}: delete content={contentDeleted.Count} twin={twinDeleted.Count} want={expectedDeleted.Count}");
                }
            }
            catch (NotSupportedException e)
            {
                refused++;
                failures.Add($"{node.Text}: refused {e.Message.Split('\n')[0]}");
            }
            catch (Exception e)
            {
                thrown++;
                failures.Add($"{node.Text}: threw {e.GetType().Name} {e.Message.Split('\n')[0]}");
            }
        }
        var report = $"generated boolean predicates: {tested} tested, {wrong} wrong, {thrown} thrown, {refused} refused";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        TestContext.Current.SendDiagnosticMessage(report);
        Assert.True(failures.Count == 0, report + "\n" + string.Join("\n", failures.Take(20)));
    }

    [Fact]
    public async Task Boolean_filters_and_deletes_match_ordinary_nullable_columns_in_every_review_form()
    {
        await using var host = await Hosts.StartAsync();
        var (db, query, rows) = await BooleanSetupAsync(host);
        await using var _ = db;
        var arts = db.Published<Model.Article>(Model.MainSite.Definition, "en");
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");

        async Task AssertCount(Expression<Func<BooleanTrio, bool>> queryFilter, Func<BooleanRow, bool> expected)
        {
            Assert.Equal(rows.Count(expected), await query.CountAsync(queryFilter, Ct));
        }

        async Task AssertDelete(Expression<Func<BooleanRow, bool>> delete, Func<BooleanRow, bool> expected)
        {
            var deleted = await DeletedIdsAsync(db, rows, delete);
            Assert.Equal(rows.Where(expected).Select(r => r.Id).Order().ToList(), deleted);
        }

        // Review finding 1: deletes and filters over stored and app booleans.
        await AssertDelete(r => arts.Any(d => d.Id == r.Art && d.Field(a => a.MemberPick) != r.C), r => r.A != r.C);
        await AssertDelete(r => arts.Any(d => d.Id == r.Art && d.Field(a => a.MemberPick) == r.C), r => r.A == r.C);
        await AssertDelete(r => !arts.Any(d => d.Id == r.Art && d.Field(a => a.MemberPick) == r.C), r => r.A != r.C);
        await AssertDelete(r => !arts.Any(d => d.Id == r.Art && (d.Field(a => a.MemberPick) ?? r.G)), r => !(r.A ?? r.G));
        await AssertDelete(r => !arts.Any(d => d.Id == r.Art && (d.Field(a => a.MemberPick) ?? true)), r => !(r.A ?? true));
        await AssertDelete(r => !arts.Any(d => d.Id == r.Art && d.Field(a => a.MemberPick) != (r.N == 1)), r => r.A == (r.N == 1));
        await AssertDelete(r => !pages.Any(d => d.Id == r.Pg && d.Field(a => a.Featured) != r.G), r => r.B == r.G);
        await AssertDelete(r => !arts.Any(d => d.Id == r.Art && (!d.Field(a => a.MemberPick)) == null), r => r.A != null);
        await AssertDelete(r => !pages.Any(d => d.Id == r.Pg && d.Field(a => a.Featured)), r => r.B != true);
        await AssertCount(x => x.D.Field(a => a.MemberPick) != x.R.C, r => r.A != r.C);
        await AssertCount(x => x.D.Field(a => a.MemberPick) == x.R.C, r => r.A == r.C);
        await AssertCount(x => (!x.D.Field(a => a.MemberPick)) == null, r => r.A == null);
        await AssertCount(x => (x.D.Field(a => a.MemberPick) ?? x.R.G), r => r.A ?? r.G);
        await AssertCount(x => x.L.Field(a => a.Featured) != (x.R.N == 1), r => r.B != (r.N == 1));
        await AssertCount(x => !x.L.Field(a => a.Featured) != true, r => !r.B != true);

        var selectedP = await query.OrderBy(x => x.R.Id).Select(x => x.D.Field(a => a.MemberPick) == x.R.C).ToListAsync(Ct);
        Assert.Equal(rows.OrderBy(r => r.Id).Select(r => r.A == r.C), selectedP);
        var selectedNotP = await query.OrderBy(x => x.R.Id).Select(x => x.D.Field(a => a.MemberPick) != x.R.C).ToListAsync(Ct);
        Assert.Equal(rows.OrderBy(r => r.Id).Select(r => r.A != r.C), selectedNotP);

        // Review finding 4: mixed COALESCE/CASE, set operations, and comparisons.
        var nn = (bool?)null;
        var nt = (bool?)true;
        var bt = true;
        await AssertCount(x => x.D.Field(a => a.MemberPick) == nn, r => r.A == nn);
        await AssertCount(x => x.D.Field(a => a.MemberPick) != nn, r => r.A != nn);
        await AssertCount(x => !x.D.Field(a => a.MemberPick) == nn, r => !r.A == nn);
        await AssertCount(x => !x.D.Field(a => a.MemberPick) != nt, r => !r.A != nt);
        await AssertCount(x => (x.D.Field(a => a.MemberPick) ?? bt), r => r.A ?? bt);
        await AssertCount(x => (x.D.Field(a => a.MemberPick) ?? x.R.G) == x.L.Field(a => a.Featured),
            r => (r.A ?? r.G) == r.B);
        await AssertCount(x => x.D.Field(a => a.MemberPick) ?? x.R.G, r => r.A ?? r.G);
        await AssertCount(x => x.D.Field(a => a.MemberPick) ?? (x.R.N == 1), r => r.A ?? (r.N == 1));

        var mixedSelect = await query.OrderBy(x => x.R.Id)
            .Select(x => x.D.Field(a => a.MemberPick) ?? x.R.G).ToListAsync(Ct);
        Assert.Equal(rows.OrderBy(r => r.Id).Select(r => r.A ?? r.G), mixedSelect);
        var ternary = await query.OrderBy(x => x.R.Id)
            .Select(x => x.L.Field(a => a.Featured) ? x.L.Field(a => a.Featured) : x.D.Field(a => a.MemberPick) ?? (x.R.N == 1)).ToListAsync(Ct);
        Assert.Equal(rows.OrderBy(r => r.Id).Select(r => r.B == true ? true : r.A ?? (r.N == 1)), ternary);

        var nl = new bool?[] { true, null };
        await AssertCount(x => nl.Contains(!x.D.Field(a => a.MemberPick)), r => nl.Contains(!r.A));
        await AssertCount(x => !nl.Contains(!x.D.Field(a => a.MemberPick)), r => !nl.Contains(!r.A));
        await AssertCount(x => db.Rows.Where(k => k.Id == x.R.Id).Select(k => k.G).Contains(x.L.Field(a => a.Featured)), r => r.B == r.G);

        var grouped = (await query.GroupBy(x => !x.D.Field(a => a.MemberPick)).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(Ct))
            .OrderBy(x => x.Key).Select(x => (x.Key, x.Count)).ToList();
        Assert.Equal(rows.GroupBy(r => !r.A).OrderBy(g => g.Key).Select(g => (g.Key, g.Count())).ToList(), grouped);

        var union = (await pages.Select(l => (bool?)l.Field(a => a.Featured)).Union(db.Rows.Select(r => r.C)).ToListAsync(Ct)).Order().ToList();
        Assert.Equal(new bool?[] { null, false, true }, union);

        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var updated = await (from r in db.Rows join d in arts on r.Art equals d.Id select new { r, d })
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.r.C, x => x.d.Field(a => a.MemberPick)), Ct);
            Assert.Equal(rows.Count, updated);
            var after = await db.Rows.OrderBy(r => r.Id).Select(r => r.C).ToListAsync(Ct);
            Assert.Equal(rows.OrderBy(r => r.Id).Select(r => r.A), after);
            await transaction.RollbackAsync(Ct);
        }

        // All(f) is true when the remaining rows are null or missing: they match neither f nor !f.
        Assert.False(await query.AllAsync(x => x.L.Field(a => a.Featured), Ct));
        Assert.True(await query.Where(x => x.R.B != false).AllAsync(x => x.L.Field(a => a.Featured), Ct));
    }

    [Fact]
    public async Task Boolean_xor_over_stored_and_app_columns_reads_like_ordinary_columns()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "EF Core's SQLite provider does not translate boolean XOR; the Postgres provider does.");
        await using var host = await Hosts.StartAsync();
        var (db, query, rows) = await BooleanSetupAsync(host);
        await using var _ = db;
        Assert.Equal(rows.Count(r => (r.B ^ r.G) == true), await query.CountAsync(x => x.L.Field(a => a.Featured) ^ x.R.G, Ct));
    }

    [Fact]
    public async Task Split_queries_rewrite_stored_boolean_conditions()
    {
        await using var host = await Hosts.StartAsync();
        var (db, _, rows) = await BooleanSetupAsync(host);
        await using var _ = db;
        var pages = db.Published<Model.LandingPage>(Model.MainSite.Definition, "en");
        foreach (var split in new[] { false, true })
        {
            var included = db.Rows.Include(r => r.Kids.Where(k => pages.Any(l => l.Field(a => a.Featured)))).AsNoTracking();
            var result = await (split ? included.AsSplitQuery() : included.AsSingleQuery()).ToListAsync(Ct);
            Assert.Equal(rows.Count * 2, result.Sum(r => r.Kids.Count));
        }
    }

    [Theory]
    [InlineData(ParameterTranslationMode.MultipleParameters)]
    [InlineData(ParameterTranslationMode.Parameter)]
    public async Task Composed_lists_in_queries_that_read_no_content_still_work(ParameterTranslationMode mode)
    {
        await using var host = await Hosts.StartAsync();
        var options = EntityFrameworkTestOptions.For<BooleanDb>(host);
        var builder = new DbContextOptionsBuilder<BooleanDb>(options);
        var extension = options.Extensions.OfType<RelationalOptionsExtension>().First().WithUseParameterizedCollectionMode(mode);
        ((IDbContextOptionsBuilderInfrastructure)builder).AddOrUpdateExtension((dynamic)extension);
        await using var db = new BooleanDb(builder.Options);
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript(), Ct);
        db.Add(new BooleanRow { Art = Guid.NewGuid(), Pg = Guid.NewGuid(), N = 4, G = true, C = true, Kids = [new BooleanKid { K = true }] });
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var ns = new[] { 2, 3 };
        var bs = new[] { true };
        Assert.Equal(1, await db.Rows.Where(r => ns.Any(v => v * 2 == r.N)).CountAsync(Ct));
        Assert.Equal(1, await db.Rows.Where(r => ns.Max() < r.N).CountAsync(Ct));
        Assert.Equal(1, await db.Rows.Where(r => ns.Count(v => v < r.N) == 2).CountAsync(Ct));
        Assert.Equal(1, await (from r in db.Rows join v in ns on r.N equals v * 2 select r).CountAsync(Ct));
        Assert.Equal(1, await db.Rows.Where(r => bs.Any(v => v == r.G && v == r.C)).CountAsync(Ct));
        Assert.Equal(1, await db.Rows.Where(r => new[] { 2, r.N }.Max() == 4).CountAsync(Ct));
        Assert.Equal(1, await db.Rows.Where(r => ns.Contains(r.N - 2)).CountAsync(Ct));
        Assert.Equal(1, await db.Rows.Where(r => ns.Skip(1).Contains(r.N - 1)).CountAsync(Ct));
    }
}
